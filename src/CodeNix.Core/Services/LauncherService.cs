using System.Diagnostics;
using CodeNix.Core.Models;
using CodeNix.Core.Platform;

namespace CodeNix.Core.Services;

public sealed class LauncherService
{
    private static readonly (string Flag, string VersionKey, string DisplayName, bool RequiresShutdown)[] UpgradeCatalog =
    [
        ("upgrade_uv", "UV_VERSION", "uv", false),
        ("upgrade_pwsh7", "PWSH7_VERSION", "PowerShell 7", true),
        ("upgrade_ohmyposh", "OHMYPOSH_VERSION", "Oh My Posh", false),
        ("upgrade_psfzf", "PSFZF_VERSION", "PSFzf", false),
        ("upgrade_modern_unix", "MODERN_UNIX_WIN_VERSION", "modern-unix-win", false),
        ("upgrade_vscode", "VSCODE_VERSION", "VS Code", true)
    ];

    private readonly IPlatformAdapter _platform;
    private readonly PortablePythonService _python;
    private readonly VSCodeService _vscode;

    public LauncherService(IPlatformAdapter platform, PortablePythonService python, VSCodeService vscode)
    {
        _platform = platform;
        _python = python;
        _vscode = vscode;
    }

    public static AppMode DetectAppMode(string[] args, string baseDir)
    {
        if (args.Contains("--init", StringComparer.OrdinalIgnoreCase))
            return AppMode.Init;
        if (args.Contains("--check-versions-internal", StringComparer.OrdinalIgnoreCase))
            return AppMode.CheckVersionsInternal;
        if (args.Contains("--install", StringComparer.OrdinalIgnoreCase))
            return AppMode.Install;
        if (args.Contains("--launch", StringComparer.OrdinalIgnoreCase) ||
            args.Contains("--from-shortcut", StringComparer.OrdinalIgnoreCase) ||
            File.Exists(Path.Combine(baseDir, CommonHelper.RuntimeInfoFileName)))
            return AppMode.Launch;

        return AppMode.Install;
    }

    public List<UpgradeItem> GetPendingUpgrades(string installRoot)
    {
        var info = CommonHelper.ReadInfoFile(Path.Combine(installRoot, CommonHelper.RuntimeInfoFileName));
        var list = new List<UpgradeItem>();

        foreach (var (flag, key, display, shutdown) in UpgradeCatalog)
        {
            string flagPath = Path.Combine(installRoot, flag);
            if (!File.Exists(flagPath)) continue;
            string target = File.ReadAllText(flagPath).Trim();
            info.TryGetValue(key, out string? current);
            list.Add(new UpgradeItem(flag, key, display, current ?? "unknown", target, shutdown));
        }
        return list;
    }

    public void RecoverInterruptedUpdates(string installRoot)
    {
        string libDir = Path.Combine(installRoot, "data", "lib");
        CommonHelper.RecoverDirectoryReplacement(Path.Combine(libDir, "pwsh"), Path.Combine(libDir, ".pwsh-backup"));
        CommonHelper.RecoverDirectoryReplacement(Path.Combine(libDir, "uv"), Path.Combine(libDir, ".uv-backup"));
        _vscode.RecoverInterruptedUpdate(installRoot);
    }

    public bool LaunchVSCode(string installRoot)
    {
        string codeExe = _platform.GetVSCodeExecutablePath(installRoot);
        if (!File.Exists(codeExe))
            return false;

        _vscode.EnsurePortableSettings(installRoot);
        var info = CommonHelper.ReadInfoFile(Path.Combine(installRoot, CommonHelper.RuntimeInfoFileName));
        bool portableMode = !info.TryGetValue("PORTABLE_MODE", out string? pm) || pm != "0";

        var psi = _platform.CreateVSCodeStartInfo(installRoot, portableMode);
        EnvironmentFileService.ApplyToProcess(psi, installRoot, _platform);

        Process.Start(psi);
        return true;
    }

