using System.Net.WebSockets;
using System.Text;
using ForrestTF2Manager.Service.Managers;
using ForrestTF2Manager.Shared;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService(options => options.ServiceName = "Forrest TF2 Manager Service");
builder.WebHost.UseUrls("http://127.0.0.1:27420");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 2L * 1024 * 1024 * 1024);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 2L * 1024 * 1024 * 1024);

builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<LogHub>();
builder.Services.AddSingleton<SourceQueryClient>();
builder.Services.AddSingleton<SteamCmdManager>();
builder.Services.AddSingleton<ServerConfigManager>();
builder.Services.AddSingleton<RconClient>();
builder.Services.AddSingleton<ServerProcessManager>();
builder.Services.AddSingleton<MapManager>();
builder.Services.AddSingleton<FastDlManager>();
builder.Services.AddSingleton<ContentManager>();
builder.Services.AddSingleton<ConfigFileManager>();
builder.Services.AddSingleton<RepositoryManager>();
builder.Services.AddSingleton<ContentStoreManager>();
builder.Services.AddHostedService<ConsoleLogTailer>();
builder.Services.AddHostedService<ScheduleManager>();

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.MapGet("/api/health", () => Results.Ok(new
{
    name = "Forrest TF2 Manager",
    version = "0.7.0",
    status = "ok"
}));

app.MapGet("/api/status", async (ServerProcessManager server, CancellationToken ct) =>
    Results.Ok(await server.GetStatusAsync(ct)));

app.MapGet("/api/settings", (SettingsStore settings) => Results.Ok(settings.Current));

app.MapPut("/api/settings", async (
    ManagerSettings incoming,
    SettingsStore settings,
    FastDlManager fastDl,
    LogHub log,
    CancellationToken ct) =>
{
    var saved = await settings.SaveAsync(incoming, ct);
    await fastDl.ApplyServerConfigAsync(ct);
    await log.WriteAsync("Settings", "Manager settings were saved.");
    return Results.Ok(saved);
});

