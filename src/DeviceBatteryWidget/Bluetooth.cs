using System.Runtime.InteropServices;
using System.Text;

namespace DeviceBatteryWidget;

/// <summary>
/// Bluetooth 機器の汎用残量取得（実験的対応・実機未検証）。
///
/// Windows が Bluetooth 機器の残量を保持している場合、PnP デバイス
/// プロパティ DEVPKEY_Bluetooth_Battery（{104EA319-...} PID 2）に
/// % 値が入る（Windows の設定画面で % が出る機器が対象）。
/// SetupAPI で現在接続中のデバイスを列挙し、このプロパティを持つ
/// ものだけを拾う。WinRT は使わない。
///
/// 注意点:
/// - プロパティは機器本体のノードではなく、Hands-Free AG などの
///   サービス用子ノードに付いていることが多い。そのため列挙は
///   Bluetooth クラスに絞らず全クラスを対象にし、名前の
///   サービス接尾辞（" Hands-Free AG" 等）は取り除く。
/// - 同じ機器が複数ノードで見つかることがあるため、ContainerId
///   （無ければ整形後の名前）で重複を取り除く。
/// - 残量を Windows に報告しない機器や、2.4GHz レシーバー接続の
///   機器はここには出てこない。
/// - ペアリング済みだが切断中の機器も、古い残量プロパティが
///   残ったまま列挙されてしまう。そのため接続状態は、残量のある
///   サービス用子ノードではなく、同じ ContainerId の本体ノード
///   （BTHENUM\DEV_... / BTHLE\DEV_...）の IsConnected
///   （{83DA6326-...} PID 15）で判定する。サービス用子ノード自身の
///   IsConnected は、接続中でも False になることがある
///   （2026-12-28 実機確認: 接続中の BS-2 Hands-Free AG で False）。
///   本体ノードが見つからない場合だけ子ノード自身の値を使い、
///   どちらも不明な場合は表示する（誤って隠さないため）。
/// - 専用行（INZONE / Xbox / DualSense 等）で表示中の機器は、
///   名前の部分一致で除外する（ベストエフォート）。
/// </summary>
internal sealed class BluetoothPoller
{
    /// <summary>表示する Bluetooth 機器の最大数（ウィジェットが巨大化しないため）。</summary>
    public const int MaxDevices = 8;

