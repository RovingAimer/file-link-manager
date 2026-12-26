using FileLinkManager.Application.Abstractions;
using FileLinkManager.Domain.Links;
using FileLinkManager.Domain.Storage;

namespace FileLinkManager.Application.Links;

/// <summary>Observes existing entries. Import and removal never change the native file system.</summary>
public sealed class ExternalLinks(IFileLinkService links, ILinkRecordStore store, IDeviceIdentityProvider devices)
{
    public async Task<PersistedLinkRecord?> RegisterAsync(string path, string? source,
        LinkRecordMetadata metadata, bool preview, CancellationToken token)
    {
        var database = await store.LoadAsync(token);
        var deviceKey = devices.GetCurrent().DeviceKey;
        if (database.Records.Any(r => r.DeviceKey == deviceKey && r.DeletedUtc is null &&
                string.Equals(path, r.LinkRecord.Request.LinkPath, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("This path is already registered.");

        var entry = await links.InspectAsync(path, token);
        if (entry.Status != LinkStatus.Valid || entry.Type is not { } type || entry.Fingerprint is not { } fingerprint)
            throw new InvalidOperationException(entry.Error ?? "A supported existing link is required.");

        string target;
        if (type == FileLinkType.FileHardLink)
        {
            if (source is null || string.Equals(path, source, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Hard links require a different --source path for the same file.");
            var original = await links.InspectAsync(source, token);
            if (original is not { Status: LinkStatus.Valid, Type: FileLinkType.FileHardLink } ||
                fingerprint.VolumeSerialNumber is null || string.IsNullOrEmpty(fingerprint.FileIdHex) ||
                original.Fingerprint?.VolumeSerialNumber != fingerprint.VolumeSerialNumber ||
                original.Fingerprint.FileIdHex != fingerprint.FileIdHex)
                throw new InvalidOperationException("The hard-link source identity does not match.");
            target = source;
        }
        else
        {
            target = fingerprint.NormalizedTargetPath ?? throw new InvalidOperationException("Missing link target.");
            if (!Path.IsPathFullyQualified(target) ||
                (source is not null && !string.Equals(source, target, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The link target does not match.");
        }

        var request = new LinkRequest(target, path, type);
        entry = entry with { Fingerprint = fingerprint with { NormalizedLinkPath = path, NormalizedTargetPath = target } };
        metadata = LinkRecordOrganizationService.ValidateMetadata(database, metadata);
        if (!LinkRegistration.IsUsable(request, entry))
            throw new InvalidOperationException("Incomplete link identity.");
        if (preview) return null;
        return await LinkRegistration.RegisterAsync(request, entry, store, devices, TimeProvider.System,
            metadata, token, external: true);
    }

    public async Task UnregisterAsync(Guid id, CancellationToken token)
    {
        var database = await store.LoadAsync(token);
        var deviceKey = devices.GetCurrent().DeviceKey;
        var record = database.Records.SingleOrDefault(r => r.Id == id && r.DeviceKey == deviceKey && r.IsExternal)
            ?? throw new InvalidOperationException("Only external records on this device can be unregistered.");
        await store.SaveAsync(database with { Records = database.Records.Where(r => r != record).ToArray() }, token);
    }
}
