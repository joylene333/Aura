using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent;

/// <summary>An application listed in FlowDesk's settings on this computer (never set by the server).</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed record AllowedApplication(string Name, string Path, string? Arguments = null);

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum ApplicationSource
{
    /// <summary>Listed in FlowDesk's settings on this computer.</summary>
    Listed,

    /// <summary>Found installed, in the Start menu.</summary>
    Installed,

    /// <summary>A program path given for a name on the server's admin page.</summary>
    AdminPage,
}

/// <summary>An application FlowDesk can open.</summary>
/// <param name="Name">Its name, as listed or as the Start menu shows it.</param>
/// <param name="Target">What to start: a program path, a shortcut, or a shell:AppsFolder entry.</param>
/// <param name="Arguments">Command-line arguments, for listed applications only.</param>
/// <param name="ExecutablePath">The program that shows its windows, when known.</param>
public sealed record ApplicationEntry(string Name, string Target, string? Arguments, string? ExecutablePath, ApplicationSource Source)
{
    public static ApplicationEntry FromListed(AllowedApplication app)
    {
        var path = Environment.ExpandEnvironmentVariables(app.Path.Trim().Trim('"'));
        return new ApplicationEntry(app.Name, path, app.Arguments, ProgramOf(path), ApplicationSource.Listed);
    }

    /// <summary>
    /// The program that shows the windows of what a path starts: the program inside a Mac bundle, the program a
    /// Linux .desktop file runs, else the path itself.
    /// </summary>
    public static string ProgramOf(string path)
    {
        if (MacOS.MacPaths.IsBundle(path)) return MacOS.MacInstalledApplications.MainProgram(path) ?? path;
        if (OperatingSystem.IsLinux() && path.EndsWith(".desktop", StringComparison.Ordinal))
        {
            var program = Linux.DesktopEntry.Load(path)?.Program();
            return program is null || Linux.DesktopEntry.IsLauncher(program) ? path : program;
        }
        return path;
    }
}

/// <summary>Finds the applications installed on this computer.</summary>
public interface IInstalledApplications
{
    /// <summary>The installed applications, without command shells and system tools. May be cached.</summary>
    IReadOnlyList<ApplicationEntry> List(bool refresh = false);
}

public interface IApplicationLauncher
{
    /// <summary>Applications listed in FlowDesk's settings.</summary>
    IReadOnlyList<AllowedApplication> Applications { get; }

    /// <summary>FlowDesk may open only the listed applications, not everything installed.</summary>
    bool OnlyListed => false;

    /// <summary>Applications found installed; empty when <see cref="OnlyListed"/> is set.</summary>
    IReadOnlyList<ApplicationEntry> Installed(bool refresh = false) => [];

    /// <summary>
    /// Starts an application. <paramref name="processId"/> is the started process when Windows says
    /// (it does not for Store apps, or when an already running program takes the request over).
    /// </summary>
    bool TryLaunch(ApplicationEntry application, out string message, out int? processId);
}

