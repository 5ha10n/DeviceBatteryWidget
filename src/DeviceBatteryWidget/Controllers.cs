using System.Runtime.InteropServices;

namespace DeviceBatteryWidget;

/// <summary>
/// Xbox コントローラー（実験的対応・実機未検証）。
///
/// Windows 標準の XInput（xinput1_4.dll）の XInputGetBatteryInformation を使う。
/// 残量は % ではなく4段階（空 0〜10% / 低 10〜40% / 中 40〜70% / 満 70〜100%）
/// しか取れないため、表示も段階表示にする（% を捏造しない）。
/// Windows.Gaming.Input 経由なら % が取れる場合もあるが、このアプリは
/// 外部パッケージなし・通常の windows ターゲットでビルドしているため、
/// WinRT の COM インターフェースを手書きで叩く必要があり、実機未検証の
/// 状態ではクラッシュ要因になりやすい。確実に動く XInput を採用した。
///
/// 既知の落とし穴への対策:
/// - Xbox Wireless Adapter は空きスロットでもバッテリー問い合わせに
///   答えることがあるため、XInputGetState が成功したスロットだけを対象にする。
/// - ヘッドセット用クエリ（devType=1）はコントローラー自身の残量を
///   エコーすることがあるため使わない（ゲームパッド用だけ問い合わせる）。
/// - 複数台接続時は、最初に見つかった無線コントローラーを表示する。
///   有線のみの場合は「有線」と表示する。
/// 充電中かどうかは XInput では分からないため ⚡ は付かない。
/// </summary>
internal sealed class XboxPoller
{
    // XINPUT_BATTERY_INFORMATION.BatteryType
    private const byte BatteryDisconnected = 0x00;
    private const byte BatteryWired = 0x01;
    private const byte BatteryAlkaline = 0x02;
    private const byte BatteryNiMH = 0x03;
    // 0xFF = 不明

    private ControllerReading _last = new();
    private int _consecutiveFailures;

    public ControllerReading Poll()
    {
        ControllerReading? wired = null;
        ControllerReading? unknownType = null;
        var anySlotAnswered = false;

        for (uint user = 0; user < 4; user++)
        {
            // 空きスロットの誤検出防止: 実際に接続されているスロットだけ見る。
            if (Native.XInputGetState(user, out _) != 0)
            {
                continue;
            }

            anySlotAnswered = true;
            if (Native.XInputGetBatteryInformation(user, 0, out var info) != 0)
            {
                continue;
            }

            Log.Debug($"Xbox slot={user} type={info.BatteryType} level={info.BatteryLevel}");

            switch (info.BatteryType)
            {
                case BatteryDisconnected:
                    continue;
                case BatteryWired:
                    wired ??= new ControllerReading
                    {
                        Wired = true,
                        Connected = true,
                        UpdatedAt = DateTimeOffset.Now,
                    };
                    continue;
                case BatteryAlkaline:
                case BatteryNiMH:
                    if (info.BatteryLevel > 3)
                    {
                        continue;
                    }

                    _consecutiveFailures = 0;
                    _last = new ControllerReading
                    {
                        Band = (BatteryBand)info.BatteryLevel,
                        Connected = true,
                        UpdatedAt = DateTimeOffset.Now,
                    };
                    return _last;
                default:
                    // 電池種別不明のときは残量段階も信用できないため、
                    // 「接続中・残量不明」として扱う。
                    unknownType ??= new ControllerReading
                    {
                        Connected = true,
                        UpdatedAt = DateTimeOffset.Now,
                    };
                    continue;
            }
        }

        if (wired is not null)
        {
            _consecutiveFailures = 0;
            _last = wired;
            return _last;
        }

        if (unknownType is not null)
        {
            _consecutiveFailures = 0;
            _last = unknownType;
            return _last;
        }

        if (!anySlotAnswered)
        {
            // どのスロットにもコントローラーがいない = 未接続が確定。
            _consecutiveFailures = 0;
            _last = new ControllerReading { Connected = false };
            return _last;
        }

        // スロットはあるが残量が取れない。一時的な失敗として1回だけ前回値を保持。
        _consecutiveFailures++;
        if (_consecutiveFailures >= 2)
        {
            _last = new ControllerReading { Connected = false };
        }

        return _last;
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct BatteryInformation
        {
            public byte BatteryType;
            public byte BatteryLevel;
        }

        // XINPUT_STATE は中身を使わないため、同じ大きさ（16バイト）の
        // 構造体で受ける（実体は DWORD + XINPUT_GAMEPAD）。
        [StructLayout(LayoutKind.Sequential)]
        public struct State
        {
            public uint PacketNumber;
            public uint Reserved0;
            public uint Reserved1;
            public uint Reserved2;
        }

        [DllImport("xinput1_4.dll")]
        public static extern uint XInputGetState(uint userIndex, out State state);

        [DllImport("xinput1_4.dll")]
        public static extern uint XInputGetBatteryInformation(
            uint userIndex, byte devType, out BatteryInformation batteryInformation);
    }
}

