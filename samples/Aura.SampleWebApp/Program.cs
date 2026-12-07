using System.Text.Json;
using System.Text.Json.Serialization;
using Aura.Contracts;
using Aura.SampleWebApp;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<AuraServerOptions>(builder.Configuration.GetSection(AuraServerOptions.Section));
builder.Services.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, DeviceTokenAuthenticationHandler>(DeviceTokenAuthenticationHandler.SchemeName, null);
builder.Services.AddAuthorization();
builder.Services.AddSignalR()
    .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton<DeviceStore>();
builder.Services.AddSingleton<DeviceRegistry>();
builder.Services.AddSingleton<TaskStore>();
builder.Services.AddSingleton<LlmSettingsStore>();
builder.Services.AddSingleton<ComputerUseDispatcher>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapHub<AgentHub>(AgentHubProtocol.DefaultHubPath);

// These endpoints stand in for your chatbot backend and settings pages. In your app, protect them
// with your normal user sign-in; CurrentUser.Get then returns the real user.
var api = app.MapGroup("/api");

// ---- Pairing: the "Pair a computer" page (wwwroot/pair.html) ----

api.MapGet("/pairing/devices", (HttpContext http, DeviceStore store, DeviceRegistry online) =>
    store.ListFor(CurrentUser.Get(http)).Select(d => new
    {
        d.DeviceId,
        d.Name,
        d.CreatedAt,
        d.LastConnectedAt,
        Online = online.IsOnline(d.DeviceId),
    }));

api.MapPost("/pairing/devices", (PairBody body, HttpContext http, DeviceStore store, IOptions<AuraServerOptions> options) =>
{
    var name = body.Name?.Trim() ?? "";
    if (name.Length is 0 or > 80)
        return Results.BadRequest(new { error = "Give the computer a name of up to 80 characters." });

    var (device, token) = store.Pair(name, CurrentUser.Get(http));
    var serverUrl = string.IsNullOrWhiteSpace(options.Value.PublicUrl)
        ? $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}"
        : options.Value.PublicUrl;

    // The token appears in this response only. It cannot be shown again: only its hash is stored.
    return Results.Ok(new
    {
        device.DeviceId,
        device.Name,
        ServerUrl = serverUrl,
        Token = token,
        PairingKey = PairingKey.Create(serverUrl, token),
    });
});

api.MapDelete("/pairing/devices/{deviceId}", (string deviceId, HttpContext http, DeviceStore store, DeviceRegistry online) =>
{
    if (!store.Revoke(deviceId, CurrentUser.Get(http)))
        return Results.NotFound();

    online.Disconnect(deviceId); // the token no longer works, so a reconnect is refused
    return Results.NoContent();
});

// ---- The model Aura uses: entered on the test console, kept in memory, never sent back ----

api.MapGet("/llm", (HttpContext http, LlmSettingsStore store, IOptionsMonitor<AuraServerOptions> options) =>
{
    var configured = options.CurrentValue.Llm;
    var mine = store.Get(CurrentUser.Get(http));
    return Results.Ok(new
    {
        Providers = LlmSettingsStore.Providers,
        Custom = mine is null ? null : new { mine.Provider, mine.Endpoint, mine.Model, HasKey = mine.ApiKey.Length > 0, mine.UpdatedAt },
        // What tasks use when nothing is entered here. Never the key itself.
        Server = new
        {
            configured.Provider,
            configured.Model,
            configured.Endpoint,
            HasKey = !string.IsNullOrWhiteSpace(configured.ApiKey),
        },
    });
});

api.MapPut("/llm", (LlmSettingsBody body, HttpContext http, LlmSettingsStore store, ILogger<LlmSettingsStore> log) =>
{
    var user = CurrentUser.Get(http);
    var (settings, error) = LlmSettingsStore.Validate(body, store.Get(user));
    if (settings is null) return Results.BadRequest(new { error });

    store.Set(user, settings);
    log.LogInformation("Model settings changed to {Settings} (key {Key})", settings, settings.ApiKey.Length > 0 ? "set" : "none");
    return Results.Ok(new { settings.Provider, settings.Endpoint, settings.Model, HasKey = settings.ApiKey.Length > 0, settings.UpdatedAt });
});

api.MapDelete("/llm", (HttpContext http, LlmSettingsStore store) =>
{
    store.Remove(CurrentUser.Get(http));
    return Results.NoContent();
});

// ---- Computer-use tasks ----

api.MapGet("/devices", (HttpContext http, DeviceRegistry devices, DeviceStore store) =>
{
    var mine = store.ListFor(CurrentUser.Get(http)).Select(d => d.DeviceId).ToHashSet();
    return devices.List().Where(d => mine.Contains(d.DeviceId));
});

api.MapPost("/computer-use/tasks", async (StartTaskBody body, HttpContext http, DeviceStore store, ComputerUseDispatcher dispatcher) =>
{
    if (string.IsNullOrWhiteSpace(body.DeviceId) || string.IsNullOrWhiteSpace(body.Instructions))
        return Results.BadRequest(new { error = "deviceId and instructions are required." });

    // Users may only send work to their own computers.
    if (store.Get(body.DeviceId)?.Owner != CurrentUser.Get(http))
        return Results.NotFound(new { error = $"No paired computer '{body.DeviceId}'." });

    var result = await dispatcher.DispatchAsync(body.DeviceId, body.Instructions, body.Data, body.Application, body.MaxSteps);
    return result.Accepted
        ? Results.Accepted($"/api/computer-use/tasks/{result.TaskId}", new { taskId = result.TaskId })
        : Results.Conflict(new { error = result.Error });
});

api.MapGet("/computer-use/tasks/{taskId}", (string taskId, HttpContext http, TaskStore tasks, DeviceStore store) =>
    tasks.Get(taskId) is { } record && store.Get(record.DeviceId)?.Owner == CurrentUser.Get(http)
        ? Results.Ok(record)
        : Results.NotFound());

api.MapPost("/computer-use/tasks/{taskId}/cancel", async (string taskId, HttpContext http, TaskStore tasks, DeviceStore store, ComputerUseDispatcher dispatcher) =>
    tasks.Get(taskId) is { } record && store.Get(record.DeviceId)?.Owner == CurrentUser.Get(http) && await dispatcher.CancelAsync(taskId)
        ? Results.Accepted()
        : Results.NotFound());

app.Run();

public sealed record PairBody(string? Name);

public sealed record StartTaskBody(string DeviceId, string Instructions, JsonElement? Data, string? Application, int? MaxSteps);

public partial class Program;
