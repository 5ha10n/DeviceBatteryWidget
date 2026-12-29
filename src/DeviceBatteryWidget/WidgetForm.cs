using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace DeviceBatteryWidget;

/// <summary>
/// デスクトップ上の半透明バッテリーウィジェット（機器ごとに1行、表示は設定で選択可。
/// Bluetooth 機器は見つかった分だけ行が増える）。
///
/// 描画は通常の Form + Opacity + OnPaint。
/// 以前は UpdateLayeredWindow + Bitmap.GetHbitmap で描いていたが、
/// GetHbitmap はアルファチャンネルを保持しないため、ピクセルごとの
/// 透明度が全て 0 になってウィンドウが完全に見えなくなる問題があった。
/// そのため標準の描画経路に切り替えた（半透明はウィンドウ全体に効く）。
///
/// ドラッグで移動、右下ドラッグでリサイズ、右クリックでメニュー。
/// クリック透過オン時はマウスを一切受け付けない（切替はトレイメニューから）。
/// </summary>
internal sealed class WidgetForm : Form
{
    private readonly Settings _settings;
    private readonly bool _noPoll;
    private readonly InzonePoller _inzone = new();
    private readonly MayaPoller _maya = new();
    private readonly ScimitarPoller _scimitar = new();
    private readonly Rival3Poller _rival3 = new();
    private readonly XboxPoller _xbox = new();
    private readonly DualSensePoller _dualSense = new();
    private readonly BluetoothPoller _bluetooth = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private bool _menuFromTray;
    private readonly ToolStripMenuItem _menuShowHide;
    private readonly ToolStripMenuItem _menuTopMost;
    private readonly ToolStripMenuItem _menuClickThrough;
    private readonly Dictionary<string, bool> _lowNotified = new();
    private readonly System.Windows.Forms.Timer _pollTimer = new();
    // 機器の接続・切断（WM_DEVICECHANGE）を検知して即座に取り直すための
    // デバウンス用タイマー。接続時はイベントが何度も飛ぶため、最後の
    // イベントから少し待って1回にまとめる。Bluetooth は残量プロパティが
    // 接続から数秒遅れて付くことがあるため、追い取得も1回行う。
    private readonly System.Windows.Forms.Timer _deviceChangeTimer = new();
    private readonly System.Windows.Forms.Timer _deviceChangeFollowUpTimer = new();
    private DateTime _lastDeviceChangePollUtc = DateTime.MinValue;
    private readonly List<IntPtr> _deviceNotifyHandles = new();
    // CPU / GPU / メモリ使用率（既定オフ）。残量取得とは別に短い間隔で更新する。
    private readonly System.Windows.Forms.Timer _systemTimer = new();
    private readonly SystemMonitorSampler _systemSampler = new();
    private SystemUsage? _systemUsage;
    private bool _systemSampling;
    private bool _systemTimerActive;
    // 現在時刻表示（既定オフ）。秒表示なら1秒ごと、そうでなければ
    // 次の分の変わり目にだけ更新して、負荷を増やさない。
    private readonly System.Windows.Forms.Timer _clockTimer = new();
    private bool _clockTimerActive;
    private string _clockText = "";

    // 機器ごとの表示行。表示するかどうかは設定（ShowInzone 等）で決まる。
    private (string Text, Color Color) _inzoneLine = ("INZONE  取得中…", Color.Gray);
    private (string Text, Color Color) _mayaLine = ("Maya X  取得中…", Color.Gray);
    private (string Text, Color Color) _scimitarLine = ("Scimitar  取得中…", Color.Gray);
    private (string Text, Color Color) _rival3Line = ("Rival 3  取得中…", Color.Gray);
    private (string Text, Color Color) _xboxLine = ("Xbox  取得中…", Color.Gray);
    private (string Text, Color Color) _dualSenseLine = ("DualSense  取得中…", Color.Gray);
    // Bluetooth は機器数が可変。見つからない間は案内1行を持つ。
    private List<(string Text, Color Color)> _bluetoothLines =
        new() { ("Bluetooth  取得中…", Color.Gray) };

    // 直近の取得結果。並行取得で一部の機器だけ先に終わったとき、
    // まだ取得中の機器は前回値をトレイ表示に残すために保持する。
    private InzoneReading _lastInzone = new();
    private MouseReading _lastMaya = new();
    private MouseReading _lastScimitar = new();
    private MouseReading _lastRival3 = new();
    private ControllerReading _lastXbox = new();
    private ControllerReading _lastDualSense = new();
    private BluetoothReading _lastBluetooth = new();

    // 前回の表示行数。行数が変わったときだけ高さを増減するために覚えておく。
    private int _lastVisibleRowCount;

    // 前回の表示内容の高さ（px）。現在時刻だけ文字サイズが違う場合、
    // 行数だけでは高さの増減を計算できないためこちらも覚えておく。
    private int _lastContentHeight;

    // 設定画面で表示機器が切り替わったか判定するための前回値
    private int _lastDeviceVisibilityFlags;

    private bool _polling;
    private bool _refreshQueued;
    private bool _firstPollDone;
    private bool _exiting;
    private bool _updateChecking;
    private bool _updateApplying;
    private bool _oldExeCleanupScheduled;
    private bool _startupUpdateCheckDone;
    private readonly System.Windows.Forms.Timer _startupUpdateTimer = new();
    // アップデート通知バルーンのクリックで開くページと、
    // 直近のバルーンがアップデート通知だったかどうか
    // （低残量通知のクリックで誤って開かないため）。
    private string? _pendingUpdateUrl;
    private bool _lastBalloonWasUpdate;
    private SettingsForm? _settingsForm;
    private HistoryForm? _historyForm;
    // 残量履歴（ローカルファイルのみ）。取得のたびに記録し、
    // 右クリックメニューの「残量履歴」でグラフ表示する。
    private readonly BatteryHistoryStore _history = new();

