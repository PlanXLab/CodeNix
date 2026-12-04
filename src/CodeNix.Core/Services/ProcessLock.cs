namespace CodeNix.Core.Services;

/// <summary>
/// Cross-platform inter-process lock backed by an exclusive FileStream lock file.
/// Replaces Windows-only named Mutex("Local\...") and is automatically released by the OS kernel on crash.
/// </summary>
public sealed class ProcessLock : IDisposable
{
    private FileStream? _stream;

    private ProcessLock(FileStream stream)
    {
        _stream = stream;
    }

    public static ProcessLock? TryAcquire(string installRoot, string lockName, TimeSpan? waitTimeout = null)
    {
        string lockDir = Path.Combine(installRoot, "data", ".locks");
        Directory.CreateDirectory(lockDir);
        string lockPath = Path.Combine(lockDir, lockName + ".lock");

        DateTime deadline = waitTimeout.HasValue ? DateTime.UtcNow + waitTimeout.Value : DateTime.MinValue;
        while (true)
        {
            try
            {
                var stream = new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
                return new ProcessLock(stream);
            }
            catch (IOException)
            {
                if (!waitTimeout.HasValue || DateTime.UtcNow >= deadline)
                    return null;
                Thread.Sleep(150);
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream != null)
        {
            try { stream.Dispose(); }
            catch { /* ignore cleanup errors */ }
        }
    }
}
