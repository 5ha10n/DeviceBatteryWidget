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

/// <summary>マウス（Maya X / Scimitar）の残量。</summary>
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
