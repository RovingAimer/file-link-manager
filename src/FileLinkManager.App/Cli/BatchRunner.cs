using System.Security.Principal;
using FileLinkManager.Application.Links;
using FileLinkManager.Domain.Links;
using FileLinkManager.Infrastructure.Devices;
using FileLinkManager.Infrastructure.Links;
using FileLinkManager.Infrastructure.Runtime;
using FileLinkManager.Infrastructure.Storage;

namespace FileLinkManager.App.Cli;

internal sealed partial class BatchRunner(string root, BatchStep[] steps, bool preview)
{
    private readonly WindowsFileLinkService links = new();
    private readonly WindowsDeviceIdentityProvider devices = new();
    private readonly JsonLinkRecordStore store = new(root);
    private BatchStep? current;
    private bool recovered;

    public static Reply Run(CliCommand cmd, string root, string mutex)
    {
        var manifest = BatchManifest.Read(cmd.Absolute("--file"));
        var items = manifest.Items.Select((input, index) => new BatchStep(input, index)).ToArray();
        var runner = new BatchRunner(root, items, cmd.Preview);
        bool writes = !cmd.Preview && items.Any(s => s.Op is "create" or "delete");
        // Acquire and release on the same thread, even when the asynchronous work switches threads.
        using var guard = writes ? new WindowsApplicationInstanceGuard(mutex) : null;
        if (guard is not null && !guard.TryAcquire())
            return runner.Finish(4, "busy", "Close the GUI or wait for the other writer to finish.");
        return Task.Run(() => runner.ExecuteAsync(writes)).GetAwaiter().GetResult();
    }

    private Reply Finish(int exit, string code, string? message = null)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new(exit, code, new
        {
            dryRun = preview, recovered, processId = Environment.ProcessId,
            elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
            total = steps.Length,
            completed = steps.Count(s => s.Status is "created" or "verified" or "deleted" or "would_create" or "would_delete"),
            skipped = steps.Count(s => s.Status == "skipped"),
            failed = steps.Count(s => s.Status == "failed"),
            notRun = steps.Count(s => s.Status == "not_run"),
            items = steps
        }, message);
    }

    private async Task<Reply> ExecuteAsync(bool writes)
    {
        try
        {
            if (writes) recovered = await store.RecoverBatchAsync();
            var db = await store.LoadAsync(default);
            if (store.LastLoadDiagnostics.IsReadOnly)
                return Finish(3, "read_only", store.LastLoadDiagnostics.Message);

            var device = devices.GetCurrent().DeviceKey;
            foreach (var step in steps)
            {
                current = step;
                await PlanAsync(step, db, device);
            }
            CheckDependencies(db, device);
            current = null;

            bool changes = writes && steps.Any(s => s.Action is "create" or "delete" or "confirm_missing");
            using var batch = changes ? new JsonLinkRecordStore.Batch(store, db) : null;
            foreach (var step in steps)
            {
                current = step;
                try { await ExecuteStepAsync(step, batch); }
                catch (Exception e)
                {
                    step.Status = "failed";
                    step.Reason = e.Message;
                    break;
                }
            }

            // Even if an operation failed, save the verified prefix before returning control.
            if (batch is not null)
            {
                try { await batch.CommitAsync(); }
                catch (Exception e) { return Finish(6, "recovery_pending", e.Message); }
            }
            return current is { Status: "failed" }
                ? Finish(6, "execution_failed", current.Reason)
                : Finish(0, "ok");
        }
        catch (Exception e)
        {
            if (current is null) return Finish(5, "storage_error", e.Message);
            current.Status = "failed";
            current.Reason = e.Message;
            return Finish(3, "preflight_failed", e.Message);
        }
    }

    private async Task ExecuteStepAsync(BatchStep step, JsonLinkRecordStore.Batch? batch)
    {
        if (!preview && batch is not null && await CheckAsync(step) != step.Action)
            throw new InvalidOperationException("Entry changed after preflight.");
        switch (step.Action)
        {
            case "skip_existing":
            case "skip_deleted":
                step.Status = "skipped";
                step.Reason = step.Action == "skip_existing" ? "managed_match" : "already_deleted";
                break;
            case "inspect":
                step.Status = "verified";
                break;
            case "create" when preview:
                step.Status = "would_create";
                break;
            case "delete" or "confirm_missing" when preview:
                step.Status = "would_delete";
                break;
            case "create":
                var created = await new CreateLinkUseCase(links, batch!, devices)
                    .ExecuteAsync(step.Request, step.Metadata, default);
                step.Record = created switch
                {
                    CreatedAndRegistered ok => ok.Record,
                    CreateLinkValidationFailed failed => throw new InvalidOperationException(string.Join(" ", failed.Validation.Errors)),
                    CreatedButUnregistered partial => throw new InvalidOperationException("Created but unregistered: " + partial.RegistrationError),
                    _ => throw new InvalidOperationException("Created but unverified. Inspect before retrying.")
                };
                if (await CheckAsync(step) != "skip_existing")
                    throw new InvalidOperationException("Could not verify creation.");
                step.Status = "created";
                break;
            case "delete" or "confirm_missing":
                var deleted = await new DeleteLinksUseCase(links, batch!, devices)
                    .ExecuteAsync(step.Record!.Id, step.Action == "confirm_missing", default);
                if (deleted is not DeletedAndRegistered saved)
                    throw new InvalidOperationException(deleted switch
                    {
                        DeleteLinkRejected rejected => rejected.Reason,
                        DeletedButUnregistered partial => "Deleted but unregistered: " + partial.StorageError,
                        _ => "Entry went missing. Check before confirming."
                    });
                step.Record = saved.Record;
                if (await CheckAsync(step) != "skip_deleted")
                    throw new InvalidOperationException("Could not verify deletion.");
                step.Reason = step.Action == "confirm_missing" ? "confirmed_missing" : saved.SourceCheckReason;
                step.Status = "deleted";
                break;
            default:
                throw new InvalidOperationException("Unknown batch action.");
        }
    }
}
