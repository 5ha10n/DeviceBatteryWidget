namespace DeviceBatteryWidget;

/// <summary>
/// %AppData%\DeviceBatteryWidget\widget.log への簡易ログ。
/// Debug は --verbose 起動時のみ書く（通常は Info だけ）。
/// </summary>
internal static class Log
{
    public static bool Verbose;

    private static readonly object Gate = new();

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DeviceBatteryWidget", "widget.log");

    public static void Info(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // ログ書き込み失敗でアプリを落とさない
        }
    }

    public static void Debug(string message)
    {
        if (Verbose)
        {
            Info(message);
        }
    }
}

/// <summary>
/// Sony INZONE Buds（VID 054C / PID 0EC2）。
/// ベンダーHIDレポートでバッテリーGETを送り、応答レポート
/// （02 12 04 ... L=[14] R=[16] Case=[18]、255=不明）を待つ。
/// プラグイン版と違い常駐スレッドは持たず、1回のポーリングで
/// 候補インターフェースを順に試して最初に応答した値を返す。
/// </summary>
internal sealed class InzonePoller
{
    private const int VendorId = 0x054C;
    private const int ProductId = 0x0EC2;
    private const int ReportLength = 64;

    // 1回の取得全体の上限。応答が無いとき（イヤホン未接続など）に
    // 候補インターフェース全部を長く待たないため。
    private static readonly TimeSpan PollBudget = TimeSpan.FromSeconds(9);

    private InzoneReading _last = new();
    private ushort _nextTransactionId = 1;
    // 前回応答したインターフェース。次回はここを最初に、長めに試す。
    private string? _lastGoodPath;
    private int _consecutiveFailures;
    // verbose ログ用の状態名（遷移したときだけ書く）。
    private string _state = "未取得";

    public async Task<InzoneReading> PollAsync(CancellationToken ct)
    {
        var started = DateTimeOffset.Now;
        IReadOnlyList<HidDevice> candidates;
        try
        {
            candidates = FindCandidates();
        }
        catch (Exception ex)
        {
            Log.Debug("INZONE 列挙失敗: " + ex.Message);
            return KeepOrClear(transmitterFound: false, ex.Message);
        }

        if (candidates.Count == 0)
        {
            // トランスミッタ自体が無い＝未接続が確定。前回値は残さない。
            _consecutiveFailures = 0;
            _last = new InzoneReading { TransmitterFound = false };
            SetState("未接続（トランスミッタなし）");
            return _last;
        }

        // 前回応答したインターフェースを先頭に寄せる。
        var ordered = candidates
            .OrderByDescending(d => d.Path == _lastGoodPath)
            .ToList();
        var deadline = started + PollBudget;
        for (var i = 0; i < ordered.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTimeOffset.Now >= deadline)
            {
                Log.Debug("INZONE 取得予算を使い切ったため打ち切り");
                break;
            }

            // 主候補（前回応答した所、無ければ先頭）は GET を最大3回、
            // それ以外は1回だけ試す。接続中なら応答はすぐ返るため、
            // 未接続時の待ち時間を短くできる。
            var primary = i == 0;
            var reading = await TryReadDeviceAsync(
                ordered[i], attempts: primary ? 3 : 1,
                waitPerAttempt: primary ? TimeSpan.FromSeconds(2)
                                        : TimeSpan.FromMilliseconds(1500),
                deadline, ct).ConfigureAwait(false);
            if (reading is not null)
            {
                _lastGoodPath = ordered[i].Path;
                _consecutiveFailures = 0;
                _last = reading;
                SetState("接続中（残量あり）");
                Log.Debug($"INZONE 取得成功: 候補{i + 1}/{ordered.Count} " +
                          $"{(DateTimeOffset.Now - started).TotalSeconds:0.0}秒");
                return reading;
            }
        }

