using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNix.Core.Models;
using CodeNix.Core.Services;

namespace CodeNix.Core.Platform;

public sealed class LinuxPlatformAdapter : IPlatformAdapter
{
    public PlatformDescriptor Descriptor { get; }

    public LinuxPlatformAdapter()
    {
        bool isArm64 = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        Descriptor = new PlatformDescriptor(
            Rid: isArm64 ? "linux-arm64" : "linux-x64",
            OsName: "linux",
            Architecture: isArm64 ? "arm64" : "x64",
            VSCodePlatformId: isArm64 ? "linux-arm64" : "linux-x64",
            MarketplaceTargetPlatform: isArm64 ? "linux-arm64" : "linux-x64",
            UvAssetName: isArm64 ? "uv-aarch64-unknown-linux-gnu.tar.gz" : "uv-x86_64-unknown-linux-gnu.tar.gz",
            PythonOs: "linux",
            PythonArch: isArm64 ? "aarch64" : "x86_64",
            PythonLibc: "gnu",
            OhMyPoshAssetName: isArm64 ? "posh-linux-arm64" : "posh-linux-amd64");
    }

    public bool IsWindows => false;
    public bool IsMacOS => false;
    public bool IsLinux => true;

    public string DefaultInstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codenix");
    public char PathListSeparator => ':';
    public string ExecutableSuffix => string.Empty;
    public string VenvBinFolderName => "bin";

    public string GetLauncherFileName() => "launcher";
    public string GetLauncherPath(string installRoot) => Path.Combine(installRoot, "launcher");
    public string GetVSCodeExecutablePath(string installRoot) => Path.Combine(installRoot, "code");

    public string GetVSCodeCliJsPath(string installRoot)
    {
        string direct = Path.Combine(installRoot, "resources", "app", "out", "cli.js");
        if (File.Exists(direct)) return direct;
        if (!Directory.Exists(installRoot)) return direct;
        string suffix = Path.Combine("resources", "app", "out", "cli.js");
        string? found = Directory.GetFiles(installRoot, "cli.js", SearchOption.AllDirectories)
            .FirstOrDefault(f => f.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        return found ?? direct;
    }

    public string GetVSCodeArchiveVersionPattern() => @"code-stable-(?:x64|arm64)-[\d]+\.tar\.gz|VSCode-linux-(?:x64|arm64)-([\d\.]+)\.tar\.gz|/stable/([\d\.]+)/";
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
            Path.Combine(installRoot, "bin")
        ];

