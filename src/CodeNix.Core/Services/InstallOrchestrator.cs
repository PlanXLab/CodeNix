using System.Collections.Concurrent;
using CodeNix.Core.Models;
using CodeNix.Core.Platform;

namespace CodeNix.Core.Services;

internal sealed class ParallelProgressTracker : IProgressReporter
{
    private readonly IProgressReporter _inner;
    private int _pythonPct;
    private int _vscodePct;
    private int _shellPct;
    private int _lastOverall;

    public ParallelProgressTracker(IProgressReporter inner) => _inner = inner;

    public void ReportComponent(string componentName, string status, int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        _inner.ReportComponent(componentName, status, clamped);

        string norm = componentName.Trim().ToLowerInvariant();
        if (norm is "python" or "uv")
            Interlocked.Exchange(ref _pythonPct, Math.Max(Volatile.Read(ref _pythonPct), clamped));
        else if (norm is "vs code" or "vscode" or "extensions")
            Interlocked.Exchange(ref _vscodePct, Math.Max(Volatile.Read(ref _vscodePct), clamped));
        else if (norm is "powershell 7" or "oh my posh" or "unix tools" or "shell & tools" or "psfzf" or "modern-unix-win")
            Interlocked.Exchange(ref _shellPct, Math.Max(Volatile.Read(ref _shellPct), clamped));

        int overall = 5 + (Volatile.Read(ref _pythonPct) * 25 + Volatile.Read(ref _vscodePct) * 45 + Volatile.Read(ref _shellPct) * 20) / 100;
        if (overall > Volatile.Read(ref _lastOverall))
        {
            Interlocked.Exchange(ref _lastOverall, overall);
            _inner.ReportOverall($"Installing in parallel ({overall}%)...", overall);
        }
    }

    public void ReportOverall(string status, int percent) => _inner.ReportOverall(status, percent);
    public void Log(string message) => _inner.Log(message);
    public Task<bool> RequestUserConsentAsync(string title, string message, CancellationToken cancellationToken = default) =>
        _inner.RequestUserConsentAsync(title, message, cancellationToken);
}

public sealed class InstallOrchestrator
{
    public const string RemoteFontsZipUrl = "https://github.com/PlanXLab/tOS/raw/refs/heads/main/res/fonts.zip";

    private readonly IPlatformAdapter _platform;
    private readonly DownloadService _downloader;
    private readonly PortablePythonService _python;
    private readonly VSCodeService _vscode;
    private readonly ShellToolService _shell;

    public InstallOrchestrator(
        IPlatformAdapter platform,
        DownloadService downloader,
        PortablePythonService python,
        VSCodeService vscode,
        ShellToolService shell)
    {
        _platform = platform;
        _downloader = downloader;
        _python = python;
        _vscode = vscode;
        _shell = shell;
    }

    /// <summary>
    /// Prepares aria2c before live TUI progress rendering begins (so OS consent prompts run cleanly).
    /// </summary>
    public async Task PrepareDownloadAcceleratorAsync(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(installRoot);
        await RemoteUrlRegistry.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        string? aria2 = await _platform.EnsureAria2Async(installRoot, reporter, cancellationToken).ConfigureAwait(false);
        _downloader.SetAria2Executable(aria2);
    }