/// <summary>
/// Sony DualSense / DualSense Edge（有線接続は実機確認済み、Bluetooth 接続は未確認）。
/// VID 054C、PID 0CE6（DualSense）/ 0DF2（Edge）。
///
/// 残量は通常の入力レポートに含まれる（公開情報: Linux hid-playstation 等）。
/// - USB: レポート 0x01（64バイト）の byte 53 がステータス
/// - Bluetooth: レポート 0x31（78バイト）の byte 54 がステータス
/// ステータス下位4bit = 残量レベル 0〜10、上位4bit = 状態
/// （0=放電中、1=充電中、2=充電完了、その他=異常系）。
/// % 表示は level*10+5（上限100）の換算で、10%刻みの目安。
///
/// Bluetooth 接続直後は残量を含まない短いレポート（0x01）しか送られて
/// こないため、キャリブレーション用フィーチャーレポート 0x05 を1回読んで
/// フルレポート（0x31）に切り替える。これは読み取り専用の操作だが、
/// 切り替えは他のアプリにも影響し、短いレポート前提の古いゲーム等が
/// 入力を認識しなくなる場合がある（再接続で元に戻る）。
/// そのため表示をオンにしたときだけ行い、README にも明記する。
///
/// 出力レポート（ライト・振動等の変更）は一切送らない。
/// 複数台接続時は最初に読めた1台を表示する。
/// </summary>
internal sealed class DualSensePoller
{
    private const int VendorId = 0x054C;
    private static readonly int[] ProductIds = { 0x0CE6, 0x0DF2 };
    private const int ReadTimeoutMs = 700;

    private ControllerReading _last = new();
    private int _consecutiveFailures;
    private string? _lastGoodPath;

