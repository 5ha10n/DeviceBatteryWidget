using System.Text.Json;
using Microsoft.Win32;

namespace DeviceBatteryWidget;

/// <summary>
/// ウィジェットの設定。%AppData%\DeviceBatteryWidget\settings.json に保存する。
/// exe の置き場所に依存しないので、publish フォルダを移動しても設定が残る。
/// </summary>
internal sealed class Settings
{
    /// <summary>常に最前面（既定 ON、設定で切替可）。</summary>
    public bool AlwaysOnTop { get; set; } = true;

    /// <summary>クリック透過（ゲーム操作の邪魔をしない）。切替はトレイメニューからも可能。</summary>
    public bool ClickThrough { get; set; }

    /// <summary>ウィンドウの不透明度（%）。実効値は 30〜99% に丸める（見失い防止とクリック透過のため）。</summary>
    public int OpacityPercent { get; set; } = 85;

    /// <summary>文字サイズ（px）。</summary>
    public int FontSize { get; set; } = 16;

    /// <summary>Windows 起動時の自動起動（HKCU Run キー）。</summary>
    public bool AutoStart { get; set; }

    /// <summary>INZONE Buds の行を表示するか（既定 ON）。</summary>
    public bool ShowInzone { get; set; } = true;

    /// <summary>Maya X の行を表示するか（既定 ON）。</summary>
    public bool ShowMayaX { get; set; } = true;

    /// <summary>Scimitar の行を表示するか（既定 ON）。</summary>
    public bool ShowScimitar { get; set; } = true;

    /// <summary>
    /// Rival 3 Wireless の行を表示するか（実験的対応・実機未検証のため既定 OFF）。
    /// オフの間は機器への問い合わせ自体を行わない。
    /// </summary>
    public bool ShowRival3 { get; set; }

    /// <summary>
    /// Xbox コントローラーの行を表示するか（実験的対応・実機未検証のため既定 OFF）。
    /// オフの間は問い合わせ自体を行わない。
    /// </summary>
    public bool ShowXbox { get; set; }

    /// <summary>
    /// DualSense（PS5コントローラー）の行を表示するか
    /// （実験的対応・実機未検証のため既定 OFF）。
    /// オフの間は機器への問い合わせ自体を行わない。
    /// </summary>
    public bool ShowDualSense { get; set; }

    /// <summary>
    /// Bluetooth 機器の行を表示するか（実験的対応・実機未検証のため既定 OFF）。
    /// Windows に残量を報告している機器が、見つかった分だけ行になる。
    /// オフの間は列挙自体を行わない。
    /// </summary>
    public bool ShowBluetooth { get; set; }

    /// <summary>低残量通知を使うか。</summary>
    public bool NotifyLowBattery { get; set; } = true;

    /// <summary>低残量通知のしきい値（%）。この値以下になったら1回だけ通知する。</summary>
    public int LowBatteryThreshold { get; set; } = 20;

    /// <summary>
    /// 起動時に新しいバージョンが公開されていないか確認するか（既定 ON）。
    /// 確認は GitHub の最新リリース情報への問い合わせのみで、
    /// 自動ダウンロードはしない。手動確認はメニューからいつでも可能。
    /// </summary>
    public bool CheckUpdatesOnStartup { get; set; } = true;

    /// <summary>
    /// 既に通知した新しいバージョン（"1.3.0" 形式）。
    /// 同じバージョンで起動のたびに通知しないための記録。
    /// </summary>
    public string? LastNotifiedUpdateVersion { get; set; }

    // ウィンドウ位置・サイズ（null のときは初回起動として右下に置く）
    public int? Left { get; set; }
    public int? Top { get; set; }
    public int Width { get; set; } = 320;
    public int Height { get; set; } = 118;

    /// <summary>表示状態の記録。起動時は常に出すため、次回起動の表示可否には使わない。</summary>
    public bool Visible { get; set; } = true;

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DeviceBatteryWidget", "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<Settings>(json);
                if (loaded is not null)
                {
                    loaded.Clamp();
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Info("設定の読み込みに失敗（既定値で起動）: " + ex.Message);
        }

        return new Settings();
    }

    public void Save()
    {
        try
        {
            Clamp();
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var json = JsonSerializer.Serialize(this,
                new JsonSerializerOptions { WriteIndented = true });
            // 書き込み途中の破損を避けるため一時ファイル経由で置き換える
            var tmp = SettingsPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, SettingsPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Info("設定の保存に失敗: " + ex.Message);
        }
    }

    private void Clamp()
    {
        OpacityPercent = Math.Clamp(OpacityPercent, 5, 100);
        FontSize = Math.Clamp(FontSize, 10, 40);
        LowBatteryThreshold = Math.Clamp(LowBatteryThreshold, 5, 50);
        Width = Math.Clamp(Width, 180, 1200);
        Height = Math.Clamp(Height, 70, 600);
    }

    /// <summary>
    /// 自動起動（HKCU\...\Run）を現在の AutoStart 設定に合わせる。
    /// ユーザーが設定でオンにしたときだけ登録し、オフで削除する。
    /// </summary>
    public void ApplyAutoStart()
    {
        const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string valueName = "DeviceBatteryWidget";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: true);
            if (key is null)
            {
                return;
            }

            if (AutoStart)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    key.SetValue(valueName, $"\"{exe}\"");
                }
            }
            else
            {
                key.DeleteValue(valueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Log.Info("自動起動設定の反映に失敗: " + ex.Message);
        }
    }
}
