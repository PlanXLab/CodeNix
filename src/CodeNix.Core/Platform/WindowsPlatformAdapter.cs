using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNix.Core.Models;
using CodeNix.Core.Services;
using Microsoft.Win32;

namespace CodeNix.Core.Platform;

public sealed class WindowsPlatformAdapter : IPlatformAdapter
{
    public PlatformDescriptor Descriptor { get; } = new(
        Rid: "win-x64",
        OsName: "windows",
        Architecture: "x64",
        VSCodePlatformId: "win32-x64-archive",
        MarketplaceTargetPlatform: "win32-x64",
        UvAssetName: "uv-x86_64-pc-windows-msvc.zip",
        PythonOs: "windows",
        PythonArch: "x86_64",
        PythonLibc: "none",
        OhMyPoshAssetName: "install-x64.msix");

    public bool IsWindows => true;
    public bool IsMacOS => false;
    public bool IsLinux => false;

    public string DefaultInstallDirectory => @"C:\VSCode";
    public char PathListSeparator => ';';
    public string ExecutableSuffix => ".exe";
    public string VenvBinFolderName => "Scripts";

    public string GetLauncherFileName() => "launcher.exe";
    public string GetLauncherPath(string installRoot) => Path.Combine(installRoot, "launcher.exe");
    public string GetVSCodeExecutablePath(string installRoot) => Path.Combine(installRoot, "Code.exe");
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
    public string GetVSCodeArchiveVersionPattern() => @"VSCode-win32-x64-([\d\.]+)\.zip";
    public string GetVSCodeDownloadUrl(string versionOrLatest) => RemoteUrlRegistry.Format("VSCODE_DOWNLOAD_URL_TEMPLATE", ("version", versionOrLatest), ("platform", Descriptor.VSCodePlatformId));
    public string GetOhMyPoshExecutablePath(string installRoot) => Path.Combine(installRoot, "data", "lib", "pwsh", "bin", "oh-my-posh.exe");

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
            Path.Combine(installRoot, "data", "lib", "pwsh", "bin"),
            Path.Combine(installRoot, "data", "venvs", "global", "Scripts"),
            Path.Combine(installRoot, "bin"),
            Path.Combine(installRoot, "data", "bin"),
            Path.Combine(installRoot, "data", "lib", "uv-tools", "replx", "Scripts"),
            Path.Combine(installRoot, "data", "lib", "pwsh")
        ];

        string current = startInfo.Environment.TryGetValue("PATH", out string? p) && p != null ? p : string.Empty;
        var entries = current.Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        for (int i = preferred.Length - 1; i >= 0; i--)
            PortablePythonService.PrependPath(entries, preferred[i]);
        startInfo.Environment["PATH"] = string.Join(';', entries);
    }

    public async Task<string?> EnsureAria2Async(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        string runtimeExe = Path.Combine(installRoot, "data", "lib", "aria2", "aria2c.exe");
        if (File.Exists(runtimeExe))
            return runtimeExe;

        string tmpRoot = CommonHelper.GetStagingTempRoot(installRoot);
        string archive = Path.Combine(tmpRoot, $"aria2-{Guid.NewGuid():N}.zip");
        string staging = Path.Combine(tmpRoot, $"aria2-stage-{Guid.NewGuid():N}");
        try
        {
            using var client = CommonHelper.CreateHttpClient(TimeSpan.FromMinutes(3));
            await RemoteUrlRegistry.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            string json = await CommonHelper.GetStringWithRetryAsync(client, RemoteUrlRegistry.Get("ARIA2_LATEST_API_URL"), cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            string? url = null;
            if (doc.RootElement.TryGetProperty("assets", out var assets))
            {
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.GetProperty("name").GetString() ?? "";
                    if (Regex.IsMatch(name, @"^aria2-\d+\.\d+\.\d+-win-64bit-build\d+\.zip$"))
                    {
                        url = a.GetProperty("browser_download_url").GetString();
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(url)) return null;

            reporter.Log("aria2: Downloading Windows x64 download accelerator...");
            await CommonHelper.DownloadFileSimpleAsync(client, url, archive, cancellationToken).ConfigureAwait(false);
            await ArchiveService.ExtractAsync(archive, staging, "aria2", null, cancellationToken).ConfigureAwait(false);
            string? found = Directory.GetFiles(staging, "aria2c.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (found == null) return null;

            string destDir = Path.GetDirectoryName(runtimeExe)!;
            Directory.CreateDirectory(destDir);
            CommonHelper.CopyDirectoryRecursive(Path.GetDirectoryName(found)!, destDir);
            return runtimeExe;
        }
        catch (Exception ex)
        {
            reporter.Log("aria2: Unavailable, falling back to HttpClient (" + ex.Message + ")");
            return null;
        }
        finally
        {
            CommonHelper.TryDeleteFile(archive);
            CommonHelper.TryDeleteDirectory(staging);
        }
    }

    public Task ExtractArchiveAsync(
        string archivePath, string destinationDir, string componentName, IProgressReporter? reporter, CancellationToken cancellationToken) =>
        ArchiveService.ExtractAsync(archivePath, destinationDir, componentName, reporter, cancellationToken);

    [SupportedOSPlatform("windows")]
    public Task<bool> InstallFontsAsync(string fontDir, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) return Task.FromResult(false);
        bool ok1 = EnsureWindowsFont(fontDir, "0xProtoNerdFont-Regular.ttf", "0xProto Nerd Font Mono");
        bool ok2 = EnsureWindowsFont(fontDir, "DalseoHealingMedium.ttf", "DalseoHealing");
        return Task.FromResult(ok1 && ok2);
    }

    [SupportedOSPlatform("windows")]
    public Task<bool> CreateOrUpdateShortcutsAsync(string installRoot, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) return Task.FromResult(false);
        bool result = false;
        var thread = new Thread(() =>
        {
            string launcher = GetLauncherPath(installRoot);
            string icon = GetVSCodeExecutablePath(installRoot);
            if (!File.Exists(launcher) || !File.Exists(icon)) return;

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string startMenu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            CommonHelper.TryDeleteFile(Path.Combine(desktop, "VSCode (Portable).lnk"));
            CommonHelper.TryDeleteFile(Path.Combine(startMenu, "VSCode (Portable).lnk"));
            bool dOk = CreateWindowsLnk(Path.Combine(desktop, "CodeNix.lnk"), launcher, installRoot, icon, "--from-shortcut");
            bool sOk = CreateWindowsLnk(Path.Combine(startMenu, "CodeNix.lnk"), launcher, installRoot, icon, "--from-shortcut");
            result = dOk && sOk;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return Task.FromResult(result);
    }

    public Task PostInstallPlatformAsync(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task CopySelfAsLauncherAsync(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        string? self = Environment.ProcessPath;
        if (string.IsNullOrEmpty(self) || !File.Exists(self))
            throw new FileNotFoundException("Could not determine current CodeNix executable path.");

        string target = GetLauncherPath(installRoot);
        if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            reporter.Log("Copying CodeNix binary as launcher.exe...");
            File.Copy(self, target, overwrite: true);
        }
        return Task.CompletedTask;
    }

    public bool ValidateExtensionPayload(string extensionDir, string extensionId)
    {
        if (!string.Equals(extensionId, "ms-python.python", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(extensionId, "ms-python.vscode-python-envs", StringComparison.OrdinalIgnoreCase))
            return true;

        string binDir = Path.Combine(extensionDir, "python-env-tools", "bin");
        string petExe = Path.Combine(binDir, "pet.exe");
        if (File.Exists(petExe)) return true;

        string petRaw = Path.Combine(binDir, "pet");
        if (!File.Exists(petRaw)) return false;

        using var fs = File.OpenRead(petRaw);
        if (fs.Length < 2 || fs.ReadByte() != 'M' || fs.ReadByte() != 'Z')
            return false;

        File.Copy(petRaw, petExe, overwrite: true);
        return true;
    }

    public bool EnsurePortableSettingsPlatform(string installRoot, ref string settingsContents)
    {
        string pwshExe = Path.Combine(installRoot, "data", "lib", "pwsh", "pwsh.exe");
        string escaped = pwshExe.Replace("\\", "\\\\");
        string updated = Regex.Replace(
            settingsContents,
            @"(""path""\s*:\s*"")(?:\$\{env:VSCODE_PORTABLE\}[^""]*pwsh\.exe|[^""]*data\\\\lib\\\\pwsh\\\\pwsh\.exe)("")",
            m => m.Groups[1].Value + escaped + m.Groups[2].Value,
            RegexOptions.IgnoreCase);
        if (!string.Equals(updated, settingsContents, StringComparison.Ordinal))
        {
            settingsContents = updated;
            return true;
        }
        return false;
    }

    public async Task InstallShellAndToolsAsync(
        string installRoot, string tempDir, Dictionary<string, string> versions, IProgressReporter reporter, CancellationToken cancellationToken)
    {
        var dl = new DownloadService();
        dl.SetAria2Executable(Path.Combine(installRoot, "data", "lib", "aria2", "aria2c.exe"));
        var shell = new ShellToolService(this, dl);

        versions["PWSH7_VERSION"] = await shell.InstallPowerShell7WindowsAsync(installRoot, preserveExisting: false, reporter, cancellationToken).ConfigureAwait(false);
        var ompTask = shell.InstallOhMyPoshAsync(installRoot, reporter, cancellationToken);
        var fzfTask = shell.InstallPowerShellModuleWindowsAsync(installRoot, "PSFzf", reporter, cancellationToken);
        var unixTask = shell.InstallPowerShellModuleWindowsAsync(installRoot, "modern-unix-win", reporter, cancellationToken);
        await Task.WhenAll(ompTask, fzfTask, unixTask).ConfigureAwait(false);
        versions["OHMYPOSH_VERSION"] = await ompTask.ConfigureAwait(false);
        versions["PSFZF_VERSION"] = await fzfTask.ConfigureAwait(false);
        versions["MODERN_UNIX_WIN_VERSION"] = await unixTask.ConfigureAwait(false);
    }

    public Task<Dictionary<string, Func<Task<string>>>> GetPlatformUpdateCheckersAsync(string installRoot)
    {
        var map = new Dictionary<string, Func<Task<string>>>
        {
            ["PWSH7_VERSION"] = async () =>
            {
                using var c = CommonHelper.CreateHttpClient(TimeSpan.FromSeconds(20));
                return await CommonHelper.GetLatestGitHubTagViaRedirectAsync(c, RemoteUrlRegistry.Get("PWSH_GITHUB_REPO"), CancellationToken.None).ConfigureAwait(false);
            },
            ["OHMYPOSH_VERSION"] = async () =>
            {
                using var c = CommonHelper.CreateHttpClient(TimeSpan.FromSeconds(20));
                return await CommonHelper.GetLatestGitHubTagViaRedirectAsync(c, RemoteUrlRegistry.Get("OHMYPOSH_GITHUB_REPO"), CancellationToken.None).ConfigureAwait(false);
            },
            ["PSFZF_VERSION"] = () => GetLatestPSGalleryVersionAsync("PSFzf"),
            ["MODERN_UNIX_WIN_VERSION"] = () => GetLatestPSGalleryVersionAsync("modern-unix-win")
        };
        return Task.FromResult(map);
    }

    public bool IsVSCodeRunningInRoot(string installRoot)
    {
        string target = Path.GetFullPath(GetVSCodeExecutablePath(installRoot));
        foreach (var p in Process.GetProcessesByName("Code"))
        {
            try
            {
                if (string.Equals(Path.GetFullPath(p.MainModule?.FileName ?? ""), target, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
            finally { p.Dispose(); }
        }
        return false;
    }

    public void SetExecutablePermissions(string filePath) { /* not needed on Windows */ }

    private static async Task<string> GetLatestPSGalleryVersionAsync(string moduleName)
    {
        using var c = CommonHelper.CreateHttpClient(TimeSpan.FromSeconds(20));
        string resolved = await CommonHelper.ResolveRedirectUrlAsync(
            c, RemoteUrlRegistry.Get("PSGALLERY_PACKAGE_BASE_URL").TrimEnd('/') + "/" + Uri.EscapeDataString(moduleName), CancellationToken.None).ConfigureAwait(false);
        string fileName = Uri.UnescapeDataString(new Uri(resolved).Segments.Last());
        var match = Regex.Match(fileName, $"^{Regex.Escape(moduleName)}\\.(?<v>\\d+(?:\\.\\d+){{1,3}}(?:-[^/?]+)?)\\.nupkg$", RegexOptions.IgnoreCase);
        if (!match.Success) throw new InvalidDataException($"Could not parse PSGallery version for {moduleName}.");
        return match.Groups["v"].Value;
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int AddFontResourceEx(string lpszFilename, uint fl, IntPtr pdv);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [SupportedOSPlatform("windows")]
    private static bool EnsureWindowsFont(string fontDir, string fontFile, string fontName)
    {
        string fontPath = Path.Combine(fontDir, fontFile);
        if (!File.Exists(fontPath)) return false;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
            if (key == null) return false;
            if (string.Equals(key.GetValue(fontName) as string, fontPath, StringComparison.OrdinalIgnoreCase))
                return true;

            key.SetValue(fontName, fontPath, RegistryValueKind.String);
            AddFontResourceEx(fontPath, 0, IntPtr.Zero);
            SendMessageTimeout(new IntPtr(0xffff), 0x001D, IntPtr.Zero, IntPtr.Zero, 0x0002, 2000, out _);
            return true;
        }
        catch { return false; }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [SupportedOSPlatform("windows")]
    private static bool CreateWindowsLnk(string lnkPath, string targetPath, string workingDir, string iconPath, string arguments)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lnkPath)!);
            var link = (IShellLinkW)new ShellLink();
            link.SetPath(targetPath);
            link.SetWorkingDirectory(workingDir);
            link.SetIconLocation(iconPath, 0);
            link.SetArguments(arguments);
            ((IPersistFile)link).Save(lnkPath, false);
            return true;
        }
        catch { return false; }
    }
}
