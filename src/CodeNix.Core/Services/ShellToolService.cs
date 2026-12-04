using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using CodeNix.Core.Models;
using CodeNix.Core.Platform;

namespace CodeNix.Core.Services;

/// <summary>
/// Cross-platform shell and CLI tools installer:
/// - Oh My Posh + tos.omp.json (all platforms)
/// - Windows: PowerShell 7, PSFzf, modern-unix-win (+ lsd 1.2.0 ACL patch), pip.ps1, Microsoft.PowerShell_profile.ps1
/// - Linux/macOS: codenix.zshrc (ZDOTDIR), pip.sh (+ pip3 link), env.sh, and Modern Unix binaries (dog excluded) via GitHub HEAD redirects.
/// </summary>
public sealed class ShellToolService
{
    private readonly IPlatformAdapter _platform;
    private readonly DownloadService _downloader;

    public ShellToolService(IPlatformAdapter platform, DownloadService downloader)
    {
        _platform = platform;
        _downloader = downloader;
    }

    public async Task<string> InstallOhMyPoshAsync(
        string installRoot, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        using var client = CommonHelper.CreateHttpClient(TimeSpan.FromMinutes(3));
        reporter?.ReportComponent("Oh My Posh", "Checking version...", 10);
        string version = await CommonHelper.GetLatestGitHubTagViaRedirectAsync(client, RemoteUrlRegistry.Get("OHMYPOSH_GITHUB_REPO"), cancellationToken).ConfigureAwait(false);
        string asset = _platform.Descriptor.OhMyPoshAssetName;
        string url = RemoteUrlRegistry.Format("OHMYPOSH_DOWNLOAD_URL_TEMPLATE", ("version", version), ("asset", asset));

        string tmpRoot = CommonHelper.GetStagingTempRoot(installRoot);
        string targetExe = _platform.GetOhMyPoshExecutablePath(installRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(targetExe)!);

        reporter?.Log($"Oh My Posh: Downloading {version} ({asset})...");
        if (_platform.IsWindows && asset.EndsWith(".msix", StringComparison.OrdinalIgnoreCase))
        {
            string msixPath = Path.Combine(tmpRoot, $"omp-{Guid.NewGuid():N}.msix");
            string extractDir = Path.Combine(tmpRoot, $"omp-extract-{Guid.NewGuid():N}");
            try
            {
                await _downloader.DownloadFileAsync(url, msixPath, "Oh My Posh", reporter, cancellationToken).ConfigureAwait(false);
                ZipFile.ExtractToDirectory(msixPath, extractDir, overwriteFiles: true);
                string? exe = Directory.GetFiles(extractDir, "oh-my-posh.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (exe == null) throw new InvalidDataException("oh-my-posh.exe was not found in MSIX package.");
                File.Copy(exe, targetExe, overwrite: true);
            }
            finally
            {
                CommonHelper.TryDeleteFile(msixPath);
                CommonHelper.TryDeleteDirectory(extractDir);
            }
        }
        else
        {
            string staged = targetExe + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await _downloader.DownloadFileAsync(url, staged, "Oh My Posh", reporter, cancellationToken).ConfigureAwait(false);
                _platform.SetExecutablePermissions(staged);
                File.Move(staged, targetExe, overwrite: true);
            }
            finally { CommonHelper.TryDeleteFile(staged); }
        }

        await InstallOhMyPoshThemeAsync(installRoot, cancellationToken).ConfigureAwait(false);
        reporter?.ReportComponent("Oh My Posh", "Completed", 100);
        return version;
    }

    public async Task InstallOhMyPoshThemeAsync(string installRoot, CancellationToken cancellationToken)
    {
        string originDir = Path.Combine(installRoot, "data", "lib", "origin");
        string themeDir = _platform.IsWindows
            ? Path.Combine(installRoot, "data", "lib", "pwsh", "ohmyposh", "themes")
            : Path.Combine(installRoot, "data", "lib", "ohmyposh", "themes");
        Directory.CreateDirectory(originDir);
        Directory.CreateDirectory(themeDir);

        string originTheme = Path.Combine(originDir, "tos.omp.json");
        string targetTheme = Path.Combine(themeDir, "tos.omp.json");
        await CommonHelper.DownloadUtilsFileAsync("tos.omp.json", originTheme, cancellationToken).ConfigureAwait(false);
        CommonHelper.RemoveUtf8BomFromFile(originTheme);
        File.Copy(originTheme, targetTheme, overwrite: true);
    }

