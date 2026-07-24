using System.Net;
using System.Text.Json;
using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Service.Managers;

public sealed class SettingsStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        };

    public string DataDirectory { get; }
    public string SettingsPath { get; }
    public ManagerSettings Current { get; private set; }

    public SettingsStore()
    {
        DataDirectory = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.CommonApplicationData),
            "Forrest TF2 Manager");

        SettingsPath = Path.Combine(
            DataDirectory,
            "settings.json");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(
            Path.Combine(DataDirectory, "Logs"));
        Directory.CreateDirectory(
            Path.Combine(DataDirectory, "Uploads", "Staging"));
        Directory.CreateDirectory(
            Path.Combine(DataDirectory, "Backups"));
        Directory.CreateDirectory(
            Path.Combine(DataDirectory, "Repository", "Downloads"));
        Directory.CreateDirectory(
            Path.Combine(DataDirectory, "FastDL"));

        Current = LoadFromDisk();
    }

    private ManagerSettings LoadFromDisk()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                var defaults = new ManagerSettings();
                Normalize(defaults);
                File.WriteAllText(
                    SettingsPath,
                    JsonSerializer.Serialize(
                        defaults,
                        _jsonOptions));
                return defaults;
            }

            var settings =
                JsonSerializer.Deserialize<ManagerSettings>(
                    File.ReadAllText(SettingsPath),
                    _jsonOptions) ??
                new ManagerSettings();

            Normalize(settings);
            File.WriteAllText(
                SettingsPath,
                JsonSerializer.Serialize(
                    settings,
                    _jsonOptions));

            return settings;
        }
        catch
        {
            var defaults = new ManagerSettings();
            Normalize(defaults);
            return defaults;
        }
    }

    public async Task<ManagerSettings> SaveAsync(
        ManagerSettings settings,
        CancellationToken cancellationToken = default)
    {
        Normalize(settings);
        await _gate.WaitAsync(cancellationToken);

        try
        {
            var tempPath = SettingsPath + ".tmp";
            var json = JsonSerializer.Serialize(
                settings,
                _jsonOptions);

            await File.WriteAllTextAsync(
                tempPath,
                json,
                cancellationToken);

            File.Move(
                tempPath,
                SettingsPath,
                true);

            Current = settings;
            return Current;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void Normalize(
        ManagerSettings settings)
    {
        settings.ServerPath = settings.ServerPath
            .Trim()
            .TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);

        settings.SteamCmdPath =
            settings.SteamCmdPath.Trim();

        settings.ServerExecutable =
            string.IsNullOrWhiteSpace(
                settings.ServerExecutable)
                ? "srcds.exe"
                : Path.GetFileName(
                    settings.ServerExecutable.Trim());

        settings.DefaultMap =
            SanitizeMapName(settings.DefaultMap);

        settings.MaxPlayers =
            Math.Clamp(settings.MaxPlayers, 1, 64);
        settings.Port =
            Math.Clamp(settings.Port, 1, 65535);
        settings.CrashRestartDelaySeconds =
            Math.Clamp(
                settings.CrashRestartDelaySeconds,
                1,
                600);
        settings.RestartIntervalHours =
            Math.Clamp(
                settings.RestartIntervalHours,
                0.25,
                720);
        settings.UpdateCheckIntervalMinutes =
            Math.Clamp(
                settings.UpdateCheckIntervalMinutes,
                15,
                1440);
        settings.GracefulStopTimeoutSeconds =
            Math.Clamp(
                settings.GracefulStopTimeoutSeconds,
                5,
                300);
        settings.MapUploadLimitMb =
            Math.Clamp(
                settings.MapUploadLimitMb,
                16,
                2048);

        settings.BindAddress =
            NormalizeAddress(settings.BindAddress);

        settings.FastDlRootPath =
            settings.FastDlRootPath.Trim()
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);

        settings.FastDlBaseUrl =
            settings.FastDlBaseUrl.Trim().TrimEnd('/');
    }

    private static string NormalizeAddress(
        string? value)
    {
        var candidate = (value ?? string.Empty).Trim();

        if (candidate.Length == 0)
            return string.Empty;

        return IPAddress.TryParse(
                   candidate,
                   out var address) &&
               address.AddressFamily ==
                   System.Net.Sockets.AddressFamily.InterNetwork
            ? address.ToString()
            : string.Empty;
    }

    public static string SanitizeMapName(
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "ctf_2fort";

        var fileName =
            Path.GetFileNameWithoutExtension(
                value.Trim());

        var allowed = fileName
            .Where(ch =>
                char.IsLetterOrDigit(ch) ||
                ch is '_' or '-')
            .ToArray();

        return allowed.Length == 0
            ? "ctf_2fort"
            : new string(allowed);
    }
}
