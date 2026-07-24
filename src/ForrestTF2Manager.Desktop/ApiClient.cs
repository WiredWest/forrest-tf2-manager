using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Desktop;

public sealed class ApiClient : IDisposable
{
    private readonly HttpClient _http = new()
    {
        BaseAddress = new Uri("http://127.0.0.1:27420/"),
        Timeout = TimeSpan.FromMinutes(65)
    };

    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await _http.GetAsync("api/health", cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public Task<ServerStatus?> GetStatusAsync(CancellationToken ct = default) =>
        GetAsync<ServerStatus>("api/status", ct);

    public Task<ManagerSettings?> GetSettingsAsync(CancellationToken ct = default) =>
        GetAsync<ManagerSettings>("api/settings", ct);

    public Task<ServerConfigModel?> GetServerConfigAsync(CancellationToken ct = default) =>
        GetAsync<ServerConfigModel>("api/server/config", ct);

    public Task<List<MapFileModel>?> GetMapsAsync(CancellationToken ct = default) =>
        GetAsync<List<MapFileModel>>("api/maps", ct);
    public Task<List<ContentItemModel>?> GetContentAsync(CancellationToken ct = default) =>
        GetAsync<List<ContentItemModel>>("api/content", ct);
    public Task<List<ConfigFileModel>?> GetConfigFilesAsync(CancellationToken ct = default) =>
        GetAsync<List<ConfigFileModel>>("api/config/files", ct);
    public Task<ConfigFileModel?> GetConfigFileAsync(string name, CancellationToken ct = default) =>
        GetAsync<ConfigFileModel>($"api/config/file/{Uri.EscapeDataString(name)}", ct);

    public Task<List<RepositoryItemModel>?> SearchRepositoryAsync(
        string provider,
        string query,
        int page = 1,
        CancellationToken ct = default) =>
        GetAsync<List<RepositoryItemModel>>(
            $"api/repository/search?provider={Uri.EscapeDataString(provider)}&query={Uri.EscapeDataString(query)}&page={page}",
            ct);

    public Task<List<RepositoryProviderHealthModel>?> GetRepositoryProviderHealthAsync(
        CancellationToken ct = default) =>
        GetAsync<List<RepositoryProviderHealthModel>>(
            "api/repository/providers",
            ct);

    public Task<ApiResult> ClearRepositoryCacheAsync(
        CancellationToken ct = default) =>
        PostAsync(
            "api/repository/cache/clear",
            ct);


    public Task<ContentStoreOptionsModel?> GetContentStoreOptionsAsync(
        CancellationToken ct = default) =>
        GetAsync<ContentStoreOptionsModel>("api/store/options", ct);

    public Task<List<ContentStoreSourceHealthModel>?> GetContentStoreHealthAsync(
        CancellationToken ct = default) =>
        GetAsync<List<ContentStoreSourceHealthModel>>("api/store/health", ct);

    public Task<ContentStoreBrowsePageModel?> BrowseContentStoreAsync(
        string source,
        string assetType,
        string sort,
        string query,
        string author,
        string category,
        string dateRange,
        int page,
        int pageSize = 24,
        CancellationToken ct = default) =>
        GetAsync<ContentStoreBrowsePageModel>(
            "api/store/browse" +
            $"?source={Uri.EscapeDataString(source)}" +
            $"&assetType={Uri.EscapeDataString(assetType)}" +
            $"&sort={Uri.EscapeDataString(sort)}" +
            $"&query={Uri.EscapeDataString(query)}" +
            $"&author={Uri.EscapeDataString(author)}" +
            $"&category={Uri.EscapeDataString(category)}" +
            $"&dateRange={Uri.EscapeDataString(dateRange)}" +
            $"&page={page}&pageSize={pageSize}",
            ct);

    public Task<ApiResult> ClearContentStoreCacheAsync(
        CancellationToken ct = default) =>
        PostAsync("api/store/cache/clear", ct);

    public Task<ContentStoreInstallResult> InstallContentStoreItemAsync(
        string id,
        ContentStoreInstallRequest request,
        CancellationToken ct = default) =>
        SendJsonResultAsync<ContentStoreInstallResult>(
            HttpMethod.Post,
            $"api/store/{Uri.EscapeDataString(id)}/install",
            request,
            ct);

    public Task<FastDlStatusModel?> GetFastDlStatusAsync(CancellationToken ct = default) =>
        GetAsync<FastDlStatusModel>("api/fastdl/status", ct);

    public async Task<ManagerSettings?> SaveSettingsAsync(ManagerSettings settings, CancellationToken ct = default)
    {
        using var response = await _http.PutAsJsonAsync("api/settings", settings, _json, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<ManagerSettings>(_json, ct);
    }

    public async Task<ApiResult> SaveServerConfigAsync(ServerConfigModel config, CancellationToken ct = default) =>
        await SendJsonAsync(HttpMethod.Put, "api/server/config", config, ct);

    public Task<ApiResult> StartAsync(CancellationToken ct = default) => PostAsync("api/server/start", ct);
    public Task<ApiResult> StopAsync(CancellationToken ct = default) => PostAsync("api/server/stop", ct);
    public Task<ApiResult> RestartAsync(CancellationToken ct = default) => PostAsync("api/server/restart", ct);
    public Task<ApiResult> UpdateRestartAsync(CancellationToken ct = default) => PostAsync("api/server/update-restart", ct);
    public Task<ApiResult> SetMaxPlayersAsync(int count, CancellationToken ct = default) =>
        SendJsonAsync(HttpMethod.Put, $"api/server/maxplayers/{count}", new { }, ct);
    public Task<ApiResult> CheckUpdateAsync(CancellationToken ct = default) => PostAsync("api/updates/check", ct);
    public Task<ApiResult> ApplyUpdateAsync(CancellationToken ct = default) => PostAsync("api/updates/apply", ct);
    public Task<ApiResult> VerifyAsync(CancellationToken ct = default) => PostAsync("api/updates/verify", ct);
    public Task<ApiResult> SetDefaultMapAsync(string map, CancellationToken ct = default) => PostAsync($"api/maps/default/{Uri.EscapeDataString(map)}", ct);
    public Task<ApiResult> ChangeMapAsync(string map, CancellationToken ct = default) => PostAsync($"api/maps/change/{Uri.EscapeDataString(map)}", ct);

    public async Task<ApiResult> SendConsoleCommandAsync(string command, CancellationToken ct = default) =>
        await SendJsonAsync(HttpMethod.Post, "api/server/command", new { command }, ct);
    public Task<ApiResult> CommitSettingsAsync(ManagerSettings settings, bool restartIfNeeded, CancellationToken ct = default) =>
        SendJsonAsync(HttpMethod.Put, "api/settings/commit", new SettingsCommitRequest
        {
            Settings = settings,
            RestartIfNeeded = restartIfNeeded
        }, ct);
    public Task<ApiResult> SetContentEnabledAsync(string id, bool enabled, bool restartIfNeeded, CancellationToken ct = default) =>
        SendJsonAsync(HttpMethod.Post, $"api/content/{Uri.EscapeDataString(id)}/enabled", new ContentToggleRequest
        {
            Enabled = enabled,
            RestartIfNeeded = restartIfNeeded
        }, ct);
    public Task<ApiResult> RemoveContentAsync(string id, bool restartIfNeeded, CancellationToken ct = default) =>
        SendJsonAsync(HttpMethod.Post, $"api/content/{Uri.EscapeDataString(id)}/remove", new ContentRemoveRequest
        {
            RestartIfNeeded = restartIfNeeded
        }, ct);
    public Task<ApiResult> SaveConfigFileAsync(ConfigFileModel model, bool applyLive, bool restartIfNeeded, CancellationToken ct = default) =>
        SendJsonAsync(HttpMethod.Put, "api/config/file", new ConfigSaveRequest
        {
            Name = model.Name,
            Content = model.Content,
            ApplyLive = applyLive,
            RestartIfNeeded = restartIfNeeded
        }, ct);
    public Task<ApiResult> SetPureAsync(int mode, bool restartIfNeeded, CancellationToken ct = default) =>
        PostAsync($"api/config/pure/{mode}?restart={restartIfNeeded.ToString().ToLowerInvariant()}", ct);

    public Task<ApiResult> InstallRepositoryItemAsync(
        string id,
        bool restartIfNeeded,
        CancellationToken ct = default) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"api/repository/{Uri.EscapeDataString(id)}/install",
            new RepositoryInstallRequest { RestartIfNeeded = restartIfNeeded },
            ct);

    public Task<ApiResult> SyncFastDlAsync(CancellationToken ct = default) =>
        PostAsync("api/fastdl/sync", ct);

    public async Task<ContentImportResult> UploadContentAsync(string filePath, bool restartIfNeeded, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(filePath);
        using var content = new MultipartFormDataContent();
        using var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        content.Add(fileContent, "file", Path.GetFileName(filePath));
        using var response = await _http.PostAsync(
            $"api/content/upload?restart={restartIfNeeded.ToString().ToLowerInvariant()}", content, ct);
        return await ReadResultAsync<ContentImportResult>(response, ct);
    }
    public async Task<ApiResult> UploadMapAsync(string filePath, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(filePath);
        using var content = new MultipartFormDataContent();
        using var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        content.Add(fileContent, "file", Path.GetFileName(filePath));
        using var response = await _http.PostAsync("api/maps/upload", content, ct);
        return await ReadApiResultAsync(response, ct);
    }

    public async Task StreamLogsAsync(Func<LogEntry, Task> onEntry, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var socket = new ClientWebSocket();
            try
            {
                await socket.ConnectAsync(new Uri("ws://127.0.0.1:27420/ws/logs"), cancellationToken);
                var buffer = new byte[64 * 1024];
                while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        message.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close) break;
                    var entry = JsonSerializer.Deserialize<LogEntry>(message.ToArray(), _json);
                    if (entry is not null) await onEntry(entry);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                await Task.Delay(2000, cancellationToken);
            }
        }
    }

    private async Task<T?> GetAsync<T>(string path, CancellationToken ct)
    {
        using var response = await _http.GetAsync(path, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(_json, ct);
    }

    private async Task<ApiResult> PostAsync(string path, CancellationToken ct)
    {
        using var response = await _http.PostAsync(path, null, ct);
        return await ReadApiResultAsync(response, ct);
    }

    private async Task<ApiResult> SendJsonAsync<T>(HttpMethod method, string path, T body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(body, options: _json)
        };
        using var response = await _http.SendAsync(request, ct);
        return await ReadApiResultAsync(response, ct);
    }


    private async Task<T> SendJsonResultAsync<T>(HttpMethod method, string path, object body, CancellationToken ct)
        where T : ApiResult, new()
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(body, options: _json)
        };
        using var response = await _http.SendAsync(request, ct);
        return await ReadResultAsync<T>(response, ct);
    }

    private async Task<T> ReadResultAsync<T>(HttpResponseMessage response, CancellationToken ct)
        where T : ApiResult, new()
    {
        try
        {
            var result = await response.Content.ReadFromJsonAsync<T>(_json, ct);
            if (result is not null)
                return result;
        }
        catch
        {
            // Fall through to a structured generic failure below.
        }

        return new T
        {
            Success = response.IsSuccessStatusCode,
            Message = response.IsSuccessStatusCode
                ? "Operation completed."
                : $"Request failed: {(int)response.StatusCode} {response.ReasonPhrase}"
        };
    }

    private async Task<ApiResult> ReadApiResultAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var result = await response.Content.ReadFromJsonAsync<ApiResult>(_json, ct);
            if (result is not null) return result;
        }
        catch
        {
            // Fall through to generic status text.
        }
        return response.IsSuccessStatusCode
            ? ApiResult.Ok("Operation completed.")
            : ApiResult.Fail($"Request failed: {(int)response.StatusCode} {response.ReasonPhrase}");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var message = await response.Content.ReadAsStringAsync(ct);
        throw new HttpRequestException(string.IsNullOrWhiteSpace(message)
            ? $"Request failed: {(int)response.StatusCode} {response.ReasonPhrase}"
            : message);
    }

    public void Dispose() => _http.Dispose();
}
