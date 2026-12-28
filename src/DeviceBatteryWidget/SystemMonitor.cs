using System.Runtime.InteropServices;

namespace DeviceBatteryWidget;

/// <summary>CPU / GPU / メモリ使用率の1回分の取得結果。</summary>
internal sealed record SystemUsage
{
    /// <summary>CPU 使用率（%）。初回など差分が取れないときは null。</summary>
    public double? CpuPercent { get; init; }

    /// <summary>GPU 使用率（%）。取得できない環境では null。</summary>
    public double? GpuPercent { get; init; }

    /// <summary>GPU 使用率が取得可能な環境かどうか。</summary>
    public bool GpuAvailable { get; init; }

    /// <summary>メモリ使用率（%）。</summary>
    public double? MemoryPercent { get; init; }

    /// <summary>使用中メモリ（GB）。</summary>
    public double MemoryUsedGb { get; init; }

    /// <summary>搭載メモリ（GB）。</summary>
    public double MemoryTotalGb { get; init; }
}

/// <summary>
/// CPU / GPU / メモリ使用率の取得。外部パッケージなしで Win32 API だけを使う。
///
/// - CPU: GetSystemTimes の差分（カーネル+ユーザー-アイドル）。
///   パフォーマンスカウンタのローカライズ問題がなく確実。
/// - メモリ: GlobalMemoryStatusEx。
/// - GPU: PDH の英語カウンタ \GPU Engine(*)\Utilization Percentage。
///   インスタンス名の engtype ごとに合計し、その最大値を採用する
///   （タスクマネージャーの GPU 使用率と同じ考え方）。
///   カウンタが無い環境では「取得不可」として扱い、落とさない。
///
/// Sample はバックグラウンドスレッドから直列に呼ぶ前提
/// （呼び出し側で重ならないようにする）。
/// </summary>
internal sealed class SystemMonitorSampler : IDisposable
{
    // CPU 差分の基準。古すぎる基準（長時間停止後の再開）では
    // 平均化されてしまうため、一定時間を超えたら基準を取り直す。
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private DateTimeOffset _prevCpuAt;
    private bool _cpuPrimed;

    // PDH（GPU 用）。クエリは使い回す。
    private IntPtr _pdhQuery;
    private IntPtr _pdhCounter;
    private bool _pdhPrimed;
    private int _gpuRetryCountdown;

    public SystemUsage Sample(bool includeGpu)
    {
        var (memPercent, memUsedGb, memTotalGb) = SampleMemory();
        double? gpu = null;
        var gpuAvailable = false;
        if (includeGpu)
        {
            gpu = SampleGpu(out gpuAvailable);
        }

        return new SystemUsage
        {
            CpuPercent = SampleCpu(),
            GpuPercent = gpu,
            GpuAvailable = gpuAvailable,
            MemoryPercent = memPercent,
            MemoryUsedGb = memUsedGb,
            MemoryTotalGb = memTotalGb,
        };
    }

    // ---------- CPU ----------

    private double? SampleCpu()
    {
        if (!Native.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            return null;
        }

        var idleValue = ToUInt64(idle);
        var kernelValue = ToUInt64(kernel);
        var userValue = ToUInt64(user);
        var now = DateTimeOffset.UtcNow;

        double? percent = null;
        if (_cpuPrimed && now - _prevCpuAt <= TimeSpan.FromSeconds(30))
        {
            // kernel にはアイドル時間が含まれる。
            var idleDelta = idleValue - _prevIdle;
            var totalDelta = (kernelValue - _prevKernel) + (userValue - _prevUser);
            if (totalDelta > 0)
            {
                percent = Math.Clamp(
                    100.0 * (totalDelta - idleDelta) / totalDelta, 0, 100);
            }
        }

        _prevIdle = idleValue;
        _prevKernel = kernelValue;
        _prevUser = userValue;
        _prevCpuAt = now;
        _cpuPrimed = true;
        return percent;
    }

    private static ulong ToUInt64(Native.FileTime time)
        => ((ulong)time.High << 32) | time.Low;

    // ---------- メモリ ----------

    private static (double? Percent, double UsedGb, double TotalGb) SampleMemory()
    {
        var status = new Native.MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<Native.MemoryStatusEx>(),
        };
        if (!Native.GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
        {
            return (null, 0, 0);
        }

        const double gb = 1024.0 * 1024 * 1024;
        var used = status.TotalPhys - status.AvailPhys;
        return (
            Math.Clamp(100.0 * used / status.TotalPhys, 0, 100),
            used / gb,
            status.TotalPhys / gb);
    }

    // ---------- GPU（PDH） ----------

    private double? SampleGpu(out bool available)
    {
        available = false;
        try
        {
            if (_pdhQuery == IntPtr.Zero)
            {
                // 初期化に失敗した環境で毎回試して重くならないよう、
                // 失敗後はしばらく間隔を空けて再試行する。
                if (_gpuRetryCountdown > 0)
                {
                    _gpuRetryCountdown--;
                    return null;
                }

                if (!TryInitPdh())
                {
                    _gpuRetryCountdown = 15;
                    return null;
                }
            }

            var status = Native.PdhCollectQueryData(_pdhQuery);
            if (status != Native.ErrorSuccess)
            {
                Log.Debug($"GPU 使用率の取得に失敗: PDH status=0x{status:X8}");
                return null;
            }

            available = true;
            if (!_pdhPrimed)
            {
                // 利用率カウンタは2回目の収集から値が出るため、
                // 初回は基準作りだけして次回から表示する。
                _pdhPrimed = true;
                return null;
            }

            return ReadGpuEngines();
        }
        catch (Exception ex)
        {
            Log.Debug("GPU 使用率の取得で例外: " + ex.Message);
            return null;
        }
    }

