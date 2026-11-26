using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using VpkToConfigs.Core;

namespace VpkToConfigs;

internal static class Program
{
    private const uint AttachParentProcess = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [STAThread]
    public static int Main(string[] args)
    {
        AppSettings.MigrateLegacyAppData();

        if (ShouldRunCli(args))
        {
            EnsureConsole();
            try
            {
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch
            {
                // ignore if redirected
            }

            try
            {
                return CliRunner.RunAsync(args).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("Error");
                Console.Error.WriteLine(e);
                return 1;
            }
        }

        string? initialInput = args.Length == 1 && !string.IsNullOrWhiteSpace(args[0])
            ? Path.GetFullPath(args[0])
            : null;

        try
        {
            var app = new App();
            app.InitializeComponent();
            var window = new MainWindow(initialInput);
            return app.Run(window);
        }
        catch (Exception e)
        {
            try
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                File.WriteAllText(Path.Combine(AppSettings.DataDir, "crash.log"), e.ToString());
            }
            catch
            {
                // ignore
            }

            System.Windows.MessageBox.Show($"启动失败:\n{e.Message}\n\n详情已写入 crash.log", "VpkToConfigs 错误",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return 1;
        }
    }

    private static bool ShouldRunCli(string[] args)
    {
        if (args.Length == 0)
        {
            return false;
        }

        // Single dragged file/folder -> open GUI pre-loaded with that path
        if (args.Length == 1 && !args[0].StartsWith("-", StringComparison.Ordinal) && args[0] != "/?")
        {
            return false;
        }

        // Any flags, help, or multiple positional arguments -> CLI mode
        return args.Any(a => a.StartsWith("-", StringComparison.Ordinal) || a == "/?") || args.Length > 1;
    }

    private static void EnsureConsole()
    {
        if (Console.IsOutputRedirected || Console.IsErrorRedirected)
        {
            return;
        }

        if (!AttachConsole(AttachParentProcess))
        {
            AllocConsole();
        }
    }
}
