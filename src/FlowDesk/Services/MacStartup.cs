using System.Security;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Services;

/// <summary>
/// Starts FlowDesk when the user logs in to their Mac, with a launch agent in ~/Library/LaunchAgents (the Mac's
/// counterpart of the Windows Run entry in <see cref="WindowsStartup"/>).
/// </summary>
public static class MacStartup
{
    public const string Label = "com.flowdesk.agent";

    public static string PlistPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", Label + ".plist");

    public static void Apply(bool enabled)
    {
        if (!OperatingSystem.IsMacOS()) return;
        if (enabled && Environment.ProcessPath is { } program)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PlistPath)!);
            File.WriteAllText(PlistPath, Plist(program));
        }
        else if (File.Exists(PlistPath))
        {
            File.Delete(PlistPath);
        }
        AppLogging.For(nameof(MacStartup)).LogInformation(
            enabled ? "FlowDesk will start when this user logs in to the Mac" : "FlowDesk will not start at login");
    }

    /// <summary>The launch agent: run FlowDesk quietly in the menu bar at login, once (not restarted when it quits).</summary>
    internal static string Plist(string program) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key>
          <string>{Label}</string>
          <key>ProgramArguments</key>
          <array>
            <string>{SecurityElement.Escape(program)}</string>
            <string>{WindowsStartup.BackgroundFlag}</string>
          </array>
          <key>RunAtLoad</key>
          <true/>
          <key>ProcessType</key>
          <string>Interactive</string>
        </dict>
        </plist>
        """;
}
