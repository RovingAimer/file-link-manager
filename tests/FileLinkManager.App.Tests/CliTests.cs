using System.IO;
using System.Text.Json;
using FileLinkManager.App.Presentation;
using FileLinkManager.Infrastructure.Links;
using FileLinkManager.Infrastructure.Storage;
using FileLinkManager.Domain.Links;

namespace FileLinkManager.App.Tests;

public sealed class CliTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("flm-cli-").FullName;
    private readonly string mutex = @"Local\FLM.Test." + Guid.NewGuid().ToString("N");
    private string Source => Path.Combine(root, "原始 source.txt");
    private string Link => Path.Combine(root, "入口 link.txt");
    private string Data => Path.Combine(root, "data");
    private string Exe => Path.Combine(root, "My Portable.exe");
    private string User => Path.Combine(root, "user");
    private string Results => Path.Combine(root, "results");
    private string Database => Path.Combine(Data, "link-records.json");

    public void Dispose()
    {
        if (new DirectoryInfo(Link).LinkTarget is not null && Directory.Exists(Link)) Directory.Delete(Link);
        Directory.Delete(root, true);
    }

    private JsonElement Run(int expected, params string[] args)
    {
        using var output = new MemoryStream();
        var code = Cli.CliHost.Run(args, Exe, User, Results, mutex, output);
        var json = JsonSerializer.Deserialize<JsonElement>(output.ToArray());
        Assert.True(expected == code, $"Expected {expected}, received {code}: {json}");
        Assert.Equal(code == 0, json.GetProperty("success").GetBoolean());
        return json;
    }

    [Fact]
    public void PreviewAndInvalidRequestsNeverChangeDisk()
    {
        File.WriteAllText(Source, "original");
        Run(0, "--help");
        Run(0, "--cli", "create", "hardlink", "--source", Source, "--link", Link, "--dry-run", "--json");
        Run(2, "--cli", "create", "hardlink", "--source", "relative", "--link", Link);
        Run(2, "--cli", "create", "hardlink", "--source", Source, "--link", Link, "--dryrun");
        Run(2, "--cli", "create", "hardlink", "--source", Source, "--link", Link, "--link", Link);
        Run(2, "--cli", "delete", "--link", Source, "--confirm");
        Run(2, "--cli", "stats", "--result-id", @"..\outside");
        Assert.False(File.Exists(Link));
        Assert.False(Directory.Exists(Data));
    }

    [Fact]
    public void CreateQueryInspectAndConfirmedDeleteUseOneDatabase()
    {
        File.WriteAllText(Source, "unchanged");
        Run(0, "--cli", "group-create", "--name", "个人");
        var created = Run(0, "--cli", "create", "hardlink", "--source", Source, "--link", Link,
            "--name", "项目", "--group", "个人");
        var id = created.GetProperty("data").GetProperty("id").GetString()!;
        Assert.Equal("unchanged", File.ReadAllText(Link));
        var before = File.ReadAllBytes(Database);
        var search = Run(0, "--cli", "list", "--search", "项目", "--limit", "1");
        Assert.Equal(id, search.GetProperty("data").GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal(1, Run(0, "--cli", "stats").GetProperty("data").GetProperty("currentValid").GetInt32());
        Assert.Equal("valid", Run(0, "--cli", "inspect", "--id", id).GetProperty("data").GetProperty("status").GetString());
        Run(2, "--cli", "delete", "--id", id);
        Run(0, "--cli", "delete", "--id", id, "--dry-run");
        Assert.Equal(before, File.ReadAllBytes(Database));
        Assert.True(File.Exists(Link));
        Run(0, "--cli", "delete", "--id", id, "--confirm");
        Assert.False(File.Exists(Link));
        Assert.Equal("unchanged", File.ReadAllText(Source));
        Run(3, "--cli", "delete", "--id", id, "--confirm");
    }

    [Fact]
    public void StoreFailureStopsCreationBeforeNativeMutation()
    {
        File.WriteAllText(Source, "test");
        Directory.CreateDirectory(Data);
        File.WriteAllText(Database, """{"schemaVersion":900,"devices":[],"records":[]}""");
        var error = Run(3, "--cli", "create", "hardlink", "--source", Source, "--link", Link);
        Assert.Equal("read_only", error.GetProperty("code").GetString());
        Assert.False(File.Exists(Link));
        Assert.True(Run(0, "--cli", "list").GetProperty("data").GetProperty("readOnly").GetBoolean());
    }

    [Fact]
    public void ConcurrentWriterReturnsBusyWhileQueriesRemainAvailable()
    {
        using var locked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            using var guard = new Mutex(true, mutex);
            locked.Set();
            release.Wait();
            guard.ReleaseMutex();
        });
        thread.Start();
        try
        {
            Assert.True(locked.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal("busy", Run(4, "--cli", "group-create", "--name", "occupied").GetProperty("code").GetString());
            Run(0, "--cli", "list");
            Assert.False(Directory.Exists(Data));
        }
        finally
        {
            release.Set();
            thread.Join();
        }
    }

    [Fact]
    public async Task ImportedHardLinkRequiresMatchingSourceAndNeverAuthorizesDeletion()
    {
        File.WriteAllText(Source, "original");
        var other = Path.Combine(root, "another.txt");
        File.WriteAllText(other, "different");
        await new WindowsFileLinkService().CreateAsync(new LinkRequest(Source, Link, FileLinkType.FileHardLink), default);
        Run(3, "--cli", "register", "--link", Link);
        Run(3, "--cli", "register", "--link", Link, "--source", other);
        Run(0, "--cli", "register", "--link", Link, "--source", Source);
        Run(3, "--cli", "register", "--link", Link, "--source", Source);
        var db = await new JsonLinkRecordStore(Data).LoadAsync(default);
        var record = Assert.Single(db.Records);
        Assert.Equal(3, db.SchemaVersion);
        Assert.False(new LinkRecordRowViewModel(record, record.DeviceKey).CanOperate);
        Run(3, "--cli", "delete", "--id", record.Id.ToString(), "--confirm");
        Assert.True(File.Exists(Link));
        Run(0, "--cli", "unregister", "--id", record.Id.ToString(), "--confirm");
        Assert.Empty((await new JsonLinkRecordStore(Data).LoadAsync(default)).Records);
        Assert.True(File.Exists(Link));
    }

    [Fact]
    public void ResultIdIsExclusiveAndCannotReplayAnOperation()
    {
        var id = Guid.NewGuid().ToString("N");
        Run(0, "--cli", "stats", "--result-id", id);
        var file = Path.Combine(Results, id + ".json");
        var result = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(file));
        Assert.Equal(id, result.GetProperty("requestId").GetString());
        Run(5, "--cli", "group-create", "--name", "replay", "--result-id", id);
        Assert.False(Directory.Exists(Data));
    }

    [Fact]
    public async Task ImportedJunctionIsVisibleAndProtectedFromBusinessLayerDeletion()
    {
        Directory.CreateDirectory(Source);
        await new WindowsFileLinkService().CreateAsync(new LinkRequest(Source, Link, FileLinkType.DirectoryJunction), default);
        Run(0, "--cli", "register", "--link", Link, "--dry-run");
        Assert.False(File.Exists(Database));
        Run(0, "--cli", "register", "--link", Link);
        var store = new JsonLinkRecordStore(Data);
        var item = Assert.Single((await store.LoadAsync(default)).Records);
        var deletion = new FileLinkManager.Application.Links.DeleteLinksUseCase(
            new WindowsFileLinkService(), store, new FileLinkManager.Infrastructure.Devices.WindowsDeviceIdentityProvider());
        Assert.IsType<FileLinkManager.Application.Links.DeleteLinkRejected>(
            await deletion.ExecuteAsync(item.Id, true, default));
        Assert.True(Directory.Exists(Link));
    }

    [Fact]
    public void ExistingManagedLinksStayOnSchemaTwoAndRejectConflictingImports()
    {
        File.WriteAllText(Source, "test");
        Run(0, "--cli", "create", "hardlink", "--link", Link, "--source", Source);
        Assert.Equal(2, JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Database)).GetProperty("schemaVersion").GetInt32());
        Run(3, "--cli", "register", "--link", Link, "--source", Source);
    }

    [Fact]
    public void HelpRejectsInvalidUsageAndVersionIsTheProductVersion()
    {
        Run(2, "--cli", "unknown");
        var version = Run(0, "--version").GetProperty("version").GetString();
        Assert.Equal("1.2.0", version);
        Assert.True(Run(0, "--cli", "help").GetProperty("data").GetProperty("commands").GetArrayLength() >= 5);
    }

    [Fact]
    public void SkillUsesPortableCopyAndProtectsUserEdits()
    {
        var portable = Path.Combine(root, "SKILL.md");
        var installed = Path.Combine(User, ".agents", "skills", "file-link-manager", "SKILL.md");
        Run(0, "--cli", "skill", "install");
        Assert.DoesNotContain(root, File.ReadAllText(portable), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Exe, File.ReadAllText(installed), StringComparison.Ordinal);
        Run(0, "--cli", "skill", "install");
        Run(0, "--cli", "skill", "uninstall");
        Assert.True(File.Exists(portable));
        Assert.False(File.Exists(installed));
        File.WriteAllText(installed, "my skill");
        Run(3, "--cli", "skill", "install");
        Run(3, "--cli", "skill", "uninstall");
        Assert.Equal("my skill", File.ReadAllText(installed));
    }
}
