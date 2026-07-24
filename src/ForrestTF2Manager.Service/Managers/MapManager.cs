using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Service.Managers;

public sealed class MapManager
{
    private readonly SettingsStore _settings;
    private readonly LogHub _log;
    private readonly ServerProcessManager _server;

    public MapManager(SettingsStore settings, LogHub log, ServerProcessManager server)
    {
        _settings = settings;
        _log = log;
        _server = server;
    }

    private string MapsDirectory => Path.Combine(_settings.Current.ServerPath, "tf", "maps");

    public IReadOnlyList<MapFileModel> ListMaps()
    {
        try
        {
            Directory.CreateDirectory(MapsDirectory);
            return Directory.EnumerateFiles(MapsDirectory, "*.bsp", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .Select(file => new MapFileModel
                {
                    Name = Path.GetFileNameWithoutExtension(file.Name),
                    FileName = file.Name,
                    SizeBytes = file.Length,
                    ModifiedAt = file.LastWriteTime,
                    IsDefault = string.Equals(
                        Path.GetFileNameWithoutExtension(file.Name),
                        _settings.Current.DefaultMap,
                        StringComparison.OrdinalIgnoreCase)
                })
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    public async Task<ApiResult> UploadAsync(IFormFile file, CancellationToken cancellationToken = default)
    {
        if (file.Length <= 0) return ApiResult.Fail("The selected map file is empty.");
        if (!string.Equals(Path.GetExtension(file.FileName), ".bsp", StringComparison.OrdinalIgnoreCase))
            return ApiResult.Fail("Only TF2 .bsp map files are accepted in this version.");

        var maxBytes = (long)_settings.Current.MapUploadLimitMb * 1024 * 1024;
        if (file.Length > maxBytes)
            return ApiResult.Fail($"The map exceeds the {_settings.Current.MapUploadLimitMb} MB upload limit.");

        var safeName = Path.GetFileName(file.FileName);
        if (!string.Equals(safeName, file.FileName, StringComparison.Ordinal))
            return ApiResult.Fail("The uploaded filename contains an invalid path.");

        var mapName = SettingsStore.SanitizeMapName(Path.GetFileNameWithoutExtension(safeName));
        safeName = mapName + ".bsp";

        var stagingDirectory = Path.Combine(_settings.DataDirectory, "Uploads", "Staging");
        Directory.CreateDirectory(stagingDirectory);
        Directory.CreateDirectory(MapsDirectory);
        var stagingPath = Path.Combine(stagingDirectory, $"{Guid.NewGuid():N}-{safeName}");
        var destinationPath = Path.Combine(MapsDirectory, safeName);

        try
        {
            await using (var stream = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
            {
                await file.CopyToAsync(stream, cancellationToken);
            }

            if (new FileInfo(stagingPath).Length != file.Length)
                return ApiResult.Fail("The uploaded map did not pass its size verification.");

            await using (var validationStream = new FileStream(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16, true))
            {
                var signature = new byte[4];
                if (await validationStream.ReadAsync(signature, cancellationToken) != 4 ||
                    signature[0] != (byte)'V' || signature[1] != (byte)'B' ||
                    signature[2] != (byte)'S' || signature[3] != (byte)'P')
                {
                    return ApiResult.Fail("The uploaded file does not have a valid Source BSP signature.");
                }
            }

            if (File.Exists(destinationPath))
            {
                var backupDirectory = Path.Combine(_settings.DataDirectory, "Backups", "Maps");
                Directory.CreateDirectory(backupDirectory);
                var backupPath = Path.Combine(backupDirectory, $"{mapName}.{DateTime.Now:yyyyMMdd-HHmmss}.bsp");
                File.Copy(destinationPath, backupPath, true);
            }

            File.Move(stagingPath, destinationPath, true);
            await _log.WriteAsync("Maps", $"Installed map '{mapName}' ({file.Length:N0} bytes).");
            return ApiResult.Ok($"Map '{mapName}' was installed successfully.");
        }
        catch (Exception ex)
        {
            await _log.WriteAsync("Maps", $"Map upload failed: {ex.Message}", "Error");
            return ApiResult.Fail($"Map upload failed: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(stagingPath)) File.Delete(stagingPath); } catch { }
        }
    }

    public async Task<ApiResult> SetDefaultAsync(string mapName, CancellationToken cancellationToken = default)
    {
        mapName = SettingsStore.SanitizeMapName(mapName);
        var path = Path.Combine(MapsDirectory, mapName + ".bsp");
        if (!File.Exists(path)) return ApiResult.Fail($"Map '{mapName}' was not found in the server maps folder.");

        var settings = _settings.Current;
        settings.DefaultMap = mapName;
        await _settings.SaveAsync(settings, cancellationToken);
        await _log.WriteAsync("Maps", $"Default startup map changed to '{mapName}'.");
        return ApiResult.Ok($"'{mapName}' will be used the next time the server starts.");
    }

    public Task<ApiResult> ChangeNowAsync(string mapName, CancellationToken cancellationToken = default)
    {
        mapName = SettingsStore.SanitizeMapName(mapName);
        var path = Path.Combine(MapsDirectory, mapName + ".bsp");
        if (!File.Exists(path)) return Task.FromResult(ApiResult.Fail($"Map '{mapName}' was not found."));
        return _server.SendCommandAsync($"changelevel {mapName}", cancellationToken);
    }
}
