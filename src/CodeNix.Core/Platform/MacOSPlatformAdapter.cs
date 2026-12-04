using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNix.Core.Models;
using CodeNix.Core.Services;

namespace CodeNix.Core.Platform;

public sealed class MacOSPlatformAdapter : IPlatformAdapter
{
    public PlatformDescriptor Descriptor { get; }

    public MacOSPlatformAdapter()
    {
        bool isArm64 = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        Descriptor = new PlatformDescriptor(
            Rid: isArm64 ? "osx-arm64" : "osx-x64",
            OsName: "macos",
            Architecture: isArm64 ? "arm64" : "x64",
            VSCodePlatformId: isArm64 ? "darwin-arm64" : "darwin",
            MarketplaceTargetPlatform: isArm64 ? "darwin-arm64" : "darwin-x64",
            UvAssetName: isArm64 ? "uv-aarch64-apple-darwin.tar.gz" : "uv-x86_64-apple-darwin.tar.gz",
            PythonOs: "darwin",
            PythonArch: isArm64 ? "aarch64" : "x86_64",
            PythonLibc: "none",
            OhMyPoshAssetName: isArm64 ? "posh-darwin-arm64" : "posh-darwin-amd64");
    }

    public bool IsWindows => false;
    public bool IsMacOS => true;
    public bool IsLinux => false;

    public string DefaultInstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codenix");
    public char PathListSeparator => ':';
    public string ExecutableSuffix => string.Empty;
    public string VenvBinFolderName => "bin";

    public string GetLauncherFileName() => "launcher";
    public string GetLauncherPath(string installRoot) => Path.Combine(installRoot, "launcher");

