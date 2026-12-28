using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace DeviceBatteryWidget;

/// <summary>アップデート確認の結果。</summary>
internal enum UpdateStatus
{
    /// <summary>最新バージョン（または手元の方が新しい）。</summary>
    UpToDate,

    /// <summary>新しいバージョンが公開されている。</summary>
    UpdateAvailable,

    /// <summary>確認できなかった（ネットワーク不通・応答異常など）。</summary>
    Failed,
}

/// <summary>
/// アップデート確認の結果詳細。
/// LatestVersion は "1.3.0" のような v なし表記、ReleaseUrl はそのリリースのページ。
/// </summary>
internal sealed record UpdateCheckResult(
    UpdateStatus Status, string? LatestVersion, string? ReleaseUrl);

/// <summary>
/// GitHub Releases で新しいバージョンが公開されていないか確認する。
/// 確認と通知、ダウンロードページを開くところまでで、
/// 自動ダウンロードや exe の置き換えは行わない。
///
/// 通信先は api.github.com の最新リリース情報のみで、
/// 個人情報や機器の情報は一切送信しない（User-Agent にアプリ名と
/// バージョンが入るだけ。GitHub API の必須要件）。
/// 失敗はすべて静かに扱い、ログにだけ残す。
/// </summary>
internal static class UpdateChecker
{
    /// <summary>ダウンロードページ（Releases 一覧）。</summary>
    public const string ReleasesPageUrl =
        "https://github.com/5ha10n/DeviceBatteryWidget/releases";

    private const string LatestReleaseApiUrl =
        "https://api.github.com/repos/5ha10n/DeviceBatteryWidget/releases/latest";

    // HttpClient は使い回す（毎回作るとソケットを圧迫するため）。
    private static readonly HttpClient Http = CreateHttpClient();

    /// <summary>この exe のバージョン（"1.2.0" 形式）。csproj / リリースタグ由来。</summary>
    public static string CurrentVersionText => FormatVersion(CurrentVersion);

    private static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        // GitHub API は User-Agent 必須。
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("DeviceBatteryWidget", CurrentVersionText));
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    /// <summary>
    /// 最新リリースを確認する。例外は投げず、失敗時は Failed を返す。
    /// UI スレッドから呼んで await すれば、継続も UI スレッドに戻る。
    /// </summary>
    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken token)
    {
        try
        {
            using var response = await Http.GetAsync(LatestReleaseApiUrl, token);
            if (!response.IsSuccessStatusCode)
            {
                Log.Debug($"アップデート確認: HTTP {(int)response.StatusCode} のため確認できず");
                return new UpdateCheckResult(UpdateStatus.Failed, null, null);
            }

            var json = await response.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagElement)
                ? tagElement.GetString()
                : null;
            var releaseUrl = root.TryGetProperty("html_url", out var urlElement)
                ? urlElement.GetString()
                : null;

            if (tag is null || ParseVersion(tag) is not { } latest)
            {
                Log.Debug($"アップデート確認: タグを解釈できず（tag_name={tag ?? "なし"}）");
                return new UpdateCheckResult(UpdateStatus.Failed, null, null);
            }

            var latestText = FormatVersion(latest);
            var status = latest > Normalize(CurrentVersion)
                ? UpdateStatus.UpdateAvailable
                : UpdateStatus.UpToDate;
            Log.Debug($"アップデート確認: 現在={CurrentVersionText} 最新={latestText} 結果={status}");
            return new UpdateCheckResult(
                status, latestText,
                string.IsNullOrEmpty(releaseUrl) ? ReleasesPageUrl : releaseUrl);
        }
        catch (OperationCanceledException)
        {
            // 終了処理中など。静かに失敗扱いにする。
            return new UpdateCheckResult(UpdateStatus.Failed, null, null);
        }
        catch (Exception ex)
        {
            Log.Debug("アップデート確認に失敗: " + ex.Message);
            return new UpdateCheckResult(UpdateStatus.Failed, null, null);
        }
    }

    /// <summary>ダウンロードページを既定のブラウザで開く。失敗しても落とさない。</summary>
    public static void OpenReleasesPage(string? url = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url ?? ReleasesPageUrl)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Info("ダウンロードページを開けませんでした: " + ex.Message);
        }
    }

    /// <summary>"v1.3.0" や "1.3.0-beta" を Version にする。解釈できなければ null。</summary>
    private static Version? ParseVersion(string tag)
    {
        var text = tag.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        // プレリリース表記（-beta 等）は比較対象から外す。
        var dash = text.IndexOf('-');
        if (dash >= 0)
        {
            text = text[..dash];
        }

        return Version.TryParse(text, out var version) ? Normalize(version) : null;
    }

    /// <summary>未指定の要素（-1）を 0 にそろえて比較できる形にする。</summary>
    private static Version Normalize(Version version) => new(
        Math.Max(0, version.Major),
        Math.Max(0, version.Minor),
        Math.Max(0, version.Build),
        Math.Max(0, version.Revision));

    /// <summary>"1.2.0" 形式（末尾の .0 は付けない）。</summary>
    private static string FormatVersion(Version version)
    {
        var v = Normalize(version);
        return v.Revision > 0
            ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}"
            : $"{v.Major}.{v.Minor}.{v.Build}";
    }
}
