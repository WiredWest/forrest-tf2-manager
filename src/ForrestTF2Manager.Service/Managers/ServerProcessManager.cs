using System.Diagnostics;
using System.Globalization;
using System.Net;
using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Service.Managers;

public sealed class ServerProcessManager
{
    private readonly SettingsStore _settings;
    private readonly LogHub _log;
    private readonly SourceQueryClient _query;
    private readonly SteamCmdManager _steamCmd;
    private readonly ServerConfigManager _config;
    private readonly RconClient _rcon;
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    private Process? _process;
    private DateTimeOffset? _startedAt;
    private ServerRunState _state = ServerRunState.Stopped;
    private bool _expectedExit;
    private volatile bool _shutdownRequested;
    private string _lastMessage = "Manager initialized.";
    private int _consecutiveEarlyCrashes;

    public ServerProcessManager(
        SettingsStore settings,
        LogHub log,
        SourceQueryClient query,
        SteamCmdManager steamCmd,
        ServerConfigManager config,
        RconClient rcon)
    {
        _settings = settings;
        _log = log;
        _query = query;
        _steamCmd = steamCmd;
        _config = config;
        _rcon = rcon;
    }

    public bool IsManagerOwnedRunning =>
        _process is { HasExited: false };

    public void RequestShutdown() =>
        _shutdownRequested = true;

