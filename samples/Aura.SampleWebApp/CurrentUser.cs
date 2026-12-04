namespace Aura.SampleWebApp;

/// <summary>
/// The sample has no sign-in, so every request acts as one demo user. In your app, use the signed-in
/// user's id instead (for example <c>httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)</c>)
/// and require authentication on the pairing and task endpoints.
/// </summary>
public static class CurrentUser
{
    public const string DemoUser = "demo@example.com";

    public static string Get(HttpContext context) => context.User.Identity?.IsAuthenticated == true
        ? context.User.Identity.Name ?? DemoUser
        : DemoUser;
}