app.MapPut("/api/settings/commit", async (
    SettingsCommitRequest request,
    SettingsStore settings,
    ServerProcessManager server,
    FastDlManager fastDl,
    LogHub log,
    CancellationToken ct) =>
{
    var before = settings.Current;
    var incoming = request.Settings ?? new ManagerSettings();

    var restartRequired =
        !string.Equals(before.ServerPath, incoming.ServerPath, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(before.ServerExecutable, incoming.ServerExecutable, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(before.DefaultMap, incoming.DefaultMap, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(before.BindAddress, incoming.BindAddress, StringComparison.OrdinalIgnoreCase) ||
        before.MaxPlayers != incoming.MaxPlayers ||
        before.Port != incoming.Port ||
        !string.Equals(before.AdditionalArguments, incoming.AdditionalArguments, StringComparison.Ordinal);

    await settings.SaveAsync(incoming, ct);
    await fastDl.ApplyServerConfigAsync(ct);
    await log.WriteAsync(
        "Settings",
        restartRequired
            ? "Manager settings were saved; launch-sensitive values changed."
            : "Manager settings were saved.");

    var status = await server.GetStatusAsync(ct);
    if (restartRequired && request.RestartIfNeeded && status.IsRunning)
    {
        var restart = await server.RestartAsync(false, ct);
        if (!restart.Success)
            return Results.BadRequest(CommitResult.Fail(
                $"Settings were saved, but restart failed: {restart.Message}"));

        return Results.Ok(CommitResult.Ok(
            "Settings saved and server restarted.",
            true,
            true,
            false));
    }

    return Results.Ok(CommitResult.Ok(
        restartRequired
            ? "Settings saved. Restart the server to apply launch-setting changes."
            : "Settings saved.",
        restartRequired,
        false,
        false));
});

app.MapGet("/api/server/config", (ServerConfigManager config) =>
    Results.Ok(config.Read()));

app.MapPut("/api/server/config", async (
    ServerConfigModel model,
    ServerConfigManager config,
    ServerProcessManager server,
    CancellationToken ct) =>
{
    var result = await config.SaveAsync(model, ct);
    if (result.Success && (await server.GetStatusAsync(ct)).IsRunning)
    {
        var safeHostname = model.Hostname.Replace("\"", "'");
        await server.SendCommandAsync($"hostname \"{safeHostname}\"", ct);
    }

    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
});

app.MapPost("/api/server/start", async (
    ServerProcessManager server,
    CancellationToken ct) =>
    ToResult(await server.StartAsync(ct)));

app.MapPost("/api/server/stop", async (
    ServerProcessManager server,
    CancellationToken ct) =>
    ToResult(await server.StopAsync(ct)));

app.MapPost("/api/server/restart", async (
    ServerProcessManager server,
    CancellationToken ct) =>
    ToResult(await server.RestartAsync(false, ct)));

app.MapPost("/api/server/update-restart", async (
    ServerProcessManager server,
    CancellationToken ct) =>
    ToResult(await server.RestartAsync(true, ct)));

app.MapPost("/api/server/command", async (
    ConsoleCommand command,
    ServerProcessManager server,
    CancellationToken ct) =>
    ToResult(await server.SendCommandAsync(command.Command, ct)));

app.MapPut("/api/server/maxplayers/{count:int}", async (
    int count,
    SettingsStore settings,
    ServerProcessManager server,
    LogHub log,
    CancellationToken ct) =>
{
    if (count is < 1 or > 64)
        return Results.BadRequest(ApiResult.Fail("Player capacity must be between 1 and 64."));

    var current = settings.Current;
    current.MaxPlayers = count;
    await settings.SaveAsync(current, ct);

    var status = await server.GetStatusAsync(ct);
    if (status.IsRunning)
    {
        var live = await server.SendCommandAsync($"maxplayers {count}", ct);
        await server.SendCommandAsync($"sv_visiblemaxplayers {count}", ct);
        await log.WriteAsync("Server", $"Player capacity changed to {count}. {live.Message}");
        return Results.Ok(ApiResult.Ok(
            live.Success
                ? $"Player capacity set to {count} and applied to the running server."
                : $"Player capacity saved as {count}; it will be fully applied on the next server start."));
    }

    await log.WriteAsync("Server", $"Player capacity saved as {count}.");
    return Results.Ok(ApiResult.Ok($"Player capacity saved as {count}."));
});


app.MapPost("/api/updates/check", async (
    SteamCmdManager steam,
    CancellationToken ct) =>
{
    var result = await steam.CheckForUpdateAsync(ct);
    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
});

app.MapPost("/api/updates/apply", async (
    SteamCmdManager steam,
    ServerProcessManager server,
    CancellationToken ct) =>
{
    if ((await server.GetStatusAsync(ct)).IsRunning)
        return Results.BadRequest(ApiResult.Fail(
            "Stop the TF2 server before applying an update directly, or use Update & Restart."));

    return ToResult(await steam.ApplyUpdateAsync(false, ct));
});

app.MapPost("/api/updates/verify", async (
    SteamCmdManager steam,
    ServerProcessManager server,
    CancellationToken ct) =>
{
    if ((await server.GetStatusAsync(ct)).IsRunning)
        return Results.BadRequest(ApiResult.Fail(
            "Stop the TF2 server before verifying its files."));

    return ToResult(await steam.ApplyUpdateAsync(true, ct));
});

app.MapGet("/api/logs", (int? take, LogHub logs) =>
    Results.Ok(logs.Snapshot(take ?? 500)));

app.MapGet("/api/maps", (MapManager maps) =>
    Results.Ok(maps.ListMaps()));

app.MapPost("/api/maps/upload", async (
    HttpRequest request,
    MapManager maps,
    CancellationToken ct) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(ApiResult.Fail(
            "A multipart form upload is required."));

    var form = await request.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null)
        return Results.BadRequest(ApiResult.Fail(
            "No map file was supplied."));

    var result = await maps.UploadAsync(file, ct);
    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
});

app.MapPost("/api/maps/default/{mapName}", async (
    string mapName,
    MapManager maps,
    CancellationToken ct) =>
    ToResult(await maps.SetDefaultAsync(mapName, ct)));

app.MapPost("/api/maps/change/{mapName}", async (
    string mapName,
    MapManager maps,
    CancellationToken ct) =>
    ToResult(await maps.ChangeNowAsync(mapName, ct)));

app.MapGet("/api/content", (ContentManager content) =>
    Results.Ok(content.List()));

app.MapPost("/api/content/upload", async (
    HttpRequest request,
    bool? restart,
    ContentManager content,
    CancellationToken ct) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(ContentImportResult.Fail(
            "A multipart form upload is required."));

    var form = await request.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null)
        return Results.BadRequest(ContentImportResult.Fail(
            "No content file was supplied."));

    var result = await content.ImportAsync(
        file,
        restart == true,
        ct);

    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
});

app.MapPost("/api/content/{id}/enabled", async (
    string id,
    ContentToggleRequest request,
    ContentManager content,
    CancellationToken ct) =>
    ToResult(await content.SetEnabledAsync(
        id,
        request.Enabled,
        request.RestartIfNeeded,
        ct)));

app.MapPost("/api/content/{id}/remove", async (
    string id,
    ContentRemoveRequest request,
    ContentManager content,
    CancellationToken ct) =>
    ToResult(await content.RemoveAsync(
        id,
        request.RestartIfNeeded,
        ct)));

app.MapGet("/api/config/files", (ConfigFileManager config) =>
    Results.Ok(config.List()));

app.MapGet("/api/config/file/{name}", (
    string name,
    ConfigFileManager config) =>
{
    var model = config.Read(name);
    return model is null
        ? Results.NotFound(ApiResult.Fail(
            "Configuration file is not managed."))
        : Results.Ok(model);
});

