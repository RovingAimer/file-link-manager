using FileLinkManager.Application.Links;
using FileLinkManager.Domain.Links;
using FileLinkManager.Domain.Storage;
using FileLinkManager.Infrastructure.Devices;
using FileLinkManager.Infrastructure.Links;
using FileLinkManager.Infrastructure.Storage;

namespace FileLinkManager.App.Cli;

internal sealed class LinkCommands(string root)
{
    private readonly WindowsFileLinkService links = new();
    private readonly WindowsDeviceIdentityProvider devices = new();
    private readonly JsonLinkRecordStore store = new(root);

    public async Task<Reply> ExecuteAsync(CliCommand cmd)
    {
        var db = await store.LoadAsync(default);
        var diagnostics = store.LastLoadDiagnostics;
        if (cmd.Writes && diagnostics.IsReadOnly)
            return new(3, "read_only", Message: diagnostics.Message);
        var device = devices.GetCurrent().DeviceKey;
        var query = new LinkRecordQueryService();
        var groups = db.Groups.ToDictionary(g => g.Id, g => g.Name);
        Guid? groupId = cmd["--group"] is { } name
            ? db.Groups.SingleOrDefault(g => g.Name == name)?.Id ?? throw new InvalidOperationException("Unknown group.")
            : null;
        object Describe(PersistedLinkRecord r) => new
        {
            r.Id, r.CustomName, group = groups.GetValueOrDefault(r.GroupId ?? Guid.Empty),
            r.LinkRecord.Request.Type, r.LinkRecord.Request.SourcePath, r.LinkRecord.Request.LinkPath,
            r.Status, r.LastCheckedUtc, r.DeletedUtc, r.IsExternal
        };

        switch (cmd.Name)
        {
            case "stats":
                var stats = query.GetStatistics(db, device);
                return Reply.Ok(new { stats.HistoricalTotal, stats.CurrentValid, diagnostics.IsReadOnly, diagnostics.RecoveredFromBackup });
            case "groups":
                return Reply.Ok(db.Groups.OrderBy(g => g.SortOrder).Select(g => new { g.Id, g.Name }));
            case "group-create":
                var groupName = cmd.Required("--name").Trim();
                await new LinkRecordOrganizationService(store).CreateGroupAsync(groupName, default);
                return Reply.Ok(new { name = groupName });
            case "list":
                var offset = cmd.Number("--offset", 0, 0, int.MaxValue);
                var limit = cmd.Number("--limit", 50, 1, 500);
                var records = query.Query(db, new LinkRecordFilter(DeviceKey: device, GroupId: groupId));
                var matches = cmd["--search"] is { } text
                    ? records.Where(r => r.CustomName?.Contains(text, StringComparison.OrdinalIgnoreCase) == true ||
                        r.LinkRecord.Request.SourcePath.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                        r.LinkRecord.Request.LinkPath.Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray()
                    : records;
                return Reply.Ok(new
                {
                    total = matches.Count, offset, items = matches.Skip(offset).Take(limit).Select(Describe),
                    readOnly = diagnostics.IsReadOnly, diagnostics.RecoveredFromBackup, diagnostics.Message
                });
            case "create":
                var request = new LinkRequest(cmd.Absolute("--source"), cmd.Absolute("--link"), cmd.Subject switch
                {
                    "hardlink" => FileLinkType.FileHardLink,
                    "junction" => FileLinkType.DirectoryJunction,
                    "file-symlink" => FileLinkType.FileSymbolicLink,
                    "dir-symlink" => FileLinkType.DirectorySymbolicLink,
                    _ => throw new ArgumentException("Unknown link type.")
                });
                var metadata = new LinkRecordMetadata(cmd["--name"], groupId).Normalize();
                if (cmd.Preview)
                {
                    var validation = links.Validate(request);
                    return validation.IsValid ? Reply.Ok(new { dryRun = true, request, diagnostics.IsReadOnly })
                        : Reply.Rejected(string.Join(" ", validation.Errors));
                }
                var created = await new CreateLinkUseCase(links, store, devices).ExecuteAsync(request, metadata, default);
                return created switch
                {
                    CreatedAndRegistered ok => Reply.Ok(Describe(ok.Record)),
                    CreateLinkValidationFailed failed => Reply.Rejected(string.Join(" ", failed.Validation.Errors)),
                    CreatedButUnregistered partial => new(6, "created_unregistered", request, partial.RegistrationError),
                    _ => new(6, "created_unverified", request, "Inspect before retrying.")
                };
            case "register":
                var imported = await new ExternalLinks(links, store, devices).RegisterAsync(cmd.Absolute("--link"),
                    cmd["--source"] is null ? null : cmd.Absolute("--source"),
                    new LinkRecordMetadata(cmd["--name"], groupId), cmd.Preview, default);
                return Reply.Ok(imported is null ? new { dryRun = true, diagnostics.IsReadOnly } : Describe(imported));
        }

        if (!Guid.TryParse(cmd.Required("--id"), out var id) || id == Guid.Empty)
            throw new ArgumentException("Expected a record GUID.");
        var record = db.Records.SingleOrDefault(r => r.Id == id && r.DeviceKey == device && r.DeletedUtc is null);
        if (record is null) return Reply.Rejected("No active record for this device.");
        if (cmd.Name == "unregister")
        {
            await new ExternalLinks(links, store, devices).UnregisterAsync(id, default);
            return Reply.Ok(new { id, diskChanged = false });
        }

        if (cmd.Name == "inspect" || cmd.Preview)
        {
            if (cmd.Preview && record.IsExternal) return Reply.Rejected("External entries cannot be deleted.");
            var entry = await links.InspectAsync(record.LinkRecord.Request.LinkPath, default);
            var (status, reason) = LinkFingerprintReconciliation.Reconcile(record.LinkRecord, entry);
            return Reply.Ok(new { id, status, reason, record = Describe(record), dryRun = cmd.Preview, diagnostics.IsReadOnly });
        }
        if (cmd.Name != "delete") throw new ArgumentException("Unknown command.");
        var deleted = await new DeleteLinksUseCase(links, store, devices)
            .ExecuteAsync(id, cmd["--confirm-missing"] != null, default);
        return deleted switch
        {
            DeletedAndRegistered ok => Reply.Ok(new { record = Describe(ok.Record), ok.SourceCheckReason }),
            DeleteLinkRejected rejected => Reply.Rejected(rejected.Reason),
            MissingConfirmationRequired => new(3, "missing_confirmation", Message: "Confirm an absent entry separately."),
            DeletedButUnregistered partial => new(6, "deleted_unregistered", new { id }, partial.StorageError),
            _ => throw new InvalidOperationException("Unknown delete outcome.")
        };
    }
}
