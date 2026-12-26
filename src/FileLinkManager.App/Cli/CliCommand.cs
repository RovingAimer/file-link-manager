using System.IO;

namespace FileLinkManager.App.Cli;

internal sealed class CliCommand
{
    public static readonly string[] Usage =
    [
        "--cli list [--search text] [--group name] [--limit 1..500] [--offset n]",
        "--cli stats | groups | version | help",
        "--cli inspect --id GUID",
        "--cli create junction|hardlink|file-symlink|dir-symlink --source absolute --link absolute [--name text] [--group name] [--dry-run]",
        "--cli register --link absolute [--source absolute] [--name text] [--group name] [--dry-run]",
        "--cli delete --id GUID (--dry-run | --confirm) [--confirm-missing]",
        "--cli unregister --id GUID --confirm",
        "--cli group-create --name text",
        "--cli skill export|install|uninstall"
    ];

    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
    public string Name { get; }
    public string? Subject { get; private init; }
    public string? this[string key] => values.GetValueOrDefault(key);
    public bool Preview => values.ContainsKey("--dry-run");
    public bool Writes => !Preview && Name is "create" or "delete" or "register" or "unregister" or "group-create";

    private CliCommand(string name) => Name = name;

    public string Required(string key) => this[key] ?? throw new ArgumentException($"Missing {key}.");

    public int Number(string key, int fallback, int low, int high)
    {
        if (this[key] is not { } value) return fallback;
        return int.TryParse(value, out var n) && n >= low && n <= high
            ? n : throw new ArgumentException($"Invalid {key}.");
    }

    public string Absolute(string key)
    {
        var input = Required(key);
        if (input != input.Trim() || !Path.IsPathFullyQualified(input) ||
            input.StartsWith(@"\\.\", StringComparison.Ordinal) || input.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            input.Contains('"'))
            throw new ArgumentException($"{key} needs an absolute drive or UNC path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
    }

    public static CliCommand Parse(string[] args)
    {
        if (args is ["--help"] or ["--version"]) return new CliCommand(args[0][2..]);
        if (args.Length < 2 || args[0] != "--cli") throw new ArgumentException("Use --help or --cli <command>.");
        var name = args[1];
        string[] allowed = name switch
        {
            "list" => ["--search", "--group", "--offset", "--limit"],
            "create" or "register" => ["--link", "--source", "--name", "--group", "--dry-run"],
            "delete" => ["--id", "--confirm", "--confirm-missing", "--dry-run"],
            "unregister" => ["--id", "--confirm"],
            "inspect" => ["--id"],
            "group-create" => ["--name"],
            "stats" or "help" or "version" or "groups" or "skill" => [],
            _ => throw new ArgumentException("Unknown command. Use --help.")
        };
        int start = name is "create" or "skill" ? 3 : 2;
        var cmd = new CliCommand(name) { Subject = start == 3 ? args.ElementAtOrDefault(2) : null };
        if (start == 3 && cmd.Subject is null) throw new ArgumentException("Missing subcommand.");
        for (int i = start; i < args.Length; i++)
        {
            var key = args[i];
            if (key != "--json" && !allowed.Contains(key)) throw new ArgumentException($"Unknown option {key}.");
            string value = "true";
            if (key is not ("--confirm" or "--dry-run" or "--confirm-missing" or "--json"))
            {
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Missing value for {key}.");
                value = args[i];
            }
            if (!cmd.values.TryAdd(key, value)) throw new ArgumentException($"Duplicate option {key}.");
        }
        if (name is "delete" or "unregister" &&
            (cmd.Preview == cmd.values.ContainsKey("--confirm") || (cmd.Preview && cmd["--confirm-missing"] != null)))
            throw new ArgumentException("Choose --confirm for removal or --dry-run for a delete preview.");
        return cmd;
    }
}