app.MapPut("/api/config/file", async (
    ConfigSaveRequest request,
    ConfigFileManager config,
    CancellationToken ct) =>
{
    var result = await config.SaveAsync(request, ct);
    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
});

app.MapPost("/api/config/pure/{mode:int}", async (
    int mode,
    bool? restart,
    ConfigFileManager config,
    CancellationToken ct) =>
{
    var result = await config.SetPureAsync(
        mode,
        restart == true,
        ct);

    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
});

app.MapGet("/api/repository/search", async (
    string? provider,
    string? query,
    int? page,
    RepositoryManager repository,
    CancellationToken ct) =>
{
    try
    {
        return Results.Ok(await repository.SearchAsync(
            provider,
            query,
            page ?? 1,
            ct));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(ApiResult.Fail(
            $"Repository search failed: {ex.Message}"));
    }
});

app.MapGet("/api/repository/providers", (
    RepositoryManager repository) =>
    Results.Ok(repository.GetProviderHealth()));

app.MapPost("/api/repository/cache/clear", (
    RepositoryManager repository) =>
{
    var result = repository.ClearSearchCache();
    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
});

app.MapPost("/api/repository/{id}/install", async (
    string id,
    RepositoryInstallRequest request,
    RepositoryManager repository,
    CancellationToken ct) =>
{
    var result = await repository.InstallAsync(
        id,
        request.RestartIfNeeded,
        ct);

    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
});


app.MapGet("/api/store/options", (
    ContentStoreManager store) =>
    Results.Ok(store.GetOptions()));

app.MapGet("/api/store/health", (
    ContentStoreManager store) =>
    Results.Ok(store.GetHealth()));

app.MapGet("/api/store/browse", async (
    string? source,
    string? assetType,
    string? sort,
    string? query,
    string? author,
    string? category,
    string? dateRange,
    int? page,
    int? pageSize,
    ContentStoreManager store,
    CancellationToken ct) =>
{
    try
    {
        return Results.Ok(await store.BrowseAsync(
            source,
            assetType,
            sort,
            query,
            author,
            category,
            dateRange,
            page ?? 1,
            pageSize ?? 24,
            ct));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(ApiResult.Fail(
            $"Content Store browse failed: {ex.Message}"));
    }
});

app.MapPost("/api/store/cache/clear", (
    ContentStoreManager store) =>
{
    var result = store.ClearCache();
    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
});

app.MapPost("/api/store/{id}/install", async (
    string id,
    ContentStoreInstallRequest request,
    ContentStoreManager store,
    CancellationToken ct) =>
{
    var result = await store.InstallAsync(id, request, ct);
    return result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);
});

app.MapGet("/api/fastdl/status", (FastDlManager fastDl) =>
    Results.Ok(fastDl.GetStatus()));

app.MapPost("/api/fastdl/sync", async (
    FastDlManager fastDl,
    CancellationToken ct) =>
    ToResult(await fastDl.SyncAllAsync(ct)));

app.Map("/ws/logs", async (
    HttpContext context,
    LogHub logs) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode =
            StatusCodes.Status400BadRequest;
        return;
    }

    using var socket =
        await context.WebSockets.AcceptWebSocketAsync();

    foreach (var entry in logs.Snapshot(300))
    {
        if (socket.State != WebSocketState.Open)
            return;

        await SendJsonAsync(
            socket,
            logs.Serialize(entry),
            context.RequestAborted);
    }

    var subscription = logs.Subscribe();
    try
    {
        await foreach (var entry in subscription.Reader.ReadAllAsync(
                           context.RequestAborted))
        {
            if (socket.State != WebSocketState.Open)
                break;

            await SendJsonAsync(
                socket,
                logs.Serialize(entry),
                context.RequestAborted);
        }
    }
    catch (OperationCanceledException)
    {
        // The desktop client disconnected or service is stopping.
    }
    finally
    {
        logs.Unsubscribe(subscription.Id);

        if (socket.State is
            WebSocketState.Open or
            WebSocketState.CloseReceived)
        {
            try
            {
                await socket.CloseAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "Closing",
                    CancellationToken.None);
            }
            catch
            {
                // The client may already be gone.
            }
        }
    }
});

var managedServer =
    app.Services.GetRequiredService<ServerProcessManager>();

app.Lifetime.ApplicationStopping.Register(() =>
{
    managedServer.RequestShutdown();
    try
    {
        managedServer
            .StopAsync(CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }
    catch
    {
        // Windows service shutdown must continue.
    }
});

await app.RunAsync();

static IResult ToResult(ApiResult result) =>
    result.Success
        ? Results.Ok(result)
        : Results.BadRequest(result);

static async Task SendJsonAsync(
    WebSocket socket,
    string json,
    CancellationToken cancellationToken)
{
    var bytes = Encoding.UTF8.GetBytes(json);
    await socket.SendAsync(
        new ArraySegment<byte>(bytes),
        WebSocketMessageType.Text,
        true,
        cancellationToken);
}

public sealed class ConsoleCommand
{
    public string Command { get; set; } = string.Empty;
}
