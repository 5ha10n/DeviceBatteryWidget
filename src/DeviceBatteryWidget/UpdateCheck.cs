using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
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
    UpdateStatus Status, string? LatestVersion, string? ReleaseUrl,
    string? AssetUrl = null, long AssetSize = 0, string? AssetDigest = null);

/// <summary>
/// GitHub Releases で新しいバージョンが公開されていないか確認する。
/// 実際のダウンロードと exe の置き換えは AutoUpdater が担当する。
///
/// 通信先は api.github.com の最新リリース情報と、そこに載る
/// GitHub 上のリリース exe のみで、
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
    public static async Task<UpdateCheckResult> CheckAsync(
        CancellationToken token, string source = "手動")
    {
        try
        {
            using var response = await Http.GetAsync(LatestReleaseApiUrl, token);
            if (!response.IsSuccessStatusCode)
            {
                Log.Info($"アップデート確認（{source}）: HTTP {(int)response.StatusCode} のため確認できず");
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

            string? assetUrl = null;
            long assetSize = 0;
            string? assetDigest = null;
            if (root.TryGetProperty("assets", out var assets)
                && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameElement)
                        ? nameElement.GetString()
                        : null;
                    if (!string.Equals(name, "DeviceBatteryWidget.exe",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    assetUrl = asset.TryGetProperty(
                            "browser_download_url", out var assetUrlElement)
                        ? assetUrlElement.GetString()
                        : null;
                    if (asset.TryGetProperty("size", out var sizeElement)
                        && sizeElement.TryGetInt64(out var parsedSize))
                    {
                        assetSize = parsedSize;
                    }

                    assetDigest = asset.TryGetProperty("digest", out var digestElement)
                        ? digestElement.GetString()
                        : null;
                    break;
                }
            }

            if (tag is null || ParseVersion(tag) is not { } latest)
            {
                Log.Info($"アップデート確認（{source}）: タグを解釈できず（tag_name={tag ?? "なし"}）");
                return new UpdateCheckResult(UpdateStatus.Failed, null, null);
            }

            var latestText = FormatVersion(latest);
            var status = latest > Normalize(CurrentVersion)
                ? UpdateStatus.UpdateAvailable
                : UpdateStatus.UpToDate;
            Log.Info($"アップデート確認（{source}）: 現在={CurrentVersionText} 最新={latestText} 結果={status}");
            return new UpdateCheckResult(
                status, latestText,
                string.IsNullOrEmpty(releaseUrl) ? ReleasesPageUrl : releaseUrl,
                assetUrl, assetSize, assetDigest);
        }
        catch (OperationCanceledException)
        {
            // 終了処理中など。静かに失敗扱いにする。
            return new UpdateCheckResult(UpdateStatus.Failed, null, null);
        }
        catch (Exception ex)
        {
            Log.Info($"アップデート確認（{source}）に失敗: " + ex.Message);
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
    internal static Version? ParseVersion(string tag)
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


/// <summary>自動アップデートの各段階の結果。</summary>
internal sealed record AutoUpdateResult(bool Success, string? Error)
{
    public static AutoUpdateResult Ok() => new(true, null);
    public static AutoUpdateResult Fail(string error) => new(false, error);
}

/// <summary>
/// 新しい exe をダウンロードして現在の exe と置き換え、新版を起動する。
///
/// 安全策:
/// - ダウンロード先は GitHub のリリースアセット URL のみ許可する。
/// - サイズ、PE ヘッダー、GitHub が返す SHA-256 ダイジェスト
///   （ある場合）、バージョンリソース（読める場合）を検証する。
/// - 置き換えは「現在 exe を .old へリネーム → .new を本来の名前へ移動」
///   の順で行い、途中で失敗したら旧 exe を元の名前へ戻す。
/// - 新版は --after-update 付きで起動し、旧プロセスの終了
///   （二重起動防止 Mutex の解放）を待ってから通常起動する。
/// - 設定と残量履歴は %AppData% 側にあるため、置き換えの影響を受けない。
///   自動起動の登録パスも同じ exe パスのまま変わらない。
/// </summary>
internal static class AutoUpdater
{
    private static readonly HttpClient DownloadHttp = CreateDownloadClient();

    private static HttpClient CreateDownloadClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue(
                "DeviceBatteryWidget", UpdateChecker.CurrentVersionText));
        return client;
    }

    private static string? CurrentExePath => Environment.ProcessPath;

    /// <summary>
    /// 自動適用できない理由があれば日本語で返す。無ければ null。
    /// 開発ビルド（bin/obj 配下）や書き込み不可の場所では適用しない。
    /// </summary>
    public static string? GetBlockReason(UpdateCheckResult result)
    {
        if (result.Status != UpdateStatus.UpdateAvailable
            || result.LatestVersion is null)
        {
            return "新しいバージョンがありません。";
        }

        if (string.IsNullOrEmpty(result.AssetUrl)
            || !IsAllowedAssetUrl(result.AssetUrl))
        {
            return "リリースに exe が見つかりませんでした。";
        }

        var exe = CurrentExePath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            return "現在の exe の場所を特定できませんでした。";
        }

        var normalized = exe.Replace('/', '\\');
        if (normalized.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
        {
            return "開発ビルドのため自動アップデートは行いません。";
        }

        var directory = Path.GetDirectoryName(exe);
        if (string.IsNullOrEmpty(directory) || !IsDirectoryWritable(directory))
        {
            return "exe のあるフォルダへ書き込めないため自動アップデートできません。";
        }

        return null;
    }

    private static bool IsAllowedAssetUrl(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
               && uri.Scheme == Uri.UriSchemeHttps
               && string.Equals(uri.Host, "github.com",
                   StringComparison.OrdinalIgnoreCase)
               && uri.AbsolutePath.Contains("/releases/download/",
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDirectoryWritable(string directory)
    {
        var probe = Path.Combine(directory,
            ".DeviceBatteryWidget-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(probe, new byte[] { 0 });
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug("自動アップデート: 書き込み確認に失敗: " + ex.Message);
            try { File.Delete(probe); } catch { /* 後片付け失敗は無視 */ }
            return false;
        }
    }

    /// <summary>
    /// 新版 exe を現在の exe の隣（.new）へダウンロードして検証する。
    /// 成功したら置き換え可能な状態になっている。
    /// </summary>
    public static async Task<AutoUpdateResult> DownloadAndStageAsync(
        UpdateCheckResult result, CancellationToken token)
    {
        var exe = CurrentExePath!;
        var stagedPath = exe + ".new";
        var downloadPath = exe + ".new.download";
        try
        {
            Log.Info($"自動アップデート: v{result.LatestVersion} をダウンロードします" +
                     $"（{result.AssetSize} bytes）");
            TryDelete(downloadPath);
            TryDelete(stagedPath);

            using var response = await DownloadHttp.GetAsync(
                result.AssetUrl, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                return AutoUpdateResult.Fail(
                    $"ダウンロードに失敗しました（HTTP {(int)response.StatusCode}）。");
            }

            long total = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var destination = new FileStream(downloadPath,
                             FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), token);
                    total += read;
                    if (total > 1024L * 1024 * 1024)
                    {
                        return AutoUpdateResult.Fail("ダウンロードしたファイルが大きすぎます。");
                    }
                }

                await destination.FlushAsync(token);
            }

            Log.Debug($"自動アップデート: ダウンロード完了 {total} bytes");
            var validationError = ValidateDownloadedExe(downloadPath, result, total);
            if (validationError is not null)
            {
                TryDelete(downloadPath);
                return AutoUpdateResult.Fail(validationError);
            }

            File.Move(downloadPath, stagedPath, overwrite: true);
            Log.Info("自動アップデート: ダウンロードと検証が完了しました");
            return AutoUpdateResult.Ok();
        }
        catch (OperationCanceledException)
        {
            TryDelete(downloadPath);
            return AutoUpdateResult.Fail("ダウンロードが中断されました。");
        }
        catch (Exception ex)
        {
            Log.Info("自動アップデート: ダウンロードに失敗: " + ex);
            TryDelete(downloadPath);
            return AutoUpdateResult.Fail("ダウンロードに失敗しました: " + ex.Message);
        }
    }

    private static string? ValidateDownloadedExe(
        string path, UpdateCheckResult result, long total)
    {
        if (total < 1024 * 1024)
        {
            return "ダウンロードしたファイルが小さすぎます。";
        }

        if (result.AssetSize > 0 && total != result.AssetSize)
        {
            return $"ダウンロードしたファイルのサイズが一致しません（{total} / {result.AssetSize} bytes）。";
        }

        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[64];
            if (stream.Read(header) < header.Length
                || header[0] != (byte)'M' || header[1] != (byte)'Z')
            {
                return "ダウンロードしたファイルが exe 形式ではありません。";
            }

            var peOffset = BitConverter.ToInt32(header[0x3C..0x40]);
            if (peOffset <= 0 || peOffset + 4 > stream.Length)
            {
                return "ダウンロードしたファイルの PE ヘッダーが不正です。";
            }

            stream.Position = peOffset;
            Span<byte> signature = stackalloc byte[4];
            if (stream.Read(signature) < 4
                || signature[0] != (byte)'P' || signature[1] != (byte)'E'
                || signature[2] != 0 || signature[3] != 0)
            {
                return "ダウンロードしたファイルの PE ヘッダーが不正です。";
            }
        }
        catch (Exception ex)
        {
            return "ダウンロードしたファイルを確認できませんでした: " + ex.Message;
        }

        // GitHub API が SHA-256 ダイジェストを返す場合は照合する。
        if (!string.IsNullOrEmpty(result.AssetDigest)
            && result.AssetDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var stream = File.OpenRead(path);
                var hash = Convert.ToHexString(SHA256.HashData(stream));
                var expected = result.AssetDigest["sha256:".Length..].Trim();
                if (!string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return "ダウンロードしたファイルの SHA-256 が一致しません。";
                }

                Log.Debug("自動アップデート: SHA-256 照合 OK");
            }
            catch (Exception ex)
            {
                return "SHA-256 の照合に失敗しました: " + ex.Message;
            }
        }

        // バージョンリソースが読める場合は対象バージョンと一致するか見る。
        // 読めない場合は GitHub アセット＋サイズ＋PE 検証で通す。
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var text = info.FileVersion ?? info.ProductVersion;
            if (!string.IsNullOrWhiteSpace(text)
                && UpdateChecker.ParseVersion(text) is { } downloaded
                && UpdateChecker.ParseVersion(result.LatestVersion!) is { } expectedVersion
                && downloaded != expectedVersion)
            {
                return $"ダウンロードした exe のバージョンが一致しません（{text}）。";
            }

            Log.Debug($"自動アップデート: バージョンリソース={text ?? "なし"}");
        }
        catch (Exception ex)
        {
            Log.Debug("自動アップデート: バージョンリソースを読めず: " + ex.Message);
        }

        return null;
    }

    /// <summary>
    /// 検証済みの .new を現在の exe と置き換えて新版を起動する。
    /// 成功したら呼び出し側は速やかに終了すること（新版が Mutex 解放を待つ）。
    /// 失敗したら旧 exe を元の名前へ戻し、現在のプロセスはそのまま続行できる。
    /// </summary>
    public static AutoUpdateResult ApplyStagedAndRestart(
        bool verbose, bool noPoll)
    {
        var exe = CurrentExePath!;
        var stagedPath = exe + ".new";
        var oldPath = exe + ".old";
        var directory = Path.GetDirectoryName(exe)!;

        if (!File.Exists(stagedPath))
        {
            return AutoUpdateResult.Fail("ダウンロード済みの新版 exe が見つかりません。");
        }

        try
        {
            // 前回の .old が残っていれば消す。消せない場合は
            // 置き換えを始めずに失敗として扱う（旧 exe は無傷）。
            if (File.Exists(oldPath))
            {
                File.Delete(oldPath);
            }
        }
        catch (Exception ex)
        {
            Log.Info("自動アップデート: 前回の旧 exe を削除できず: " + ex.Message);
            return AutoUpdateResult.Fail(
                "前回の旧 exe を削除できないため、置き換えを中止しました。");
        }

        var renamedCurrent = false;
        var movedNew = false;
        try
        {
            // 実行中の exe はリネームできる。まず旧版を .old へ退避する。
            File.Move(exe, oldPath);
            renamedCurrent = true;
            Log.Debug("自動アップデート: 現在の exe を .old へ退避しました");

            File.Move(stagedPath, exe);
            movedNew = true;
            Log.Debug("自動アップデート: 新版 exe を本来の名前へ移動しました");

            var arguments = "--after-update"
                            + (verbose ? " --verbose" : "")
                            + (noPoll ? " --no-poll" : "");
            var process = Process.Start(new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                WorkingDirectory = directory,
            });
            if (process is null)
            {
                throw new InvalidOperationException("新版プロセスを開始できませんでした。");
            }

            Log.Info($"自動アップデート: 新版を起動しました（PID {process.Id}）。旧版は終了します");
            return AutoUpdateResult.Ok();
        }
        catch (Exception ex)
        {
            Log.Info("自動アップデート: 置き換えに失敗、復旧を試みます: " + ex);
            // 復旧: 新版が本来の名前にある場合は .new へ戻し、
            // 旧版を本来の名前へ戻す。現在のプロセスは旧版のまま続行できる。
            try
            {
                if (movedNew && File.Exists(exe))
                {
                    TryDelete(stagedPath);
                    File.Move(exe, stagedPath);
                }

                if (renamedCurrent && File.Exists(oldPath) && !File.Exists(exe))
                {
                    File.Move(oldPath, exe);
                }
            }
            catch (Exception rollbackEx)
            {
                Log.Info("自動アップデート: 復旧にも失敗: " + rollbackEx);
                return AutoUpdateResult.Fail(
                    "アップデートの置き換えと復旧に失敗しました。" +
                    "ダウンロードページから手動で更新してください。");
            }

            return AutoUpdateResult.Fail(
                "アップデートの置き換えに失敗したため、旧バージョンのまま続行します: "
                + ex.Message);
        }
    }

    /// <summary>
    /// 前回アップデートで退避した旧 exe（.old）を削除する。
    /// 新版が正常に表示できた後に呼ぶこと。失敗しても動作には影響しない。
    /// </summary>
    public static void CleanupOldExe()
    {
        var exe = CurrentExePath;
        if (string.IsNullOrEmpty(exe))
        {
            return;
        }

        var oldPath = exe + ".old";
        try
        {
            if (File.Exists(oldPath))
            {
                File.Delete(oldPath);
                Log.Debug("自動アップデート: 旧 exe（.old）を削除しました");
            }
        }
        catch (Exception ex)
        {
            Log.Debug("自動アップデート: 旧 exe を削除できず（次回再試行）: " + ex.Message);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"自動アップデート: 一時ファイルを削除できず（{path}）: {ex.Message}");
        }
    }
}
