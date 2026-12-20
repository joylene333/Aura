using FlowDesk.Agent.Hosting;
using FlowDesk.Contracts;

namespace FlowDesk.Agent.Tests;

/// <summary>Settings from the server's admin page: what FlowDesk checks on the computer, and how they arrive.</summary>
public class ServerSettingsTests
{
    private static readonly string[] WindowsRefused =
        [@"C:\Windows", @"C:\Program Files", @"C:\Program Files (x86)", @"C:\ProgramData", @"C:\Users\pat\AppData",
         @"C:\Users\pat\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup"];
    private static readonly string[] MacRefused = ["/System", "/Library", "/Applications", "/usr", "/etc", "/private", "/Users/pat/Library"];
    private static readonly string[] LinuxRefused = ["/bin", "/etc", "/usr", "/var", "/opt", "/root", "/proc"];

    private static string? Problem(string folder, DesktopPlatform platform) => platform switch
    {
        DesktopPlatform.Windows => ServerSettings.DownloadFolder(folder, platform, @"C:\Users\pat", WindowsRefused).Problem,
        DesktopPlatform.MacOS => ServerSettings.DownloadFolder(folder, platform, "/Users/pat", MacRefused).Problem,
        _ => ServerSettings.DownloadFolder(folder, platform, "/home/pat", LinuxRefused).Problem,
    };

