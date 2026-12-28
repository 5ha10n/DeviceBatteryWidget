namespace DeviceBatteryWidget;

/// <summary>
/// DeviceBatteryWidget
/// INZONE Buds / Maya X / Scimitar Elite Wireless SE の残量と、
/// Rival 3 Wireless / Xbox コントローラー（実験的対応）、
/// DualSense、Bluetooth 機器の残量を、デスクトップ上の小さな
/// 半透明ウィジェット（機器ごとに1行、表示は設定で選択可。
/// 未接続の機器の行は既定で隠れる）で常時表示する。
/// ゲームとは独立して動作するデスクトップアプリ。
///
/// 使い方:
///   DeviceBatteryWidget.exe            通常起動（タスクトレイ常駐）
///   DeviceBatteryWidget.exe --verbose  詳細ログを widget.log に書く（不具合調査用）
///   DeviceBatteryWidget.exe --no-poll  残量取得を止めて起動（表示だけの切り分け用）
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Log.Verbose = args.Contains("--verbose", StringComparer.OrdinalIgnoreCase)
                      || args.Contains("-v", StringComparer.OrdinalIgnoreCase);
        var noPoll = args.Contains("--no-poll", StringComparer.OrdinalIgnoreCase);

        // どこで落ちても widget.log に残るようにする（無言終了の防止）。
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
            Log.Info("未処理例外（UIスレッド）: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Info("未処理例外（AppDomain）: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Info("未処理例外（Task）: " + e.Exception);
            e.SetObserved();
        };

        // 自動アップデート直後の新版は、旧版が終了して Mutex を
        // 解放するまで待つ（待たないと二重起動と判定されてしまう）。
        var afterUpdate = args.Contains("--after-update",
            StringComparer.OrdinalIgnoreCase);

        // 二重起動防止
        using var mutex = new Mutex(initiallyOwned: false,
            @"Local\DeviceBatteryWidget");
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(afterUpdate
                ? TimeSpan.FromSeconds(30)
                : TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // 旧プロセスが解放せず終了した場合。所有権は取得できている。
            acquired = true;
        }

        if (!acquired)
        {
            Log.Info("既に起動中のため、この起動は終了します");
            MessageBox.Show("DeviceBatteryWidget は既に起動しています。\nタスクトレイのアイコンを確認してください。",
                "DeviceBatteryWidget", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Log.Info($"DeviceBatteryWidget v{UpdateChecker.CurrentVersionText} 起動"
                     + (Log.Verbose ? "（verbose）" : "")
                     + (noPoll ? "（--no-poll: 残量取得なし）" : "")
                     + (afterUpdate ? "（自動アップデート後の再起動）" : ""));
            var settings = Settings.Load();
            Log.Info($"設定: 最前面={settings.AlwaysOnTop} クリック透過={settings.ClickThrough} " +
                     $"不透明度={settings.OpacityPercent}% 文字={settings.FontSize}px " +
                     $"位置=({settings.Left?.ToString() ?? "初回"},{settings.Top?.ToString() ?? "初回"}) " +
                     $"サイズ={settings.Width}x{settings.Height}");

            var form = new WidgetForm(settings, noPoll);
            // トレイ常駐アプリとして ApplicationContext で回す。
            // フォームを隠してもメッセージループは止まらず、
            // メニューの「終了」でフォームが閉じたときだけ終わる。
            var context = new ApplicationContext(form);

            // 起動時は必ず表示する（前回隠したまま終了していても出す。
            // 「起動したのに何も出ない」状態を作らないため）。
            form.Show();
            Log.Info("ウィジェット表示を要求しました。メッセージループ開始");

            Application.Run(context);
            Log.Info("DeviceBatteryWidget 終了");
        }
        catch (Exception ex)
        {
            Log.Info("起動処理で致命的なエラー: " + ex);
            MessageBox.Show(
                "DeviceBatteryWidget の起動に失敗しました。\n" +
                ex.Message + "\n\nログ: " + Log.LogPath,
                "DeviceBatteryWidget", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
