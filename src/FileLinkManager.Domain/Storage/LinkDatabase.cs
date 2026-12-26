namespace FileLinkManager.Domain.Storage;

public sealed record LinkDatabase(
    int SchemaVersion,
    IReadOnlyList<DeviceIdentity> Devices,
    IReadOnlyList<PersistedLinkRecord> Records)
{
    // Use schema 2 until an external entry requires the deletion guard in schema 3.
    public const int DefaultSchemaVersion = 2;
    public const int CurrentSchemaVersion = 3;

    public IReadOnlyList<LinkRecordGroup> Groups { get; init; } = Array.Empty<LinkRecordGroup>();

    public static LinkDatabase Empty() => new(
        DefaultSchemaVersion,
        Array.Empty<DeviceIdentity>(),
        Array.Empty<PersistedLinkRecord>());
}
