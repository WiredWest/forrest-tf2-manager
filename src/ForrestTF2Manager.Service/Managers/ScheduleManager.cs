using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Service.Managers;

public sealed class ScheduleManager : BackgroundService
{
    private readonly SettingsStore _settings;
    private readonly ServerProcessManager _server;
    private readonly SteamCmdManager _steamCmd;
    private readonly LogHub _log;
    private DateTimeOffset _nextUpdateCheck = DateTimeOffset.MinValue;
    private bool _autoStartHandled;
    private bool _operationInProgress;

    public ScheduleManager(SettingsStore settings, ServerProcessManager server, SteamCmdManager steamCmd, LogHub log)
    {
        _settings = settings;
        _server = server;
        _steamCmd = steamCmd;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _log.WriteAsync("Manager", "Forrest TF2 Manager scheduling engine started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                await _log.WriteAsync("Scheduler", ex.Message, "Error");
            }

            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        if (_operationInProgress) return;
        var settings = _settings.Current;
        var status = await _server.GetStatusAsync(cancellationToken);

        if (!_autoStartHandled)
        {
            _autoStartHandled = true;
            if (settings.AutoStartServer && !status.IsRunning)
            {
                _operationInProgress = true;
                try { await _server.StartAsync(cancellationToken); }
                finally { _operationInProgress = false; }
                return;
            }
        }

        if (settings.ScheduledRestartEnabled && status.IsRunning && status.StartedAt.HasValue)
        {
            var due = status.StartedAt.Value.AddHours(settings.RestartIntervalHours);
            if (DateTimeOffset.Now >= due)
            {
                _operationInProgress = true;
                try
                {
                    await _log.WriteAsync("Scheduler", "The scheduled restart interval has elapsed.");
                    await _server.RestartAsync(settings.UpdateBeforeScheduledRestart, cancellationToken);
                }
                finally { _operationInProgress = false; }
                return;
            }
        }

        if (!settings.AutoUpdateEnabled || DateTimeOffset.Now < _nextUpdateCheck) return;
        _nextUpdateCheck = DateTimeOffset.Now.AddMinutes(settings.UpdateCheckIntervalMinutes);

        _operationInProgress = true;
        try
        {
            var check = await _steamCmd.CheckForUpdateAsync(cancellationToken);
            if (!check.Success || check.UpdateAvailable != true || !settings.AutoApplyUpdates) return;

            status = await _server.GetStatusAsync(cancellationToken);
            if (settings.UpdateOnlyWhenEmpty && status.IsRunning)
            {
                if (!status.CurrentPlayers.HasValue)
                {
                    await _log.WriteAsync("Scheduler", "Update is pending because the manager could not confirm that the server is empty.", "Warning");
                    _nextUpdateCheck = DateTimeOffset.Now.AddMinutes(5);
                    return;
                }

                if (status.CurrentPlayers.Value > 0)
                {
                    await _log.WriteAsync("Scheduler", $"Update is pending while {status.CurrentPlayers} player(s) are connected.", "Warning");
                    _nextUpdateCheck = DateTimeOffset.Now.AddMinutes(5);
                    return;
                }
            }

            await _log.WriteAsync("Scheduler", "Applying the detected TF2 update automatically.");
            if (status.IsRunning)
                await _server.RestartAsync(true, cancellationToken);
            else
                await _steamCmd.ApplyUpdateAsync(false, cancellationToken);
        }
        finally
        {
            _operationInProgress = false;
        }
    }
}
