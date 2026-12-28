using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeviceBatteryWidget;

/// <summary>HIDインターフェース1つ分の情報。</summary>
internal sealed record HidDevice(
    string Path,
    int InputLength,
    int OutputLength,
    int FeatureLength,
    ushort UsagePage,
    ushort Usage)
{
    /// <summary>共有読み書きで開く（ベンダーソフト等と共存するため）。</summary>
    public FileStream OpenStream(bool readWrite)
    {
        var access = Native.GenericRead | (readWrite ? Native.GenericWrite : 0u);
        var handle = Native.CreateFile(
            Path,
            access,
            Native.ShareRead | Native.ShareWrite,
            IntPtr.Zero,
            Native.OpenExisting,
            Native.AttrNormal | Native.FlagOverlapped,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(err, "HIDインターフェースを開けませんでした: " + Path);
        }

        var size = Math.Max(64, Math.Max(InputLength, OutputLength));
        return new FileStream(
            handle,
            readWrite ? FileAccess.ReadWrite : FileAccess.Read,
            size,
            isAsync: true);
    }
}

/// <summary>
/// 出力レポート送信→入力レポート受信をタイムアウト付きで行うセッション
/// （Corsair Bragi 用）。すべて overlapped I/O。
/// </summary>
internal sealed class HidReportSession : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly int _inputLength;
    private readonly int _outputLength;
    private bool _disposed;

    private HidReportSession(SafeFileHandle handle, HidDevice device)
    {
        _handle = handle;
        _inputLength = Math.Max(1, device.InputLength);
        _outputLength = Math.Max(1, device.OutputLength);
    }

    public static bool TryOpen(HidDevice device, out HidReportSession? session, out int error)
    {
        var handle = Native.CreateFile(
            device.Path,
            Native.GenericRead | Native.GenericWrite,
            Native.ShareRead | Native.ShareWrite,
            IntPtr.Zero,
            Native.OpenExisting,
            Native.AttrNormal | Native.FlagOverlapped,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            handle.Dispose();
            session = null;
            return false;
        }

        error = 0;
        session = new HidReportSession(handle, device);
        return true;
    }

    public void Flush()
    {
        _ = Native.HidD_FlushQueue(_handle);
    }

    public bool TryWrite(byte[] data, int timeoutMs, out int error)
    {
        var buffer = new byte[_outputLength];
        Array.Copy(data, buffer, Math.Min(data.Length, buffer.Length));
        return OverlappedIo(write: true, buffer, timeoutMs, out _, out error);
    }

    /// <summary>入力レポートを1つ読む。先頭の 0x00 レポートIDは落とす。</summary>
    public bool TryRead(int timeoutMs, out byte[] report, out int error)
    {
        var buffer = new byte[_inputLength];
        if (!OverlappedIo(write: false, buffer, timeoutMs, out var transferred, out error)
            || transferred <= 0)
        {
            report = Array.Empty<byte>();
            if (error == 0)
            {
                error = -1;
            }

            return false;
        }

        var offset = buffer[0] == 0 ? 1 : 0;
        var length = Math.Max(0, transferred - offset);
        report = new byte[length];
        Array.Copy(buffer, offset, report, 0, length);
        error = 0;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _handle.Dispose();
    }

    private bool OverlappedIo(bool write, byte[] buffer, int timeoutMs, out int transferred, out int error)
    {
        transferred = 0;
        error = 0;
        var evt = Native.CreateEvent(IntPtr.Zero, true, false, null);
        if (evt == IntPtr.Zero)
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }

        var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var overlapped = new Native.Overlapped { EventHandle = evt };
            var started = write
                ? Native.WriteFile(_handle, pinned.AddrOfPinnedObject(), (uint)buffer.Length, IntPtr.Zero, ref overlapped)
                : Native.ReadFile(_handle, pinned.AddrOfPinnedObject(), (uint)buffer.Length, IntPtr.Zero, ref overlapped);
            if (!started)
            {
                var startError = Marshal.GetLastWin32Error();
                if (startError != 997) // ERROR_IO_PENDING
                {
                    error = startError;
                    return false;
                }
            }

            var wait = Native.WaitForSingleObject(evt, (uint)Math.Max(0, timeoutMs));
            if (wait != 0) // WAIT_OBJECT_0 以外
            {
                _ = Native.CancelIoEx(_handle, ref overlapped);
                _ = Native.GetOverlappedResult(_handle, ref overlapped, out var done, true);
                transferred = (int)done;
                error = wait == 0xFFFFFFFF ? Marshal.GetLastWin32Error() : -2; // -2 = timeout
                return false;
            }

            if (!Native.GetOverlappedResult(_handle, ref overlapped, out var completed, false))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            transferred = (int)completed;
            return true;
        }
        finally
        {
            pinned.Free();
            _ = Native.CloseHandle(evt);
        }
    }
}

/// <summary>HIDデバイス列挙とフィーチャーレポート送受信。</summary>
internal static class Hid
{
    public static IReadOnlyList<HidDevice> Enumerate(int vendorId, int productId)
        => EnumerateCore(vendorId, productId);

    public static IReadOnlyList<HidDevice> EnumerateVendor(int vendorId)
        => EnumerateCore(vendorId, null);

    private static IReadOnlyList<HidDevice> EnumerateCore(int vendorId, int? productId)
    {
        Native.HidD_GetHidGuid(out var guid);
        var set = Native.SetupDiGetClassDevs(
            ref guid, IntPtr.Zero, IntPtr.Zero,
            Native.DigcfPresent | Native.DigcfDeviceInterface);
        if (set == new IntPtr(-1))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetupDiGetClassDevs に失敗しました。");
        }

