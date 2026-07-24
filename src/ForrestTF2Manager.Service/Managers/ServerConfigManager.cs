using System.Text;
using System.Text.RegularExpressions;
using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Service.Managers;

public sealed partial class ServerConfigManager
{
    private readonly SettingsStore _settings;
    private readonly LogHub _log;

    public ServerConfigManager(SettingsStore settings, LogHub log)
    {
        _settings = settings;
        _log = log;
    }

    private string ConfigPath => Path.Combine(_settings.Current.ServerPath, "tf", "cfg", "server.cfg");

    public ServerConfigModel Read()
    {
        var model = new ServerConfigModel();
        try
        {
            if (!File.Exists(ConfigPath)) return model;
            foreach (var line in File.ReadLines(ConfigPath))
            {
                var match = HostnameRegex().Match(line);
                if (match.Success)
                {
                    model.Hostname = match.Groups[1].Value.Replace("\\\"", "\"");
                    break;
                }
            }
        }
        catch
        {
            // Keep defaults. Errors are reported during save where the user can act on them.
        }
        return model;
    }

    public async Task<ApiResult> SaveAsync(ServerConfigModel model, CancellationToken cancellationToken = default)
    {
        var hostname = (model.Hostname ?? string.Empty).Trim();
        if (hostname.Length is < 1 or > 120)
            return ApiResult.Fail("Server name must be between 1 and 120 characters.");

        try
        {
            var directory = Path.GetDirectoryName(ConfigPath)!;
            Directory.CreateDirectory(directory);
            var lines = File.Exists(ConfigPath)
                ? (await File.ReadAllLinesAsync(ConfigPath, cancellationToken)).ToList()
                : new List<string>();

            var replacement = $"hostname \"{EscapeConfigValue(hostname)}\"";
            var replaced = false;
            for (var i = 0; i < lines.Count; i++)
            {
                if (!HostnameRegex().IsMatch(lines[i])) continue;
                lines[i] = replacement;
                replaced = true;
                break;
            }
            if (!replaced)
            {
                if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1])) lines.Add(string.Empty);
                lines.Add(replacement);
            }

            if (File.Exists(ConfigPath))
            {
                var backupDir = Path.Combine(_settings.DataDirectory, "Backups");
                Directory.CreateDirectory(backupDir);
                File.Copy(ConfigPath, Path.Combine(backupDir, $"server.cfg.{DateTime.Now:yyyyMMdd-HHmmss}.bak"), true);
            }

            await File.WriteAllLinesAsync(ConfigPath, lines, new UTF8Encoding(false), cancellationToken);
            await _log.WriteAsync("Config", $"Server name changed to '{hostname}'.");
            return ApiResult.Ok("Server name saved. It will also be sent to a running manager-owned server.");
        }
        catch (Exception ex)
        {
            await _log.WriteAsync("Config", ex.Message, "Error");
            return ApiResult.Fail($"Could not update server.cfg: {ex.Message}");
        }
    }

    private static string EscapeConfigValue(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    [GeneratedRegex("^\\s*hostname\\s+\"((?:\\\\.|[^\"])*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex HostnameRegex();
}
