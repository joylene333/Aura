using System.Text.Json;
using System.Text.Json.Serialization;
using Aura.Contracts;
using Aura.SampleWebApp;
using Microsoft.AspNetCore.Authentication;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<AuraServerOptions>(builder.Configuration.GetSection(AuraServerOptions.Section));
builder.Services.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, DeviceTokenAuthenticationHandler>(DeviceTokenAuthenticationHandler.SchemeName, null);
builder.Services.AddAuthorization();
builder.Services.AddSignalR()
    .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton<DeviceRegistry>();
builder.Services.AddSingleton<TaskStore>();
builder.Services.AddSingleton<ComputerUseDispatcher>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapHub<AgentHub>(AgentHubProtocol.DefaultHubPath);

// These endpoints stand in for your chatbot backend. In your app, protect them with your normal
// user authentication and only let users reach their own paired devices.
var api = app.MapGroup("/api");

api.MapGet("/devices", (DeviceRegistry devices) => devices.List());

api.MapPost("/computer-use/tasks", async (StartTaskBody body, ComputerUseDispatcher dispatcher) =>
{
    if (string.IsNullOrWhiteSpace(body.DeviceId) || string.IsNullOrWhiteSpace(body.Instructions))
        return Results.BadRequest(new { error = "deviceId and instructions are required." });

    var result = await dispatcher.DispatchAsync(body.DeviceId, body.Instructions, body.Data, body.Application, body.MaxSteps);
    return result.Accepted
        ? Results.Accepted($"/api/computer-use/tasks/{result.TaskId}", new { taskId = result.TaskId })
        : Results.Conflict(new { error = result.Error });
});

api.MapGet("/computer-use/tasks/{taskId}", (string taskId, TaskStore tasks) =>
    tasks.Get(taskId) is { } record ? Results.Ok(record) : Results.NotFound());

api.MapPost("/computer-use/tasks/{taskId}/cancel", async (string taskId, ComputerUseDispatcher dispatcher) =>
    await dispatcher.CancelAsync(taskId) ? Results.Accepted() : Results.NotFound());

app.Run();

public sealed record StartTaskBody(string DeviceId, string Instructions, JsonElement? Data, string? Application, int? MaxSteps);

public partial class Program;
