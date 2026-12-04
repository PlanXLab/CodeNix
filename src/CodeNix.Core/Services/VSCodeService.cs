using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNix.Core.Models;
using CodeNix.Core.Platform;

namespace CodeNix.Core.Services;

public sealed class VSCodeService
{
    private readonly IPlatformAdapter _platform;
    private readonly DownloadService _downloader;

    public VSCodeService(IPlatformAdapter platform, DownloadService downloader)
    {
        _platform = platform;
        _downloader = downloader;
    }

    private sealed record VSCodeReleaseInfo(string Version, string DownloadUrl, string? Sha256);

    private async Task<VSCodeReleaseInfo> ResolveLatestReleaseAsync(CancellationToken cancellationToken)
    {
        await RemoteUrlRegistry.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        using var client = CommonHelper.CreateHttpClient(TimeSpan.FromSeconds(20));

        // 1) Primary: Official VS Code JSON update API (works identically on win32-x64-archive, darwin-arm64, darwin, linux-x64, linux-arm64)
        try
        {
            string apiUrl = RemoteUrlRegistry.Format("VSCODE_UPDATE_API_URL_TEMPLATE",
                ("platform", _platform.Descriptor.VSCodePlatformId));
            string json = await CommonHelper.GetStringWithRetryAsync(client, apiUrl, cancellationToken, maxAttempts: 2).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            string? url = root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            string? sha = root.TryGetProperty("sha256hash", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(url))
                return new VSCodeReleaseInfo(name.Trim(), url.Trim(), sha?.Trim());
        }
        catch (OperationCanceledException) { throw; }
        catch { /* fall back to HEAD redirect resolution */ }

        // 2) Fallback: HEAD redirect URL parsing
        string latestUrl = _platform.GetVSCodeDownloadUrl("latest");
        string resolved = await CommonHelper.ResolveRedirectUrlAsync(client, latestUrl, cancellationToken).ConfigureAwait(false);
        var match = Regex.Match(resolved, _platform.GetVSCodeArchiveVersionPattern(), RegexOptions.IgnoreCase);
        string ver = match.Success
            ? (match.Groups.Cast<Group>().Skip(1).FirstOrDefault(g => g.Success && !string.IsNullOrWhiteSpace(g.Value))?.Value ?? "latest")
            : "latest";
        return new VSCodeReleaseInfo(ver, resolved, null);
    }

    public async Task<string> GetLatestVersionAsync(CancellationToken cancellationToken = default)
    {
        var release = await ResolveLatestReleaseAsync(cancellationToken).ConfigureAwait(false);
        return release.Version;
    }

