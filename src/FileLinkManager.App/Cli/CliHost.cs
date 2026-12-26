using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileLinkManager.Application.Abstractions;
using FileLinkManager.Domain.Errors;
using FileLinkManager.Infrastructure.Runtime;

namespace FileLinkManager.App.Cli;

internal sealed record Reply(int Exit, string Code, object? Data = null, string? Message = null)
{
    public static Reply Ok(object data) => new(0, "ok", data);
    public static Reply Rejected(string reason) => new(3, "rejected", Message: reason);
}

internal static class CliHost
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static int Run(string[] args, string exe, string userHome, string results, string mutex, Stream stdout)
    {
        string? requestId = null;
        FileStream? file = null;
        Reply reply;
        var operation = args.ElementAtOrDefault(1) ?? args.FirstOrDefault() ?? "help";
        try
        {
            // Reserve a new file before any mutation. An elevated process never accepts an output path.
            int index = Array.IndexOf(args, "--result-id");
            if (index >= 0)
            {
                if (!Guid.TryParseExact(args.ElementAtOrDefault(index + 1), "N", out var id) || id == Guid.Empty)
                    throw new ArgumentException("Expected a fresh GUID in N format for --result-id.");
                requestId = id.ToString("N");
                Directory.CreateDirectory(results);
                if (File.GetAttributes(results).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("The results directory must not be a reparse point.");
                file = new FileStream(Path.Combine(results, requestId + ".json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                args = [.. args[..index], .. args[(index + 2)..]];
            }

            var cmd = CliCommand.Parse(args);
            operation = cmd.Name;
            reply = Execute(cmd, exe, userHome, mutex);
        }
        catch (ArgumentException e) { reply = new(2, "invalid_arguments", Message: e.Message); }
        catch (InvalidOperationException e) { reply = Reply.Rejected(e.Message); }
        catch (LinkRecordStoreException e) { reply = new(5, "storage_error", Message: e.Reason); }
        catch (FileLinkException e) { reply = new(5, "native_error", Message: e.Message); }
        catch (Exception e) { reply = new(5, "error", Message: e.Message); }

        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = typeof(CliHost).Assembly.GetName().Version!.ToString(3),
                operation, requestId, exitCode = reply.Exit, success = reply.Exit == 0, reply.Code, reply.Message, reply.Data
            }, Options);
            if (file is not null)
            {
                file.Write(json);
                file.Dispose();
            }
            stdout.Write(json);
            stdout.WriteByte((byte)'\n');
            stdout.Flush();
            return reply.Exit;
        }
        catch (IOException) { return 5; }
        finally { file?.Dispose(); }
    }

    private static Reply Execute(CliCommand cmd, string exe, string home, string mutex)
    {
        if (cmd.Name is "help" or "version")
            return Reply.Ok(new { commands = CliCommand.Usage, resultId = "--result-id <32 hex digits>" });
        if (cmd.Name == "skill")
        {
            var files = new SkillFiles(exe, home);
            return Reply.Ok(new { path = files.Apply(cmd.Subject!) });
        }

        var root = Path.Combine(Path.GetDirectoryName(exe)!, "data");
        if (cmd.Name == "batch") return BatchRunner.Run(cmd, root, mutex);

        // Windows mutex ownership belongs to the calling thread. Keep it through the async commit.
        using var guard = cmd.Writes ? new WindowsApplicationInstanceGuard(mutex) : null;
        if (guard is not null && !guard.TryAcquire())
            return new(4, "busy", Message: "Close the GUI or wait for the other writer to finish.");
        return Task.Run(() => new LinkCommands(root).ExecuteAsync(cmd)).GetAwaiter().GetResult();
    }
}
