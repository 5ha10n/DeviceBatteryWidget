namespace DeviceBatteryWidget;

/// <summary>
/// アプリケーションアイコン（exe に埋め込んだ app.ico）を
/// トレイ・ウィンドウ用に取り出す。取得できない環境では標準アイコンで代替する。
/// </summary>
internal static class AppIcon
{
    public static Icon Load()
    {
        try
        {
            using var icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (icon is not null)
            {
                return (Icon)icon.Clone();
            }
        }
        catch (Exception ex)
        {
            Log.Info("アプリアイコン取得に失敗、標準アイコンで代替: " + ex.Message);
        }

        return (Icon)SystemIcons.Application.Clone();
    }
}
