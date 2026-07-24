using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Service.Managers;

public sealed record WorkshopDownloadResult(
    bool Success,
    string Message,
    string ContentPath);

public sealed partial class SteamCmdManager
{
    private readonly SettingsStore _settings;
    private readonly LogHub _log;
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    public string InstalledBuild { get; private set; } = "Unknown";
    public string RemoteBuild { get; private set; } = "Unknown";
    public bool? UpdateAvailable { get; private set; }
    public DateTimeOffset? LastCheck { get; private set; }

    public SteamCmdManager(SettingsStore settings, LogHub log)
    {
        _settings = settings;
        _log = log;
        InstalledBuild = ReadInstalledBuild();
    }

    public string ReadInstalledBuild()
    {
        try
        {
            var manifest = Path.Combine(_settings.Current.ServerPath, "steamapps", $"appmanifest_{_settings.Current.SteamAppId}.acf");
            if (!File.Exists(manifest)) return "Unknown";
            var match = BuildIdRegex().Match(File.ReadAllText(manifest));
            return match.Success ? match.Groups[1].Value : "Unknown";
        }
        catch
        {
            return "Unknown";
        }
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        if (!await _operationGate.WaitAsync(0, cancellationToken))
            return new UpdateCheckResult { Success = false, Message = "SteamCMD is already busy." };

        try
        {
            InstalledBuild = ReadInstalledBuild();
            await _log.WriteAsync("SteamCMD", "Checking the public TF2 server build...");
            var args = $"+login anonymous +app_info_update 1 +app_info_print {_settings.Current.SteamAppId} +quit";
            var run = await RunSteamCmdAsync(args, TimeSpan.FromMinutes(5), cancellationToken);
            LastCheck = DateTimeOffset.Now;

            if (!run.Success)
            {
                UpdateAvailable = null;
                return new UpdateCheckResult
                {
                    Success = false,
                    Message = run.Message,
                    InstalledBuild = InstalledBuild,
                    RemoteBuild = RemoteBuild,
                    UpdateAvailable = null
                };
            }

            RemoteBuild = ParsePublicBuild(run.Output) ?? "Unknown";
            UpdateAvailable = InstalledBuild != "Unknown" && RemoteBuild != "Unknown"
                ? !string.Equals(InstalledBuild, RemoteBuild, StringComparison.Ordinal)
                : null;

            var message = UpdateAvailable switch
            {
                true => $"Update available: installed {InstalledBuild}, public {RemoteBuild}.",
                false => $"Server is current at build {InstalledBuild}.",
                _ => "SteamCMD completed, but the build numbers could not be compared."
            };
            await _log.WriteAsync("SteamCMD", message, UpdateAvailable == true ? "Warning" : "Info");

            return new UpdateCheckResult
            {
                Success = true,
                Message = message,
                InstalledBuild = InstalledBuild,
                RemoteBuild = RemoteBuild,
                UpdateAvailable = UpdateAvailable
            };
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<ApiResult> ApplyUpdateAsync(bool validate = false, CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            var settings = _settings.Current;
            var installDir = QuoteSteamArgument(settings.ServerPath);
            var validateArg = validate ? " validate" : string.Empty;
            var args = $"+force_install_dir {installDir} +login anonymous +app_update {settings.SteamAppId}{validateArg} +quit";
            await _log.WriteAsync("SteamCMD", validate ? "Verifying and updating TF2 server files..." : "Applying TF2 server update...");

            var run = await RunSteamCmdAsync(args, TimeSpan.FromMinutes(validate ? 60 : 30), cancellationToken);
            InstalledBuild = ReadInstalledBuild();
            if (!run.Success)
            {
                await _log.WriteAsync("SteamCMD", run.Message, "Error");
                return ApiResult.Fail(run.Message);
            }

            if (!run.Output.Contains("Success! App", StringComparison.OrdinalIgnoreCase) &&
                !run.Output.Contains("already up to date", StringComparison.OrdinalIgnoreCase))
            {
                var warning = "SteamCMD exited without a recognized success message. Review the SteamCMD log before restarting.";
                await _log.WriteAsync("SteamCMD", warning, "Warning");
                return ApiResult.Fail(warning);
            }

            UpdateAvailable = false;
            RemoteBuild = InstalledBuild;
            await _log.WriteAsync("SteamCMD", $"TF2 server files are ready. Installed build: {InstalledBuild}.");
            return ApiResult.Ok($"Update completed successfully. Installed build: {InstalledBuild}.");
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<WorkshopDownloadResult> DownloadWorkshopItemAsync(
        long publishedFileId,
        CancellationToken cancellationToken = default)
    {
        if (publishedFileId <= 0)
        {
            return new WorkshopDownloadResult(
                false,
                "The Steam Workshop item ID is invalid.",
                string.Empty);
        }

        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            var arguments =
                $"+login anonymous +workshop_download_item 440 {publishedFileId} validate +quit";

            await _log.WriteAsync(
                "SteamCMD",
                $"Downloading Steam Workshop item {publishedFileId}.");

            var run = await RunSteamCmdAsync(
                arguments,
                TimeSpan.FromMinutes(30),
                cancellationToken);

            if (!run.Success)
            {
                return new WorkshopDownloadResult(
                    false,
                    run.Message,
                    string.Empty);
            }

            var steamRoot =
                Path.GetDirectoryName(_settings.Current.SteamCmdPath) ??
                _settings.Current.ServerPath;

            var candidates = new[]
            {
                Path.Combine(
                    steamRoot,
                    "steamapps",
                    "workshop",
                    "content",
                    "440",
                    publishedFileId.ToString()),
                Path.Combine(
                    _settings.Current.ServerPath,
                    "steamapps",
                    "workshop",
                    "content",
                    "440",
                    publishedFileId.ToString())
            };

            var contentPath = candidates.FirstOrDefault(
                Directory.Exists);

            if (string.IsNullOrWhiteSpace(contentPath))
            {
                return new WorkshopDownloadResult(
                    false,
                    "SteamCMD completed, but the downloaded Workshop content folder was not found. The item may not permit anonymous dedicated-server downloads.",
                    string.Empty);
            }

            return new WorkshopDownloadResult(
                true,
                $"Steam Workshop item {publishedFileId} downloaded.",
                contentPath);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task<(bool Success, string Message, string Output)> RunSteamCmdAsync(
        string arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var steamCmdPath = _settings.Current.SteamCmdPath;
        if (!File.Exists(steamCmdPath))
            return (false, $"SteamCMD was not found at: {steamCmdPath}", string.Empty);

        var output = new StringBuilder();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = steamCmdPath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(steamCmdPath) ?? _settings.Current.ServerPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            },
            EnableRaisingEvents = true
        };

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            output.AppendLine(e.Data);
            _ = _log.WriteAsync("SteamCMD", e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            output.AppendLine(e.Data);
            _ = _log.WriteAsync("SteamCMD", e.Data, "Warning");
        };

        try
        {
            if (!process.Start()) return (false, "SteamCMD could not be started.", string.Empty);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try { process.Kill(true); } catch { }
                return (false, $"SteamCMD exceeded its {timeout.TotalMinutes:0}-minute timeout.", output.ToString());
            }

            return process.ExitCode == 0
                ? (true, "SteamCMD completed.", output.ToString())
                : (false, $"SteamCMD exited with code {process.ExitCode}.", output.ToString());
        }
        catch (Exception ex)
        {
            return (false, $"SteamCMD failed: {ex.Message}", output.ToString());
        }
    }

    private static string? ParsePublicBuild(string output)
    {
        var stack = new Stack<string>();
        string? pendingSection = null;

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            var pair = VdfPairRegex().Match(line);
            if (pair.Success)
            {
                var key = pair.Groups[1].Value;
                var value = pair.Groups[2].Value;
                if (key.Equals("buildid", StringComparison.OrdinalIgnoreCase) &&
                    stack.Any(x => x.Equals("public", StringComparison.OrdinalIgnoreCase)) &&
                    stack.Any(x => x.Equals("branches", StringComparison.OrdinalIgnoreCase)))
                    return value;
                pendingSection = null;
                continue;
            }

            var section = VdfSectionRegex().Match(line);
            if (section.Success)
            {
                pendingSection = section.Groups[1].Value;
                continue;
            }

            if (line == "{")
            {
                stack.Push(pendingSection ?? string.Empty);
                pendingSection = null;
            }
            else if (line == "}" && stack.Count > 0)
            {
                stack.Pop();
            }
        }

        var fallback = BuildIdRegex().Matches(output);
        return fallback.Count > 0 ? fallback[^1].Groups[1].Value : null;
    }

    private static string QuoteSteamArgument(string value)
    {
        var escaped = value.Replace("\"", "\\\"");
        return "\"" + escaped + "\"";
    }

    [GeneratedRegex("\\\"buildid\\\"\\s+\\\"(\\d+)\\\"", RegexOptions.IgnoreCase)]
    private static partial Regex BuildIdRegex();

    [GeneratedRegex("^\\\"([^\\\"]+)\\\"\\s+\\\"([^\\\"]*)\\\"$")]
    private static partial Regex VdfPairRegex();

    [GeneratedRegex("^\\\"([^\\\"]+)\\\"$")]
    private static partial Regex VdfSectionRegex();
}