    public async Task InstallAsync(
        InstallOptions options,
        IProgressReporter reporter,
        CancellationToken cancellationToken,
        bool aria2AlreadyPrepared = false)
    {
        string root = Path.GetFullPath(options.InstallDirectory);
        Directory.CreateDirectory(root);
        string tempDir = CommonHelper.GetStagingTempRoot(root);
        var versions = new ConcurrentDictionary<string, string>(StringComparer.Ordinal)
        {
            ["INSTALL_PATH"] = root,
            ["INSTALL_HOST_MACHINE"] = Environment.MachineName,
            ["PORTABLE_MODE"] = options.PortableMode ? "1" : "0"
        };

        await RemoteUrlRegistry.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (!aria2AlreadyPrepared)
            await PrepareDownloadAcceleratorAsync(root, reporter, cancellationToken).ConfigureAwait(false);

        // Phase 1: Execute 3 core tracks + remote fonts.zip download in parallel!
        var tracker = new ParallelProgressTracker(reporter);
        reporter.ReportOverall("Installing Python, VS Code, Terminal tools, and Fonts in parallel...", 5);

        // Track A: overlap uv install AND CPython archive download in parallel, then install runtime + global venv
        Task trackPython = Task.Run(async () =>
        {
            tracker.ReportComponent("Python", "Downloading uv & CPython...", 5);
            var uvTask = _python.InstallUvAsync(root, null, tracker, cancellationToken);
            var pyArchiveTask = _python.PreparePythonArchiveAsync(root, options.RequestedPythonVersion, tracker, cancellationToken);
            await Task.WhenAll(uvTask, pyArchiveTask).ConfigureAwait(false);
            versions["UV_VERSION"] = await uvTask.ConfigureAwait(false);
            var preparedPython = await pyArchiveTask.ConfigureAwait(false);
            versions["PYTHON_VERSION"] = await _python.InstallPreparedPythonAsync(root, preparedPython, tracker, cancellationToken).ConfigureAwait(false);
            tracker.ReportComponent("Python", "Completed", 100);
        }, cancellationToken);

        // Track B: VS Code core + overlapped parallel VSIX downloads + settings.json + batch extension install
        Task trackVSCode = Task.Run(async () =>
        {
            versions["VSCODE_VERSION"] = await _vscode.InstallFullParallelAsync(root, tracker, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

        // Track C: Platform shell + Oh My Posh + CLI tools
        Task trackShell = Task.Run(async () =>
        {
            var localVersions = new Dictionary<string, string>(StringComparer.Ordinal);
            await _platform.InstallShellAndToolsAsync(root, tempDir, localVersions, tracker, cancellationToken).ConfigureAwait(false);
            foreach (var kv in localVersions)
                versions[kv.Key] = kv.Value;
            string shellComp = _platform.IsWindows ? "PowerShell 7" : "Shell & Tools";
            tracker.ReportComponent(shellComp, "Completed", 100);
        }, cancellationToken);

        // Track D: Download fonts.zip from PlanXLab/tOS and install all *.ttf fonts
        Task trackFonts = Task.Run(async () =>
        {
            await InstallRemoteFontsAsync(root, tempDir, tracker, cancellationToken).ConfigureAwait(false);
            versions["FONTS_VERSION"] = "remote";
        }, cancellationToken);

        await Task.WhenAll(trackPython, trackVSCode, trackShell, trackFonts).ConfigureAwait(false);

        // Phase 2: Finalize launcher, codenix.info, shortcuts, and OS post-install
        reporter.ReportOverall("Finalizing launcher and shortcuts...", 96);
        await _platform.CopySelfAsLauncherAsync(root, reporter, cancellationToken).ConfigureAwait(false);
        EnvironmentFileService.WriteEnvironmentFiles(root, _platform);
        CommonHelper.WriteInfoFileAtomic(Path.Combine(root, CommonHelper.RuntimeInfoFileName), new Dictionary<string, string>(versions));
        await _platform.CreateOrUpdateShortcutsAsync(root, cancellationToken).ConfigureAwait(false);
        await _platform.PostInstallPlatformAsync(root, reporter, cancellationToken).ConfigureAwait(false);

        reporter.ReportOverall("Installation completed successfully.", 100);
        reporter.Log("CodeNix installation completed at: " + root);
    }

    private async Task InstallRemoteFontsAsync(
        string installRoot, string tempDir, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        string fontDir = Path.Combine(installRoot, "data", "lib", "fonts");
        Directory.CreateDirectory(fontDir);

        string zipPath = Path.Combine(tempDir, $"fonts-{Guid.NewGuid():N}.zip");
        string extractDir = Path.Combine(tempDir, $"fonts-extract-{Guid.NewGuid():N}");
        try
        {
            reporter.Log("Fonts: Downloading fonts.zip from PlanXLab/tOS...");
            await _downloader.DownloadFileAsync(RemoteUrlRegistry.Get("FONTS_ZIP_URL"), zipPath, "Fonts", reporter, cancellationToken, preferAria2: false).ConfigureAwait(false);
            await ArchiveService.ExtractAsync(zipPath, extractDir, "Fonts", null, cancellationToken).ConfigureAwait(false);

            string[] ttfFiles = Directory.GetFiles(extractDir, "*.ttf", SearchOption.AllDirectories);
            if (ttfFiles.Length == 0)
                throw new InvalidDataException("Downloaded fonts.zip did not contain any .ttf font files.");

            foreach (string ttf in ttfFiles)
                File.Copy(ttf, Path.Combine(fontDir, Path.GetFileName(ttf)), overwrite: true);

            await _platform.InstallFontsAsync(fontDir, cancellationToken).ConfigureAwait(false);
            reporter.Log($"Fonts: Installed {ttfFiles.Length} font(s) to data/lib/fonts.");
        }
        finally
        {
            CommonHelper.TryDeleteFile(zipPath);
            CommonHelper.TryDeleteDirectory(extractDir);
        }
    }
}

public sealed class UpgradeOrchestrator
{
    private readonly IPlatformAdapter _platform;
    private readonly DownloadService _downloader;
    private readonly PortablePythonService _python;
    private readonly VSCodeService _vscode;
    private readonly ShellToolService _shell;

    public UpgradeOrchestrator(
        IPlatformAdapter platform,
        DownloadService downloader,
        PortablePythonService python,
        VSCodeService vscode,
        ShellToolService shell)
    {
        _platform = platform;
        _downloader = downloader;
        _python = python;
        _vscode = vscode;
        _shell = shell;
    }

    public async Task UpgradeAsync(
        string installRoot, IReadOnlyList<UpgradeItem> items, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        if (items.Any(i => i.RequiresVSCodeShutdown) && _platform.IsVSCodeRunningInRoot(installRoot))
            throw new InvalidOperationException("Please close VS Code before upgrading VS Code or PowerShell.");

        string? aria2 = await _platform.EnsureAria2Async(installRoot, reporter, cancellationToken).ConfigureAwait(false);
        _downloader.SetAria2Executable(aria2);

        string infoPath = Path.Combine(installRoot, CommonHelper.RuntimeInfoFileName);
        var info = CommonHelper.ReadInfoFile(infoPath);

        for (int idx = 0; idx < items.Count; idx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[idx];
            reporter.ReportOverall($"Upgrading {item.DisplayName} ({idx + 1}/{items.Count})...", idx * 100 / Math.Max(1, items.Count));

            string newVer = item.FlagName switch
            {
                "upgrade_uv" => await _python.InstallUvAsync(installRoot, null, reporter, cancellationToken).ConfigureAwait(false),
                "upgrade_vscode" => await _vscode.InstallOrUpgradeAsync(installRoot, isUpgrade: true, reporter, cancellationToken).ConfigureAwait(false),
                "upgrade_ohmyposh" => await _shell.InstallOhMyPoshAsync(installRoot, reporter, cancellationToken).ConfigureAwait(false),
                "upgrade_pwsh7" when _platform.IsWindows => await _shell.InstallPowerShell7WindowsAsync(installRoot, preserveExisting: true, reporter, cancellationToken).ConfigureAwait(false),
                "upgrade_psfzf" when _platform.IsWindows => await _shell.InstallPowerShellModuleWindowsAsync(installRoot, "PSFzf", reporter, cancellationToken).ConfigureAwait(false),
                "upgrade_modern_unix" when _platform.IsWindows => await _shell.InstallPowerShellModuleWindowsAsync(installRoot, "modern-unix-win", reporter, cancellationToken).ConfigureAwait(false),
                _ => string.Empty
            };

            if (!string.IsNullOrEmpty(newVer))
            {
                info[item.VersionKey] = newVer;
                CommonHelper.TryDeleteFile(Path.Combine(installRoot, item.FlagName));
                CommonHelper.AppendLog(installRoot, CommonHelper.UpgradeLogFileName, $"Upgraded {item.DisplayName} to {newVer}");
            }
        }

        CommonHelper.WriteInfoFileAtomic(infoPath, info);
        reporter.ReportOverall("Upgrades completed.", 100);
    }
}
