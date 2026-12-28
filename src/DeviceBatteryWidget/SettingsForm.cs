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

    public SettingsForm(Settings settings, Action onChanged)
    {
        _settings = settings;
        _onChanged = onChanged;

        Text = "DeviceBatteryWidget 設定";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(360, 720);
        Font = new Font("Yu Gothic UI", 10f);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            Padding = new Padding(16),
            AutoScroll = true,
        };
        Controls.Add(layout);

        AddSection(layout, "表示する機器");
        AddCheckBox(layout, "INZONE Buds", settings.ShowInzone,
            v => settings.ShowInzone = v);
        AddCheckBox(layout, "Maya X", settings.ShowMayaX,
            v => settings.ShowMayaX = v);
        AddCheckBox(layout, "Scimitar", settings.ShowScimitar,
            v => settings.ShowScimitar = v);
        AddCheckBox(layout, "Rival 3 Wireless（実験的）", settings.ShowRival3,
            v => settings.ShowRival3 = v);
        AddCheckBox(layout, "Xbox コントローラー（実験的）", settings.ShowXbox,
            v => settings.ShowXbox = v);
        AddCheckBox(layout, "DualSense / PS5（実験的）", settings.ShowDualSense,
            v => settings.ShowDualSense = v);
        AddCheckBox(layout, "Bluetooth機器（実験的）", settings.ShowBluetooth,
            v => settings.ShowBluetooth = v);

        AddSection(layout, "動作");
        AddCheckBox(layout, "常に最前面に表示する", settings.AlwaysOnTop,
            v => settings.AlwaysOnTop = v);
        AddCheckBox(layout, "クリック透過（マウス操作を受け付けない）",
            settings.ClickThrough, v => settings.ClickThrough = v);
        AddCheckBox(layout, "Windows 起動時に自動起動する",
            settings.AutoStart, v =>
            {
                settings.AutoStart = v;
                settings.ApplyAutoStart();
            });
        AddCheckBox(layout, "低残量を通知する", settings.NotifyLowBattery,
            v => settings.NotifyLowBattery = v);
        AddCheckBox(layout, "起動時にアップデートを確認する",
            settings.CheckUpdatesOnStartup,
            v => settings.CheckUpdatesOnStartup = v);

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
                   "・設定は %AppData%\\DeviceBatteryWidget\\settings.json に保存されます。",
            AutoSize = true,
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

        var close = new Button
        {
            Text = "閉じる",
            Width = 100,
            Margin = new Padding(0, 16, 0, 0),
        };
        close.Click += (_, _) => Close();
        layout.Controls.Add(close);

        _loading = false;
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

    private void AddCheckBox(TableLayoutPanel layout, string text, bool value,
        Action<bool> apply)
    {
        var box = new CheckBox
        {
            Text = text,
            Checked = value,
            AutoSize = true,
            Margin = new Padding(0, 4, 0, 4),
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
    }

    private void AddSlider(TableLayoutPanel layout, string label, int value,
        int min, int max, string unit, Action<int> apply)
    {
        var caption = new Label
        {
            Text = $"{label}: {value}{unit}",
            AutoSize = true,
            Margin = new Padding(0, 12, 0, 0),
        };
        var slider = new TrackBar
        {
            Minimum = min,
            Maximum = max,
            Value = Math.Clamp(value, min, max),
            TickFrequency = Math.Max(1, (max - min) / 10),
            Width = 300,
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
        layout.Controls.Add(caption);
        layout.Controls.Add(slider);
    }
}
