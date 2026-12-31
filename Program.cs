using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using VpkToConfigs.Core;

namespace VpkToConfigs;

internal static class Program
{
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private static readonly object CrashLogLock = new();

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
                Console.Error.WriteLine(SecretStore.SanitizeDiagnosticText(e.ToString()));
                return 1;
            }
        }

        string? initialInput = args.Length == 1 && !string.IsNullOrWhiteSpace(args[0])
            ? Path.GetFullPath(args[0])
            : null;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            WriteCrashLog(e.ExceptionObject as Exception, "AppDomain.UnhandledException");
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashLog(e.Exception, "TaskScheduler.UnobservedTaskException");
            e.SetObserved();
        };

        try
        {
            var app = new App();
            app.DispatcherUnhandledException += (_, e) =>
            {
                WriteCrashLog(e.Exception, "DispatcherUnhandledException");
                var safeMsg = SecretStore.SanitizeDiagnosticText(e.Exception.Message);
                System.Windows.MessageBox.Show(
                    $"程序发生未预期错误:\n{safeMsg}\n\n脱敏详情已记录至 crash.log（窗口将继续保持打开以便保存工作）。",
                    "VpkToConfigs 运行异常",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
                e.Handled = true;
            };

            app.InitializeComponent();
            var window = new MainWindow(initialInput);
            return app.Run(window);
        }
        catch (Exception e)
        {
            WriteCrashLog(e, "Main");
            var safeMsg = SecretStore.SanitizeDiagnosticText(e.Message);
            System.Windows.MessageBox.Show($"启动失败:\n{safeMsg}\n\n脱敏详情已写入 crash.log", "VpkToConfigs 错误",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return 1;
        }
    }

    internal static void WriteCrashLog(Exception? ex, string source)
    {
        if (ex is null)
        {
            return;
        }

        try
        {
            lock (CrashLogLock)
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                var logPath = Path.Combine(AppSettings.DataDir, "crash.log");
                var sanitized = SecretStore.SanitizeDiagnosticText(ex.ToString());
                var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}]\n{sanitized}\n{new string('-', 60)}\n";
                File.AppendAllText(logPath, entry, new UTF8Encoding(false));
            }
        }
        catch
        {
            // ignore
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
