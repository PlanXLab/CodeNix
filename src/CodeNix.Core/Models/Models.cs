namespace CodeNix.Core.Models;

public enum AppMode
{
    Install,
    Launch,
    Init,
    CheckVersionsInternal
}

public sealed record PlatformDescriptor(
    string Rid,
    string OsName,
    string Architecture,
    string VSCodePlatformId,
    string MarketplaceTargetPlatform,
    string UvAssetName,
    string PythonOs,
    string PythonArch,
    string PythonLibc,
    string OhMyPoshAssetName);

public sealed record InstallOptions(
    string InstallDirectory,
    string? RequestedPythonVersion,
    bool PortableMode = true);

public sealed record ComponentProgress(
    string ComponentName,
    string Status,
    int Percent);

public sealed record UpgradeItem(
    string FlagName,
    string VersionKey,
    string DisplayName,
    string CurrentVersion,
    string TargetVersion,
    bool RequiresVSCodeShutdown);

public interface IProgressReporter
{
    void ReportComponent(string componentName, string status, int percent);
    void ReportOverall(string status, int percent);
    void Log(string message);
    Task<bool> RequestUserConsentAsync(string title, string message, CancellationToken cancellationToken = default);
}