        try
        {
            var result = new List<HidDevice>();
            for (uint i = 0; ; i++)
            {
                var data = new Native.DeviceInterfaceData
                {
                    Size = (uint)Marshal.SizeOf<Native.DeviceInterfaceData>(),
                };
                if (!Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err == 259) // ERROR_NO_MORE_ITEMS
                    {
                        break;
                    }

                    throw new Win32Exception(err, "SetupDiEnumDeviceInterfaces に失敗しました。");
                }

                _ = Native.SetupDiGetDeviceInterfaceDetail(
                    set, ref data, IntPtr.Zero, 0, out var required, IntPtr.Zero);
                if (required == 0)
                {
                    continue;
                }

                var buffer = Marshal.AllocHGlobal((int)required);
                try
                {
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!Native.SetupDiGetDeviceInterfaceDetail(
                            set, ref data, buffer, required, out _, IntPtr.Zero))
                    {
                        continue;
                    }

                    var path = Marshal.PtrToStringUni(IntPtr.Add(buffer, sizeof(uint)));
                    if (string.IsNullOrWhiteSpace(path) || !Matches(path, vendorId, productId))
                    {
                        continue;
                    }

                    var caps = GetCaps(path);
                    result.Add(new HidDevice(
                        path,
                        caps.InputLength,
                        caps.OutputLength,
                        caps.FeatureLength,
                        caps.UsagePage,
                        caps.Usage));
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return result;
        }
        finally
        {
            _ = Native.SetupDiDestroyDeviceInfoList(set);
        }
    }

    public static bool TrySetFeature(string path, byte[] report, out int error)
    {
        using var handle = OpenForFeature(path, out error);
        if (handle is null)
        {
            return false;
        }

        if (!Native.HidD_SetFeature(handle, report, report.Length))
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }

        error = 0;
        return true;
    }

    public static bool TryGetFeature(string path, byte[] reportBuffer, out int error)
    {
        using var handle = OpenForFeature(path, out error);
        if (handle is null)
        {
            return false;
        }

        if (!Native.HidD_GetFeature(handle, reportBuffer, reportBuffer.Length))
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }

        error = 0;
        return true;
    }

    private static SafeFileHandle? OpenForFeature(string path, out int error)
    {
        var handle = Native.CreateFile(
            path,
            Native.GenericRead | Native.GenericWrite,
            Native.ShareRead | Native.ShareWrite,
            IntPtr.Zero,
            Native.OpenExisting,
            Native.AttrNormal,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return null;
        }

        error = 0;
        return handle;
    }

    private static bool Matches(string path, int vendorId, int? productId)
    {
        var needle = productId is { } pid
            ? $"vid_{vendorId:x4}&pid_{pid:x4}"
            : $"vid_{vendorId:x4}&";
        return path.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct Caps(
        int InputLength, int OutputLength, int FeatureLength, ushort UsagePage, ushort Usage);

    private static Caps GetCaps(string path)
    {
        using var handle = Native.CreateFile(
            path, 0, Native.ShareRead | Native.ShareWrite,
            IntPtr.Zero, Native.OpenExisting, Native.AttrNormal, IntPtr.Zero);
        if (handle.IsInvalid || !Native.HidD_GetPreparsedData(handle, out var preparsed))
        {
            return default;
        }

        try
        {
            if (Native.HidP_GetCaps(preparsed, out var caps) != 0x00110000)
            {
                return default;
            }

            return new Caps(
                caps.InputReportByteLength,
                caps.OutputReportByteLength,
                caps.FeatureReportByteLength,
                caps.UsagePage,
                caps.Usage);
        }
        finally
        {
            _ = Native.HidD_FreePreparsedData(preparsed);
        }
    }
}

internal static class Native
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint ShareRead = 0x00000001;
    public const uint ShareWrite = 0x00000002;
    public const uint OpenExisting = 3;
    public const uint AttrNormal = 0x00000080;
    public const uint FlagOverlapped = 0x40000000;
    public const uint DigcfPresent = 0x00000002;
    public const uint DigcfDeviceInterface = 0x00000010;

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInterfaceData
    {
        public uint Size;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Overlapped
    {
        public UIntPtr Internal;
        public UIntPtr InternalHigh;
        public IntPtr Pointer;
        public IntPtr EventHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;

        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    public static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    public static extern int HidP_GetCaps(IntPtr preparsedData, out HidpCaps capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_SetFeature(SafeFileHandle device, byte[] reportBuffer, int reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetFeature(SafeFileHandle device, [Out] byte[] reportBuffer, int reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_FlushQueue(SafeFileHandle device);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", SetLastError = true)]
    public static extern IntPtr SetupDiGetClassDevs(
        ref Guid classGuid, IntPtr enumerator, IntPtr parentWindow, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid,
        uint memberIndex, ref DeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true)]
    public static extern bool SetupDiGetDeviceInterfaceDetail(
        IntPtr deviceInfoSet, ref DeviceInterfaceData deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize,
        out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateEvent(
        IntPtr eventAttributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(
        SafeFileHandle file, IntPtr buffer, uint bytesToRead,
        IntPtr bytesRead, ref Overlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteFile(
        SafeFileHandle file, IntPtr buffer, uint bytesToWrite,
        IntPtr bytesWritten, ref Overlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetOverlappedResult(
        SafeFileHandle file, ref Overlapped overlapped,
        out uint bytesTransferred, bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CancelIoEx(SafeFileHandle file, ref Overlapped overlapped);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition,
        uint flagsAndAttributes, IntPtr templateFile);
}