    // DEVPKEY_Bluetooth_Battery
    private static readonly DevPropKey BatteryKey = new(
        new Guid("104ea319-6ee2-4701-bd47-8ddbf425bbe5"), 2);
    // DEVPKEY_Device_FriendlyName
    // 注意: fmtid は {A45C254E-DF1C-4EFD-8020-67D146A850E0}。
    // 以前は誤った GUID を使っていたため、実機で残量は読めても
    // 名前が一切取れず全機器が除外されていた（2026-12-28 実機確認）。
    private static readonly DevPropKey FriendlyNameKey = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
    // DEVPKEY_NAME（FriendlyName が無いときの予備）
    private static readonly DevPropKey NameKey = new(
        new Guid("b725f130-47ef-101a-a5f1-02608c9eebac"), 10);
    // DEVPKEY_Device_DeviceDesc（最後の予備。ドライバー説明文の場合がある）
    private static readonly DevPropKey DeviceDescKey = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);
    // DEVPKEY_Device_ContainerId
    private static readonly DevPropKey ContainerIdKey = new(
        new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
    // DEVPKEY_Device_IsConnected（本体ノードで読む。子ノードでは当てにならない）
    private static readonly DevPropKey IsConnectedKey = new(
        new Guid("83da6326-97a6-4088-9453-a1923f573b29"), 15);

    // 名前から取り除くサービス接尾辞（長いものから順に判定する）
    private static readonly string[] ServiceSuffixes =
    {
        " Hands-Free AG",
        " Hands-Free HF",
        " Hands-Free",
        " Avrcp Transport",
        " Avrcp トランスポート",
    };

    /// <summary>
    /// 残量を報告している Bluetooth 機器を列挙する。
    /// excludeNameFragments に部分一致する名前の機器は除外する
    /// （専用行で表示中の機器との二重表示防止）。
    /// </summary>
    public BluetoothReading Poll(IReadOnlyCollection<string> excludeNameFragments)
    {
        try
        {
            var candidates = EnumerateCandidates();
            Log.Debug($"Bluetooth 候補: {candidates.Count} 件");

            foreach (var c in candidates)
            {
                var hit = excludeNameFragments.FirstOrDefault(f =>
                    c.CleanName.Contains(f, StringComparison.OrdinalIgnoreCase));
                if (hit is not null)
                {
                    Log.Debug($"Bluetooth 除外（専用行と重複）: name=\"{c.CleanName}\" " +
                              $"value={c.Percent}% fragment=\"{hit}\"");
                }
            }

            var devices = candidates
                .Where(c => !excludeNameFragments.Any(f =>
                    c.CleanName.Contains(f, StringComparison.OrdinalIgnoreCase)))
                // 接尾辞を取り除いていない（本体ノードらしい）ものを優先して重複除去
                .OrderByDescending(c => c.NameWasClean)
                .GroupBy(c => c.DedupeKey, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(c => c.CleanName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.CleanName, StringComparer.Ordinal)
                .ToList();

            if (devices.Count > MaxDevices)
            {
                Log.Debug($"Bluetooth 機器が {devices.Count} 件のため先頭 {MaxDevices} 件だけ表示します");
                devices = devices.Take(MaxDevices).ToList();
            }

            return new BluetoothReading
            {
                Devices = devices
                    .Select(c => new BluetoothDeviceReading(c.CleanName, c.Percent))
                    .ToList(),
                UpdatedAt = DateTimeOffset.Now,
            };
        }
        catch (Exception ex)
        {
            Log.Info("Bluetooth 取得エラー: " + ex);
            return new BluetoothReading { Error = ex.Message };
        }
    }

    private sealed record Candidate(
        string RawName, string CleanName, bool NameWasClean,
        int Percent, string DedupeKey);

    private sealed record PendingCandidate(
        string? RawName, string? DeviceDesc, int Percent,
        Guid? ContainerId, string InstanceId, bool? OwnConnected);

    /// <summary>
    /// 本体ノード（BTHENUM\DEV_... / BTHLE\DEV_...）を走査して
    /// ContainerId → 機器名 と ContainerId → 接続中か の対応を作る。
    /// Classic と LE の本体ノードが同じ ContainerId を共有する場合は、
    /// どちらか一方でも接続中なら接続中とみなす。
    /// </summary>
    private static (Dictionary<Guid, string> Names, Dictionary<Guid, bool> Connected)
        ReadContainerInfo(IntPtr devInfoSet)
    {
        var names = new Dictionary<Guid, string>();
        var connected = new Dictionary<Guid, bool>();
        var data = new Native.SpDevInfoData
        {
            CbSize = (uint)Marshal.SizeOf<Native.SpDevInfoData>(),
        };
        for (uint index = 0; index < 10000; index++)
        {
            data.CbSize = (uint)Marshal.SizeOf<Native.SpDevInfoData>();
            if (!Native.SetupDiEnumDeviceInfo(devInfoSet, index, ref data))
            {
                break;
            }

            var instanceId = ReadInstanceId(devInfoSet, ref data);
            if (!instanceId.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase)
                && !instanceId.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ReadContainerId(devInfoSet, ref data) is not { } guid || guid == Guid.Empty)
            {
                continue;
            }

            var name = ReadStringProperty(devInfoSet, ref data, FriendlyNameKey)
                       ?? ReadStringProperty(devInfoSet, ref data, NameKey);
            if (name is not null
                && (!names.TryGetValue(guid, out var existing)
                    || (CleanName(existing) != existing && CleanName(name) == name)))
            {
                names[guid] = name;
            }

            if (ReadBoolProperty(devInfoSet, ref data, IsConnectedKey) is { } isConnected)
            {
                connected[guid] = connected.TryGetValue(guid, out var prev)
                    ? prev || isConnected
                    : isConnected;
                Log.Debug($"Bluetooth 本体ノード: name=\"{name}\" connected={isConnected} " +
                          $"container={guid} instance={instanceId}");
            }
        }

        return (names, connected);
    }

    private static bool? ReadBoolProperty(
        IntPtr devInfoSet, ref Native.SpDevInfoData data, DevPropKey key)
    {
        var raw = ReadProperty(devInfoSet, ref data, key, out var type, out _);
        return raw is { Length: >= 1 } && type == Native.DevPropTypeBoolean
            ? raw[0] != 0
            : null;
    }

    /// <summary>名前が一切取れない機器用の汎用ラベル（末尾の識別子で区別する）。</summary>
    private static string FallbackLabel(string instanceId)
    {
        // インスタンスID末尾の Bluetooth アドレスらしい部分があれば下4桁を添える。
        var tail = instanceId.Split('\\').LastOrDefault() ?? "";
        var hex = new string(tail.Where(Uri.IsHexDigit).ToArray());
        return hex.Length >= 4
            ? $"Bluetooth機器 ({hex[^4..].ToUpperInvariant()})"
            : "Bluetooth機器";
    }

    private static List<Candidate> EnumerateCandidates()
    {
        var result = new List<Candidate>();
        var devInfoSet = Native.SetupDiGetClassDevs(
            IntPtr.Zero, null, IntPtr.Zero,
            Native.DigcfAllClasses | Native.DigcfPresent);
        if (devInfoSet == Native.InvalidHandleValue)
        {
            throw new InvalidOperationException(
                $"SetupDiGetClassDevs に失敗しました (Win32Error={Marshal.GetLastWin32Error()})");
        }

        try
        {
            var data = new Native.SpDevInfoData
            {
                CbSize = (uint)Marshal.SizeOf<Native.SpDevInfoData>(),
            };
            // 現在接続中のデバイスを全クラス列挙する。
            // 残量プロパティの有無を先に見るので、関係ないデバイスは
            // プロパティ1回の問い合わせで済む。
            var enumerated = 0;
            var pending = new List<PendingCandidate>();
            for (uint index = 0; index < 10000; index++)
            {
                data.CbSize = (uint)Marshal.SizeOf<Native.SpDevInfoData>();
                if (!Native.SetupDiEnumDeviceInfo(devInfoSet, index, ref data))
                {
                    Log.Debug($"Bluetooth 列挙終了: {enumerated} 件 " +
                              $"(Win32Error={Marshal.GetLastWin32Error()})");
                    break; // 列挙終了（ERROR_NO_MORE_ITEMS）
                }

                enumerated++;

                var percent = ReadBatteryPercent(devInfoSet, ref data);
                if (percent is not { } value)
                {
                    continue;
                }

                var instanceId = ReadInstanceId(devInfoSet, ref data);
                var friendlyName = ReadStringProperty(devInfoSet, ref data, FriendlyNameKey);
                var name = ReadStringProperty(devInfoSet, ref data, NameKey);
                var deviceDesc = ReadStringProperty(devInfoSet, ref data, DeviceDescKey);
                var containerId = ReadContainerId(devInfoSet, ref data);
                var ownConnected = ReadBoolProperty(devInfoSet, ref data, IsConnectedKey);
                Log.Debug($"Bluetooth 残量ノード: value={value}% " +
                          $"friendly=\"{friendlyName}\" name=\"{name}\" desc=\"{deviceDesc}\" " +
                          $"ownConnected={ownConnected} " +
                          $"container={containerId} instance={instanceId}");
                pending.Add(new PendingCandidate(
                    friendlyName ?? name, deviceDesc, value, containerId, instanceId,
                    ownConnected));
            }

            // 接続状態と名前の補完のため、本体ノードをもう一度走査する。
            var (containerNames, containerConnected) = pending.Count > 0
                ? ReadContainerInfo(devInfoSet)
                : (new Dictionary<Guid, string>(), new Dictionary<Guid, bool>());

            foreach (var p in pending)
            {
                // 切断中機器の古い残量を除外する。本体ノードの接続状態を
                // 優先し、本体ノードが無い場合だけ子ノード自身の値を使う。
                // どちらも不明な場合は表示する（誤って隠さないため）。
                bool? connected = p.ContainerId is { } cg
                                  && containerConnected.TryGetValue(cg, out var cc)
                    ? cc
                    : p.OwnConnected;
                if (connected == false)
                {
                    Log.Debug($"Bluetooth 除外（切断中）: value={p.Percent}% " +
                              $"ownConnected={p.OwnConnected} " +
                              $"containerConnected={(p.ContainerId is { } g2 && containerConnected.TryGetValue(g2, out var v2) ? v2 : null)} " +
                              $"instance={p.InstanceId}");
                    continue;
                }

                var rawName = p.RawName;
                if (rawName is null
                    && p.ContainerId is { } guid && containerNames.TryGetValue(guid, out var sibling))
                {
                    rawName = sibling;
                    Log.Debug($"Bluetooth 名前を本体ノードから取得: name=\"{rawName}\" " +
                              $"instance={p.InstanceId}");
                }

                // 名前がどうしても取れなくても、残量が読めている機器を
                // 除外しない。説明文、それも無ければ汎用ラベルで表示する。
                rawName ??= p.DeviceDesc;
                var cleanName = rawName is not null
                    ? CleanName(rawName.Trim())
                    : FallbackLabel(p.InstanceId);
                Log.Debug($"Bluetooth 候補ノード: name=\"{rawName}\" clean=\"{cleanName}\" " +
                          $"value={p.Percent}% container={p.ContainerId} instance={p.InstanceId}");

                var dedupeKey = p.ContainerId is { } cid && cid != Guid.Empty
                    ? "container:" + cid
                    : "name:" + cleanName;
                result.Add(new Candidate(
                    rawName?.Trim() ?? cleanName, cleanName,
                    rawName is not null && rawName.Trim() == cleanName,
                    p.Percent, dedupeKey));
            }
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return result;
    }

    private static string CleanName(string name)
    {
        foreach (var suffix in ServiceSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && name.Length > suffix.Length)
            {
                return name[..^suffix.Length].TrimEnd();
            }
        }

        return name;
    }

    /// <summary>DEVPKEY_Bluetooth_Battery を読む。0〜100 のときだけ値を返す。</summary>
    private static int? ReadBatteryPercent(IntPtr devInfoSet, ref Native.SpDevInfoData data)
    {
        var raw = ReadProperty(devInfoSet, ref data, BatteryKey, out var type, out var error);
        if (raw is null || raw.Length == 0)
        {
            // ERROR_NOT_FOUND (1168) は「プロパティなし」で正常。
            // それ以外で読めなかった場合は原因切り分けのため残す。
            if (error != 0 && error != 1168)
            {
                Log.Debug($"Bluetooth 残量プロパティ読み取り失敗: " +
                          $"instance={ReadInstanceId(devInfoSet, ref data)} Win32Error={error}");
            }

            return null;
        }

        // ドライバーによって型が違う可能性があるため、数値型を一通り受ける。
        int? value = type switch
        {
            Native.DevPropTypeByte => raw[0],
            Native.DevPropTypeSByte => (sbyte)raw[0],
            Native.DevPropTypeUInt16 when raw.Length >= 2 => BitConverter.ToUInt16(raw, 0),
            Native.DevPropTypeInt16 when raw.Length >= 2 => BitConverter.ToInt16(raw, 0),
            Native.DevPropTypeUInt32 when raw.Length >= 4 => (int)BitConverter.ToUInt32(raw, 0),
            Native.DevPropTypeInt32 when raw.Length >= 4 => BitConverter.ToInt32(raw, 0),
            _ => null,
        };
        // 255 など範囲外は「不明」の意味で使われることがあるため除外する。
        if (value is not (>= 0 and <= 100))
        {
            Log.Debug($"Bluetooth 残量プロパティありだが不採用: " +
                      $"instance={ReadInstanceId(devInfoSet, ref data)} " +
                      $"type=0x{type:X} length={raw.Length} " +
                      $"bytes={BitConverter.ToString(raw)} value={value}");
            return null;
        }

        return value;
    }

    private static string? ReadStringProperty(
        IntPtr devInfoSet, ref Native.SpDevInfoData data, DevPropKey key)
    {
        var raw = ReadProperty(devInfoSet, ref data, key, out var type, out _);
        if (raw is null || raw.Length < 2
            || (type != Native.DevPropTypeString && type != Native.DevPropTypeStringList))
        {
            return null;
        }

        // UTF-16LE。StringList の場合は最初の文字列だけ使う。
        var text = Encoding.Unicode.GetString(raw);
        var nul = text.IndexOf('\0');
        if (nul >= 0)
        {
            text = text[..nul];
        }

        text = text.Trim();
        return text.Length > 0 ? text : null;
    }

    private static Guid? ReadContainerId(IntPtr devInfoSet, ref Native.SpDevInfoData data)
    {
        var raw = ReadProperty(devInfoSet, ref data, ContainerIdKey, out var type, out _);
        return raw is { Length: >= 16 } && type == Native.DevPropTypeGuid
            ? new Guid(raw.AsSpan(0, 16))
            : null;
    }

    private static string ReadInstanceId(IntPtr devInfoSet, ref Native.SpDevInfoData data)
    {
        var buffer = new StringBuilder(512);
        return Native.SetupDiGetDeviceInstanceId(
                   devInfoSet, ref data, buffer, (uint)buffer.Capacity, out _)
            ? buffer.ToString()
            : "(取得不可)";
    }

    /// <summary>
    /// デバイスプロパティを読む。プロパティが無い場合は null。
    /// 公式手順どおり、まずバッファなしで必要サイズと型を取得し、
    /// そのサイズちょうどのバッファで読み直す。
    /// （固定バッファ＋成功時の RequiredSize で切り取る方式は、
    /// ドライバー／プロパティによって RequiredSize の入り方に
    /// 差があると、値があるのに長さ0として捨ててしまう恐れがある。）
    /// </summary>
    private static byte[]? ReadProperty(
        IntPtr devInfoSet, ref Native.SpDevInfoData data, DevPropKey key,
        out uint type, out int win32Error)
    {
        type = 0;
        win32Error = 0;

        // 1回目: サイズと型だけ取得する（成功はしないのが正常）。
        if (Native.SetupDiGetDeviceProperty(
                devInfoSet, ref data, ref key, out type,
                null, 0, out var required, 0))
        {
            // サイズ0のプロパティ。値なしとして扱う。
            return Array.Empty<byte>();
        }

        win32Error = Marshal.GetLastWin32Error();
        if (win32Error != 122 /* ERROR_INSUFFICIENT_BUFFER */ || required == 0 || required > 8192)
        {
            type = 0;
            return null;
        }

        // 2回目: 必要サイズちょうどで読む。
        var buffer = new byte[required];
        if (Native.SetupDiGetDeviceProperty(
                devInfoSet, ref data, ref key, out type,
                buffer, (uint)buffer.Length, out var actual, 0))
        {
            win32Error = 0;
            var length = actual is > 0 and <= 8192
                ? (int)Math.Min(actual, (uint)buffer.Length)
                : buffer.Length;
            return buffer.AsSpan(0, length).ToArray();
        }

        win32Error = Marshal.GetLastWin32Error();
        type = 0;
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid FmtId;
        public uint Pid;

        public DevPropKey(Guid fmtId, uint pid)
        {
            FmtId = fmtId;
            Pid = pid;
        }
    }

    private static class Native
    {
        public const uint DigcfPresent = 0x00000002;
        public const uint DigcfAllClasses = 0x00000004;

        public const uint DevPropTypeSByte = 0x00000002;
        public const uint DevPropTypeByte = 0x00000003;
        public const uint DevPropTypeInt16 = 0x00000004;
        public const uint DevPropTypeUInt16 = 0x00000005;
        public const uint DevPropTypeInt32 = 0x00000006;
        public const uint DevPropTypeUInt32 = 0x00000007;
        public const uint DevPropTypeGuid = 0x0000000D;
        public const uint DevPropTypeBoolean = 0x00000011;
        public const uint DevPropTypeString = 0x00000012;
        // DEVPROP_TYPE_STRING_LIST = DEVPROP_TYPEMOD_LIST (0x2000) | STRING
        public const uint DevPropTypeStringList = 0x00002012;

        public static readonly IntPtr InvalidHandleValue = new(-1);

        [StructLayout(LayoutKind.Sequential)]
        public struct SpDevInfoData
        {
            public uint CbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
            EntryPoint = "SetupDiGetClassDevsW")]
        public static extern IntPtr SetupDiGetClassDevs(
            IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiEnumDeviceInfo(
            IntPtr deviceInfoSet, uint memberIndex, ref SpDevInfoData deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
            EntryPoint = "SetupDiGetDevicePropertyW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiGetDeviceProperty(
            IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
            ref DevPropKey propertyKey, out uint propertyType,
            byte[]? propertyBuffer, uint propertyBufferSize,
            out uint requiredSize, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
            EntryPoint = "SetupDiGetDeviceInstanceIdW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiGetDeviceInstanceId(
            IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
            StringBuilder deviceInstanceId, uint deviceInstanceIdSize,
            out uint requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
    }
}