    public async Task RunBackgroundMaintenanceAsync(string installRoot, CancellationToken cancellationToken = default)
    {
        using var maintLock = ProcessLock.TryAcquire(installRoot, "maintenance");
        if (maintLock == null) return;

        try
        {
            CheckRuntimeMigration(installRoot);
            await _platform.CreateOrUpdateShortcutsAsync(installRoot, cancellationToken).ConfigureAwait(false);
            await _platform.InstallFontsAsync(Path.Combine(installRoot, "data", "lib", "fonts"), cancellationToken).ConfigureAwait(false);
            await _python.RebaseProjectsAsync(installRoot, m => CommonHelper.AppendLog(installRoot, CommonHelper.RuntimeLogFileName, m), cancellationToken).ConfigureAwait(false);
            await CheckVersionsAsync(installRoot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CommonHelper.AppendLog(installRoot, CommonHelper.RuntimeLogFileName, "Background maintenance error: " + ex.Message);
        }
    }

    public async Task<List<string>> CheckVersionsAsync(string installRoot, CancellationToken cancellationToken = default)
    {
        await RemoteUrlRegistry.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        var errors = new List<string>();
        string infoPath = Path.Combine(installRoot, CommonHelper.RuntimeInfoFileName);
        if (!File.Exists(infoPath)) return errors;

        var installed = CommonHelper.ReadInfoFile(infoPath);
        var checkers = new Dictionary<string, (string Flag, string Display, Func<Task<string>> Check)>
        {
            ["UV_VERSION"] = ("upgrade_uv", "uv", () => _python.GetLatestUvVersionAsync(cancellationToken)),
            ["VSCODE_VERSION"] = ("upgrade_vscode", "VS Code", () => _vscode.GetLatestVersionAsync(cancellationToken))
        };

        var platformCheckers = await _platform.GetPlatformUpdateCheckersAsync(installRoot).ConfigureAwait(false);
        foreach (var kv in platformCheckers)
        {
            var meta = UpgradeCatalog.FirstOrDefault(u => u.VersionKey == kv.Key);
            if (!string.IsNullOrEmpty(meta.Flag))
                checkers[kv.Key] = (meta.Flag, meta.DisplayName, kv.Value);
        }

        await Task.WhenAll(checkers.Select(async kv =>
        {
            if (!installed.TryGetValue(kv.Key, out string? current) || string.IsNullOrWhiteSpace(current))
                return;
            try
            {
                string latest = await kv.Value.Check().ConfigureAwait(false);
                string flagPath = Path.Combine(installRoot, kv.Value.Flag);
                if (CommonHelper.IsVersionNewer(latest, current))
                    File.WriteAllText(flagPath, latest);
                else
                    CommonHelper.TryDeleteFile(flagPath);
            }
            catch (Exception ex)
            {
                lock (errors) errors.Add($"{kv.Value.Display}: {ex.Message}");
            }
        })).ConfigureAwait(false);

        return errors;
    }

    public async Task<int> RunInitMaintenanceAsync(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken = default)
    {
        reporter.Log("Running CodeNix maintenance (--init)...");
        await _vscode.InstallExtensionsAsync(installRoot, reporter, cancellationToken).ConfigureAwait(false);
        _vscode.EnsurePortableSettings(installRoot);
        await _platform.InstallFontsAsync(Path.Combine(installRoot, "data", "lib", "fonts"), cancellationToken).ConfigureAwait(false);
        await _platform.CreateOrUpdateShortcutsAsync(installRoot, cancellationToken).ConfigureAwait(false);
        LaunchVSCode(installRoot);
        return 0;
    }

    private void CheckRuntimeMigration(string installRoot)
    {
        string infoPath = Path.Combine(installRoot, CommonHelper.RuntimeInfoFileName);
        if (!File.Exists(infoPath)) return;

        var info = CommonHelper.ReadInfoFile(infoPath);
        string currentPath = Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar);
        bool changed = false;

        if (!info.TryGetValue("INSTALL_PATH", out string? storedPath) ||
            !string.Equals(storedPath.TrimEnd('\\', '/'), currentPath, StringComparison.OrdinalIgnoreCase))
        {
            info["INSTALL_PATH"] = currentPath;
            changed = true;
        }
        if (!info.TryGetValue("INSTALL_HOST_MACHINE", out string? storedHost) ||
            !string.Equals(storedHost, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            info["INSTALL_HOST_MACHINE"] = Environment.MachineName;
            changed = true;
        }

        if (changed)
        {
            CommonHelper.WriteInfoFileAtomic(infoPath, info);
            EnvironmentFileService.WriteEnvironmentFiles(installRoot, _platform);
        }
    }
}