    public async Task<string> InstallPowerShell7WindowsAsync(
        string installRoot, bool preserveExisting, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        using var client = CommonHelper.CreateHttpClient(TimeSpan.FromMinutes(3));
        reporter?.ReportComponent("PowerShell 7", "Checking version...", 5);
        string version = await CommonHelper.GetLatestGitHubTagViaRedirectAsync(client, RemoteUrlRegistry.Get("PWSH_GITHUB_REPO"), cancellationToken).ConfigureAwait(false);
        string url = RemoteUrlRegistry.Format("PWSH_WIN_DOWNLOAD_URL_TEMPLATE", ("version", version));

        string tmpRoot = CommonHelper.GetStagingTempRoot(installRoot);
        string zipPath = Path.Combine(tmpRoot, $"pwsh-{version}-{Guid.NewGuid():N}.zip");
        string libDir = Path.Combine(installRoot, "data", "lib");
        string pwshDir = Path.Combine(libDir, "pwsh");
        string stagingDir = Path.Combine(libDir, ".pwsh-stage-" + Guid.NewGuid().ToString("N"));
        string backupDir = Path.Combine(libDir, ".pwsh-backup");

        try
        {
            reporter?.Log($"PowerShell 7: Downloading {version}...");
            await _downloader.DownloadFileAsync(url, zipPath, "PowerShell 7", reporter, cancellationToken,
                onPercent: pct => reporter?.ReportComponent("PowerShell 7", "Downloading...", 10 + pct * 45 / 100)).ConfigureAwait(false);

            reporter?.ReportComponent("PowerShell 7", "Extracting...", 60);
            await _platform.ExtractArchiveAsync(zipPath, stagingDir, "PowerShell 7", reporter, cancellationToken).ConfigureAwait(false);

            if (preserveExisting && Directory.Exists(pwshDir))
            {
                foreach (string sub in new[] { "bin", "ohmyposh" })
                {
                    string src = Path.Combine(pwshDir, sub);
                    if (Directory.Exists(src))
                        CommonHelper.CopyDirectoryRecursive(src, Path.Combine(stagingDir, sub));
                }
                foreach (string mod in new[] { "PSFzf", "modern-unix-win" })
                {
                    string src = Path.Combine(pwshDir, "Modules", mod);
                    if (Directory.Exists(src))
                        CommonHelper.CopyDirectoryRecursive(src, Path.Combine(stagingDir, "Modules", mod));
                }
                string profile = Path.Combine(pwshDir, "Microsoft.PowerShell_profile.ps1");
                if (File.Exists(profile))
                    File.Copy(profile, Path.Combine(stagingDir, "Microsoft.PowerShell_profile.ps1"), overwrite: true);
            }

            foreach (string locale in new[] { "cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant" })
                CommonHelper.TryDeleteDirectory(Path.Combine(stagingDir, locale));

            CommonHelper.ReplaceDirectoryAtomically(stagingDir, pwshDir, backupDir, m => reporter?.Log("PowerShell 7: " + m));

            // Download pip.ps1 and Microsoft.PowerShell_profile.ps1 on initial install
            if (!preserveExisting)
            {
                string binDir = Path.Combine(pwshDir, "bin");
                string originDir = Path.Combine(libDir, "origin");
                Directory.CreateDirectory(binDir);
                Directory.CreateDirectory(originDir);
                await CommonHelper.DownloadUtilsFileAsync("pip.ps1", Path.Combine(binDir, "pip.ps1"), cancellationToken).ConfigureAwait(false);
                string profilePath = Path.Combine(pwshDir, "Microsoft.PowerShell_profile.ps1");
                await CommonHelper.DownloadUtilsFileAsync("Microsoft.PowerShell_profile.ps1", profilePath, cancellationToken).ConfigureAwait(false);
                File.Copy(profilePath, Path.Combine(originDir, "Microsoft.PowerShell_profile.ps1"), overwrite: true);
            }

            reporter?.ReportComponent("PowerShell 7", "Completed", 100);
            return version;
        }
        finally
        {
            CommonHelper.TryDeleteFile(zipPath);
            CommonHelper.TryDeleteDirectory(stagingDir);
        }
    }

