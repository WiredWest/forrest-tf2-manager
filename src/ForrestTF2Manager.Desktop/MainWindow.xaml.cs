using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ForrestTF2Manager.Shared;
using Microsoft.Win32;

namespace ForrestTF2Manager.Desktop;

public partial class MainWindow : Window
{
    private readonly ApiClient _api = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly DispatcherTimer _statusTimer;
    private ManagerSettings? _settings;
    private ServerStatus? _status;
    private bool _operationRunning;
    private bool _restartAfterSettingsSave;
    private List<MapRow> _mapRows = [];
    private ConfigFileModel? _currentConfig;
    private int _repositoryPage = 1;
    private List<RepositoryRow> _repositoryRows = [];
    private int _storePage = 1;
    private bool _storeOptionsLoaded;
    private bool _storeFilterUpdateInProgress;
    private ContentStoreBrowsePageModel? _storeBrowsePage;
    private List<StoreRow> _storeRows = [];
    private bool _dashboardControlUpdateInProgress;
    private bool _playerLimitCommitInProgress;
    private CancellationTokenSource? _storeBrowseCts;

    public MainWindow()
    {
        InitializeComponent();
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _statusTimer.Tick += async (_, _) => await RefreshStatusAsync();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        SetFooter("Connecting to the Forrest TF2 Manager service...");
        if (!await _api.IsAvailableAsync(_shutdown.Token))
        {
            SetConnection(false);
            MessageBox.Show(
                "The Forrest TF2 Manager service is not running.\n\nInstall and start the service, then reopen this program.",
                "Manager Service Not Available",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        SetConnection(true);
        await LoadSettingsAsync();
        await LoadServerConfigAsync();
        await RefreshMapsAsync();
        await LoadContentAsync();
        await LoadConfigFilesAsync();
        await LoadStoreOptionsAsync();
        await BrowseStoreAsync();
        await RefreshFastDlStatusAsync();
        await RefreshStatusAsync();
        _statusTimer.Start();
        _ = Task.Run(() => _api.StreamLogsAsync(AppendLogAsync, _shutdown.Token));
        SetFooter("Ready");
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _statusTimer.Stop();
        _storeBrowseCts?.Cancel();
        _storeBrowseCts?.Dispose();
        _shutdown.Cancel();
        _api.Dispose();
    }

    private async Task RefreshStatusAsync()
    {
        if (_operationRunning || _shutdown.IsCancellationRequested) return;
        try
        {
            var status = await _api.GetStatusAsync(_shutdown.Token);
            if (status is null) return;
            _status = status;
            SetConnection(true);
            RenderStatus(status);
        }
        catch
        {
            SetConnection(false);
        }
    }

    private void RenderStatus(ServerStatus status)
    {
        _dashboardControlUpdateInProgress = true;
        try
        {
            HeaderStatusText.Text = FriendlyState(status.State);
            DashboardStateText.Text = FriendlyState(status.State);
            ServerNameText.Text = status.ServerName;
            CurrentMapText.Text = string.IsNullOrWhiteSpace(status.CurrentMap) ? "—" : status.CurrentMap;

            var currentPlayers = status.CurrentPlayers.GetValueOrDefault();
            var maxPlayers = status.MaxPlayers.GetValueOrDefault(_settings?.MaxPlayers ?? 24);
            PlayersText.Text = status.CurrentPlayers.HasValue
                ? $"{currentPlayers} / {maxPlayers} online"
                : status.IsRunning ? "Query unavailable" : $"0 / {maxPlayers} online";
            PlayersText.ToolTip = string.IsNullOrWhiteSpace(status.QueryMessage) ? null : status.QueryMessage;

            ServerStateToggle.IsChecked = status.IsRunning;
            ServerStateToggle.IsEnabled = !_operationRunning && status.State is not
                ServerRunState.Starting and not ServerRunState.Stopping and not
                ServerRunState.Restarting and not ServerRunState.Updating;
            DashboardMapCombo.IsEnabled = status.IsRunning && !_operationRunning;

            if (!DashboardMaxPlayersCombo.IsKeyboardFocusWithin)
                DashboardMaxPlayersCombo.Text = maxPlayers.ToString(CultureInfo.InvariantCulture);

            if (!string.IsNullOrWhiteSpace(status.CurrentMap) && _mapRows.Count > 0)
            {
                var activeMap = _mapRows.FirstOrDefault(x => string.Equals(
                    x.Name,
                    status.CurrentMap,
                    StringComparison.OrdinalIgnoreCase));
                if (activeMap is not null && DashboardMapCombo.SelectedItem != activeMap)
                    DashboardMapCombo.SelectedItem = activeMap;
            }

            UptimeText.Text = status.Uptime.HasValue ? FormatDuration(status.Uptime.Value) : "—";
            UptimeIndicatorDot.Fill = new SolidColorBrush(status.IsRunning
                ? Color.FromRgb(79, 190, 105)
                : Color.FromRgb(211, 80, 80));
            UptimeRunStateText.Text = status.IsRunning ? "RUNNING" : "NOT RUNNING";
            UptimeRunStateText.Foreground = new SolidColorBrush(status.IsRunning
                ? Color.FromRgb(108, 211, 129)
                : Color.FromRgb(225, 100, 100));

            var playerRows = status.Players
                .OrderByDescending(x => x.ConnectedSeconds)
                .Select(x => new PlayerRow(x))
                .ToList();
            ConnectedPlayersList.ItemsSource = playerRows;
            DashboardConnectedCountText.Text = $"{currentPlayers} online";
            DashboardPlayerSummaryText.Text = currentPlayers == 1
                ? "1 player currently connected"
                : $"{currentPlayers} players currently connected";
            ConnectedPlayersList.ToolTip = string.IsNullOrWhiteSpace(status.PlayerQueryMessage)
                ? null
                : status.PlayerQueryMessage;

            ProcessText.Text = status.ProcessId.HasValue
                ? $"PID {status.ProcessId} ({(status.IsManagerOwnedProcess ? "managed" : "external")})"
                : "Not running";
            MemoryText.Text = status.WorkingSetBytes.HasValue ? FormatBytes(status.WorkingSetBytes.Value) : "—";
            BuildText.Text = status.InstalledBuild;
            InstalledBuildText.Text = status.InstalledBuild;
            RemoteBuildText.Text = status.RemoteBuild;
            LastCheckText.Text = status.LastUpdateCheck?.ToLocalTime().ToString("g") ?? "Never";
            LastMessageText.Text = string.IsNullOrWhiteSpace(status.LastMessage) ? "Ready" : status.LastMessage;
            NextRestartText.Text = status.NextScheduledRestart?.ToLocalTime().ToString("g") ?? "Disabled or not running";

            UpdateStatusText.Text = status.UpdateAvailable switch
            {
                true => "Update available",
                false => "Up to date",
                _ => "Not checked"
            };

            var (dotColor, stateColor) = status.State switch
            {
                ServerRunState.Running => (Color.FromRgb(79, 190, 105), Color.FromRgb(108, 211, 129)),
                ServerRunState.RunningExternal => (Color.FromRgb(224, 174, 70), Color.FromRgb(238, 194, 94)),
                ServerRunState.Starting or ServerRunState.Restarting or ServerRunState.Updating => (Color.FromRgb(75, 148, 220), Color.FromRgb(96, 169, 239)),
                ServerRunState.Crashed or ServerRunState.Error or ServerRunState.UpdateFailed => (Color.FromRgb(211, 80, 80), Color.FromRgb(225, 100, 100)),
                _ => (Color.FromRgb(138, 151, 144), Color.FromRgb(185, 194, 189))
            };
            StatusDot.Fill = new SolidColorBrush(dotColor);
            DashboardStateText.Foreground = new SolidColorBrush(stateColor);

            StartButton.IsEnabled = !status.IsRunning;
            StopButton.IsEnabled = status.IsRunning;
            RestartButton.IsEnabled = status.IsRunning;
            UpdateRestartButton.IsEnabled = true;
        }
        finally
        {
            _dashboardControlUpdateInProgress = false;
        }
    }

    private async Task LoadSettingsAsync()
    {
        try
        {
            _settings = await _api.GetSettingsAsync(_shutdown.Token);
            if (_settings is null) return;
            ServerPathBox.Text = _settings.ServerPath;
            SteamCmdPathBox.Text = _settings.SteamCmdPath;
            ExecutableBox.Text = _settings.ServerExecutable;
            DefaultMapBox.Text = _settings.DefaultMap;
            MaxPlayersBox.Text = _settings.MaxPlayers.ToString(CultureInfo.InvariantCulture);
            DashboardMaxPlayersCombo.ItemsSource = new[] { 8, 12, 16, 18, 20, 24, 28, 30, 32, 40, 48, 64 };
            DashboardMaxPlayersCombo.Text = _settings.MaxPlayers.ToString(CultureInfo.InvariantCulture);
            PortBox.Text = _settings.Port.ToString(CultureInfo.InvariantCulture);
            BindAddressBox.Text = _settings.BindAddress;
            AdditionalArgsBox.Text = _settings.AdditionalArguments;
            FastDlRootBox.Text = _settings.FastDlRootPath;
            FastDlUrlBox.Text = _settings.FastDlBaseUrl;
            AutoSyncFastDlCheckBox.IsChecked = _settings.AutoSyncFastDl;
            AutoStartCheckBox.IsChecked = _settings.AutoStartServer;
            CrashRestartCheckBox.IsChecked = _settings.CrashRestartEnabled;
            CrashDelayBox.Text = _settings.CrashRestartDelaySeconds.ToString(CultureInfo.InvariantCulture);
            ScheduledRestartCheckBox.IsChecked = _settings.ScheduledRestartEnabled;
            RestartHoursBox.Text = _settings.RestartIntervalHours.ToString(CultureInfo.InvariantCulture);
            UpdateBeforeRestartCheckBox.IsChecked = _settings.UpdateBeforeScheduledRestart;
            AutoUpdateCheckBox.IsChecked = _settings.AutoUpdateEnabled;
            UpdateMinutesBox.Text = _settings.UpdateCheckIntervalMinutes.ToString(CultureInfo.InvariantCulture);
            AutoApplyCheckBox.IsChecked = _settings.AutoApplyUpdates;
            OnlyWhenEmptyCheckBox.IsChecked = _settings.UpdateOnlyWhenEmpty;
        }
        catch (Exception ex)
        {
            SetFooter($"Could not load settings: {ex.Message}");
        }
    }

    private async Task LoadServerConfigAsync()
    {
        try
        {
            var config = await _api.GetServerConfigAsync(_shutdown.Token);
            if (config is not null) ServerNameBox.Text = config.Hostname;
        }
        catch (Exception ex)
        {
            SetFooter($"Could not read server.cfg: {ex.Message}");
        }
    }

    private async Task RefreshMapsAsync()
    {
        try
        {
            var maps = await _api.GetMapsAsync(_shutdown.Token) ?? [];
            _mapRows = maps.Select(x => new MapRow(x)).ToList();
            MapsList.ItemsSource = _mapRows;
            DashboardMapCombo.ItemsSource = _mapRows;
            if (_status is not null && !string.IsNullOrWhiteSpace(_status.CurrentMap))
                DashboardMapCombo.SelectedItem = _mapRows.FirstOrDefault(x => string.Equals(x.Name, _status.CurrentMap, StringComparison.OrdinalIgnoreCase));
            else if (_mapRows.Count > 0 && DashboardMapCombo.SelectedItem is null)
                DashboardMapCombo.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            SetFooter($"Could not read maps: {ex.Message}");
        }
    }
    private async Task LoadContentAsync()
    {
        try
        {
            var content = await _api.GetContentAsync(_shutdown.Token) ?? [];
            ContentList.ItemsSource = content.Select(x => new ContentRow(x)).ToList();
        }
        catch (Exception ex)
        {
            SetFooter($"Could not read managed content: {ex.Message}");
        }
    }
    private async Task LoadConfigFilesAsync()
    {
        try
        {
            var files = await _api.GetConfigFilesAsync(_shutdown.Token) ?? [];
            ConfigFilesList.ItemsSource = files;
            if (ConfigFilesList.SelectedItem is null && files.Count > 0)
                ConfigFilesList.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            SetFooter($"Could not read configuration files: {ex.Message}");
        }
    }

    private async Task RunActionAsync(string runningMessage, Func<CancellationToken, Task<ApiResult>> operation, bool refreshMaps = false)
    {
        if (_operationRunning) return;
        _operationRunning = true;
        SetFooter(runningMessage);
        try
        {
            var result = await operation(_shutdown.Token);
            SetFooter(result.Message);
            if (!result.Success)
                MessageBox.Show(result.Message, "Forrest TF2 Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
            if (refreshMaps) await RefreshMapsAsync();
            _operationRunning = false;
            await RefreshStatusAsync();
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetConnection(false);
            SetFooter(ex.Message);
            MessageBox.Show(ex.Message, "Forrest TF2 Manager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _operationRunning = false;
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e) =>
        await RunActionAsync("Starting the TF2 server...", _api.StartAsync);

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Stop the TF2 server now?", "Confirm Stop", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunActionAsync("Stopping the TF2 server...", _api.StopAsync);
    }

    private async void ServerStateToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_dashboardControlUpdateInProgress || _operationRunning)
            return;

        var shouldRun = ServerStateToggle.IsChecked == true;
        if (shouldRun == (_status?.IsRunning == true))
            return;

        await RunActionAsync(
            shouldRun ? "Starting the TF2 server..." : "Stopping the TF2 server...",
            shouldRun ? _api.StartAsync : _api.StopAsync);
    }

    private async void DashboardMapCombo_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_dashboardControlUpdateInProgress ||
            _operationRunning ||
            !IsLoaded ||
            _status?.IsRunning != true ||
            DashboardMapCombo.SelectedItem is not MapRow row ||
            string.Equals(row.Name, _status.CurrentMap, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await RunActionAsync(
            $"Loading {row.Name} now...",
            ct => _api.ChangeMapAsync(row.Name, ct));
    }

    private async void DashboardMaxPlayersCombo_LostKeyboardFocus(
        object sender,
        KeyboardFocusChangedEventArgs e) =>
        await CommitDashboardMaxPlayersAsync();

    private async void DashboardMaxPlayersCombo_DropDownClosed(
        object sender,
        EventArgs e) =>
        await CommitDashboardMaxPlayersAsync();

    private async Task CommitDashboardMaxPlayersAsync()
    {
        if (_dashboardControlUpdateInProgress ||
            _playerLimitCommitInProgress ||
            _operationRunning ||
            _settings is null)
        {
            return;
        }

        var valueText = DashboardMaxPlayersCombo.Text.Trim();
        if (!int.TryParse(valueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxPlayers) ||
            maxPlayers is < 1 or > 64)
        {
            DashboardMaxPlayersCombo.Text = _settings.MaxPlayers.ToString(CultureInfo.InvariantCulture);
            SetFooter("Player capacity must be a number from 1 to 64.");
            return;
        }

        if (_settings.MaxPlayers == maxPlayers)
            return;

        _playerLimitCommitInProgress = true;
        try
        {
            _settings.MaxPlayers = maxPlayers;
            MaxPlayersBox.Text = maxPlayers.ToString(CultureInfo.InvariantCulture);
            await RunActionAsync(
                $"Setting player capacity to {maxPlayers}...",
                ct => _api.SetMaxPlayersAsync(maxPlayers, ct));
            _settings = await _api.GetSettingsAsync(_shutdown.Token) ?? _settings;
        }
        finally
        {
            _playerLimitCommitInProgress = false;
        }
    }

    private async void RestartButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Restart the TF2 server now? Connected players will be disconnected.", "Confirm Restart", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunActionAsync("Restarting the TF2 server...", _api.RestartAsync);
    }

    private async void UpdateRestartButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Stop the server, apply the current SteamCMD update, and start it again?", "Update and Restart", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunActionAsync("Updating and restarting the TF2 server...", _api.UpdateRestartAsync);
    }

