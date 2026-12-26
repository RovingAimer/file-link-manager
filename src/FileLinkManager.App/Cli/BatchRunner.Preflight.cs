using System.IO;
using FileLinkManager.Application.Links;
using FileLinkManager.Domain.Links;
using FileLinkManager.Domain.Storage;
using FileLinkManager.Infrastructure.Paths;

namespace FileLinkManager.App.Cli;

internal sealed partial class BatchRunner
{
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Within(string path, string directory) =>
        Same(path, directory) || path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory :
            directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string ResolveEntry(string link)
    {
        var parent = Path.GetDirectoryName(link) ?? throw new ArgumentException("A volume root cannot be a link entry.");
        return Path.Combine(WindowsPathService.ResolveExisting(parent), Path.GetFileName(link));
    }

    private async Task PlanAsync(BatchStep step, LinkDatabase db, string device)
    {
        var item = step.Input;
        if (item.Op == "create")
        {
            if (item.Id.HasValue || item.Confirm.HasValue || item.ConfirmMissing.HasValue)
                throw new ArgumentException("create does not accept an id or confirmations.");
            step.Request = new LinkRequest(CliCommand.AbsolutePath(item.Source, "source"),
                CliCommand.AbsolutePath(item.Link, "link"), CliCommand.LinkType(item.Type));
            var groupId = item.Group is null ? (Guid?)null :
                db.Groups.SingleOrDefault(g => g.Name == item.Group)?.Id ?? throw new ArgumentException("Unknown group.");
            step.Metadata = new LinkRecordMetadata(item.Name, groupId).Normalize();
            step.Record = db.Records.SingleOrDefault(r => r.DeviceKey == device && r.DeletedUtc is null &&
                Same(r.LinkRecord.Request.LinkPath, step.Request.LinkPath));
            if (step.Record is { } existing)
            {
                var saved = existing.LinkRecord.Request;
                if (existing.IsExternal || saved.Type != step.Request.Type || !Same(saved.SourcePath, step.Request.SourcePath))
                    throw new InvalidOperationException("The path belongs to an external or conflicting record.");
                if ((item.Group is not null && existing.GroupId != groupId) ||
                    (item.Name is not null && step.Metadata.CustomName != existing.CustomName))
                    throw new InvalidOperationException("Requested metadata differs from the registered entry.");
            }
            step.RealSource = WindowsPathService.ResolveExisting(step.Request.SourcePath);
            if (step.Request.Type == FileLinkType.FileHardLink &&
                File.GetAttributes(step.Request.SourcePath).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("Hard-link sources must be ordinary files.");
        }
        else
        {
            if (item.Op is not ("inspect" or "delete") || item.Id is null || item.Id == Guid.Empty ||
                item.Link is not null || item.Source is not null || item.Type is not null ||
                item.Group is not null || item.Name is not null)
                throw new ArgumentException("Use create with paths, or inspect/delete with a record id only.");
            if (item.Op == "inspect" && (item.Confirm.HasValue || item.ConfirmMissing.HasValue))
                throw new ArgumentException("inspect does not accept confirmations.");
            if (item.Op == "delete" && !preview && item.Confirm != true)
                throw new ArgumentException("Each delete requires confirm=true.");
            step.Record = db.Records.SingleOrDefault(r => r.Id == item.Id && r.DeviceKey == device)
                ?? throw new InvalidOperationException("Unknown record on this device.");
            step.Request = step.Record.LinkRecord.Request;
            if (item.Op == "delete" && step.Record.IsExternal)
                throw new InvalidOperationException("External records cannot authorize deletion.");
            if (db.Records.Any(r => r.Id != item.Id && r.DeviceKey == device && r.DeletedUtc is null &&
                    Same(r.LinkRecord.Request.LinkPath, step.Request.LinkPath)))
                throw new InvalidOperationException("Another active record owns the same path.");
        }

        step.RealLink = ResolveEntry(step.Request.LinkPath);
        if (step.Op != "create" && step.Record?.DeletedUtc is null &&
            (File.Exists(step.Request.SourcePath) || Directory.Exists(step.Request.SourcePath)))
            step.RealSource = WindowsPathService.ResolveExisting(step.Request.SourcePath);
        step.Action = await CheckAsync(step);
    }

    private async Task<string> CheckAsync(BatchStep step)
    {
        var request = step.Request;
        if (!Same(ResolveEntry(request.LinkPath), step.RealLink) ||
            (step.RealSource.Length > 0 && !Same(WindowsPathService.ResolveExisting(request.SourcePath), step.RealSource)))
            throw new InvalidOperationException("The source or the link parent changed after preflight.");

        var entry = await links.InspectAsync(request.LinkPath, default);
        if (step.Record is null)
        {
            if (entry.Status != LinkStatus.Missing)
                throw new InvalidOperationException(entry.Error ?? "An unmanaged entry already occupies the link path.");
            var validation = links.Validate(request);
            if (!validation.IsValid) throw new InvalidOperationException(string.Join(" ", validation.Errors));
            return "create";
        }

        if (step.Record.DeletedUtc.HasValue)
        {
            if (step.Op != "delete" || entry.Status != LinkStatus.Missing)
                throw new InvalidOperationException("Deleted record or reused link path.");
            step.Verification = LinkStatus.Missing;
            return "skip_deleted";
        }

        var (status, reason) = LinkFingerprintReconciliation.Reconcile(step.Record.LinkRecord, entry);
        step.Verification = status;
        if (status == LinkStatus.Missing && step.Op == "delete" && step.Input.ConfirmMissing == true)
            return "confirm_missing";
        if (status != LinkStatus.Valid)
            throw new InvalidOperationException($"{status}: {reason ?? "Check the active record before continuing."}");
        if (request.Type == FileLinkType.FileHardLink)
        {
            // A file ID identifies the file, not the directory entry. A redirected parent
            // or short-name alias must never turn a managed link into the source name.
            if (Same(WindowsPathService.ResolveExisting(request.LinkPath),
                    WindowsPathService.ResolveExisting(request.SourcePath)))
                throw new InvalidOperationException("The hard link resolves to its own source entry.");
            var source = await links.InspectAsync(request.SourcePath, default);
            if (LinkFingerprintReconciliation.Reconcile(step.Record.LinkRecord, source).Status != LinkStatus.Valid)
                throw new InvalidOperationException("Hard-link source identity mismatch.");
        }
        return step.Op switch { "create" => "skip_existing", "inspect" => "inspect", _ => "delete" };
    }

    private void CheckDependencies(LinkDatabase db, string device)
    {
        // An entry changed by this batch must never become another operation's parent or source.
        var writes = steps.Where(s => s.Action is "create" or "delete" or "confirm_missing").ToArray();
        foreach (var step in writes)
        {
            current = step;
            foreach (var other in steps)
            {
                if (step != other && (Within(other.RealLink, step.RealLink) ||
                                      Within(other.Request.LinkPath, step.Request.LinkPath)))
                    throw new InvalidOperationException($"Duplicate or nested operation at index {other.Index}.");
                if (Within(other.Request.SourcePath, step.Request.LinkPath) ||
                    (other.RealSource.Length > 0 && Within(other.RealSource, step.RealLink)))
                    throw new InvalidOperationException($"The source at index {other.Index} depends on a mutated link.");
            }
        }

        // Use saved paths for unlisted records. Never crawl unrelated directories looking for links.
        static bool IsDirectory(LinkRequest r) =>
            r.Type is FileLinkType.DirectoryJunction or FileLinkType.DirectorySymbolicLink;
        var roots = steps.Where(s => s.Op == "create" && IsDirectory(s.Request)).ToArray();
        if (roots.Length == 0) return;
        var edges = roots.Select(s => (s.Request, s.RealLink, s.RealSource)).ToList();
        foreach (var record in db.Records)
        {
            var request = record.LinkRecord.Request;
            if (record.DeviceKey == device && record.DeletedUtc is null && IsDirectory(request))
                edges.Add((request, request.LinkPath, request.SourcePath));
        }

        // Iterative depth-first traversal also handles long pre-existing chains.
        var visited = new byte[edges.Count];
        var stack = new Stack<(int Node, int Next)>();
        for (int i = 0; i < roots.Length; i++)
        {
            if (visited[i] == 2) continue;
            current = roots[i];
            stack.Push((i, 0));
            while (stack.TryPop(out var frame))
            {
                var edge = edges[frame.Node];
                visited[frame.Node] = 1;
                int j = frame.Next;
                for (; j < edges.Count; j++)
                {
                    if (visited[j] == 2) continue;
                    var next = edges[j];
                    if (!Within(next.RealLink, edge.RealSource) &&
                        !Within(next.Request.LinkPath, edge.Request.SourcePath)) continue;
                    if (visited[j] == 1)
                        throw new InvalidOperationException("Directory link cycle in the manifest, records or resolved paths.");
                    stack.Push((frame.Node, j + 1));
                    stack.Push((j, 0));
                    break;
                }
                if (j == edges.Count) visited[frame.Node] = 2;
            }
        }
    }
}