    public ControllerReading Poll()
    {
        var candidates = new List<HidDevice>();
        foreach (var pid in ProductIds)
        {
            try
            {
                foreach (var device in Hid.Enumerate(VendorId, pid))
                {
                    Log.Debug(
                        $"DualSense HID候補確認: vid={device.VendorId:X4} pid={device.ProductId:X4} " +
                        $"usagePage={device.UsagePage:X2} usage={device.Usage:X2} " +
                        $"in={device.InputLength} out={device.OutputLength} feat={device.FeatureLength} " +
                        $"path={device.Path}");
                    // ゲームパッドのコレクションを優先するが、Bluetooth 接続では
                    // usage やレポート長が USB と違う場合があるため、入力レポートを
                    // 持つものは候補に残し、レポート内容の検証で弾く。
                    if (device.InputLength >= 10)
                    {
                        candidates.Add(device);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug("DualSense 列挙失敗: " + ex.Message);
            }
        }

        // 前回読めたもの > ゲームパッドコレクション > 入力レポートが長いもの。
        candidates.Sort((a, b) =>
        {
            var byLastGood = (b.Path == _lastGoodPath).CompareTo(a.Path == _lastGoodPath);
            if (byLastGood != 0)
            {
                return byLastGood;
            }

            var byGamepad = IsGamepad(b).CompareTo(IsGamepad(a));
            return byGamepad != 0 ? byGamepad : b.InputLength.CompareTo(a.InputLength);
        });
        Log.Debug($"DualSense 候補: {candidates.Count}件 " +
                  string.Join(", ", candidates.Select(d =>
                      $"in={d.InputLength} feat={d.FeatureLength}")));

        var sawConnectedNoValue = false;
        string? lastError = null;
        foreach (var device in candidates)
        {
            var result = TryReadDevice(device, out var connectedNoValue, out var error);
            if (result is not null)
            {
                _lastGoodPath = device.Path;
                _consecutiveFailures = 0;
                _last = result;
                return _last;
            }

            sawConnectedNoValue |= connectedNoValue;
            lastError = error;
        }

        return NoReading(candidates.Count > 0, sawConnectedNoValue, lastError);
    }

    private static bool IsGamepad(HidDevice device)
        => device.UsagePage == 0x01 && device.Usage == 0x05;

    private ControllerReading NoReading(bool found, bool connectedNoValue, string? error)
    {
        if (!found)
        {
            _consecutiveFailures = 0;
            _last = new ControllerReading { Connected = false, Error = error };
            return _last;
        }

        // 一時的な失敗は1回だけ前回値を保持（表示のちらつき防止）。
        _consecutiveFailures++;
        if (_consecutiveFailures >= 2)
        {
            _last = new ControllerReading
            {
                // 機器自体は見えているなら「未接続」ではなく「取得待ち」にする。
                Connected = connectedNoValue ? true : false,
                Error = error,
            };
        }
        else
        {
            _last = _last with { Error = error };
        }

        return _last;
    }

    private static ControllerReading? TryReadDevice(
        HidDevice device, out bool connectedNoValue, out string? error)
    {
        connectedNoValue = false;
        error = null;

        // Bluetooth フルレポート（78バイト）が収まるバッファを確保する。
        if (!HidReportSession.TryOpen(device, out var session, out var openError, minInputLength: 78)
            || session is null)
        {
            Log.Debug($"DualSense HIDを開けません: Win32 {openError} path={device.Path}");
            error = $"HIDを開けませんでした (Win32 {openError})";
            return null;
        }

        using (session)
        {
            session.Flush();
            if (TryReadReport(session, ReadTimeoutMs, out var reading, out var reduced))
            {
                return reading;
            }

            if (!reduced)
            {
                error = "入力レポートが読めませんでした";
                return null;
            }

            // Bluetooth の短いレポート。フィーチャーレポート 0x05 を読んで
            // フルレポートに切り替え、もう一度読む。
            connectedNoValue = true;
            Log.Debug("DualSense Bluetooth短縮レポートを検出、フルレポートへ切り替えます");
            if (!TryEnableFullReports(device))
            {
                error = "Bluetoothフルレポートへの切り替えに失敗しました";
                return null;
            }

            session.Flush();
            if (TryReadReport(session, ReadTimeoutMs, out reading, out _))
            {
                return reading;
            }

            error = "切り替え後も残量レポートが読めませんでした";
            return null;
        }
    }

    /// <summary>
    /// 入力レポートを期限まで読み、残量を含むものが来たら解釈する。
    /// reduced=true は「Bluetooth の短いレポート（残量なし）を見た」。
    /// </summary>
    private static bool TryReadReport(
        HidReportSession session, int timeoutMs,
        out ControllerReading? reading, out bool reduced)
    {
        reading = null;
        reduced = false;
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (true)
        {
            var remaining = (int)(deadline - DateTimeOffset.UtcNow).TotalMilliseconds;
            if (remaining <= 0 || !session.TryRead(remaining, out var report, out _))
            {
                return false;
            }

            if (TryParse(report, out reading, out var isReduced))
            {
                return true;
            }

            reduced |= isReduced;
            // 関係ないレポートは読み捨てて、期限まで待ち続ける。
        }
    }

    private static bool TryParse(
        byte[] report, out ControllerReading? reading, out bool reduced)
    {
        reading = null;
        reduced = false;
        if (report.Length == 0)
        {
            return false;
        }

        int statusOffset;
        if (report[0] == 0x01 && report.Length >= 64)
        {
            statusOffset = 53; // USB
        }
        else if (report[0] == 0x31 && report.Length >= 78)
        {
            statusOffset = 54; // Bluetooth フルレポート
        }
        else if (report[0] == 0x01)
        {
            reduced = true; // Bluetooth 短縮レポート（残量なし）
            return false;
        }
        else
        {
            Log.Debug($"DualSense 想定外レポート: id={report[0]:X2} len={report.Length}");
            return false;
        }

        var status = report[statusOffset];
        var level = status & 0x0F;
        var state = status >> 4;
        if (level > 10)
        {
            Log.Debug($"DualSense 想定外の残量レベル: status={status:X2}");
            return false;
        }

        var percent = Math.Min(level * 10 + 5, 100);
        var charging = state == 1;
        var full = state == 2;
        if (full)
        {
            percent = 100;
        }

        Log.Debug($"DualSense 応答: report={report[0]:X2} status={status:X2} " +
                  $"percent={percent} charging={charging} full={full}");
        reading = new ControllerReading
        {
            Percent = percent,
            Charging = charging,
            Full = full,
            Connected = true,
            UpdatedAt = DateTimeOffset.Now,
        };
        return true;
    }

    /// <summary>
    /// キャリブレーション用フィーチャーレポート 0x05 を読む（読み取り専用）。
    /// Bluetooth 接続時にこれを読むと、コントローラーがフルレポート
    /// （0x31、残量入り）を送るようになる。
    /// </summary>
    private static bool TryEnableFullReports(HidDevice device)
    {
        // HidD_GetFeature は caps のフィーチャーレポート長ちょうどの
        // バッファを要求するため、取れている場合はその長さを使う。
        var length = device.FeatureLength > 0 ? device.FeatureLength : 41;
        var buffer = new byte[length];
        buffer[0] = 0x05;
        if (Hid.TryGetFeature(device.Path, buffer, out var error))
        {
            return true;
        }

        Log.Debug($"DualSense フィーチャーレポート0x05取得失敗: Win32 {error}");
        return false;
    }
}