        // トランスミッタはあるが応答なし（イヤホンが未接続・ケース内など）。
        Log.Debug($"INZONE 応答なし: 候補{ordered.Count}件 " +
                  $"{(DateTimeOffset.Now - started).TotalSeconds:0.0}秒");
        return KeepOrClear(transmitterFound: true, null);
    }

    /// <summary>
    /// 応答が無かったときの扱い。一時的な失敗に備えて前回値は
    /// 1回だけ保持し、続けて取れなければ未接続として値を消す
    /// （古い残量や「取得待ち」を出し続けないため）。
    /// </summary>
    private InzoneReading KeepOrClear(bool transmitterFound, string? error)
    {
        _consecutiveFailures++;
        if (_last.HasValue && _consecutiveFailures < 2)
        {
            SetState("前回値を保持（応答なし1回目）");
            return _last with { TransmitterFound = transmitterFound, Error = error };
        }

        _last = new InzoneReading { TransmitterFound = transmitterFound, Error = error };
        SetState(transmitterFound ? "未接続（応答なし）" : "未接続");
        return _last;
    }

    private void SetState(string state)
    {
        if (_state != state)
        {
            Log.Debug($"INZONE 状態: {_state} -> {state}");
            _state = state;
        }
    }

    private static IReadOnlyList<HidDevice> FindCandidates()
    {
        var devices = Hid.Enumerate(VendorId, ProductId);
        return devices
            .Where(d => d.InputLength == ReportLength)
            .Concat(devices
                .Where(d => d.InputLength >= 20 && d.InputLength != ReportLength)
                .OrderByDescending(d => d.InputLength))
            .GroupBy(d => d.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(4)
            .ToList();
    }

    private async Task<InzoneReading?> TryReadDeviceAsync(
        HidDevice device, int attempts, TimeSpan waitPerAttempt,
        DateTimeOffset deadline, CancellationToken ct)
    {
        FileStream? stream = null;
        var canQuery = device.OutputLength >= ReportLength;
        try
        {
            if (canQuery)
            {
                try
                {
                    stream = device.OpenStream(readWrite: true);
                }
                catch (Exception ex)
                {
                    canQuery = false;
                    Log.Debug("INZONE 読み書きオープン失敗、受信のみで試行: " + ex.Message);
                }
            }

            stream ??= device.OpenStream(readWrite: false);
        }
        catch (Exception ex)
        {
            Log.Debug("INZONE オープン失敗: " + ex.Message);
            return null;
        }

        using (stream)
        {
            var buffer = new byte[Math.Max(ReportLength, device.InputLength)];
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var remaining = deadline - DateTimeOffset.Now;
                if (remaining <= TimeSpan.Zero)
                {
                    return null;
                }

                if (canQuery)
                {
                    var report = BuildBatteryGet(device.OutputLength, NextTransactionId());
                    if (report is not null)
                    {
                        try
                        {
                            await stream.WriteAsync(report.AsMemory(), ct).ConfigureAwait(false);
                            await stream.FlushAsync(ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                        {
                            Log.Debug("INZONE GET送信失敗: " + ex.Message);
                            return null;
                        }
                    }
                }

                var wait = remaining < waitPerAttempt ? remaining : waitPerAttempt;
                var reading = await WaitForReportAsync(stream, buffer, wait, ct)
                    .ConfigureAwait(false);
                if (reading is not null)
                {
                    return reading;
                }
            }

            return null;
        }
    }

    private static async Task<InzoneReading?> WaitForReportAsync(
        FileStream stream, byte[] buffer, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.Now + timeout;
        while (DateTimeOffset.Now < deadline)
        {
            var remaining = deadline - DateTimeOffset.Now;
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(remaining);
            int bytesRead;
            try
            {
                bytesRead = await stream.ReadAsync(buffer.AsMemory(), readCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null; // タイムアウト
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                Log.Debug("INZONE 読み取り失敗: " + ex.Message);
                return null;
            }

            if (bytesRead <= 0)
            {
                return null;
            }

            if (TryParse(buffer.AsSpan(0, bytesRead), out var reading))
            {
                return reading;
            }
            // 関係ないレポートは読み捨てて待ち続ける。
        }

        return null;
    }

    private static bool TryParse(ReadOnlySpan<byte> report, out InzoneReading? reading)
    {
        reading = null;
        if (report.Length < 20 || report[0] != 0x02 || report[1] != 0x12 || report[2] != 0x04)
        {
            return false;
        }

        var left = report[14];
        var right = report[16];
        var batteryCase = report[18];
        if (Invalid(left) || Invalid(right) || Invalid(batteryCase))
        {
            return false;
        }

        reading = new InzoneReading
        {
            Left = Percent(left),
            Right = Percent(right),
            Case = Percent(batteryCase),
            TransmitterFound = true,
            UpdatedAt = DateTimeOffset.Now,
        };
        return true;

        static bool Invalid(byte v) => v > 100 && v != byte.MaxValue;
        static int? Percent(byte v) => v == byte.MaxValue ? null : v;
    }

    private ushort NextTransactionId()
    {
        var id = _nextTransactionId++;
        if (_nextTransactionId == 0)
        {
            _nextTransactionId = 1;
        }

        return id;
    }

    /// <summary>バッテリーGETレポート（SonyベンダーHCI形式）を組み立てる。</summary>
    private static byte[]? BuildBatteryGet(int outputLength, ushort transactionId)
    {
        if (outputLength < ReportLength || transactionId == 0)
        {
            return null;
        }

        const ushort opcode = 0xFC00;
        const ushort keyId = 0xC396;
        const byte pcAddress = 0x41;
        const byte batteryEvent = 0x04;
        const byte getFlag = 0x01;

        var report = new byte[outputLength];
        report[0] = 0x02; // report id
        report[1] = 12;   // payload length
        report[2] = 0x01; // command packet
        report[3] = (byte)(opcode & 0xFF);
        report[4] = (byte)(opcode >> 8);
        report[5] = 8;
        report[6] = (byte)(keyId & 0xFF);
        report[7] = (byte)(keyId >> 8);
        report[8] = pcAddress;
        report[9] = batteryEvent;
        report[10] = getFlag;
        report[11] = (byte)transactionId;
        report[12] = (byte)(transactionId >> 8);
        var sum = (keyId & 0xFF) + (keyId >> 8) + pcAddress + batteryEvent + getFlag
                  + (transactionId & 0xFF) + (transactionId >> 8);
        report[13] = (byte)(sum & 0xFF);
        return report;
    }
}

/// <summary>
/// LAMZU Maya X。ベンダーHIDフィーチャーレポート（65バイト）で問い合わせる。
/// 応答: [A1]..[02]..[83][充電][%]（先頭レポートIDの有無両対応）。
/// % = 0 かつ非充電はドングル未リンク（スリープ/電源OFF）。
/// </summary>
internal sealed class MayaPoller
{
    private static readonly int[] VendorIds = { 0x373E, 0x37B0 };
    private const int FeatureLength = 65;

    private MouseReading _last = new();
    private int _consecutiveFailures;

    public MouseReading Poll()
    {
        var candidates = new List<HidDevice>();
        foreach (var vid in VendorIds)
        {
            try
            {
                candidates.AddRange(
                    Hid.EnumerateVendor(vid).Where(d => d.FeatureLength == FeatureLength));
            }
            catch (Exception ex)
            {
                Log.Debug("Maya X 列挙失敗: " + ex.Message);
            }
        }

        string? lastError = null;
        var sawUnlinked = false;
        foreach (var device in candidates)
        {
            if (!TryQuery(device.Path, out var percent, out var charging, out var error))
            {
                lastError = error;
                continue;
            }

            if (percent == 0 && !charging)
            {
                sawUnlinked = true;
                lastError = null;
                continue;
            }

            _consecutiveFailures = 0;
            _last = new MouseReading
            {
                Percent = percent,
                Charging = charging,
                DongleFound = true,
                Connected = true,
                UpdatedAt = DateTimeOffset.Now,
            };
            return _last;
        }

        return NoReading(candidates.Count > 0, lastError, sawUnlinked);
    }

    private MouseReading NoReading(bool dongleFound, string? error, bool explicitDisconnect)
    {
        if (explicitDisconnect || !dongleFound)
        {
            _consecutiveFailures = 0;
            _last = new MouseReading
            {
                DongleFound = dongleFound,
                Connected = false,
                Error = error,
            };
            return _last;
        }

        // 一時的な失敗は1回だけ前回値を保持（表示のちらつき防止）。
        _consecutiveFailures++;
        if (_consecutiveFailures >= 2)
        {
            _last = new MouseReading { DongleFound = true, Connected = false, Error = error };
        }
        else
        {
            _last = _last with { DongleFound = true, Error = error };
        }

        return _last;
    }

    private static bool TryQuery(string path, out int percent, out bool charging, out string? error)
    {
        percent = 0;
        charging = false;
        error = null;

        var request = new byte[FeatureLength];
        request[3] = 0x02;
        request[4] = 0x02;
        request[6] = 0x83;
        if (!Hid.TrySetFeature(path, request, out var setError))
        {
            error = $"HidD_SetFeature 失敗 (Win32 {setError})";
            return false;
        }

        Thread.Sleep(100);

        var response = new byte[FeatureLength];
        if (!Hid.TryGetFeature(path, response, out var getError))
        {
            error = $"HidD_GetFeature 失敗 (Win32 {getError})";
            return false;
        }

        Log.Debug("Maya X 応答: " + Convert.ToHexString(response.AsSpan(0, 12)));

        int chargingByte;
        int percentByte;
        if (response[1] == 0xA1 && response[4] == 0x02 && response[6] == 0x83)
        {
            chargingByte = response[7];
            percentByte = response[8];
        }
        else if (response[0] == 0xA1 && response[3] == 0x02 && response[5] == 0x83)
        {
            chargingByte = response[6];
            percentByte = response[7];
        }
        else
        {
            error = "Maya X の応答形式が想定と違います";
            return false;
        }

        if (percentByte > 100)
        {
            error = $"Maya X が範囲外の値を返しました: {percentByte}";
            return false;
        }

        percent = percentByte;
        charging = chargingByte == 1;
        return true;
    }
}

/// <summary>
/// Corsair Scimitar Elite Wireless SE。BragiプロトコルのGETのみ（読み取り専用、
/// iCUEと同時利用可）。レシーバ PID 2B00 / 有線 PID 2B22、VID 1B1C。
/// プロパティ 0x0F=残量0..1000、0x10=充電状態(1=充電中,3=満充電)、
/// 0x36=レシーバ子デバイスbitmask。対象 0x08=本体、0x09..0x0F=子デバイス。
/// フレーミングは prefixed / plain の2種あり、応答した方を覚える。
/// </summary>
internal sealed class ScimitarPoller
{
    private const int VendorId = 0x1B1C;
    private const int ReceiverPid = 0x2B00;
    private const int CablePid = 0x2B22;
    private const byte TargetSelf = 0x08;
    private const byte PropLevel = 0x0F;
    private const byte PropCharge = 0x10;
    private const byte PropChildren = 0x36;
    private const int TimeoutMs = 300;

    private MouseReading _last = new();
    private int _consecutiveFailures;
    private string? _lastGoodPath;
    private byte _lastGoodTarget = TargetSelf;
    private bool? _lastGoodPlain;

    public MouseReading Poll()
    {
        var candidates = new List<(HidDevice Device, int Pid)>();
        foreach (var pid in new[] { ReceiverPid, CablePid })
        {
            try
            {
                foreach (var device in Hid.Enumerate(VendorId, pid))
                {
                    var sizesOk = device.OutputLength is 64 or 65
                                  && device.InputLength is 64 or 65;
                    if (sizesOk && device.UsagePage >= 0xFF00)
                    {
                        candidates.Add((device, pid));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug("Scimitar 列挙失敗: " + ex.Message);
            }
        }

        candidates.Sort((a, b) => Rank(a.Device).CompareTo(Rank(b.Device)));

        string? lastError = null;
        var sawTargetGone = false;
        foreach (var (device, pid) in candidates)
        {
            if (!HidReportSession.TryOpen(device, out var session, out var openError)
                || session is null)
            {
                lastError = $"HIDを開けませんでした (Win32 {openError})";
                continue;
            }

            using (session)
            {
                var bragi = new BragiClient(
                    session,
                    numberedReports: device.OutputLength == 64,
                    plainFraming: device.Path == _lastGoodPath ? _lastGoodPlain : null);

                if (TryPollDevice(bragi, pid, out var percent, out var charging, out var full,
                        out var target, out var targetGone))
                {
                    _lastGoodPath = device.Path;
                    _lastGoodTarget = target;
                    _lastGoodPlain = bragi.PlainFraming;
                    _consecutiveFailures = 0;
                    _last = new MouseReading
                    {
                        Percent = percent,
                        Charging = charging,
                        Full = full,
                        DongleFound = true,
                        Connected = true,
                        UpdatedAt = DateTimeOffset.Now,
                    };
                    return _last;
                }

                if (targetGone && device.Path == _lastGoodPath)
                {
                    sawTargetGone = true;
                }

                lastError = "Bragi応答なし（スリープ/OFF、またはインターフェース使用中）";
            }
        }

        return NoReading(candidates.Count > 0, candidates.Count > 0 ? lastError : null, sawTargetGone);
    }

    private int Rank(HidDevice device)
    {
        if (device.Path == _lastGoodPath)
        {
            return 0;
        }

        if (device.UsagePage == 0xFF42)
        {
            return 1;
        }

        return device.Path.Contains("mi_04", StringComparison.OrdinalIgnoreCase) ? 2 : 3;
    }

    private MouseReading NoReading(bool dongleFound, string? error, bool explicitDisconnect)
    {
        if (explicitDisconnect || !dongleFound)
        {
            _consecutiveFailures = 0;
            _last = new MouseReading
            {
                DongleFound = dongleFound,
                Connected = false,
                Error = error,
            };
            return _last;
        }

        _consecutiveFailures++;
        if (_consecutiveFailures >= 2)
        {
            _last = new MouseReading { DongleFound = true, Connected = false, Error = error };
        }
        else
        {
            _last = _last with { DongleFound = true, Error = error };
        }

        return _last;
    }

    private bool TryPollDevice(
        BragiClient bragi, int pid,
        out int percent, out bool charging, out bool full,
        out byte foundTarget, out bool targetGone)
    {
        percent = 0;
        charging = false;
        full = false;
        foundTarget = TargetSelf;

        foreach (var target in TargetsToTry(bragi, pid, out targetGone))
        {
            if (!bragi.TryGet(target, PropLevel, out var level))
            {
                continue;
            }

            for (var retry = 0; (level == 0 || level > 1000) && retry < 2; retry++)
            {
                if (!bragi.TryGet(target, PropLevel, out level))
                {
                    break;
                }
            }

            if (level > 1000)
            {
                continue;
            }

            percent = Math.Clamp(((int)level + 5) / 10, 0, 100);
            foundTarget = target;
            if (bragi.TryGet(target, PropCharge, out var chargeState))
            {
                charging = chargeState is 1 or 3;
                full = chargeState == 3;
            }

            Log.Debug($"Scimitar 応答: target={target:X2} level={level} percent={percent} charging={charging} full={full}");
            return true;
        }

        return false;
    }

    private List<byte> TargetsToTry(BragiClient bragi, int pid, out bool targetGone)
    {
        var targets = new List<byte>();
        targetGone = false;

        if (pid == CablePid)
        {
            targets.Add(TargetSelf);
            return targets;
        }

        if (_lastGoodTarget != TargetSelf)
        {
            targets.Add(_lastGoodTarget);
        }

        var answered = bragi.TryGet(TargetSelf, PropChildren, out var bits);
        if (answered && _lastGoodTarget != TargetSelf)
        {
            var lastChild = _lastGoodTarget & 0x07;
            targetGone = lastChild != 0 && ((bits >> lastChild) & 1) == 0;
        }
        else if (answered && (bits & 0xFE) == 0)
        {
            targetGone = true;
        }

        var haveBits = answered && (bits & 0xFE) != 0;
        for (var child = 1; child <= 7; child++)
        {
            var named = haveBits ? ((bits >> child) & 1) != 0 : child <= 3;
            var target = (byte)(TargetSelf | child);
            if (named && !targets.Contains(target))
            {
                targets.Add(target);
            }
        }

        targets.Add(TargetSelf);
        return targets;
    }

    /// <summary>Bragi GET クライアント（読み取り専用）。</summary>
    private sealed class BragiClient
    {
        private readonly HidReportSession _session;
        private readonly bool _numberedReports;
        private bool? _plainFraming;

        public BragiClient(HidReportSession session, bool numberedReports, bool? plainFraming)
        {
            _session = session;
            _numberedReports = numberedReports;
            _plainFraming = plainFraming;
        }

        public bool? PlainFraming => _plainFraming;

        public bool TryGet(byte target, byte property, out uint value)
        {
            value = 0;
            var order = _plainFraming switch
            {
                true => new[] { true, false },
                false => new[] { false, true },
                _ => new[] { false, true },
            };

            foreach (var plain in order)
            {
                if (TryGetFramed(plain, target, property, out value))
                {
                    _plainFraming = plain;
                    return true;
                }

                if (_plainFraming is not null)
                {
                    return false;
                }
            }

            return false;
        }

        private bool TryGetFramed(bool plain, byte target, byte property, out uint value)
        {
            value = 0;
            byte[] request;
            if (plain)
            {
                request = new byte[] { 0x00, target, 0x02, property };
            }
            else if (_numberedReports)
            {
                request = new byte[] { 0x02, target, 0x02, property };
            }
            else
            {
                request = new byte[] { 0x00, 0x02, target, 0x02, property };
            }

            _session.Flush();
            if (!_session.TryWrite(request, TimeoutMs, out var writeError))
            {
                Log.Debug($"Scimitar 送信失敗: plain={plain} target={target:X2} prop={property:X2} error={writeError}");
                return false;
            }

            var source = (byte)(target & 0x07);
            var offset = plain ? 0 : 1;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(TimeoutMs);

            while (true)
            {
                var remaining = (int)(deadline - DateTimeOffset.UtcNow).TotalMilliseconds;
                if (remaining <= 0 || !_session.TryRead(remaining, out var reply, out _))
                {
                    return false;
                }

                if (reply.Length < offset + 7)
                {
                    continue;
                }

                Log.Debug("Scimitar 入力: " +
                          Convert.ToHexString(reply.AsSpan(0, Math.Min(reply.Length, 12))));

                if (reply[offset + 1] != 0x02 || reply[offset] != source)
                {
                    continue; // 通知や他アプリ宛て応答は読み飛ばす
                }

                if (reply[offset + 2] != 0x00)
                {
                    return false; // ステータス異常
                }

                value = (uint)(reply[offset + 3]
                               | (reply[offset + 4] << 8)
                               | (reply[offset + 5] << 16)
                               | (reply[offset + 6] << 24));
                return true;
            }
        }
    }
}

/// <summary>
/// SteelSeries Rival 3 Wireless（実験的対応・実機未検証）。
/// 2.4GHzレシーバ Gen 2 PID 1872 / Gen 1 PID 1830、VID 1038。
/// ベンダーインターフェース（interface 3）へ出力レポート AA 01 を送ると、
/// 約80ms後に [残量%] [?] [充電フラグ] [0パディング…] の入力レポートが返る
/// （公開されている rivalcfg / Linux カーネルのプロトコル情報に基づく）。
/// マウスがオフ／スリープ中は応答がない。
/// Windows ではレポートID 0 を先頭に付けて送る（応答側の先頭 0x00 は
/// HidReportSession.TryRead が落とす）。
/// マウス／キーボードのコレクションには触らず、ベンダーUsagePageの
/// インターフェースだけを対象にする。
/// </summary>
internal sealed class Rival3Poller
{
    private const int VendorId = 0x1038;
    private static readonly int[] ReceiverPids = { 0x1872, 0x1830 };
    private const int TimeoutMs = 500;

    private MouseReading _last = new();
    private int _consecutiveFailures;
    private string? _lastGoodPath;

    public MouseReading Poll()
    {
        var candidates = new List<HidDevice>();
        foreach (var pid in ReceiverPids)
        {
            try
            {
                foreach (var device in Hid.Enumerate(VendorId, pid))
                {
                    // ベンダーコレクションのみ（マウス/キーボード入力には触らない）。
                    // 応答は最低3バイト＋レポートIDぶんの長さが必要。
                    if (device.UsagePage >= 0xFF00
                        && device.InputLength >= 4
                        && device.OutputLength >= 3)
                    {
                        candidates.Add(device);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug("Rival 3 列挙失敗: " + ex.Message);
            }
        }

        candidates.Sort((a, b) => Rank(a).CompareTo(Rank(b)));
        Log.Debug($"Rival 3 候補: {candidates.Count}件 " +
                  string.Join(", ", candidates.Select(d =>
                      $"usage={d.UsagePage:X4}/{d.Usage:X4} in={d.InputLength} out={d.OutputLength}")));

        string? lastError = null;
        foreach (var device in candidates)
        {
            if (!HidReportSession.TryOpen(device, out var session, out var openError)
                || session is null)
            {
                lastError = $"HIDを開けませんでした (Win32 {openError})";
                continue;
            }

            using (session)
            {
                if (TryQuery(session, out var percent, out var charging))
                {
                    _lastGoodPath = device.Path;
                    _consecutiveFailures = 0;
                    _last = new MouseReading
                    {
                        Percent = percent,
                        Charging = charging,
                        DongleFound = true,
                        Connected = true,
                        UpdatedAt = DateTimeOffset.Now,
                    };
                    return _last;
                }

                lastError = "応答なし（スリープ/OFF、またはインターフェース使用中）";
            }
        }

        return NoReading(candidates.Count > 0, candidates.Count > 0 ? lastError : null);
    }

    private int Rank(HidDevice device)
    {
        if (device.Path == _lastGoodPath)
        {
            return 0;
        }

        // 公開情報ではベンダーインターフェースは interface 3。
        return device.Path.Contains("mi_03", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
    }

    private MouseReading NoReading(bool dongleFound, string? error)
    {
        if (!dongleFound)
        {
            _consecutiveFailures = 0;
            _last = new MouseReading
            {
                DongleFound = false,
                Connected = false,
                Error = error,
            };
            return _last;
        }

        // 一時的な失敗は1回だけ前回値を保持（表示のちらつき防止）。
        _consecutiveFailures++;
        if (_consecutiveFailures >= 2)
        {
            _last = new MouseReading { DongleFound = true, Connected = false, Error = error };
        }
        else
        {
            _last = _last with { DongleFound = true, Error = error };
        }

        return _last;
    }

    private static bool TryQuery(HidReportSession session, out int percent, out bool charging)
    {
        percent = 0;
        charging = false;

        session.Flush();
        // レポートID 0 ＋ AA 01（残量問い合わせ）。
        if (!session.TryWrite(new byte[] { 0x00, 0xAA, 0x01 }, TimeoutMs, out var writeError))
        {
            Log.Debug($"Rival 3 送信失敗: error={writeError}");
            return false;
        }

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(TimeoutMs);
        while (true)
        {
            var remaining = (int)(deadline - DateTimeOffset.UtcNow).TotalMilliseconds;
            if (remaining <= 0 || !session.TryRead(remaining, out var reply, out _))
            {
                return false;
            }

            Log.Debug("Rival 3 入力: " +
                      Convert.ToHexString(reply.AsSpan(0, Math.Min(reply.Length, 12))));

            if (TryParse(reply, out percent, out charging))
            {
                Log.Debug($"Rival 3 応答: percent={percent} charging={charging}");
                return true;
            }
            // 形の合わないレポートは読み捨てて、期限まで待ち続ける。
        }
    }

    /// <summary>
    /// 応答の形を検証する: [0]=残量0..100、[2]=充電フラグ0/1、[3..]=全て0。
    /// 応答にはコマンドのエコーが無いため、形が合うものだけを受け付ける。
    /// </summary>
    private static bool TryParse(byte[] reply, out int percent, out bool charging)
    {
        percent = 0;
        charging = false;
        if (reply.Length < 3 || reply[0] > 100 || reply[2] > 1)
        {
            return false;
        }

        for (var i = 3; i < reply.Length; i++)
        {
            if (reply[i] != 0)
            {
                return false;
            }
        }

        percent = reply[0];
        charging = reply[2] == 1;
        return true;
    }
}