    [Theory]
    [InlineData(@"D:\FlowDesk downloads", DesktopPlatform.Windows, @"D:\FlowDesk downloads")]
    [InlineData(@"C:\Users\pat\Documents\Reports\", DesktopPlatform.Windows, @"C:\Users\pat\Documents\Reports")]
    [InlineData("/Users/pat/Documents/Reports", DesktopPlatform.MacOS, "/Users/pat/Documents/Reports")]
    [InlineData("~/Documents/Reports", DesktopPlatform.MacOS, "/Users/pat/Documents/Reports")]
    [InlineData("/home/pat/FlowDesk", DesktopPlatform.Linux, "/home/pat/FlowDesk")]
    [InlineData("/mnt/data/reports", DesktopPlatform.Linux, "/mnt/data/reports")]
    [InlineData("", DesktopPlatform.Linux, "")]
    public void A_folder_of_the_users_own_is_used(string folder, DesktopPlatform platform, string expected)
    {
        var home = platform switch { DesktopPlatform.Windows => @"C:\Users\pat", DesktopPlatform.MacOS => "/Users/pat", _ => "/home/pat" };
        var refused = platform switch { DesktopPlatform.Windows => WindowsRefused, DesktopPlatform.MacOS => MacRefused, _ => LinuxRefused };
        var (full, problem) = ServerSettings.DownloadFolder(folder, platform, home, refused);
        Assert.Null(problem);
        Assert.Equal(expected, full);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32", DesktopPlatform.Windows, "system")]
    [InlineData(@"c:\program files\App", DesktopPlatform.Windows, "system")]
    [InlineData(@"C:\Users\pat\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup", DesktopPlatform.Windows, "system")]
    [InlineData(@"C:\Users\pat\AppData\Local\Microsoft\WindowsApps", DesktopPlatform.Windows, "system")]
    [InlineData(@"D:\", DesktopPlatform.Windows, "whole drive")]
    [InlineData(@"\\fileserver\share", DesktopPlatform.Windows, "network")]
    [InlineData(@"Downloads\FlowDesk", DesktopPlatform.Windows, "full path")]
    [InlineData(@"C:\Users\pat\..\..\Windows", DesktopPlatform.Windows, "'..'")]
    [InlineData("/Library/LaunchDaemons", DesktopPlatform.MacOS, "system")]
    [InlineData("/Users/pat/Library/LaunchAgents", DesktopPlatform.MacOS, "system")]
    [InlineData("/applications/App.app", DesktopPlatform.MacOS, "system")]
    [InlineData("/etc/cron.d", DesktopPlatform.Linux, "system")]
    [InlineData("/home/pat/.config/autostart", DesktopPlatform.Linux, "hidden")]
    [InlineData("~/.ssh", DesktopPlatform.Linux, "hidden")]
    [InlineData("/", DesktopPlatform.Linux, "whole drive")]
    [InlineData("//server/share", DesktopPlatform.Linux, "network")]
    public void System_program_start_up_and_network_folders_are_refused(string folder, DesktopPlatform platform, string reason)
    {
        var problem = Problem(folder, platform);
        Assert.NotNull(problem);
        Assert.Contains(reason, problem);
    }

    [Fact]
    public void Linux_folder_names_keep_their_case_so_only_the_real_system_folders_are_refused()
    {
        Assert.Null(Problem("/home/pat/Etc", DesktopPlatform.Linux));
        Assert.NotNull(Problem("/Users/pat/library/LaunchAgents", DesktopPlatform.MacOS)); // a Mac's disk ignores case
    }

    [Fact]
    public void A_home_inside_a_refused_folder_is_still_the_users_own()
    {
        // Running as root on Linux: the home folder is /root.
        Assert.Null(ServerSettings.DownloadFolder("/root/Reports", DesktopPlatform.Linux, "/root", LinuxRefused).Problem);
        Assert.NotNull(ServerSettings.DownloadFolder("/root/.config/autostart", DesktopPlatform.Linux, "/root", LinuxRefused).Problem);
        Assert.NotNull(ServerSettings.DownloadFolder("/root", DesktopPlatform.Linux, "/home/pat", LinuxRefused).Problem);
    }

    [Fact]
    public void This_computers_own_system_folders_are_refused()
    {
        var system = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            : OperatingSystem.IsMacOS() ? "/System/Library" : "/usr/bin";
        Assert.NotNull(ServerSettings.DownloadFolder(system).Problem);
        var documents = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "FlowDesk");
        Assert.Null(ServerSettings.DownloadFolder(documents).Problem);
    }

    [Fact]
    public void Shells_and_system_tools_are_left_out_of_the_allowed_applications()
    {
        var (allowed, refused) = ServerSettings.Applications(
        [
            new ListedApplication("Billing", @"C:\Apps\Billing\billing.exe", "--fast"),
            new ListedApplication("Prompt", @"C:\Windows\System32\cmd.exe"),
            new ListedApplication("Reports", "/Applications/Reports.app"),
            new ListedApplication("Shell", "/usr/bin/bash"),
            new ListedApplication("Ledger", "/opt/ledger/ledger", " "),
        ]);
        Assert.Equal(["Billing", "Reports", "Ledger"], allowed.Select(a => a.Name));
        Assert.Equal("--fast", allowed[0].Arguments);
        Assert.Null(allowed[2].Arguments);
        Assert.Equal(["Prompt", "Shell"], refused);
    }

    private static SocketAgentHost Host(FakeSocketServer server, ComputerSettings? local = null, string? problem = null) =>
        new(new SocketAgentHostOptions
        {
            ServerUrl = server.Url,
            DeviceToken = FakeSocketServer.Token,
            MachineName = "test-pc",
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
            LocalSettings = local,
            SettingsProblem = problem,
        }, new ComputerUseAgent(new FakeComputer(1280, 800), new FakeAgentFactory(new ScriptedChatClient()), new NoAppsLauncher(),
            new ComputerUseOptions()), new NoAppsLauncher());

    [Fact]
    public async Task Settings_from_the_server_reach_the_app_and_the_hello_says_FlowDesk_takes_them()
    {
        await using var server = await FakeSocketServer.StartAsync();
        await using var host = Host(server, new ComputerSettings { RecordSessions = true }, "a folder was refused");
        var received = new TaskCompletionSource<ComputerSettings>();
        host.SettingsReceived += s => received.TrySetResult(s);
        await host.StartAsync();

        var hello = await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);
        Assert.Contains(AgentSocketProtocol.Features.ManagedSettings, hello.Status!.Features);
        Assert.Equal("a folder was refused", hello.Status.SettingsProblem);
        Assert.True(hello.Settings!.RecordSessions);

        await server.SendAsync(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.SettingsApply,
            Settings = new ComputerSettings
            {
                Applications = [new ListedApplication("Billing", "/opt/billing/billing")], OnlyListedApplications = true,
                OverlayColor = "blue", DetailedLogging = true, StartAtSignIn = false, RoutineFolder = "/home/pat/FlowDesk",
            },
        });
        var settings = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Billing", Assert.Single(settings.Applications).Name);
        Assert.True(settings.OnlyListedApplications);
        Assert.Equal("blue", settings.OverlayColor);
        Assert.True(settings.DetailedLogging);
        Assert.False(settings.StartAtSignIn);
        Assert.Equal("/home/pat/FlowDesk", settings.RoutineFolder);
    }

    [Fact]
    public async Task A_FlowDesk_nobody_listens_to_for_settings_does_not_offer_to_take_them()
    {
        await using var server = await FakeSocketServer.StartAsync();
        await using var host = Host(server);
        await host.StartAsync();
        var hello = await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);
        Assert.DoesNotContain(AgentSocketProtocol.Features.ManagedSettings, hello.Status!.Features);
        Assert.Null(hello.Settings);
    }
}
