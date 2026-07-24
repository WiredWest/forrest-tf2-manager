using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ForrestTF2Manager.Shared;
using Microsoft.AspNetCore.Http;

namespace ForrestTF2Manager.Service.Managers;

public sealed class ContentStoreManager : IDisposable
{
    private const int Tf2GameBananaId = 297;
    private const int Tf2GameBananaMapsCategoryId = 5371;
    private const int DefaultPageSize = 24;
    private const long MaximumDownloadBytes = 2L * 1024 * 1024 * 1024;

    private readonly SettingsStore _settings;
    private readonly ContentManager _content;
    private readonly MapManager _maps;
    private readonly FastDlManager _fastDl;
    private readonly SteamCmdManager _steamCmd;
    private readonly RepositoryManager _legacyRepository;
    private readonly LogHub _log;
    private readonly HttpClient _http;
    private readonly JsonSerializerOptions _json =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConcurrentDictionary<string, StoreDownload> _downloads =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ContentStoreSourceHealthModel> _health =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly string _cacheDirectory;

    private static readonly HashSet<string> SupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".7z", ".rar", ".tar", ".tgz", ".gz",
            ".bsp", ".vpk", ".smx", ".sp", ".nav", ".res", ".txt"
        };

    private static readonly HashSet<string> BrowsableArchiveExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".bz2"
        };

    private static readonly int[] Tf2GameBananaMapCategoryIds =
    {
        5371, 5373, 5379, 5385, 5387, 5394, 5409,
        5376, 5393, 5372, 5377, 6996, 7004, 5401
    };

    private readonly ConcurrentDictionary<string, string[]> _gameBananaAllowedFields =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex GitHubRepositoryRegex = new(
        @"(?:https?://github\.com/)?(?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+?)(?:\.git|/.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WorkshopIdRegex = new(
        @"(?:id=)?(?<id>\d{5,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public ContentStoreManager(
        SettingsStore settings,
        ContentManager content,
        MapManager maps,
        FastDlManager fastDl,
        SteamCmdManager steamCmd,
        RepositoryManager legacyRepository,
        LogHub log)
    {
        _settings = settings;
        _content = content;
        _maps = maps;
        _fastDl = fastDl;
        _steamCmd = steamCmd;
        _legacyRepository = legacyRepository;
        _log = log;

        _cacheDirectory = Path.Combine(
            _settings.DataDirectory,
            "ContentStore",
            "BrowseCache");
        Directory.CreateDirectory(_cacheDirectory);

        _http = new HttpClient(
            new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All
            })
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        _http.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("Forrest-TF2-Manager", "0.7.0"));
        _http.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "X-GitHub-Api-Version",
            "2022-11-28");

        var githubToken = Environment.GetEnvironmentVariable("FORREST_GITHUB_TOKEN");
        if (!string.IsNullOrWhiteSpace(githubToken))
        {
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", githubToken.Trim());
        }
    }

    public ContentStoreOptionsModel GetOptions() => new()
    {
        Sources =
        [
            "All Sources",
            "Featured & Curated",
            "GameBanana",
            "GitHub",
            "Steam Workshop",
            "Direct URL"
        ],
        AssetTypes =
        [
            "All Content",
            "Maps",
            "SourceMod Plugins",
            "SourceMod Extensions",
            "Server Frameworks",
            "VPK / Game Files",
            "Sounds",
            "Scripts",
            "Tools",
            "Workshop Items"
        ],
        Sorts =
        [
            "Recently Updated",
            "Newest",
            "Most Downloaded",
            "Most Popular",
            "Name A-Z"
        ],
        DateRanges =
        [
            "Any Date",
            "Last 7 Days",
            "Last 30 Days",
            "Last Year"
        ],
        QuickFilters =
        [
            "Featured",
            "Popular Maps",
            "Recent Plugins",
            "Frameworks",
            "Extensions",
            "Workshop Import"
        ],
        Notes =
            "GameBanana supports browse-first discovery. GitHub discovery searches public TF2 and SourceMod repositories and then resolves release assets. Steam Workshop public browsing is limited; Forrest supports exact item and collection URLs or IDs."
    };

    public IReadOnlyList<ContentStoreSourceHealthModel> GetHealth()
    {
        foreach (var source in GetOptions().Sources.Where(x => x != "All Sources"))
        {
            _health.TryAdd(
                source,
                new ContentStoreSourceHealthModel
                {
                    Source = source,
                    Healthy = source is "Featured & Curated" or "Direct URL",
                    Message = source switch
                    {
                        "Featured & Curated" => "Built-in catalog is available offline.",
                        "Direct URL" => "Ready for a complete HTTPS package URL.",
                        "Steam Workshop" => "Ready for an item or collection URL/ID.",
                        _ => "Not queried during this service session."
                    }
                });
        }

        return _health.Values
            .OrderBy(x => x.Source, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public ApiResult ClearCache()
    {
        try
        {
            if (Directory.Exists(_cacheDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(
                             _cacheDirectory,
                             "*.json",
                             SearchOption.TopDirectoryOnly))
                {
                    File.Delete(file);
                }
            }

            _downloads.Clear();
            return ApiResult.Ok("Content Store browse cache cleared.");
        }
        catch (Exception ex)
        {
            return ApiResult.Fail($"Could not clear Content Store cache: {ex.Message}");
        }
    }

    public async Task<ContentStoreBrowsePageModel> BrowseAsync(
        string? source,
        string? assetType,
        string? sort,
        string? query,
        string? author,
        string? category,
        string? dateRange,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        source = NormalizeSource(source);
        assetType = NormalizeValue(assetType, "All Content");
        sort = NormalizeValue(sort, "Recently Updated");
        query = (query ?? string.Empty).Trim();
        author = (author ?? string.Empty).Trim();
        category = (category ?? string.Empty).Trim();
        dateRange = NormalizeValue(dateRange, "Any Date");
        page = Math.Clamp(page, 1, 100);
        pageSize = Math.Clamp(pageSize <= 0 ? DefaultPageSize : pageSize, 6, 60);

        var cacheKey = BuildBrowseCacheKey(
            source,
            assetType,
            sort,
            query,
            author,
            category,
            dateRange,
            page,
            pageSize);

        try
        {
            var candidates = new List<ContentStoreItemModel>();
            var sourceMessages = new List<string>();

            if (source is "All Sources" or "Featured & Curated")
            {
                var curated = GetCuratedItems();
                candidates.AddRange(curated);
                SetHealth(
                    "Featured & Curated",
                    true,
                    $"Loaded {curated.Count} built-in entries.",
                    curated.Count,
                    false);
            }

            if (source is "All Sources" or "GameBanana")
            {
                try
                {
                    var banana = await BrowseGameBananaAsync(
                        assetType,
                        sort,
                        query,
                        page,
                        pageSize,
                        cancellationToken);
                    candidates.AddRange(banana);
                    var installableBananaCount = banana.Count(item => item.Installable);
                    SetHealth(
                        "GameBanana",
                        true,
                        banana.Count == 0
                            ? "GameBanana responded, but no TF2 submissions matched the selected page."
                            : $"Loaded {banana.Count} GameBanana result(s); {installableBananaCount} can be installed automatically.",
                        banana.Count,
                        false);
                }
                catch (Exception ex)
                {
                    sourceMessages.Add($"GameBanana: {ex.Message}");
                    SetHealth("GameBanana", false, ex.Message, 0, false);
                }
            }

            if (source is "All Sources" or "GitHub")
            {
                try
                {
                    var github = await BrowseGitHubAsync(
                        assetType,
                        sort,
                        query,
                        author,
                        page,
                        source == "All Sources" ? 8 : pageSize,
                        cancellationToken);
                    candidates.AddRange(github);
                    SetHealth(
                        "GitHub",
                        true,
                        github.Count == 0
                            ? "GitHub responded, but no supported release assets matched."
                            : $"Loaded {github.Count} GitHub release result(s).",
                        github.Count,
                        false);
                }
                catch (Exception ex)
                {
                    sourceMessages.Add($"GitHub: {ex.Message}");
                    SetHealth("GitHub", false, ex.Message, 0, false);
                }
            }

            if (source == "Steam Workshop")
            {
                var workshop = await BrowseWorkshopAsync(query, cancellationToken);
                candidates.AddRange(workshop);
                SetHealth(
                    "Steam Workshop",
                    true,
                    workshop.Count == 0
                        ? "Enter a Workshop item or collection URL/ID."
                        : $"Loaded {workshop.Count} Workshop item(s).",
                    workshop.Count,
                    false);
            }

            if (source == "Direct URL")
            {
                var direct = await BrowseDirectUrlAsync(query, cancellationToken);
                candidates.AddRange(direct);
                SetHealth(
                    "Direct URL",
                    true,
                    direct.Count == 0
                        ? "Enter a complete HTTPS package URL."
                        : "The direct package URL is ready to install.",
                    direct.Count,
                    false);
            }

            var cutoff = DateCutoff(dateRange);
            var filtered = candidates
                .Where(item => MatchesAssetType(item, assetType))
                .Where(item => MatchesText(item, query, source))
                .Where(item => string.IsNullOrWhiteSpace(author) ||
                               item.Author.Contains(author, StringComparison.OrdinalIgnoreCase))
                .Where(item => string.IsNullOrWhiteSpace(category) ||
                               item.Category.Contains(category, StringComparison.OrdinalIgnoreCase) ||
                               item.GameMode.Contains(category, StringComparison.OrdinalIgnoreCase))
                .Where(item => cutoff is null ||
                               (item.UpdatedAt ?? item.PublishedAt) is { } date &&
                               date >= cutoff)
                .GroupBy(
                    item => $"{item.Source}|{item.SourceUrl}|{item.AssetName}",
                    StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();

            SortItems(filtered, sort);

            var hasNext = false;
            if (source is "Featured & Curated")
            {
                var skip = (page - 1) * pageSize;
                hasNext = filtered.Count > skip + pageSize;
                filtered = filtered.Skip(skip).Take(pageSize).ToList();
            }
            else if (source == "All Sources")
            {
                hasNext = filtered.Count >= pageSize;
                filtered = filtered.Take(pageSize).ToList();
            }
            else
            {
                hasNext = filtered.Count >= Math.Min(pageSize, 8);
                filtered = filtered.Take(pageSize).ToList();
            }

            var model = new ContentStoreBrowsePageModel
            {
                Source = source,
                AssetType = assetType,
                Sort = sort,
                Page = page,
                PageSize = pageSize,
                HasPrevious = page > 1,
                HasNext = hasNext,
                TotalKnown = filtered.Count,
                FromCache = false,
                Message = BuildBrowseMessage(
                    source,
                    filtered.Count,
                    sourceMessages),
                Items = filtered
            };

            if (model.Items.Count > 0)
                SaveBrowseCache(cacheKey, model);

            PruneDownloads();
            return model;
        }
        catch (Exception ex)
        {
            var cached = LoadBrowseCache(cacheKey);
            if (cached is not null)
            {
                cached.FromCache = true;
                cached.Message =
                    $"Live browse failed: {ex.Message} Showing cached results.";
                return cached;
            }

            throw;
        }
    }

    public async Task<ContentStoreInstallResult> InstallAsync(
        string id,
        ContentStoreInstallRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!_downloads.TryGetValue(id, out var item))
        {
            return ContentStoreInstallResult.Fail(
                "That Content Store result expired. Refresh the browser and select the item again.");
        }

        if (!item.Installable)
        {
            return ContentStoreInstallResult.Fail(
                string.IsNullOrWhiteSpace(item.StatusMessage)
                    ? "The selected item does not provide an installable package."
                    : item.StatusMessage);
        }

        var dependenciesInstalled = new List<string>();
        if (request.InstallDependencies && item.Dependencies.Count > 0)
        {
            foreach (var dependency in item.Dependencies)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var alreadyInstalled = _content.List().Any(existing =>
                    existing.Name.Contains(
                        dependency,
                        StringComparison.OrdinalIgnoreCase));

                if (alreadyInstalled)
                    continue;

                var dependencyItem = GetCuratedDownloads()
                    .FirstOrDefault(candidate =>
                        candidate.Name.Equals(
                            dependency,
                            StringComparison.OrdinalIgnoreCase) ||
                        candidate.Name.Contains(
                            dependency,
                            StringComparison.OrdinalIgnoreCase));

                if (dependencyItem is null)
                {
                    return ContentStoreInstallResult.Fail(
                        $"Required dependency '{dependency}' is not available in the curated auto-install catalog. Install it manually or disable automatic dependency installation after reviewing the package requirements.");
                }

                var dependencyResult = await InstallOneAsync(
                    dependencyItem,
                    restartIfNeeded: false,
                    allowSourceBuild: request.AllowSourceBuild,
                    cancellationToken);

                if (!dependencyResult.Success)
                {
                    return ContentStoreInstallResult.Fail(
                        $"Dependency '{dependency}' could not be installed: {dependencyResult.Message}");
                }

                dependenciesInstalled.Add(dependency);
            }
        }

        var importResult = await InstallOneAsync(
            item,
            request.RestartIfNeeded,
            request.AllowSourceBuild,
            cancellationToken);

        if (!importResult.Success)
            return ContentStoreInstallResult.Fail(importResult.Message, importResult);

        var mapNames = importResult.DetectedMaps.Count > 0
            ? importResult.DetectedMaps
            : importResult.InstalledFiles
                .Where(path => path.StartsWith(
                    "maps" + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("maps/", StringComparison.OrdinalIgnoreCase))
                .Where(path => Path.GetExtension(path).Equals(
                    ".bsp",
                    StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileNameWithoutExtension)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        var mapName = mapNames.FirstOrDefault() ?? string.Empty;

        var addedToMapCycle = false;
        if (request.AddToMapCycle && mapNames.Count > 0)
        {
            foreach (var installedMap in mapNames)
            {
                addedToMapCycle = await AddMapToCycleAsync(
                    installedMap,
                    cancellationToken) || addedToMapCycle;
            }
        }

        var fastDlSynced = false;
        if (request.SyncFastDl &&
            !string.IsNullOrWhiteSpace(_settings.Current.FastDlRootPath))
        {
            var sync = await _fastDl.SyncAllAsync(cancellationToken);
            fastDlSynced = sync.Success;
            if (!sync.Success)
            {
                await _log.WriteAsync(
                    "Content Store",
                    $"Content installed, but FastDL sync failed: {sync.Message}",
                    "Warning");
            }
        }

        var loadedMap = false;
        if (request.LoadMapNow && !string.IsNullOrWhiteSpace(mapName))
        {
            var change = await _maps.ChangeNowAsync(mapName, cancellationToken);
            loadedMap = change.Success;
            if (!change.Success)
            {
                await _log.WriteAsync(
                    "Content Store",
                    $"Map '{mapName}' installed, but live map change failed: {change.Message}",
                    "Warning");
            }
        }

        var restarted = importResult.Restarted;

        var actions = new List<string> { importResult.Message.TrimEnd('.') };
        if (dependenciesInstalled.Count > 0)
            actions.Add($"installed {dependenciesInstalled.Count} dependency package(s)");
        if (addedToMapCycle)
            actions.Add($"added {mapNames.Count} installed map(s) to mapcycle.txt");
        if (fastDlSynced)
            actions.Add("synchronized FastDL");
        if (loadedMap)
            actions.Add($"loaded {mapName}");
        if (importResult.BuiltArtifacts.Count > 0)
            actions.Add($"compiled {importResult.BuiltArtifacts.Count} SourcePawn artifact(s)");
        if (importResult.ConfigurationChanges.Count > 0)
            actions.Add($"applied {importResult.ConfigurationChanges.Count} configuration change(s)");
        if (!string.IsNullOrWhiteSpace(importResult.InstallationReportPath))
            actions.Add($"saved a detailed report at {importResult.InstallationReportPath}");

        return ContentStoreInstallResult.Ok(
            string.Join("; ", actions) + ".",
            importResult,
            restarted,
            fastDlSynced,
            addedToMapCycle,
            loadedMap,
            mapName,
            dependenciesInstalled);
    }

    private async Task<ContentImportResult> InstallOneAsync(
        StoreDownload item,
        bool restartIfNeeded,
        bool allowSourceBuild,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(item.LegacyRepositoryName))
        {
            var legacyItems = await _legacyRepository.SearchAsync(
                "Curated Catalog",
                string.Empty,
                1,
                cancellationToken);

            var legacy = legacyItems.FirstOrDefault(candidate =>
                candidate.Name.Equals(
                    item.LegacyRepositoryName,
                    StringComparison.OrdinalIgnoreCase));

            if (legacy is null)
            {
                return ContentImportResult.Fail(
                    $"The built-in installer entry '{item.LegacyRepositoryName}' could not be resolved.");
            }

            return await _legacyRepository.InstallAsync(
                legacy.Id,
                restartIfNeeded,
                cancellationToken);
        }

        if (item.InstallMode == StoreInstallMode.Workshop)
        {
            return await InstallWorkshopAsync(
                item,
                restartIfNeeded,
                allowSourceBuild,
                cancellationToken);
        }

        Uri downloadUri;
        try
        {
            downloadUri = await ResolveDownloadUriAsync(
                item,
                cancellationToken);
        }
        catch (Exception ex)
        {
            return ContentImportResult.Fail(
                $"Could not resolve the package download: {ex.Message}");
        }

        if (!downloadUri.Scheme.Equals(
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase))
        {
            return ContentImportResult.Fail(
                "Content Store downloads must use HTTPS.");
        }

        var downloadRoot = Path.Combine(
            _settings.DataDirectory,
            "ContentStore",
            "Downloads",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(downloadRoot);

        var fileName = SafeFileName(
            string.IsNullOrWhiteSpace(item.AssetName)
                ? Path.GetFileName(downloadUri.LocalPath)
                : item.AssetName);
        if (string.IsNullOrWhiteSpace(Path.GetExtension(fileName)))
            fileName += ".zip";

        var downloadPath = Path.Combine(downloadRoot, fileName);

        try
        {
            await _log.WriteAsync(
                "Content Store",
                $"Downloading '{item.Name}' from {item.Source}.");

            using var response = await _http.GetAsync(
                downloadUri,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is > MaximumDownloadBytes)
            {
                return ContentImportResult.Fail(
                    "The package exceeds the 2 GB safety limit.");
            }

            await using (var input =
                         await response.Content.ReadAsStreamAsync(
                             cancellationToken))
            await using (var output = new FileStream(
                             downloadPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             1024 * 1024,
                             true))
            {
                var buffer = new byte[1024 * 1024];
                long total = 0;
                while (true)
                {
                    var read = await input.ReadAsync(
                        buffer,
                        cancellationToken);
                    if (read == 0)
                        break;

                    total += read;
                    if (total > MaximumDownloadBytes)
                    {
                        throw new InvalidDataException(
                            "The package exceeded the 2 GB safety limit while downloading.");
                    }

                    await output.WriteAsync(
                        buffer.AsMemory(0, read),
                        cancellationToken);
                }
            }

            var result = await _content.InstallPackageAsync(
                downloadPath,
                fileName,
                restartIfNeeded,
                new ContentPackageInstallMetadata
                {
                    DisplayName = item.Name,
                    DeclaredType = item.AssetType,
                    Version = item.Version,
                    SourceName = item.Source,
                    SourceUrl = item.SourceUrl,
                    TrustedSource = item.TrustedSource,
                    AllowSourceBuild = allowSourceBuild,
                    PostInstallInstructions = string.IsNullOrWhiteSpace(item.StatusMessage)
                        ? []
                        : [item.StatusMessage]
                },
                cancellationToken);

            if (result.Success)
            {
                await _log.WriteAsync(
                    "Content Store",
                    $"Installed '{item.Name}' from {item.SourceUrl}.");
            }

            return result;
        }
        catch (Exception ex)
        {
            await _log.WriteAsync(
                "Content Store",
                $"Installation failed: {ex.Message}",
                "Error");

            return ContentImportResult.Fail(
                $"Content Store installation failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(downloadRoot))
                    Directory.Delete(downloadRoot, true);
            }
            catch
            {
                // Temporary cleanup can be retried later.
            }
        }
    }

    private async Task<ContentImportResult> InstallWorkshopAsync(
        StoreDownload item,
        bool restartIfNeeded,
        bool allowSourceBuild,
        CancellationToken cancellationToken)
    {
        var download = await _steamCmd.DownloadWorkshopItemAsync(
            item.WorkshopId,
            cancellationToken);

        if (!download.Success)
            return ContentImportResult.Fail(download.Message);

        var staging = Path.Combine(
            _settings.DataDirectory,
            "ContentStore",
            "WorkshopStaging",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);

        var archivePath = Path.Combine(
            staging,
            $"workshop-{item.WorkshopId}.zip");

        try
        {
            ZipFile.CreateFromDirectory(
                download.ContentPath,
                archivePath,
                CompressionLevel.Fastest,
                includeBaseDirectory: false);

            return await _content.InstallPackageAsync(
                archivePath,
                Path.GetFileName(archivePath),
                restartIfNeeded,
                new ContentPackageInstallMetadata
                {
                    DisplayName = item.Name,
                    DeclaredType = item.AssetType,
                    Version = item.Version,
                    SourceName = item.Source,
                    SourceUrl = item.SourceUrl,
                    TrustedSource = item.TrustedSource,
                    AllowSourceBuild = allowSourceBuild
                },
                cancellationToken);
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, true);
            }
            catch
            {
                // Temporary cleanup can wait.
            }
        }
    }

    private List<ContentStoreItemModel> GetCuratedItems() =>
        GetCuratedDownloads().Select(Cache).ToList();

    private List<StoreDownload> GetCuratedDownloads() =>
    [
        new StoreDownload
        {
            Source = "Featured & Curated",
            Name = "SourceMod 1.12 Stable — Latest Windows Build",
            AssetType = "Server Framework",
            Version = "Latest stable",
            Description =
                "Official SourceMod stable channel. Includes core binaries, extensions, gamedata, translations, and default plugins.",
            Author = "AlliedModders",
            Category = "Server Framework",
            AssetName = "sourcemod-latest-windows.zip",
            SourceUrl = "https://www.sourcemod.net/downloads.php?branch=stable",
            Compatibility = "Windows · TF2 · x86 and x64",
            RestartRequired = true,
            TrustedSource = true,
            ServerCompatible = true,
            LegacyRepositoryName = "SourceMod 1.12 Stable — Latest Windows Build",
            StatusMessage = "Official AlliedModders stable channel."
        },
        new StoreDownload
        {
            Source = "Featured & Curated",
            Name = "MetaMod:Source 1.12 — Latest Windows Build",
            AssetType = "Server Framework",
            Version = "Latest stable",
            Description =
                "Official MetaMod:Source Windows build. A server restart is required when the framework is installed or updated.",
            Author = "AlliedModders",
            Category = "Server Framework",
            AssetName = "mmsource-latest-windows.zip",
            SourceUrl = "https://mms.alliedmods.net/mmsdrop/1.12/",
            Compatibility = "Windows · Source engine · x86 and x64",
            RestartRequired = true,
            TrustedSource = true,
            ServerCompatible = true,
            LegacyRepositoryName = "MetaMod:Source 1.12 — Latest Windows Build",
            StatusMessage = "Official AlliedModders build channel."
        },
        CuratedGitHub(
            "TF2Attributes",
            "SourceMod Extension",
            "Runtime attribute support required by many TF2 gameplay plugins.",
            "FlaminSarge",
            "tf2attributes",
            "tf2attributes",
            restartRequired: true),
        CuratedGitHub(
            "SteamWorks SourceMod Extension",
            "SourceMod Extension",
            "SteamWorks functionality for SourcePawn plugins.",
            "KyleSanderson",
            "SteamWorks",
            "windows",
            restartRequired: true),
        CuratedGitHub(
            "TF2 Econ Data",
            "SourceMod Plugin",
            "Modern TF2 item-data access for SourceMod plugins.",
            "nosoop",
            "SM-TFEconData",
            "econ",
            restartRequired: false),
        CuratedGitHub(
            "Source Scramble",
            "SourceMod Extension",
            "Memory-operation extension used by modern TF2 plugins.",
            "nosoop",
            "SMExt-SourceScramble",
            "windows",
            restartRequired: true),
        CuratedGitHub(
            "StAC TF2 Anti-Cheat",
            "SourceMod Plugin",
            "Open-source TF2 anti-cheat plugin. Review its configuration before enabling it on a public server.",
            "sapphonie",
            "StAC-tf2",
            "stac",
            restartRequired: false),
        CuratedGitHub(
            "TF2Items Extension",
            "SourceMod Extension",
            "TF2Items release channel for custom item and weapon plugins.",
            "nosoop",
            "SMExt-TF2Items",
            "windows",
            restartRequired: true),
        CuratedGitHub(
            "TFUtils",
            "SourceMod Plugin",
            "TF2 function-call and memory-access helpers used by modern plugins.",
            "nosoop",
            "SM-TFUtils",
            string.Empty,
            restartRequired: false),
        CuratedGitHub(
            "TF2 Classic Movement",
            "SourceMod Plugin",
            "Optional Quake and GoldSrc-style movement features.",
            "mphe",
            "TF2-ClassicMovement",
            string.Empty,
            restartRequired: false)
    ];

    private static StoreDownload CuratedGitHub(
        string name,
        string assetType,
        string description,
        string owner,
        string repository,
        string assetPattern,
        bool restartRequired) => new()
    {
        Source = "Featured & Curated",
        Name = name,
        AssetType = assetType,
        Version = "Latest release",
        Description = description,
        Author = owner,
        Category = assetType,
        AssetName = string.IsNullOrWhiteSpace(assetPattern)
            ? "Latest supported release asset"
            : $"Latest asset matching '{assetPattern}'",
        SourceUrl = $"https://github.com/{owner}/{repository}",
        Compatibility = "TF2 · SourceMod · latest publisher release",
        RestartRequired = restartRequired,
        TrustedSource = false,
        ServerCompatible = true,
        Resolver = StoreResolver.GitHubLatestRelease,
        GitHubOwner = owner,
        GitHubRepository = repository,
        AssetPattern = assetPattern,
        StatusMessage =
            "Curated community publisher. Forrest resolves the latest supported release asset during installation."
    };

    private async Task<List<ContentStoreItemModel>> BrowseGitHubAsync(
        string assetType,
        string sort,
        string query,
        string author,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var exact = GitHubRepositoryRegex.Match(query);
        if (exact.Success && query.Contains("/", StringComparison.Ordinal))
        {
            return await LoadGitHubRepositoryItemsAsync(
                exact.Groups["owner"].Value,
                exact.Groups["repo"].Value,
                null,
                cancellationToken);
        }

        var searchText = string.IsNullOrWhiteSpace(query)
            ? DefaultGitHubQuery(assetType)
            : query;

        var qualifiers = new List<string>();
        if (!string.IsNullOrWhiteSpace(author))
            qualifiers.Add($"user:{author}");
        if (!searchText.Contains("tf2", StringComparison.OrdinalIgnoreCase) &&
            !searchText.Contains("team fortress", StringComparison.OrdinalIgnoreCase) &&
            !searchText.Contains("sourcemod", StringComparison.OrdinalIgnoreCase))
        {
            qualifiers.Add("tf2");
        }

        var expression = string.Join(
            " ",
            new[] { searchText }.Concat(qualifiers));

        var githubSort = sort == "Most Popular"
            ? "stars"
            : "updated";

        var url =
            "https://api.github.com/search/repositories" +
            $"?q={Uri.EscapeDataString(expression)}" +
            $"&sort={githubSort}&order=desc" +
            $"&per_page={Math.Clamp(pageSize, 4, 12)}" +
            $"&page={page}";

        using var response = await _http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var repositories = items.EnumerateArray()
            .Take(Math.Clamp(pageSize, 4, 12))
            .ToArray();

        var results = new ConcurrentBag<ContentStoreItemModel>();
        using var gate = new SemaphoreSlim(4, 4);

        var tasks = repositories.Select(async repository =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var fullName = GetString(repository, "full_name");
                var split = fullName.Split('/', 2);
                if (split.Length != 2)
                    return;

                var repoItems = await LoadGitHubRepositoryItemsAsync(
                    split[0],
                    split[1],
                    repository,
                    cancellationToken);

                foreach (var item in repoItems)
                    results.Add(item);
            }
            catch (Exception ex)
            {
                await _log.WriteAsync(
                    "Content Store",
                    $"GitHub repository inspection failed: {ex.Message}",
                    "Warning");
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return results.ToList();
    }

    private async Task<List<ContentStoreItemModel>> LoadGitHubRepositoryItemsAsync(
        string owner,
        string repository,
        JsonElement? repositoryMetadata,
        CancellationToken cancellationToken)
    {
        JsonElement metadata;
        JsonDocument? metadataDocument = null;

        try
        {
            if (repositoryMetadata is { } supplied)
            {
                metadata = supplied;
            }
            else
            {
                using var metadataResponse = await _http.GetAsync(
                    $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repository)}",
                    cancellationToken);
                metadataResponse.EnsureSuccessStatusCode();
                metadataDocument = JsonDocument.Parse(
                    await metadataResponse.Content.ReadAsStringAsync(cancellationToken));
                metadata = metadataDocument.RootElement;
            }

            var releasesUrl =
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repository)}/releases?per_page=3";

            using var releaseResponse = await _http.GetAsync(
                releasesUrl,
                cancellationToken);

            if (releaseResponse.StatusCode == HttpStatusCode.NotFound)
            {
                return [Cache(CreateGitHubSourceOnly(metadata, owner, repository))];
            }

            releaseResponse.EnsureSuccessStatusCode();

            await using var releaseStream =
                await releaseResponse.Content.ReadAsStreamAsync(cancellationToken);
            using var releaseDocument = await JsonDocument.ParseAsync(
                releaseStream,
                cancellationToken: cancellationToken);

            var results = new List<ContentStoreItemModel>();
            if (releaseDocument.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var release in releaseDocument.RootElement
                             .EnumerateArray()
                             .Where(x => !GetBool(x, "draft"))
                             .Take(3))
                {
                    if (!release.TryGetProperty("assets", out var assets) ||
                        assets.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var asset in assets.EnumerateArray())
                    {
                        var assetName = GetString(asset, "name");
                        if (!SupportedExtensions.Contains(
                                Path.GetExtension(assetName)))
                        {
                            continue;
                        }

                        var downloadUrl = GetString(asset, "browser_download_url");
                        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) ||
                            uri.Scheme != Uri.UriSchemeHttps)
                        {
                            continue;
                        }

                        var item = new StoreDownload
                        {
                            Source = "GitHub",
                            Name = GetString(metadata, "name"),
                            AssetType = DetectAssetType(
                                assetName,
                                GetString(metadata, "description")),
                            Version = GetString(release, "tag_name"),
                            Description = StripHtml(
                                FirstNonEmpty(
                                    GetString(release, "body"),
                                    GetString(metadata, "description"))),
                            Author = GetNestedString(metadata, "owner", "login"),
                            Category = string.Join(
                                ", ",
                                ReadStringArray(metadata, "topics")),
                            AssetName = assetName,
                            DownloadUrl = downloadUrl,
                            SourceUrl = GetString(metadata, "html_url"),
                            PreviewUrl = GetNestedString(metadata, "owner", "avatar_url"),
                            Compatibility = DescribeCompatibility(assetName),
                            StatusMessage =
                                "GitHub release asset. Forrest will stage, inspect, back up, and record installed files.",
                            SizeBytes = GetInt64(asset, "size"),
                            DownloadCount = GetInt64(asset, "download_count"),
                            ViewCount = GetInt64(metadata, "watchers_count"),
                            LikeCount = GetInt64(metadata, "stargazers_count"),
                            PublishedAt = ParseDate(GetString(release, "published_at")),
                            UpdatedAt = ParseDate(GetString(metadata, "updated_at")),
                            RestartRequired = RequiresRestart(assetName),
                            TrustedSource = false,
                            Installable = true,
                            ServerCompatible = IsLikelyServerCompatible(
                                assetName,
                                GetString(metadata, "description")),
                            Resolver = StoreResolver.Direct
                        };

                        results.Add(Cache(item));
                    }
                }
            }

            if (results.Count == 0)
                results.Add(Cache(CreateGitHubSourceOnly(metadata, owner, repository)));

            return results;
        }
        finally
        {
            metadataDocument?.Dispose();
        }
    }

    private static StoreDownload CreateGitHubSourceOnly(
        JsonElement metadata,
        string owner,
        string repository)
    {
        var branch = FirstNonEmpty(GetString(metadata, "default_branch"), "main");
        return new StoreDownload
        {
            Source = "GitHub",
            Name = FirstNonEmpty(GetString(metadata, "name"), repository),
            AssetType = "Source Project",
            Version = $"{branch} source",
            Description = StripHtml(GetString(metadata, "description")),
            Author = FirstNonEmpty(
                GetNestedString(metadata, "owner", "login"),
                owner),
            Category = string.Join(", ", ReadStringArray(metadata, "topics")),
            AssetName = $"{repository}-{branch}-source.zip",
            DownloadUrl = $"https://codeload.github.com/{owner}/{repository}/zip/refs/heads/{Uri.EscapeDataString(branch)}",
            SourceUrl = FirstNonEmpty(
                GetString(metadata, "html_url"),
                $"https://github.com/{owner}/{repository}"),
            PreviewUrl = GetNestedString(metadata, "owner", "avatar_url"),
            Compatibility = "Source repository · Forrest will inspect and compile SourcePawn when possible",
            StatusMessage =
                "No packaged release was published. Forrest will download the repository source, identify TF2/SourceMod files, and compile SourcePawn plugins when spcomp is available.",
            LikeCount = GetInt64(metadata, "stargazers_count"),
            ViewCount = GetInt64(metadata, "watchers_count"),
            UpdatedAt = ParseDate(GetString(metadata, "updated_at")),
            Installable = true,
            ServerCompatible = true,
            TrustedSource = false,
            Resolver = StoreResolver.Direct
        };
    }

    private async Task<List<ContentStoreItemModel>> BrowseGameBananaAsync(
        string assetType,
        string sort,
        string query,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        try
        {
            var current = await BrowseGameBananaV11Async(
                assetType,
                sort,
                query,
                page,
                pageSize,
                cancellationToken);

            if (current.Count > 0)
                return current;

            await _log.WriteAsync(
                "Content Store",
                "GameBanana apiv11 returned no matching rows; trying the legacy Core API fallback.",
                "Warning");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await _log.WriteAsync(
                "Content Store",
                $"GameBanana apiv11 browsing failed; trying the legacy Core API fallback: {ex.Message}",
                "Warning");
        }

        return await BrowseGameBananaLegacyAsync(
            assetType,
            sort,
            query,
            page,
            pageSize,
            cancellationToken);
    }

    private async Task<List<ContentStoreItemModel>> BrowseGameBananaV11Async(
        string assetType,
        string sort,
        string query,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var modelTypes = GameBananaV11ModelTypes(assetType);
        var results = new ConcurrentBag<ContentStoreItemModel>();
        using var gate = new SemaphoreSlim(6, 6);

        foreach (var modelType in modelTypes)
        {
            var records = await LoadGameBananaV11IndexAsync(
                modelType,
                assetType,
                sort,
                query,
                page,
                pageSize,
                cancellationToken);

            var tasks = records.Select(async record =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    var loaded = await LoadGameBananaV11RecordAsync(
                        modelType,
                        assetType,
                        record,
                        cancellationToken);

                    foreach (var item in loaded)
                        results.Add(item);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var itemId = GetInt64(record, "_idRow");
                    await _log.WriteAsync(
                        "Content Store",
                        $"GameBanana apiv11 {modelType} {itemId} could not be inspected: {ex.Message}",
                        "Warning");

                    var fallback = CreateGameBananaV11BrowseOnlyItem(
                        modelType,
                        assetType,
                        record,
                        "GameBanana returned the listing, but its downloadable file metadata could not be read.");
                    if (fallback is not null)
                        results.Add(fallback);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks);
        }

        var list = results
            .GroupBy(
                item => $"{item.SourceUrl}|{item.AssetName}",
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        SortItems(list, sort);
        return list;
    }

    private async Task<IReadOnlyList<JsonElement>> LoadGameBananaV11IndexAsync(
        string modelType,
        string assetType,
        string sort,
        string query,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var isMapBrowse =
            assetType.Equals("Maps", StringComparison.OrdinalIgnoreCase) &&
            modelType.Equals("Mod", StringComparison.OrdinalIgnoreCase);

        var primary = await RequestGameBananaV11IndexAsync(
            modelType,
            sort,
            query,
            page,
            pageSize,
            isMapBrowse ? Tf2GameBananaMapsCategoryId : null,
            cancellationToken);

        // A category-filtered apiv11 result is already scoped to the selected
        // TF2 map category. Do not reject it based on the leaf category name:
        // map records commonly report categories such as "Payload" or
        // "Control Points" rather than a value containing the word "Map".
        var matched = primary
            .Where(record => IsTf2GameBananaRecord(record))
            .ToList();

        if (!isMapBrowse || matched.Count > 0)
        {
            return matched
                .Take(Math.Clamp(pageSize + 8, 12, 50))
                .ToArray();
        }

        await _log.WriteAsync(
            "Content Store",
            "The TF2 Maps root category returned no rows; checking its current map-mode categories.",
            "Warning");

        foreach (var categoryId in Tf2GameBananaMapCategoryIds
                     .Where(id => id != Tf2GameBananaMapsCategoryId))
        {
            var categoryRecords = await RequestGameBananaV11IndexAsync(
                modelType,
                sort,
                query,
                page,
                Math.Clamp(Math.Max(8, pageSize / 2), 8, 24),
                categoryId,
                cancellationToken);

            matched.AddRange(categoryRecords
                .Where(record => IsTf2GameBananaRecord(record)));

            if (matched.Count >= pageSize + 8)
                break;
        }

        return matched
            .GroupBy(record => GetInt64(record, "_idRow"))
            .Where(group => group.Key > 0)
            .Select(group => group.First())
            .Take(Math.Clamp(pageSize + 8, 12, 50))
            .ToArray();
    }

    private async Task<IReadOnlyList<JsonElement>> RequestGameBananaV11IndexAsync(
        string modelType,
        string sort,
        string query,
        int page,
        int pageSize,
        int? categoryId,
        CancellationToken cancellationToken)
    {
        var parameters = new List<string>
        {
            $"_nPage={Math.Clamp(page, 1, 100)}",
            $"_nPerpage={Math.Clamp(Math.Max(pageSize, 12), 12, 50)}",
            $"_sSort={Uri.EscapeDataString(GameBananaV11Sort(sort))}"
        };

        // GameBanana's current Index API is most reliable when one primary
        // scope filter is supplied. A map category ID is globally unique, so
        // use the category by itself; otherwise browse the whole TF2 game.
        if (categoryId is > 0)
        {
            parameters.Add(
                $"_aFilters%5BGeneric_Category%5D={categoryId.Value}");
        }
        else
        {
            parameters.Add(
                $"_aFilters%5BGeneric_Game%5D={Tf2GameBananaId}");
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            parameters.Add(
                $"_aFilters%5BGeneric_Name%5D={Uri.EscapeDataString(query.Trim())}");
        }

        var url =
            $"https://gamebanana.com/apiv11/{Uri.EscapeDataString(modelType)}/Index?" +
            string.Join("&", parameters);

        using var response = await _http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken);

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return Array.Empty<JsonElement>();

        if (GetString(root, "_sErrorCode").Length > 0)
        {
            throw new InvalidOperationException(
                FirstNonEmpty(
                    GetString(root, "_sErrorMessage"),
                    GetString(root, "_sErrorCode"),
                    "GameBanana apiv11 returned an error."));
        }

        if (!root.TryGetProperty("_aRecords", out var records) ||
            records.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<JsonElement>();
        }

        return records.EnumerateArray()
            .Where(record => record.ValueKind == JsonValueKind.Object)
            .Select(record => record.Clone())
            .ToArray();
    }

    private async Task<List<ContentStoreItemModel>> LoadGameBananaV11RecordAsync(
        string modelType,
        string assetType,
        JsonElement record,
        CancellationToken cancellationToken)
    {
        var itemId = GetInt64(record, "_idRow");
        if (itemId <= 0)
            return new List<ContentStoreItemModel>();

        var properties = string.Join(",", new[]
        {
            "_idRow",
            "_sName",
            "_sProfileUrl",
            "_sVersion",
            "_sText",
            "_tsDateAdded",
            "_tsDateModified",
            "_aSubmitter",
            "_aGame",
            "_aRootCategory",
            "_nViewCount",
            "_nLikeCount",
            "_nPostCount",
            "_bIsObsolete",
            "_aFiles",
            "_aPreviewMedia"
        });

        var url =
            $"https://gamebanana.com/apiv11/{Uri.EscapeDataString(modelType)}/{itemId}" +
            $"?_csvProperties={Uri.EscapeDataString(properties)}";

        JsonElement detail = default;
        try
        {
            using var response = await _http.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream =
                await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: cancellationToken);
            detail = document.RootElement.Clone();
        }
        catch (Exception ex)
        {
            await _log.WriteAsync(
                "Content Store",
                $"GameBanana detail request failed for {modelType} {itemId}: {ex.Message}",
                "Warning");
        }

        var metadata = detail.ValueKind == JsonValueKind.Object
            ? detail
            : record;

        var name = FirstNonEmpty(
            GetString(metadata, "_sName"),
            GetString(record, "_sName"),
            $"{modelType} {itemId}");
        var sourceUrl = FirstNonEmpty(
            GetString(metadata, "_sProfileUrl"),
            GetString(record, "_sProfileUrl"),
            GameBananaV11SourceUrl(modelType, itemId));
        var version = FirstNonEmpty(
            GetString(metadata, "_sVersion"),
            GetString(record, "_sVersion"));
        var description = StripHtml(FirstNonEmpty(
            GetString(metadata, "_sText"),
            GetString(metadata, "_sDescription"),
            GetString(record, "_sText"),
            GetString(record, "_sDescription")));
        var author = FirstNonEmpty(
            GetNestedString(metadata, "_aSubmitter", "_sName"),
            GetNestedString(record, "_aSubmitter", "_sName"),
            "Unknown publisher");
        var category = FirstNonEmpty(
            GetNestedString(metadata, "_aRootCategory", "_sName"),
            GetNestedString(record, "_aRootCategory", "_sName"),
            assetType.Equals("Maps", StringComparison.OrdinalIgnoreCase)
                ? "Maps"
                : modelType);
        var previewUrl = FirstNonEmpty(
            GetGameBananaV11PreviewUrl(metadata),
            GetGameBananaV11PreviewUrl(record));
        var publishedAt = ParseFlexibleDate(GetValueByCandidates(
            metadata,
            "_tsDateAdded"));
        var updatedAt = ParseFlexibleDate(GetValueByCandidates(
            metadata,
            "_tsDateUpdated",
            "_tsDateModified"));

        var files = EnumerateGameBananaV11Files(metadata).ToArray();
        var results = new List<ContentStoreItemModel>();
        foreach (var file in files)
        {
            var assetName = FirstNonEmpty(
                GetString(file, "_sFile"),
                GetString(file, "name"));
            var downloadUrl = FirstNonEmpty(
                GetString(file, "_sDownloadUrl"),
                GetString(file, "url"));

            if (!TryNormalizeGameBananaDownloadUrl(downloadUrl, out var normalizedUrl))
                continue;

            if (string.IsNullOrWhiteSpace(assetName))
                assetName = Path.GetFileName(new Uri(normalizedUrl).LocalPath);

            var extension = Path.GetExtension(assetName);
            var supported = SupportedExtensions.Contains(extension);
            var browseableArchive = BrowsableArchiveExtensions.Contains(extension);
            if (!supported && !browseableArchive)
                continue;

            var isMap = assetType.Equals("Maps", StringComparison.OrdinalIgnoreCase) ||
                        IsGameBananaMapRecord(metadata) ||
                        Path.GetExtension(assetName).Equals(
                            ".bsp",
                            StringComparison.OrdinalIgnoreCase);
            var status = supported
                ? "GameBanana package. Forrest will stage, inspect, back up, and record installed files."
                : $"This package uses the {extension.ToUpperInvariant()} archive format. It is visible for browsing, but this Forrest build cannot extract it automatically.";

            results.Add(Cache(new StoreDownload
            {
                Source = "GameBanana",
                Name = name,
                AssetType = isMap
                    ? "Map"
                    : GameBananaV11AssetType(modelType, assetName, category),
                Version = FirstNonEmpty(
                    version,
                    updatedAt?.ToString("yyyy-MM-dd") ?? string.Empty),
                Description = description,
                Author = author,
                Category = category,
                GameMode = DetectGameMode(name, category),
                AssetName = assetName,
                DownloadUrl = normalizedUrl,
                SourceUrl = sourceUrl,
                PreviewUrl = previewUrl,
                Compatibility = isMap
                    ? "TF2 server map package · contents are validated before installation"
                    : "TF2 community package · server compatibility is inferred from package type",
                StatusMessage = status,
                SizeBytes = FirstPositive(
                    GetInt64(file, "_nFilesize"),
                    GetInt64(file, "size")),
                DownloadCount = FirstPositive(
                    GetInt64(metadata, "_nDownloadCount"),
                    GetInt64(record, "_nDownloadCount")),
                ViewCount = FirstPositive(
                    GetInt64(metadata, "_nViewCount"),
                    GetInt64(record, "_nViewCount")),
                LikeCount = FirstPositive(
                    GetInt64(metadata, "_nLikeCount"),
                    GetInt64(record, "_nLikeCount")),
                PublishedAt = publishedAt,
                UpdatedAt = updatedAt,
                RestartRequired = RequiresRestart(assetName),
                TrustedSource = false,
                Installable = supported,
                ServerCompatible = isMap || IsLikelyServerCompatible(
                    assetName,
                    category),
                Resolver = StoreResolver.Direct
            }));
        }

        if (results.Count == 0)
        {
            var browseOnly = CreateGameBananaV11BrowseOnlyItem(
                modelType,
                assetType,
                metadata,
                "GameBanana returned the submission, but no supported direct package file was exposed.");
            if (browseOnly is not null)
                results.Add(browseOnly);
        }

        return results;
    }

    private ContentStoreItemModel? CreateGameBananaV11BrowseOnlyItem(
        string modelType,
        string assetType,
        JsonElement record,
        string status)
    {
        var itemId = GetInt64(record, "_idRow");
        if (itemId <= 0)
            return null;

        var name = FirstNonEmpty(
            GetString(record, "_sName"),
            $"{modelType} {itemId}");
        var category = FirstNonEmpty(
            GetNestedString(record, "_aRootCategory", "_sName"),
            assetType.Equals("Maps", StringComparison.OrdinalIgnoreCase)
                ? "Maps"
                : modelType);
        var isMap = assetType.Equals("Maps", StringComparison.OrdinalIgnoreCase) ||
                    IsGameBananaMapRecord(record);

        return Cache(new StoreDownload
        {
            Source = "GameBanana",
            Name = name,
            AssetType = isMap
                ? "Map"
                : GameBananaV11AssetType(modelType, string.Empty, category),
            Version = GetString(record, "_sVersion"),
            Description = StripHtml(FirstNonEmpty(
                GetString(record, "_sText"),
                GetString(record, "_sDescription"))),
            Author = FirstNonEmpty(
                GetNestedString(record, "_aSubmitter", "_sName"),
                "Unknown publisher"),
            Category = category,
            GameMode = DetectGameMode(name, category),
            AssetName = "Open source page for downloads",
            SourceUrl = FirstNonEmpty(
                GetString(record, "_sProfileUrl"),
                GameBananaV11SourceUrl(modelType, itemId)),
            PreviewUrl = GetGameBananaV11PreviewUrl(record),
            Compatibility = isMap
                ? "TF2 map submission"
                : "TF2 community submission",
            StatusMessage = status,
            DownloadCount = GetInt64(record, "_nDownloadCount"),
            ViewCount = GetInt64(record, "_nViewCount"),
            LikeCount = GetInt64(record, "_nLikeCount"),
            PublishedAt = ParseFlexibleDate(GetValueByCandidates(
                record,
                "_tsDateAdded")),
            UpdatedAt = ParseFlexibleDate(GetValueByCandidates(
                record,
                "_tsDateUpdated",
                "_tsDateModified")),
            RestartRequired = false,
            TrustedSource = false,
            Installable = false,
            ServerCompatible = isMap
        });
    }

    private static IEnumerable<JsonElement> EnumerateGameBananaV11Files(
        JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("_aFiles", out var files))
        {
            yield break;
        }

        if (files.ValueKind == JsonValueKind.Array)
        {
            foreach (var file in files.EnumerateArray())
            {
                if (file.ValueKind == JsonValueKind.Object)
                    yield return file;
            }
            yield break;
        }

        if (files.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in files.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Object)
                    yield return property.Value;
            }
        }
    }

    private static string GetGameBananaV11PreviewUrl(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("_aPreviewMedia", out var preview) ||
            preview.ValueKind != JsonValueKind.Object ||
            !preview.TryGetProperty("_aImages", out var images) ||
            images.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        foreach (var image in images.EnumerateArray())
        {
            if (image.ValueKind != JsonValueKind.Object)
                continue;

            var baseUrl = GetString(image, "_sBaseUrl").TrimEnd('/');
            var file = FirstNonEmpty(
                GetString(image, "_sFile530"),
                GetString(image, "_sFile220"),
                GetString(image, "_sFile100"),
                GetString(image, "_sFile"));

            if (!string.IsNullOrWhiteSpace(baseUrl) &&
                !string.IsNullOrWhiteSpace(file))
            {
                return $"{baseUrl}/{file.TrimStart('/')}";
            }
        }

        return string.Empty;
    }

    private static bool IsTf2GameBananaRecord(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object)
            return false;

        if (!record.TryGetProperty("_aGame", out var game) ||
            game.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        var gameId = GetInt64(game, "_idRow");
        var gameName = GetString(game, "_sName");
        return gameId == Tf2GameBananaId ||
               gameName.Contains(
                   "Team Fortress 2",
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGameBananaMapRecord(JsonElement record)
    {
        var category = FirstNonEmpty(
            GetNestedString(record, "_aRootCategory", "_sName"),
            GetString(record, "_sSingularTitle"));
        var name = GetString(record, "_sName");
        var profile = GetString(record, "_sProfileUrl");
        var text = $"{category} {name} {profile}";

        return category.Contains("Map", StringComparison.OrdinalIgnoreCase) ||
               profile.Contains("/maps/", StringComparison.OrdinalIgnoreCase) ||
               Regex.IsMatch(
                   text,
                   @"\b(?:cp|ctf|pl|plr|koth|arena|mvm|trade|jump|dm|sd|pd|rd)_",
                   RegexOptions.IgnoreCase);
    }

    private static string GameBananaV11Sort(string sort) => sort switch
    {
        "Newest" => "Generic_Newest",
        "Most Downloaded" => "Generic_MostDownloaded",
        "Most Popular" => "Generic_MostLiked",
        "Name A-Z" => "Generic_Alphabetically",
        _ => "Generic_LatestUpdated"
    };

    private static string[] GameBananaV11ModelTypes(string assetType) =>
        assetType switch
        {
            "Maps" => new[] { "Mod" },
            "Sounds" => new[] { "Sound" },
            "Scripts" => new[] { "Script" },
            "Tools" => new[] { "Tool" },
            "VPK / Game Files" => new[] { "Mod" },
            _ => new[] { "Mod", "Sound", "Script", "Tool" }
        };

    private static string GameBananaV11AssetType(
        string modelType,
        string assetName,
        string category) =>
        modelType.ToLowerInvariant() switch
        {
            "sound" => "Sound Package",
            "script" => "Script / Config",
            "tool" => "Tool",
            _ => DetectAssetType(assetName, category)
        };

    private static string GameBananaV11SourceUrl(
        string modelType,
        long itemId) =>
        modelType.ToLowerInvariant() switch
        {
            "sound" => $"https://gamebanana.com/sounds/{itemId}",
            "script" => $"https://gamebanana.com/scripts/{itemId}",
            "tool" => $"https://gamebanana.com/tools/{itemId}",
            _ => $"https://gamebanana.com/mods/{itemId}"
        };

    private static long FirstPositive(params long[] values) =>
        values.FirstOrDefault(value => value > 0);

    private async Task<List<ContentStoreItemModel>> BrowseGameBananaLegacyAsync(
        string assetType,
        string sort,
        string query,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var itemTypes = GameBananaItemTypes(assetType);
        var targets = new List<(string Type, int Id)>();

        foreach (var itemType in itemTypes)
        {
            IReadOnlyList<int> ids;
            if (!string.IsNullOrWhiteSpace(query))
            {
                var likeUrl =
                    "https://api.gamebanana.com/Core/List/Like" +
                    $"?itemtype={Uri.EscapeDataString(itemType)}" +
                    "&field=name&match=" +
                    Uri.EscapeDataString(query) +
                    "&format=json_min";

                ids = await LoadGameBananaIdsAsync(
                    likeUrl,
                    cancellationToken);
            }
            else
            {
                var newUrl =
                    "https://api.gamebanana.com/Core/List/New" +
                    $"?itemtype={Uri.EscapeDataString(itemType)}" +
                    $"&gameid={Tf2GameBananaId}" +
                    $"&page={page}" +
                    "&include_updated=1&format=json_min";

                ids = await LoadGameBananaIdsAsync(
                    newUrl,
                    cancellationToken);
            }

            targets.AddRange(
                ids.Take(Math.Max(4, pageSize / itemTypes.Count))
                    .Select(id => (itemType, id)));
        }

        var uniqueTargets = targets
            .Where(x => x.Id > 0)
            .Distinct()
            .Take(Math.Clamp(pageSize + 8, 12, 36))
            .ToArray();

        var results = new ConcurrentBag<ContentStoreItemModel>();
        using var gate = new SemaphoreSlim(5, 5);

        var tasks = uniqueTargets.Select(async target =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var loaded = await LoadGameBananaItemAsync(
                    target.Type,
                    target.Id,
                    cancellationToken);

                foreach (var item in loaded)
                    results.Add(item);
            }
            catch (Exception ex)
            {
                await _log.WriteAsync(
                    "Content Store",
                    $"GameBanana {target.Type} {target.Id} could not be inspected: {ex.Message}",
                    "Warning");
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        var list = results.ToList();
        SortItems(list, sort);
        return list;
    }

    private async Task<IReadOnlyList<int>> LoadGameBananaIdsAsync(
        string url,
        CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken);

        return ExtractGameBananaIds(document.RootElement)
            .Where(id => id > 0 && id != Tf2GameBananaId)
            .Distinct()
            .Take(40)
            .ToArray();
    }

    private async Task<List<ContentStoreItemModel>> LoadGameBananaItemAsync(
        string itemType,
        int itemId,
        CancellationToken cancellationToken)
    {
        var root = await LoadGameBananaDataAsync(
            itemType,
            itemId,
            cancellationToken);

        if (root.ValueKind != JsonValueKind.Object ||
            HasGameBananaError(root))
        {
            return [];
        }

        var name = GetStringByCandidates(root, "name", "_sName", "sName");
        var description = StripHtml(GetStringByCandidates(
            root,
            "description",
            "text",
            "_sDescription",
            "sDescription"));
        var author = FirstNonEmpty(
            GetStringByCandidates(
                root,
                "Owner().name",
                "ownername",
                "creator",
                "authors"),
            "Unknown publisher");
        var category = FirstNonEmpty(
            GetStringByCandidates(
                root,
                "Category().name",
                "RootCategory().name",
                "category",
                "_sCategory"),
            itemType);
        var sourceUrl = GetStringByCandidates(
            root,
            "Url().sProfileUrl()",
            "Url().sProfileUrl",
            "sProfileUrl",
            "profileUrl",
            "profile_url");
        var itemDownloadPage = GetStringByCandidates(
            root,
            "Url().sDownloadUrl()",
            "Url().sDownloadUrl",
            "sDownloadUrl",
            "downloadPage",
            "download_page");
        var previewUrl = GetStringByCandidates(
            root,
            "Preview().sStructuredDataFullsizeUrl()",
            "Preview().sStructuredDataFullsizeUrl",
            "Preview().sSubFeedImageUrl()",
            "Preview().sSubFeedImageUrl",
            "sStructuredDataFullsizeUrl",
            "sSubFeedImageUrl",
            "previewUrl",
            "preview_url");

        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            sourceUrl = itemType.ToLowerInvariant() switch
            {
                "map" => $"https://gamebanana.com/maps/{itemId}",
                "tool" => $"https://gamebanana.com/tools/{itemId}",
                "script" => $"https://gamebanana.com/scripts/{itemId}",
                "sound" => $"https://gamebanana.com/sounds/{itemId}",
                _ => $"https://gamebanana.com/mods/{itemId}"
            };
        }

        var updatedAt = ParseFlexibleDate(GetValueByCandidates(
            root,
            "udate",
            "mdate",
            "_tsDateUpdated",
            "dateUpdated"));
        var publishedAt = ParseFlexibleDate(GetValueByCandidates(
            root,
            "date",
            "_tsDateAdded",
            "dateAdded"));

        var gameName = GetStringByCandidates(
            root,
            "Game().name",
            "gameName",
            "_sGameName");
        if (!string.IsNullOrWhiteSpace(gameName) &&
            !gameName.Contains("Team Fortress 2", StringComparison.OrdinalIgnoreCase) &&
            !gameName.Equals("TF2", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var results = new List<ContentStoreItemModel>();
        foreach (var file in EnumerateGameBananaFiles(root))
        {
            var downloadUrl = GetStringByCandidates(
                file,
                "_sDownloadUrl",
                "sDownloadUrl",
                "downloadUrl",
                "download_url",
                "download");
            var assetName = GetStringByCandidates(
                file,
                "_sFile",
                "sFile",
                "fileName",
                "filename",
                "file");

            if (!TryNormalizeGameBananaDownloadUrl(downloadUrl, out var normalizedUrl))
                continue;

            if (string.IsNullOrWhiteSpace(assetName))
                assetName = Path.GetFileName(new Uri(normalizedUrl).LocalPath);

            var extension = Path.GetExtension(assetName);
            var supported = SupportedExtensions.Contains(extension);
            var browseableArchive = BrowsableArchiveExtensions.Contains(extension);
            if (!supported && !browseableArchive)
                continue;

            var isMap = itemType.Equals("Map", StringComparison.OrdinalIgnoreCase);
            var installable = supported;
            var status = installable
                ? "Community package. Forrest will stage, inspect, back up, and record installed files."
                : $"This package uses the {extension.ToUpperInvariant()} archive format. It is shown for browsing, but this Forrest build cannot extract that format automatically yet.";

            var storeItem = new StoreDownload
            {
                Source = "GameBanana",
                Name = string.IsNullOrWhiteSpace(name)
                    ? $"{itemType} {itemId}"
                    : name,
                AssetType = GameBananaAssetType(itemType, assetName, category),
                Version = FirstNonEmpty(
                    GetStringByCandidates(root, "version", "_sVersion"),
                    updatedAt?.ToString("yyyy-MM-dd") ?? string.Empty),
                Description = description,
                Author = author,
                Category = category,
                GameMode = DetectGameMode(name, category),
                AssetName = assetName,
                DownloadUrl = normalizedUrl,
                SourceUrl = sourceUrl,
                PreviewUrl = previewUrl,
                Compatibility = isMap
                    ? "TF2 server map package · package contents are validated before installation"
                    : "TF2 · GameBanana community package · server compatibility is inferred from package type",
                StatusMessage = status,
                SizeBytes = GetInt64ByCandidates(
                    file,
                    "_nFilesize",
                    "nFilesize",
                    "fileSize",
                    "filesize",
                    "size"),
                DownloadCount = GetInt64ByCandidates(
                    root,
                    "downloads",
                    "_nDownloadCount",
                    "downloadCount"),
                ViewCount = GetInt64ByCandidates(
                    root,
                    "views",
                    "_nViewCount",
                    "viewCount"),
                LikeCount = GetInt64ByCandidates(
                    root,
                    "likes",
                    "_nLikeCount",
                    "likeCount"),
                Rating = GetDoubleByCandidates(
                    root,
                    "rating",
                    "cumulative_rating",
                    "_nRating",
                    "score"),
                PublishedAt = publishedAt,
                UpdatedAt = updatedAt,
                RestartRequired = RequiresRestart(assetName),
                TrustedSource = false,
                Installable = installable,
                ServerCompatible = isMap || IsLikelyServerCompatible(
                    assetName,
                    category),
                Resolver = StoreResolver.Direct
            };

            results.Add(Cache(storeItem));
        }

        if (results.Count == 0)
        {
            results.Add(Cache(new StoreDownload
            {
                Source = "GameBanana",
                Name = string.IsNullOrWhiteSpace(name)
                    ? $"{itemType} {itemId}"
                    : name,
                AssetType = GameBananaAssetType(itemType, string.Empty, category),
                Version = updatedAt?.ToString("yyyy-MM-dd") ?? string.Empty,
                Description = description,
                Author = author,
                Category = category,
                GameMode = DetectGameMode(name, category),
                AssetName = "No supported direct file exposed",
                SourceUrl = sourceUrl,
                PreviewUrl = previewUrl,
                Compatibility = itemType.Equals("Map", StringComparison.OrdinalIgnoreCase)
                    ? "TF2 map submission · direct package metadata was not exposed by GameBanana"
                    : "TF2 community submission · direct package metadata was not exposed by GameBanana",
                StatusMessage = string.IsNullOrWhiteSpace(itemDownloadPage)
                    ? "GameBanana returned the submission but did not expose a supported direct file. Open the source page to review its downloads."
                    : $"GameBanana returned the submission but not a direct file URL. Download page: {itemDownloadPage}",
                DownloadCount = GetInt64ByCandidates(root, "downloads", "_nDownloadCount", "downloadCount"),
                ViewCount = GetInt64ByCandidates(root, "views", "_nViewCount", "viewCount"),
                LikeCount = GetInt64ByCandidates(root, "likes", "_nLikeCount", "likeCount"),
                PublishedAt = publishedAt,
                UpdatedAt = updatedAt,
                RestartRequired = false,
                TrustedSource = false,
                Installable = false,
                ServerCompatible = itemType.Equals("Map", StringComparison.OrdinalIgnoreCase)
            }));
        }

        return results;
    }

    private async Task<JsonElement> LoadGameBananaDataAsync(
        string itemType,
        int itemId,
        CancellationToken cancellationToken)
    {
        var allowed = await LoadGameBananaAllowedFieldsAsync(
            itemType,
            cancellationToken);

        var desired = new[]
        {
            "name",
            "description",
            "text",
            "version",
            "Files().aFiles()",
            "Url().sProfileUrl()",
            "Url().sDownloadUrl()",
            "Preview().sStructuredDataFullsizeUrl()",
            "Preview().sSubFeedImageUrl()",
            "Owner().name",
            "creator",
            "authors",
            "Category().name",
            "RootCategory().name",
            "Game().name",
            "date",
            "udate",
            "mdate",
            "downloads",
            "views",
            "likes",
            "rating",
            "cumulative_rating"
        };

        var fields = allowed.Length == 0
            ? desired
            : desired.Where(field => allowed.Contains(
                    field,
                    StringComparer.OrdinalIgnoreCase))
                .ToArray();

        if (!fields.Contains("name", StringComparer.OrdinalIgnoreCase))
            fields = ["name", .. fields];
        if (!fields.Contains("Files().aFiles()", StringComparer.OrdinalIgnoreCase))
            fields = [.. fields, "Files().aFiles()"];

        var attempts = new List<string[]>
        {
            fields.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            new[] { "name", "Files().aFiles()", "Url().sProfileUrl()" },
            new[] { "name", "Files().aFiles()" }
        };

        foreach (var attempt in attempts
                     .Where(candidate => candidate.Length > 0)
                     .Distinct(new StringArrayComparer()))
        {
            var result = await RequestGameBananaItemDataAsync(
                itemType,
                itemId,
                attempt,
                cancellationToken);

            if (result.ValueKind == JsonValueKind.Object &&
                !HasGameBananaError(result))
            {
                return result;
            }
        }

        return default;
    }

    private async Task<string[]> LoadGameBananaAllowedFieldsAsync(
        string itemType,
        CancellationToken cancellationToken)
    {
        if (_gameBananaAllowedFields.TryGetValue(itemType, out var cached))
            return cached;

        try
        {
            var url =
                "https://api.gamebanana.com/Core/Item/Data/AllowedFields" +
                $"?itemtype={Uri.EscapeDataString(itemType)}" +
                "&format=json_min";

            using var response = await _http.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var stream =
                await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: cancellationToken);

            var fields = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray()
                    .Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString() ?? string.Empty)
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                : [];

            _gameBananaAllowedFields[itemType] = fields;
            return fields;
        }
        catch (Exception ex)
        {
            await _log.WriteAsync(
                "Content Store",
                $"GameBanana allowed-fields discovery failed for {itemType}: {ex.Message}",
                "Warning");
            _gameBananaAllowedFields[itemType] = [];
            return [];
        }
    }

    private async Task<JsonElement> RequestGameBananaItemDataAsync(
        string itemType,
        int itemId,
        IReadOnlyCollection<string> fields,
        CancellationToken cancellationToken)
    {
        var url =
            "https://api.gamebanana.com/Core/Item/Data" +
            $"?itemtype={Uri.EscapeDataString(itemType)}" +
            $"&itemid={itemId}" +
            $"&fields={Uri.EscapeDataString(string.Join(",", fields))}" +
            "&return_keys=1&format=json_min";

        using var response = await _http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken);

        return document.RootElement.Clone();
    }

    private static bool TryNormalizeGameBananaDownloadUrl(
        string value,
        out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        value = value.Trim();
        if (value.StartsWith("//", StringComparison.Ordinal))
            value = "https:" + value;
        else if (value.StartsWith("/", StringComparison.Ordinal))
            value = "https://gamebanana.com" + value;
        else if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            value = "https://" + value[7..];

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        normalized = uri.ToString();
        return true;
    }

    private async Task<List<ContentStoreItemModel>> BrowseWorkshopAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var match = WorkshopIdRegex.Match(query);
        if (!match.Success ||
            !long.TryParse(match.Groups["id"].Value, out var id) ||
            id <= 0)
        {
            return [];
        }

        var childIds = await TryGetWorkshopCollectionChildrenAsync(
            id,
            cancellationToken);

        long[] ids = childIds.Count > 0
            ? childIds.Take(50).ToArray()
            : [id];

        return await LoadWorkshopDetailsAsync(ids, cancellationToken);
    }

    private async Task<List<long>> TryGetWorkshopCollectionChildrenAsync(
        long collectionId,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["collectioncount"] = "1",
                ["publishedfileids[0]"] = collectionId.ToString()
            });

        using var response = await _http.PostAsync(
            "https://api.steampowered.com/ISteamRemoteStorage/GetCollectionDetails/v1/",
            content,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
            return [];

        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken));

        if (!document.RootElement.TryGetProperty("response", out var responseElement) ||
            !responseElement.TryGetProperty("collectiondetails", out var details) ||
            details.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var first = details.EnumerateArray().FirstOrDefault();
        if (first.ValueKind != JsonValueKind.Object ||
            !first.TryGetProperty("children", out var children) ||
            children.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return children.EnumerateArray()
            .Select(child => GetInt64(child, "publishedfileid"))
            .Where(value => value > 0)
            .ToList();
    }

    private async Task<List<ContentStoreItemModel>> LoadWorkshopDetailsAsync(
        IReadOnlyList<long> ids,
        CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>
        {
            ["itemcount"] = ids.Count.ToString()
        };

        for (var index = 0; index < ids.Count; index++)
            values[$"publishedfileids[{index}]"] = ids[index].ToString();

        using var content = new FormUrlEncodedContent(values);
        using var response = await _http.PostAsync(
            "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/",
            content,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken));

        if (!document.RootElement.TryGetProperty("response", out var responseElement) ||
            !responseElement.TryGetProperty("publishedfiledetails", out var details) ||
            details.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var results = new List<ContentStoreItemModel>();
        foreach (var detail in details.EnumerateArray())
        {
            if (GetInt64(detail, "result") != 1)
                continue;

            var workshopId = GetInt64(detail, "publishedfileid");
            var item = new StoreDownload
            {
                Source = "Steam Workshop",
                Name = FirstNonEmpty(
                    GetString(detail, "title"),
                    $"Workshop Item {workshopId}"),
                AssetType = "Workshop Item",
                Version = GetString(detail, "time_updated"),
                Description = StripHtml(GetString(detail, "description")),
                Author = GetString(detail, "creator"),
                Category = "Steam Workshop",
                AssetName = GetString(detail, "filename"),
                SourceUrl =
                    $"https://steamcommunity.com/sharedfiles/filedetails/?id={workshopId}",
                PreviewUrl = GetString(detail, "preview_url"),
                Compatibility =
                    "TF2 Workshop · installation depends on anonymous SteamCMD workshop download permission",
                StatusMessage =
                    "Steam Workshop metadata resolved. Forrest will ask SteamCMD to download the item and then import supported TF2 files.",
                SizeBytes = GetInt64(detail, "file_size"),
                ViewCount = GetInt64(detail, "views"),
                LikeCount = GetInt64(detail, "favorited"),
                PublishedAt = UnixDate(GetInt64(detail, "time_created")),
                UpdatedAt = UnixDate(GetInt64(detail, "time_updated")),
                RestartRequired = false,
                TrustedSource = false,
                Installable = true,
                ServerCompatible = true,
                InstallMode = StoreInstallMode.Workshop,
                WorkshopId = workshopId
            };

            results.Add(Cache(item));
        }

        return results;
    }

    private async Task<List<ContentStoreItemModel>> BrowseDirectUrlAsync(
        string query,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        if (!Uri.TryCreate(query, UriKind.Absolute, out var requestedUri) ||
            requestedUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException(
                "Direct packages require a complete HTTPS URL.");
        }

        HttpResponseMessage? response = null;
        try
        {
            using (var head = new HttpRequestMessage(
                       HttpMethod.Head,
                       requestedUri))
            {
                response = await _http.SendAsync(
                    head,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                response = await _http.GetAsync(
                    requestedUri,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }

            response.EnsureSuccessStatusCode();

            var finalUri = response.RequestMessage?.RequestUri ?? requestedUri;
            var assetName =
                response.Content.Headers.ContentDisposition?.FileNameStar ??
                response.Content.Headers.ContentDisposition?.FileName ??
                Path.GetFileName(finalUri.LocalPath);
            assetName = (assetName ?? string.Empty).Trim().Trim('"');

            if (!SupportedExtensions.Contains(Path.GetExtension(assetName)))
            {
                throw new InvalidDataException(
                    "The direct URL must provide ZIP, BSP, VPK, SMX, NAV, RES, or TXT content.");
            }

            var item = new StoreDownload
            {
                Source = "Direct URL",
                Name = Path.GetFileNameWithoutExtension(assetName),
                AssetType = DetectAssetType(assetName, string.Empty),
                Version = "Direct download",
                Description =
                    "Administrator-supplied HTTPS package. Forrest will stage, inspect, back up, and record installed files.",
                Author = "Administrator supplied",
                Category = "Direct Package",
                AssetName = assetName,
                DownloadUrl = requestedUri.ToString(),
                SourceUrl = requestedUri.ToString(),
                SizeBytes = response.Content.Headers.ContentLength ?? 0,
                Compatibility = DescribeCompatibility(assetName),
                RestartRequired = RequiresRestart(assetName),
                TrustedSource = false,
                Installable = true,
                ServerCompatible = true,
                Resolver = StoreResolver.Direct
            };

            return [Cache(item)];
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task<Uri> ResolveDownloadUriAsync(
        StoreDownload item,
        CancellationToken cancellationToken)
    {
        if (item.Resolver == StoreResolver.GitHubLatestRelease)
        {
            var results = await LoadGitHubRepositoryItemsAsync(
                item.GitHubOwner,
                item.GitHubRepository,
                null,
                cancellationToken);

            var supported = results
                .Select(model => _downloads.TryGetValue(model.Id, out var download)
                    ? download
                    : null)
                .Where(download => download is not null &&
                                   download.Installable &&
                                   !string.IsNullOrWhiteSpace(download.DownloadUrl))
                .Cast<StoreDownload>()
                .ToList();

            StoreDownload? match = null;
            if (!string.IsNullOrWhiteSpace(item.AssetPattern))
            {
                match = supported.FirstOrDefault(candidate =>
                    candidate.AssetName.Contains(
                        item.AssetPattern,
                        StringComparison.OrdinalIgnoreCase));
            }

            match ??= supported.FirstOrDefault();
            if (match is null)
            {
                throw new InvalidDataException(
                    "The latest GitHub releases did not contain a supported downloadable package.");
            }

            return new Uri(match.DownloadUrl);
        }

        if (!Uri.TryCreate(item.DownloadUrl, UriKind.Absolute, out var uri))
        {
            throw new InvalidDataException(
                "The package did not provide a valid download URL.");
        }

        return uri;
    }

    private async Task<bool> AddMapToCycleAsync(
        string mapName,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(
            _settings.Current.ServerPath,
            "tf",
            "cfg",
            "mapcycle.txt");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        List<string> lines = File.Exists(path)
            ? (await File.ReadAllLinesAsync(path, cancellationToken)).ToList()
            : [];

        if (lines.Any(line => line.Trim().Equals(
                mapName,
                StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        lines.Add(mapName);
        await File.WriteAllLinesAsync(
            path,
            lines,
            new UTF8Encoding(false),
            cancellationToken);

        await _log.WriteAsync(
            "Content Store",
            $"Added map '{mapName}' to mapcycle.txt.");

        return true;
    }

    private ContentStoreItemModel Cache(StoreDownload item)
    {
        if (item.Dependencies.Count == 0)
        {
            item.Dependencies = InferKnownDependencies(item);
        }

        item.Id = string.IsNullOrWhiteSpace(item.Id)
            ? Guid.NewGuid().ToString("N")
            : item.Id;
        item.LastSeen = DateTimeOffset.Now;
        _downloads[item.Id] = item;
        return item.ToModel();
    }

    private static List<string> InferKnownDependencies(ContentStoreItemModel item)
    {
        var text = $"{item.Name} {item.Description} {item.AssetName} {item.Category}";
        var dependencies = new List<string>();

        void AddWhenMentioned(string needle, string dependency)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                !item.Name.Equals(dependency, StringComparison.OrdinalIgnoreCase) &&
                !dependencies.Contains(dependency, StringComparer.OrdinalIgnoreCase))
            {
                dependencies.Add(dependency);
            }
        }

        AddWhenMentioned("tf2attributes", "TF2Attributes");
        AddWhenMentioned("steamworks", "SteamWorks SourceMod Extension");
        AddWhenMentioned("source scramble", "Source Scramble");
        AddWhenMentioned("sourcescramble", "Source Scramble");
        AddWhenMentioned("tf2items", "TF2Items Extension");
        AddWhenMentioned("tf econ data", "TF2 Econ Data");
        AddWhenMentioned("tfecondata", "TF2 Econ Data");

        return dependencies;
    }

    private void SetHealth(
        string source,
        bool healthy,
        string message,
        int count,
        bool fromCache)
    {
        _health[source] = new ContentStoreSourceHealthModel
        {
            Source = source,
            Healthy = healthy,
            Message = message,
            ResultCount = count,
            FromCache = fromCache,
            CheckedAt = DateTimeOffset.Now
        };
    }

    private void PruneDownloads()
    {
        var cutoff = DateTimeOffset.Now.AddHours(-4);
        foreach (var entry in _downloads)
        {
            if (entry.Value.LastSeen < cutoff)
                _downloads.TryRemove(entry.Key, out _);
        }
    }

    private static string NormalizeSource(string? source)
    {
        var value = (source ?? string.Empty).Trim();
        return value.ToLowerInvariant() switch
        {
            "curated" or "featured" or "featured & curated" => "Featured & Curated",
            "gamebanana maps & mods" or "gamebanana" => "GameBanana",
            "github search" or "github" => "GitHub",
            "steam workshop item" or "workshop" or "steam workshop" => "Steam Workshop",
            "direct" or "direct url" => "Direct URL",
            "all" or "all sources" or "" => "All Sources",
            _ => value
        };
    }

    private static string NormalizeValue(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string DefaultGitHubQuery(string assetType) =>
        assetType switch
        {
            "Maps" => "\"Team Fortress 2\" map server",
            "SourceMod Extensions" => "tf2 sourcemod extension",
            "Server Frameworks" => "source engine server sourcemod",
            "SourceMod Plugins" => "tf2 sourcemod plugin",
            _ => "tf2 sourcemod server"
        };

    private static List<string> GameBananaItemTypes(string assetType) =>
        assetType switch
        {
            "Maps" => ["Mod"],
            "Sounds" => ["Sound"],
            "Scripts" => ["Script"],
            "Tools" => ["Tool"],
            "VPK / Game Files" => ["Mod"],
            _ => ["Map", "Mod", "Tool", "Script", "Sound"]
        };

    private static string GameBananaAssetType(
        string itemType,
        string assetName,
        string category) =>
        itemType.ToLowerInvariant() switch
        {
            "map" => "Map",
            "sound" => "Sound Package",
            "script" => "Script / Config",
            "tool" => "Tool",
            _ => DetectAssetType(assetName, category)
        };

    private static bool MatchesAssetType(
        ContentStoreItemModel item,
        string filter)
    {
        if (filter == "All Content")
            return true;

        var text = $"{item.AssetType} {item.AssetName} {item.Category}";
        return filter switch
        {
            "Maps" =>
                text.Contains("map", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(item.AssetName).Equals(
                    ".bsp",
                    StringComparison.OrdinalIgnoreCase),
            "SourceMod Plugins" =>
                text.Contains("plugin", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(item.AssetName).Equals(
                    ".smx",
                    StringComparison.OrdinalIgnoreCase),
            "SourceMod Extensions" =>
                text.Contains("extension", StringComparison.OrdinalIgnoreCase),
            "Server Frameworks" =>
                text.Contains("framework", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("sourcemod", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("metamod", StringComparison.OrdinalIgnoreCase),
            "VPK / Game Files" =>
                text.Contains("vpk", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("game file", StringComparison.OrdinalIgnoreCase),
            "Sounds" =>
                text.Contains("sound", StringComparison.OrdinalIgnoreCase),
            "Scripts" =>
                text.Contains("script", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("config", StringComparison.OrdinalIgnoreCase),
            "Tools" =>
                text.Contains("tool", StringComparison.OrdinalIgnoreCase),
            "Workshop Items" =>
                text.Contains("workshop", StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    private static bool MatchesText(
        ContentStoreItemModel item,
        string query,
        string source)
    {
        if (string.IsNullOrWhiteSpace(query) ||
            source is "GitHub" or "GameBanana" or "Steam Workshop" or "Direct URL")
        {
            return true;
        }

        var haystack =
            $"{item.Name} {item.Description} {item.Author} {item.Category} {item.GameMode} {item.AssetName}";

        return haystack.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static DateTimeOffset? DateCutoff(string range) =>
        range switch
        {
            "Last 7 Days" => DateTimeOffset.Now.AddDays(-7),
            "Last 30 Days" => DateTimeOffset.Now.AddDays(-30),
            "Last Year" => DateTimeOffset.Now.AddYears(-1),
            _ => null
        };

    private static void SortItems(
        List<ContentStoreItemModel> items,
        string sort)
    {
        Comparison<ContentStoreItemModel> comparison = sort switch
        {
            "Newest" => (left, right) =>
                Nullable.Compare(right.PublishedAt, left.PublishedAt),
            "Most Downloaded" => (left, right) =>
                right.DownloadCount.CompareTo(left.DownloadCount),
            "Most Popular" => (left, right) =>
                (right.LikeCount + right.ViewCount)
                .CompareTo(left.LikeCount + left.ViewCount),
            "Name A-Z" => (left, right) =>
                string.Compare(
                    left.Name,
                    right.Name,
                    StringComparison.OrdinalIgnoreCase),
            _ => (left, right) =>
                Nullable.Compare(
                    right.UpdatedAt ?? right.PublishedAt,
                    left.UpdatedAt ?? left.PublishedAt)
        };

        items.Sort(comparison);
    }

    private static string BuildBrowseMessage(
        string source,
        int count,
        IReadOnlyCollection<string> sourceMessages)
    {
        var message = count == 0
            ? $"No installable packages matched in {source}."
            : $"Loaded {count} package(s) from {source}.";

        if (sourceMessages.Count > 0)
            message += " " + string.Join(" ", sourceMessages);

        return message;
    }

    private string BuildBrowseCacheKey(
        params object[] values)
    {
        var raw = string.Join("|", values.Select(value => value?.ToString() ?? string.Empty));
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(raw)))
            .ToLowerInvariant();
    }

    private void SaveBrowseCache(
        string key,
        ContentStoreBrowsePageModel model)
    {
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var envelope = new BrowseCacheEnvelope
            {
                SavedAt = DateTimeOffset.Now,
                Model = model
            };

            File.WriteAllText(
                Path.Combine(_cacheDirectory, key + ".json"),
                JsonSerializer.Serialize(envelope, _json),
                new UTF8Encoding(false));
        }
        catch
        {
            // Browse still works without disk caching.
        }
    }

    private ContentStoreBrowsePageModel? LoadBrowseCache(string key)
    {
        try
        {
            var path = Path.Combine(_cacheDirectory, key + ".json");
            if (!File.Exists(path))
                return null;

            var envelope = JsonSerializer.Deserialize<BrowseCacheEnvelope>(
                File.ReadAllText(path),
                _json);

            if (envelope is null ||
                envelope.SavedAt < DateTimeOffset.Now.AddDays(-14))
            {
                return null;
            }

            foreach (var item in envelope.Model.Items)
            {
                item.Installable = false;
                item.StatusMessage =
                    "This result came from the disk cache. Refresh the live source before installing.";
            }

            return envelope.Model;
        }
        catch
        {
            return null;
        }
    }

    private static string DetectAssetType(
        string assetName,
        string context)
    {
        var extension = Path.GetExtension(assetName).ToLowerInvariant();
        var text = $"{assetName} {context}";

        if (extension == ".bsp" ||
            text.Contains("map", StringComparison.OrdinalIgnoreCase))
            return "Map";

        if (extension == ".smx")
            return "SourceMod Plugin";

        if (extension == ".vpk")
            return "VPK / Game File";

        if (text.Contains("extension", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("smext", StringComparison.OrdinalIgnoreCase))
            return "SourceMod Extension";

        if (text.Contains("sourcemod", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("metamod", StringComparison.OrdinalIgnoreCase))
            return "Server Framework";

        if (text.Contains("sound", StringComparison.OrdinalIgnoreCase))
            return "Sound Package";

        if (text.Contains("script", StringComparison.OrdinalIgnoreCase) ||
            extension is ".cfg" or ".txt")
            return "Script / Config";

        return "Add-on Package";
    }

    private static string DescribeCompatibility(string assetName)
    {
        var lower = assetName.ToLowerInvariant();
        var architecture =
            lower.Contains("win64") || lower.Contains("x64")
                ? "Windows x64"
                : lower.Contains("x86") || lower.Contains("win32")
                    ? "Windows x86"
                    : lower.Contains("linux")
                        ? "Linux"
                        : "architecture not declared";

        return $"TF2 / Source server package · {architecture}";
    }

    private static bool IsLikelyServerCompatible(
        string assetName,
        string context)
    {
        var text = $"{assetName} {context}".ToLowerInvariant();

        if (text.Contains("client only") ||
            text.Contains("hud") ||
            text.Contains("spray") ||
            text.Contains("crosshair"))
        {
            return false;
        }

        return Path.GetExtension(assetName).ToLowerInvariant() is
            ".zip" or ".bsp" or ".vpk" or ".smx" or ".nav" or ".res" or ".txt";
    }

    private static bool RequiresRestart(string assetName)
    {
        var extension = Path.GetExtension(assetName).ToLowerInvariant();
        var lower = assetName.ToLowerInvariant();

        if (extension is ".bsp" or ".nav" or ".res" or ".smx" or ".txt")
            return false;

        return extension is ".vpk" or ".zip" ||
               lower.Contains("extension") ||
               lower.Contains("sourcemod") ||
               lower.Contains("metamod") ||
               lower.Contains("dll");
    }

    private static string DetectGameMode(
        string name,
        string category)
    {
        var text = $"{name} {category}".ToLowerInvariant();
        return text switch
        {
            var value when value.Contains("payload race") || value.Contains("plr_") => "Payload Race",
            var value when value.Contains("payload") || value.Contains("pl_") => "Payload",
            var value when value.Contains("king of the hill") || value.Contains("koth_") => "King of the Hill",
            var value when value.Contains("capture the flag") || value.Contains("ctf_") => "Capture the Flag",
            var value when value.Contains("control point") || value.Contains("cp_") => "Control Point",
            var value when value.Contains("mvm") || value.Contains("mann vs") => "Mann vs. Machine",
            var value when value.Contains("arena") => "Arena",
            var value when value.Contains("jump") => "Jump / Training",
            var value when value.Contains("trade") => "Trade",
            _ => string.Empty
        };
    }

    private static IEnumerable<int> ExtractGameBananaIds(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                foreach (var id in ExtractGameBananaIds(child))
                    yield return id;
            }

            yield break;
        }

        if (element.ValueKind == JsonValueKind.Number &&
            element.TryGetInt32(out var direct))
        {
            yield return direct;
            yield break;
        }

        if (element.ValueKind != JsonValueKind.Object)
            yield break;

        foreach (var property in element.EnumerateObject())
        {
            var key = NormalizeJsonKey(property.Name);
            if (key is "id" or "itemid" or "submissionid" or "idrow")
            {
                if (property.Value.TryGetInt32(out var id))
                    yield return id;
                else if (property.Value.ValueKind == JsonValueKind.String &&
                         int.TryParse(property.Value.GetString(), out id))
                    yield return id;
            }

            if (int.TryParse(property.Name, out var keyedId) &&
                property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                yield return keyedId;
            }

            if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                foreach (var id in ExtractGameBananaIds(property.Value))
                    yield return id;
            }
        }
    }

    private static bool HasGameBananaError(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return false;

        return element.EnumerateObject().Any(property =>
            NormalizeJsonKey(property.Name).Contains("error") &&
            property.Value.ValueKind is not JsonValueKind.Null and not JsonValueKind.False &&
            (property.Value.ValueKind != JsonValueKind.String ||
             !string.IsNullOrWhiteSpace(property.Value.GetString())));
    }

    private static IEnumerable<JsonElement> EnumerateGameBananaFiles(
        JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var key = NormalizeJsonKey(property.Name);
                if (key.Contains("afiles") || key is "files" or "filelist")
                {
                    foreach (var file in EnumerateFileContainer(property.Value))
                        yield return file;
                }
            }

            foreach (var property in element.EnumerateObject())
            {
                if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    foreach (var file in EnumerateGameBananaFiles(property.Value))
                        yield return file;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                foreach (var file in EnumerateGameBananaFiles(child))
                    yield return file;
            }
        }
    }

    private static IEnumerable<JsonElement> EnumerateFileContainer(
        JsonElement container)
    {
        if (container.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in container.EnumerateArray())
            {
                if (child.ValueKind == JsonValueKind.Object)
                    yield return child;
            }

            yield break;
        }

        if (container.ValueKind != JsonValueKind.Object)
            yield break;

        if (!string.IsNullOrWhiteSpace(GetStringByCandidates(
                container,
                "_sDownloadUrl",
                "sDownloadUrl",
                "downloadUrl",
                "download_url",
                "download")))
        {
            yield return container;
        }

        foreach (var property in container.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object)
                yield return property.Value;
        }
    }

    private static string GetStringByCandidates(
        JsonElement element,
        params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (element.TryGetProperty(candidate, out var direct))
            {
                var value = JsonValueToString(direct);
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }

            foreach (var property in element.EnumerateObject())
            {
                if (NormalizeJsonKey(property.Name) != NormalizeJsonKey(candidate))
                    continue;

                var value = JsonValueToString(property.Value);
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }
        }

        return string.Empty;
    }

    private static JsonElement GetValueByCandidates(
        JsonElement element,
        params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (element.TryGetProperty(candidate, out var direct))
                return direct;

            foreach (var property in element.EnumerateObject())
            {
                if (NormalizeJsonKey(property.Name) == NormalizeJsonKey(candidate))
                    return property.Value;
            }
        }

        return default;
    }

    private static long GetInt64ByCandidates(
        JsonElement element,
        params string[] candidates)
    {
        var value = GetValueByCandidates(element, candidates);
        if (value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var numeric))
            return numeric;

        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), out numeric))
            return numeric;

        return 0;
    }

    private static double GetDoubleByCandidates(
        JsonElement element,
        params string[] candidates)
    {
        var value = GetValueByCandidates(element, candidates);
        if (value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var numeric))
            return numeric;

        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), out numeric))
            return numeric;

        return 0;
    }

    private static string JsonValueToString(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty
        };

    private static string NormalizeJsonKey(string value) =>
        new(value.Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string GetNestedString(
        JsonElement element,
        string objectName,
        string valueName)
    {
        return element.TryGetProperty(objectName, out var nested) &&
               nested.ValueKind == JsonValueKind.Object
            ? GetString(nested, valueName)
            : string.Empty;
    }

    private static long GetInt64(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return 0;

        if (value.TryGetInt64(out var numeric))
            return numeric;

        return value.ValueKind == JsonValueKind.String &&
               long.TryParse(value.GetString(), out numeric)
            ? numeric
            : 0;
    }

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.True;

    private static IReadOnlyList<string> ReadStringArray(
        JsonElement element,
        string name)
    {
        if (!element.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.Array)
            return [];

        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? string.Empty)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToArray();
    }

    private static DateTimeOffset? ParseDate(string value) =>
        DateTimeOffset.TryParse(value, out var date)
            ? date
            : null;

    private static DateTimeOffset? ParseFlexibleDate(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var unix))
            return UnixDate(unix);

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? string.Empty;
            if (long.TryParse(text, out unix))
                return UnixDate(unix);
            if (DateTimeOffset.TryParse(text, out var date))
                return date;
        }

        return null;
    }

    private static DateTimeOffset? UnixDate(long value)
    {
        if (value <= 0)
            return null;

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(value);
        }
        catch
        {
            return null;
        }
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ??
        string.Empty;

    private static string StripHtml(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var withoutTags = Regex.Replace(value, "<[^>]+>", " ");
        return WebUtility.HtmlDecode(
            Regex.Replace(withoutTags, @"\s+", " ").Trim());
    }

    private static string SafeFileName(string value)
    {
        var name = Path.GetFileName(value);
        foreach (var invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');

        return string.IsNullOrWhiteSpace(name)
            ? "content-package.zip"
            : name;
    }

    public void Dispose() => _http.Dispose();

    private sealed class StringArrayComparer : IEqualityComparer<string[]>
    {
        public bool Equals(string[]? left, string[]? right) =>
            ReferenceEquals(left, right) ||
            left is not null &&
            right is not null &&
            left.SequenceEqual(right, StringComparer.OrdinalIgnoreCase);

        public int GetHashCode(string[] value)
        {
            var hash = new HashCode();
            foreach (var item in value)
                hash.Add(item, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }

    private sealed class StoreDownload : ContentStoreItemModel
    {
        public string DownloadUrl { get; set; } = string.Empty;
        public StoreResolver Resolver { get; set; }
        public StoreInstallMode InstallMode { get; set; }
        public string GitHubOwner { get; set; } = string.Empty;
        public string GitHubRepository { get; set; } = string.Empty;
        public string AssetPattern { get; set; } = string.Empty;
        public long WorkshopId { get; set; }
        public string LegacyRepositoryName { get; set; } = string.Empty;
        public DateTimeOffset LastSeen { get; set; }

        public ContentStoreItemModel ToModel() => new()
        {
            Id = this.Id,
            Source = this.Source,
            Name = this.Name,
            AssetType = this.AssetType,
            Version = this.Version,
            Description = this.Description,
            Author = this.Author,
            Category = this.Category,
            GameMode = this.GameMode,
            AssetName = this.AssetName,
            SourceUrl = this.SourceUrl,
            PreviewUrl = this.PreviewUrl,
            Compatibility = this.Compatibility,
            StatusMessage = this.StatusMessage,
            SizeBytes = this.SizeBytes,
            DownloadCount = this.DownloadCount,
            ViewCount = this.ViewCount,
            LikeCount = this.LikeCount,
            Rating = this.Rating,
            PublishedAt = this.PublishedAt,
            UpdatedAt = this.UpdatedAt,
            RestartRequired = this.RestartRequired,
            TrustedSource = this.TrustedSource,
            Installable = this.Installable,
            ServerCompatible = this.ServerCompatible,
            Dependencies = this.Dependencies.ToList()
        };
    }

    private enum StoreResolver
    {
        Direct,
        GitHubLatestRelease
    }

    private enum StoreInstallMode
    {
        Content,
        Workshop
    }

    private sealed class BrowseCacheEnvelope
    {
        public DateTimeOffset SavedAt { get; set; }
        public ContentStoreBrowsePageModel Model { get; set; } = new();
    }
}
