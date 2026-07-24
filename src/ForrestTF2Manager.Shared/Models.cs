using System.Text.Json.Serialization;

namespace ForrestTF2Manager.Shared;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ServerRunState
{
    Stopped,
    Starting,
    Running,
    RunningExternal,
    Stopping,
    Restarting,
    Updating,
    UpdateFailed,
    Crashed,
    Error
}

public sealed class ManagerSettings
{
    public string ServerPath { get; set; } = @"D:\tf2_server";
    public string SteamCmdPath { get; set; } = @"D:\SteamCMD\steamcmd.exe";
    public string ServerExecutable { get; set; } = "srcds.exe";
    public int SteamAppId { get; set; } = 232250;
    public string DefaultMap { get; set; } = "ctf_2fort";
    public int MaxPlayers { get; set; } = 24;
    public int Port { get; set; } = 27015;
    public string BindAddress { get; set; } = string.Empty;
    public string AdditionalArguments { get; set; } = string.Empty;
    public bool AutoStartServer { get; set; }
    public bool CrashRestartEnabled { get; set; } = true;
    public int CrashRestartDelaySeconds { get; set; } = 15;
    public bool ScheduledRestartEnabled { get; set; } = true;
    public double RestartIntervalHours { get; set; } = 24;
    public bool AutoUpdateEnabled { get; set; } = true;
    public int UpdateCheckIntervalMinutes { get; set; } = 60;
    public bool AutoApplyUpdates { get; set; } = true;
    public bool UpdateOnlyWhenEmpty { get; set; } = true;
    public bool UpdateBeforeScheduledRestart { get; set; } = true;
    public int GracefulStopTimeoutSeconds { get; set; } = 30;
    public int MapUploadLimitMb { get; set; } = 512;
    public string FastDlRootPath { get; set; } = string.Empty;
    public string FastDlBaseUrl { get; set; } = string.Empty;
    public bool AutoSyncFastDl { get; set; }
}

public sealed class ServerPlayerInfo
{
    public string Name { get; set; } = string.Empty;
    public int Score { get; set; }
    public double ConnectedSeconds { get; set; }
}

public sealed class ServerStatus
{
    public ServerRunState State { get; set; } = ServerRunState.Stopped;
    public bool IsRunning { get; set; }
    public bool IsManagerOwnedProcess { get; set; }
    public int? ProcessId { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public TimeSpan? Uptime { get; set; }
    public DateTimeOffset? NextScheduledRestart { get; set; }
    public string ServerName { get; set; } = "Forrest TF2 Server";
    public string CurrentMap { get; set; } = string.Empty;
    public int? CurrentPlayers { get; set; }
    public int? MaxPlayers { get; set; }
    public long? WorkingSetBytes { get; set; }
    public string InstalledBuild { get; set; } = "Unknown";
    public string RemoteBuild { get; set; } = "Unknown";
    public bool? UpdateAvailable { get; set; }
    public DateTimeOffset? LastUpdateCheck { get; set; }
    public string LastMessage { get; set; } = string.Empty;
    public bool QueryResponding { get; set; }
    public string QueryMessage { get; set; } = string.Empty;
    public string QueryEndpoint { get; set; } = string.Empty;
    public string PlayerQueryMessage { get; set; } = string.Empty;
    public List<ServerPlayerInfo> Players { get; set; } = [];
}

public class ApiResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;

    public static ApiResult Ok(string message) => new() { Success = true, Message = message };
    public static ApiResult Fail(string message) => new() { Success = false, Message = message };
}

public sealed class UpdateCheckResult : ApiResult
{
    public string InstalledBuild { get; set; } = "Unknown";
    public string RemoteBuild { get; set; } = "Unknown";
    public bool? UpdateAvailable { get; set; }
}

public sealed class ServerConfigModel
{
    public string Hostname { get; set; } = "Forrest TF2 Server";
}

public sealed class LogEntry
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public string Source { get; set; } = "Manager";
    public string Level { get; set; } = "Info";
    public string Message { get; set; } = string.Empty;
}