    private async void SaveServerNameButton_Click(object sender, RoutedEventArgs e)
    {
        var name = ServerNameBox.Text.Trim();
        await RunActionAsync("Saving the server name...", ct => _api.SaveServerConfigAsync(new ServerConfigModel { Hostname = name }, ct));
    }

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e) =>
        await RunActionAsync("Checking SteamCMD for a TF2 update...", _api.CheckUpdateAsync);

    private async void ApplyUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_status?.IsRunning == true)
        {
            MessageBox.Show("The server is running. Use Update & Restart on the Dashboard so the server is stopped safely first.", "Server Is Running", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await RunActionAsync("Applying the TF2 server update...", _api.ApplyUpdateAsync);
    }

    private async void VerifyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_status?.IsRunning == true)
        {
            MessageBox.Show("Stop the server before verifying its files.", "Server Is Running", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show("Verify all TF2 server files? This can take substantially longer than a normal update.", "Verify Server Files", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunActionAsync("Verifying TF2 server files...", _api.VerifyAsync);
    }

    private async void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settings is null) _settings = new ManagerSettings();
        if (!int.TryParse(MaxPlayersBox.Text, out var maxPlayers) || maxPlayers is < 1 or > 64 ||
            !int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535 ||
            !int.TryParse(CrashDelayBox.Text, out var crashDelay) || crashDelay is < 1 or > 600 ||
            !double.TryParse(RestartHoursBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var restartHours) || restartHours < 0.25 ||
            !int.TryParse(UpdateMinutesBox.Text, out var updateMinutes) || updateMinutes < 5)
        {
            _restartAfterSettingsSave = false;
            MessageBox.Show("One or more numeric settings are invalid. Check player count, port, crash delay, restart hours, and update interval.", "Invalid Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settings.ServerPath = ServerPathBox.Text.Trim();
        _settings.SteamCmdPath = SteamCmdPathBox.Text.Trim();
        _settings.ServerExecutable = ExecutableBox.Text.Trim();
        _settings.DefaultMap = DefaultMapBox.Text.Trim();
        _settings.MaxPlayers = maxPlayers;
        _settings.Port = port;
        _settings.BindAddress = BindAddressBox.Text.Trim();
        _settings.AdditionalArguments = AdditionalArgsBox.Text.Trim();
        _settings.FastDlRootPath = FastDlRootBox.Text.Trim();
        _settings.FastDlBaseUrl = FastDlUrlBox.Text.Trim();
        _settings.AutoSyncFastDl = AutoSyncFastDlCheckBox.IsChecked == true;
        _settings.AutoStartServer = AutoStartCheckBox.IsChecked == true;
        _settings.CrashRestartEnabled = CrashRestartCheckBox.IsChecked == true;
        _settings.CrashRestartDelaySeconds = crashDelay;
        _settings.ScheduledRestartEnabled = ScheduledRestartCheckBox.IsChecked == true;
        _settings.RestartIntervalHours = restartHours;
        _settings.UpdateBeforeScheduledRestart = UpdateBeforeRestartCheckBox.IsChecked == true;
        _settings.AutoUpdateEnabled = AutoUpdateCheckBox.IsChecked == true;
        _settings.UpdateCheckIntervalMinutes = updateMinutes;
        _settings.AutoApplyUpdates = AutoApplyCheckBox.IsChecked == true;
        _settings.UpdateOnlyWhenEmpty = OnlyWhenEmptyCheckBox.IsChecked == true;

        if (_operationRunning) return;
        _operationRunning = true;
        SetFooter("Saving manager settings...");
        try
        {
            var restartRequested = _restartAfterSettingsSave;
            _restartAfterSettingsSave = false;
            var result = await _api.CommitSettingsAsync(_settings, restartRequested, _shutdown.Token);
            SetFooter(result.Message);
            if (!result.Success)
                MessageBox.Show(result.Message, "Could Not Save Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            _settings = await _api.GetSettingsAsync(_shutdown.Token) ?? _settings;
            await RefreshMapsAsync();
            await RefreshFastDlStatusAsync();
            _operationRunning = false;
            await RefreshStatusAsync();
        }
        catch (Exception ex)
        {
            _restartAfterSettingsSave = false;
            SetFooter(ex.Message);
            MessageBox.Show(ex.Message, "Could Not Save Settings", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _operationRunning = false;
        }
    }

    private async void RefreshMapsButton_Click(object sender, RoutedEventArgs e) => await RefreshMapsAsync();

    private async void UploadMapButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select a Team Fortress 2 BSP map",
            Filter = "TF2 BSP maps (*.bsp)|*.bsp",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        await RunActionAsync($"Uploading {Path.GetFileName(dialog.FileName)}...", ct => _api.UploadMapAsync(dialog.FileName, ct), true);
    }

    private async void SetDefaultMapButton_Click(object sender, RoutedEventArgs e)
    {
        if (MapsList.SelectedItem is not MapRow row)
        {
            MessageBox.Show("Select a map first.", "No Map Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await RunActionAsync("Changing the default startup map...", ct => _api.SetDefaultMapAsync(row.Name, ct), true);
        DefaultMapBox.Text = row.Name;
    }

    private async void ChangeMapButton_Click(object sender, RoutedEventArgs e)
    {
        if (MapsList.SelectedItem is not MapRow row)
        {
            MessageBox.Show("Select a map first.", "No Map Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show($"Change the running server to '{row.Name}' now?", "Change Map", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunActionAsync("Changing the live map...", ct => _api.ChangeMapAsync(row.Name, ct));
    }

    private async void SaveAndRestartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_status?.IsRunning == true &&
            MessageBox.Show("Save the settings and restart the TF2 server now? Connected players will be disconnected.",
                "Save and Restart", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        _restartAfterSettingsSave = true;
        SaveSettingsButton_Click(sender, e);
    }
    private async void DashboardChangeMapButton_Click(object sender, RoutedEventArgs e)
    {
        if (DashboardMapCombo.SelectedItem is not MapRow row)
        {
            MessageBox.Show("Select a map first.", "No Map Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_status?.IsRunning != true)
        {
            MessageBox.Show("Start the TF2 server before changing the live map.", "Server Not Running", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show($"Load '{row.Name}' on the running server now?", "Load Map", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await RunActionAsync("Changing the live map...", ct => _api.ChangeMapAsync(row.Name, ct));
    }
    private async void DashboardSetStartupMapButton_Click(object sender, RoutedEventArgs e)
    {
        if (DashboardMapCombo.SelectedItem is not MapRow row)
        {
            MessageBox.Show("Select a map first.", "No Map Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await RunActionAsync("Changing the startup map...", ct => _api.SetDefaultMapAsync(row.Name, ct), true);
        DefaultMapBox.Text = row.Name;
    }
    private async void ImportContentButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import a TF2 map, plugin, framework, extension, or package",
            Filter = "Supported TF2 packages|*.bsp;*.nav;*.res;*.txt;*.vpk;*.smx;*.sp;*.zip;*.7z;*.rar;*.tar;*.tgz;*.gz|Archives|*.zip;*.7z;*.rar;*.tar;*.tgz;*.gz|Maps|*.bsp;*.nav;*.res|SourceMod plugins|*.smx;*.sp|All files|*.*",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) != true || _operationRunning) return;

        _operationRunning = true;
        try
        {
            foreach (var file in dialog.FileNames)
            {
                SetFooter($"Inspecting and installing {Path.GetFileName(file)}...");
                var result = await _api.UploadContentAsync(
                    file,
                    RestartAfterContentCheckBox.IsChecked == true,
                    _shutdown.Token);

                SetFooter(result.Message);
                ShowInstallationReport(result, Path.GetFileName(file));
                if (!result.Success)
                    break;
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetFooter(ex.Message);
            MessageBox.Show(ex.Message, "Content Installation Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _operationRunning = false;
            await LoadContentAsync();
            await RefreshMapsAsync();
            await RefreshFastDlStatusAsync();
            await RefreshStatusAsync();
        }
    }
    private async void EnableContentButton_Click(object sender, RoutedEventArgs e) =>
        await ChangeContentEnabledAsync(true);
    private async void DisableContentButton_Click(object sender, RoutedEventArgs e) =>
        await ChangeContentEnabledAsync(false);
    private async Task ChangeContentEnabledAsync(bool enabled)
    {
        if (ContentList.SelectedItem is not ContentRow row)
        {
            MessageBox.Show("Select a managed content item first.", "No Content Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await RunActionAsync(enabled ? "Enabling content..." : "Disabling content...",
            ct => _api.SetContentEnabledAsync(row.Id, enabled, RestartAfterContentCheckBox.IsChecked == true, ct));
        await LoadContentAsync();
    }
    private async void RemoveContentButton_Click(object sender, RoutedEventArgs e)
    {
        if (ContentList.SelectedItem is not ContentRow row)
        {
            MessageBox.Show("Select a managed content item first.", "No Content Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show($"Remove '{row.Name}' from the TF2 server? Its managed files will be moved into Forrest backup storage.",
            "Remove Managed Content", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        await RunActionAsync("Removing managed content...",
            ct => _api.RemoveContentAsync(row.Id, RestartAfterContentCheckBox.IsChecked == true, ct));
        await LoadContentAsync();
        await RefreshMapsAsync();
    }
    private async void RefreshContentButton_Click(object sender, RoutedEventArgs e) => await LoadContentAsync();
    private async void ConfigFilesList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ConfigFilesList.SelectedItem is not ConfigFileModel selected) return;
        try
        {
            _currentConfig = await _api.GetConfigFileAsync(selected.Name, _shutdown.Token);
            ConfigEditor.Text = _currentConfig?.Content ?? string.Empty;
            SetFooter(_currentConfig is null ? "Could not load the selected configuration file." : $"Loaded {_currentConfig.DisplayName}.");
        }
        catch (Exception ex)
        {
            SetFooter($"Could not load configuration: {ex.Message}");
        }
    }
    private async void ReloadConfigButton_Click(object sender, RoutedEventArgs e)
    {
        if (ConfigFilesList.SelectedItem is not ConfigFileModel selected) return;
        _currentConfig = await _api.GetConfigFileAsync(selected.Name, _shutdown.Token);
        ConfigEditor.Text = _currentConfig?.Content ?? string.Empty;
    }
    private async void SaveConfigButton_Click(object sender, RoutedEventArgs e) => await SaveCurrentConfigAsync(false);
    private async void SaveConfigRestartButton_Click(object sender, RoutedEventArgs e) => await SaveCurrentConfigAsync(true);
    private async Task SaveCurrentConfigAsync(bool restart)
    {
        if (_currentConfig is null)
        {
            MessageBox.Show("Select a configuration file first.", "No File Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (restart && _status?.IsRunning == true &&
            MessageBox.Show("Save this configuration and restart the server now?", "Save and Restart", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        _currentConfig.Content = ConfigEditor.Text;
        await RunActionAsync(restart ? "Saving configuration and restarting..." : "Saving configuration...",
            ct => _api.SaveConfigFileAsync(_currentConfig, applyLive: !restart, restartIfNeeded: restart, ct: ct));
        await LoadConfigFilesAsync();
    }
    private async void CommitPureButton_Click(object sender, RoutedEventArgs e) => await CommitPureAsync(false);
    private async void CommitPureRestartButton_Click(object sender, RoutedEventArgs e) => await CommitPureAsync(true);
    private async Task CommitPureAsync(bool restart)
    {
        var mode = Math.Clamp(PureModeCombo.SelectedIndex, 0, 2);
        if (restart && _status?.IsRunning == true &&
            MessageBox.Show($"Set sv_pure {mode} and restart the server now?", "Commit PURE", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await RunActionAsync(restart ? "Saving PURE mode and restarting..." : "Saving PURE mode...",
            ct => _api.SetPureAsync(mode, restart, ct));
        if (ConfigFilesList.SelectedItem is ConfigFileModel selected &&
            selected.Name.Equals("server.cfg", StringComparison.OrdinalIgnoreCase))
            ReloadConfigButton_Click(this, new RoutedEventArgs());
    }

    private async Task LoadStoreOptionsAsync()
    {
        try
        {
            var options = await _api.GetContentStoreOptionsAsync(
                _shutdown.Token);

            if (options is null)
            {
                StoreStatusText.Text = "Content Store options were not returned by the service.";
                return;
            }

            StoreSourceCombo.ItemsSource = options.Sources;
            StoreTypeCombo.ItemsSource = options.AssetTypes;
            StoreSortCombo.ItemsSource = options.Sorts;
            StoreDateCombo.ItemsSource = options.DateRanges;

            _storeFilterUpdateInProgress = true;
            StoreSourceCombo.SelectedIndex = options.Sources.FindIndex(x =>
                string.Equals(x, "Featured & Curated", StringComparison.OrdinalIgnoreCase));
            if (StoreSourceCombo.SelectedIndex < 0)
                StoreSourceCombo.SelectedIndex = StoreSourceCombo.Items.Count > 1 ? 1 : 0;
            StoreTypeCombo.SelectedIndex = 0;
            StoreSortCombo.SelectedIndex = 0;
            StoreDateCombo.SelectedIndex = 0;
            StoreServerCompatibleOnlyCheckBox.IsChecked = true;
            StoreInstallableOnlyCheckBox.IsChecked = false;
            _storeFilterUpdateInProgress = false;
            _storeOptionsLoaded = true;

            StoreStatusText.Text = options.Notes;
            UpdateStoreFilterUi();
            await RefreshStoreHealthAsync();
        }
        catch (Exception ex)
        {
            StoreStatusText.Text =
                $"Could not load Content Store options: {ex.Message}";
        }
    }

    private string SelectedStoreSource() =>
        SelectedComboText(StoreSourceCombo, "Featured & Curated");

    private string SelectedStoreType() =>
        SelectedComboText(StoreTypeCombo, "All Content");

    private string SelectedStoreSort() =>
        SelectedComboText(StoreSortCombo, "Recently Updated");

    private string SelectedStoreDateRange() =>
        SelectedComboText(StoreDateCombo, "Any Date");

    private void UpdateStoreFilterUi()
    {
        var source = SelectedStoreSource();
        StoreSourceBadgeText.Text = source.ToUpperInvariant();
        StorePageText.Text = $"Page {_storePage}";
        StorePreviousButton.IsEnabled = _storePage > 1;
        StoreNextButton.IsEnabled =
            _storeBrowsePage?.HasNext == true;

        StoreQueryBox.ToolTip = source switch
        {
            "GameBanana" =>
                "Leave blank to browse recent TF2 content, or enter a map/mod name.",
            "GitHub" =>
                "Leave blank to browse TF2 and SourceMod projects, search by keyword, or paste owner/repository.",
            "Steam Workshop" =>
                "Paste a Workshop item/collection URL or published-file ID.",
            "Direct URL" =>
                "Paste a complete HTTPS URL to ZIP, BSP, VPK, SMX, NAV, RES, or TXT content.",
            "Featured & Curated" =>
                "Optional text filter for the built-in curated catalog.",
            _ =>
                "Search maps, plugins, extensions, frameworks, and other TF2 server content."
        };
    }

    private async Task BrowseStoreAsync(bool resetPage = false)
    {
        if (!_storeOptionsLoaded)
            return;

        if (resetPage)
            _storePage = 1;

        _storeBrowseCts?.Cancel();
        _storeBrowseCts?.Dispose();
        var browseCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _storeBrowseCts = browseCts;

        UpdateStoreFilterUi();
        StoreStatusText.Text = $"Browsing {SelectedStoreSource()}...";
        StoreResultCountText.Text = "Loading...";
        StoreLoadingBar.Visibility = Visibility.Visible;
        StoreInstallButton.IsEnabled = false;
        StorePrimaryInstallButton.IsEnabled = false;

        try
        {
            var page = await _api.BrowseContentStoreAsync(
                SelectedStoreSource(),
                SelectedStoreType(),
                SelectedStoreSort(),
                StoreQueryBox.Text.Trim(),
                StoreAuthorBox.Text.Trim(),
                StoreCategoryBox.Text.Trim(),
                SelectedStoreDateRange(),
                _storePage,
                30,
                browseCts.Token);

            if (browseCts.IsCancellationRequested)
                return;

            if (page is null)
                throw new InvalidOperationException("The service returned no browse response.");

            _storeBrowsePage = page;
            _storeRows = page.Items
                .Select(item => new StoreRow(item))
                .ToList();

            ApplyStoreClientFilters(selectFirst: true);
            StoreStatusText.Text = page.Message +
                (page.FromCache ? " [cached]" : string.Empty);
            StorePageText.Text = $"Page {page.Page}";
            StorePreviousButton.IsEnabled = page.HasPrevious;
            StoreNextButton.IsEnabled = page.HasNext;
            await RefreshStoreHealthAsync();
            SetFooter($"Content Store loaded {_storeRows.Count} result(s).");
        }
        catch (OperationCanceledException) when (browseCts.IsCancellationRequested)
        {
            // A newer filter or search replaced this request.
        }
        catch (Exception ex)
        {
            if (browseCts.IsCancellationRequested)
                return;

            _storeBrowsePage = null;
            _storeRows = [];
            StoreList.ItemsSource = null;
            StoreResultCountText.Text = "0 results";
            StoreStatusText.Text = $"Content Store browse failed: {ex.Message}";
            ClearStoreDetails();
            StorePreviousButton.IsEnabled = _storePage > 1;
            StoreNextButton.IsEnabled = false;
            await RefreshStoreHealthAsync();
            SetFooter($"Content Store browse failed: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_storeBrowseCts, browseCts))
            {
                StoreLoadingBar.Visibility = Visibility.Collapsed;
                _storeBrowseCts = null;
                browseCts.Dispose();
            }
        }
    }

    private void ApplyStoreClientFilters(bool selectFirst)
    {
        var compatibleOnly =
            StoreServerCompatibleOnlyCheckBox?.IsChecked == true;
        var installableOnly =
            StoreInstallableOnlyCheckBox?.IsChecked == true;

        var filtered = _storeRows
            .Where(row => !compatibleOnly || row.ServerCompatible)
            .Where(row => !installableOnly || row.Installable)
            .ToList();

        StoreList.ItemsSource = filtered;
        StoreResultCountText.Text =
            $"{filtered.Count} result{(filtered.Count == 1 ? string.Empty : "s")}";

        if (filtered.Count == 0)
        {
            ClearStoreDetails();
            StoreSelectedNameText.Text = "No matching content";
            StoreDescriptionText.Text =
                "Change the source, type, search, date, author, category, or compatibility filters.";
            return;
        }

        if (selectFirst ||
            StoreList.SelectedItem is not StoreRow selected ||
            !filtered.Contains(selected))
        {
            StoreList.SelectedIndex = 0;
            StoreList.ScrollIntoView(filtered[0]);
        }
    }

    private void ClearStoreDetails()
    {
        StoreSelectedNameText.Text = "No content selected";
        StoreDescriptionText.Text =
            "Select an item to review its publisher, package, compatibility, dependencies, and installation options.";
        StoreMetadataText.Text = string.Empty;
        StoreSourceText.Text = string.Empty;
        StoreInstallButton.IsEnabled = false;
        StorePrimaryInstallButton.IsEnabled = false;
    }

    private async void StoreFilterSelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_storeOptionsLoaded ||
            _storeFilterUpdateInProgress ||
            !IsLoaded)
            return;

        await BrowseStoreAsync(resetPage: true);
    }

    private void StoreClientFilterChanged(
        object sender,
        RoutedEventArgs e)
    {
        if (!_storeOptionsLoaded || !IsLoaded)
            return;

        ApplyStoreClientFilters(selectFirst: true);
    }

    private async void BrowseStoreButton_Click(
        object sender,
        RoutedEventArgs e) =>
        await BrowseStoreAsync(resetPage: true);

    private async void RefreshStoreButton_Click(
        object sender,
        RoutedEventArgs e) =>
        await BrowseStoreAsync();

    private async void StoreQueryBox_KeyDown(
        object sender,
        KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        await BrowseStoreAsync(resetPage: true);
    }

    private async void ClearStoreButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        _storeFilterUpdateInProgress = true;
        try
        {
            StoreQueryBox.Clear();
            StoreAuthorBox.Clear();
            StoreCategoryBox.Clear();
            StoreSourceCombo.SelectedIndex = 0;
            StoreTypeCombo.SelectedIndex = 0;
            StoreSortCombo.SelectedIndex = 0;
            StoreDateCombo.SelectedIndex = 0;
            StoreServerCompatibleOnlyCheckBox.IsChecked = true;
            StoreInstallableOnlyCheckBox.IsChecked = false;
            _storePage = 1;
        }
        finally
        {
            _storeFilterUpdateInProgress = false;
        }

        await BrowseStoreAsync();
    }

    private async void StoreQuickFilterButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button)
            return;

        var quickFilter = button.Tag?.ToString() ?? string.Empty;
        _storeFilterUpdateInProgress = true;
        StoreQueryBox.Clear();
        StoreAuthorBox.Clear();
        StoreCategoryBox.Clear();
        StoreDateCombo.SelectedIndex = 0;

        switch (quickFilter)
        {
            case "Featured":
                SelectComboValue(StoreSourceCombo, "Featured & Curated");
                SelectComboValue(StoreTypeCombo, "All Content");
                SelectComboValue(StoreSortCombo, "Most Popular");
                break;
            case "Popular Maps":
                SelectComboValue(StoreSourceCombo, "GameBanana");
                SelectComboValue(StoreTypeCombo, "Maps");
                SelectComboValue(StoreSortCombo, "Most Downloaded");
                break;
            case "Recent Plugins":
                SelectComboValue(StoreSourceCombo, "All Sources");
                SelectComboValue(StoreTypeCombo, "SourceMod Plugins");
                SelectComboValue(StoreSortCombo, "Recently Updated");
                SelectComboValue(StoreDateCombo, "Last Year");
                break;
            case "Frameworks":
                SelectComboValue(StoreSourceCombo, "Featured & Curated");
                SelectComboValue(StoreTypeCombo, "Server Frameworks");
                break;
            case "Extensions":
                SelectComboValue(StoreSourceCombo, "All Sources");
                SelectComboValue(StoreTypeCombo, "SourceMod Extensions");
                break;
            case "Workshop Import":
                SelectComboValue(StoreSourceCombo, "Steam Workshop");
                SelectComboValue(StoreTypeCombo, "Workshop Items");
                StoreStatusText.Text =
                    "Paste a Steam Workshop item or collection URL/ID, then click Browse.";
                _storeFilterUpdateInProgress = false;
                StoreQueryBox.Focus();
                return;
        }

        _storeFilterUpdateInProgress = false;
        await BrowseStoreAsync(resetPage: true);
    }

    private static void SelectComboValue(
        System.Windows.Controls.ComboBox combo,
        string value)
    {
        for (var index = 0; index < combo.Items.Count; index++)
        {
            var text = combo.Items[index] is System.Windows.Controls.ComboBoxItem item
                ? item.Content?.ToString()
                : combo.Items[index]?.ToString();

            if (string.Equals(
                    text,
                    value,
                    StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = index;
                return;
            }
        }
    }

    private async void StorePreviousButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_storePage <= 1)
            return;

        _storePage--;
        await BrowseStoreAsync();
    }

    private async void StoreNextButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_storeBrowsePage?.HasNext != true)
            return;

        _storePage++;
        await BrowseStoreAsync();
    }

    private void StoreList_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (StoreList.SelectedItem is not StoreRow row)
        {
            ClearStoreDetails();
            return;
        }

        StoreSelectedNameText.Text = row.Name;
        StoreDescriptionText.Text =
            string.IsNullOrWhiteSpace(row.Description)
                ? "No description was supplied by the publisher."
                : row.Description;

        StoreMetadataText.Text =
            $"Source: {row.Source} · Type: {row.AssetType} · Author: {row.AuthorText} · " +
            $"Category: {row.CategoryModeText} · Published: {row.PublishedText} · " +
            $"Updated: {row.UpdatedText} · Downloads: {row.DownloadText} · " +
            $"Views: {row.ViewText} · Rating: {row.RatingText} · " +
            $"Restart: {row.RestartText} · Compatibility: {row.Compatibility}";

        StoreSourceText.Text =
            $"Asset: {row.AssetName} · Source: {row.SourceUrl}" +
            (row.Dependencies.Count > 0
                ? $" · Dependencies: {string.Join(", ", row.Dependencies)}"
                : string.Empty) +
            (string.IsNullOrWhiteSpace(row.StatusMessage)
                ? string.Empty
                : $" · {row.StatusMessage}");

        StoreInstallButton.IsEnabled = row.Installable;
        StorePrimaryInstallButton.IsEnabled = row.Installable;
        StoreAddMapCycleCheckBox.IsEnabled = row.IsMap;
        StoreLoadMapNowCheckBox.IsEnabled = row.IsMap;

        if (!row.IsMap)
        {
            StoreAddMapCycleCheckBox.IsChecked = false;
            StoreLoadMapNowCheckBox.IsChecked = false;
        }
        else if (StoreAddMapCycleCheckBox.IsChecked is null or false)
        {
            StoreAddMapCycleCheckBox.IsChecked = true;
        }
    }

    private async void InstallStoreButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (StoreList.SelectedItem is not StoreRow row)
        {
            MessageBox.Show(
                "Select a Content Store item first.",
                "No Content Selected",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!row.Installable)
        {
            MessageBox.Show(
                string.IsNullOrWhiteSpace(row.StatusMessage)
                    ? "The selected entry does not provide an installable package."
                    : row.StatusMessage,
                "Package Is Not Installable",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var warning = row.Trusted
            ? "This package is from a trusted catalog source."
            : "This is a community package. Forrest will stage and inspect it, reject unsafe executable installers, back up replaced files, and record every committed server file.";

        if (MessageBox.Show(
                $"Install '{row.Name}'?\n\n" +
                $"Source: {row.Source}\n" +
                $"Author: {row.AuthorText}\n" +
                $"Type: {row.AssetType}\n" +
                $"Asset: {row.AssetName}\n\n" +
                warning + "\n\nA detailed installation report will open when the operation finishes or encounters a problem.",
                "Install Content",
                MessageBoxButton.YesNo,
                row.Trusted
                    ? MessageBoxImage.Question
                    : MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        if (_operationRunning) return;

        var request = new ContentStoreInstallRequest
        {
            RestartIfNeeded = StoreRestartCheckBox.IsChecked == true,
            AllowSourceBuild = StoreAllowSourceBuildCheckBox.IsChecked == true,
            InstallDependencies = StoreInstallDependenciesCheckBox.IsChecked == true,
            AddToMapCycle = row.IsMap && StoreAddMapCycleCheckBox.IsChecked == true,
            LoadMapNow = row.IsMap && StoreLoadMapNowCheckBox.IsChecked == true,
            SyncFastDl = StoreSyncFastDlCheckBox.IsChecked == true
        };

        _operationRunning = true;
        StoreInstallButton.IsEnabled = false;
        StorePrimaryInstallButton.IsEnabled = false;
        StoreLastInstallText.Text = $"Installing {row.Name}: staging, inspection, classification, deployment, configuration, validation, and reporting are in progress.";
        SetFooter($"Installing {row.Name}...");

        try
        {
            var result = await _api.InstallContentStoreItemAsync(row.Id, request, _shutdown.Token);
            SetFooter(result.Message);
            StoreLastInstallText.Text = BuildStoreInstallSummary(result);
            ShowInstallationReport(result, row.Name);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetFooter(ex.Message);
            StoreLastInstallText.Text = $"Installation request failed before a complete report was returned: {ex.Message}";
            MessageBox.Show(ex.Message, "Content Installation Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _operationRunning = false;
            await LoadContentAsync();
            await RefreshMapsAsync();
            await RefreshFastDlStatusAsync();
            await RefreshStatusAsync();
            if (StoreList.SelectedItem is StoreRow selectedRow)
            {
                StoreInstallButton.IsEnabled = selectedRow.Installable;
                StorePrimaryInstallButton.IsEnabled = selectedRow.Installable;
            }
        }
    }

    private void ShowInstallationReport(ContentImportResult result, string displayName)
    {
        var window = new InstallationReportWindow(result, displayName) { Owner = this };
        window.ShowDialog();
    }

    private void ShowInstallationReport(ContentStoreInstallResult result, string displayName)
    {
        var window = new InstallationReportWindow(result, displayName) { Owner = this };
        window.ShowDialog();
    }

    private static string BuildStoreInstallSummary(ContentStoreInstallResult result)
    {
        var state = result.Success ? "Completed" : "Problem";
        var report = string.IsNullOrWhiteSpace(result.InstallationReportPath)
            ? "No disk report path was returned."
            : $"Report: {result.InstallationReportPath}";
        return $"{state}: {result.Message} " +
               $"Installed {result.InstalledFiles.Count} file(s), {result.InstalledMaps.Count} map(s), " +
               $"{result.InstalledPlugins.Count} plugin(s), and built {result.BuiltArtifacts.Count} artifact(s). {report}";
    }

    private void OpenStorePreviewButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (StoreList.SelectedItem is not StoreRow row ||
            string.IsNullOrWhiteSpace(row.PreviewUrl))
        {
            MessageBox.Show(
                "The selected content does not provide a preview.",
                "No Preview Available",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        OpenRepositoryUrl(row.PreviewUrl, "Could Not Open Preview");
    }

    private void OpenStoreSourceButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (StoreList.SelectedItem is not StoreRow row ||
            string.IsNullOrWhiteSpace(row.SourceUrl))
        {
            MessageBox.Show(
                "The selected content does not provide a source page.",
                "No Source Page",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        OpenRepositoryUrl(row.SourceUrl, "Could Not Open Source");
    }

    private async Task RefreshStoreHealthAsync()
    {
        try
        {
            var health = await _api.GetContentStoreHealthAsync(
                _shutdown.Token) ?? [];

            var source = SelectedStoreSource();
            if (source == "All Sources")
            {
                var ready = health.Count(item => item.Healthy);
                StoreHealthText.Text =
                    $"{ready} of {health.Count} content sources ready or previously reached.";
                return;
            }

            var selected = health.FirstOrDefault(item =>
                item.Source.Equals(
                    source,
                    StringComparison.OrdinalIgnoreCase));

            StoreHealthText.Text = selected is null
                ? "This content source has not been tested."
                : $"{(selected.Healthy ? "Ready" : "Attention")}: {selected.Message}" +
                  (selected.FromCache ? " [cached]" : string.Empty);
        }
        catch (Exception ex)
        {
            StoreHealthText.Text =
                $"Content source status unavailable: {ex.Message}";
        }
    }

    private async void StoreHealthButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        try
        {
            var health = await _api.GetContentStoreHealthAsync(
                _shutdown.Token) ?? [];

            var lines = health
                .OrderBy(item => item.Source)
                .Select(item =>
                    $"{item.Source}: {(item.Healthy ? "Ready" : "Attention")} — " +
                    item.Message +
                    (item.FromCache ? " [cached]" : string.Empty))
                .ToArray();

            MessageBox.Show(
                lines.Length == 0
                    ? "No Content Store source status is available."
                    : string.Join(
                        Environment.NewLine + Environment.NewLine,
                        lines),
                "Content Store Source Status",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not read Content Store status: {ex.Message}",
                "Content Store Source Status",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void ClearStoreCacheButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        await RunActionAsync(
            "Clearing Content Store cache...",
            _api.ClearContentStoreCacheAsync);

        await BrowseStoreAsync(resetPage: true);
    }

    private static string SelectedComboText(
        System.Windows.Controls.ComboBox comboBox,
        string fallback)
    {
        if (comboBox.SelectedItem is System.Windows.Controls.ComboBoxItem item)
            return item.Content?.ToString()?.Trim() ?? fallback;

        return comboBox.SelectedItem?.ToString()?.Trim() ?? fallback;
    }

    private string SelectedRepositoryProvider() =>
        SelectedComboText(RepositoryProviderCombo, "Curated Catalog");

    private string SelectedRepositoryTypeFilter() =>
        SelectedComboText(RepositoryTypeCombo, "All results");

    private void UpdateRepositoryProviderUi()
    {
        var provider = SelectedRepositoryProvider();
        RepositoryProviderBadgeText.Text = provider.ToUpperInvariant();
        RepositoryQueryBox.IsEnabled =
            !provider.Equals("Curated Catalog", StringComparison.OrdinalIgnoreCase);

        RepositorySearchHintText.Text = provider switch
        {
            "Curated Catalog" =>
                "Offline catalog of official frameworks and curated TF2 plugin repositories. No search term is required.",
            "GitHub Search" =>
                "Search by plugin or extension name, or enter an exact owner/repository value or GitHub repository URL.",
            "GameBanana Maps & Mods" =>
                "Search by name, paste a GameBanana item URL, enter an item ID, or leave blank to browse recent TF2 maps and mods.",
            "Steam Workshop Item" =>
                "Paste a Steam Workshop item URL or enter its published-file ID.",
            "Direct URL" =>
                "Paste a direct HTTPS link to a ZIP, BSP, VPK, SMX, NAV, RES, or TXT package.",
            _ =>
                "Search the selected repository provider."
        };

        var pageable =
            provider.Equals("GameBanana Maps & Mods", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(RepositoryQueryBox.Text);

        RepositoryPageText.Text = pageable
            ? $"Page {_repositoryPage}"
            : "Page 1";

        RepositoryPreviousPageButton.IsEnabled =
            pageable && _repositoryPage > 1;

        RepositoryNextPageButton.IsEnabled =
            pageable && _repositoryRows.Count > 0;
    }

    private async Task SearchRepositoryAsync(bool resetPage = false)
    {
        if (resetPage)
            _repositoryPage = 1;

        var provider = SelectedRepositoryProvider();
        var query = RepositoryQueryBox.Text.Trim();

        UpdateRepositoryProviderUi();

        if ((provider.Equals("GitHub Search", StringComparison.OrdinalIgnoreCase) ||
             provider.Equals("Steam Workshop Item", StringComparison.OrdinalIgnoreCase) ||
             provider.Equals("Direct URL", StringComparison.OrdinalIgnoreCase)) &&
            string.IsNullOrWhiteSpace(query))
        {
            _repositoryRows = [];
            RepositoryList.ItemsSource = null;
            RepositoryResultCountText.Text = "0 results";
            RepositoryStatusText.Text = RepositorySearchHintText.Text;
            ClearRepositoryDetails();
            UpdateRepositoryProviderUi();
            await RefreshRepositoryProviderHealthAsync();
            return;
        }

        RepositoryStatusText.Text =
            provider.Equals("GameBanana Maps & Mods", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(query)
                ? $"Loading recent GameBanana content — page {_repositoryPage}..."
                : $"Searching {provider}...";

        RepositorySelectedNameText.Text = "Loading repository results...";
        RepositoryDescriptionText.Text = "The provider is being queried.";
        RepositoryCompatibilityText.Text = string.Empty;
        RepositorySourceText.Text = string.Empty;
        RepositoryResultCountText.Text = "Loading...";
        SetFooter($"Searching {provider}...");

        try
        {
            var results = await _api.SearchRepositoryAsync(
                provider,
                query,
                _repositoryPage,
                _shutdown.Token) ?? [];

            _repositoryRows = results
                .Select(x => new RepositoryRow(x))
                .ToList();

            ApplyRepositoryFilters(selectFirst: true);

            if (_repositoryRows.Count == 0)
            {
                RepositoryStatusText.Text =
                    $"No downloadable {provider} packages were returned.";

                RepositoryDescriptionText.Text =
                    provider.Equals("Curated Catalog", StringComparison.OrdinalIgnoreCase)
                        ? "The built-in catalog returned no results. Check the service log for a repository initialization error."
                        : "Try another search, an exact item URL, or a different provider.";
            }
            else
            {
                RepositoryStatusText.Text =
                    provider.Equals("GameBanana Maps & Mods", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrWhiteSpace(query)
                        ? $"Loaded {_repositoryRows.Count} GameBanana package(s) from page {_repositoryPage}."
                        : $"Loaded {_repositoryRows.Count} {provider} package(s).";
            }

            UpdateRepositoryProviderUi();
            await RefreshRepositoryProviderHealthAsync();
            SetFooter(
                $"Repository search complete: {_repositoryRows.Count} result(s).");
        }
        catch (Exception ex)
        {
            _repositoryRows = [];
            RepositoryList.ItemsSource = null;
            RepositoryResultCountText.Text = "0 results";
            RepositoryStatusText.Text = $"Repository error: {ex.Message}";
            RepositorySelectedNameText.Text = "Repository search failed";
            RepositoryDescriptionText.Text =
                "The repository service returned an error. The message above is the exact failure reported by the service.";
            RepositoryCompatibilityText.Text = string.Empty;
            RepositorySourceText.Text = string.Empty;
            UpdateRepositoryProviderUi();
            await RefreshRepositoryProviderHealthAsync();
            SetFooter($"Repository search failed: {ex.Message}");
        }
    }

    private void ApplyRepositoryFilters(bool selectFirst = false)
    {
        if (RepositoryList is null)
            return;

        var filter = SelectedRepositoryTypeFilter();
        var trustedOnly =
            RepositoryTrustedOnlyCheckBox?.IsChecked == true;
        var noRestartOnly =
            RepositoryNoRestartOnlyCheckBox?.IsChecked == true;

        var filtered = _repositoryRows
            .Where(row =>
                MatchesRepositoryType(row, filter) &&
                (!trustedOnly || row.Trusted) &&
                (!noRestartOnly || !row.RestartRequired))
            .ToList();

        RepositoryList.ItemsSource = filtered;
        RepositoryResultCountText.Text =
            filtered.Count == _repositoryRows.Count
                ? $"{filtered.Count} result(s)"
                : $"Showing {filtered.Count} of {_repositoryRows.Count} result(s)";

        if (filtered.Count == 0)
        {
            RepositoryList.SelectedItem = null;
            RepositorySelectedNameText.Text = "No matching results";
            RepositoryDescriptionText.Text =
                _repositoryRows.Count == 0
                    ? "No repository packages are currently loaded."
                    : "The loaded packages do not match the selected filters.";
            RepositoryCompatibilityText.Text = string.Empty;
            RepositorySourceText.Text = string.Empty;
            return;
        }

        if (selectFirst ||
            RepositoryList.SelectedItem is not RepositoryRow selected ||
            !filtered.Contains(selected))
        {
            RepositoryList.SelectedIndex = 0;
            RepositoryList.ScrollIntoView(filtered[0]);
        }
    }

    private static bool MatchesRepositoryType(
        RepositoryRow row,
        string filter)
    {
        if (filter.Equals("All results", StringComparison.OrdinalIgnoreCase))
            return true;

        var type = row.Type ?? string.Empty;
        var asset = row.AssetName ?? string.Empty;

        return filter switch
        {
            "Maps" =>
                type.Contains("map", StringComparison.OrdinalIgnoreCase) ||
                asset.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase),

            "SourceMod plugins" =>
                type.Contains("plugin", StringComparison.OrdinalIgnoreCase) ||
                asset.EndsWith(".smx", StringComparison.OrdinalIgnoreCase),

            "Server frameworks" =>
                type.Contains("framework", StringComparison.OrdinalIgnoreCase),

            "Extensions" =>
                type.Contains("extension", StringComparison.OrdinalIgnoreCase) ||
                asset.Contains(".ext.", StringComparison.OrdinalIgnoreCase),

            "Workshop items" =>
                row.Provider.Equals(
                    "Steam Workshop Item",
                    StringComparison.OrdinalIgnoreCase) ||
                type.Contains("workshop", StringComparison.OrdinalIgnoreCase),

            "Other packages" =>
                !type.Contains("map", StringComparison.OrdinalIgnoreCase) &&
                !type.Contains("plugin", StringComparison.OrdinalIgnoreCase) &&
                !type.Contains("framework", StringComparison.OrdinalIgnoreCase) &&
                !type.Contains("extension", StringComparison.OrdinalIgnoreCase) &&
                !type.Contains("workshop", StringComparison.OrdinalIgnoreCase),

            _ => true
        };
    }

    private void ClearRepositoryDetails()
    {
        RepositorySelectedNameText.Text = "No repository item selected";
        RepositoryDescriptionText.Text =
            "Select an item to see its description and compatibility.";
        RepositoryCompatibilityText.Text = string.Empty;
        RepositorySourceText.Text = string.Empty;
        RepositoryInstallButton.IsEnabled = false;
        RepositoryInstallRestartButton.IsEnabled = false;
    }

    private async void RepositoryProviderCombo_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
            return;

        _repositoryPage = 1;
        _repositoryRows = [];
        RepositoryList.ItemsSource = null;
        RepositoryResultCountText.Text = "0 results";
        UpdateRepositoryProviderUi();

        var provider = SelectedRepositoryProvider();
        var query = RepositoryQueryBox.Text.Trim();

        if (provider.Equals("Curated Catalog", StringComparison.OrdinalIgnoreCase))
        {
            RepositoryQueryBox.Clear();
            await SearchRepositoryAsync();
            return;
        }

        if (provider.Equals("GameBanana Maps & Mods", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(query))
        {
            await SearchRepositoryAsync();
            return;
        }

        RepositoryStatusText.Text = RepositorySearchHintText.Text;
        ClearRepositoryDetails();
        await RefreshRepositoryProviderHealthAsync();
    }

    private async void SearchRepositoryButton_Click(
        object sender,
        RoutedEventArgs e) =>
        await SearchRepositoryAsync(resetPage: true);

    private async void RefreshRepositoryButton_Click(
        object sender,
        RoutedEventArgs e) =>
        await SearchRepositoryAsync();

    private async Task RefreshRepositoryProviderHealthAsync()
    {
        try
        {
            var health = await _api.GetRepositoryProviderHealthAsync(
                _shutdown.Token) ?? [];

            var provider = SelectedRepositoryProvider();
            var selected = health.FirstOrDefault(item =>
                item.Provider.Equals(
                    provider,
                    StringComparison.OrdinalIgnoreCase));

            RepositoryProviderHealthText.Text = selected is null
                ? "Provider has not been tested during this service session."
                : $"{(selected.Healthy ? "Ready" : "Attention")}: {selected.Message}" +
                  (selected.FromCache ? " Cached results are available." : string.Empty);
        }
        catch (Exception ex)
        {
            RepositoryProviderHealthText.Text =
                $"Provider status unavailable: {ex.Message}";
        }
    }

    private async void RepositoryProviderStatusButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        try
        {
            var health = await _api.GetRepositoryProviderHealthAsync(
                _shutdown.Token) ?? [];

            var lines = health
                .OrderBy(item => item.Provider)
                .Select(item =>
                    $"{item.Provider}: {(item.Healthy ? "Ready" : "Attention")} — " +
                    $"{item.Message}" +
                    (item.FromCache ? " [cached]" : string.Empty))
                .ToArray();

            MessageBox.Show(
                lines.Length == 0
                    ? "No provider status has been recorded."
                    : string.Join(Environment.NewLine + Environment.NewLine, lines),
                "Repository Provider Status",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not read provider status: {ex.Message}",
                "Repository Provider Status",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void ClearRepositoryCacheButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        await RunActionAsync(
            "Clearing repository search cache...",
            _api.ClearRepositoryCacheAsync);

        await RefreshRepositoryProviderHealthAsync();
        await SearchRepositoryAsync(resetPage: true);
    }

    private async void ClearRepositorySearchButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        RepositoryQueryBox.Clear();
        RepositoryTypeCombo.SelectedIndex = 0;
        RepositoryTrustedOnlyCheckBox.IsChecked = false;
        RepositoryNoRestartOnlyCheckBox.IsChecked = false;
        _repositoryPage = 1;

        var provider = SelectedRepositoryProvider();
        if (provider.Equals("Curated Catalog", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("GameBanana Maps & Mods", StringComparison.OrdinalIgnoreCase))
        {
            await SearchRepositoryAsync();
        }
        else
        {
            _repositoryRows = [];
            RepositoryList.ItemsSource = null;
            RepositoryResultCountText.Text = "0 results";
            UpdateRepositoryProviderUi();
            RepositoryStatusText.Text = RepositorySearchHintText.Text;
            ClearRepositoryDetails();
            await RefreshRepositoryProviderHealthAsync();
        }
    }

    private async void PreviousRepositoryPageButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_repositoryPage <= 1)
            return;

        _repositoryPage--;
        await SearchRepositoryAsync();
    }

    private async void NextRepositoryPageButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        _repositoryPage++;
        await SearchRepositoryAsync();
    }

    private void RepositoryFilter_Changed(
        object sender,
        RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;

        ApplyRepositoryFilters(selectFirst: true);
    }

    private async void RepositoryQueryBox_KeyDown(
        object sender,
        KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        await SearchRepositoryAsync(resetPage: true);
    }

    private void RepositoryList_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (RepositoryList.SelectedItem is not RepositoryRow row)
        {
            ClearRepositoryDetails();
            return;
        }

        RepositorySelectedNameText.Text = row.Name;

        RepositoryDescriptionText.Text =
            string.IsNullOrWhiteSpace(row.Description)
                ? "No description was supplied by the publisher."
                : row.Description;

        RepositoryCompatibilityText.Text =
            $"Compatibility: {row.Compatibility} · Asset: {row.AssetName} · " +
            $"Restart: {row.RestartText} · Trust: {row.TrustedText} · " +
            $"Install: {row.InstallText}";

        RepositorySourceText.Text =
            string.IsNullOrWhiteSpace(row.SourceUrl)
                ? row.StatusMessage
                : $"Source: {row.SourceUrl}" +
                  (string.IsNullOrWhiteSpace(row.StatusMessage)
                      ? string.Empty
                      : $" · {row.StatusMessage}");

        RepositoryInstallButton.IsEnabled = row.Installable;
        RepositoryInstallRestartButton.IsEnabled = row.Installable;
    }

    private async void InstallRepositoryButton_Click(
        object sender,
        RoutedEventArgs e) =>
        await InstallSelectedRepositoryItemAsync(false);

    private async void InstallRepositoryRestartButton_Click(
        object sender,
        RoutedEventArgs e) =>
        await InstallSelectedRepositoryItemAsync(true);

    private async Task InstallSelectedRepositoryItemAsync(bool restart)
    {
        if (RepositoryList.SelectedItem is not RepositoryRow row)
        {
            MessageBox.Show(
                "Select a repository item first.",
                "No Repository Item Selected",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!row.Installable)
        {
            MessageBox.Show(
                string.IsNullOrWhiteSpace(row.StatusMessage)
                    ? "The selected entry does not provide an installable release package."
                    : row.StatusMessage,
                "Package Is Not Installable",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!row.Trusted &&
            MessageBox.Show(
                $"'{row.Name}' is a community-supplied package.\n\n" +
                $"Type: {row.Type}\n" +
                $"Asset: {row.AssetName}\n" +
                $"Source: {row.SourceUrl}\n\n" +
                "Forrest will stage and inspect the package, reject executable installers, back up replaced files, and record managed files. Continue?",
                "Install Community Content",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        if (restart &&
            _status?.IsRunning == true &&
            MessageBox.Show(
                $"Install '{row.Name}' and restart the TF2 server if required?",
                "Install and Restart",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync(
            $"Downloading and installing {row.Name}...",
            ct => _api.InstallRepositoryItemAsync(
                row.Id,
                restart,
                ct));

        await LoadContentAsync();
        await RefreshMapsAsync();
        await RefreshFastDlStatusAsync();
    }

    private void OpenRepositoryPreviewButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (RepositoryList.SelectedItem is not RepositoryRow row ||
            string.IsNullOrWhiteSpace(row.PreviewUrl))
        {
            MessageBox.Show(
                "The selected item does not provide a preview image or page.",
                "No Preview Available",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        OpenRepositoryUrl(row.PreviewUrl, "Could Not Open Preview");
    }

    private void OpenRepositorySourceButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (RepositoryList.SelectedItem is not RepositoryRow row ||
            string.IsNullOrWhiteSpace(row.SourceUrl))
        {
            MessageBox.Show(
                "The selected item does not provide a source page.",
                "No Source Page",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        OpenRepositoryUrl(row.SourceUrl, "Could Not Open Source");
    }

    private void CopyRepositorySourceButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (RepositoryList.SelectedItem is not RepositoryRow row ||
            string.IsNullOrWhiteSpace(row.SourceUrl))
        {
            MessageBox.Show(
                "The selected item does not provide a source URL.",
                "No Source URL",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        Clipboard.SetText(row.SourceUrl);
        SetFooter("Repository source URL copied to the clipboard.");
    }

    private void ViewInstalledContentButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        foreach (var item in MainTabs.Items)
        {
            if (item is System.Windows.Controls.TabItem tab &&
                string.Equals(
                    tab.Header?.ToString(),
                    "Mods & Add-ons",
                    StringComparison.OrdinalIgnoreCase))
            {
                MainTabs.SelectedItem = tab;
                break;
            }
        }
    }

    private static void OpenRepositoryUrl(
        string url,
        string errorTitle)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                errorTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async Task RefreshFastDlStatusAsync()
    {
        try
        {
            var status = await _api.GetFastDlStatusAsync(_shutdown.Token);
            if (status is null || !status.Configured)
            {
                FastDlStatusText.Text = "FastDL not configured";
                return;
            }

            FastDlStatusText.Text = status.LastSync.HasValue
                ? $"FastDL: {status.MirroredFileCount} file(s), synced {status.LastSync.Value.ToLocalTime():g}"
                : $"FastDL configured: {status.RootPath}";
        }
        catch
        {
            FastDlStatusText.Text = "FastDL status unavailable";
        }
    }

    private async void SyncFastDlButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        await RunActionAsync(
            "Synchronizing FastDL content...",
            _api.SyncFastDlAsync);

        await RefreshFastDlStatusAsync();
    }

    private async void SendCommandButton_Click(object sender, RoutedEventArgs e) => await SendConsoleCommandAsync();

    private async void ConsoleCommandBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SendConsoleCommandAsync();
    }

    private async Task SendConsoleCommandAsync()
    {
        var command = ConsoleCommandBox.Text.Trim();
        if (command.Length == 0) return;
        ConsoleCommandBox.Clear();
        await RunActionAsync("Sending console command...", ct => _api.SendConsoleCommandAsync(command, ct));
    }

    private void ClearConsoleButton_Click(object sender, RoutedEventArgs e) => ConsoleOutput.Clear();

    private async Task AppendLogAsync(LogEntry entry)
    {
        await Dispatcher.InvokeAsync(() =>
        {
            var line = $"{entry.Timestamp.ToLocalTime():HH:mm:ss} [{entry.Source}] [{entry.Level}] {entry.Message}{Environment.NewLine}";
            ConsoleOutput.AppendText(line);
            if (ConsoleOutput.Text.Length > 1_500_000)
                ConsoleOutput.Text = ConsoleOutput.Text[^1_000_000..];
            if (AutoScrollCheckBox.IsChecked == true) ConsoleOutput.ScrollToEnd();
        });
    }

    private void SetConnection(bool connected)
    {
        ConnectionText.Text = connected ? "Service connected · 127.0.0.1:27420" : "Service disconnected";
        ConnectionText.Foreground = new SolidColorBrush(connected ? Color.FromRgb(116, 188, 122) : Color.FromRgb(220, 102, 102));
        if (!connected)
        {
            HeaderStatusText.Text = "Disconnected";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(211, 80, 80));
        }
    }

    private void SetFooter(string text) => FooterMessageText.Text = text;

    private static string FriendlyState(ServerRunState state) => state switch
    {
        ServerRunState.RunningExternal => "Running externally",
        ServerRunState.UpdateFailed => "Update failed",
        _ => string.Concat(state.ToString().Select((ch, i) => i > 0 && char.IsUpper(ch) ? " " + ch : ch.ToString()))
    };

    private static string FormatDuration(TimeSpan value)
    {
        if (value.TotalDays >= 1) return $"{(int)value.TotalDays}d {value.Hours}h {value.Minutes}m";
        if (value.TotalHours >= 1) return $"{(int)value.TotalHours}h {value.Minutes}m";
        return $"{Math.Max(0, value.Minutes)}m {Math.Max(0, value.Seconds)}s";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1) { value /= 1024; index++; }
        return $"{value:0.0} {units[index]}";
    }


    private sealed class PlayerRow
    {
        public string Name { get; }
        public int Score { get; }
        public string ConnectedText { get; }

        public PlayerRow(ServerPlayerInfo player)
        {
            Name = player.Name;
            Score = player.Score;
            ConnectedText = FormatDuration(TimeSpan.FromSeconds(player.ConnectedSeconds));
        }
    }

    private sealed class StoreRow
    {
        public string Id { get; }
        public string Source { get; }
        public string Name { get; }
        public string AssetType { get; }
        public string Version { get; }
        public string Description { get; }
        public string Author { get; }
        public string AuthorText { get; }
        public string CategoryMode { get; }
        public string CategoryModeText { get; }
        public string AssetName { get; }
        public string SourceUrl { get; }
        public string PreviewUrl { get; }
        public string Compatibility { get; }
        public string StatusMessage { get; }
        public string UpdatedText { get; }
        public string PublishedText { get; }
        public string DownloadText { get; }
        public string ViewText { get; }
        public string RatingText { get; }
        public string RestartText { get; }
        public string InstallText { get; }
        public bool Trusted { get; }
        public bool Installable { get; }
        public bool ServerCompatible { get; }
        public bool IsMap { get; }
        public List<string> Dependencies { get; }

        public StoreRow(ContentStoreItemModel item)
        {
            Id = item.Id;
            Source = item.Source;
            Name = item.Name;
            AssetType = item.AssetType;
            Version = item.Version;
            Description = item.Description;
            Author = item.Author;
            AuthorText = string.IsNullOrWhiteSpace(item.Author)
                ? "Unknown"
                : item.Author;
            CategoryMode = string.Join(
                " / ",
                new[] { item.Category, item.GameMode }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
            CategoryModeText = string.IsNullOrWhiteSpace(CategoryMode)
                ? "Uncategorized"
                : CategoryMode;
            AssetName = item.AssetName;
            SourceUrl = item.SourceUrl;
            PreviewUrl = item.PreviewUrl;
            Compatibility = item.Compatibility;
            StatusMessage = item.StatusMessage;
            UpdatedText = item.UpdatedAt?.ToLocalTime().ToString("d")
                ?? "Unknown";
            PublishedText = item.PublishedAt?.ToLocalTime().ToString("d")
                ?? "Unknown";
            DownloadText = item.DownloadCount > 0
                ? item.DownloadCount.ToString("N0")
                : "—";
            ViewText = item.ViewCount > 0
                ? item.ViewCount.ToString("N0")
                : "—";
            RatingText = item.Rating > 0
                ? item.Rating.ToString("0.0", CultureInfo.InvariantCulture)
                : item.LikeCount > 0
                    ? item.LikeCount.ToString("N0") + " likes"
                    : "—";
            RestartText = item.RestartRequired
                ? "Required"
                : "No";
            InstallText = item.Installable
                ? item.ServerCompatible
                    ? "Available"
                    : "Review"
                : "Source only";
            Trusted = item.TrustedSource;
            Installable = item.Installable;
            ServerCompatible = item.ServerCompatible;
            IsMap =
                item.AssetType.Contains(
                    "map",
                    StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(item.AssetName).Equals(
                    ".bsp",
                    StringComparison.OrdinalIgnoreCase);
            Dependencies = item.Dependencies.ToList();
        }
    }

    private sealed class RepositoryRow
    {
        public string Id { get; }
        public string Provider { get; }
        public string Name { get; }
        public string Type { get; }
        public string Version { get; }
        public string Description { get; }
        public string AssetName { get; }
        public string SourceUrl { get; }
        public string PreviewUrl { get; }
        public string Compatibility { get; }
        public string DisplaySize { get; }
        public string RestartText { get; }
        public string TrustedText { get; }
        public string InstallText { get; }
        public string StatusMessage { get; }
        public bool Trusted { get; }
        public bool RestartRequired { get; }
        public bool Installable { get; }

        public RepositoryRow(RepositoryItemModel item)
        {
            Id = item.Id;
            Provider = item.Provider;
            Name = item.Name;
            Type = item.Type;
            Version = item.Version;
            Description = item.Description;
            AssetName = item.AssetName;
            SourceUrl = item.SourceUrl;
            PreviewUrl = item.PreviewUrl;
            Compatibility = item.Compatibility;
            DisplaySize = item.SizeBytes > 0
                ? FormatBytes(item.SizeBytes)
                : "Unknown";
            RestartRequired = item.RestartRequired;
            RestartText = item.RestartRequired
                ? "Required"
                : "No";
            TrustedText = item.TrustedSource
                ? "Trusted"
                : "Community";
            Trusted = item.TrustedSource;
            Installable = item.Installable;
            InstallText = item.Installable
                ? "Available"
                : "Source only";
            StatusMessage = item.StatusMessage;
        }
    }

    private sealed class ContentRow
    {
        public string Id { get; }
        public string Name { get; }
        public string Type { get; }
        public string EnabledText { get; }
        public string RestartText { get; }
        public string DisplaySize { get; }
        public int FileCount { get; }
        public ContentRow(ContentItemModel item)
        {
            Id = item.Id;
            Name = item.Name;
            Type = item.Type;
            EnabledText = item.Enabled ? "Yes" : "No";
            RestartText = item.RestartRequired ? "Required" : "No";
            DisplaySize = FormatBytes(item.SizeBytes);
            FileCount = item.FileCount;
        }
    }
    private sealed class MapRow
    {
        public string Name { get; }
        public string DisplaySize { get; }
        public string DisplayModified { get; }
        public string DisplayDefault { get; }

        public MapRow(MapFileModel map)
        {
            Name = map.Name;
            DisplaySize = FormatBytes(map.SizeBytes);
            DisplayModified = map.ModifiedAt.ToLocalTime().ToString("g");
            DisplayDefault = map.IsDefault ? "Yes" : string.Empty;
        }
    }
}
