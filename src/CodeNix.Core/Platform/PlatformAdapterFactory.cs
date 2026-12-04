namespace CodeNix.Core.Platform;

public static class PlatformAdapterFactory
{
    public static IPlatformAdapter CreateCurrent()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsPlatformAdapter();
        if (OperatingSystem.IsMacOS())
            return new MacOSPlatformAdapter();
        if (OperatingSystem.IsLinux())
            return new LinuxPlatformAdapter();

        throw new PlatformNotSupportedException("Unsupported operating system.");
    }
}