        string current = startInfo.Environment.TryGetValue("PATH", out string? p) && p != null ? p : string.Empty;
        var entries = current.Split(':', StringSplitOptions.RemoveEmptyEntries).ToList();
        for (int i = preferred.Length - 1; i >= 0; i--)
            PortablePythonService.PrependPath(entries, preferred[i]);
        startInfo.Environment["PATH"] = string.Join(':', entries);
    }

    public async Task<string?> EnsureAria2Async(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        string? existingAria2 = FindInPath("aria2c");
        bool hasZsh = FindInPath("zsh") != null;
        if (existingAria2 != null && hasZsh)
            return existingAria2;

        var missing = new List<string>();
        if (existingAria2 == null) missing.Add("aria2");
        if (!hasZsh) missing.Add("zsh");

        var pkgCmd = DetectLinuxPackageInstallCommand(missing);
        if (pkgCmd == null)
        {
            reporter.Log("Linux: Supported package manager not found; using built-in parallel downloader.");
            return existingAria2;
        }

        bool consent = await reporter.RequestUserConsentAsync(
            "Install Recommended System Packages",
            $"CodeNix recommends installing [{string.Join(", ", missing)}] via your system package manager for high-speed downloads and Zsh terminal support.\nAdministrator approval (sudo/pkexec) will be requested. Proceed?",
            cancellationToken).ConfigureAwait(false);
        if (!consent) return existingAria2;

        string? sudo = FindInPath("sudo");
        string? pkexec = FindInPath("pkexec");
        string elevator = (!Console.IsInputRedirected && !string.IsNullOrEmpty(sudo))
            ? sudo
            : (!string.IsNullOrEmpty(pkexec) && HasGraphicalSession() ? pkexec : (sudo ?? string.Empty));
        if (string.IsNullOrEmpty(elevator))
            return existingAria2;

        reporter.Log($"Linux: Installing {string.Join(", ", missing)}...");
        var psi = new ProcessStartInfo { FileName = elevator, UseShellExecute = false };
        foreach (string arg in pkgCmd)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc != null) await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        return FindInPath("aria2c");
    }

    public Task ExtractArchiveAsync(
        string archivePath, string destinationDir, string componentName, IProgressReporter? reporter, CancellationToken cancellationToken) =>
        ArchiveService.ExtractAsync(archivePath, destinationDir, componentName, reporter, cancellationToken);

    public async Task<bool> InstallFontsAsync(string fontDir, CancellationToken cancellationToken)
    {
        try
        {
            string targetDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "fonts", "codenix");
            Directory.CreateDirectory(targetDir);
            foreach (string ttf in Directory.GetFiles(fontDir, "*.ttf"))
                File.Copy(ttf, Path.Combine(targetDir, Path.GetFileName(ttf)), overwrite: true);

            string? fcCache = FindInPath("fc-cache");
            if (fcCache != null)
            {
                var psi = new ProcessStartInfo { FileName = fcCache, UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add(targetDir);
                using var proc = Process.Start(psi);
                if (proc != null) await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            return true;
        }
        catch { return false; }
    }

    public Task<bool> CreateOrUpdateShortcutsAsync(string installRoot, CancellationToken cancellationToken)
    {
        try
        {
            string root = Path.GetFullPath(installRoot);
            string binDir = Path.Combine(root, "data", "bin");
            Directory.CreateDirectory(binDir);

            string wrapperPath = Path.Combine(binDir, "codenix-desktop-launch");
            string rootEsc = root.Replace("\\", "\\\\").Replace("\"", "\\\"");
            string wrapperScript =
                "#!/usr/bin/env sh\n" +
                $"ROOT=\"{rootEsc}\"\n" +
                "if ls \"$ROOT\"/upgrade_* >/dev/null 2>&1; then\n" +
                "    for term in x-terminal-emulator gnome-terminal konsole xfce4-terminal kitty alacritty xterm; do\n" +
                "        if command -v \"$term\" >/dev/null 2>&1; then\n" +
                "            case \"$term\" in\n" +
                "                gnome-terminal) exec \"$term\" -- \"$ROOT/launcher\" --from-shortcut ;;\n" +
                "                *)              exec \"$term\" -e \"$ROOT/launcher\" --from-shortcut ;;\n" +
                "            esac\n" +
                "        fi\n" +
                "    done\n" +
                "fi\n" +
                "exec \"$ROOT/launcher\" --from-shortcut\n";
            File.WriteAllText(wrapperPath, wrapperScript, new UTF8Encoding(false));
            SetExecutablePermissions(wrapperPath);

            string? icon = Path.Combine(root, "resources", "app", "resources", "linux", "code.png");
            if (!File.Exists(icon) && Directory.Exists(root))
                icon = Directory.GetFiles(root, "code.png", SearchOption.AllDirectories).FirstOrDefault();

            string appsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "applications");
            Directory.CreateDirectory(appsDir);
            string desktopFile = Path.Combine(appsDir, "codenix.desktop");
            string iconLine = !string.IsNullOrEmpty(icon) && File.Exists(icon) ? $"Icon={icon}\n" : string.Empty;
            string content =
                "[Desktop Entry]\n" +
                "Type=Application\n" +
                "Name=CodeNix\n" +
                "Comment=CodeNix Development Environment\n" +
                $"Exec=\"{wrapperPath}\"\n" +
                $"Path={root}\n" +
                iconLine +
                "Terminal=false\n" +
                "Categories=Development;IDE;\n";
            File.WriteAllText(desktopFile, content, new UTF8Encoding(false));
            return Task.FromResult(true);
        }
        catch { return Task.FromResult(false); }
    }

    public async Task PostInstallPlatformAsync(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "id",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-Gn");
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                string groups = await proc.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (!groups.Contains("dialout", StringComparison.Ordinal) && !groups.Contains("uucp", StringComparison.Ordinal))
                {
                    reporter.Log("Note: For replx USB/serial board access on Linux, run: sudo usermod -aG dialout $USER (then re-login).");
                }
            }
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
        string bashRc = Path.Combine(Path.GetFullPath(installRoot), "data", "lib", "bash", ".bashrc").Replace('\\', '/');
        string? zshPath = FindInPath("zsh");
        bool hasZsh = zshPath != null;
        try
        {
            var parseOpts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            var root = JsonNode.Parse(settingsContents, documentOptions: parseOpts)?.AsObject();
            if (root == null) return false;

            root["terminal.integrated.defaultProfile.linux"] = hasZsh ? "Zsh (CodeNix)" : "Bash (CodeNix)";
            if (root["terminal.integrated.profiles.linux"] is not JsonObject profiles)
            {
                profiles = new JsonObject();
                root["terminal.integrated.profiles.linux"] = profiles;
            }
            profiles["Zsh (CodeNix)"] = new JsonObject
            {
                ["path"] = zshPath ?? "zsh",
                ["args"] = new JsonArray("-i"),
                ["env"] = new JsonObject { ["ZDOTDIR"] = zshDir },
                ["icon"] = "terminal-bash"
            };
            profiles["Bash (CodeNix)"] = new JsonObject
            {
                ["path"] = FindInPath("bash") ?? "/bin/bash",
                ["args"] = new JsonArray("--rcfile", bashRc, "-i"),
                ["icon"] = "terminal-bash"
            };

            if (hasZsh)
            {
                if (root["terminal.integrated.env.linux"] is not JsonObject envLinux)
                {
                    envLinux = new JsonObject();
                    root["terminal.integrated.env.linux"] = envLinux;
                }
                envLinux["ZDOTDIR"] = zshDir;
            }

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

    private static bool HasGraphicalSession() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    private static List<string>? DetectLinuxPackageInstallCommand(List<string> packages)
    {
        if (FindInPath("apt-get") != null)
            return ["sh", "-c", "apt-get update && apt-get install -y " + string.Join(" ", packages)];
        if (FindInPath("dnf") != null)
            return ["dnf", "install", "-y", .. packages];
        if (FindInPath("pacman") != null)
            return ["pacman", "-S", "--noconfirm", "--needed", .. packages];
        if (FindInPath("zypper") != null)
            return ["zypper", "--non-interactive", "install", .. packages];
        return null;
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
