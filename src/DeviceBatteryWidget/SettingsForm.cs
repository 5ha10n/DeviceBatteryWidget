namespace DeviceBatteryWidget;

/// <summary>
/// 設定ウィンドウ。変更は即時反映され、閉じなくてもウィジェットに効く。
/// 保存は呼び出し側のコールバック（onChanged）で行う。
/// </summary>
internal sealed class SettingsForm : Form
{
    private readonly Settings _settings;
    private readonly Action _onChanged;
    private bool _loading = true;
    private DeviceListBox? _deviceList;

    /// <summary>
    /// 設定画面の機器一覧の1項目。チェック状態はこのオブジェクト自身が
    /// 持ち、並び替えで項目を付け替えても状態が付いて回る。
    /// </summary>
    private sealed class DeviceItem(string key, string label, bool isChecked)
    {
        public string Key { get; } = key;
        public string Label { get; } = label;
        public bool Checked { get; set; } = isChecked;
        public override string ToString() => Label;
    }

    public SettingsForm(Settings settings, Action onChanged)
    {
        _settings = settings;
        _onChanged = onChanged;

        Text = "DeviceBatteryWidget 設定";
        Icon = AppIcon.Load();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        // 設計時の基準DPI（96 = 100%）を明示する。明示しないと
        // 起動時のシステムDPIが基準になってしまい、スケーリングの
        // 異なるモニター（4K 150% / ウルトラワイド 100% 等）で
        // 開いたときにレイアウトの比率が崩れる。
        // PerMonitorV2 自体は Program.cs で有効化済み。
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        // サイズは論理ピクセル（100%換算）で指定し、実際の
        // スケーリングは AutoScale に任せる。作業領域（物理ピクセル）
        // と混ぜて計算すると、高DPI環境で高さを取りすぎる。
        // 動作セクションの2列チェックボックス（右列の
        // 「クリック透過（マウス操作を受け付けない）」が最長）が
        // スクロールバー表示時でも途切れない幅にする。
        // 画面に収まらない場合は OnLoad / OnDpiChanged で
        // 作業領域に合わせて縮める（中身はスクロールで対応）。
        ClientSize = new Size(620, 900);
        MinimumSize = new Size(560, 480);
        Font = new Font("Yu Gothic UI", 10f);

        // 閉じるボタンはスクロール領域の外（固定フッター）に置く。
        // スクロール内に入れると、TableLayoutPanel の下部余白が
        // スクロール範囲に数えられず、最下部までスクロールしても
        // ボタンが見切れてしまうため。
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(root);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            Padding = new Padding(20, 16, 20, 16),
            AutoScroll = true,
            Margin = new Padding(0),
        };
        layout.ColumnStyles.Add(
            new ColumnStyle(SizeType.Percent, 100f));
        root.Controls.Add(layout, 0, 0);

        AddSection(layout, "表示する機器（並び順）");
        AddDeviceList(layout);
        AddCheckBox(layout, "未接続の機器は非表示にする",
            settings.HideDisconnected, v => settings.HideDisconnected = v);

        AddSection(layout, "現在時刻");
        var clockMaster = AddCheckBox(layout,
            "現在時刻を表示する（初期値: オフ）",
            settings.ShowClock, v => settings.ShowClock = v);
        var clockSeconds = AddCheckBox(layout, "秒まで表示する",
            settings.ShowClockSeconds, v => settings.ShowClockSeconds = v,
            indent: true);
        // 時刻だけの文字サイズ。未指定（0）の間は残量行と同じサイズに
        // 追従するので、スライダーの初期位置は現在の実効サイズ。
        var clockFontSize = AddSlider(layout, "時刻の文字サイズ",
            settings.EffectiveClockFontSize, 8, 48, "px",
            v => settings.ClockFontSize = v);
        void UpdateClockControls()
        {
            clockSeconds.Enabled = clockMaster.Checked;
            clockFontSize.Enabled = clockMaster.Checked;
        }
        clockMaster.CheckedChanged += (_, _) => UpdateClockControls();
        UpdateClockControls();

