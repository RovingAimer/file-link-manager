using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FileLinkManager.App.Cli;

internal sealed class SkillFiles(string executable, string home)
{
    private const string Stamp = "<!-- FileLinkManager managed ";
    private string Portable => Path.Combine(Path.GetDirectoryName(executable)!, "SKILL.md");
    private string Installed => Path.Combine(home, ".agents", "skills", "file-link-manager", "SKILL.md");

    private static string Template()
    {
        using var stream = typeof(SkillFiles).Assembly.GetManifestResourceStream("FileLinkManager.SKILL.md")
            ?? throw new InvalidOperationException("The embedded skill is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n").TrimEnd() + "\n";
    }

    private static string Managed(string text) =>
        text + Stamp + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))) + " -->\n";

    private string LocalText() => Managed(Template().Replace("<!-- executable -->",
        "Installed executable (literal path):\n\n    " + executable, StringComparison.Ordinal));

    private static string? Existing(string path)
    {
        if (!File.Exists(path)) return null;
        var file = new FileInfo(path);
        if (file.LinkTarget is not null || file.Length > 128 * 1024)
            throw new InvalidOperationException("Refusing to replace an unrelated file: " + path);
        return File.ReadAllText(path).ReplaceLineEndings("\n");
    }

    private static void Save(string path, string content)
    {
        var old = Existing(path);
        if (old == content) return;
        if (old is not null)
        {
            int index = old.LastIndexOf(Stamp, StringComparison.Ordinal);
            if (index < 0 || Managed(old[..index]) != old)
                throw new InvalidOperationException("Preserving a custom or edited skill: " + path);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(Encoding.UTF8.GetBytes(content));
        try { File.Move(temporary, path, overwrite: old is not null); }
        finally { File.Delete(temporary); }
    }

    public static SkillFiles Current() => new(Environment.ProcessPath!,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public string Status
    {
        get
        {
            try
            {
                var current = Existing(Installed);
                return current is null ? "未安装" : current == LocalText() ? "已安装" : "已修改或路径已变更";
            }
            catch (Exception) { return "无法读取"; }
        }
    }

    public string Apply(string action)
    {
        if (action == "uninstall")
        {
            var text = Existing(Installed);
            if (text is not null && text != LocalText())
                throw new InvalidOperationException("Refusing to remove a different or modified skill.");
            if (text is not null) File.Delete(Installed);
            return Installed;
        }
        if (action is not ("install" or "export")) throw new ArgumentException("Use skill install, export or uninstall.");
        Save(Portable, Managed(Template()));
        if (action == "export") return Portable;
        Save(Installed, LocalText());
        return Installed;
    }
}