public sealed class MapFileModel
{
    public string Name { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTimeOffset ModifiedAt { get; set; }
    public bool IsDefault { get; set; }
}

public sealed class ContentItemModel
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public bool RestartRequired { get; set; }
    public long SizeBytes { get; set; }
    public int FileCount { get; set; }
    public DateTimeOffset InstalledAt { get; set; }
    public string Version { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string InstallationSummary { get; set; } = string.Empty;
    public string InstallationReportPath { get; set; } = string.Empty;
    public List<string> DetectedMaps { get; set; } = [];
    public List<string> DetectedPlugins { get; set; } = [];
    public List<string> PostInstallInstructions { get; set; } = [];
}

public sealed class InstallationStepModel
{
    public int Order { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public string Phase { get; set; } = string.Empty;
    public string Status { get; set; } = "Info";
    public string Message { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
}

public sealed class ContentPackageInstallMetadata
{
    public string DisplayName { get; set; } = string.Empty;
    public string DeclaredType { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string SourceName { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public bool TrustedSource { get; set; }
    public bool AllowSourceBuild { get; set; } = true;
    public List<string> PostInstallInstructions { get; set; } = [];
}

public sealed class ContentImportResult : ApiResult
{
    public bool RestartRequired { get; set; }
    public bool Restarted { get; set; }
    public string InstallationId { get; set; } = string.Empty;
    public string PackageName { get; set; } = string.Empty;
    public string PackageType { get; set; } = string.Empty;
    public string PackageVersion { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string InstallationReportPath { get; set; } = string.Empty;
    public List<string> InstalledFiles { get; set; } = [];
    public List<string> DetectedMaps { get; set; } = [];
    public List<string> DetectedPlugins { get; set; } = [];
    public List<string> BuiltArtifacts { get; set; } = [];
    public List<string> ConfigurationChanges { get; set; } = [];
    public List<string> PostInstallInstructions { get; set; } = [];
    public List<InstallationStepModel> Steps { get; set; } = [];

    public static ContentImportResult Ok(
        string message,
        bool restartRequired,
        IEnumerable<string> installed) => new()
    {
        Success = true,
        Message = message,
        RestartRequired = restartRequired,
        InstalledFiles = installed.ToList(),
        Summary = message
    };

    public new static ContentImportResult Fail(string message) => new()
    {
        Success = false,
        Message = message
    };
}

public sealed class ContentToggleRequest
{
    public bool Enabled { get; set; }
    public bool RestartIfNeeded { get; set; }
}

public sealed class ContentRemoveRequest
{
    public bool RestartIfNeeded { get; set; }
}

public sealed class ConfigFileModel
{
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public bool Exists { get; set; }
    public bool RequiresRestart { get; set; }
}

public sealed class ConfigSaveRequest
{
    public string Name { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public bool ApplyLive { get; set; }
    public bool RestartIfNeeded { get; set; }
}

public sealed class SettingsCommitRequest
{
    public ManagerSettings Settings { get; set; } = new();
    public bool RestartIfNeeded { get; set; }
}

public sealed class CommitResult : ApiResult
{
    public bool RestartRequired { get; set; }
    public bool Restarted { get; set; }
    public bool AppliedLive { get; set; }

    public static CommitResult Ok(
        string message,
        bool restartRequired,
        bool restarted,
        bool appliedLive) => new()
    {
        Success = true,
        Message = message,
        RestartRequired = restartRequired,
        Restarted = restarted,
        AppliedLive = appliedLive
    };

    public new static CommitResult Fail(string message) => new()
    {
        Success = false,
        Message = message
    };
}

public sealed class RepositoryItemModel
{
    public string Id { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AssetName { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public string PreviewUrl { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public bool RestartRequired { get; set; }
    public bool TrustedSource { get; set; }
    public bool Installable { get; set; } = true;
    public string StatusMessage { get; set; } = string.Empty;
    public string Compatibility { get; set; } = string.Empty;
}

public sealed class RepositoryInstallRequest
{
    public bool RestartIfNeeded { get; set; }
}

public sealed class RepositoryProviderHealthModel
{
    public string Provider { get; set; } = string.Empty;
    public bool Healthy { get; set; }
    public string Message { get; set; } = string.Empty;
    public int ResultCount { get; set; }
    public bool FromCache { get; set; }
}

public sealed class FastDlStatusModel
{
    public bool Configured { get; set; }
    public string RootPath { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public int MirroredFileCount { get; set; }
    public DateTimeOffset? LastSync { get; set; }
}


public sealed class ContentStoreBrowsePageModel
{
    public string Source { get; set; } = string.Empty;
    public string AssetType { get; set; } = string.Empty;
    public string Sort { get; set; } = string.Empty;
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    public bool HasPrevious { get; set; }
    public bool HasNext { get; set; }
    public int TotalKnown { get; set; }
    public bool FromCache { get; set; }
    public string Message { get; set; } = string.Empty;
    public List<ContentStoreItemModel> Items { get; set; } = [];
}

public class ContentStoreItemModel
{
    public string Id { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AssetType { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string GameMode { get; set; } = string.Empty;
    public string AssetName { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public string PreviewUrl { get; set; } = string.Empty;
    public string Compatibility { get; set; } = string.Empty;
    public string StatusMessage { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public long DownloadCount { get; set; }
    public long ViewCount { get; set; }
    public long LikeCount { get; set; }
    public double Rating { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public bool RestartRequired { get; set; }
    public bool TrustedSource { get; set; }
    public bool Installable { get; set; } = true;
    public bool ServerCompatible { get; set; } = true;
    public List<string> Dependencies { get; set; } = [];
}

public sealed class ContentStoreOptionsModel
{
    public List<string> Sources { get; set; } = [];
    public List<string> AssetTypes { get; set; } = [];
    public List<string> Sorts { get; set; } = [];
    public List<string> DateRanges { get; set; } = [];
    public List<string> QuickFilters { get; set; } = [];
    public string Notes { get; set; } = string.Empty;
}

public sealed class ContentStoreInstallRequest
{
    public bool RestartIfNeeded { get; set; }
    public bool AllowSourceBuild { get; set; } = true;
    public bool InstallDependencies { get; set; } = true;
    public bool AddToMapCycle { get; set; }
    public bool LoadMapNow { get; set; }
    public bool SyncFastDl { get; set; } = true;
}

public sealed class ContentStoreInstallResult : ApiResult
{
    public bool RestartRequired { get; set; }
    public bool Restarted { get; set; }
    public bool FastDlSynced { get; set; }
    public bool AddedToMapCycle { get; set; }
    public bool LoadedMap { get; set; }
    public string InstalledMap { get; set; } = string.Empty;
    public string InstallationId { get; set; } = string.Empty;
    public string PackageType { get; set; } = string.Empty;
    public string InstallationReportPath { get; set; } = string.Empty;
    public List<string> InstalledMaps { get; set; } = [];
    public List<string> InstalledPlugins { get; set; } = [];
    public List<string> BuiltArtifacts { get; set; } = [];
    public List<string> ConfigurationChanges { get; set; } = [];
    public List<string> PostInstallInstructions { get; set; } = [];
    public List<InstallationStepModel> Steps { get; set; } = [];
    public List<string> InstalledFiles { get; set; } = [];
    public List<string> DependenciesInstalled { get; set; } = [];

    public static ContentStoreInstallResult Ok(
        string message,
        ContentImportResult importResult,
        bool restarted,
        bool fastDlSynced,
        bool addedToMapCycle,
        bool loadedMap,
        string installedMap,
        IEnumerable<string> dependenciesInstalled) => new()
    {
        Success = true,
        Message = message,
        RestartRequired = importResult.RestartRequired,
        Restarted = restarted,
        FastDlSynced = fastDlSynced,
        AddedToMapCycle = addedToMapCycle,
        LoadedMap = loadedMap,
        InstalledMap = installedMap,
        InstallationId = importResult.InstallationId,
        PackageType = importResult.PackageType,
        InstallationReportPath = importResult.InstallationReportPath,
        InstalledMaps = importResult.DetectedMaps.ToList(),
        InstalledPlugins = importResult.DetectedPlugins.ToList(),
        BuiltArtifacts = importResult.BuiltArtifacts.ToList(),
        ConfigurationChanges = importResult.ConfigurationChanges.ToList(),
        PostInstallInstructions = importResult.PostInstallInstructions.ToList(),
        Steps = importResult.Steps.ToList(),
        InstalledFiles = importResult.InstalledFiles.ToList(),
        DependenciesInstalled = dependenciesInstalled.ToList()
    };

    public new static ContentStoreInstallResult Fail(string message) => new()
    {
        Success = false,
        Message = message
    };

    public static ContentStoreInstallResult Fail(
        string message,
        ContentImportResult importResult) => new()
    {
        Success = false,
        Message = message,
        RestartRequired = importResult.RestartRequired,
        Restarted = importResult.Restarted,
        InstallationId = importResult.InstallationId,
        PackageType = importResult.PackageType,
        InstallationReportPath = importResult.InstallationReportPath,
        InstalledMaps = importResult.DetectedMaps.ToList(),
        InstalledPlugins = importResult.DetectedPlugins.ToList(),
        BuiltArtifacts = importResult.BuiltArtifacts.ToList(),
        ConfigurationChanges = importResult.ConfigurationChanges.ToList(),
        PostInstallInstructions = importResult.PostInstallInstructions.ToList(),
        Steps = importResult.Steps.ToList(),
        InstalledFiles = importResult.InstalledFiles.ToList()
    };
}

public sealed class ContentStoreSourceHealthModel
{
    public string Source { get; set; } = string.Empty;
    public bool Healthy { get; set; }
    public string Message { get; set; } = string.Empty;
    public int ResultCount { get; set; }
    public bool FromCache { get; set; }
    public DateTimeOffset CheckedAt { get; set; } = DateTimeOffset.Now;
}
