namespace DeviceBatteryWidget;

/// <summary>INZONE Buds の残量。null は「その値が取れていない」。</summary>
internal sealed record InzoneReading
{
    public int? Left { get; init; }
    public int? Right { get; init; }
    public int? Case { get; init; }
    public bool TransmitterFound { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public string? Error { get; init; }

    public bool HasValue => Left is not null || Right is not null || Case is not null;
}

/// <summary>Xbox コントローラーの残量段階（XInput の4段階。% ではない）。</summary>
internal enum BatteryBand
{
    Empty,  // 0〜10%
    Low,    // 10〜40%
    Medium, // 40〜70%
    Full,   // 70〜100%
}

/// <summary>
/// コントローラー（Xbox / DualSense）の残量。
/// DualSense は Percent、Xbox は Band（4段階）で表す。両方 null でも
/// Connected=true なら「接続中だが残量が取れていない」。
/// </summary>
internal sealed record ControllerReading
{
    public int? Percent { get; init; }
    public BatteryBand? Band { get; init; }
    public bool Charging { get; init; }
    public bool Full { get; init; }
    /// <summary>有線接続（残量表示の対象外だが接続はしている）。</summary>
    public bool Wired { get; init; }
    /// <summary>true=接続確認済み / false=未接続が確定 / null=不明（取得待ち）</summary>
    public bool? Connected { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public string? Error { get; init; }
}

/// <summary>Bluetooth 機器1台の残量（名前はサービス接尾辞を取り除いたもの）。</summary>
internal sealed record BluetoothDeviceReading(string Name, int Percent);

/// <summary>
/// Bluetooth 機器の残量一覧。Windows に残量を報告している機器だけが入る。
/// Devices が空なら「対象機器が見つかっていない」。
/// </summary>
internal sealed record BluetoothReading
{
    public IReadOnlyList<BluetoothDeviceReading> Devices { get; init; } =
        Array.Empty<BluetoothDeviceReading>();
    public DateTimeOffset? UpdatedAt { get; init; }
    public string? Error { get; init; }
}

/// <summary>マウス（Maya X / Scimitar / Rival 3 Wireless）の残量。</summary>
internal sealed record MouseReading
{
    public int? Percent { get; init; }
    public bool Charging { get; init; }
    public bool Full { get; init; }
    public bool DongleFound { get; init; }
    /// <summary>true=接続確認済み / false=未接続が確定 / null=不明（取得待ち）</summary>
    public bool? Connected { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public string? Error { get; init; }
}