    public WidgetForm(Settings settings, bool noPoll = false)
    {
        _settings = settings;
        _noPoll = noPoll;
        if (noPoll)
        {
            _inzoneLine = ("INZONE  取得停止中", Color.Gray);
            _mayaLine = ("Maya X  取得停止中", Color.Gray);
            _scimitarLine = ("Scimitar  取得停止中", Color.Gray);
            _rival3Line = ("Rival 3  取得停止中", Color.Gray);
            _xboxLine = ("Xbox  取得停止中", Color.Gray);
            _dualSenseLine = ("DualSense  取得停止中", Color.Gray);
            _bluetoothLines = new() { ("Bluetooth  取得停止中", Color.Gray) };
        }

        // 保存した高さが何行ぶんだったかを基準にする。未記録なら
        // 表示オンの機器数から見積もる（旧バージョンからの移行時）。
        _lastVisibleRowCount = settings.SavedRowCount > 0
            ? settings.SavedRowCount
            : SelectedRowEstimate();
        // 内容の高さが未記録（旧バージョン）なら、行数×通常の行高で
        // 見積もる。時刻の個別サイズはこの時点では未指定のはずなので
        // ずれは出ない。
        _lastContentHeight = settings.SavedContentHeight > 0
            ? settings.SavedContentHeight
            : (int)Math.Round(Math.Max(1, _lastVisibleRowCount)
                * settings.FontSize * 1.45f);
        _lastDeviceVisibilityFlags = DeviceVisibilityFlags();

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        MinimumSize = new Size(180, 70);
        Size = new Size(settings.Width, settings.Height);
        Location = InitialLocation(settings);
        TopMost = settings.AlwaysOnTop;
        Text = "DeviceBatteryWidget";
        Icon = AppIcon.Load();
        BackColor = Color.FromArgb(18, 18, 22);
        DoubleBuffered = true;
        // Opacity が 1.0 だとレイヤードウィンドウにならず
        // クリック透過（WS_EX_TRANSPARENT）が効かないため、上限は 0.99。
        // 下限 0.30 は「薄すぎて見失う」防止。
        Opacity = EffectiveOpacity(settings);

        _menuShowHide = new ToolStripMenuItem("表示/非表示", null, (_, _) => ToggleVisible());
        _menuTopMost = new ToolStripMenuItem("常に最前面", null, (_, _) =>
        {
            _settings.AlwaysOnTop = !_settings.AlwaysOnTop;
            ApplySettings();
            _settings.Save();
        });
        _menuClickThrough = new ToolStripMenuItem("クリック透過", null, (_, _) =>
        {
            _settings.ClickThrough = !_settings.ClickThrough;
            ApplySettings();
            _settings.Save();
        });

        _menu = new ContextMenuStrip();
        _menu.Items.Add(_menuShowHide);
        _menu.Items.Add(new ToolStripMenuItem("今すぐ更新", null, (_, _) => RequestRefresh()));
        _menu.Items.Add(new ToolStripMenuItem("残量履歴", null, (_, _) => OpenHistory()));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_menuTopMost);
        _menu.Items.Add(_menuClickThrough);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("設定…", null, (_, _) => OpenSettings()));
        _menu.Items.Add(new ToolStripMenuItem("アップデートを確認", null,
            (_, _) => _ = CheckForUpdatesAsync(manual: true)));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("終了", null, (_, _) => ExitApp()));
        _menu.Opening += (_, _) =>
        {
            _menuShowHide.Text = Visible ? "隠す" : "表示する";
            _menuTopMost.Checked = _settings.AlwaysOnTop;
            _menuClickThrough.Checked = _settings.ClickThrough;
        };

        // NotifyIcon.ContextMenuStrip に任せると、PerMonitorV2 の
        // マルチモニター環境（モニターごとに拡大率が違う）で
        // メニューの表示位置がずれることがある。右クリックを自前で
        // 拾い、カーソル位置基準で表示する。
        _tray = new NotifyIcon
        {
            Icon = AppIcon.Load(),
            Text = "DeviceBatteryWidget",
            Visible = true,
        };
        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
            {
                ShowMenuAtCursor(fromTray: true);
            }
        };
        _tray.DoubleClick += (_, _) => ToggleVisible();
        _tray.BalloonTipClicked += (_, _) =>
        {
            if (_lastBalloonWasUpdate && _pendingUpdateUrl is not null)
            {
                _lastBalloonWasUpdate = false;
                UpdateChecker.OpenReleasesPage(_pendingUpdateUrl);
            }
        };
        Log.Info("トレイアイコンを作成しました");

        // 残量取得は UI スレッドのタイマーから始める。
        // コンストラクタ（メッセージループ開始前）で非同期処理を始めると
        // 継続が UI スレッドに戻らず、描画やトレイ更新が別スレッドから
        // 行われて不安定になるため、ここでは開始しない。
        _pollTimer.Interval = 800; // 初回は少し待ってから
        _pollTimer.Tick += OnPollTimerTick;
        _deviceChangeTimer.Interval = 1800;
        _deviceChangeTimer.Tick += OnDeviceChangeTimerTick;
        _deviceChangeFollowUpTimer.Interval = 6000;
        _deviceChangeFollowUpTimer.Tick += (_, _) =>
        {
            _deviceChangeFollowUpTimer.Stop();
            if (!_exiting && !_noPoll)
            {
                Log.Debug("機器変更の追い取得を行います");
                RequestRefresh();
            }
        };
        _systemTimer.Tick += (_, _) => SampleSystemUsage();
        _clockTimer.Tick += (_, _) => OnClockTimerTick();
        _startupUpdateTimer.Interval = 5000;
        _startupUpdateTimer.Tick += async (_, _) =>
        {
            _startupUpdateTimer.Stop();
            if (_exiting || _noPoll)
            {
                return;
            }

            // 手動確認などと重なっていたら捨てずに少し待って再試行する。
            // 以前は重なった回がそのまま消え、起動時確認が二度と
            // 走らないことがあった。
            if (!await CheckForUpdatesAsync(manual: false))
            {
                Log.Info("アップデート確認（起動時）: 他の確認と重なったため10秒後に再試行します");
                _startupUpdateTimer.Interval = 10000;
                _startupUpdateTimer.Start();
            }
        };
    }

    private static double EffectiveOpacity(Settings settings)
        => Math.Clamp(settings.OpacityPercent, 30, 99) / 100.0;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // ツールウィンドウ（タスクバー/Alt+Tabに出さない）。
            // 半透明（レイヤード化）は Opacity プロパティに任せる。
            cp.ExStyle |= Native.WsExToolWindow;
            if (_settings?.ClickThrough == true)
            {
                cp.ExStyle |= Native.WsExTransparent;
            }

            return cp;
        }
    }

    private Point InitialLocation(Settings settings)
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        var fallback = new Point(
            area.Right - settings.Width - 16,
            area.Bottom - settings.Height - 16);

        if (settings.Left is not { } left || settings.Top is not { } top)
        {
            return fallback;
        }

        // 保存位置が画面外（モニター構成変更など）なら右下に戻す
        var bounds = new Rectangle(left, top, settings.Width, settings.Height);
        var onScreen = Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds));
        return onScreen ? new Point(left, top) : fallback;
    }

    // ---------- 表示・設定 ----------

    internal void ApplySettings()
    {
        TopMost = _settings.AlwaysOnTop;
        Opacity = EffectiveOpacity(_settings);
        ApplyClickThroughStyle();
        UpdateSystemTimer();
        UpdateClockTimer();
        AdjustHeightForRowCount();
        Invalidate();
    }

    /// <summary>使用率セクションを表示する状態か（マスター＋項目が1つ以上）。</summary>
    private bool SystemSectionVisible =>
        _settings.ShowSystemMonitor
        && (_settings.ShowCpuUsage || _settings.ShowGpuUsage
            || _settings.ShowMemoryUsage);

    /// <summary>
    /// 使用率タイマーの開始・停止・間隔変更を設定に合わせる。
    /// セクションがオフ、ウィジェットが隠れている、--no-poll の間は止める
    /// （見えていない間の取得で CPU を使わないため）。
    /// オンにした直後は次のタイマーを待たずに1回取得する。
    /// </summary>
    private void UpdateSystemTimer()
    {
        var shouldRun = SystemSectionVisible && Visible && !_noPoll && !_exiting;
        _systemTimer.Interval =
            Math.Clamp(_settings.SystemMonitorIntervalSeconds, 1, 5) * 1000;
        if (shouldRun && !_systemTimerActive)
        {
            _systemTimerActive = true;
            _systemTimer.Start();
            SampleSystemUsage();
            // CPU / GPU は差分・2回目の収集で値が出るため、
            // オン直後だけ短い間隔で追い取得して「--」の時間を短くする。
            _ = DelayedSystemSampleAsync();
        }
        else if (!shouldRun && _systemTimerActive)
        {
            _systemTimerActive = false;
            _systemTimer.Stop();
        }
    }

    /// <summary>
    /// 現在時刻タイマーの開始・停止を設定に合わせる。
    /// 表示オフ・ウィジェット非表示・終了中は止める。
    /// 秒表示のときだけ1秒間隔、そうでなければ次の分の変わり目まで待つ。
    /// </summary>
    private void UpdateClockTimer()
    {
        var shouldRun = _settings.ShowClock && Visible && !_exiting;
        if (shouldRun)
        {
            _clockText = FormatClock(DateTime.Now);
            ScheduleClockTimer();
            if (!_clockTimerActive)
            {
                _clockTimerActive = true;
                _clockTimer.Start();
            }
        }
        else if (_clockTimerActive)
        {
            _clockTimerActive = false;
            _clockTimer.Stop();
        }
    }

    private void ScheduleClockTimer()
    {
        if (_settings.ShowClockSeconds)
        {
            _clockTimer.Interval = 1000;
            return;
        }

        var now = DateTime.Now;
        var msToNextMinute = (60 - now.Second) * 1000 - now.Millisecond + 50;
        _clockTimer.Interval = Math.Clamp(msToNextMinute, 50, 60050);
    }

    private void OnClockTimerTick()
    {
        if (!_clockTimerActive || _exiting)
        {
            return;
        }

        var text = FormatClock(DateTime.Now);
        if (text != _clockText)
        {
            _clockText = text;
            Invalidate();
        }

        // 分表示では次の変わり目まで間隔を伸ばし直す。
        ScheduleClockTimer();
    }

    private string FormatClock(DateTime now) => _settings.ShowClockSeconds
        ? now.ToString("HH:mm:ss")
        : now.ToString("HH:mm");

    private async Task DelayedSystemSampleAsync()
    {
        try
        {
            await Task.Delay(700, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_systemTimerActive && !_exiting)
        {
            SampleSystemUsage();
        }
    }

    /// <summary>
    /// 使用率を1回取得して表示へ反映する。取得自体はバックグラウンドで
    /// 行い、重なった場合はその回を飛ばす（サンプラーの状態を競合させない）。
    /// </summary>
    private async void SampleSystemUsage()
    {
        if (_systemSampling || _exiting || _noPoll || !SystemSectionVisible)
        {
            return;
        }

        _systemSampling = true;
        try
        {
            var includeGpu = _settings.ShowGpuUsage;
            var usage = await Task.Run(
                () => _systemSampler.Sample(includeGpu), _cts.Token);
            if (_exiting || IsDisposed)
            {
                return;
            }

            _systemUsage = usage;
            Log.Debug($"使用率 CPU={usage.CpuPercent:0}% GPU={usage.GpuPercent:0}% " +
                      $"メモリ={usage.MemoryPercent:0}% " +
                      $"({usage.MemoryUsedGb:0.0}/{usage.MemoryTotalGb:0.0}GB)");
            Invalidate();
        }
        catch (OperationCanceledException)
        {
            // 終了処理中
        }
        catch (Exception ex)
        {
            Log.Info("使用率取得でエラー: " + ex.Message);
        }
        finally
        {
            _systemSampling = false;
        }
    }

    /// <summary>表示する機器の設定をビットにまとめたもの（変更検出用）。</summary>
    private int DeviceVisibilityFlags() =>
        (_settings.ShowInzone ? 1 : 0) |
        (_settings.ShowMayaX ? 2 : 0) |
        (_settings.ShowScimitar ? 4 : 0) |
        (_settings.ShowRival3 ? 8 : 0) |
        (_settings.ShowXbox ? 16 : 0) |
        (_settings.ShowDualSense ? 32 : 0) |
        (_settings.ShowBluetooth ? 64 : 0);

    /// <summary>描画する1行。残量テキスト／現在時刻／区切り線／使用率（バー付き）の4種。</summary>
    private enum RowKind
    {
        Text,
        Clock,
        Divider,
        Usage,
    }

    private readonly record struct DisplayRow(
        RowKind Kind,
        string Text,
        Color Color,
        string Label = "",
        double? Percent = null,
        string Detail = "");

    /// <summary>実際に描く行の数（案内1行・区切り線・使用率行を含む）。高さ調整はこれに合わせる。</summary>
    private int VisibleRowCount() => VisibleRows().Count;

    /// <summary>表示オンの機器数からの行数見積もり（Bluetooth は最低1行）。</summary>
    private int SelectedRowEstimate() =>
        (_settings.ShowInzone ? 1 : 0) +
        (_settings.ShowMayaX ? 1 : 0) +
        (_settings.ShowScimitar ? 1 : 0) +
        (_settings.ShowRival3 ? 1 : 0) +
        (_settings.ShowXbox ? 1 : 0) +
        (_settings.ShowDualSense ? 1 : 0) +
        (_settings.ShowBluetooth ? Math.Max(1, _bluetoothLines.Count) : 0) +
        (_settings.ShowClock ? 1 : 0) +
        SystemSectionRowCount();

    /// <summary>使用率セクションの行数（区切り線＋表示項目）。オフなら0。</summary>
    private int SystemSectionRowCount()
    {
        if (!SystemSectionVisible)
        {
            return 0;
        }

        return 1
            + (_settings.ShowCpuUsage ? 1 : 0)
            + (_settings.ShowGpuUsage ? 1 : 0)
            + (_settings.ShowMemoryUsage ? 1 : 0);
    }

    // 「未接続の機器は非表示」がオンのとき行を出すかどうかの判定。
    // 残量が取れている、または接続自体は確認できている機器だけ出す。
    // 取得前・取得中（値なし）は出さないため、接続した機器は
    // 取得が終わった時点で現れる。--no-poll（切り分け用）では
    // 状態が分からないので隠さない。
    private bool ShowRow(bool connected)
        => _noPoll || !_settings.HideDisconnected || connected;

    private static bool MouseConnected(MouseReading r)
        => r.Percent is not null || r.Connected == true;

    private static bool ControllerConnected(ControllerReading r)
        => r.Percent is not null || r.Band is not null || r.Wired
           || r.Connected == true;

    /// <summary>通常行の高さ（px）。</summary>
    private float LineHeight => _settings.FontSize * 1.45f;

    /// <summary>現在時刻行の高さ（px）。個別の文字サイズに合わせる。</summary>
    private float ClockLineHeight => _settings.EffectiveClockFontSize * 1.45f;

    /// <summary>1行の高さ（px）。現在時刻行だけ個別サイズで計算する。</summary>
    private float RowHeight(DisplayRow row) =>
        row.Kind == RowKind.Clock ? ClockLineHeight : LineHeight;

    /// <summary>表示内容全体の高さ（px）。</summary>
    private int ContentHeight(List<DisplayRow> rows) =>
        (int)Math.Round(rows.Sum(RowHeight));

    /// <summary>
    /// 表示内容の高さが変わったときだけ、その増減ぶん高さを調整する。
    /// 行数の増減に加え、文字サイズ（現在時刻の個別サイズ含む）の
    /// 変更にも追従する。手動リサイズした大きさ自体は尊重し、
    /// それ以外のときは触らない。行が無いときは案内1行ぶんとして数える。
    /// </summary>
    private void AdjustHeightForRowCount()
    {
        var visibleRows = VisibleRows();
        var rows = Math.Max(1, visibleRows.Count);
        var contentHeight = Math.Max(
            (int)Math.Round(LineHeight), ContentHeight(visibleRows));
        var delta = contentHeight - _lastContentHeight;
        _lastVisibleRowCount = rows;
        _lastContentHeight = contentHeight;
        _settings.SavedRowCount = rows;
        _settings.SavedContentHeight = contentHeight;
        if (delta == 0)
        {
            return;
        }

        Height = Math.Clamp(Height + delta, MinimumSize.Height, 600);
        _settings.Height = Height;
    }

    /// <summary>
    /// 実際に描く行の一覧。設定の並び順に、表示オンの機器のうち
    /// 「未接続の機器は非表示」がオンなら接続中の機器だけを出す。
    /// 残量行が無いときは案内1行を出す（ウィジェットを見失わず、
    /// ドラッグや右クリックメニューが使えるようにするため）。
    /// 使用率セクションがオンなら、区切り線と使用率行を末尾に付ける。
    /// </summary>
    private List<DisplayRow> VisibleRows()
    {
        var rows = new List<DisplayRow>();
        if (_settings.ShowClock)
        {
            // タイマー未開始（起動直後など）でも現在時刻を出す。
            var text = _clockText.Length > 0 ? _clockText : FormatClock(DateTime.Now);
            rows.Add(new DisplayRow(RowKind.Clock, text,
                Color.FromArgb(240, 240, 240)));
        }
        void AddLine((string Text, Color Color) line)
            => rows.Add(new DisplayRow(RowKind.Text, line.Text, line.Color));

        // 設定で決めた並び順に、表示オンかつ（未接続非表示なら）接続中の
        // 機器だけを出す。Bluetooth はその位置にまとめて、名前順で並ぶ。
        foreach (var key in _settings.NormalizedDeviceOrder())
        {
            switch (key)
            {
                case "inzone" when _settings.ShowInzone
                    && ShowRow(_lastInzone.HasValue):
                    AddLine(_inzoneLine);
                    break;
                case "maya" when _settings.ShowMayaX
                    && ShowRow(MouseConnected(_lastMaya)):
                    AddLine(_mayaLine);
                    break;
                case "scimitar" when _settings.ShowScimitar
                    && ShowRow(MouseConnected(_lastScimitar)):
                    AddLine(_scimitarLine);
                    break;
                case "rival3" when _settings.ShowRival3
                    && ShowRow(MouseConnected(_lastRival3)):
                    AddLine(_rival3Line);
                    break;
                case "xbox" when _settings.ShowXbox
                    && ShowRow(ControllerConnected(_lastXbox)):
                    AddLine(_xboxLine);
                    break;
                case "dualsense" when _settings.ShowDualSense
                    && ShowRow(ControllerConnected(_lastDualSense)):
                    AddLine(_dualSenseLine);
                    break;
                case "bluetooth" when _settings.ShowBluetooth:
                    if (_lastBluetooth.Devices.Count > 0)
                    {
                        foreach (var line in _bluetoothLines)
                        {
                            AddLine(line);
                        }
                    }
                    else if (ShowRow(connected: false))
                    {
                        // 対象機器が無いときの案内行（「Bluetooth 未接続」等）。
                        // 未接続非表示がオンならこの行自体を出さない。
                        foreach (var line in _bluetoothLines)
                        {
                            AddLine(line);
                        }
                    }

                    break;
            }
        }

        if (rows.Count == (_settings.ShowClock ? 1 : 0))
        {
            var anySelected = _settings.ShowInzone || _settings.ShowMayaX
                || _settings.ShowScimitar || _settings.ShowRival3
                || _settings.ShowXbox || _settings.ShowDualSense
                || _settings.ShowBluetooth;
            AddLine(anySelected
                ? ("接続中の機器がありません", Color.Gray)
                : ("表示する機器が選ばれていません", Color.Gray));
        }

        if (SystemSectionVisible)
        {
            rows.Add(new DisplayRow(RowKind.Divider, "", Color.Gray));
            var usage = _systemUsage;
            if (_settings.ShowCpuUsage)
            {
                rows.Add(UsageRow("CPU", usage?.CpuPercent));
            }

            if (_settings.ShowGpuUsage)
            {
                // カウンタが無い環境では「取得不可」と明示する
                // （0% と区別するため）。初回収集前は取得中として扱う。
                var detail = usage is { GpuAvailable: false } ? "取得不可" : "";
                rows.Add(UsageRow("GPU", usage?.GpuPercent, detail));
            }

            if (_settings.ShowMemoryUsage)
            {
                var detail = usage is { MemoryTotalGb: > 0 }
                    ? $"{usage.MemoryUsedGb:0.0}/{usage.MemoryTotalGb:0}GB"
                    : "";
                rows.Add(UsageRow("メモリ", usage?.MemoryPercent, detail));
            }
        }

        return rows;
    }

    /// <summary>使用率1行。値が無い間は詳細（取得不可など）か「--」を出す。</summary>
    private DisplayRow UsageRow(string label, double? percent, string detail = "")
    {
        if (_noPoll)
        {
            return new DisplayRow(RowKind.Usage, "", Color.Gray, label, null, "取得停止中");
        }

        var color = percent is { } value
            ? UsageColor(value)
            : Color.Gray;
        return new DisplayRow(RowKind.Usage, "", color, label, percent, detail);
    }

    /// <summary>使用率の色: 95%以上=赤 / 80%以上=橙 / それ以外は緑。</summary>
    private static Color UsageColor(double percent) => percent switch
    {
        >= 95 => Color.FromArgb(255, 90, 90),
        >= 80 => Color.FromArgb(255, 170, 60),
        _ => Color.FromArgb(80, 200, 120),
    };

    private void ApplyClickThroughStyle()
    {
        if (!IsHandleCreated)
        {
            return;
        }

        var ex = Native.GetWindowLongPtr(Handle, Native.GwlExStyle).ToInt64();
        ex = _settings.ClickThrough
            ? ex | Native.WsExTransparent
            : ex & ~Native.WsExTransparent;
        Native.SetWindowLongPtr(Handle, Native.GwlExStyle, new IntPtr(ex));
    }

    private void ToggleVisible()
    {
        if (Visible)
        {
            Hide();
        }
        else
        {
            Show();
            BringToFront();
            Invalidate();
        }

        _settings.Visible = Visible;
        _settings.Save();
        // 隠れている間は使用率取得を止め、再表示で即座に取り直す。
        UpdateSystemTimer();
        UpdateClockTimer();
        Log.Info(Visible ? "ウィジェットを表示しました" : "ウィジェットを隠しました（トレイ常駐は継続）");
    }

    private void OpenSettings()
    {
        if (_settingsForm is { IsDisposed: false })
        {
            _settingsForm.Activate();
            return;
        }

        _settingsForm = new SettingsForm(_settings, () =>
        {
            ApplySettings();
            _settings.Save();
            // 表示する機器が変わったら、次の定期取得（最大60秒後）を
            // 待たずにすぐ取得し直す。オンにした直後に「未接続」の
            // ままに見えるのを防ぐため。
            var flags = DeviceVisibilityFlags();
            if (flags != _lastDeviceVisibilityFlags)
            {
                _lastDeviceVisibilityFlags = flags;
                RequestRefresh();
            }
        });
        _settingsForm.Show();
    }

    private void OpenHistory()
    {
        if (_historyForm is { IsDisposed: false })
        {
            _historyForm.Activate();
            return;
        }

        _historyForm = new HistoryForm(_history);
        _historyForm.Show();
    }

    private void ExitApp(bool forUpdateRestart = false)
    {
        Log.Info(forUpdateRestart
            ? "自動アップデートのため旧版を終了します"
            : "終了メニューが選択されました");
        _exiting = true;
        PersistBounds();
        _settings.Visible = Visible;
        _settings.Save();
        _pollTimer.Stop();
        _deviceChangeTimer.Stop();
        _deviceChangeFollowUpTimer.Stop();
        _systemTimer.Stop();
        _clockTimer.Stop();
        _cts.Cancel();
        _tray.Visible = false;
        _tray.Dispose();
        Close(); // ApplicationContext のメインウィンドウが閉じるとループが終わる
    }

    private void PersistBounds()
    {
        if (WindowState == FormWindowState.Normal)
        {
            _settings.Left = Left;
            _settings.Top = Top;
            _settings.Width = Width;
            _settings.Height = Height;
            var visibleRows = VisibleRows();
            _settings.SavedRowCount = Math.Max(1, visibleRows.Count);
            _settings.SavedContentHeight = Math.Max(
                (int)Math.Round(LineHeight), ContentHeight(visibleRows));
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting)
        {
            // Alt+F4 などでは終了せずトレイに隠す（終了はメニューから）
            e.Cancel = true;
            if (Visible)
            {
                ToggleVisible();
            }

            return;
        }

        base.OnFormClosing(e);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        UpdateRoundedRegion();
        ApplyClickThroughStyle();
        Invalidate();
        Log.Info($"ウィジェット表示完了: 位置=({Left},{Top}) サイズ={Width}x{Height} " +
                 $"最前面={TopMost} 不透明度={Opacity:0.00}");
        if (_noPoll)
        {
            Log.Info("--no-poll のため残量取得は行いません");
        }
        else if (!_pollTimer.Enabled)
        {
            _pollTimer.Start();
            Log.Info("残量取得タイマーを開始しました");
        }

        UpdateSystemTimer();
        UpdateClockTimer();

        // 自動アップデートで退避した旧 exe（.old）は、新版が正常に
        // 表示できた後に消す。表示直後に消すと、万一この版が不安定な
        // 場合に戻す手段が無くなるため少し待つ。
        if (!_oldExeCleanupScheduled)
        {
            _oldExeCleanupScheduled = true;
            _ = CleanupOldExeLaterAsync();
        }

        // 起動時のアップデート確認は初回表示のときだけ、少し待ってから。
        // --no-poll（切り分け用）では通信も止める。
        if (!_startupUpdateCheckDone)
        {
            _startupUpdateCheckDone = true;
            if (_noPoll)
            {
                Log.Info("アップデート確認（起動時）: --no-poll のため行いません");
            }
            else if (!_settings.CheckUpdatesOnStartup)
            {
                Log.Info("アップデート確認（起動時）: 設定がオフのため行いません");
            }
            else
            {
                Log.Info("アップデート確認（起動時）: 5秒後に確認します");
                _startupUpdateTimer.Start();
            }
        }
    }

    private async Task CleanupOldExeLaterAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), _cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!_exiting && !_updateApplying)
        {
            AutoUpdater.CleanupOldExe();
        }
    }

    /// <summary>
    /// アップデート確認。手動時は結果を必ずダイアログで知らせる。
    /// 自動適用がオンなら、新版をダウンロードして置き換え、再起動する
    /// （手動時は適用前に確認する）。自動適用がオフ、または適用できない
    /// 環境では、従来どおり通知してダウンロードページを開く。
    /// 同じバージョンの自動適用は1回だけ試し、失敗しても起動のたびに
    /// 再試行しない（手動確認からは再試行できる）。
    /// </summary>
    private async Task<bool> CheckForUpdatesAsync(bool manual)
    {
        if (_updateChecking || _updateApplying || _exiting)
        {
            return false;
        }

        _updateChecking = true;
        try
        {
            var result = await UpdateChecker.CheckAsync(
                _cts.Token, manual ? "手動" : "起動時");
            if (_exiting || IsDisposed)
            {
                return true;
            }

            switch (result.Status)
            {
                case UpdateStatus.UpdateAvailable:
                    _pendingUpdateUrl = result.ReleaseUrl;
                    await HandleUpdateAvailableAsync(result, manual);
                    break;

                case UpdateStatus.UpToDate:
                    if (manual)
                    {
                        MessageBox.Show(
                            $"最新バージョンです（v{UpdateChecker.CurrentVersionText}）。",
                            "DeviceBatteryWidget",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }

                    break;

                default: // Failed
                    if (manual)
                    {
                        MessageBox.Show(
                            "アップデートを確認できませんでした。\n" +
                            "ネットワーク接続を確認して、もう一度お試しください。",
                            "DeviceBatteryWidget",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Info("アップデート確認でエラー: " + ex.Message);
        }
        finally
        {
            _updateChecking = false;
        }

        return true;
    }

    private async Task HandleUpdateAvailableAsync(
        UpdateCheckResult result, bool manual)
    {
        var blockReason = _settings.AutoApplyUpdates
            ? AutoUpdater.GetBlockReason(result)
            : "自動アップデートがオフです。";
        var canAutoApply = blockReason is null;

        if (manual)
        {
            // 手動で知らせたバージョンは、起動時に改めて通知しない。
            _settings.LastNotifiedUpdateVersion = result.LatestVersion;
            _settings.Save();

            if (canAutoApply)
            {
                var answer = MessageBox.Show(
                    $"新しいバージョン v{result.LatestVersion} が公開されています" +
                    $"（現在 v{UpdateChecker.CurrentVersionText}）。\n" +
                    "ダウンロードして自動で適用し、再起動しますか？",
                    "DeviceBatteryWidget",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (answer == DialogResult.Yes)
                {
                    await ApplyUpdateAsync(result, manual: true);
                }
            }
            else
            {
                var answer = MessageBox.Show(
                    $"新しいバージョン v{result.LatestVersion} が公開されています" +
                    $"（現在 v{UpdateChecker.CurrentVersionText}）。\n" +
                    (blockReason is null ? "" : blockReason + "\n") +
                    "ダウンロードページを開きますか？",
                    "DeviceBatteryWidget",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (answer == DialogResult.Yes)
                {
                    UpdateChecker.OpenReleasesPage(result.ReleaseUrl);
                }
            }

            return;
        }

        // 起動時: 自動適用できて、このバージョンをまだ試していない場合だけ適用する。
        if (canAutoApply
            && _settings.LastAutoUpdateAttemptKey != AutoUpdateAttemptKey(result))
        {
            await ApplyUpdateAsync(result, manual: false);
            return;
        }

        if (_settings.LastNotifiedUpdateVersion != result.LatestVersion)
        {
            _settings.LastNotifiedUpdateVersion = result.LatestVersion;
            _settings.Save();
            _lastBalloonWasUpdate = true;
            _tray.ShowBalloonTip(10000, "アップデートがあります",
                $"DeviceBatteryWidget v{result.LatestVersion} が公開されています。" +
                "クリックでダウンロードページを開きます。",
                ToolTipIcon.Info);
            Log.Info($"アップデート通知: v{result.LatestVersion} " +
                     $"（現在 v{UpdateChecker.CurrentVersionText}、自動適用なし: {blockReason ?? "試行済み"}）");
        }
        else
        {
            Log.Info($"アップデート確認（起動時）: v{result.LatestVersion} は" +
                     $"通知済みのため再通知しません（自動適用なし: {blockReason ?? "試行済み"}）");
        }
    }

    private static string AutoUpdateAttemptKey(UpdateCheckResult result)
        => $"{UpdateChecker.CurrentVersionText}->{result.LatestVersion}";

    /// <summary>
    /// 新版をダウンロード・検証し、置き換えて再起動する。
    /// 失敗した場合は旧版のまま続行し、通知（手動時はダイアログ）する。
    /// </summary>
    private async Task ApplyUpdateAsync(UpdateCheckResult result, bool manual)
    {
        if (_updateApplying || _exiting)
        {
            return;
        }

        _updateApplying = true;
        try
        {
            // 試行記録を先に保存する。途中で落ちても同じバージョンを
            // 起動のたび自動再試行しないため。
            _settings.LastAutoUpdateAttemptVersion = result.LatestVersion;
            _settings.LastAutoUpdateAttemptKey = AutoUpdateAttemptKey(result);
            _settings.LastNotifiedUpdateVersion = result.LatestVersion;
            _settings.Save();
            Log.Info($"自動アップデート開始: v{UpdateChecker.CurrentVersionText} " +
                     $"-> v{result.LatestVersion}（手動={manual}）");

            var download = await AutoUpdater.DownloadAndStageAsync(result, _cts.Token);
            if (_exiting || IsDisposed)
            {
                return;
            }

            if (!download.Success)
            {
                NotifyUpdateFailure(result, manual, download.Error);
                return;
            }

            _lastBalloonWasUpdate = false;
            _tray.ShowBalloonTip(10000, "アップデートを適用します",
                $"DeviceBatteryWidget v{result.LatestVersion} を適用して再起動します。",
                ToolTipIcon.Info);
            Log.Info("自動アップデート: 適用して再起動します");

            // バルーンを見せるため少し待つ。この間にユーザーが終了したら
            // 置き換えは行わない（.new は次回ダウンロード時に上書きされる）。
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), _cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_exiting || IsDisposed)
            {
                return;
            }

            // ダウンロード中に自動適用がオフにされたら、起動時適用は中止する。
            if (!manual && !_settings.AutoApplyUpdates)
            {
                Log.Info("自動アップデート: 設定がオフにされたため適用を中止しました");
                return;
            }

            // 再起動後に位置・設定が戻るよう保存してから置き換える。
            PersistBounds();
            _settings.Visible = Visible;
            _settings.Save();

            var apply = AutoUpdater.ApplyStagedAndRestart(Log.Verbose, _noPoll);
            if (!apply.Success)
            {
                NotifyUpdateFailure(result, manual, apply.Error);
                return;
            }

            // 新版が Mutex 解放を待っているため、速やかに終了する。
            ExitApp(forUpdateRestart: true);
        }
        catch (Exception ex)
        {
            Log.Info("自動アップデートでエラー: " + ex);
            if (!_exiting && !IsDisposed)
            {
                NotifyUpdateFailure(result, manual, ex.Message);
            }
        }
        finally
        {
            _updateApplying = false;
        }
    }

    private void NotifyUpdateFailure(
        UpdateCheckResult result, bool manual, string? error)
    {
        Log.Info($"自動アップデート失敗: v{result.LatestVersion} {error}");
        _pendingUpdateUrl = result.ReleaseUrl;
        if (manual)
        {
            var answer = MessageBox.Show(
                "自動アップデートに失敗しました。\n" +
                (error ?? "") + "\n" +
                "ダウンロードページを開きますか？",
                "DeviceBatteryWidget",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer == DialogResult.Yes)
            {
                UpdateChecker.OpenReleasesPage(result.ReleaseUrl);
            }
        }
        else
        {
            _lastBalloonWasUpdate = true;
            _tray.ShowBalloonTip(10000, "自動アップデートに失敗しました",
                $"v{result.LatestVersion} への更新に失敗しました。" +
                "クリックでダウンロードページを開きます。",
                ToolTipIcon.Warning);
        }
    }

    /// <summary>
    /// メニューをカーソル位置に出す。トレイ・ウィジェット共通。
    /// NotifyIcon 標準の表示は拡大率の違うモニター構成で位置が
    /// ずれるため、カーソルのある画面の作業領域内に収まるよう
    /// 自前で位置を決める（タスクバー際では上／左向きに開く）。
    /// </summary>
    private void ShowMenuAtCursor(bool fromTray = false)
    {
        if (_menu.Visible)
        {
            var sameSource = _menuFromTray == fromTray;
            _menu.Close();
            if (sameSource)
            {
                return;
            }

            // 別経路（トレイ⇔ウィジェット）からの右クリックは、
            // 前のメニューの閉じ処理が終わってから開き直す。
            // 同じクリックの中で閉じてすぐ開くと、閉じ処理の
            // 前面化で最前面のウィジェットがメニューより前に
            // 出て、メニューが裏側に表示されることがある。
            BeginInvoke(() => ShowMenuNow(fromTray));
            return;
        }

        ShowMenuNow(fromTray);
    }

    private void ShowMenuNow(bool fromTray)
    {
        _menuFromTray = fromTray;
        var cursor = Cursor.Position;
        var area = Screen.FromPoint(cursor).WorkingArea;
        var size = _menu.GetPreferredSize(Size.Empty);

        // 既定はカーソルの右下。作業領域からはみ出す側は反転する。
        var x = cursor.X + size.Width <= area.Right
            ? cursor.X
            : cursor.X - size.Width;
        var y = cursor.Y + size.Height <= area.Bottom
            ? cursor.Y
            : cursor.Y - size.Height;
        x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - size.Width));
        y = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - size.Height));

        // トレイから開く場合、自分のウィンドウを前面化しておかないと
        // メニューが外側クリックで閉じなかったり、背面に出たりする。
        // 表示後に WM_NULL を送るのは定番の後始末。
        Native.SetForegroundWindow(Handle);
        // 所有者をウィジェットにして開く。所有者なしで開くと
        // 最前面表示のウィジェットより後ろに出ることがある。
        _menu.Show(this, PointToClient(new Point(x, y)));
        // 念のため、メニュー自体も最前面帯へ引き上げる。
        if (_menu.Handle != IntPtr.Zero)
        {
            Native.SetWindowPos(
                _menu.Handle, Native.HwndTopmost, 0, 0, 0, 0,
                Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate);
        }

        Native.PostMessage(Handle, Native.WmNull, IntPtr.Zero, IntPtr.Zero);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateRoundedRegion();
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        // 通常は WM_NCRBUTTONUP で拾うが、念のための予備経路。
        if (e.Button == MouseButtons.Right && !_settings.ClickThrough)
        {
            ShowMenuAtCursor();
        }
    }

    private void UpdateRoundedRegion()
    {
        if (Width <= 0 || Height <= 0)
        {
            return;
        }

        try
        {
            using var path = RoundedRect(new Rectangle(0, 0, Width, Height), 10);
            var old = Region;
            Region = new Region(path);
            old?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Info("角丸リージョン設定に失敗（四角のまま表示）: " + ex.Message);
        }
    }

    // ---------- 機器の接続・切断検知 ----------

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterDeviceNotifications();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterDeviceNotifications();
        base.OnHandleDestroyed(e);
    }

    /// <summary>
    /// HID / USB デバイスインターフェースの到着・取り外し通知を登録する。
    /// DBT_DEVNODES_CHANGED は登録なしでもトップレベルウィンドウに
    /// ブロードキャストされる（Bluetooth 機器の接続・切断は主にこちらで
    /// 拾える）が、インターフェース単位の通知も併せて受け取る。
    /// ウィジェットはトレイに隠れてもハンドルが残るため、非表示中も届く。
    /// </summary>
    private void RegisterDeviceNotifications()
    {
        if (_noPoll || _deviceNotifyHandles.Count > 0)
        {
            return;
        }

        // GUID_DEVINTERFACE_HID / GUID_DEVINTERFACE_USB_DEVICE
        Guid[] interfaceGuids =
        {
            new("4D1E55B2-F16F-11CF-88CB-001111000030"),
            new("A5DCBF10-6530-11D2-901F-00C04FB951ED"),
        };
        foreach (var guid in interfaceGuids)
        {
            var filter = new Native.DevBroadcastDeviceInterface
            {
                DeviceType = Native.DbtDevtypDeviceInterface,
                ClassGuid = guid,
                Name = "\0",
            };
            filter.Size = Marshal.SizeOf<Native.DevBroadcastDeviceInterface>();
            var handle = Native.RegisterDeviceNotification(
                Handle, ref filter, Native.DeviceNotifyWindowHandle);
            if (handle != IntPtr.Zero)
            {
                _deviceNotifyHandles.Add(handle);
            }
            else
            {
                Log.Debug($"機器変更通知の登録に失敗: {guid} " +
                          $"error={Marshal.GetLastWin32Error()}");
            }
        }
    }

    private void UnregisterDeviceNotifications()
    {
        foreach (var handle in _deviceNotifyHandles)
        {
            Native.UnregisterDeviceNotification(handle);
        }

        _deviceNotifyHandles.Clear();
    }

    /// <summary>
    /// 機器変更イベントを受けたときの処理。イベントは接続1回で何度も
    /// 飛ぶため、最後のイベントから1.8秒待って再取得を1回にまとめる。
    /// </summary>
    private void OnDeviceChanged(int eventType)
    {
        if (_exiting || _noPoll)
        {
            return;
        }

        Log.Debug($"機器変更を検知 (event=0x{eventType:X4})、再取得を予約します");
        _deviceChangeTimer.Stop();
        _deviceChangeTimer.Start();
    }

    private void OnDeviceChangeTimerTick(object? sender, EventArgs e)
    {
        _deviceChangeTimer.Stop();
        if (_exiting || _noPoll)
        {
            return;
        }

        // 無関係な USB イベントが続いても再取得を連発しないよう、
        // イベント起点の取得は最低5秒空ける。
        var sinceLast = DateTime.UtcNow - _lastDeviceChangePollUtc;
        if (sinceLast < TimeSpan.FromSeconds(5))
        {
            _deviceChangeTimer.Interval =
                Math.Max(200, (int)(TimeSpan.FromSeconds(5) - sinceLast).TotalMilliseconds);
            _deviceChangeTimer.Start();
            return;
        }

        _deviceChangeTimer.Interval = 1800;
        _lastDeviceChangePollUtc = DateTime.UtcNow;
        Log.Debug("機器変更による再取得を行います");
        // 取得中なら RequestRefresh 側で終了直後の再取得にまとめられる。
        RequestRefresh();
        // Bluetooth の残量プロパティや HID の列挙が遅れて安定する
        // 場合に備え、6秒後にもう1回取り直す。
        _deviceChangeFollowUpTimer.Stop();
        _deviceChangeFollowUpTimer.Start();
    }

    protected override void WndProc(ref Message m)
    {
        const int wmDeviceChange = 0x0219;
        const int wmNcHitTest = 0x0084;
        const int wmNcRButtonUp = 0x00A5;
        const int wmExitSizeMove = 0x0232;
        const int htTransparent = -1;
        const int htCaption = 2;
        const int htBottomRight = 17;

        switch (m.Msg)
        {
            case wmDeviceChange:
            {
                // DBT_DEVNODES_CHANGED / DBT_DEVICEARRIVAL /
                // DBT_DEVICEREMOVECOMPLETE のいずれかで再取得を予約する。
                var eventType = m.WParam.ToInt64();
                if (eventType is 0x0007 or 0x8000 or 0x8004)
                {
                    OnDeviceChanged((int)eventType);
                }

                break;
            }

            case wmNcHitTest:
                if (_settings.ClickThrough)
                {
                    m.Result = new IntPtr(htTransparent);
                    return;
                }

                var x = (short)(m.LParam.ToInt64() & 0xFFFF);
                var y = (short)((m.LParam.ToInt64() >> 16) & 0xFFFF);
                var client = PointToClient(new Point(x, y));
                // 右下18pxはリサイズ、それ以外はドラッグ移動
                m.Result = new IntPtr(
                    client.X >= Width - 18 && client.Y >= Height - 18
                        ? htBottomRight
                        : htCaption);
                return;

            case wmNcRButtonUp:
                ShowMenuAtCursor();
                return;

            case wmExitSizeMove:
                PersistBounds();
                _settings.Save();
                Invalidate();
                break;
        }

        base.WndProc(ref m);
    }

    // ---------- 描画（通常の OnPaint） ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;

        using (var border = new Pen(Color.FromArgb(90, 90, 100)))
        using (var path = RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 10))
        {
            g.DrawPath(border, path);
        }

        using var font = new Font("Yu Gothic UI", _settings.FontSize,
            FontStyle.Bold, GraphicsUnit.Pixel);
        using var clockFont = new Font("Yu Gothic UI",
            _settings.EffectiveClockFontSize,
            FontStyle.Bold, GraphicsUnit.Pixel);
        var rows = VisibleRows();
        var lineHeight = LineHeight;
        var totalHeight = rows.Sum(RowHeight);
        var y = Math.Max(4f, (Height - totalHeight) / 2f);
        foreach (var row in rows)
        {
            var rowHeight = RowHeight(row);
            switch (row.Kind)
            {
                case RowKind.Divider:
                    using (var pen = new Pen(Color.FromArgb(80, 80, 92)))
                    {
                        var midY = y + rowHeight / 2f;
                        g.DrawLine(pen, 12f, midY, Width - 12f, midY);
                    }

                    break;
                case RowKind.Usage:
                    DrawUsageRow(g, font, row, y, lineHeight);
                    break;
                case RowKind.Clock:
                    using (var brush = new SolidBrush(row.Color))
                    {
                        g.DrawString(row.Text, clockFont, brush, 12f, y);
                    }

                    break;
                default:
                    using (var brush = new SolidBrush(row.Color))
                    {
                        g.DrawString(row.Text, font, brush, 12f, y);
                    }

                    break;
            }

            y += rowHeight;
        }

        // 右下のリサイズグリップ（目印）
        using var grip = new SolidBrush(Color.FromArgb(110, 110, 120));
        for (var i = 0; i < 3; i++)
        {
            var offset = 4 + i * 4;
            g.FillEllipse(grip, Width - offset - 3, Height - 7, 3, 3);
            g.FillEllipse(grip, Width - 7, Height - offset - 3, 3, 3);
        }
    }

    /// <summary>
    /// 使用率1行の描画: ラベル ＋ バー ＋ 右寄せの %（メモリは GB 併記）。
    /// 値が取れていない間はバーを空にして詳細（取得不可など）か「--」を出す。
    /// </summary>
    private void DrawUsageRow(
        Graphics g, Font font, DisplayRow row, float y, float lineHeight)
    {
        var textColor = Color.FromArgb(240, 240, 240);
        using var textBrush = new SolidBrush(textColor);
        g.DrawString(row.Label, font, textBrush, 12f, y);

        var valueText = row.Percent is { } percent
            ? $"{percent:0}%"
            : row.Detail.Length > 0 && row.Label != "メモリ" ? row.Detail : "--";
        if (row.Percent is not null && row.Detail.Length > 0)
        {
            valueText += $" {row.Detail}";
        }

        var valueWidth = g.MeasureString(valueText, font).Width;
        using (var valueBrush = new SolidBrush(
                   row.Percent is null ? Color.Gray : textColor))
        {
            g.DrawString(valueText, font, valueBrush,
                Width - 12f - valueWidth, y);
        }

        // ラベル幅は「メモリ」に合わせ、バーの開始位置を揃える。
        var labelWidth = Math.Max(
            g.MeasureString("メモリ", font).Width,
            g.MeasureString(row.Label, font).Width);
        var barX = 12f + labelWidth + 8f;
        var barRight = Width - 12f - valueWidth - 8f;
        var barWidth = barRight - barX;
        if (barWidth < 24f)
        {
            return; // 狭すぎるときは数字だけ出す
        }

        var barHeight = Math.Max(6f, _settings.FontSize * 0.45f);
        var barY = y + (lineHeight - barHeight) / 2f;
        var radius = (int)Math.Max(2, barHeight / 2);
        using (var back = new SolidBrush(Color.FromArgb(58, 58, 68)))
        using (var path = RoundedRect(
                   Rectangle.Round(new RectangleF(barX, barY, barWidth, barHeight)),
                   radius))
        {
            g.FillPath(back, path);
        }

        if (row.Percent is { } value && value > 0)
        {
            var fillWidth = Math.Max(barHeight,
                barWidth * (float)Math.Clamp(value, 0, 100) / 100f);
            using var fill = new SolidBrush(row.Color);
            using var path = RoundedRect(
                Rectangle.Round(new RectangleF(barX, barY, fillWidth, barHeight)),
                radius);
            g.FillPath(fill, path);
        }
    }

    private static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        if (d <= 0)
        {
            path.AddRectangle(rect);
            return path;
        }

        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // ---------- 残量取得 ----------

    internal void RequestRefresh()
    {
        if (_noPoll)
        {
            return;
        }

        _ = PollNowAsync();
    }

    private void OnPollTimerTick(object? sender, EventArgs e)
    {
        _pollTimer.Interval = 60_000; // 2回目以降は60秒ごと
        _ = PollNowAsync();
    }

    /// <summary>
    /// 1回の取得ラウンドで使う設定の写し。取得はバックグラウンドで
    /// 並行に走るため、途中で設定画面が変更されても、このラウンドの
    /// 対象機器・通知条件がぶれないように開始時点の値を固定する。
    /// 表示機器の変更は _refreshQueued 経由で次のラウンドに反映される。
    /// </summary>
    private readonly struct PollSettings
    {
        public PollSettings(Settings settings)
        {
            ShowInzone = settings.ShowInzone;
            ShowMayaX = settings.ShowMayaX;
            ShowScimitar = settings.ShowScimitar;
            ShowRival3 = settings.ShowRival3;
            ShowXbox = settings.ShowXbox;
            ShowDualSense = settings.ShowDualSense;
            ShowBluetooth = settings.ShowBluetooth;
            NotifyLowBattery = settings.NotifyLowBattery;
            LowBatteryThreshold = settings.LowBatteryThreshold;
            RecordHistory = settings.RecordBatteryHistory;
        }

        public bool ShowInzone { get; }
        public bool ShowMayaX { get; }
        public bool ShowScimitar { get; }
        public bool ShowRival3 { get; }
        public bool ShowXbox { get; }
        public bool ShowDualSense { get; }
        public bool ShowBluetooth { get; }
        public bool NotifyLowBattery { get; }
        public int LowBatteryThreshold { get; }
        public bool RecordHistory { get; }
    }

    /// <summary>1回の取得ラウンドの結果置き場（UIスレッドでのみ触る）。</summary>
    private sealed class PollResults
    {
        public PollResults(
            InzoneReading inzone,
            MouseReading maya,
            MouseReading scimitar,
            MouseReading rival3,
            ControllerReading xbox,
            ControllerReading dualSense,
            BluetoothReading bluetooth)
        {
            Inzone = inzone;
            Maya = maya;
            Scimitar = scimitar;
            Rival3 = rival3;
            Xbox = xbox;
            DualSense = dualSense;
            Bluetooth = bluetooth;
        }

        public InzoneReading Inzone { get; set; }
        public MouseReading Maya { get; set; }
        public MouseReading Scimitar { get; set; }
        public MouseReading Rival3 { get; set; }
        public ControllerReading Xbox { get; set; }
        public ControllerReading DualSense { get; set; }
        public BluetoothReading Bluetooth { get; set; }
    }

    private async Task PollNowAsync()
    {
        if (_exiting)
        {
            return;
        }

        if (_polling)
        {
            // 取得中に設定変更などで再取得が求められたら、終わった直後に取り直す。
            // 何度求められても1回にまとめる（取得ラウンドを重ねないため、
            // 同じポーラーが同時に2回走ることもない）。
            _refreshQueued = true;
            return;
        }

        _polling = true;
        var first = !_firstPollDone;
        try
        {
            if (first)
            {
                Log.Info("初回の残量取得を開始します");
            }

            var snapshot = new PollSettings(_settings);
            var results = new PollResults(
                _lastInzone, _lastMaya, _lastScimitar, _lastRival3,
                _lastXbox, _lastDualSense, _lastBluetooth);
            var completions = new List<Task>();

            // 表示オンの機器をすべて同時に取得し、終わった機器から順に
            // 表示へ反映する。応答の遅い機器（未接続時の INZONE など）が
            // 他の機器の表示を待たせないため。
            // 各ポーラーは独立した状態を持ち、共有するのはロック付きの
            // ログだけなので、並行に走らせても競合しない。
            if (snapshot.ShowInzone)
            {
                completions.Add(ObservePollAsync(
                    Task.Run(PollInzoneAsync, _cts.Token),
                    inzone =>
                    {
                        results.Inzone = inzone;
                        _lastInzone = inzone;
                        _inzoneLine = FormatInzone(inzone);
                        if (first)
                        {
                            Log.Info($"INZONE 取得完了: L={inzone.Left} R={inzone.Right} " +
                                     $"Case={inzone.Case} " +
                                     $"送信機={(inzone.TransmitterFound ? "あり" : "なし")}");
                        }

                        AfterDevicePoll(snapshot, results);
                        if (snapshot.RecordHistory)
                        {
                            if (inzone.Left is { } left)
                            {
                                _history.Record("INZONE L", left, charging: false);
                            }

                            if (inzone.Right is { } right)
                            {
                                _history.Record("INZONE R", right, charging: false);
                            }

                            if (inzone.Case is { } casePercent)
                            {
                                _history.Record("INZONE ケース", casePercent,
                                    charging: false);
                            }
                        }

                        if (_settings.ShowInzone)
                        {
                            CheckInzoneLowBattery(snapshot, inzone);
                        }
                    }));
            }

            if (snapshot.ShowMayaX)
            {
                completions.Add(ObservePollAsync(
                    Task.Run(() => SafePoll(_maya.Poll, "Maya X"), _cts.Token),
                    maya =>
                    {
                        results.Maya = maya;
                        _lastMaya = maya;
                        _mayaLine = FormatMouse("Maya X", maya);
                        if (first)
                        {
                            Log.Info($"Maya X 取得完了: {maya.Percent}% 充電={maya.Charging}");
                        }

                        AfterDevicePoll(snapshot, results);
                        RecordMouseHistory(snapshot, "Maya X", maya);
                        if (_settings.ShowMayaX)
                        {
                            CheckMouseLowBattery(snapshot, "Maya X", maya);
                        }
                    }));
            }

            if (snapshot.ShowScimitar)
            {
                completions.Add(ObservePollAsync(
                    Task.Run(() => SafePoll(_scimitar.Poll, "Scimitar"), _cts.Token),
                    scimitar =>
                    {
                        results.Scimitar = scimitar;
                        _lastScimitar = scimitar;
                        _scimitarLine = FormatMouse("Scimitar", scimitar);
                        if (first)
                        {
                            Log.Info($"Scimitar 取得完了: {scimitar.Percent}% " +
                                     $"充電={scimitar.Charging}");
                        }

                        AfterDevicePoll(snapshot, results);
                        RecordMouseHistory(snapshot, "Scimitar", scimitar);
                        if (_settings.ShowScimitar)
                        {
                            CheckMouseLowBattery(snapshot, "Scimitar", scimitar);
                        }
                    }));
            }

            // 表示オフの機器は問い合わせ自体を行わない。
            // 未接続で隠れている機器も、接続を検知するため取得は続ける。
            if (snapshot.ShowRival3)
            {
                completions.Add(ObservePollAsync(
                    Task.Run(() => SafePoll(_rival3.Poll, "Rival 3"), _cts.Token),
                    rival3 =>
                    {
                        results.Rival3 = rival3;
                        _lastRival3 = rival3;
                        _rival3Line = FormatMouse("Rival 3", rival3);
                        if (first)
                        {
                            Log.Info($"Rival 3 取得完了: {rival3.Percent}% " +
                                     $"充電={rival3.Charging}");
                        }

                        AfterDevicePoll(snapshot, results);
                        RecordMouseHistory(snapshot, "Rival 3", rival3);
                        if (_settings.ShowRival3)
                        {
                            CheckMouseLowBattery(snapshot, "Rival 3 Wireless", rival3);
                        }
                    }));
            }

            if (snapshot.ShowXbox)
            {
                completions.Add(ObservePollAsync(
                    Task.Run(() => SafePollController(_xbox.Poll, "Xbox"), _cts.Token),
                    xbox =>
                    {
                        results.Xbox = xbox;
                        _lastXbox = xbox;
                        _xboxLine = FormatController("Xbox", xbox);
                        if (first)
                        {
                            Log.Info($"Xbox 取得完了: 段階={xbox.Band} 有線={xbox.Wired} " +
                                     $"接続={xbox.Connected}");
                        }

                        AfterDevicePoll(snapshot, results);
                        if (snapshot.NotifyLowBattery && _settings.ShowXbox)
                        {
                            CheckXboxBand(xbox);
                        }
                    }));
            }

            if (snapshot.ShowDualSense)
            {
                completions.Add(ObservePollAsync(
                    Task.Run(() => SafePollController(_dualSense.Poll, "DualSense"), _cts.Token),
                    dualSense =>
                    {
                        results.DualSense = dualSense;
                        _lastDualSense = dualSense;
                        _dualSenseLine = FormatController("DualSense", dualSense);
                        if (first)
                        {
                            Log.Info($"DualSense 取得完了: {dualSense.Percent}% " +
                                     $"充電={dualSense.Charging}");
                        }

                        AfterDevicePoll(snapshot, results);
                        if (snapshot.RecordHistory
                            && dualSense.Percent is { } dualSensePercent)
                        {
                            _history.Record("DualSense", dualSensePercent,
                                dualSense.Charging);
                        }

                        if (snapshot.NotifyLowBattery && _settings.ShowDualSense)
                        {
                            CheckOne(snapshot, "DualSense", dualSense.Percent,
                                dualSense.Charging || dualSense.Full);
                        }
                    }));
            }

            if (snapshot.ShowBluetooth)
            {
                // 専用行で表示中の機器は名前の部分一致で除外し、二重表示を避ける。
                var excludeFragments = BluetoothExcludeFragments(snapshot);
                completions.Add(ObservePollAsync(
                    Task.Run(() => SafePollBluetooth(excludeFragments), _cts.Token),
                    bluetooth =>
                    {
                        results.Bluetooth = bluetooth;
                        _lastBluetooth = bluetooth;
                        _bluetoothLines = FormatBluetooth(bluetooth);
                        if (first)
                        {
                            Log.Info($"Bluetooth 取得完了: {bluetooth.Devices.Count} 件" +
                                     (bluetooth.Error is null ? "" : $" エラー={bluetooth.Error}"));
                        }

                        AfterDevicePoll(snapshot, results);
                        if (snapshot.RecordHistory)
                        {
                            foreach (var device in bluetooth.Devices)
                            {
                                _history.Record(device.Name, device.Percent,
                                    charging: false);
                            }
                        }

                        if (_settings.ShowBluetooth)
                        {
                            CheckBluetoothLowBattery(snapshot, bluetooth);
                        }
                    }));
            }

            // 全機器の取得が終わるまで待つ。表示への反映は上の
            // ObservePollAsync が機器ごとに済ませている。
            await Task.WhenAll(completions);

            if (_exiting || IsDisposed)
            {
                return;
            }

            if (first)
            {
                // 初回はここでまとめて高さを合わせる（AfterDevicePoll 参照）。
                AdjustHeightForRowCount();
                Invalidate();
                Log.Info("初回の残量取得が完了し、表示を更新しました");
            }

            Log.Debug($"INZONE L={results.Inzone.Left} R={results.Inzone.Right} " +
                      $"Case={results.Inzone.Case} / " +
                      $"Maya={results.Maya.Percent} / Scimitar={results.Scimitar.Percent} / " +
                      $"Rival3={results.Rival3.Percent} / " +
                      $"Xbox={results.Xbox.Band} / DualSense={results.DualSense.Percent} / " +
                      $"Bluetooth={results.Bluetooth.Devices.Count}件");
        }
        catch (OperationCanceledException)
        {
            // 終了処理中
        }
        catch (Exception ex)
        {
            Log.Info("残量取得でエラー: " + ex);
        }
        finally
        {
            _polling = false;
            _firstPollDone = true;
            if (_refreshQueued && !_exiting)
            {
                _refreshQueued = false;
                _ = PollNowAsync();
            }
        }
    }

    /// <summary>
    /// 1機器分の取得完了を待って、結果を UI へ反映する。
    /// PollNowAsync は UI スレッドから始まるため、await の継続は
    /// UI スレッドに戻る（ConfigureAwait(false) は付けない）。
    /// </summary>
    private async Task ObservePollAsync<T>(Task<T> pollTask, Action<T> apply)
    {
        var reading = await pollTask;
        if (_exiting || IsDisposed)
        {
            return;
        }

        apply(reading);
    }

    /// <summary>1機器分の反映後に行う共通処理（高さ・再描画・トレイ表示）。</summary>
    private void AfterDevicePoll(PollSettings snapshot, PollResults results)
    {
        // 行数は取得結果で変わるため、ここでも高さを合わせる。
        // ただし初回は全機器の取得が終わるまで合わせない
        // （機器が1台ずつ現れるたびに高さが伸び縮みするのを防ぐ。
        // 初回の調整は PollNowAsync の最後にまとめて行う）。
        if (_firstPollDone)
        {
            AdjustHeightForRowCount();
        }
        Invalidate();
        UpdateTrayText(snapshot, results);
    }

    /// <summary>マウスの残量を履歴に記録する（Xbox は4段階のため記録しない）。</summary>
    private void RecordMouseHistory(
        PollSettings snapshot, string name, MouseReading reading)
    {
        if (snapshot.RecordHistory && reading.Percent is { } percent)
        {
            _history.Record(name, percent, reading.Charging);
        }
    }

    private async Task<InzoneReading> PollInzoneAsync()
    {
        try
        {
            return await _inzone.PollAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Info("INZONE 取得エラー: " + ex);
            return new InzoneReading { Error = ex.Message };
        }
    }

    private static MouseReading SafePoll(Func<MouseReading> poll, string name)
    {
        try
        {
            return poll();
        }
        catch (Exception ex)
        {
            Log.Info($"{name} 取得エラー: {ex}");
            return new MouseReading { Error = ex.Message };
        }
    }

    private static ControllerReading SafePollController(
        Func<ControllerReading> poll, string name)
    {
        try
        {
            return poll();
        }
        catch (Exception ex)
        {
            Log.Info($"{name} 取得エラー: {ex}");
            return new ControllerReading { Error = ex.Message };
        }
    }

    private BluetoothReading SafePollBluetooth(IReadOnlyCollection<string> excludeFragments)
    {
        try
        {
            return _bluetooth.Poll(excludeFragments);
        }
        catch (Exception ex)
        {
            Log.Info($"Bluetooth 取得エラー: {ex}");
            return new BluetoothReading { Error = ex.Message };
        }
    }

    /// <summary>
    /// Bluetooth の汎用表示から除外する名前の断片。
    /// 専用行で表示中の機器が Bluetooth 接続でも見つかる場合の二重表示防止。
    /// </summary>
    private static List<string> BluetoothExcludeFragments(PollSettings snapshot)
    {
        var fragments = new List<string>();
        if (snapshot.ShowInzone)
        {
            fragments.Add("INZONE");
        }

        if (snapshot.ShowMayaX)
        {
            fragments.Add("Maya");
        }

        if (snapshot.ShowScimitar)
        {
            fragments.Add("Scimitar");
        }

        if (snapshot.ShowRival3)
        {
            fragments.Add("Rival");
        }

        if (snapshot.ShowXbox)
        {
            fragments.Add("Xbox");
        }

        if (snapshot.ShowDualSense)
        {
            fragments.Add("DualSense");
            fragments.Add("Wireless Controller");
        }

        return fragments;
    }

    private static List<(string, Color)> FormatBluetooth(BluetoothReading r)
    {
        if (r.Devices.Count == 0)
        {
            return new List<(string, Color)>
            {
                r.Error is null
                    ? ("Bluetooth  未接続", Color.Gray)
                    : ("Bluetooth  取得待ち…", Color.Gray),
            };
        }

        return r.Devices
            .Select(d => ($"{TruncateName(d.Name)}  {d.Percent}%",
                ColorFor(d.Percent, charging: false)))
            .ToList();
    }

    /// <summary>長い機器名はウィジェットからはみ出さないよう切り詰める。</summary>
    private static string TruncateName(string name)
        => name.Length <= 28 ? name : name[..27] + "…";

    private static (string, Color) FormatInzone(InzoneReading r)
    {
        if (!r.HasValue)
        {
            // 取得が終わって値が無い＝イヤホンが応答していない。
            // トランスミッタだけあっても「取得待ち」のままにはせず、
            // 未接続として扱う（未接続非表示がオンなら行自体が消える）。
            return ("INZONE  未接続", Color.Gray);
        }

        static string Fmt(int? v) => v is { } n ? $"{n}%" : "--";
        var text = $"INZONE  L {Fmt(r.Left)}  R {Fmt(r.Right)}  ケース {Fmt(r.Case)}";
        var min = new[] { r.Left, r.Right }.Where(v => v.HasValue)
            .Select(v => v!.Value).DefaultIfEmpty(100).Min();
        return (text, ColorFor(min, charging: false));
    }

    private static (string, Color) FormatMouse(string name, MouseReading r)
    {
        if (r.Percent is not { } percent)
        {
            return r.Connected == true
                ? ($"{name}  取得待ち…", Color.Gray)
                : ($"{name}  未接続", Color.Gray);
        }

        var mark = r.Charging || r.Full ? " ⚡" : "";
        return ($"{name}  {percent}%{mark}", ColorFor(percent, r.Charging || r.Full));
    }

    private static (string, Color) FormatController(string name, ControllerReading r)
    {
        if (r.Percent is { } percent)
        {
            var mark = r.Charging || r.Full ? " ⚡" : "";
            return ($"{name}  {percent}%{mark}", ColorFor(percent, r.Charging || r.Full));
        }

        if (r.Band is { } band)
        {
            // Xbox は4段階しか取れないため、% ではなく段階で表示する。
            var (text, color) = band switch
            {
                BatteryBand.Empty => ("空", Color.FromArgb(255, 90, 90)),
                BatteryBand.Low => ("低", Color.FromArgb(255, 170, 60)),
                BatteryBand.Medium => ("中", Color.FromArgb(240, 240, 240)),
                _ => ("満", Color.FromArgb(240, 240, 240)),
            };
            return ($"{name}  {text}", color);
        }

        if (r.Wired)
        {
            return ($"{name}  有線", Color.FromArgb(240, 240, 240));
        }

        return r.Connected == true
            ? ($"{name}  取得待ち…", Color.Gray)
            : ($"{name}  未接続", Color.Gray);
    }

    /// <summary>表示色: 充電中は通常色、それ以外は 20%以下=橙 / 10%以下=赤。</summary>
    private static Color ColorFor(int percent, bool charging)
    {
        if (charging)
        {
            return Color.FromArgb(240, 240, 240);
        }

        return percent switch
        {
            <= 10 => Color.FromArgb(255, 90, 90),
            <= 20 => Color.FromArgb(255, 170, 60),
            _ => Color.FromArgb(240, 240, 240),
        };
    }

    private void UpdateTrayText(PollSettings snapshot, PollResults results)
    {
        static string Fmt(int? v) => v is { } n ? $"{n}%" : "--";
        var parts = new List<string>();
        // トレイ表示もウィジェットと同じ並び順にする。
        foreach (var key in _settings.NormalizedDeviceOrder())
        {
            switch (key)
            {
                case "inzone" when snapshot.ShowInzone && _settings.ShowInzone:
                    parts.Add(
                        $"INZONE L{Fmt(results.Inzone.Left)} R{Fmt(results.Inzone.Right)}");
                    break;
                case "maya" when snapshot.ShowMayaX && _settings.ShowMayaX:
                    parts.Add($"Maya {Fmt(results.Maya.Percent)}");
                    break;
                case "scimitar" when snapshot.ShowScimitar && _settings.ShowScimitar:
                    parts.Add($"Scimitar {Fmt(results.Scimitar.Percent)}");
                    break;
                case "rival3" when snapshot.ShowRival3 && _settings.ShowRival3:
                    parts.Add($"Rival 3 {Fmt(results.Rival3.Percent)}");
                    break;
                case "xbox" when snapshot.ShowXbox && _settings.ShowXbox:
                    var xboxText = results.Xbox.Band switch
                    {
                        BatteryBand.Empty => "空",
                        BatteryBand.Low => "低",
                        BatteryBand.Medium => "中",
                        BatteryBand.Full => "満",
                        _ => results.Xbox.Wired ? "有線" : "--",
                    };
                    parts.Add($"Xbox {xboxText}");
                    break;
                case "dualsense" when snapshot.ShowDualSense && _settings.ShowDualSense:
                    parts.Add($"DualSense {Fmt(results.DualSense.Percent)}");
                    break;
                case "bluetooth" when snapshot.ShowBluetooth && _settings.ShowBluetooth:
                    foreach (var device in results.Bluetooth.Devices)
                    {
                        parts.Add($"{device.Name} {device.Percent}%");
                    }

                    break;
            }
        }

        var text = parts.Count > 0 ? string.Join(" / ", parts) : "DeviceBatteryWidget";
        _tray.Text = text.Length <= 63 ? text : text[..63];
    }

    /// <summary>
    /// 低残量通知（機器ごと）。しきい値以下になったら1回だけ
    /// バルーン通知し、充電開始またはしきい値を上回るまで再通知しない。
    /// 並行取得で終わった機器から順に判定する。非表示の機器は
    /// 取得自体をしないため、ここにも来ない。
    /// </summary>
    private void CheckInzoneLowBattery(PollSettings snapshot, InzoneReading inzone)
    {
        if (!snapshot.NotifyLowBattery || !_settings.NotifyLowBattery)
        {
            return;
        }

        int? inzoneMin = null;
        foreach (var v in new[] { inzone.Left, inzone.Right })
        {
            if (v is { } n)
            {
                inzoneMin = inzoneMin is { } current ? Math.Min(current, n) : n;
            }
        }

        CheckOne(snapshot, "INZONE Buds", inzoneMin, charging: false);
    }

    private void CheckMouseLowBattery(
        PollSettings snapshot, string name, MouseReading reading)
    {
        if (!snapshot.NotifyLowBattery || !_settings.NotifyLowBattery)
        {
            return;
        }

        CheckOne(snapshot, name, reading.Percent, reading.Charging || reading.Full);
    }

    private void CheckBluetoothLowBattery(
        PollSettings snapshot, BluetoothReading bluetooth)
    {
        if (!snapshot.NotifyLowBattery || !_settings.NotifyLowBattery)
        {
            return;
        }

        // 機器ごとに1回だけ通知する。見つからなくなった機器の
        // 通知済み状態は消し、次に低残量で現れたら改めて通知する。
        // この後始末は Bluetooth の取得が終わったときにだけ行う
        // （他の機器の完了時に行うと、まだ取得中の Bluetooth 機器の
        // 通知済み状態を消して二重通知になるため）。
        var presentKeys = new HashSet<string>();
        foreach (var device in bluetooth.Devices)
        {
            var key = "Bluetooth:" + device.Name;
            presentKeys.Add(key);
            CheckOne(snapshot, key, device.Percent,
                charging: false, displayName: device.Name);
        }

        foreach (var key in _lowNotified.Keys
                     .Where(k => k.StartsWith("Bluetooth:", StringComparison.Ordinal)
                                 && !presentKeys.Contains(k))
                     .ToList())
        {
            _lowNotified.Remove(key);
        }
    }

    /// <summary>
    /// Xbox の低残量通知。段階が「低」または「空」になったら1回だけ通知し、
    /// 「中」以上に戻るか未接続になるまで再通知しない。
    /// </summary>
    private void CheckXboxBand(ControllerReading xbox)
    {
        const string name = "Xbox コントローラー";
        if (xbox.Band is not { } band)
        {
            if (xbox.Connected == false)
            {
                _lowNotified[name] = false;
            }

            return;
        }

        if (band is BatteryBand.Medium or BatteryBand.Full)
        {
            _lowNotified[name] = false;
            return;
        }

        if (_lowNotified.TryGetValue(name, out var notified) && notified)
        {
            return;
        }

        _lowNotified[name] = true;
        var text = band == BatteryBand.Empty ? "空" : "低";
        _lastBalloonWasUpdate = false;
        _tray.ShowBalloonTip(8000, "バッテリー残量低下",
            $"{name} の残量が「{text}」です。充電または電池交換をおすすめします。",
            ToolTipIcon.Warning);
        Log.Info($"低残量通知: {name} 段階={band}");
    }

    private void CheckOne(PollSettings snapshot, string name, int? percent, bool charging,
        string? displayName = null)
    {
        if (percent is not { } value)
        {
            return;
        }

        if (charging || value > snapshot.LowBatteryThreshold)
        {
            _lowNotified[name] = false;
            return;
        }

        if (_lowNotified.TryGetValue(name, out var notified) && notified)
        {
            return;
        }

        _lowNotified[name] = true;
        _lastBalloonWasUpdate = false;
        _tray.ShowBalloonTip(8000, "バッテリー残量低下",
            $"{displayName ?? name} の残量が {value}% です。充電をおすすめします。",
            ToolTipIcon.Warning);
        Log.Info($"低残量通知: {displayName ?? name} {value}%");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pollTimer.Dispose();
            _deviceChangeTimer.Dispose();
            _deviceChangeFollowUpTimer.Dispose();
            _systemTimer.Dispose();
            _systemSampler.Dispose();
            _cts.Dispose();
            _menu.Dispose();
            _tray.Dispose();
        }

        base.Dispose(disposing);
    }

    // ---------- Win32 ----------

    private static class Native
    {
        public const int GwlExStyle = -20;
        public const int WsExTransparent = 0x00000020;
        public const int WsExToolWindow = 0x00000080;

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        public const uint WmNull = 0x0000;
        public static readonly IntPtr HwndTopmost = new(-1);
        public const uint SwpNoSize = 0x0001;
        public const uint SwpNoMove = 0x0002;
        public const uint SwpNoActivate = 0x0010;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter,
            int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        public const int DbtDevtypDeviceInterface = 5;
        public const int DeviceNotifyWindowHandle = 0;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DevBroadcastDeviceInterface
        {
            public int Size;
            public int DeviceType;
            public int Reserved;
            public Guid ClassGuid;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 1)]
            public string Name;
        }

        [DllImport("user32.dll", EntryPoint = "RegisterDeviceNotificationW",
            SetLastError = true)]
        public static extern IntPtr RegisterDeviceNotification(
            IntPtr hRecipient, ref DevBroadcastDeviceInterface notificationFilter,
            int flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnregisterDeviceNotification(IntPtr handle);

        [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(
            IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    }
}
