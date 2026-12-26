using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FileLinkManager.Application.Abstractions;
using FileLinkManager.Domain.Storage;

namespace FileLinkManager.Infrastructure.Storage;

public sealed partial class JsonLinkRecordStore
{
    private string PendingPath => Path.Combine(_dataRoot, "link-records.batch.pending");

    private static string Digest(LinkDatabase db) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(db, Compact)));

    // The caller holds the same writer mutex as the GUI for the entire batch.
    // Each flushed entry contains a single record, never a command to replay against the disk.
    private sealed record Change(DeviceIdentity Device, PersistedLinkRecord Record);

    public sealed class Batch : ILinkRecordStore, IDisposable
    {
        private readonly JsonLinkRecordStore owner;
        private readonly FileStream journal;
        private readonly string original;
        private bool failed;
        private bool changed;
        public LinkDatabase Current { get; private set; }

        public Batch(JsonLinkRecordStore store, LinkDatabase database)
        {
            if (store.LastLoadDiagnostics.IsReadOnly) throw new InvalidOperationException("Storage is read-only.");
            owner = store;
            Current = database;
            original = Digest(database);
            Directory.CreateDirectory(store._dataRoot);
            journal = new FileStream(owner.PendingPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.Read, 4096, FileOptions.WriteThrough);
            try { WriteLine(original); }
            catch { journal.Dispose(); throw; }
        }

        private void WriteLine(string line)
        {
            journal.Write(Encoding.UTF8.GetBytes(line + "\n"));
            journal.Flush(flushToDisk: true);
        }

        public Task<LinkDatabase> LoadAsync(CancellationToken token) => Task.FromResult(Current);

        public Task SaveAsync(LinkDatabase database, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // Creation appends. Do not renumber pre-existing records when the single-item
                // registration service normalizes historical group ordering.
                bool append = database.Records.Count == Current.Records.Count + 1;
                var record = append ? database.Records[^1] :
                    database.Records.Where((r, i) => r != Current.Records[i]).Single();
                var device = database.Devices.Single(d => d.DeviceKey == record.DeviceKey);
                var delta = new Change(device, record);
                var json = JsonSerializer.Serialize(delta, Compact);
                WriteLine(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))) + " " + json);
                Current = Apply(Current, delta);
                changed = true;
                return Task.CompletedTask;
            }
            catch (Exception e)
            {
                failed = true;
                throw new LinkRecordStoreException(owner.PendingPath, "Batch checkpoint failed. Keep the pending journal.", e);
            }
        }

        public async Task CommitAsync()
        {
            Dispose();
            if (failed) throw new IOException("Incomplete batch checkpoint. Preserve the pending journal.");
            if (changed) await owner.CommitBatchAsync(Current, original);
            File.Delete(owner.PendingPath);
        }

        public void Dispose() => journal.Dispose();
    }

    private static LinkDatabase Apply(LinkDatabase db, Change change)
    {
        var r = change.Record;
        if (r.IsExternal || r.DeviceKey != change.Device.DeviceKey)
            throw new InvalidDataException("Inconsistent batch record.");
        var prior = db.Records.SingleOrDefault(x => x.Id == r.Id);
        if (prior is not null && (prior.IsExternal || prior.DeviceKey != r.DeviceKey || prior.LinkRecord != r.LinkRecord))
            throw new InvalidDataException("Batch record identity changed.");
        var records = prior is null ? db.Records.Append(r).ToArray() :
            db.Records.Select(x => x.Id == r.Id ? r : x).ToArray();
        var devices = db.Devices.Any(d => d.DeviceKey == r.DeviceKey)
            ? db.Devices.Select(d => d.DeviceKey == r.DeviceKey ? change.Device : d).ToArray()
            : db.Devices.Append(change.Device).ToArray();
        return db with { Records = records, Devices = devices };
    }

    private async Task CommitBatchAsync(LinkDatabase database, string original)
    {
        // Check the original again inside the atomic install lock, including the absent-file case.
        await SaveCoreAsync(database, CancellationToken.None, original);
    }

    public async Task<bool> RecoverBatchAsync()
    {
        if (!File.Exists(PendingPath)) return false;
        var current = await LoadCoreAsync(default);
        if (LastLoadDiagnostics.IsReadOnly)
            throw new IOException("Cannot recover a batch over damaged or newer storage.");
        if (new FileInfo(PendingPath) is { Length: > 134217728 } or { LinkTarget: not null })
            throw new InvalidDataException("Unexpected batch journal size or link.");
        var bytes = await File.ReadAllBytesAsync(PendingPath);
        // A power loss can leave an incomplete last line. Replay only durable complete lines.
        int end = Array.LastIndexOf(bytes, (byte)'\n');
        if (end < 64) throw new InvalidDataException("Incomplete batch journal header.");
        var lines = new UTF8Encoding(false, true).GetString(bytes, 0, end).Split('\n');
        string original = lines[0];
        if (original.Length != 64 || !original.All(Uri.IsHexDigit)) throw new InvalidDataException("Bad journal header.");
        var recovered = current;
        foreach (string line in lines.Skip(1))
        {
            if (line.Length < 66 || line[64] != ' ' ||
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line[65..]))) != line[..64])
                throw new InvalidDataException("Invalid batch journal checksum.");
            var delta = JsonSerializer.Deserialize<Change>(line[65..], Compact)
                ?? throw new InvalidDataException("Missing batch entry.");
            recovered = Apply(recovered, delta);
        }
        ValidateDatabase(recovered, requireCurrentWritableSchema: true);
        if (Digest(recovered) != Digest(current))
        {
            if (Digest(current) != original) throw new InvalidDataException("The batch baseline changed. Preserve both files.");
            await CommitBatchAsync(recovered, original);
        }
        File.Delete(PendingPath);
        return true;
    }
}