    private bool TryInitPdh()
    {
        var status = Native.PdhOpenQueryW(null, IntPtr.Zero, out var query);
        if (status != Native.ErrorSuccess || query == IntPtr.Zero)
        {
            Log.Debug($"PDH クエリを開けません: status=0x{status:X8}");
            return false;
        }

        // 英語カウンタ名で追加するので、Windows の表示言語に依存しない。
        status = Native.PdhAddEnglishCounterW(query,
            @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out var counter);
        if (status != Native.ErrorSuccess || counter == IntPtr.Zero)
        {
            Log.Debug($"GPU カウンタを追加できません: status=0x{status:X8}");
            Native.PdhCloseQuery(query);
            return false;
        }

        _pdhQuery = query;
        _pdhCounter = counter;
        _pdhPrimed = false;
        return true;
    }

    /// <summary>
    /// GPU Engine の全インスタンスを読み、engtype ごとに合計した
    /// 最大値を返す（3D / Copy / VideoDecode などのうち最も忙しいもの）。
    /// </summary>
    private double? ReadGpuEngines()
    {
        uint bufferSize = 0;
        var status = Native.PdhGetFormattedCounterArrayW(
            _pdhCounter, Native.PdhFmtDouble, ref bufferSize,
            out var itemCount, IntPtr.Zero);
        if (status != Native.PdhMoreData || bufferSize == 0)
        {
            if (status != Native.ErrorSuccess)
            {
                Log.Debug($"GPU カウンタ配列のサイズ取得に失敗: status=0x{status:X8}");
            }

            return null;
        }

        var buffer = Marshal.AllocHGlobal((int)bufferSize);
        try
        {
            status = Native.PdhGetFormattedCounterArrayW(
                _pdhCounter, Native.PdhFmtDouble, ref bufferSize,
                out itemCount, buffer);
            if (status != Native.ErrorSuccess)
            {
                Log.Debug($"GPU カウンタ配列の読み取りに失敗: status=0x{status:X8}");
                return null;
            }

            var itemSize = Marshal.SizeOf<Native.PdhFmtCounterValueItem>();
            var byEngineType = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < itemCount; i++)
            {
                var item = Marshal.PtrToStructure<Native.PdhFmtCounterValueItem>(
                    buffer + i * itemSize);
                if (item.Status != Native.ErrorSuccess
                    || double.IsNaN(item.DoubleValue)
                    || item.DoubleValue <= 0)
                {
                    continue;
                }

                var name = item.Name == IntPtr.Zero
                    ? ""
                    : Marshal.PtrToStringUni(item.Name) ?? "";
                var engineType = ExtractEngineType(name);
                byEngineType[engineType] =
                    byEngineType.GetValueOrDefault(engineType) + item.DoubleValue;
            }

            if (byEngineType.Count == 0)
            {
                return 0;
            }

            return Math.Clamp(byEngineType.Values.Max(), 0, 100);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// インスタンス名
    /// （pid_1234_luid_0x..._phys_0_eng_0_engtype_3D など）から
    /// engtype の値だけを取り出す。取れない場合は名前全体をキーにする。
    /// </summary>
    private static string ExtractEngineType(string instanceName)
    {
        const string marker = "engtype_";
        var index = instanceName.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return index >= 0
            ? instanceName[(index + marker.Length)..]
            : instanceName;
    }

    public void Dispose()
    {
        if (_pdhQuery != IntPtr.Zero)
        {
            Native.PdhCloseQuery(_pdhQuery);
            _pdhQuery = IntPtr.Zero;
            _pdhCounter = IntPtr.Zero;
        }
    }

    private static class Native
    {
        public const uint ErrorSuccess = 0;
        public const uint PdhMoreData = 0x800007D2;
        public const uint PdhFmtDouble = 0x00000200;

        [StructLayout(LayoutKind.Sequential)]
        public struct FileTime
        {
            public uint Low;
            public uint High;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetSystemTimes(
            out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

        // MEMORYSTATUSEX（64バイト）
        [StructLayout(LayoutKind.Sequential)]
        public struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        // PDH_FMT_COUNTERVALUE_ITEM_W
        // { LPWSTR szName; PDH_FMT_COUNTERVALUE FmtValue; }
        // FmtValue は { DWORD CStatus; union { double doubleValue; ... } } で
        // double のアラインメントにより CStatus の後にパディングが入る。
        // Sequential レイアウトが同じ配置になる（x64 で24バイト）。
        [StructLayout(LayoutKind.Sequential)]
        public struct PdhFmtCounterValueItem
        {
            public IntPtr Name;
            public uint Status;
            public double DoubleValue;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        public static extern uint PdhOpenQueryW(
            string? dataSource, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        public static extern uint PdhAddEnglishCounterW(
            IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll")]
        public static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        public static extern uint PdhGetFormattedCounterArrayW(
            IntPtr counter, uint format, ref uint bufferSize,
            out uint itemCount, IntPtr itemBuffer);

        [DllImport("pdh.dll")]
        public static extern uint PdhCloseQuery(IntPtr query);
    }
}