        AddSection(layout, "CPU / GPU / メモリ使用率");
        var systemMaster = AddCheckBox(layout,
            "CPU/GPU/メモリ使用率を表示する（初期値: オフ）",
            settings.ShowSystemMonitor, v => settings.ShowSystemMonitor = v);
        var systemItems = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(20, 0, 0, 0),
            Padding = new Padding(0),
        };
        layout.Controls.Add(systemItems);
        var cpuBox = AddCheckBox(systemItems, "CPU", settings.ShowCpuUsage,
            v => settings.ShowCpuUsage = v);
        var gpuBox = AddCheckBox(systemItems, "GPU", settings.ShowGpuUsage,
            v => settings.ShowGpuUsage = v);
        var memoryBox = AddCheckBox(systemItems, "メモリ", settings.ShowMemoryUsage,
            v => settings.ShowMemoryUsage = v);
        var intervalRow = AddIntervalSelector(layout);
        void UpdateSystemControls()
        {
            var enabled = systemMaster.Checked;
            cpuBox.Enabled = enabled;
            gpuBox.Enabled = enabled;
            memoryBox.Enabled = enabled;
            intervalRow.Enabled = enabled;
        }

        systemMaster.CheckedChanged += (_, _) => UpdateSystemControls();
        UpdateSystemControls();

        AddSection(layout, "動作");
        var actionGrid = new TableLayoutPanel
        {
            ColumnCount = 2,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        // 右列のラベルの方が長いので、右を少し広く取る。
        actionGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45f));
        actionGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55f));
        layout.Controls.Add(actionGrid);
        AddCheckBox(actionGrid, "常に最前面に表示する", settings.AlwaysOnTop,
            v => settings.AlwaysOnTop = v);
        AddCheckBox(actionGrid, "クリック透過（マウス操作を受け付けない）",
            settings.ClickThrough, v => settings.ClickThrough = v);
        AddCheckBox(actionGrid, "Windows 起動時に自動起動する",
            settings.AutoStart, v =>
            {
                settings.AutoStart = v;
                settings.ApplyAutoStart();
            });
        AddCheckBox(actionGrid, "低残量を通知する", settings.NotifyLowBattery,
            v => settings.NotifyLowBattery = v);
        AddCheckBox(actionGrid, "起動時にアップデートを確認する",
            settings.CheckUpdatesOnStartup,
            v => settings.CheckUpdatesOnStartup = v);
        AddCheckBox(actionGrid, "残量履歴を記録する",
            settings.RecordBatteryHistory,
            v => settings.RecordBatteryHistory = v);
        AddCheckBox(actionGrid, "アップデートを自動で適用する",
            settings.AutoApplyUpdates,
            v => settings.AutoApplyUpdates = v);

        AddSlider(layout, "背景の不透明度", settings.OpacityPercent, 10, 100, "%",
            v => settings.OpacityPercent = v);
        AddSlider(layout, "文字サイズ", settings.FontSize, 10, 32, "px",
            v => settings.FontSize = v);
        AddSlider(layout, "低残量通知のしきい値", settings.LowBatteryThreshold, 5, 50, "%",
            v => settings.LowBatteryThreshold = v);

        var note = new Label
        {
            Text = "・ウィジェットはドラッグで移動、右下ドラッグでサイズ変更できます。\n" +
                   "・クリック透過中はトレイアイコンのメニューから操作してください。\n" +
                   "・設定は %AppData%\\DeviceBatteryWidget\\settings.json に保存されます。\n" +
                   "・自動アップデート適用時は、ダウンロード後に再起動します。",
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 72,
            ForeColor = Color.DimGray,
            Margin = new Padding(0, 12, 0, 0),
        };
        layout.Controls.Add(note);

        var version = new Label
        {
            Text = $"バージョン {UpdateChecker.CurrentVersionText}",
            AutoSize = true,
            ForeColor = Color.DimGray,
            Margin = new Padding(0, 12, 0, 0),
        };
        layout.Controls.Add(version);

        // スクロール最下部で最後の行（バージョン表示）が
        // 見切れないよう、余白分の空き行を末尾に入れる。
        // Padding の下部だけではスクロール範囲に数えられない。
        layout.Controls.Add(new Label
        {
            AutoSize = false,
            Height = 16,
            Margin = new Padding(0),
        });

        var footer = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
            Padding = new Padding(20, 10, 20, 14),
        };
        var close = new Button
        {
            Text = "閉じる",
            Width = 100,
            Height = 32,
            Margin = new Padding(0),
        };
        close.Click += (_, _) => Close();
        footer.Controls.Add(close);
        root.Controls.Add(footer, 0, 1);

        _loading = false;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ClampToWorkingArea(adjustLocation: true);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        // 別モニターへ移動してスケーリングが変わったとき、
        // 再スケール後のサイズが作業領域からはみ出さないようにする。
        // フッターは固定配置なので、縮めても閉じるボタンは切れない。
        base.OnDpiChanged(e);
        // ドラッグ中の移動を邪魔しないよう、位置は寄せず
        // サイズだけ作業領域に収める。
        ClampToWorkingArea(adjustLocation: false);
    }

    /// <summary>
    /// 表示先モニターの作業領域（タスクバーを除く範囲）に
    /// ウィンドウ全体が収まるよう、必要なら縮めて位置を寄せる。
    /// </summary>
    private void ClampToWorkingArea(bool adjustLocation)
    {
        var workingArea = Screen.FromControl(this).WorkingArea;
        var maxWidth = Math.Max(320, workingArea.Width - 16);
        var maxHeight = Math.Max(320, workingArea.Height - 16);
        if (Width <= maxWidth && Height <= maxHeight
            && (!adjustLocation || workingArea.Contains(Bounds)))
        {
            return;
        }

        // MinimumSize（スケール済み）が作業領域より大きい環境では、
        // 縮められるよう最小サイズの方を作業領域に合わせる。
        if (MinimumSize.Width > maxWidth || MinimumSize.Height > maxHeight)
        {
            MinimumSize = new Size(
                Math.Min(MinimumSize.Width, maxWidth),
                Math.Min(MinimumSize.Height, maxHeight));
        }

        Size = new Size(
            Math.Min(Width, maxWidth), Math.Min(Height, maxHeight));
        if (!adjustLocation)
        {
            return;
        }

        Location = new Point(
            Math.Clamp(Location.X, workingArea.Left,
                Math.Max(workingArea.Left, workingArea.Right - Width)),
            Math.Clamp(Location.Y, workingArea.Top,
                Math.Max(workingArea.Top, workingArea.Bottom - Height)));
    }

    /// <summary>機器キーから表示名・表示可否の読み書きを引く。</summary>
    private (string Label, bool Shown, Action<bool> Apply) DeviceBinding(string key)
        => key switch
        {
            "inzone" => ("INZONE Buds", _settings.ShowInzone,
                v => _settings.ShowInzone = v),
            "maya" => ("Maya X", _settings.ShowMayaX,
                v => _settings.ShowMayaX = v),
            "scimitar" => ("Scimitar", _settings.ShowScimitar,
                v => _settings.ShowScimitar = v),
            "rival3" => ("Rival 3 Wireless（実験的）", _settings.ShowRival3,
                v => _settings.ShowRival3 = v),
            "xbox" => ("Xbox コントローラー（実験的）", _settings.ShowXbox,
                v => _settings.ShowXbox = v),
            "dualsense" => ("DualSense / PS5", _settings.ShowDualSense,
                v => _settings.ShowDualSense = v),
            _ => ("Bluetooth機器", _settings.ShowBluetooth,
                v => _settings.ShowBluetooth = v),
        };

    /// <summary>
    /// 表示する機器の一覧。チェックで表示・非表示を切り替え、
    /// 項目をドラッグ＆ドロップして並び順を変える。どちらも即時反映される。
    /// チェックボックス部分のクリックは表示切替だけを行い、ドラッグは
    /// 項目本文から少し動かしたときにだけ始まる（誤操作防止）。
    /// Bluetooth 機器は複数台でもこの位置にまとめて表示される。
    /// </summary>
    private void AddDeviceList(TableLayoutPanel layout)
    {
        var hint = new Label
        {
            Text = "チェックで表示／非表示、項目をドラッグで並び替えできます。" +
                   "Bluetooth機器はまとめてその位置に表示されます。",
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 40,
            ForeColor = Color.DimGray,
            Margin = new Padding(0, 2, 0, 4),
        };
        layout.Controls.Add(hint);

        _deviceList = new DeviceListBox
        {
            Dock = DockStyle.Fill,
            Height = 176,
            IntegralHeight = false,
            // チェックボックスと挿入位置の線を描くため自前描画にする。
            // CheckedListBox は使わない（標準のチェック切替動作が
            // ドラッグ並び替えと競合し、誤トグルの原因になるため）。
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = 24,
            Margin = new Padding(0, 0, 0, 4),
        };
        foreach (var key in _settings.NormalizedDeviceOrder())
        {
            var (label, shown, _) = DeviceBinding(key);
            _deviceList.Items.Add(new DeviceItem(key, label, shown));
        }

        _deviceList.ItemCheckChanged += item =>
        {
            if (_loading)
            {
                return;
            }

            DeviceBinding(item.Key).Apply(item.Checked);
            _onChanged();
        };
        _deviceList.OrderChanged += () =>
        {
            if (_loading)
            {
                return;
            }

            _settings.DeviceOrder = _deviceList.Items
                .Cast<DeviceItem>().Select(i => i.Key).ToList();
            _onChanged();
        };
        layout.Controls.Add(_deviceList);

        if (_deviceList.Items.Count > 0)
        {
            _deviceList.SelectedIndex = 0;
        }
    }

    private static void AddSection(TableLayoutPanel layout, string text)
    {
        var label = new Label
        {
            Text = text,
            AutoSize = true,
            Font = new Font("Yu Gothic UI", 10f, FontStyle.Bold),
            Margin = new Padding(0, 12, 0, 2),
        };
        layout.Controls.Add(label);
    }

    private CheckBox AddCheckBox(Control layout, string text, bool value,
        Action<bool> apply, bool indent = false)
    {
        var box = new CheckBox
        {
            Text = text,
            Checked = value,
            AutoSize = true,
            Margin = new Padding(indent ? 20 : 0, 4, 16, 4),
        };
        box.CheckedChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            apply(box.Checked);
            _onChanged();
        };
        layout.Controls.Add(box);
        return box;
    }

    /// <summary>使用率の更新間隔（1秒 / 2秒 / 5秒）の選択行。</summary>
    private Control AddIntervalSelector(TableLayoutPanel layout)
    {
        var row = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            Margin = new Padding(20, 4, 0, 4),
            Padding = new Padding(0),
        };
        row.Controls.Add(new Label
        {
            Text = "更新間隔:",
            AutoSize = true,
            Margin = new Padding(0, 4, 6, 0),
        });
        var combo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 90,
        };
        combo.Items.AddRange(new object[] { "1秒", "2秒", "5秒" });
        combo.SelectedIndex = _settings.SystemMonitorIntervalSeconds switch
        {
            1 => 0,
            5 => 2,
            _ => 1,
        };
        combo.SelectedIndexChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            _settings.SystemMonitorIntervalSeconds =
                combo.SelectedIndex switch { 0 => 1, 2 => 5, _ => 2 };
            _onChanged();
        };
        row.Controls.Add(combo);
        layout.Controls.Add(row);
        return row;
    }

    private Control AddSlider(TableLayoutPanel layout, string label, int value,
        int min, int max, string unit, Action<int> apply)
    {
        var row = new TableLayoutPanel
        {
            ColumnCount = 2,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 8, 0, 0),
            Padding = new Padding(0),
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200f));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        var caption = new Label
        {
            Text = $"{label}: {value}{unit}",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 10, 8, 0),
        };
        var slider = new TrackBar
        {
            Minimum = min,
            Maximum = max,
            Value = Math.Clamp(value, min, max),
            TickFrequency = Math.Max(1, (max - min) / 10),
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
        };
        slider.ValueChanged += (_, _) =>
        {
            caption.Text = $"{label}: {slider.Value}{unit}";
            if (_loading)
            {
                return;
            }

            apply(slider.Value);
            _onChanged();
        };
        row.Controls.Add(caption);
        row.Controls.Add(slider);
        layout.Controls.Add(row);
        return row;
    }

    /// <summary>
    /// 機器一覧用の自前描画 ListBox。
    ///
    /// CheckedListBox は使わない。その標準動作（選択済み項目の再クリックで
    /// チェック切替など）がドラッグ並び替えと競合し、ドラッグのたびに
    /// チェックが誤って切り替わったり、並び替えが不安定になったりするため。
    /// ここでは左ボタンの押下・移動・解放をすべて自前で処理し、
    /// チェック切替は「チェックボックス部分で押して、動かさずに離した」
    /// ときだけ、並び替えは「項目本文から一定以上ドラッグして離した」
    /// ときだけ行う。チェック状態は項目オブジェクトが持つので、
    /// 並び替えで項目を付け替えても状態は変わらない。
    /// </summary>
    private sealed class DeviceListBox : ListBox
    {
        /// <summary>チェック状態が切り替わった項目。</summary>
        public event Action<DeviceItem>? ItemCheckChanged;

        /// <summary>並び順が変わった（ドラッグまたは Alt+↑↓）。</summary>
        public event Action? OrderChanged;

        private int _downIndex = -1;
        private Point _downPoint;
        private bool _downOnCheckBox;
        private bool _dragging;
        private bool _cancelled;
        private int _dropIndex = -1; // 挿入位置（0〜項目数）

        // チェックボックスの描画位置（項目の左端から）と当たり判定の右端。
        private const int CheckBoxLeft = 4;
        private int CheckBoxRight
        {
            get
            {
                using var graphics = CreateGraphics();
                var glyph = CheckBoxRenderer.GetGlyphSize(
                    graphics,
                    System.Windows.Forms.VisualStyles.CheckBoxState
                        .UncheckedNormal);
                // グリフの右に少し余白を持たせた範囲を当たり判定にする。
                return CheckBoxLeft + glyph.Width + 6;
            }
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= Items.Count
                || Items[e.Index] is not DeviceItem item)
            {
                return;
            }

            var selected = (e.State & DrawItemState.Selected) != 0;
            using (var back = new SolidBrush(selected
                       ? SystemColors.Highlight
                       : BackColor))
            {
                e.Graphics.FillRectangle(back, e.Bounds);
            }

            var checkState = item.Checked
                ? System.Windows.Forms.VisualStyles.CheckBoxState.CheckedNormal
                : System.Windows.Forms.VisualStyles.CheckBoxState
                    .UncheckedNormal;
            var glyphSize = CheckBoxRenderer.GetGlyphSize(
                e.Graphics, checkState);
            var checkLocation = new Point(
                e.Bounds.X + CheckBoxLeft,
                e.Bounds.Y + (e.Bounds.Height - glyphSize.Height) / 2);
            CheckBoxRenderer.DrawCheckBox(
                e.Graphics, checkLocation, checkState);

            var textX = e.Bounds.X + CheckBoxLeft + glyphSize.Width + 6;
            TextRenderer.DrawText(
                e.Graphics,
                item.Label,
                Font,
                new Rectangle(
                    textX, e.Bounds.Y,
                    Math.Max(0, e.Bounds.Right - textX - 4), e.Bounds.Height),
                selected ? SystemColors.HighlightText : ForeColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.EndEllipsis);

            // ドラッグ中の挿入位置に線を引く（末尾は最終項目の下）。
            if (_dragging && _dropIndex >= 0)
            {
                int? lineY = null;
                if (_dropIndex == e.Index)
                {
                    lineY = e.Bounds.Top;
                }
                else if (_dropIndex == Items.Count
                         && e.Index == Items.Count - 1)
                {
                    lineY = e.Bounds.Bottom - 2;
                }

                if (lineY is { } y)
                {
                    using var pen = new Pen(Color.FromArgb(80, 160, 255), 2f);
                    e.Graphics.DrawLine(
                        pen, e.Bounds.Left + 2, y, e.Bounds.Right - 2, y);
                }
            }

            e.DrawFocusRectangle();
        }

        protected override void WndProc(ref Message m)
        {
            const int wmLButtonDown = 0x0201;
            const int wmLButtonUp = 0x0202;
            const int wmLButtonDoubleClick = 0x0203;
            const int wmCaptureChanged = 0x0215;
            switch (m.Msg)
            {
                case wmLButtonDown:
                    // 標準処理（選択やドラッグ選択）には渡さず自前で扱う。
                    Focus();
                    OnLeftButtonDown(PointFromLParam(m.LParam));
                    return;
                case wmLButtonUp:
                    OnLeftButtonUp(PointFromLParam(m.LParam));
                    return;
                case wmLButtonDoubleClick:
                    // ダブルクリックは通常の押下として扱う
                    // （チェックボックスの2回目は元に戻る、本文は選択のみ）。
                    Focus();
                    OnLeftButtonDown(PointFromLParam(m.LParam));
                    return;
                case wmCaptureChanged:
                    // キャプチャを失ったらドラッグは取消扱いにして状態を戻す。
                    if (_downIndex >= 0)
                    {
                        ResetDragState();
                        Invalidate();
                    }

                    break;
            }

            base.WndProc(ref m);
        }

        private static Point PointFromLParam(IntPtr lParam)
        {
            var value = lParam.ToInt64();
            return new Point((short)(value & 0xFFFF),
                (short)((value >> 16) & 0xFFFF));
        }

        private void OnLeftButtonDown(Point location)
        {
            ResetDragState();
            var index = IndexFromPoint(location);
            if (index < 0)
            {
                return;
            }

            _downIndex = index;
            _downPoint = location;
            _downOnCheckBox = location.X < CheckBoxRight;
            SelectedIndex = index;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_downIndex < 0 || _cancelled
                || e.Button != MouseButtons.Left)
            {
                base.OnMouseMove(e);
                return;
            }

            if (!_dragging)
            {
                // チェックボックスから始めたドラッグでは並び替えない
                // （チェック切替のつもりの操作と区別するため）。
                // 小さな移動でも始めない（クリック選択と区別するため）。
                var dragSize = SystemInformation.DragSize;
                if (_downOnCheckBox
                    || (Math.Abs(e.X - _downPoint.X) < dragSize.Width
                        && Math.Abs(e.Y - _downPoint.Y) < dragSize.Height))
                {
                    return;
                }

                _dragging = true;
                Cursor = Cursors.SizeAll;
            }

            var drop = DropIndexFromPoint(e.Location);
            if (drop != _dropIndex)
            {
                _dropIndex = drop;
                Invalidate();
            }
        }

        private void OnLeftButtonUp(Point location)
        {
            var downIndex = _downIndex;
            var wasDragging = _dragging;
            var cancelled = _cancelled;
            var drop = _dropIndex;
            var downOnCheckBox = _downOnCheckBox;
            // Capture を外すと WM_CAPTURECHANGED が来るが、状態は
            // ここで控えた値で処理し、ResetDragState 済みなら無害。
            ResetDragState();
            Capture = false;
            if (downIndex < 0 || cancelled)
            {
                Invalidate();
                return;
            }

            if (wasDragging)
            {
                // 自分を抜いた後の位置に直す。同じ場所への
                // ドロップ（自分の上下どちらでも）は何もしない。
                var target = drop > downIndex ? drop - 1 : drop;
                if (target >= 0 && target != downIndex)
                {
                    MoveItem(downIndex, target);
                }
                else
                {
                    Invalidate();
                }

                return;
            }

            // チェック切替は、チェックボックス部分で押して、
            // 同じ項目のチェックボックス部分で離したときだけ。
            if (downOnCheckBox
                && location.X < CheckBoxRight
                && IndexFromPoint(location) == downIndex
                && Items[downIndex] is DeviceItem item)
            {
                item.Checked = !item.Checked;
                Invalidate();
                ItemCheckChanged?.Invoke(item);
            }
        }

        /// <summary>マウス位置から挿入位置（0〜項目数）を求める。</summary>
        private int DropIndexFromPoint(Point location)
        {
            if (Items.Count == 0)
            {
                return 0;
            }

            // 項目の範囲外（上下）でも Y 座標だけで決める。
            // IndexFromPoint は空き領域で -1 になるため使わない。
            var first = GetItemRectangle(0);
            if (location.Y < first.Top)
            {
                return 0;
            }

            for (var i = 0; i < Items.Count; i++)
            {
                var bounds = GetItemRectangle(i);
                if (location.Y < bounds.Top + bounds.Height / 2)
                {
                    return i;
                }
            }

            return Items.Count;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape && _downIndex >= 0)
            {
                // ドラッグ取消。ボタンが離されるまで何も起こさない。
                _cancelled = true;
                _dragging = false;
                _dropIndex = -1;
                Cursor = Cursors.Default;
                Invalidate();
                e.Handled = true;
                return;
            }

            // キーボードでも並び替えられるように Alt+↑↓ を残す。
            if (e.Alt && e.KeyCode is Keys.Up or Keys.Down)
            {
                var index = SelectedIndex;
                var target = index + (e.KeyCode == Keys.Up ? -1 : 1);
                if (index >= 0 && target >= 0 && target < Items.Count)
                {
                    MoveItem(index, target);
                }

                e.Handled = true;
                return;
            }

            // Space で選択項目のチェックを切り替える。
            if (e.KeyCode == Keys.Space && SelectedIndex >= 0
                && Items[SelectedIndex] is DeviceItem item)
            {
                item.Checked = !item.Checked;
                Invalidate();
                ItemCheckChanged?.Invoke(item);
                e.Handled = true;
                return;
            }

            base.OnKeyDown(e);
        }

        private void ResetDragState()
        {
            _downIndex = -1;
            _downOnCheckBox = false;
            _dragging = false;
            _cancelled = false;
            _dropIndex = -1;
            Cursor = Cursors.Default;
        }

        /// <summary>
        /// 項目を from から target へ移す。チェック状態は項目
        /// オブジェクトが持つため、付け替えで変わることはない。
        /// </summary>
        private void MoveItem(int from, int target)
        {
            var item = Items[from];
            Items.RemoveAt(from);
            Items.Insert(target, item);
            SelectedIndex = target;
            Invalidate();
            OrderChanged?.Invoke();
        }
    }

}
