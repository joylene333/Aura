namespace FlowDesk.Agent;

/// <summary>
/// Files with pictures of the screen, which other people with an account on the same computer cannot read. On Windows the
/// user's own folders are private already; on a Mac and Linux a new file or folder is not, unless it is made so.
/// </summary>
internal static class PrivateFiles
{
    private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static async Task WriteAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Owner;
        await using var stream = new FileStream(path, options);
        await stream.WriteAsync(bytes, cancellationToken);
    }

    public static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, Owner | UnixFileMode.UserExecute);
    }
}
