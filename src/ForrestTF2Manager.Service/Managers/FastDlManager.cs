using System.Text.Json;
using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Service.Managers;

public sealed class FastDlManager
{
    private readonly SettingsStore _settings;
    private readonly LogHub _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static readonly string[] MirroredRoots =
    [
        "maps",
        "materials",
        "models",
        "sound",
        "resource",
        "particles",
        "scripts"
    ];

    private string StatePath =>
        Path.Combine(_settings.DataDirectory, "FastDL", "state.json");

    public FastDlManager(SettingsStore settings, LogHub log)
    {
        _settings = settings;
        _log = log;
    }

    public FastDlStatusModel GetStatus()
    {
        var root = _settings.Current.FastDlRootPath;
        var status = new FastDlStatusModel
        {
            Configured = !string.IsNullOrWhiteSpace(root),
            RootPath = root,
            BaseUrl = _settings.Current.FastDlBaseUrl
        };

        try
        {
            if (File.Exists(StatePath))
            {
                var state = JsonSerializer.Deserialize<FastDlState>(
                    File.ReadAllText(StatePath),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));

                status.LastSync = state?.LastSync;
                status.MirroredFileCount = state?.Files.Count ?? 0;
            }
        }
        catch
        {
            // Status is still useful without the optional state file.
        }

        return status;
    }

    public async Task ApplyServerConfigAsync(
        CancellationToken cancellationToken = default)
    {
        var baseUrl = _settings.Current.FastDlBaseUrl.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
            return;

        var cfgPath = Path.Combine(
            _settings.Current.ServerPath,
            "tf",
            "cfg",
            "server.cfg");

        Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);
        var lines = File.Exists(cfgPath)
            ? (await File.ReadAllLinesAsync(cfgPath, cancellationToken)).ToList()
            : [];

        var sanitizedBaseUrl =
            baseUrl.Replace("\"", string.Empty);
        SetOrAppend(
            lines,
            "sv_downloadurl",
            "sv_downloadurl \"" + sanitizedBaseUrl + "\"");
        SetOrAppend(lines, "sv_allowdownload", "sv_allowdownload 1");

        await File.WriteAllLinesAsync(
            cfgPath,
            lines,
            new System.Text.UTF8Encoding(false),
            cancellationToken);
    }

    public async Task<ApiResult> SyncAllAsync(
        CancellationToken cancellationToken = default)
    {
        var root = _settings.Current.FastDlRootPath.Trim();
        if (string.IsNullOrWhiteSpace(root))
        {
            return ApiResult.Fail(
                "Configure a local or mapped FastDL web-root folder in Settings first.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await ApplyServerConfigAsync(cancellationToken);
            Directory.CreateDirectory(root);
            var files = new List<string>();

            foreach (var relativeRoot in MirroredRoots)
            {
                var sourceRoot = Path.Combine(
                    _settings.Current.ServerPath,
                    "tf",
                    relativeRoot);

                if (!Directory.Exists(sourceRoot))
                    continue;

                foreach (var source in Directory.EnumerateFiles(
                             sourceRoot,
                             "*",
                             SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!ShouldMirror(source, relativeRoot))
                        continue;

                    var relative = Path.GetRelativePath(
                        Path.Combine(_settings.Current.ServerPath, "tf"),
                        source);

                    var destination = SafeDestination(root, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

                    if (!File.Exists(destination) ||
                        new FileInfo(destination).Length !=
                        new FileInfo(source).Length ||
                        File.GetLastWriteTimeUtc(destination) <
                        File.GetLastWriteTimeUtc(source))
                    {
                        File.Copy(source, destination, true);
                    }

                    files.Add(relative);
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            var state = new FastDlState
            {
                LastSync = DateTimeOffset.Now,
                Files = files
            };

            await File.WriteAllTextAsync(
                StatePath,
                JsonSerializer.Serialize(
                    state,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    {
                        WriteIndented = true
                    }),
                cancellationToken);

            await _log.WriteAsync(
                "FastDL",
                $"Mirrored {files.Count} downloadable file(s) to {root}.");

            return ApiResult.Ok(
                $"FastDL synchronization completed: {files.Count} file(s) mirrored.");
        }
        catch (Exception ex)
        {
            await _log.WriteAsync(
                "FastDL",
                $"Synchronization failed: {ex.Message}",
                "Error");

            return ApiResult.Fail(
                $"FastDL synchronization failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SyncInstalledFilesAsync(
        IEnumerable<string> relativePaths,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.Current.AutoSyncFastDl ||
            string.IsNullOrWhiteSpace(_settings.Current.FastDlRootPath))
        {
            return;
        }

        var root = _settings.Current.FastDlRootPath.Trim();
        Directory.CreateDirectory(root);

        foreach (var relative in relativePaths.Distinct(
                     StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var normalized = relative
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
                .TrimStart(Path.DirectorySeparatorChar);

            var first = normalized.Split(
                Path.DirectorySeparatorChar,
                StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

            if (first is null ||
                !MirroredRoots.Contains(
                    first,
                    StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var source = Path.GetFullPath(
                Path.Combine(
                    _settings.Current.ServerPath,
                    "tf",
                    normalized));

            var tfRoot = Path.GetFullPath(
                Path.Combine(_settings.Current.ServerPath, "tf")) +
                Path.DirectorySeparatorChar;

            if (!source.StartsWith(
                    tfRoot,
                    StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(source) ||
                !ShouldMirror(source, first))
            {
                continue;
            }

            var destination = SafeDestination(root, normalized);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, true);
        }

        await _log.WriteAsync(
            "FastDL",
            "Newly installed downloadable content was mirrored.");
    }

    private static void SetOrAppend(
        IList<string> lines,
        string command,
        string replacement)
    {
        for (var index = 0; index < lines.Count; index++)
        {
            var trimmed = lines[index].TrimStart();
            if (trimmed.StartsWith(
                    command + " ",
                    StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals(
                    command,
                    StringComparison.OrdinalIgnoreCase))
            {
                lines[index] = replacement;
                return;
            }
        }

        lines.Add(replacement);
    }

    private static bool ShouldMirror(string path, string root)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();

        if (extension is ".vpk" or ".dll" or ".exe" or ".pdb")
            return false;

        if (root.Equals("maps", StringComparison.OrdinalIgnoreCase))
        {
            return extension is
                ".bsp" or ".nav" or ".res" or ".txt";
        }

        return true;
    }

    private static string SafeDestination(
        string root,
        string relative)
    {
        var fullRoot = Path.GetFullPath(root) +
            Path.DirectorySeparatorChar;
        var destination = Path.GetFullPath(
            Path.Combine(root, relative));

        if (!destination.StartsWith(
                fullRoot,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "A FastDL file attempted to escape the configured web root.");
        }

        return destination;
    }

    private sealed class FastDlState
    {
        public DateTimeOffset LastSync { get; set; }
        public List<string> Files { get; set; } = [];
    }
}
