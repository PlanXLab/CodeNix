using System.Text.RegularExpressions;
using CodeNix.Core.Models;
using CodeNix.Core.Services;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace CodeNix.App;

internal static class TuiRunner
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (OperatingSystem.IsWindows()) { try { Console.Title = "CodeNix"; } catch { } }
        RenderBanner();

        try
        {
            if (Program.CurrentMode == AppMode.Init)
            {
                var reporter = new SimpleTuiReporter();
                return await Program.Launcher.RunInitMaintenanceAsync(Program.BaseDir, reporter);
            }

            if (Program.CurrentMode == AppMode.Launch && Program.PendingUpgrades.Count > 0)
                return await RunUpgradeFlowAsync();

            return await RunInstallFlowAsync();
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.MarkupLine("\n[yellow]Operation cancelled by user.[/]");
            return 1;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"\n[bold red]ERROR:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
    }

    private static void RenderBanner()
    {
        string rid = Program.Platform.Descriptor.Rid.ToUpperInvariant();
        string desc = Program.Platform.IsWindows
            ? "Portable VS Code + PowerShell 7 + Python (uv) Environment"
            : "VS Code + Zsh (Oh My Posh) + Python (uv) Environment";

        var panel = new Panel(
            new Markup($"[bold white]CodeNix[/] [bold deepskyblue1]v1.0.0[/]  [grey]({rid})[/]\n[silver]{desc}[/]\n[grey]Created by Atticle at PlanXLab • devcamp@planxlab.com[/]"))
        {
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.SteelBlue1),
            Padding = new Padding(2, 1, 2, 1),
            Expand = true
        };
        AnsiConsole.Write(panel);
        AnsiConsole.WriteLine();
    }

    private static async Task<int> RunInstallFlowAsync()
    {
        string defaultDir = Program.Platform.DefaultInstallDirectory;
        string targetDir;
        while (true)
        {
            targetDir = ExpandHomePath(AnsiConsole.Prompt(
                new TextPrompt<string>("[bold cyan]Installation Path[/]")
                    .DefaultValue(defaultDir)
                    .PromptStyle("white")).Trim());

            if (IsInstallPathAvailable(targetDir, out string msg))
            {
                AnsiConsole.MarkupLine($"  [green]✓[/] [grey]{Markup.Escape(msg)}[/]");
                break;
            }
            AnsiConsole.MarkupLine($"  [red]✗ {Markup.Escape(msg)}[/]");
        }

        string resolvedPython;
        while (true)
        {
            string pyInput = AnsiConsole.Prompt(
                new TextPrompt<string>("[bold cyan]Python Version[/] [grey](blank = latest stable, or x.y / x.y.z)[/]")
                    .AllowEmpty()
                    .PromptStyle("white")).Trim();

            if (!PortablePythonService.IsValidPythonVersionRequest(pyInput))
            {
                AnsiConsole.MarkupLine("  [red]✗ Enter a Python version in x.y or x.y.z format.[/]");
                continue;
            }

            try
            {
                string? req = string.IsNullOrWhiteSpace(pyInput) ? null : pyInput;
                resolvedPython = await AnsiConsole.Status()
                    .Spinner(Spinner.Known.Dots)
                    .SpinnerStyle(Style.Parse("deepskyblue1"))
                    .StartAsync(req == null ? "Checking latest stable Python..." : $"Checking Python {req} availability...",
                        _ => Program.Python.ResolveAvailablePythonVersionAsync(req, CancellationToken.None));

                AnsiConsole.MarkupLine($"  [green]✓[/] [green]Selected: Python {Markup.Escape(resolvedPython)}[/]");
                break;
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"  [red]✗ {Markup.Escape(ex.Message)}[/]");
            }
        }

        AnsiConsole.WriteLine();
        var summary = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey37);
        summary.AddColumn("[bold]Setting[/]");
        summary.AddColumn("[bold]Value[/]");
        summary.AddRow("Platform", Program.Platform.Descriptor.Rid);
        summary.AddRow("Install Folder", Markup.Escape(targetDir));
        summary.AddRow("Python Runtime", $"CPython {resolvedPython} (uv-managed)");
        summary.AddRow("Shell & Theme", Program.Platform.IsWindows ? "PowerShell 7 + Oh My Posh" : "Zsh (ZDOTDIR) + Oh My Posh");
        summary.AddRow("Fonts", "0xProto Nerd Font + DalseoHealing (PlanXLab/tOS)");
        AnsiConsole.Write(summary);
        AnsiConsole.WriteLine();

        if (!AnsiConsole.Confirm("Start installation?", defaultValue: true))
        {
            AnsiConsole.MarkupLine("[yellow]Installation cancelled.[/]");
            return 0;
        }

        var prepReporter = new SimpleTuiReporter();
        await Program.Installer.PrepareDownloadAcceleratorAsync(targetDir, prepReporter, CancellationToken.None);
        AnsiConsole.WriteLine();

        string shellLabel = Program.Platform.IsWindows ? "PowerShell 7" : "Shell & Tools";
        int overallTaskId = -1;

        await AnsiConsole.Progress()
            .AutoClear(false)
            .HideCompleted(false)
            .Columns(
                new SpinnerColumn(Spinner.Known.Dots),
                new TaskDescriptionColumn(),
                new ProgressBarColumn { CompletedStyle = new Style(Color.DeepSkyBlue1), FinishedStyle = new Style(Color.SpringGreen2) },
                new PercentageColumn(),
                new OverallOnlyElapsedColumn(() => overallTaskId))
            .StartAsync(async ctx =>
            {
                var overallTask = ctx.AddTask("[bold white]Overall Progress[/]", maxValue: 100);
                overallTaskId = overallTask.Id;
                var pythonTask = ctx.AddTask("[cyan]Python (uv)[/]", maxValue: 100);
                var vscodeTask = ctx.AddTask("[deepskyblue1]VS Code + Extensions[/]", maxValue: 100);
                var shellTask = ctx.AddTask($"[mediumpurple2]{shellLabel}[/]", maxValue: 100);

                var reporter = new LiveProgressReporter(overallTask, pythonTask, vscodeTask, shellTask);
                var options = new InstallOptions(targetDir, resolvedPython, PortableMode: true);
                await Program.Installer.InstallAsync(options, reporter, CancellationToken.None, aria2AlreadyPrepared: true);

                overallTask.Value = 100;
                pythonTask.Value = 100;
                vscodeTask.Value = 100;
                shellTask.Value = 100;
                overallTask.StopTask();
                pythonTask.StopTask();
                vscodeTask.StopTask();
                shellTask.StopTask();
            });

        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Panel(
            new Markup($"[bold green]✓ Installation completed successfully![/]\n[grey]Launch VS Code via:[/] [white]{Markup.Escape(Program.Platform.GetLauncherPath(targetDir))}[/]"))
        {
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.SpringGreen2)
        });
        return 0;
    }

    private static async Task<int> RunUpgradeFlowAsync()
    {
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.SteelBlue1);
        table.AddColumn("[bold]Component[/]");
        table.AddColumn("[bold]Current[/]");
        table.AddColumn("[bold]Available[/]");
        foreach (var item in Program.PendingUpgrades)
            table.AddRow(Markup.Escape(item.DisplayName), $"[grey]{Markup.Escape(item.CurrentVersion)}[/]", $"[green]{Markup.Escape(item.TargetVersion)}[/]");

        AnsiConsole.MarkupLine("[bold yellow]Updates are available for CodeNix:[/]");
        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();

        bool shouldUpgrade = !Console.IsInputRedirected && AnsiConsole.Confirm("Apply updates before launching VS Code?", defaultValue: true);
        if (shouldUpgrade)
        {
            int overallTaskId = -1;
            await AnsiConsole.Progress()
                .AutoClear(false)
                .Columns(
                    new SpinnerColumn(Spinner.Known.Dots),
                    new TaskDescriptionColumn(),
                    new ProgressBarColumn { CompletedStyle = new Style(Color.DeepSkyBlue1), FinishedStyle = new Style(Color.SpringGreen2) },
                    new PercentageColumn(),
                    new OverallOnlyElapsedColumn(() => overallTaskId))
                .StartAsync(async ctx =>
                {
                    var overallTask = ctx.AddTask("[bold white]Upgrading components...[/]", maxValue: 100);
                    overallTaskId = overallTask.Id;
                    var reporter = new LiveProgressReporter(overallTask, null, null, null);
                    await Program.Upgrader.UpgradeAsync(Program.BaseDir, Program.PendingUpgrades, reporter, CancellationToken.None);
                    overallTask.Value = 100;
                    overallTask.StopTask();
                });
        }

        if (Program.Launcher.LaunchVSCode(Program.BaseDir))
        {
            WindowsConsoleHelper.CloseConsole();
            await Program.Launcher.RunBackgroundMaintenanceAsync(Program.BaseDir);
        }

        return 0;
    }

    private static string ExpandHomePath(string path)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(path) || path[0] != '~')
            return path;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path == "~") return home;
        if (path.StartsWith("~/", StringComparison.Ordinal))
            return Path.Combine(home, path[2..]);
        return path;
    }

    private static bool IsInstallPathAvailable(string path, out string message)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            message = "Choose an installation folder.";
            return false;
        }
        if (Program.Platform.IsWindows)
        {
            if (!Regex.IsMatch(path, @"^[A-Za-z]:\\[^\\]+.*$"))
            {
                message = @"Enter a path such as C:\VSCode.";
                return false;
            }
            if (path.EndsWith('\\') && path.Length > 3)
            {
                message = "A trailing backslash is not allowed.";
                return false;
            }
        }
        else if (!Path.IsPathRooted(path))
        {
            message = "Enter an absolute path (e.g. ~/.codenix or /opt/codenix).";
            return false;
        }

        if (Directory.Exists(path) || File.Exists(path))
        {
            message = "Target path already exists; choose a new folder.";
            return false;
        }

        message = "Target folder is available.";
        return true;
    }

    private sealed class OverallOnlyElapsedColumn : ProgressColumn
    {
        private readonly Func<int> _getOverallTaskId;

        public OverallOnlyElapsedColumn(Func<int> getOverallTaskId) =>
            _getOverallTaskId = getOverallTaskId;

        protected override bool NoWrap => true;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime)
        {
            if (task.Id != _getOverallTaskId())
                return Text.Empty;

            TimeSpan elapsed = task.ElapsedTime ?? TimeSpan.Zero;
            return new Text($"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}", new Style(Color.Grey));
        }
    }

    private sealed class SimpleTuiReporter : IProgressReporter
    {
        public void ReportComponent(string componentName, string status, int percent) { }
        public void ReportOverall(string status, int percent) =>
            AnsiConsole.MarkupLine($"[deepskyblue1]==>[/] {Markup.Escape(status)}");
        public void Log(string message) =>
            AnsiConsole.MarkupLine($"  [grey]{Markup.Escape(message)}[/]");
        public Task<bool> RequestUserConsentAsync(string title, string message, CancellationToken cancellationToken = default)
        {
            AnsiConsole.MarkupLine($"\n[bold yellow]{Markup.Escape(title)}[/]");
            AnsiConsole.MarkupLine($"[silver]{Markup.Escape(message)}[/]");
            return Task.FromResult(AnsiConsole.Confirm("Proceed?", defaultValue: true));
        }
    }

    private sealed class LiveProgressReporter : IProgressReporter
    {
        private readonly ProgressTask _overall;
        private readonly ProgressTask? _python;
        private readonly ProgressTask? _vscode;
        private readonly ProgressTask? _shell;

        public LiveProgressReporter(ProgressTask overall, ProgressTask? python, ProgressTask? vscode, ProgressTask? shell)
        {
            _overall = overall;
            _python = python;
            _vscode = vscode;
            _shell = shell;
        }

        public void ReportComponent(string componentName, string status, int percent)
        {
            string norm = componentName.Trim().ToLowerInvariant();
            int clamped = Math.Clamp(percent, 0, 100);
            if (norm is "python" or "uv" && _python != null)
            {
                _python.Value = Math.Max(_python.Value, clamped);
                _python.Description = $"[cyan]Python (uv)[/] [grey]{Markup.Escape(status)}[/]";
                if (clamped >= 100) _python.StopTask();
            }
            else if (norm is "vs code" or "vscode" or "extensions" && _vscode != null)
            {
                _vscode.Value = Math.Max(_vscode.Value, clamped);
                _vscode.Description = $"[deepskyblue1]VS Code[/] [grey]{Markup.Escape(status)}[/]";
                if (clamped >= 100) _vscode.StopTask();
            }
            else if (norm is "powershell 7" or "oh my posh" or "unix tools" or "shell & tools" or "psfzf" or "modern-unix-win" && _shell != null)
            {
                string label = Program.Platform.IsWindows ? "PowerShell 7" : "Shell & Tools";
                _shell.Value = Math.Max(_shell.Value, clamped);
                _shell.Description = $"[mediumpurple2]{label}[/] [grey]{Markup.Escape(status)}[/]";
                if (clamped >= 100) _shell.StopTask();
            }
        }

        public void ReportOverall(string status, int percent)
        {
            int clamped = Math.Clamp(percent, 0, 100);
            _overall.Value = Math.Max(_overall.Value, clamped);
            _overall.Description = $"[bold white]{Markup.Escape(status)}[/]";
        }

        public void Log(string message) =>
            AnsiConsole.MarkupLine($"[grey][[{DateTime.Now:HH:mm:ss}]][/] {Markup.Escape(message)}");

        public Task<bool> RequestUserConsentAsync(string title, string message, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }
}
