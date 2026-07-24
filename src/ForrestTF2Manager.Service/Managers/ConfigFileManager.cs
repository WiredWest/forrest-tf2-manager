using System.Text;
using System.Text.RegularExpressions;
using ForrestTF2Manager.Shared;
namespace ForrestTF2Manager.Service.Managers;
public sealed class ConfigFileManager
{
    private readonly SettingsStore _settings;
    private readonly LogHub _log;
    private readonly ServerProcessManager _server;
    private static readonly Dictionary<string, (string Display, bool Restart)> Allowed =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["server.cfg"] = ("Server Configuration", false),
            ["mapcycle.txt"] = ("Map Rotation", false),
            ["pure_server_whitelist.txt"] = ("PURE Whitelist", true)
        };
    public ConfigFileManager(SettingsStore settings, LogHub log, ServerProcessManager server)
    {
        _settings = settings;
        _log = log;
        _server = server;
    }
    private string CfgRoot => Path.Combine(_settings.Current.ServerPath, "tf", "cfg");
    public IReadOnlyList<ConfigFileModel> List() => Allowed
        .Select(x => new ConfigFileModel
        {
            Name = x.Key,
            DisplayName = x.Value.Display,
            RequiresRestart = x.Value.Restart,
            Exists = File.Exists(PathFor(x.Key))
        })
        .ToArray();
    public ConfigFileModel? Read(string name)
    {
        if (!Allowed.TryGetValue(Path.GetFileName(name), out var definition)) return null;
        name = Path.GetFileName(name);
        var path = PathFor(name);
        return new ConfigFileModel
        {
            Name = name,
            DisplayName = definition.Display,
            RequiresRestart = definition.Restart,
            Exists = File.Exists(path),
            Content = File.Exists(path) ? File.ReadAllText(path) : string.Empty
        };
    }
    public async Task<CommitResult> SaveAsync(ConfigSaveRequest request, CancellationToken cancellationToken = default)
    {
        var name = Path.GetFileName(request.Name ?? string.Empty);
        if (!Allowed.TryGetValue(name, out var definition))
            return CommitResult.Fail("That configuration file is not managed by Forrest TF2 Manager.");
        try
        {
            Directory.CreateDirectory(CfgRoot);
            var path = PathFor(name);
            Backup(path, name);
            await File.WriteAllTextAsync(path, request.Content ?? string.Empty, new UTF8Encoding(false), cancellationToken);
            await _log.WriteAsync("Config", $"Saved {name}.");
            var status = await _server.GetStatusAsync(cancellationToken);
            var appliedLive = false;
            var restarted = false;
            if (status.IsManagerOwnedProcess && request.ApplyLive && !definition.Restart)
            {
                if (name.Equals("server.cfg", StringComparison.OrdinalIgnoreCase))
                {
                    var result = await _server.SendCommandAsync("exec server.cfg", cancellationToken);
                    appliedLive = result.Success;
                }
                else if (name.Equals("mapcycle.txt", StringComparison.OrdinalIgnoreCase))
                {
                    appliedLive = true;
                }
            }
            if (definition.Restart && request.RestartIfNeeded && status.IsRunning)
            {
                var restart = await _server.RestartAsync(false, cancellationToken);
                restarted = restart.Success;
                if (!restart.Success)
                    return CommitResult.Fail($"The file was saved, but the server restart failed: {restart.Message}");
            }
            return CommitResult.Ok(
                restarted ? $"Saved {name} and restarted the server." :
                appliedLive ? $"Saved and applied {name}." :
                $"Saved {name}." + (definition.Restart ? " A server restart is required." : string.Empty),
                definition.Restart,
                restarted,
                appliedLive);
        }
        catch (Exception ex)
        {
            await _log.WriteAsync("Config", ex.Message, "Error");
            return CommitResult.Fail($"Could not save {name}: {ex.Message}");
        }
    }
    public async Task<CommitResult> SetPureAsync(int mode, bool restartIfNeeded, CancellationToken cancellationToken = default)
    {
        if (mode is < 0 or > 2) return CommitResult.Fail("PURE mode must be 0, 1, or 2.");
        Directory.CreateDirectory(CfgRoot);
        var path = PathFor("server.cfg");
        var lines = File.Exists(path) ? (await File.ReadAllLinesAsync(path, cancellationToken)).ToList() : [];
        var regex = new Regex(@"^\s*sv_pure\s+", RegexOptions.IgnoreCase);
        var replacement = $"sv_pure {mode}";
        var index = lines.FindIndex(x => regex.IsMatch(x));
        if (index >= 0) lines[index] = replacement;
        else lines.Add(replacement);
        Backup(path, "server.cfg");
        await File.WriteAllLinesAsync(path, lines, new UTF8Encoding(false), cancellationToken);
        await _log.WriteAsync("Config", $"PURE mode changed to {mode}.");
        var status = await _server.GetStatusAsync(cancellationToken);
        var appliedLive = false;
        var restarted = false;
        if (status.IsManagerOwnedProcess)
        {
            var live = await _server.SendCommandAsync(replacement, cancellationToken);
            appliedLive = live.Success;
        }
        if (status.IsRunning && restartIfNeeded)
        {
            var restart = await _server.RestartAsync(false, cancellationToken);
            restarted = restart.Success;
            if (!restart.Success)
                return CommitResult.Fail($"PURE mode was saved, but the server restart failed: {restart.Message}");
        }
        return CommitResult.Ok(
            restarted ? $"PURE mode {mode} was saved and the server restarted." :
            $"PURE mode {mode} was saved." + (appliedLive ? " The live command was also sent." : string.Empty),
            true,
            restarted,
            appliedLive);
    }
    private string PathFor(string name) => Path.Combine(CfgRoot, Path.GetFileName(name));
    private void Backup(string path, string name)
    {
        if (!File.Exists(path)) return;
        var directory = Path.Combine(_settings.DataDirectory, "Backups", "Config");
        Directory.CreateDirectory(directory);
        File.Copy(path, Path.Combine(directory, $"{name}.{DateTime.Now:yyyyMMdd-HHmmss}.bak"), true);
    }
}