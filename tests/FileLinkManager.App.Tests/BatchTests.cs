using System.IO;
using System.Text;
using System.Text.Json;
using FileLinkManager.App.Cli;
using FileLinkManager.Domain.Links;
using FileLinkManager.Infrastructure.Links;

namespace FileLinkManager.App.Tests;

public sealed class BatchTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("flm-batch-").FullName;
    private readonly string mutex = @"Local\flm.batch.test." + Guid.NewGuid().ToString("N");
    private string Manifest => Path.Combine(root, "清单 with spaces.json");
    private string Database => Path.Combine(root, "data", "link-records.json");
    private string Source(int i) => Path.Combine(root, "源 目录", $"source {i}");
    private string Link(int i) => Path.Combine(root, "多层 入口", "子目录", $"link {i}");

    public BatchTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Link(0))!);
        for (int i = 0; i < 20; i++)
        {
            Directory.CreateDirectory(Source(i));
            File.WriteAllText(Path.Combine(Source(i), "keep.txt"), $"original {i}");
        }
    }

    private object Create(int i) => new { op = "create", type = "junction", source = Source(i), link = Link(i) };
    private static JsonElement[] Items(JsonElement json) => json.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
    private static string Status(JsonElement item) => item.GetProperty("status").GetString()!;
    private static Guid Id(JsonElement item) => item.GetProperty("id").GetGuid();

    private JsonElement Call(int expected, params string[] args)
    {
        using var output = new MemoryStream();
        var exit = CliHost.Run(args, Path.Combine(root, "App.exe"), root, root, mutex, output);
        var json = JsonSerializer.Deserialize<JsonElement>(output.ToArray());
        Assert.True(exit == expected, $"Expected {expected}, got {exit}: {json}");
        Assert.Equal(exit == 0, json.GetProperty("success").GetBoolean());
        return json;
    }

    private JsonElement Batch(int expected, object[] items, bool preview = false)
    {
        File.WriteAllText(Manifest, JsonSerializer.Serialize(new { items }), new UTF8Encoding(true));
        var request = Guid.NewGuid().ToString("N");
        var json = Call(expected, "--cli", "batch", "--file", Manifest, preview ? "--dry-run" : "--json", "--result-id", request);
        var disk = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(root, request + ".json")));
        Assert.Equal(json.GetRawText(), disk.GetRawText());
        Assert.Equal(request, json.GetProperty("requestId").GetString());
        Assert.Equal(expected, json.GetProperty("exitCode").GetInt32());
        Assert.Equal(items.Length, Items(json).Length);
        Assert.Equal(Environment.ProcessId, json.GetProperty("data").GetProperty("processId").GetInt32());
        return json;
    }

    [Fact]
    public void PreflightResumeVerifyAndDeleteTwentyInOrder()
    {
        var all = Enumerable.Range(0, 20).Select(Create).ToArray();
        Assert.All(Items(Batch(0, all, true)), item => Assert.Equal("would_create", Status(item)));
        Assert.False(File.Exists(Database));
        Assert.False(Directory.Exists(Link(0)));
        var first = Items(Batch(0, all[..16]));
        var original = File.ReadAllBytes(Database);
        var second = Items(Batch(0, all));
        Assert.Equal(first.Select(Id), second.Take(16).Select(Id));
        Assert.All(second.Take(16), item => Assert.Equal("skipped", Status(item)));
        Assert.All(second.Skip(16), item => Assert.Equal("created", Status(item)));
        Assert.Equal(original, File.ReadAllBytes(Database + ".bak"));
        var saved = File.ReadAllBytes(Database);
        Assert.All(Items(Batch(0, all)), item => Assert.Equal("skipped", Status(item)));
        Assert.All(Items(Batch(0, second.Select(x => (object)new { op = "inspect", id = Id(x) }).ToArray())),
            item => Assert.Equal("verified", Status(item)));
        var deletes = second.Select(x => (object)new { op = "delete", id = Id(x), confirm = true }).ToArray();
        Assert.All(Items(Batch(0, deletes, true)), item => Assert.Equal("would_delete", Status(item)));
        Assert.Equal(saved, File.ReadAllBytes(Database));
        Assert.All(Items(Batch(0, deletes)), item => Assert.Equal("deleted", Status(item)));
        Assert.All(Items(Batch(0, deletes)), item => Assert.Equal("skipped", Status(item)));
        for (int i = 0; i < 20; i++)
        {
            Assert.False(Directory.Exists(Link(i)));
            Assert.Equal($"original {i}", File.ReadAllText(Path.Combine(Source(i), "keep.txt")));
        }
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(Database)!).Length);
    }

    [Fact]
    public void LaterConflictPreventsEarlierCreationAndReportsUnexecutedItems()
    {
        Directory.CreateDirectory(Link(1));
        var result = Items(Batch(3, [Create(0), Create(1), Create(2)]));
        Assert.Equal(new[] { "not_run", "failed", "not_run" }, result.Select(Status));
        Assert.False(Directory.Exists(Link(0)));
        Assert.True(Directory.Exists(Link(1)));
        Assert.False(File.Exists(Database));
    }

    [Fact]
    public void ReplacedTargetAndUnconfirmedDeleteAreRejected()
    {
        var id = Id(Items(Batch(0, [Create(0)]))[0]);
        Batch(3, [new { op = "delete", id }]);
        Assert.True(Directory.Exists(Link(0)));
        Directory.Delete(Link(0));
        Directory.CreateSymbolicLink(Link(0), Source(1));
        Batch(3, [Create(1), Create(0)]);
        Batch(3, [new { op = "delete", id, confirm = true }]);
        Assert.False(Directory.Exists(Link(1)));
        Assert.Equal(Source(1), new DirectoryInfo(Link(0)).LinkTarget);
    }

    [Fact]
    public void SelfCycleAliasCrossCycleDuplicateAndInvalidInputAreBlocked()
    {
        Batch(3, [new { op = "create", type = "junction", source = Source(0), link = Path.Combine(Source(0), "loop") }]);
        Directory.CreateSymbolicLink(Link(5), Source(0));
        Batch(3, [new { op = "create", type = "junction", source = Source(0), link = Path.Combine(Link(5), "loop") }]);
        Batch(3, [new { op = "create", type = "junction", source = Source(0), link = Path.Combine(Source(1), "a") },
                  new { op = "create", type = "junction", source = Source(1), link = Path.Combine(Source(0), "b") }]);
        Batch(3, [Create(1), Create(1)]);
        Batch(3, [Create(1), new { op = "create", type = "junction", source = @"relative", link = Link(0) }]);
        Assert.False(File.Exists(Database));
        foreach (var text in new[] { "{}", """{"items":[]}""", """{"items":[{"op":"run","cmd":"x"}]}""",
                     """{"items":[{"op":"create","op":"delete"}]}""" })
        {
            File.WriteAllText(Manifest, text);
            Call(2, "--cli", "batch", "--file", Manifest);
        }
    }

    [Fact]
    public async Task ExternalRecordNeverAuthorizesBatchDeleteOrSkip()
    {
        await new WindowsFileLinkService().CreateAsync(new LinkRequest(Source(1), Link(1), FileLinkType.DirectoryJunction), default);
        var id = Call(0, "--cli", "register", "--link", Link(1)).GetProperty("data").GetProperty("id").GetGuid();
        Batch(3, [Create(1)]);
        Batch(3, [new { op = "delete", id, confirm = true }]);
        Assert.True(Directory.Exists(Link(1)));
    }

    [Fact]
    public void DamagedPrimaryPreventsEveryWriteEvenWithBackup()
    {
        Batch(0, [Create(0)]);
        Batch(0, [Create(1)]);
        File.WriteAllText(Database, "{");
        var failed = Batch(3, [Create(2)]);
        Assert.Equal("read_only", failed.GetProperty("code").GetString());
        Assert.False(Directory.Exists(Link(2)));
        Assert.Equal("{", File.ReadAllText(Database));
    }

    [Fact]
    public void SharingViolationStopsDeleteAndKeepsTheCompletedPrefix()
    {
        object HardLink(int i) => new { op = "create", type = "hardlink",
            source = Path.Combine(Source(i), "keep.txt"), link = Link(i) };
        var creates = Items(Batch(0, [HardLink(0), HardLink(1), HardLink(2)]));
        var deletes = creates.Select(x => (object)new { op = "delete", id = Id(x), confirm = true }).ToArray();
        using (File.Open(Link(1), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var results = Items(Batch(6, deletes));
            Assert.Equal(new[] { "deleted", "failed", "not_run" }, results.Select(Status));
            Assert.False(File.Exists(Link(0)));
            Assert.True(File.Exists(Link(1)));
            Assert.True(File.Exists(Link(2)));
        }
        Assert.Equal(new[] { "skipped", "deleted", "deleted" }, Items(Batch(0, deletes)).Select(Status));
        for (int i = 0; i < 3; i++)
            Assert.Equal($"original {i}", File.ReadAllText(Path.Combine(Source(i), "keep.txt")));
    }

    [Fact]
    public void MalformedPendingJournalBlocksWritesAndPreservesEvidence()
    {
        var dir = Directory.CreateDirectory(Path.GetDirectoryName(Database)!);
        var pending = Path.Combine(dir.FullName, "link-records.batch.pending");
        File.WriteAllText(pending, "invalid");
        Assert.True(Call(0, "--cli", "list").GetProperty("data").GetProperty("readOnly").GetBoolean());
        Batch(5, [Create(0)]);
        Assert.Equal("invalid", File.ReadAllText(pending));
        Assert.False(Directory.Exists(Link(0)));
    }

    [Fact]
    public void OneBatchSupportsAllTypesAndKeepsMetadataAcrossResume()
    {
        Call(0, "--cli", "group-create", "--name", "测试 分组");
        var items = new[] { "junction", "dir-symlink", "file-symlink", "hardlink" }
            .Select((type, i) => (object)new { op = "create", type, link = Link(i),
                source = i < 2 ? Source(i) : Path.Combine(Source(i), "keep.txt"),
                name = $"例子 {i}", group = "测试 分组" }).ToArray();
        var created = Items(Batch(0, items));
        Assert.All(created, row => Assert.Equal("valid", row.GetProperty("verification").GetString()));
        var original = File.ReadAllBytes(Database);
        Assert.All(Items(Batch(0, items)), row => Assert.Equal("skipped", Status(row)));
        Assert.Equal(4, Items(Call(0, "--cli", "list", "--group", "测试 分组")).Length);
        Batch(3, [new { op = "create", type = "junction", link = Link(0), source = Source(0), name = "改名" }]);
        Assert.Equal(original, File.ReadAllBytes(Database));
        var mixed = Items(Batch(0, [new { op = "inspect", id = Id(created[0]) }, Create(10),
            new { op = "delete", id = Id(created[2]), confirm = true }]));
        Assert.Equal(new[] { "verified", "created", "deleted" }, mixed.Select(Status));
        Assert.True(File.Exists(Path.Combine(Source(2), "keep.txt")));
    }

    [Fact]
    public void MissingRecordRequiresSeparateConfirmationAndNeverClaimsReusedPaths()
    {
        var id = Id(Items(Batch(0, [Create(0)]))[0]);
        Directory.Delete(Link(0));
        var missing = new { op = "delete", id, confirm = true, confirmMissing = true };
        Batch(3, [Create(0)]);
        Batch(3, [new { op = "delete", id, confirm = true }]);
        Assert.Equal("confirmed_missing", Items(Batch(0, [missing]))[0].GetProperty("reason").GetString());
        Directory.CreateDirectory(Link(0));
        Batch(3, [missing]);
        Assert.True(Directory.Exists(Link(0)));
    }

    [Fact]
    public async Task WriterBusyRejectsWholeBatchBeforeExecution()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            using var guard = new FileLinkManager.Infrastructure.Runtime.WindowsApplicationInstanceGuard(mutex);
            Assert.True(guard.TryAcquire());
            ready.SetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        });
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(Items(Batch(4, [Create(0), Create(1)])), x => Assert.Equal("not_run", Status(x)));
            Assert.False(File.Exists(Database));
        }
        finally { release.Set(); await holder; }
    }

    [Fact]
    public void AmbiguousWindowsPathsAreRejectedBeforeOtherItemsExecute()
    {
        foreach (var path in new[] { Link(2) + ".", Link(2) + ":stream", Link(2) + ".*", Path.Combine(root, "NUL.txt") })
        {
            Batch(3, [Create(0), new { op = "create", type = "junction", source = Source(2), link = path }], true);
        }
    }

    [Fact]
    public void ResolvedAliasCannotDeleteTheHardLinkSourceItself()
    {
        var src = Path.Combine(Source(0), "keep.txt");
        var alias = Path.Combine(Link(5), "keep.txt");
        // Simulate a previously distinct parent being redirected to the source after registration.
        Directory.CreateDirectory(Link(5));
        var id = Id(Items(Batch(0, [new { op = "create", type = "hardlink", source = src, link = alias }]))[0]);
        File.Delete(alias);
        Directory.Delete(Link(5));
        Directory.CreateSymbolicLink(Link(5), Source(0));
        Batch(3, [new { op = "delete", id, confirm = true }], true);
        Assert.Equal("original 0", File.ReadAllText(src));
    }

    [Fact]
    public void NewLinkCannotCloseACycleThroughOtherStoredDirectories()
    {
        var a = Path.Combine(Source(0), "to-1");
        var b = Path.Combine(Source(1), "to-2");
        var c = Path.Combine(Source(2), "to-0");
        Batch(0, [new { op = "create", type = "junction", source = Source(1), link = a },
                  new { op = "create", type = "dir-symlink", source = Source(2), link = b }]);
        try
        {
            Batch(3, [Create(0), new { op = "create", type = "junction", source = Source(0), link = c }], true);
            Assert.False(Directory.Exists(c));
        }
        finally
        {
            Directory.Delete(a);
            Directory.Delete(b);
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < 20; i++)
            if (Directory.Exists(Link(i)) && new DirectoryInfo(Link(i)).LinkTarget is not null)
                Directory.Delete(Link(i));
        Directory.Delete(root, true);
    }
}
