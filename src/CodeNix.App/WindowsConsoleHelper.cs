using System.Runtime.InteropServices;
using System.Text;

namespace CodeNix.App;

/// <summary>
/// Allows the Windows WinExe binary to launch VS Code completely silently (zero console window flash),
/// while dynamically attaching/allocating a UTF-8 ANSI console only when interactive TUI is needed.
/// </summary>
internal static class WindowsConsoleHelper
{
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private const int StdOutputHandle = -11;
    private const uint EnableVirtualTerminalProcessing = 0x0004;

    public static bool AllocatedNewConsole { get; private set; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    public static void EnsureConsole()
    {
        if (!OperatingSystem.IsWindows())
            return;

        if (GetConsoleWindow() == IntPtr.Zero)
        {
            if (!AttachConsole(AttachParentProcess))
            {
                if (AllocConsole())
                    AllocatedNewConsole = true;
            }
        }

        try
        {
            Console.InputEncoding = Encoding.UTF8;
            Console.OutputEncoding = Encoding.UTF8;
            IntPtr hOut = GetStdHandle(StdOutputHandle);
            if (hOut != IntPtr.Zero && GetConsoleMode(hOut, out uint mode))
                SetConsoleMode(hOut, mode | EnableVirtualTerminalProcessing);
        }
        catch { /* best effort */ }
    }

    public static void CloseConsole()
    {
        if (OperatingSystem.IsWindows() && AllocatedNewConsole)
        {
            FreeConsole();
            AllocatedNewConsole = false;
        }
    }
}
