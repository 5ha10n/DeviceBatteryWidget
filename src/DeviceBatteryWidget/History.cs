using System.Globalization;

namespace DeviceBatteryWidget;

/// <summary>残量履歴の1点。Series は表示名（"Maya X"、"INZONE L"、Bluetooth機器名など）。</summary>
internal sealed record HistorySample(
    DateTimeOffset Time, string Series, int Percent, bool Charging);

/// <summary>
/// 残量履歴の保存先。%AppData%\DeviceBatteryWidget\history.tsv に
/// 「Unixミリ秒 \t 残量% \t 充電中(0/1) \t 機器名」の1行1点で追記する。
///
/// 記録はローカルファイルのみで、外部送信は一切しない。
/// ファイルを小さく保つため、残量・充電状態が変わったときと、
/// 変わらなくても1時間に1回（横ばいの線を引くため）だけ記録する。
/// 30日より古い記録は読み込み時に取り除く。
/// 壊れた行は読み飛ばすので、ファイルが多少壊れても起動や表示は止まらない。
/// </summary>
internal sealed class BatteryHistoryStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromHours(1);

    private readonly Dictionary<string, HistorySample> _lastRecorded = new();
    private bool _initialized;

    public static string HistoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DeviceBatteryWidget", "history.tsv");

    /// <summary>
    /// 1機器分の残量を記録する。前回記録から値も充電状態も変わっておらず、
    /// 1時間も経っていない場合は書かない。UIスレッドからのみ呼ぶこと。
    /// </summary>
    public void Record(string series, int percent, bool charging)
    {
        percent = Math.Clamp(percent, 0, 100);
        var now = DateTimeOffset.Now;
        EnsureInitialized(now);

        if (_lastRecorded.TryGetValue(series, out var last)
            && last.Percent == percent
            && last.Charging == charging
            && now - last.Time < Heartbeat)
        {
            return;
        }

        var sample = new HistorySample(now, series, percent, charging);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
            var safeName = series.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
            var line = string.Create(CultureInfo.InvariantCulture,
                $"{now.ToUnixTimeMilliseconds()}\t{percent}\t{(charging ? 1 : 0)}\t{safeName}\n");
            File.AppendAllText(HistoryPath, line);
            _lastRecorded[series] = sample;
        }
        catch (Exception ex)
        {
            Log.Info("残量履歴の記録に失敗: " + ex.Message);
        }
    }

    /// <summary>保存されている全サンプルを時刻順に返す。壊れた行は読み飛ばす。</summary>
    public IReadOnlyList<HistorySample> LoadAll()
    {
        var samples = ReadFile();
        samples.Sort((a, b) => a.Time.CompareTo(b.Time));
        return samples;
    }

    /// <summary>
    /// 初回だけ、古い記録の掃除と「機器ごとの最終記録」の復元を行う。
    /// 再起動直後に同じ値を重ねて書かないため。
    /// </summary>
    private void EnsureInitialized(DateTimeOffset now)
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        try
        {
            var samples = ReadFile();
            var cutoff = now - Retention;
            var kept = samples.Where(s => s.Time >= cutoff).ToList();
            if (kept.Count != samples.Count && File.Exists(HistoryPath))
            {
                // 30日より古い分を取り除いて書き直す（一時ファイル経由）
                var tmp = HistoryPath + ".tmp";
                using (var writer = new StreamWriter(tmp))
                {
                    foreach (var s in kept)
                    {
                        writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                            $"{s.Time.ToUnixTimeMilliseconds()}\t{s.Percent}\t{(s.Charging ? 1 : 0)}\t{s.Series}"));
                    }
                }

                File.Move(tmp, HistoryPath, overwrite: true);
            }

            foreach (var s in kept)
            {
                if (!_lastRecorded.TryGetValue(s.Series, out var last)
                    || s.Time > last.Time)
                {
                    _lastRecorded[s.Series] = s;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Info("残量履歴の初期化に失敗: " + ex.Message);
        }
    }

    private static List<HistorySample> ReadFile()
    {
        var result = new List<HistorySample>();
        try
        {
            if (!File.Exists(HistoryPath))
            {
                return result;
            }

            foreach (var line in File.ReadLines(HistoryPath))
            {
                var parts = line.Split('\t', 4);
                if (parts.Length < 4
                    || !long.TryParse(parts[0], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var ms)
                    || !int.TryParse(parts[1], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var percent)
                    || string.IsNullOrWhiteSpace(parts[3]))
                {
                    continue; // 壊れた行は読み飛ばす
                }

                result.Add(new HistorySample(
                    DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime(),
                    parts[3].Trim(),
                    Math.Clamp(percent, 0, 100),
                    parts[2] == "1"));
            }
        }
        catch (Exception ex)
        {
            Log.Info("残量履歴の読み込みに失敗: " + ex.Message);
        }

        return result;
    }
}
