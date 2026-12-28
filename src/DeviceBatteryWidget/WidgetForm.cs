using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DeviceBatteryWidget;

/// <summary>
/// デスクトップ上の半透明バッテリーウィジェット（機器ごとに最大3行、表示は設定で選択可）。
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
    private readonly CancellationTokenSource _cts = new();
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _menuShowHide;
    private readonly ToolStripMenuItem _menuTopMost;
    private readonly ToolStripMenuItem _menuClickThrough;
    private readonly Dictionary<string, bool> _lowNotified = new();
    private readonly System.Windows.Forms.Timer _pollTimer = new();

    // 機器ごとの表示行。表示するかどうかは設定（ShowInzone 等）で決まる。
    private (string Text, Color Color) _inzoneLine = ("INZONE  取得中…", Color.Gray);
    private (string Text, Color Color) _mayaLine = ("Maya X  取得中…", Color.Gray);
    private (string Text, Color Color) _scimitarLine = ("Scimitar  取得中…", Color.Gray);

    // 前回の表示行数。行数が変わったときだけ高さを増減するために覚えておく。
    private int _lastVisibleRowCount;

    private bool _polling;
    private bool _firstPollDone;
    private bool _exiting;
    private SettingsForm? _settingsForm;

    public WidgetForm(Settings settings, bool noPoll = false)
    {
        _settings = settings;
        _noPoll = noPoll;
        if (noPoll)
        {
            _inzoneLine = ("INZONE  取得停止中", Color.Gray);
            _mayaLine = ("Maya X  取得停止中", Color.Gray);
            _scimitarLine = ("Scimitar  取得停止中", Color.Gray);
        }

        _lastVisibleRowCount = VisibleRowCount();

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        MinimumSize = new Size(180, 70);
        Size = new Size(settings.Width, settings.Height);
        Location = InitialLocation(settings);
        TopMost = settings.AlwaysOnTop;
        Text = "DeviceBatteryWidget";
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
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_menuTopMost);
        _menu.Items.Add(_menuClickThrough);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("設定…", null, (_, _) => OpenSettings()));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("終了", null, (_, _) => ExitApp()));
        _menu.Opening += (_, _) =>
        {
            _menuShowHide.Text = Visible ? "隠す" : "表示する";
            _menuTopMost.Checked = _settings.AlwaysOnTop;
            _menuClickThrough.Checked = _settings.ClickThrough;
        };

        _tray = new NotifyIcon
        {
            Icon = CreateTrayIcon(),
            Text = "DeviceBatteryWidget",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _tray.DoubleClick += (_, _) => ToggleVisible();
        Log.Info("トレイアイコンを作成しました");

        // 残量取得は UI スレッドのタイマーから始める。
        // コンストラクタ（メッセージループ開始前）で非同期処理を始めると
        // 継続が UI スレッドに戻らず、描画やトレイ更新が別スレッドから
        // 行われて不安定になるため、ここでは開始しない。
        _pollTimer.Interval = 800; // 初回は少し待ってから
        _pollTimer.Tick += OnPollTimerTick;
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
        AdjustHeightForRowCount();
        Invalidate();
    }

    /// <summary>設定で表示する機器の数（0〜3）。</summary>
    private int VisibleRowCount() =>
        (_settings.ShowInzone ? 1 : 0) +
        (_settings.ShowMayaX ? 1 : 0) +
        (_settings.ShowScimitar ? 1 : 0);

    /// <summary>
    /// 表示行数が変わったときだけ、増減した行数ぶん高さを調整する。
    /// 手動リサイズした大きさ自体は尊重し、それ以外のときは触らない。
    /// 全機器オフのときはプレースホルダー1行ぶんとして数える。
    /// </summary>
    private void AdjustHeightForRowCount()
    {
        var rows = Math.Max(1, VisibleRowCount());
        var delta = rows - Math.Max(1, _lastVisibleRowCount);
        _lastVisibleRowCount = VisibleRowCount();
        if (delta == 0)
        {
            return;
        }

        var lineHeight = (int)Math.Round(_settings.FontSize * 1.45f);
        Height = Math.Clamp(Height + delta * lineHeight, MinimumSize.Height, 600);
        _settings.Height = Height;
    }

    /// <summary>実際に描く行の一覧。全機器オフなら案内1行だけ返す。</summary>
    private List<(string Text, Color Color)> VisibleLines()
    {
        var lines = new List<(string Text, Color Color)>();
        if (_settings.ShowInzone)
        {
            lines.Add(_inzoneLine);
        }

        if (_settings.ShowMayaX)
        {
            lines.Add(_mayaLine);
        }

        if (_settings.ShowScimitar)
        {
            lines.Add(_scimitarLine);
        }

        if (lines.Count == 0)
        {
            lines.Add(("表示する機器が選ばれていません", Color.Gray));
        }

        return lines;
    }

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
        });
        _settingsForm.Show();
    }

    private void ExitApp()
    {
        Log.Info("終了メニューが選択されました");
        _exiting = true;
        PersistBounds();
        _settings.Visible = Visible;
        _settings.Save();
        _pollTimer.Stop();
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
            _menu.Show(Cursor.Position);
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

    protected override void WndProc(ref Message m)
    {
        const int wmNcHitTest = 0x0084;
        const int wmNcRButtonUp = 0x00A5;
        const int wmExitSizeMove = 0x0232;
        const int htTransparent = -1;
        const int htCaption = 2;
        const int htBottomRight = 17;

        switch (m.Msg)
        {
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
                _menu.Show(Cursor.Position);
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
        var lines = VisibleLines();
        var lineHeight = _settings.FontSize * 1.45f;
        var totalHeight = lineHeight * lines.Count;
        var y = Math.Max(4f, (Height - totalHeight) / 2f);
        foreach (var (text, color) in lines)
        {
            using var brush = new SolidBrush(color);
            g.DrawString(text, font, brush, 12f, y);
            y += lineHeight;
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

    private static Icon CreateTrayIcon()
    {
        try
        {
            using var bitmap = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using var body = new Pen(Color.White, 2.5f);
                using var fill = new SolidBrush(Color.FromArgb(80, 200, 120));
                g.DrawRectangle(body, 3, 10, 22, 13);
                g.FillRectangle(fill, 5, 12, 14, 9);
                g.FillRectangle(Brushes.White, 26, 14, 3, 5);
            }

            var hIcon = bitmap.GetHicon();
            try
            {
                using var tmp = Icon.FromHandle(hIcon);
                return (Icon)tmp.Clone();
            }
            finally
            {
                Native.DestroyIcon(hIcon);
            }
        }
        catch (Exception ex)
        {
            Log.Info("トレイアイコン作成に失敗、標準アイコンで代替: " + ex.Message);
            return (Icon)SystemIcons.Application.Clone();
        }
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

    private async Task PollNowAsync()
    {
        if (_polling || _exiting)
        {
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

            InzoneReading inzone;
            try
            {
                inzone = await _inzone.PollAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Info("INZONE 取得エラー: " + ex);
                inzone = new InzoneReading { Error = ex.Message };
            }

            if (first)
            {
                Log.Info($"INZONE 取得完了: L={inzone.Left} R={inzone.Right} Case={inzone.Case} " +
                         $"送信機={(inzone.TransmitterFound ? "あり" : "なし")}");
            }

            var maya = await Task.Run(() => SafePoll(_maya.Poll, "Maya X"), _cts.Token);
            if (first)
            {
                Log.Info($"Maya X 取得完了: {maya.Percent}% 充電={maya.Charging}");
            }

            var scimitar = await Task.Run(() => SafePoll(_scimitar.Poll, "Scimitar"), _cts.Token);
            if (first)
            {
                Log.Info($"Scimitar 取得完了: {scimitar.Percent}% 充電={scimitar.Charging}");
            }

            // ここは UI スレッド（タイマー／メニューから開始した await の継続）。
            _inzoneLine = FormatInzone(inzone);
            _mayaLine = FormatMouse("Maya X", maya);
            _scimitarLine = FormatMouse("Scimitar", scimitar);
            Invalidate();
            UpdateTrayText(inzone, maya, scimitar);
            CheckLowBattery(inzone, maya, scimitar);
            if (first)
            {
                Log.Info("初回の残量取得が完了し、表示を更新しました");
            }

            Log.Debug($"INZONE L={inzone.Left} R={inzone.Right} Case={inzone.Case} / " +
                      $"Maya={maya.Percent} / Scimitar={scimitar.Percent}");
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

    private static (string, Color) FormatInzone(InzoneReading r)
    {
        if (!r.HasValue)
        {
            return r.TransmitterFound
                ? ("INZONE  取得待ち…", Color.Gray)
                : ("INZONE  未接続", Color.Gray);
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

    private void UpdateTrayText(InzoneReading inzone, MouseReading maya, MouseReading scimitar)
    {
        static string Fmt(int? v) => v is { } n ? $"{n}%" : "--";
        var parts = new List<string>();
        if (_settings.ShowInzone)
        {
            parts.Add($"INZONE L{Fmt(inzone.Left)} R{Fmt(inzone.Right)}");
        }

        if (_settings.ShowMayaX)
        {
            parts.Add($"Maya {Fmt(maya.Percent)}");
        }

        if (_settings.ShowScimitar)
        {
            parts.Add($"Scimitar {Fmt(scimitar.Percent)}");
        }

        var text = parts.Count > 0 ? string.Join(" / ", parts) : "DeviceBatteryWidget";
        _tray.Text = text.Length <= 63 ? text : text[..63];
    }

    /// <summary>
    /// 低残量通知。しきい値以下になったら1回だけバルーン通知し、
    /// 充電開始またはしきい値を上回るまで再通知しない。
    /// </summary>
    private void CheckLowBattery(InzoneReading inzone, MouseReading maya, MouseReading scimitar)
    {
        if (!_settings.NotifyLowBattery)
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
        // 非表示の機器は通知しない（表示を戻せば次回から対象になる）。
        if (_settings.ShowInzone)
        {
            CheckOne("INZONE Buds", inzoneMin, charging: false);
        }

        if (_settings.ShowMayaX)
        {
            CheckOne("Maya X", maya.Percent, maya.Charging || maya.Full);
        }

        if (_settings.ShowScimitar)
        {
            CheckOne("Scimitar", scimitar.Percent, scimitar.Charging || scimitar.Full);
        }
    }

    private void CheckOne(string name, int? percent, bool charging)
    {
        if (percent is not { } value)
        {
            return;
        }

        if (charging || value > _settings.LowBatteryThreshold)
        {
            _lowNotified[name] = false;
            return;
        }

        if (_lowNotified.TryGetValue(name, out var notified) && notified)
        {
            return;
        }

        _lowNotified[name] = true;
        _tray.ShowBalloonTip(8000, "バッテリー残量低下",
            $"{name} の残量が {value}% です。充電をおすすめします。",
            ToolTipIcon.Warning);
        Log.Info($"低残量通知: {name} {value}%");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pollTimer.Dispose();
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

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);
    }
}