/// <summary>Starts applications with the shell, the way a double-click would.</summary>
public sealed class ApplicationLauncher(
    IReadOnlyList<AllowedApplication> applications,
    IInstalledApplications? installed = null,
    bool onlyListed = false,
    ILogger<ApplicationLauncher>? logger = null) : IApplicationLauncher
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public IReadOnlyList<AllowedApplication> Applications { get; } = applications;

    public bool OnlyListed { get; } = onlyListed;

    public IReadOnlyList<ApplicationEntry> Installed(bool refresh = false)
    {
        if (OnlyListed || installed is null) return [];
        try
        {
            return installed.List(refresh);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not list the installed applications");
            return [];
        }
    }

    public bool TryLaunch(ApplicationEntry application, out string message, out int? processId)
    {
        processId = null;
        if (OperatingSystem.IsMacOS()) return TryLaunchOnMac(application, out message);
        if (OperatingSystem.IsLinux()) return TryLaunchOnLinux(application, out message, out processId);
        try
        {
            var start = application.Target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
                ? new ProcessStartInfo("explorer.exe", application.Target) { UseShellExecute = true }
                : new ProcessStartInfo(application.Target, application.Arguments ?? "") { UseShellExecute = true };
            using var process = Process.Start(start);
            // explorer.exe only hands the request over, so its process says nothing about the application.
            if (!application.Target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) processId = process?.Id;
            _logger.LogInformation("Started {Name} ({Source}: {Target}), process {ProcessId}", application.Name, application.Source,
                application.Target, processId?.ToString() ?? "not reported");
            message = $"Started {application.Name}.";
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start {Name} ({Target})", application.Name, application.Target);
            message = $"Could not start {application.Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Starts an application on Linux the way the applications menu does: a .desktop file runs its Exec command
    /// (in its working directory), a program path runs directly. No shell is involved, so nothing in a name or an
    /// argument is interpreted.
    /// </summary>
    private bool TryLaunchOnLinux(ApplicationEntry application, out string message, out int? processId)
    {
        processId = null;
        try
        {
            ProcessStartInfo start;
            if (application.Target.EndsWith(".desktop", StringComparison.Ordinal))
            {
                var entry = Linux.DesktopEntry.Load(application.Target)
                            ?? throw new InvalidOperationException($"{application.Target} could not be read.");
                if (entry.Terminal) throw new InvalidOperationException("It runs in a terminal, which FlowDesk does not open.");
                var command = entry.Command();
                if (command.Count == 0) throw new InvalidOperationException($"{application.Target} has no command to run.");
                start = new ProcessStartInfo(command[0]) { UseShellExecute = false };
                foreach (var arg in command.Skip(1)) start.ArgumentList.Add(arg);
                if (entry.WorkingDirectory is { Length: > 0 } folder && Directory.Exists(folder)) start.WorkingDirectory = folder;
            }
            else
            {
                start = new ProcessStartInfo(application.Target) { UseShellExecute = false };
            }
            if (!string.IsNullOrWhiteSpace(application.Arguments))
                foreach (var arg in application.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)) start.ArgumentList.Add(arg);
            if (Linux.ChromiumPrograms.Is(start.FileName) && !start.ArgumentList.Contains(Linux.ChromiumPrograms.AccessibilityFlag))
            {
                // So the page's fields are in the control list (see ChromiumPrograms).
                start.ArgumentList.Add(Linux.ChromiumPrograms.AccessibilityFlag);
                start.Environment["ACCESSIBILITY_ENABLED"] = "1";
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("The program did not start.");
            processId = process.Id;
            _logger.LogInformation("Started {Name} ({Source}: {Target}), process {ProcessId}", application.Name, application.Source,
                application.Target, processId);
            message = $"Started {application.Name}.";
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start {Name} ({Target})", application.Name, application.Target);
            message = $"Could not start {application.Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Opens an application on a Mac with <c>open</c>, as a double-click in Finder would: it starts the app, or
    /// brings it forward if it is running. No process id: <c>open</c> hands the request to the system.
    /// </summary>
    private bool TryLaunchOnMac(ApplicationEntry application, out string message)
    {
        try
        {
            // `open` runs a plain program inside Terminal, so only bundles go through it; a program is started directly.
            if (!MacOS.MacPaths.IsBundle(application.Target.TrimEnd('/')))
            {
                var direct = new ProcessStartInfo(application.Target) { UseShellExecute = false };
                if (!string.IsNullOrWhiteSpace(application.Arguments))
                    foreach (var arg in application.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)) direct.ArgumentList.Add(arg);
                using (Process.Start(direct) ?? throw new InvalidOperationException("The program did not start.")) { }
                _logger.LogInformation("Started {Name} ({Source}: {Target})", application.Name, application.Source, application.Target);
                message = $"Started {application.Name}.";
                return true;
            }
            var start = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, RedirectStandardError = true };
            start.ArgumentList.Add(application.Target);
            if (!string.IsNullOrWhiteSpace(application.Arguments))
            {
                start.ArgumentList.Add("--args");
                foreach (var arg in application.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)) start.ArgumentList.Add(arg);
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("open did not start.");
            if (!process.WaitForExit(15000)) throw new TimeoutException("macOS took too long to open it.");
            if (process.ExitCode != 0) throw new InvalidOperationException(process.StandardError.ReadToEnd().Trim());
            _logger.LogInformation("Opened {Name} ({Source}: {Target})", application.Name, application.Source, application.Target);
            message = $"Started {application.Name}.";
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not open {Name} ({Target})", application.Name, application.Target);
            message = $"Could not start {application.Name}: {ex.Message}";
            return false;
        }
    }
}
