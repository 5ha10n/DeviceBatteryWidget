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
    /// DualSense（PS5コントローラー）の行を表示するか（既定 OFF）。
    /// 有線接続では実機確認済み（Bluetooth 接続は未確認）。
    /// オフの間は機器への問い合わせ自体を行わない。
    /// </summary>
    public bool ShowDualSense { get; set; }

    /// <summary>
    /// Bluetooth 機器の行を表示するか（実機確認済みのため既定 ON。
    /// 既存の設定ファイルがある場合はその選択が優先される）。
    /// Windows に残量を報告している接続中の機器が、見つかった分だけ行になる。
    /// オフの間は列挙自体を行わない。
    /// </summary>
    public bool ShowBluetooth { get; set; } = true;

    /// <summary>機器のキーと既定の並び順。設定画面の並び替えで使う。</summary>
    public static readonly string[] DefaultDeviceOrder =
        { "inzone", "maya", "scimitar", "rival3", "xbox", "dualsense", "bluetooth" };

    /// <summary>
    /// 機器の行の並び順（キーの一覧）。表示・非表示は上の Show〜 で決まり、
    /// ここは順序だけを持つ。Bluetooth 機器はこの位置にまとめて出る。
    /// 旧バージョンの設定ファイルには無いため、その場合は既定の順序になる。
    /// </summary>
    public List<string>? DeviceOrder { get; set; }

    /// <summary>
    /// 並び順を正規化して返す。未知のキーと重複を取り除き、
    /// 足りない機器は既定の順序で末尾に補う
    /// （将来機器が増えても古い設定ファイルで壊れないため）。
    /// </summary>
    public IReadOnlyList<string> NormalizedDeviceOrder()
    {
        var result = new List<string>();
        if (DeviceOrder is not null)
        {
            foreach (var key in DeviceOrder)
            {
                if (DefaultDeviceOrder.Contains(key) && !result.Contains(key))
                {
                    result.Add(key);
                }
            }
        }

        foreach (var key in DefaultDeviceOrder)
        {
            if (!result.Contains(key))
            {
                result.Add(key);
            }
        }

        return result;
    }

    /// <summary>
    /// 未接続の機器の行を隠すか（既定 ON）。
    /// 接続して残量が取れた機器だけ行が出て、切断すると行が消える。
    /// オフにすると未接続の機器も「未接続」の行として表示する。
    /// 隠れている間も取得は続けるので、接続すれば次の取得で現れる。
    /// </summary>
    public bool HideDisconnected { get; set; } = true;

    /// <summary>
    /// 現在時刻を残量行の一番上に表示するか。
    /// 既定 OFF（既存ユーザーの見た目を変えないため）。
    /// </summary>
    public bool ShowClock { get; set; }

    /// <summary>現在時刻に秒まで表示するか（HH:mm:ss）。既定 OFF（HH:mm）。</summary>
    public bool ShowClockSeconds { get; set; }

    /// <summary>
    /// 現在時刻だけの文字サイズ（px、8〜48）。
    /// 0 は未指定で、残量行と同じ文字サイズ（FontSize）に追従する
    /// （既存ユーザーの見た目を変えないため）。設定画面でスライダーを
    /// 動かすと、その値が個別サイズとして保存される。
    /// </summary>
    public int ClockFontSize { get; set; }

    /// <summary>実際に使う現在時刻の文字サイズ（px）。</summary>
    public int EffectiveClockFontSize =>
        ClockFontSize > 0 ? Math.Clamp(ClockFontSize, 8, 48) : FontSize;

    /// <summary>
    /// CPU / GPU / メモリ使用率を残量行の下（区切り線の下）に表示するか。
    /// 既定 OFF（新規・既存インストールとも。設定でオンにしたときだけ出る）。
    /// オフの間は使用率の取得自体を行わない。
    /// </summary>
    public bool ShowSystemMonitor { get; set; }

    /// <summary>使用率表示に CPU の行を含めるか（セクション内の既定 ON）。</summary>
    public bool ShowCpuUsage { get; set; } = true;

    /// <summary>使用率表示に GPU の行を含めるか（セクション内の既定 ON）。</summary>
    public bool ShowGpuUsage { get; set; } = true;

    /// <summary>使用率表示にメモリの行を含めるか（セクション内の既定 ON）。</summary>
    public bool ShowMemoryUsage { get; set; } = true;

    /// <summary>使用率の更新間隔（秒）。1 / 2 / 5 のいずれか（既定 2）。</summary>
    public int SystemMonitorIntervalSeconds { get; set; } = 2;

    /// <summary>
    /// 残量履歴を記録するか（既定 ON。グラフを開いたときに
    /// 既にデータがあるようにするため）。
    /// 記録は %AppData%\DeviceBatteryWidget\history.tsv への
    /// ローカル保存のみで、外部送信はしない。30日分を保持する。
    /// </summary>
    public bool RecordBatteryHistory { get; set; } = true;

    /// <summary>低残量通知を使うか。</summary>
    public bool NotifyLowBattery { get; set; } = true;

    /// <summary>低残量通知のしきい値（%）。この値以下になったら1回だけ通知する。</summary>
    public int LowBatteryThreshold { get; set; } = 20;

    /// <summary>
    /// 起動時に新しいバージョンが公開されていないか確認するか（既定 ON）。
    /// 確認は GitHub の最新リリース情報への問い合わせのみ。
    /// 手動確認はメニューからいつでも可能。
    /// </summary>
    public bool CheckUpdatesOnStartup { get; set; } = true;

    /// <summary>
    /// 新しいバージョンが見つかったときに自動でダウンロードし、
    /// exe を置き換えて再起動するか（既定 ON）。
    /// オフの場合は通知のみで、ダウンロードページを開く従来動作になる。
    /// 置き換えに失敗した場合は旧 exe のまま動作を続ける。
    /// </summary>
    public bool AutoApplyUpdates { get; set; } = true;

    /// <summary>
    /// 自動適用を試みたバージョン（"1.4.0" 形式）。
    /// 失敗時に起動のたび再試行してループしないよう、同じバージョンは
    /// 自動では1回だけ試す。手動確認からの適用は再試行できる。
    /// </summary>
    public string? LastAutoUpdateAttemptVersion { get; set; }

    /// <summary>
    /// 自動適用を試みた「現在バージョン->対象バージョン」の組。
    /// 対象バージョンだけで記録すると、バージョンを下げたテスト用
    /// ビルドなど現在バージョンが違う場合まで抑止されてしまうため、
    /// 組で記録する。旧形式（対象のみ）の記録は抑止に使わない。
    /// </summary>
    public string? LastAutoUpdateAttemptKey { get; set; }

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

    /// <summary>
    /// Height を保存した時点の表示行数。未接続の行が隠れるため
    /// 起動直後は行数が分からず、保存した高さが何行ぶんだったかを
    /// 覚えておかないと、機器が現れたときに高さがずれていく。
    /// 0 は未記録（旧バージョンの設定ファイル）。
    /// </summary>
    public int SavedRowCount { get; set; }

    /// <summary>
    /// Height を保存した時点の表示内容の高さ（px）。
    /// 現在時刻だけ文字サイズが違う場合、行数だけでは高さの増減を
    /// 計算できないため、内容の高さそのものを覚えておく。
    /// 0 は未記録（旧バージョンの設定ファイル）。
    /// </summary>
    public int SavedContentHeight { get; set; }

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
        DeviceOrder = NormalizedDeviceOrder().ToList();
        OpacityPercent = Math.Clamp(OpacityPercent, 5, 100);
        FontSize = Math.Clamp(FontSize, 10, 40);
        ClockFontSize = ClockFontSize <= 0
            ? 0
            : Math.Clamp(ClockFontSize, 8, 48);
        LowBatteryThreshold = Math.Clamp(LowBatteryThreshold, 5, 50);
        SystemMonitorIntervalSeconds = SystemMonitorIntervalSeconds switch
        {
            <= 1 => 1,
            <= 3 => 2,
            _ => 5,
        };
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