    public string GetVSCodeExecutablePath(string installRoot)
    {
        string appDir = Path.Combine(installRoot, "Visual Studio Code.app");
        if (!Directory.Exists(appDir) && Directory.Exists(installRoot))
        {
            appDir = Directory.GetDirectories(installRoot, "*.app", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(d => !Path.GetFileName(d).Equals("CodeNix.app", StringComparison.OrdinalIgnoreCase))
                ?? appDir;
        }

        string macOsDir = Path.Combine(appDir, "Contents", "MacOS");
        foreach (string name in new[] { "Electron", "Code", "Visual Studio Code" })
        {
            string candidate = Path.Combine(macOsDir, name);
            if (File.Exists(candidate)) return candidate;
        }

        if (Directory.Exists(macOsDir))
        {
            string? first = Directory.GetFiles(macOsDir).FirstOrDefault();
            if (!string.IsNullOrEmpty(first)) return first;
        }

        return Path.Combine(macOsDir, "Electron");
    }

    public string GetVSCodeCliJsPath(string installRoot)
    {
        string direct = Path.Combine(installRoot, "Visual Studio Code.app", "Contents", "Resources", "app", "out", "cli.js");
        if (File.Exists(direct)) return direct;
        if (!Directory.Exists(installRoot)) return direct;
        string suffix = Path.Combine("resources", "app", "out", "cli.js");
        string? found = Directory.GetFiles(installRoot, "cli.js", SearchOption.AllDirectories)
            .FirstOrDefault(f => f.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        return found ?? direct;
    }

    public string GetVSCodeArchiveVersionPattern() => @"VSCode-darwin(?:-arm64)?(?:-[\w]+)?-([\d\.]+)\.zip|stable/([\d\.]+)";
    public string GetVSCodeDownloadUrl(string versionOrLatest) =>
        RemoteUrlRegistry.Format("VSCODE_DOWNLOAD_URL_TEMPLATE", ("version", versionOrLatest), ("platform", Descriptor.VSCodePlatformId));
    public string GetOhMyPoshExecutablePath(string installRoot) => Path.Combine(installRoot, "data", "bin", "oh-my-posh");

    public ProcessStartInfo CreateVSCodeStartInfo(string installRoot, bool portableMode)
    {
        string extDir = Path.Combine(installRoot, "data", "extensions");
        string userDataDir = Path.Combine(installRoot, "data", "user-data");
        var psi = new ProcessStartInfo
        {
            FileName = GetVSCodeExecutablePath(installRoot),
            WorkingDirectory = installRoot,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("--extensions-dir"); psi.ArgumentList.Add(extDir);
        psi.ArgumentList.Add("--user-data-dir"); psi.ArgumentList.Add(userDataDir);
        return psi;
    }

    public void ApplyPlatformPaths(ProcessStartInfo startInfo, string installRoot)
    {
        string[] preferred =
        [
            Path.Combine(installRoot, "data", "bin"),
            Path.Combine(installRoot, "data", "venvs", "global", "bin"),
            Path.Combine(installRoot, "data", "lib", "uv-tools", "replx", "bin"),
            Path.Combine(installRoot, "Visual Studio Code.app", "Contents", "Resources", "app", "bin")
        ];

        string current = startInfo.Environment.TryGetValue("PATH", out string? p) && p != null ? p : string.Empty;
        var entries = current.Split(':', StringSplitOptions.RemoveEmptyEntries).ToList();
        for (int i = preferred.Length - 1; i >= 0; i--)
            PortablePythonService.PrependPath(entries, preferred[i]);
        startInfo.Environment["PATH"] = string.Join(':', entries);
    }

    public async Task<string?> EnsureAria2Async(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        string? existing = FindInPath("aria2c");
        if (existing != null) return existing;

        string? brew = FindInPath("brew")
            ?? (File.Exists("/opt/homebrew/bin/brew") ? "/opt/homebrew/bin/brew"
            : (File.Exists("/usr/local/bin/brew") ? "/usr/local/bin/brew" : null));
        if (brew == null)
        {
            reporter.Log("aria2: Homebrew not found; using built-in parallel HttpClient downloader.");
            return null;
        }

        bool consent = await reporter.RequestUserConsentAsync(
            "Install aria2 Download Accelerator",
            "CodeNix can install 'aria2' via Homebrew for faster, resumable downloads.\nInstall aria2 now? (If declined, CodeNix uses its built-in parallel downloader.)",
            cancellationToken).ConfigureAwait(false);
        if (!consent) return null;

        reporter.Log("aria2: Installing via Homebrew...");
        var psi = new ProcessStartInfo { FileName = brew, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("install");
        psi.ArgumentList.Add("aria2");
        using var proc = Process.Start(psi);
        if (proc != null) await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        return FindInPath("aria2c") ?? (File.Exists("/opt/homebrew/bin/aria2c") ? "/opt/homebrew/bin/aria2c" : null);
    }

    public Task ExtractArchiveAsync(
        string archivePath, string destinationDir, string componentName, IProgressReporter? reporter, CancellationToken cancellationToken) =>
        ArchiveService.ExtractAsync(archivePath, destinationDir, componentName, reporter, cancellationToken);

    public Task<bool> InstallFontsAsync(string fontDir, CancellationToken cancellationToken)
    {
        try
        {
            string targetDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Fonts");
            Directory.CreateDirectory(targetDir);
            foreach (string ttf in Directory.GetFiles(fontDir, "*.ttf"))
                File.Copy(ttf, Path.Combine(targetDir, Path.GetFileName(ttf)), overwrite: true);
            return Task.FromResult(true);
        }
        catch { return Task.FromResult(false); }
    }

    public Task<bool> CreateOrUpdateShortcutsAsync(string installRoot, CancellationToken cancellationToken)
    {
        try
        {
            string userApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications");
            string appBundle = Path.Combine(userApps, "CodeNix.app");
            string macOsDir = Path.Combine(appBundle, "Contents", "MacOS");
            string resDir = Path.Combine(appBundle, "Contents", "Resources");
            Directory.CreateDirectory(macOsDir);
            Directory.CreateDirectory(resDir);

            string srcIcon = Path.Combine(installRoot, "Visual Studio Code.app", "Contents", "Resources", "Code.icns");
            string iconEntry = string.Empty;
            if (File.Exists(srcIcon))
            {
                File.Copy(srcIcon, Path.Combine(resDir, "Code.icns"), overwrite: true);
                iconEntry = "    <key>CFBundleIconFile</key>\n    <string>Code</string>\n";
            }

            string archPriority = Descriptor.Architecture == "arm64" ? "arm64" : "x86_64";
            string plist = $"""
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key><string>CodeNix</string>
    <key>CFBundleDisplayName</key><string>CodeNix</string>
    <key>CFBundleIdentifier</key><string>com.planxlab.codenix</string>
    <key>CFBundleVersion</key><string>1.0.0</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleExecutable</key><string>CodeNix</string>
    <key>LSArchitecturePriority</key><array><string>{archPriority}</string></array>
{iconEntry}</dict>
</plist>
""";
            File.WriteAllText(Path.Combine(appBundle, "Contents", "Info.plist"), plist.Replace("\r\n", "\n"), new UTF8Encoding(false));

            // Point CFBundleExecutable directly to the native Mach-O launcher binary via symlink (eliminates Rosetta 2 prompt!)
            string nativeLink = Path.Combine(macOsDir, "CodeNix");
            CommonHelper.TryDeleteFile(nativeLink);
            CommonHelper.TryDeleteFile(Path.Combine(macOsDir, "codenix-launch"));
            File.CreateSymbolicLink(nativeLink, GetLauncherPath(Path.GetFullPath(installRoot)));
            return Task.FromResult(true);
        }
        catch { return Task.FromResult(false); }
    }

    public async Task PostInstallPlatformAsync(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        // Avoid recursive `xattr -dr` on signed/notarized Visual Studio Code.app (triggers Operation not permitted on macOS Sequoia+).
        // Only clear com.apple.quarantine non-recursively on top-level entries if present, draining stdout/stderr cleanly.
        string[] targets =
        [
            Path.Combine(installRoot, "Visual Studio Code.app"),
            GetOhMyPoshExecutablePath(installRoot),
            GetLauncherPath(installRoot)
        ];

        foreach (string target in targets)
        {
            if (!File.Exists(target) && !Directory.Exists(target)) continue;
            await TryClearQuarantineSingleAsync(target, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task TryClearQuarantineSingleAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/xattr",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add("com.apple.quarantine");
            psi.ArgumentList.Add(path);
            using var proc = Process.Start(psi);
            if (proc == null) return;
            _ = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            _ = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch { }
    }

    public Task CopySelfAsLauncherAsync(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        string? self = Environment.ProcessPath;
        if (string.IsNullOrEmpty(self) || !File.Exists(self)) return Task.CompletedTask;

        string target = GetLauncherPath(installRoot);
        if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(target), StringComparison.Ordinal))
        {
            File.Copy(self, target, overwrite: true);
            SetExecutablePermissions(target);
        }
        return Task.CompletedTask;
    }

    public bool ValidateExtensionPayload(string extensionDir, string extensionId)
    {
        string pet = Path.Combine(extensionDir, "python-env-tools", "bin", "pet");
        if (File.Exists(pet))
            SetExecutablePermissions(pet);
        return true;
    }

    public bool EnsurePortableSettingsPlatform(string installRoot, ref string settingsContents)
    {
        string zshDir = Path.Combine(Path.GetFullPath(installRoot), "data", "lib", "zsh").Replace('\\', '/');
        try
        {
            var parseOpts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            var root = JsonNode.Parse(settingsContents, documentOptions: parseOpts)?.AsObject();
            if (root == null) return false;

            root["terminal.integrated.defaultProfile.osx"] = "Zsh (CodeNix)";
            if (root["terminal.integrated.profiles.osx"] is not JsonObject profiles)
            {
                profiles = new JsonObject();
                root["terminal.integrated.profiles.osx"] = profiles;
            }
            profiles["Zsh (CodeNix)"] = new JsonObject
            {
                ["path"] = "/bin/zsh",
                ["args"] = new JsonArray("-i"),
                ["env"] = new JsonObject { ["ZDOTDIR"] = zshDir },
                ["icon"] = "terminal-bash"
            };

            if (root["terminal.integrated.env.osx"] is not JsonObject envOsx)
            {
                envOsx = new JsonObject();
                root["terminal.integrated.env.osx"] = envOsx;
            }
            envOsx["ZDOTDIR"] = zshDir;

            string updated = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            if (!string.Equals(updated, settingsContents, StringComparison.Ordinal))
            {
                settingsContents = updated;
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    public async Task InstallShellAndToolsAsync(
        string installRoot, string tempDir, Dictionary<string, string> versions, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        var dl = new DownloadService();
        dl.SetAria2Executable(FindInPath("aria2c"));
        var shell = new ShellToolService(this, dl);

        var ompTask = shell.InstallOhMyPoshAsync(installRoot, reporter, cancellationToken);
        var unixTask = shell.InstallUnixShellProfileAndToolsAsync(installRoot, reporter, cancellationToken);
        await Task.WhenAll(ompTask, unixTask).ConfigureAwait(false);
        versions["OHMYPOSH_VERSION"] = await ompTask.ConfigureAwait(false);
    }

    public Task<Dictionary<string, Func<Task<string>>>> GetPlatformUpdateCheckersAsync(string installRoot)
    {
        var map = new Dictionary<string, Func<Task<string>>>
        {
            ["OHMYPOSH_VERSION"] = async () =>
            {
                using var c = CommonHelper.CreateHttpClient(TimeSpan.FromSeconds(20));
                return await CommonHelper.GetLatestGitHubTagViaRedirectAsync(c, RemoteUrlRegistry.Get("OHMYPOSH_GITHUB_REPO"), CancellationToken.None).ConfigureAwait(false);
            }
        };
        return Task.FromResult(map);
    }

    public bool IsVSCodeRunningInRoot(string installRoot) => false;

    public void SetExecutablePermissions(string filePath)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(filePath)) return;
        try
        {
            File.SetUnixFileMode(filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch { }
    }

    private static string? FindInPath(string binary)
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir, binary);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
