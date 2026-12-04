using System.Diagnostics;
using CodeNix.Core.Models;
using CodeNix.Core.Platform;
using CodeNix.Core.Services;

namespace CodeNix.App;

internal static class Program
{
    internal static IPlatformAdapter Platform { get; private set; } = null!;
    internal static DownloadService Downloader { get; private set; } = null!;
    internal static PortablePythonService Python { get; private set; } = null!;
    internal static VSCodeService VSCode { get; private set; } = null!;
    internal static ShellToolService Shell { get; private set; } = null!;
    internal static LauncherService Launcher { get; private set; } = null!;
    internal static InstallOrchestrator Installer { get; private set; } = null!;
    internal static UpgradeOrchestrator Upgrader { get; private set; } = null!;

    internal static AppMode CurrentMode { get; private set; }
    internal static string BaseDir { get; private set; } = string.Empty;
    internal static List<UpgradeItem> PendingUpgrades { get; private set; } = [];

    [STAThread]
    public static int Main(string[] args)
    {
        BaseDir = ResolveInstallRoot();
        Platform = PlatformAdapterFactory.CreateCurrent();
        Downloader = new DownloadService();
        Python = new PortablePythonService(Platform, Downloader);
        VSCode = new VSCodeService(Platform, Downloader);
        Shell = new ShellToolService(Platform, Downloader);
        Launcher = new LauncherService(Platform, Python, VSCode);
        Installer = new InstallOrchestrator(Platform, Downloader, Python, VSCode, Shell);
        Upgrader = new UpgradeOrchestrator(Platform, Downloader, Python, VSCode, Shell);

        CurrentMode = LauncherService.DetectAppMode(args, BaseDir);

        // Background version check mode (completely silent)
        if (CurrentMode == AppMode.CheckVersionsInternal)
        {
            using var lockHandle = ProcessLock.TryAcquire(BaseDir, "update");
            if (lockHandle == null) return 0;
            var errors = Launcher.CheckVersionsAsync(BaseDir).GetAwaiter().GetResult();
            return errors.Count == 0 ? 0 : 1;
        }

        // Launch mode: ZERO-DELAY, ZERO-CONSOLE-FLASH FAST PATH when no upgrades are pending!
        if (CurrentMode == AppMode.Launch)
        {
            Launcher.RecoverInterruptedUpdates(BaseDir);
            PendingUpgrades = Launcher.GetPendingUpgrades(BaseDir);

            if (PendingUpgrades.Count == 0)
            {
                if (!Launcher.LaunchVSCode(BaseDir))
                {
                    WindowsConsoleHelper.EnsureConsole();
                    Console.Error.WriteLine("VS Code was not found in this CodeNix folder.");
                    PauseForAnyKeyBeforeExit();
                    return 1;
                }
                Launcher.RunBackgroundMaintenanceAsync(BaseDir).GetAwaiter().GetResult();
                return 0;
            }

            // On macOS, if launched from Finder/Spotlight (no TTY) with pending upgrades, open Terminal.app for the TUI
            if (OperatingSystem.IsMacOS() && Console.IsInputRedirected)
            {
                string launcherPath = Platform.GetLauncherPath(BaseDir).Replace("'", "'\\''");
                var osa = new ProcessStartInfo { FileName = "/usr/bin/osascript", UseShellExecute = false, CreateNoWindow = true };
                osa.ArgumentList.Add("-e");
                osa.ArgumentList.Add($"tell application \"Terminal\" to do script \"'{launcherPath}' --from-shortcut\"");
                osa.ArgumentList.Add("-e");
                osa.ArgumentList.Add("tell application \"Terminal\" to activate");
                Process.Start(osa);
                return 0;
            }
        }

        // Interactive TUI is needed (Install, Upgrade, or --init)
        WindowsConsoleHelper.EnsureConsole();
        int exitCode = TuiRunner.RunAsync(args).GetAwaiter().GetResult();

        // Launcher mode closes console immediately without waiting when successful
        if (CurrentMode == AppMode.Launch && exitCode == 0)
        {
            WindowsConsoleHelper.CloseConsole();
            return 0;
        }

        PauseForAnyKeyBeforeExit();
        return exitCode;
    }

    private static void PauseForAnyKeyBeforeExit()
    {
        bool shouldPause =
            (OperatingSystem.IsWindows() && WindowsConsoleHelper.AllocatedNewConsole) ||
            (OperatingSystem.IsMacOS() && !Console.IsInputRedirected);
        if (!shouldPause)
            return;

        Console.WriteLine();
        Console.Write("Press any key to exit...");
        try
        {
            while (Console.KeyAvailable)
                Console.ReadKey(intercept: true);
            Console.ReadKey(intercept: true);
        }
        catch
        {
            Console.ReadLine();
        }

        // On macOS Terminal.app, close the front window cleanly after user presses a key
        if (OperatingSystem.IsMacOS() &&
            string.Equals(Environment.GetEnvironmentVariable("TERM_PROGRAM"), "Apple_Terminal", StringComparison.Ordinal))
        {
            try
            {
                var osa = new ProcessStartInfo
                {
                    FileName = "/usr/bin/osascript",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                osa.ArgumentList.Add("-e");
                osa.ArgumentList.Add("tell application \"Terminal\" to close front window");
                Process.Start(osa);
            }
            catch { }
        }
    }

    private static string ResolveInstallRoot()
    {
        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(procPath))
        {
            try
            {
                var resolved = File.ResolveLinkTarget(procPath, returnFinalTarget: true);
                if (resolved != null && !string.IsNullOrEmpty(resolved.FullName))
                    procPath = resolved.FullName;
            }
            catch { }
            return Path.GetDirectoryName(procPath)!;
        }
        return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    }
}
