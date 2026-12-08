namespace FlowDesk.Agent.MacOS;

/// <summary>Path rules for macOS application bundles; plain string work, so it runs (and is tested) anywhere.</summary>
public static class MacPaths
{
    /// <summary>The application bundle a program belongs to (…/Name.app), or null for a program outside one.</summary>
    /// <remarks>Apps run from inside their bundle (Name.app/Contents/MacOS/Name), and so do their helpers, so the
    /// bundle names the application. A bundle nested in another (a helper app) belongs to the outer one.</remarks>
    public static string? BundleOf(string? programPath)
    {
        if (string.IsNullOrEmpty(programPath)) return null;
        var cut = programPath.IndexOf(".app/", StringComparison.OrdinalIgnoreCase);
        if (cut >= 0) return programPath[..(cut + 4)];
        return programPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? programPath.TrimEnd('/') : null;
    }

    /// <summary>True for a path to a macOS application bundle.</summary>
    public static bool IsBundle(string? path) =>
        !string.IsNullOrEmpty(path) && path.TrimEnd('/').EndsWith(".app", StringComparison.OrdinalIgnoreCase) && path.StartsWith('/');

    /// <summary>Same application: the same bundle, or the same program when either is outside a bundle.</summary>
    public static bool SameApplication(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        var (bundleA, bundleB) = (BundleOf(a), BundleOf(b));
        return bundleA is not null && bundleB is not null
            ? string.Equals(bundleA, bundleB, StringComparison.OrdinalIgnoreCase)
            : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
