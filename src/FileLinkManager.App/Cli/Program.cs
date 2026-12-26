using System.IO;
using FileLinkManager.Infrastructure.Runtime;

namespace FileLinkManager.App.Cli;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            return new App().Run();
        }

        return CliHost.Run(args, Environment.ProcessPath!,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FileLinkManager", "Results"),
            WindowsApplicationInstanceGuard.DefaultMutexName, Console.OpenStandardOutput());
    }
}