    public async Task<ApiResult> StartAsync(
        CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            if (_process is not null && !_process.HasExited)
            {
                return ApiResult.Fail(
                    "The TF2 server is already running under Forrest TF2 Manager.");
            }

            if (IsAnyMatchingServerRunning(out var existing))
            {
                return ApiResult.Fail(
                    $"A TF2 server process is already running outside the manager " +
                    $"(PID {existing?.Id}). Stop it before starting another copy.");
            }

            var settings = _settings.Current;
            var executablePath = Path.Combine(
                settings.ServerPath,
                settings.ServerExecutable);

            if (!File.Exists(executablePath))
            {
                _state = ServerRunState.Error;
                _lastMessage =
                    $"Server executable not found: {executablePath}";
                await _log.WriteAsync(
                    "Server",
                    _lastMessage,
                    "Error");
                return ApiResult.Fail(_lastMessage);
            }

            await _rcon.EnsurePasswordAsync(cancellationToken);
            PrepareConsoleLog(settings.ServerPath);

            _state = ServerRunState.Starting;
            _expectedExit = false;

            var arguments = BuildLaunchArguments(settings);
            await _log.WriteAsync(
                "Server",
                $"Starting {settings.ServerExecutable} {arguments}");

            var process = NativeProcessLauncher.StartWithNewConsole(
                executablePath,
                arguments,
                settings.ServerPath);

            process.EnableRaisingEvents = true;
            process.Exited += (_, _) =>
                _ = HandleProcessExitAsync(process);

            _process = process;
            _startedAt = DateTimeOffset.Now;
            _state = ServerRunState.Running;
            _lastMessage =
                $"Server started with PID {process.Id}.";

            await _log.WriteAsync("Server", _lastMessage);
            return ApiResult.Ok(_lastMessage);
        }
        catch (Exception ex)
        {
            _state = ServerRunState.Error;
            _lastMessage =
                $"Could not start the server: {ex.Message}";
            await _log.WriteAsync(
                "Server",
                _lastMessage,
                "Error");
            return ApiResult.Fail(_lastMessage);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<ApiResult> StopAsync(
        CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            _expectedExit = true;
            _state = ServerRunState.Stopping;

            Process? running = null;
            if (_process is { HasExited: false } owned)
            {
                running = owned;
            }
            else if (IsAnyMatchingServerRunning(out var external))
            {
                running = external;
            }

            if (running is null)
            {
                _process = null;
                _startedAt = null;
                _state = ServerRunState.Stopped;
                _lastMessage = "Server is already stopped.";
                return ApiResult.Ok(_lastMessage);
            }

            await _log.WriteAsync(
                "Server",
                "Sending a graceful quit command through RCON...");

            var quit = await _rcon.SendCommandAsync(
                "quit",
                cancellationToken);

            if (!quit.Success)
            {
                await _log.WriteAsync(
                    "Server",
                    $"Graceful quit command failed: {quit.Message}",
                    "Warning");
            }

            if (!await WaitForExitAsync(
                    running,
                    TimeSpan.FromSeconds(
                        _settings.Current.GracefulStopTimeoutSeconds),
                    cancellationToken))
            {
                await _log.WriteAsync(
                    "Server",
                    "Graceful stop timed out; forcing the server process to close.",
                    "Warning");

                try
                {
                    running.Kill(true);
                }
                catch (Exception ex)
                {
                    _state = ServerRunState.Error;
                    return ApiResult.Fail(
                        $"Could not terminate the server: {ex.Message}");
                }

                await running.WaitForExitAsync(cancellationToken);
            }

            _process = null;
            _startedAt = null;
            _state = ServerRunState.Stopped;
            _lastMessage = "Server stopped.";
            await _log.WriteAsync("Server", _lastMessage);
            return ApiResult.Ok(_lastMessage);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<ApiResult> RestartAsync(
        bool updateFirst = false,
        CancellationToken cancellationToken = default)
    {
        _state = updateFirst
            ? ServerRunState.Updating
            : ServerRunState.Restarting;

        var stop = await StopAsync(cancellationToken);
        if (!stop.Success &&
            !stop.Message.Contains(
                "already stopped",
                StringComparison.OrdinalIgnoreCase))
        {
            return stop;
        }

        if (updateFirst)
        {
            var update = await _steamCmd.ApplyUpdateAsync(
                false,
                cancellationToken);

            if (!update.Success)
            {
                _state = ServerRunState.UpdateFailed;
                await _log.WriteAsync(
                    "Server",
                    "Update failed. Attempting to restart the existing installation.",
                    "Warning");

                var fallbackStart =
                    await StartAsync(cancellationToken);

                return ApiResult.Fail(
                    $"{update.Message} Restart result: {fallbackStart.Message}");
            }
        }

        return await StartAsync(cancellationToken);
    }

    public async Task<ApiResult> SendCommandAsync(
        string command,
        CancellationToken cancellationToken = default)
    {
        if (!IsAnyMatchingServerRunning(out _))
            return ApiResult.Fail("The TF2 server is not running.");

        return await _rcon.SendCommandAsync(
            command,
            cancellationToken);
    }

    public async Task<ServerStatus> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        var status = new ServerStatus
        {
            State = _state,
            StartedAt = _startedAt,
            Uptime = _startedAt.HasValue
                ? DateTimeOffset.Now - _startedAt.Value
                : null,
            InstalledBuild = _steamCmd.ReadInstalledBuild(),
            RemoteBuild = _steamCmd.RemoteBuild,
            UpdateAvailable = _steamCmd.UpdateAvailable,
            LastUpdateCheck = _steamCmd.LastCheck,
            LastMessage = _lastMessage
        };

        Process? running = null;

        if (_process is { HasExited: false } owned)
        {
            running = owned;
            status.IsManagerOwnedProcess = true;
            status.State = _state is
                ServerRunState.Starting or
                ServerRunState.Stopping or
                ServerRunState.Restarting or
                ServerRunState.Updating
                    ? _state
                    : ServerRunState.Running;
        }
        else if (IsAnyMatchingServerRunning(out var external) &&
                 external is not null)
        {
            running = external;
            status.IsManagerOwnedProcess = false;
            status.State = ServerRunState.RunningExternal;
            status.StartedAt = SafeGetStartTime(external);
            status.Uptime = status.StartedAt.HasValue
                ? DateTimeOffset.Now - status.StartedAt.Value
                : null;
        }
        else if (_state is not
                     ServerRunState.Updating and not
                     ServerRunState.UpdateFailed and not
                     ServerRunState.Error and not
                     ServerRunState.Crashed)
        {
            status.State = ServerRunState.Stopped;
        }

        if (running is not null)
        {
            status.IsRunning = true;
            status.ProcessId = running.Id;

            try
            {
                status.WorkingSetBytes = running.WorkingSet64;
            }
            catch
            {
                // Process statistics are optional.
            }
        }

        if (status.StartedAt.HasValue &&
            _settings.Current.ScheduledRestartEnabled)
        {
            status.NextScheduledRestart =
                status.StartedAt.Value.AddHours(
                    _settings.Current.RestartIntervalHours);
        }

        var config = _config.Read();
        status.ServerName = config.Hostname;

        if (status.IsRunning)
        {
            var info = await _query.QueryAsync(
                _settings.Current.Port,
                cancellationToken);

            status.QueryResponding = info is not null;
            status.QueryMessage = _query.LastDiagnostic;

            if (info is not null)
            {
                status.ServerName =
                    string.IsNullOrWhiteSpace(info.Name)
                        ? status.ServerName
                        : info.Name;
                status.CurrentMap = info.Map;
                status.CurrentPlayers = info.Players;
                status.MaxPlayers = info.MaxPlayers;
                status.QueryEndpoint = info.Endpoint;

                status.Players = (await _query.QueryPlayersAsync(
                    _settings.Current.Port,
                    info.Endpoint,
                    cancellationToken)).ToList();
                status.PlayerQueryMessage = _query.LastPlayerDiagnostic;
            }
        }
        else
        {
            status.QueryResponding = false;
            status.QueryMessage = "The server is not running.";
            status.PlayerQueryMessage = "The server is not running.";
            status.Players = [];
        }

        status.MaxPlayers ??= _settings.Current.MaxPlayers;
        status.CurrentMap =
            string.IsNullOrWhiteSpace(status.CurrentMap)
                ? _settings.Current.DefaultMap
                : status.CurrentMap;

        return status;
    }

    private async Task HandleProcessExitAsync(
        Process exitedProcess)
    {
        var exitCode = -1;
        try
        {
            exitCode = exitedProcess.ExitCode;
        }
        catch
        {
            // Exit code is diagnostic only.
        }

        var startedAt = _startedAt;
        var wasExpected = _expectedExit;

        if (ReferenceEquals(_process, exitedProcess))
            _process = null;

        _startedAt = null;
        exitedProcess.Dispose();

        if (wasExpected)
        {
            _state = ServerRunState.Stopped;
            return;
        }

        var uptime = startedAt.HasValue
            ? DateTimeOffset.Now - startedAt.Value
            : TimeSpan.Zero;

        _consecutiveEarlyCrashes =
            uptime < TimeSpan.FromMinutes(5)
                ? _consecutiveEarlyCrashes + 1
                : 0;

        _state = ServerRunState.Crashed;
        _lastMessage =
            $"TF2 server exited unexpectedly with code {exitCode}.";

        await _log.WriteAsync(
            "Server",
            _lastMessage,
            "Error");

        if (!_settings.Current.CrashRestartEnabled ||
            _shutdownRequested)
        {
            return;
        }

        var baseDelay =
            _settings.Current.CrashRestartDelaySeconds;
        var multiplier = Math.Pow(
            2,
            Math.Min(_consecutiveEarlyCrashes, 5));
        var seconds = Math.Min(
            300,
            Math.Max(baseDelay, baseDelay * multiplier));
        var delay = TimeSpan.FromSeconds(seconds);

        await _log.WriteAsync(
            "Server",
            $"Crash recovery will restart the server in " +
            $"{delay.TotalSeconds:0} seconds.",
            "Warning");

        await Task.Delay(delay);
        if (!_shutdownRequested)
            await StartAsync();
    }

    private bool IsAnyMatchingServerRunning(
        out Process? matching)
    {
        matching = null;
        var settings = _settings.Current;
        var serverRoot = Path.GetFullPath(settings.ServerPath)
            .TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar;

        foreach (var processName in new[] { "srcds", "srcds_win64" })
        {
            foreach (var candidate in Process.GetProcessesByName(processName))
            {
                try
                {
                    var actualPath = candidate.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(actualPath))
                        continue;

                    var fullPath = Path.GetFullPath(actualPath);
                    if (fullPath.StartsWith(
                            serverRoot,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        matching = candidate;
                        return true;
                    }
                }
                catch
                {
                    // Do not assume an unreadable process belongs to this server.
                }
            }
        }

        return false;
    }

    private static string BuildLaunchArguments(
        ManagerSettings settings)
    {
        var parts = new List<string>
        {
            "-console",
            "-condebug",
            "-game tf"
        };

        if (IPAddress.TryParse(
                settings.BindAddress,
                out var bindAddress) &&
            bindAddress.AddressFamily ==
                System.Net.Sockets.AddressFamily.InterNetwork)
        {
            parts.Add($"-ip {bindAddress}");
            parts.Add("-strictportbind");
        }

        parts.Add(
            $"-port {settings.Port.ToString(CultureInfo.InvariantCulture)}");
        parts.Add(
            $"+map {QuoteArg(SettingsStore.SanitizeMapName(settings.DefaultMap))}");
        parts.Add(
            $"+maxplayers {settings.MaxPlayers.ToString(CultureInfo.InvariantCulture)}");

        if (!string.IsNullOrWhiteSpace(
                settings.AdditionalArguments))
        {
            parts.Add(settings.AdditionalArguments.Trim());
        }

        return string.Join(' ', parts);
    }

    private static void PrepareConsoleLog(
        string serverPath)
    {
        try
        {
            var logPath = Path.Combine(
                serverPath,
                "tf",
                "console.log");

            if (File.Exists(logPath))
                File.WriteAllText(logPath, string.Empty);
        }
        catch
        {
            // -condebug will create or append the file even if cleanup failed.
        }
    }

    private static string QuoteArg(string value)
    {
        if (!value.Any(char.IsWhiteSpace))
            return value;

        var escaped = value.Replace("\"", "\\\"");
        return "\"" + escaped + "\"";
    }

    private static DateTimeOffset? SafeGetStartTime(
        Process process)
    {
        try
        {
            return process.StartTime;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> WaitForExitAsync(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var linked =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        linked.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(linked.Token);
            return true;
        }
        catch (OperationCanceledException)
            when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