    /// <summary>
    /// Full VS Code install pipeline with overlapped parallel VSIX downloading + single-shot CLI batch install.
    /// </summary>
    public async Task<string> InstallFullParallelAsync(
        string installRoot, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        string tmpRoot = CommonHelper.GetStagingTempRoot(installRoot);
        string vsixDir = Path.Combine(tmpRoot, "vsix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(vsixDir);

        try
        {
            // Overlap VSIX parallel downloads + settings.json download WITH VS Code core download & extraction!
            Task<Dictionary<string, string?>> vsixDownloadTask = DownloadAllVsixParallelAsync(vsixDir, reporter, cancellationToken);
            Task settingsDownloadTask = DownloadOriginSettingsAsync(installRoot, reporter, cancellationToken);
            Task<string> coreTask = InstallOrUpgradeCoreAsync(installRoot, isUpgrade: false, maxProgressPercent: 65, reporter, cancellationToken);

            await Task.WhenAll(coreTask, vsixDownloadTask, settingsDownloadTask).ConfigureAwait(false);
            string version = await coreTask.ConfigureAwait(false);
            var downloadedVsix = await vsixDownloadTask.ConfigureAwait(false);

            reporter?.ReportComponent("VS Code", "Applying settings...", 70);
            ApplyOriginSettings(installRoot);

            reporter?.ReportComponent("VS Code", "Installing extensions...", 75);
            await InstallExtensionsFromBatchAsync(installRoot, downloadedVsix, reporter, cancellationToken).ConfigureAwait(false);

            reporter?.ReportComponent("VS Code", "Completed", 100);
            return version;
        }
        finally
        {
            CommonHelper.TryDeleteDirectory(vsixDir);
        }
    }

    public Task<string> InstallOrUpgradeAsync(
        string installRoot, bool isUpgrade, IProgressReporter? reporter, CancellationToken cancellationToken) =>
        InstallOrUpgradeCoreAsync(installRoot, isUpgrade, maxProgressPercent: 100, reporter, cancellationToken);

    private async Task<string> InstallOrUpgradeCoreAsync(
        string installRoot, bool isUpgrade, int maxProgressPercent, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        string dataDir = Path.Combine(installRoot, "data");
        string tmpRoot = CommonHelper.GetStagingTempRoot(installRoot);
        string stageDir = Path.Combine(dataDir, ".codenix-vscode-stage");
        string backupDir = Path.Combine(dataDir, ".codenix-vscode-backup");
        string markerPath = Path.Combine(dataDir, ".codenix-vscode-update");

        Directory.CreateDirectory(dataDir);
        RecoverInterruptedUpdate(installRoot);

        reporter?.ReportComponent("VS Code", "Checking version...", 3);
        var release = await ResolveLatestReleaseAsync(cancellationToken).ConfigureAwait(false);
        string version = release.Version;
        string downloadUrl = release.DownloadUrl;
        string ext = _platform.IsLinux ? ".tar.gz" : ".zip";
        string archivePath = Path.Combine(tmpRoot, $"vscode-{version}-{Guid.NewGuid():N}{ext}");

        try
        {
            reporter?.Log($"VS Code: Downloading {version} ({_platform.Descriptor.VSCodePlatformId})...");
            int dlCap = (int)(maxProgressPercent * 0.55);
            await _downloader.DownloadFileAsync(
                downloadUrl, archivePath, "VS Code", reporter, cancellationToken, release.Sha256,
                onPercent: pct => reporter?.ReportComponent("VS Code", "Downloading...", 5 + pct * (dlCap - 5) / 100)).ConfigureAwait(false);

            CommonHelper.TryDeleteDirectory(stageDir);
            Directory.CreateDirectory(stageDir);
            reporter?.ReportComponent("VS Code", "Extracting...", dlCap);
            await ArchiveService.ExtractAsync(
                archivePath, stageDir, "VS Code", null, cancellationToken,
                onPercent: pct => reporter?.ReportComponent("VS Code", "Extracting...", dlCap + pct * (maxProgressPercent - dlCap - 5) / 100)).ConfigureAwait(false);

            string payloadDir = UnwrapSingleRootDirectoryIfNeeded(stageDir);

            reporter?.ReportComponent("VS Code", "Committing...", maxProgressPercent - 3);
            CommitStagedVSCode(installRoot, payloadDir, backupDir, markerPath, isUpgrade);

            string codeExePath = _platform.GetVSCodeExecutablePath(installRoot);
            if (!File.Exists(codeExePath))
                throw new InvalidDataException("VS Code executable was not found after installation.");
            _platform.SetExecutablePermissions(codeExePath);
            if (_platform.IsLinux)
                _platform.SetExecutablePermissions(Path.Combine(installRoot, "bin", "code"));

            if (maxProgressPercent >= 100)
                reporter?.ReportComponent("VS Code", "Completed", 100);
            reporter?.Log($"VS Code: Installed {version}");
            return version;
        }
        catch
        {
            RecoverInterruptedUpdate(installRoot);
            throw;
        }
        finally
        {
            CommonHelper.TryDeleteFile(archivePath);
            if (!File.Exists(markerPath))
                CommonHelper.TryDeleteDirectory(stageDir);
        }
    }

    private async Task<Dictionary<string, string?>> DownloadAllVsixParallelAsync(
        string vsixDir, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        var results = new ConcurrentDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        using var sem = new SemaphoreSlim(4);
        using var client = CommonHelper.CreateHttpClient(TimeSpan.FromMinutes(3));

        // Start largest VSIX packages (pylance, python, debugpy) first to eliminate straggler tail latency
        string[] orderedExts = CommonHelper.RequiredVSCodeExtensions
            .OrderByDescending(id => id.Contains("pylance", StringComparison.OrdinalIgnoreCase) ? 3
                : (id.Contains("debugpy", StringComparison.OrdinalIgnoreCase) || id.Equals("ms-python.python", StringComparison.OrdinalIgnoreCase) ? 2 : 1))
            .ToArray();

        string targetPlatform = _platform.Descriptor.MarketplaceTargetPlatform;
        var tasks = orderedExts.Select(async extId =>
        {
            await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string[] parts = extId.Split('.', 2);
                if (parts.Length != 2) { results[extId] = null; return; }

                bool platformSensitive = CommonHelper.PlatformSensitiveVSCodeExtensions.Contains(extId, StringComparer.OrdinalIgnoreCase);
                bool isLarge = extId.Contains("pylance", StringComparison.OrdinalIgnoreCase) || extId.Contains("debugpy", StringComparison.OrdinalIgnoreCase);
                string baseUrl = RemoteUrlRegistry.Format("VSCODE_MARKETPLACE_VSIX_URL_TEMPLATE",
                    ("publisher", parts[0]), ("name", parts[1]));
                string primaryUrl = platformSensitive ? $"{baseUrl}?targetPlatform={targetPlatform}" : baseUrl;

                string outPath = Path.Combine(vsixDir, $"{extId}.vsix");
                try
                {
                    if (isLarge)
                        await DownloadService.DownloadWithParallelHttpAsync(primaryUrl, outPath, cancellationToken, maxChunks: 4).ConfigureAwait(false);
                    else
                        await CommonHelper.DownloadFileSimpleAsync(client, primaryUrl, outPath, cancellationToken, maxAttempts: 2).ConfigureAwait(false);
                }
                catch when (platformSensitive)
                {
                    // Fallback to universal VSIX if targetPlatform-specific package returns 404/429
                    await CommonHelper.DownloadFileSimpleAsync(client, baseUrl, outPath, cancellationToken, maxAttempts: 2).ConfigureAwait(false);
                }

                if (File.Exists(outPath) && new FileInfo(outPath).Length > 1024)
                    results[extId] = outPath;
                else
                    results[extId] = null;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // Fallback to online --install-extension <extId> if direct VSIX download fails
                results[extId] = null;
            }
            finally { sem.Release(); }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        int localCount = results.Values.Count(v => v != null);
        reporter?.Log($"Extensions: Pre-downloaded {localCount}/{CommonHelper.RequiredVSCodeExtensions.Length} VSIX packages in parallel.");
        return new Dictionary<string, string?>(results, StringComparer.OrdinalIgnoreCase);
    }

    private async Task InstallExtensionsFromBatchAsync(
        string installRoot, Dictionary<string, string?> predownloadedVsix, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        string extDir = Path.Combine(installRoot, "data", "extensions");
        string userDataDir = Path.Combine(installRoot, "data", "user-data");
        Directory.CreateDirectory(extDir);
        Directory.CreateDirectory(userDataDir);

        string codeExe = _platform.GetVSCodeExecutablePath(installRoot);
        string cliJs = _platform.GetVSCodeCliJsPath(installRoot);
        string? macCodeBin = _platform.IsMacOS
            ? Path.Combine(installRoot, "Visual Studio Code.app", "Contents", "Resources", "app", "bin", "code")
            : null;
        bool useMacWrapper = !string.IsNullOrEmpty(macCodeBin) && File.Exists(macCodeBin);

        if (!useMacWrapper && (!File.Exists(codeExe) || !File.Exists(cliJs)))
            throw new FileNotFoundException($"VS Code CLI was not found (exe={codeExe}, cli={cliJs}).");

        // Single-shot batch invocation installs all 7 extensions in one startup!
        var psi = new ProcessStartInfo
        {
            FileName = useMacWrapper ? macCodeBin! : codeExe,
            WorkingDirectory = installRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (!useMacWrapper)
            psi.ArgumentList.Add(cliJs);
        psi.ArgumentList.Add("--extensions-dir"); psi.ArgumentList.Add(extDir);
        psi.ArgumentList.Add("--user-data-dir"); psi.ArgumentList.Add(userDataDir);

        foreach (string extId in CommonHelper.RequiredVSCodeExtensions)
        {
            string target = predownloadedVsix.TryGetValue(extId, out string? localVsix) && !string.IsNullOrEmpty(localVsix)
                ? localVsix
                : extId;
            psi.ArgumentList.Add("--install-extension");
            psi.ArgumentList.Add(target);
        }
        psi.ArgumentList.Add("--force");
        if (!useMacWrapper)
        {
            psi.Environment["ELECTRON_RUN_AS_NODE"] = "1";
            psi.Environment["VSCODE_DEV"] = "";
        }

        reporter?.Log("Extensions: Installing all extensions in batch...");
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start VS Code CLI.");
        using var reg = cancellationToken.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
        _ = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        _ = proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        // Verify any missed extension and validate platform binaries
        foreach (string extId in CommonHelper.RequiredVSCodeExtensions)
        {
            bool installed = Directory.GetDirectories(extDir, extId + "-*").Length > 0;
            if (!installed)
            {
                reporter?.Log($"Extensions: Retrying {extId}...");
                await InstallSingleExtensionAsync(installRoot, codeExe, cliJs, extDir, userDataDir, extId, cancellationToken).ConfigureAwait(false);
            }
            if (CommonHelper.PlatformSensitiveVSCodeExtensions.Contains(extId, StringComparer.OrdinalIgnoreCase))
            {
                foreach (string dir in Directory.GetDirectories(extDir, extId + "-*"))
                    _platform.ValidateExtensionPayload(dir, extId);
            }
        }
        reporter?.Log("Extensions: All required extensions installed.");
    }

    public async Task InstallExtensionsAsync(
        string installRoot, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        var emptyMap = CommonHelper.RequiredVSCodeExtensions.ToDictionary(id => id, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
        await InstallExtensionsFromBatchAsync(installRoot, emptyMap, reporter, cancellationToken).ConfigureAwait(false);
    }

    private static async Task InstallSingleExtensionAsync(
        string installRoot, string codeExe, string cliJs, string extDir, string userDataDir, string extId, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = codeExe,
            WorkingDirectory = installRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add(cliJs);
        psi.ArgumentList.Add("--extensions-dir"); psi.ArgumentList.Add(extDir);
        psi.ArgumentList.Add("--user-data-dir"); psi.ArgumentList.Add(userDataDir);
        psi.ArgumentList.Add("--install-extension"); psi.ArgumentList.Add(extId);
        psi.ArgumentList.Add("--force");
        psi.Environment["ELECTRON_RUN_AS_NODE"] = "1";
        psi.Environment["VSCODE_DEV"] = "";

        using var proc = Process.Start(psi);
        if (proc != null)
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void RecoverInterruptedUpdate(string installRoot)
    {
        string dataDir = Path.Combine(installRoot, "data");
        string stageDir = Path.Combine(dataDir, ".codenix-vscode-stage");
        string backupDir = Path.Combine(dataDir, ".codenix-vscode-backup");
        string markerPath = Path.Combine(dataDir, ".codenix-vscode-update");

        string phase = File.Exists(markerPath) ? File.ReadAllText(markerPath).Trim() : string.Empty;
        bool backupExists = Directory.Exists(backupDir);
        bool codeExists = File.Exists(_platform.GetVSCodeExecutablePath(installRoot));

        if (string.Equals(phase, "Installing", StringComparison.OrdinalIgnoreCase))
            DeleteReplaceableEntries(installRoot);

        bool shouldRestore =
            string.Equals(phase, "BackingUp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(phase, "Installing", StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrEmpty(phase) && !codeExists);

        if (backupExists && shouldRestore)
        {
            foreach (string entry in Directory.GetFileSystemEntries(backupDir))
            {
                string target = Path.Combine(installRoot, Path.GetFileName(entry));
                DeleteEntryIfExists(target);
                MoveEntry(entry, target);
            }
        }

        CommonHelper.TryDeleteDirectory(backupDir);
        CommonHelper.TryDeleteFile(markerPath);
        CommonHelper.TryDeleteDirectory(stageDir);
    }

    private static async Task DownloadOriginSettingsAsync(string installRoot, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        string originDir = Path.Combine(installRoot, "data", "lib", "origin");
        Directory.CreateDirectory(originDir);
        string originPath = Path.Combine(originDir, "settings.json");
        reporter?.Log("VS Code: Downloading settings.json...");
        await CommonHelper.DownloadUtilsFileAsync("settings.json", originPath, cancellationToken).ConfigureAwait(false);
    }

    private void ApplyOriginSettings(string installRoot)
    {
        string userDir = Path.Combine(installRoot, "data", "user-data", "User");
        string originPath = Path.Combine(installRoot, "data", "lib", "origin", "settings.json");
        Directory.CreateDirectory(userDir);
        string settingsPath = Path.Combine(userDir, "settings.json");
        if (File.Exists(originPath))
            File.Copy(originPath, settingsPath, overwrite: true);
        EnsurePortableSettings(installRoot);
    }

    public async Task InstallSettingsAsync(string installRoot, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        await DownloadOriginSettingsAsync(installRoot, reporter, cancellationToken).ConfigureAwait(false);
        ApplyOriginSettings(installRoot);
    }

    public bool EnsurePortableSettings(string installRoot)
    {
        string settingsPath = Path.Combine(installRoot, "data", "user-data", "User", "settings.json");
        string originPath = Path.Combine(installRoot, "data", "lib", "origin", "settings.json");
        if (!File.Exists(settingsPath))
        {
            if (!File.Exists(originPath)) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            File.Copy(originPath, settingsPath, overwrite: true);
        }

        string contents = File.ReadAllText(settingsPath);
        bool changed = false;

        string cleaned = Regex.Replace(
            contents,
            @"(?m)^[\t ]*""python\.defaultInterpreterPath""[\t ]*:[\t ]*""\$\{workspaceFolder\}/\.venv""[\t ]*,?[\t ]*(?:\r?\n|$)",
            string.Empty);
        if (!string.Equals(cleaned, contents, StringComparison.Ordinal))
        {
            contents = cleaned;
            changed = true;
        }

        if (!_platform.IsWindows)
        {
            string withoutExtra = Regex.Replace(
                contents,
                @"(?ms)^[\t ]*""python\.analysis\.extraPaths""[\t ]*:[\t ]*\[[^\]]*\][\t ]*,?[\t ]*(?:\r?\n|$)",
                string.Empty);
            if (!string.Equals(withoutExtra, contents, StringComparison.Ordinal))
            {
                contents = withoutExtra;
                changed = true;
            }
        }

        if (_platform.EnsurePortableSettingsPlatform(installRoot, ref contents))
            changed = true;

        if (changed)
        {
            string tmp = settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, contents, new UTF8Encoding(false));
                File.Move(tmp, settingsPath, overwrite: true);
            }
            finally { CommonHelper.TryDeleteFile(tmp); }
        }
        return true;
    }

    private void CommitStagedVSCode(
        string installRoot, string payloadDir, string backupDir, string markerPath, bool isUpgrade)
    {
        CommonHelper.TryDeleteDirectory(backupDir);
        Directory.CreateDirectory(backupDir);
        File.WriteAllText(markerPath, "BackingUp");

        if (isUpgrade)
        {
            foreach (string entry in Directory.GetFileSystemEntries(installRoot))
            {
                if (!IsReplaceableEntry(Path.GetFileName(entry))) continue;
                MoveEntry(entry, Path.Combine(backupDir, Path.GetFileName(entry)));
            }
        }

        File.WriteAllText(markerPath, "Installing");
        foreach (string entry in Directory.GetFileSystemEntries(payloadDir))
        {
            string name = Path.GetFileName(entry);
            if (!IsReplaceableEntry(name)) continue;
            string dest = Path.Combine(installRoot, name);
            DeleteEntryIfExists(dest);
            MoveEntry(entry, dest);
        }

        File.WriteAllText(markerPath, "Committed");
        CommonHelper.TryDeleteFile(markerPath);
        CommonHelper.TryDeleteDirectory(backupDir);
    }

    private string UnwrapSingleRootDirectoryIfNeeded(string stageDir)
    {
        if (!_platform.IsLinux) return stageDir;
        var dirs = Directory.GetDirectories(stageDir);
        var files = Directory.GetFiles(stageDir);
        if (dirs.Length == 1 && files.Length == 0 && File.Exists(Path.Combine(dirs[0], "code")))
            return dirs[0];
        return stageDir;
    }

    private bool IsReplaceableEntry(string name)
    {
        return !name.Equals("data", StringComparison.OrdinalIgnoreCase) &&
               !name.Equals("projects", StringComparison.OrdinalIgnoreCase) &&
               !name.Equals("launcher.exe", StringComparison.OrdinalIgnoreCase) &&
               !name.Equals("launcher", StringComparison.OrdinalIgnoreCase) &&
               !name.Equals("CodeNix.exe", StringComparison.OrdinalIgnoreCase) &&
               !name.Equals("CodeNix.app", StringComparison.OrdinalIgnoreCase) &&
               !name.Equals("CodeNix", StringComparison.OrdinalIgnoreCase) &&
               !name.Equals(CommonHelper.RuntimeInfoFileName, StringComparison.OrdinalIgnoreCase) &&
               !name.Equals(CommonHelper.RuntimeLogFileName, StringComparison.OrdinalIgnoreCase) &&
               !name.Equals(CommonHelper.UpgradeLogFileName, StringComparison.OrdinalIgnoreCase) &&
               !name.StartsWith("upgrade_", StringComparison.OrdinalIgnoreCase);
    }

    private void DeleteReplaceableEntries(string installRoot)
    {
        foreach (string entry in Directory.GetFileSystemEntries(installRoot))
        {
            if (IsReplaceableEntry(Path.GetFileName(entry)))
                DeleteEntryIfExists(entry);
        }
    }

    private static void DeleteEntryIfExists(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
    }

    private static void MoveEntry(string src, string dst)
    {
        if (Directory.Exists(src)) Directory.Move(src, dst);
        else File.Move(src, dst, overwrite: true);
    }
}
