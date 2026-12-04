using System.Diagnostics;
using CodeNix.Core.Models;

namespace CodeNix.Core.Platform;

public interface IPlatformAdapter
{
    PlatformDescriptor Descriptor { get; }
    bool IsWindows { get; }
    bool IsMacOS { get; }
    bool IsLinux { get; }

    string DefaultInstallDirectory { get; }
    char PathListSeparator { get; }
    string ExecutableSuffix { get; }
    string VenvBinFolderName { get; }

    string GetLauncherFileName();
    string GetLauncherPath(string installRoot);
    string GetVSCodeExecutablePath(string installRoot);
    string GetVSCodeCliJsPath(string installRoot);
    string GetVSCodeArchiveVersionPattern();
    string GetVSCodeDownloadUrl(string versionOrLatest);
    string GetOhMyPoshExecutablePath(string installRoot);

    ProcessStartInfo CreateVSCodeStartInfo(string installRoot, bool portableMode);
    void ApplyPlatformPaths(ProcessStartInfo startInfo, string installRoot);

    Task<string?> EnsureAria2Async(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken);
    Task ExtractArchiveAsync(string archivePath, string destinationDir, string componentName, IProgressReporter? reporter, CancellationToken cancellationToken);

    Task<bool> InstallFontsAsync(string fontDir, CancellationToken cancellationToken);
    Task<bool> CreateOrUpdateShortcutsAsync(string installRoot, CancellationToken cancellationToken);
    Task PostInstallPlatformAsync(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken);
    Task CopySelfAsLauncherAsync(string installRoot, IProgressReporter reporter, CancellationToken cancellationToken);

    bool ValidateExtensionPayload(string extensionDir, string extensionId);
    bool EnsurePortableSettingsPlatform(string installRoot, ref string settingsContents);
    Task InstallShellAndToolsAsync(string installRoot, string tempDir, Dictionary<string, string> versions, IProgressReporter reporter, CancellationToken cancellationToken);
    Task<Dictionary<string, Func<Task<string>>>> GetPlatformUpdateCheckersAsync(string installRoot);
    bool IsVSCodeRunningInRoot(string installRoot);
    void SetExecutablePermissions(string filePath);
}
