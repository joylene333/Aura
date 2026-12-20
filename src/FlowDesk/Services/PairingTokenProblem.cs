using FlowDesk.Agent;

namespace FlowDesk.Services;

/// <summary>What FlowDesk says when the saved pairing token cannot be read, in the words of the system it runs on.</summary>
internal static class PairingTokenProblem
{
    /// <summary>Why the saved pairing token could not be read, and what to do about it.</summary>
    public static string Unreadable(DesktopPlatform platform) => platform switch
    {
        DesktopPlatform.MacOS => "The saved pairing token could not be read from the Keychain (access was refused, or it was saved " +
                                 "by another Mac user or computer); allow FlowDesk to use the Keychain and start it again, or pair again",
        DesktopPlatform.Linux => "The saved pairing token could not be read from the desktop keyring (it may be locked, or no " +
                                 "keyring service is running); unlock the keyring and start FlowDesk again, or pair again",
        _ => "The saved pairing token could not be decrypted (it was saved by another Windows user or computer); pair again",
    };
}