    public async Task<string> InstallPowerShellModuleWindowsAsync(
        string installRoot, string moduleName, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        string modulesPath = Path.Combine(installRoot, "data", "lib", "pwsh", "Modules");
        string tmpRoot = CommonHelper.GetStagingTempRoot(installRoot);
        string nupkgPath = Path.Combine(tmpRoot, $"{moduleName}-{Guid.NewGuid():N}.zip");
        string extractDir = Path.Combine(tmpRoot, $"{moduleName}-extract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(modulesPath);

        try
        {
            reporter?.Log($"{moduleName}: Downloading from PowerShell Gallery...");
            bool isLargeModule = string.Equals(moduleName, "modern-unix-win", StringComparison.OrdinalIgnoreCase);
            await _downloader.DownloadFileAsync(
                RemoteUrlRegistry.Get("PSGALLERY_PACKAGE_BASE_URL").TrimEnd('/') + "/" + Uri.EscapeDataString(moduleName),
                nupkgPath, moduleName, reporter, cancellationToken, preferAria2: isLargeModule).ConfigureAwait(false);

            await _platform.ExtractArchiveAsync(nupkgPath, extractDir, moduleName, reporter, cancellationToken).ConfigureAwait(false);

            string version = ParsePowerShellModuleVersion(extractDir);
            string finalDir = Path.Combine(modulesPath, moduleName, version);
            string stagingDir = Path.Combine(modulesPath, $".{moduleName}.stage-{Guid.NewGuid():N}");
            string backupDir = Path.Combine(modulesPath, $".{moduleName}.backup-{version}");
            Directory.CreateDirectory(Path.GetDirectoryName(finalDir)!);
            CommonHelper.CopyDirectoryRecursive(extractDir, stagingDir);

            // Preserve battle-tested Windows lsd 1.2.0 ACL compatibility patch for modern-unix-win
            if (string.Equals(moduleName, "modern-unix-win", StringComparison.OrdinalIgnoreCase))
                await EnsureWindowsLsd120PatchAsync(stagingDir, tmpRoot, reporter, cancellationToken).ConfigureAwait(false);

            CommonHelper.ReplaceDirectoryAtomically(stagingDir, finalDir, backupDir, m => reporter?.Log($"{moduleName}: {m}"));
            return version;
        }
        finally
        {
            CommonHelper.TryDeleteFile(nupkgPath);
            CommonHelper.TryDeleteDirectory(extractDir);
        }
    }

    /// <summary>
    /// Preserves the exact Windows lsd 1.2.0 SHA256-verified ACL patch from the original CodeNix implementation.
    /// </summary>
    private async Task EnsureWindowsLsd120PatchAsync(
        string moduleDir, string tmpRoot, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        string lsdExe = Path.Combine(moduleDir, "bin", "lsd.exe");
        if (!File.Exists(lsdExe)) return;

        string lsdUrl = RemoteUrlRegistry.Get("LSD_WIN_PATCH_URL");
        string expectedHash = RemoteUrlRegistry.Get("LSD_WIN_PATCH_SHA256");

        string zipPath = Path.Combine(tmpRoot, $"lsd-1.2.0-{Guid.NewGuid():N}.zip");
        try
        {
            reporter?.Log("modern-unix-win: Applying verified lsd 1.2.0 Windows ACL patch...");
            await _downloader.DownloadFileAsync(lsdUrl, zipPath, "lsd", reporter, cancellationToken, expectedHash, preferAria2: false).ConfigureAwait(false);
            if (!CommonHelper.VerifySha256(zipPath, expectedHash))
                throw new InvalidDataException("lsd 1.2.0 SHA256 verification failed.");

            using var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.Entries.FirstOrDefault(e => string.Equals(Path.GetFileName(e.FullName), "lsd.exe", StringComparison.OrdinalIgnoreCase));
            if (entry == null) return;

            string backup = lsdExe + ".legacy-backup";
            if (!File.Exists(backup)) File.Copy(lsdExe, backup, overwrite: true);
            entry.ExtractToFile(lsdExe, overwrite: true);
        }
        finally { CommonHelper.TryDeleteFile(zipPath); }
    }

    public async Task InstallUnixShellProfileAndToolsAsync(
        string installRoot, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        string dataDir = Path.Combine(installRoot, "data");
        string binDir = Path.Combine(dataDir, "bin");
        string zshDir = Path.Combine(dataDir, "lib", "zsh");
        string originDir = Path.Combine(dataDir, "lib", "origin");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(zshDir);
        Directory.CreateDirectory(originDir);

        // 1. Download pip.sh -> data/bin/pip (+ pip3 symlink)
        string pipPath = Path.Combine(binDir, "pip");
        reporter?.Log("Unix Shell: Installing pip wrapper...");
        await CommonHelper.DownloadUtilsFileAsync("pip.sh", pipPath, cancellationToken).ConfigureAwait(false);
        _platform.SetExecutablePermissions(pipPath);
        string pip3Path = Path.Combine(binDir, "pip3");
        CommonHelper.TryDeleteFile(pip3Path);
        try { File.CreateSymbolicLink(pip3Path, "pip"); }
        catch { File.Copy(pipPath, pip3Path, overwrite: true); _platform.SetExecutablePermissions(pip3Path); }

        // 2. Download codenix.zshrc -> data/lib/zsh/.zshrc
        string zshrcPath = Path.Combine(zshDir, ".zshrc");
        reporter?.Log("Unix Shell: Installing codenix.zshrc (ZDOTDIR)...");
        await CommonHelper.DownloadUtilsFileAsync("codenix.zshrc", zshrcPath, cancellationToken).ConfigureAwait(false);
        File.Copy(zshrcPath, Path.Combine(originDir, "codenix.zshrc"), overwrite: true);

        // 3. Generate data/env.sh and Linux Bash fallback profile (data/lib/bash/.bashrc)
        WriteUnixEnvScript(installRoot, Path.Combine(dataDir, "env.sh"));
        if (_platform.IsLinux)
            WriteLinuxBashProfile(installRoot);

        // 4. Install core Modern Unix binaries (dog excluded) via GitHub HEAD redirect
        await InstallUnixModernToolsAsync(installRoot, binDir, reporter, cancellationToken).ConfigureAwait(false);
    }

    private async Task InstallUnixModernToolsAsync(
        string installRoot, string binDir, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        bool isMac = _platform.IsMacOS;
        bool isArm64 = _platform.Descriptor.Architecture == "arm64";
        string tmpRoot = CommonHelper.GetStagingTempRoot(installRoot);
        using var client = CommonHelper.CreateHttpClient(TimeSpan.FromSeconds(30));

        // Curated cross-platform modern Unix tools (dog omitted for consistency)
        var toolSpecs = new (string Name, string Repo, Func<string, string> AssetBuilder)[]
        {
            ("fzf", "junegunn/fzf", v => $"fzf-{v}-{(isMac ? "darwin" : "linux")}_{(isArm64 ? "arm64" : "amd64")}.tar.gz"),
            ("zoxide", "ajeetdsouza/zoxide", v => $"zoxide-{v}-{(isArm64 ? "aarch64" : "x86_64")}-{(isMac ? "apple-darwin" : "unknown-linux-musl")}.tar.gz"),
            ("lsd", "lsd-rs/lsd", v => $"lsd-v{v}-{(isArm64 ? "aarch64" : "x86_64")}-{(isMac ? "apple-darwin" : "unknown-linux-musl")}.tar.gz"),
            ("bat", "sharkdp/bat", v => $"bat-v{v}-{(isArm64 ? "aarch64" : "x86_64")}-{(isMac ? "apple-darwin" : "unknown-linux-musl")}.tar.gz"),
            ("fd", "sharkdp/fd", v => $"fd-v{v}-{(isArm64 ? "aarch64" : "x86_64")}-{(isMac ? "apple-darwin" : "unknown-linux-musl")}.tar.gz"),
            ("rg", "BurntSushi/ripgrep", v => $"ripgrep-{v}-{(isArm64 ? "aarch64" : "x86_64")}-{(isMac ? "apple-darwin" : (isArm64 ? "unknown-linux-gnu" : "unknown-linux-musl"))}.tar.gz"),
            ("jq", "jqlang/jq", _ => $"jq-{(isMac ? "macos" : "linux")}-{(isArm64 ? "arm64" : "amd64")}"),
            ("delta", "dandavison/delta", v => $"delta-{v}-{(isArm64 ? "aarch64" : "x86_64")}-{(isMac ? "apple-darwin" : (isArm64 ? "unknown-linux-gnu" : "unknown-linux-musl"))}.tar.gz"),
            ("sd", "chmln/sd", v => $"sd-v{v}-{(isArm64 ? "aarch64" : "x86_64")}-{(isMac ? "apple-darwin" : "unknown-linux-musl")}.tar.gz"),
            ("duf", "muesli/duf", v => $"duf_{v}_{(isMac ? "darwin" : "linux")}_{(isArm64 ? "arm64" : "x86_64")}.tar.gz"),
            ("dust", "bootandy/dust", v => $"dust-v{v}-{(isArm64 ? "aarch64" : "x86_64")}-{(isMac ? "apple-darwin" : "unknown-linux-musl")}.tar.gz"),
            ("btm", "ClementTsang/bottom", _ => $"bottom_{(isArm64 ? "aarch64" : "x86_64")}-{(isMac ? "apple-darwin" : "unknown-linux-musl")}.tar.gz"),
            ("xh", "ducaale/xh", v => $"xh-v{v}-{(isArm64 ? "aarch64" : "x86_64")}-{(isMac ? "apple-darwin" : "unknown-linux-musl")}.tar.gz")
        };

        using var sem = new SemaphoreSlim(6);
        int doneCount = 0;
        var toolTasks = toolSpecs.Select(async spec =>
        {
            await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
            var (name, repo, buildAsset) = spec;
            try
            {
                string resolvedRepo = RemoteUrlRegistry.Get("TOOL_REPO_" + name.ToUpperInvariant());
                string rawTag = await CommonHelper.GetLatestGitHubRawTagViaRedirectAsync(client, resolvedRepo, cancellationToken).ConfigureAwait(false);
                string cleanVer = rawTag.TrimStart('v', 'V');
                string asset = buildAsset(cleanVer);
                string url = RemoteUrlRegistry.Format("GITHUB_RELEASE_DOWNLOAD_URL_TEMPLATE", ("repo", resolvedRepo), ("tag", rawTag), ("asset", asset));

                string targetBin = Path.Combine(binDir, name);
                if (!asset.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) && !asset.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    await _downloader.DownloadFileAsync(url, targetBin, name, reporter, cancellationToken, preferAria2: false).ConfigureAwait(false);
                    _platform.SetExecutablePermissions(targetBin);
                }
                else
                {
                    string dlPath = Path.Combine(tmpRoot, $"{name}-{Guid.NewGuid():N}" + (asset.EndsWith(".zip") ? ".zip" : ".tar.gz"));
                    string exDir = Path.Combine(tmpRoot, $"{name}-ex-{Guid.NewGuid():N}");
                    try
                    {
                        await _downloader.DownloadFileAsync(url, dlPath, name, reporter, cancellationToken, preferAria2: false).ConfigureAwait(false);
                        await _platform.ExtractArchiveAsync(dlPath, exDir, name, null, cancellationToken).ConfigureAwait(false);
                        string? found = Directory.GetFiles(exDir, name, SearchOption.AllDirectories).FirstOrDefault();
                        if (found != null)
                        {
                            File.Copy(found, targetBin, overwrite: true);
                            _platform.SetExecutablePermissions(targetBin);
                        }
                    }
                    finally
                    {
                        CommonHelper.TryDeleteFile(dlPath);
                        CommonHelper.TryDeleteDirectory(exDir);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // Individual optional CLI tool failures should never block core VS Code + Python setup
                reporter?.Log($"Unix Tools: Skipped {name} ({ex.Message})");
            }
            finally
            {
                int done = Interlocked.Increment(ref doneCount);
                reporter?.ReportComponent("Unix Tools", $"Installed {done}/{toolSpecs.Length}", done * 100 / toolSpecs.Length);
                sem.Release();
            }
        });
        await Task.WhenAll(toolTasks).ConfigureAwait(false);
        reporter?.ReportComponent("Unix Tools", "Completed", 100);
    }

    private static void WriteUnixEnvScript(string installRoot, string envShPath)
    {
        string root = Path.GetFullPath(installRoot);
        string dataDir = Path.Combine(root, "data");
        string content =
            $"# Source this file in an external shell to use CodeNix's uv, Python, and replx environment.\n" +
            $"export VSCODE_PORTABLE=\"{dataDir}\"\n" +
            $"export UV_PYTHON_INSTALL_DIR=\"{dataDir}/lib/python\"\n" +
            $"export UV_CACHE_DIR=\"{dataDir}/cache/uv\"\n" +
            $"export UV_PYTHON_CACHE_DIR=\"{dataDir}/cache/python\"\n" +
            $"export UV_TOOL_DIR=\"{dataDir}/lib/uv-tools\"\n" +
            $"export UV_TOOL_BIN_DIR=\"{dataDir}/bin\"\n" +
            $"export UV_CREDENTIALS_DIR=\"{dataDir}/uv/credentials\"\n" +
            $"export UV_PYTHON_BIN_DIR=\"{dataDir}/bin\"\n" +
            $"export UV_PYTHON_INSTALL_BIN=\"0\"\n" +
            $"export UV_PYTHON_INSTALL_REGISTRY=\"0\"\n" +
            $"export UV_PYTHON_NO_REGISTRY=\"1\"\n" +
            $"export UV_PYTHON_PREFERENCE=\"only-managed\"\n" +
            $"export UV_LINK_MODE=\"hardlink\"\n" +
            $"export PATH=\"{dataDir}/bin:{dataDir}/venvs/global/bin:{dataDir}/lib/uv-tools/replx/bin:{dataDir}/lib/uv:$PATH\"\n";
        File.WriteAllText(envShPath, content, new UTF8Encoding(false));
    }

    private static void WriteLinuxBashProfile(string installRoot)
    {
        string dataDir = Path.Combine(Path.GetFullPath(installRoot), "data").Replace('\\', '/');
        string bashDir = Path.Combine(dataDir, "lib", "bash");
        Directory.CreateDirectory(bashDir);
        string content = $$"""
# CodeNix Linux Bash fallback profile (used when zsh is not installed)
[[ $- == *i* ]] || return 0
_CODENIX_DATA="{{dataDir}}"
[ -f "$_CODENIX_DATA/env.zsh" ] && source "$_CODENIX_DATA/env.zsh"
export POSH_CACHE_PATH="$_CODENIX_DATA/cache/oh-my-posh"
export POSH_THEME="$_CODENIX_DATA/lib/ohmyposh/themes/tos.omp.json"
export BAT_THEME='ansi'
if [ -x "$_CODENIX_DATA/bin/oh-my-posh" ] && [ -f "$POSH_THEME" ]; then
    eval "$("$_CODENIX_DATA/bin/oh-my-posh" init bash --config "$POSH_THEME" --eval 2>/dev/null || "$_CODENIX_DATA/bin/oh-my-posh" init bash --config "$POSH_THEME" 2>/dev/null)"
fi
command -v zoxide >/dev/null 2>&1 && eval "$(zoxide init bash)"
command -v lsd >/dev/null 2>&1 && alias ls='lsd' ll='lsd -l' la='lsd -la'
command -v bat >/dev/null 2>&1 && alias cat='bat'
command -v rg >/dev/null 2>&1 && alias grep='rg'
command -v fd >/dev/null 2>&1 && alias find='fd'
command -v btm >/dev/null 2>&1 && alias top='btm'
command -v dust >/dev/null 2>&1 && alias du='dust'
command -v duf >/dev/null 2>&1 && alias df='duf'
command -v xh >/dev/null 2>&1 && alias http='xh'
command -v sd >/dev/null 2>&1 && alias sed='sd'
""";
        File.WriteAllText(Path.Combine(bashDir, ".bashrc"), content.Replace("\r\n", "\n"), new UTF8Encoding(false));
    }

    private static string ParsePowerShellModuleVersion(string extractDir)
    {
        foreach (string nuspec in Directory.GetFiles(extractDir, "*.nuspec", SearchOption.AllDirectories))
        {
            var m = Regex.Match(File.ReadAllText(nuspec), @"<version>(.+?)</version>", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value.Trim();
        }
        foreach (string psd1 in Directory.GetFiles(extractDir, "*.psd1", SearchOption.AllDirectories))
        {
            var m = Regex.Match(File.ReadAllText(psd1), @"ModuleVersion\s*=\s*'([^']+)'", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value.Trim();
        }
        throw new InvalidDataException("Could not read PowerShell module version.");
    }
}
