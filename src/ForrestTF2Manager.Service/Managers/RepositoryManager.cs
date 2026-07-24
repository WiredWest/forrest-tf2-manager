using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ForrestTF2Manager.Shared;
using Microsoft.AspNetCore.Http;

namespace ForrestTF2Manager.Service.Managers;

public sealed class RepositoryManager : IDisposable
{
    private const long MaximumDownloadBytes =
        2L * 1024 * 1024 * 1024;

    private readonly SettingsStore _settings;
    private readonly ContentManager _content;
    private readonly ServerProcessManager _server;
    private readonly SteamCmdManager _steamCmd;
    private readonly LogHub _log;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, RepositoryDownload> _cache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly JsonSerializerOptions _json =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _cacheDirectory;
    private readonly ConcurrentDictionary<string, RepositoryProviderHealthModel> _providerHealth =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> SupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".bsp", ".vpk", ".smx",
            ".nav", ".res", ".txt"
        };

    private static readonly Regex GitHubRepositoryRegex = new(
        @"(?:https?://github\.com/)?(?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+?)(?:\.git|/.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GameBananaUrlRegex = new(
        @"gamebanana\.com/(?<kind>maps|mods|tools)/(?<id>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SteamWorkshopRegex = new(
        @"(?:id=)?(?<id>\d{5,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public RepositoryManager(
        SettingsStore settings,
        ContentManager content,
        ServerProcessManager server,
        SteamCmdManager steamCmd,
        LogHub log)
    {
        _settings = settings;
        _content = content;
        _server = server;
        _steamCmd = steamCmd;
        _log = log;
        _cacheDirectory = Path.Combine(
            _settings.DataDirectory,
            "Repository",
            "SearchCache");
        Directory.CreateDirectory(_cacheDirectory);

        _http = new HttpClient(
            new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression =
                    System.Net.DecompressionMethods.All
            })
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        _http.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue(
                "Forrest-TF2-Manager",
                "0.7.0"));
        _http.DefaultRequestHeaders.Accept.Clear();
        _http.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue(
                "*/*"));
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "X-GitHub-Api-Version",
            "2022-11-28");
    }

    public async Task<IReadOnlyList<RepositoryItemModel>> SearchAsync(
        string? provider,
        string? query,
        int page,
        CancellationToken cancellationToken = default)
    {
        provider = NormalizeProvider(provider);
        query = (query ?? string.Empty).Trim();
        page = Math.Clamp(page, 1, 100);

        try
        {
            IReadOnlyList<RepositoryItemModel> results =
                provider.ToLowerInvariant() switch
                {
                    "github" or "github search" =>
                        await SearchGitHubAsync(
                            query,
                            page,
                            cancellationToken),
                    "gamebanana" or "gamebanana maps & mods" =>
                        await SearchGameBananaAsync(
                            query,
                            page,
                            cancellationToken),
                    "steam workshop" or "steam workshop item" or "workshop" =>
                        await SearchSteamWorkshopAsync(
                            query,
                            cancellationToken),
                    "direct url" or "direct" =>
                        await SearchDirectUrlAsync(
                            query,
                            cancellationToken),
                    _ => await GetCuratedAsync(cancellationToken)
                };

            if (results.Count == 0 &&
                !provider.Equals(
                    "Curated Catalog",
                    StringComparison.OrdinalIgnoreCase))
            {
                var cachedEmptyFallback = LoadSearchCache(
                    provider,
                    query,
                    page);

                if (cachedEmptyFallback.Count > 0)
                {
                    SetProviderHealth(
                        provider,
                        false,
                        $"The live provider returned no downloadable packages. Showing {cachedEmptyFallback.Count} cached result(s).",
                        cachedEmptyFallback.Count,
                        true);

                    return cachedEmptyFallback;
                }
            }

            if (results.Count > 0)
                SaveSearchCache(provider, query, page, results);

            SetProviderHealth(
                provider,
                true,
                results.Count == 0
                    ? "The provider responded, but no supported downloadable packages matched."
                    : $"Loaded {results.Count} supported package(s).",
                results.Count,
                false);

            foreach (var result in results)
            {
                if (_cache.TryGetValue(
                        result.Id,
                        out var cached))
                {
                    cached.LastSeen = DateTimeOffset.Now;
                }
            }

            PruneCache();
            return results;
        }
        catch (Exception ex)
        {
            var fallback = LoadSearchCache(
                provider,
                query,
                page);

            SetProviderHealth(
                provider,
                false,
                fallback.Count > 0
                    ? $"Live provider error: {ex.Message} Showing cached results."
                    : $"Provider error: {ex.Message}",
                fallback.Count,
                fallback.Count > 0);

            await _log.WriteAsync(
                "Repository",
                fallback.Count > 0
                    ? $"{provider} failed: {ex.Message}. Returned {fallback.Count} cached result(s)."
                    : $"{provider} failed: {ex.Message}.",
                fallback.Count > 0 ? "Warning" : "Error");

            if (fallback.Count > 0)
                return fallback;

            throw;
        }
    }

    public IReadOnlyList<RepositoryProviderHealthModel> GetProviderHealth()
    {
        foreach (var provider in new[]
                 {
                     "Curated Catalog",
                     "GitHub Search",
                     "GameBanana Maps & Mods",
                     "Steam Workshop Item",
                     "Direct URL"
                 })
        {
            _providerHealth.TryAdd(
                provider,
                new RepositoryProviderHealthModel
                {
                    Provider = provider,
                    Healthy = provider is "Curated Catalog" or "Direct URL",
                    Message = provider is "Curated Catalog"
                        ? "Built-in catalog is available offline."
                        : provider is "Direct URL"
                            ? "Ready for an HTTPS package URL."
                            : "Not tested during this service session."
                });
        }

        return _providerHealth.Values
            .OrderBy(x => x.Provider, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public ApiResult ClearSearchCache()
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

            return ApiResult.Ok("Repository search cache cleared.");
        }
        catch (Exception ex)
        {
            return ApiResult.Fail(
                $"Could not clear repository search cache: {ex.Message}");
        }
    }

    public async Task<ContentImportResult> InstallAsync(
        string id,
        bool restartIfNeeded,
        CancellationToken cancellationToken = default)
    {
        if (!_cache.TryGetValue(id, out var item))
        {
            return ContentImportResult.Fail(
                "That repository result expired. Refresh the repository browser and try again.");
        }

        if (!item.Installable)
        {
            return ContentImportResult.Fail(
                string.IsNullOrWhiteSpace(item.StatusMessage)
                    ? "The selected repository entry does not provide an installable release package."
                    : item.StatusMessage);
        }

        if (item.InstallMode == FrameworkInstallMode.SteamWorkshop)
        {
            return await InstallSteamWorkshopAsync(
                item,
                restartIfNeeded,
                cancellationToken);
        }

        Uri uri;
        try
        {
            uri = await ResolveDownloadUriAsync(
                item,
                cancellationToken);
        }
        catch (Exception ex)
        {
            return ContentImportResult.Fail(
                $"Could not resolve the repository download: {ex.Message}");
        }

        if (!uri.Scheme.Equals(
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase))
        {
            return ContentImportResult.Fail(
                "Repository downloads must use HTTPS.");
        }

        var downloadRoot = Path.Combine(
            _settings.DataDirectory,
            "Repository",
            "Downloads",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(downloadRoot);

        var fileName = SafeFileName(
            string.IsNullOrWhiteSpace(item.AssetName)
                ? Path.GetFileName(uri.LocalPath)
                : item.AssetName);

        if (string.IsNullOrWhiteSpace(
                Path.GetExtension(fileName)))
        {
            fileName += ".zip";
        }

        var downloadPath = Path.Combine(
            downloadRoot,
            fileName);

        try
        {
            await _log.WriteAsync(
                "Repository",
                $"Downloading '{item.Name}' from {item.Provider}.");

            using var response = await _http.GetAsync(
                uri,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            response.EnsureSuccessStatusCode();

            var length =
                response.Content.Headers.ContentLength;

            if (length is > MaximumDownloadBytes)
            {
                return ContentImportResult.Fail(
                    "The repository download exceeds the 2 GB safety limit.");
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
                            "The repository download exceeded the 2 GB safety limit.");
                    }

                    await output.WriteAsync(
                        buffer.AsMemory(0, read),
                        cancellationToken);
                }
            }

            ContentImportResult result;
            if (item.InstallMode != FrameworkInstallMode.None)
            {
                result = await InstallFrameworkAsync(
                    item,
                    downloadPath,
                    restartIfNeeded,
                    cancellationToken);
            }
            else
            {
                await using var stream = File.OpenRead(downloadPath);
                var formFile = new FormFile(
                    stream,
                    0,
                    stream.Length,
                    "file",
                    fileName);

                result = await _content.ImportAsync(
                    formFile,
                    restartIfNeeded,
                    cancellationToken);
            }

            if (result.Success)
            {
                await _log.WriteAsync(
                    "Repository",
                    $"Installed '{item.Name}' from {item.SourceUrl}.");
            }

            return result;
        }
        catch (Exception ex)
        {
            await _log.WriteAsync(
                "Repository",
                $"Install failed: {ex.Message}",
                "Error");

            return ContentImportResult.Fail(
                $"Repository installation failed: {ex.Message}");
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
                // Temporary cleanup can be retried during a later run.
            }
        }
    }

    private Task<IReadOnlyList<RepositoryItemModel>> GetCuratedAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<RepositoryItemModel> items =
        [
            Cache(new RepositoryDownload
            {
                Provider = "Curated Catalog",
                Name = "SourceMod 1.12 Stable — Latest Windows Build",
                Type = "Server Framework",
                Version = "Latest stable",
                Description =
                    "Official SourceMod stable build from AlliedModders. Core binaries, extensions, gamedata, translations, and default plugins are included.",
                AssetName = "sourcemod-latest-windows.zip",
                DownloadUrl =
                    "https://sm.alliedmods.net/smdrop/1.12/sourcemod-latest-windows",
                SourceUrl =
                    "https://www.sourcemod.net/downloads.php?branch=stable",
                RestartRequired = true,
                TrustedSource = true,
                Compatibility =
                    "Windows · TF2 · x86 and x64",
                InstallMode = FrameworkInstallMode.SourceMod,
                Resolver = DownloadResolver.AlliedModdersLatestPointer,
                StatusMessage = "Official AlliedModders stable channel."
            }),
            Cache(new RepositoryDownload
            {
                Provider = "Curated Catalog",
                Name = "MetaMod:Source 1.12 — Latest Windows Build",
                Type = "Server Framework",
                Version = "Latest stable",
                Description =
                    "Official MetaMod:Source Windows build from AlliedModders. Installing or updating the framework requires a server restart.",
                AssetName = "mmsource-latest-windows.zip",
                DownloadUrl =
                    "https://mms.alliedmods.net/mmsdrop/1.12/mmsource-latest-windows",
                SourceUrl =
                    "https://mms.alliedmods.net/mmsdrop/1.12/",
                RestartRequired = true,
                TrustedSource = true,
                Compatibility =
                    "Windows · Source engine · x86 and x64",
                InstallMode = FrameworkInstallMode.MetaMod,
                Resolver = DownloadResolver.AlliedModdersLatestPointer,
                StatusMessage = "Official AlliedModders build channel."
            }),
            CuratedGitHub(
                "TF2Attributes",
                "SourceMod Plugin / Extension",
                "Runtime attribute support used by many TF2 gameplay plugins, including RTD-style features.",
                "FlaminSarge",
                "tf2attributes",
                "tf2attributes",
                restartRequired: true),
            CuratedGitHub(
                "SteamWorks SourceMod Extension",
                "SourceMod Extension",
                "SteamWorks functionality exposed to SourcePawn plugins. Useful for plugins that require SteamWorks networking or callbacks.",
                "KyleSanderson",
                "SteamWorks",
                "windows",
                restartRequired: true),
            CuratedGitHub(
                "TF2 Econ Data",
                "SourceMod Plugin",
                "Reads TF2 item information directly from game memory and replaces older schema-parsing dependencies.",
                "nosoop",
                "SM-TFEconData",
                "econ",
                restartRequired: false),
            CuratedGitHub(
                "Source Scramble",
                "SourceMod Extension",
                "Memory-operation extension used by modern TF2 plugins and compatibility fixes.",
                "nosoop",
                "SMExt-SourceScramble",
                "windows",
                restartRequired: true),
            CuratedGitHub(
                "StAC TF2 Anti-Cheat",
                "SourceMod Plugin",
                "Open-source TF2 anti-cheat plugin. Review configuration and compatibility before enabling on a public server.",
                "sapphonie",
                "StAC-tf2",
                "stac",
                restartRequired: false),
            CuratedGitHub(
                "TF2 Classic Movement",
                "SourceMod Plugin",
                "Optional Quake and GoldSrc-style movement features for TF2 servers.",
                "mphe",
                "TF2-ClassicMovement",
                string.Empty,
                restartRequired: false),
            CuratedGitHub(
                "TF2Items Extension",
                "SourceMod Extension",
                "Modern TF2Items extension release channel. Architecture compatibility is checked when the release asset is resolved.",
                "nosoop",
                "SMExt-TF2Items",
                "windows",
                restartRequired: true),
            CuratedGitHub(
                "TFUtils",
                "SourceMod Plugin / Library",
                "TF2 function-call and memory-access helpers used as a dependency by several modern plugins.",
                "nosoop",
                "SM-TFUtils",
                string.Empty,
                restartRequired: false)
        ];

        SetProviderHealth(
            "Curated Catalog",
            true,
            $"Built-in catalog loaded with {items.Count} entries.",
            items.Count,
            false);

        return Task.FromResult(items);
    }

    private RepositoryItemModel CuratedGitHub(
        string name,
        string type,
        string description,
        string owner,
        string repository,
        string assetPattern,
        bool restartRequired)
    {
        return Cache(new RepositoryDownload
        {
            Provider = "Curated Catalog",
            Name = name,
            Type = type,
            Version = "Latest release",
            Description = description,
            AssetName = string.IsNullOrWhiteSpace(assetPattern)
                ? "Latest supported release asset"
                : $"Latest asset matching '{assetPattern}'",
            SourceUrl = $"https://github.com/{owner}/{repository}",
            RestartRequired = restartRequired,
            TrustedSource = false,
            Compatibility =
                "TF2 · SourceMod · resolved from the publisher's latest GitHub release",
            Resolver = DownloadResolver.GitHubLatestRelease,
            GitHubOwner = owner,
            GitHubRepository = repository,
            AssetPattern = assetPattern,
            StatusMessage =
                "Community package from a curated publisher repository. Forrest resolves and validates the latest supported release asset during installation."
        });
    }

    private async Task<IReadOnlyList<RepositoryItemModel>>
        SearchDirectUrlAsync(
            string query,
            CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(
                query,
                UriKind.Absolute,
                out var requestedUri) ||
            !requestedUri.Scheme.Equals(
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Direct downloads must use a complete HTTPS URL.");
        }

        HttpResponseMessage? response = null;
        try
        {
            using (var headRequest = new HttpRequestMessage(
                       HttpMethod.Head,
                       requestedUri))
            {
                response = await _http.SendAsync(
                    headRequest,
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

            var finalUri =
                response.RequestMessage?.RequestUri ??
                requestedUri;

            var assetName =
                response.Content.Headers.ContentDisposition?.FileNameStar ??
                response.Content.Headers.ContentDisposition?.FileName ??
                Path.GetFileName(finalUri.LocalPath);

            assetName = (assetName ?? string.Empty)
                .Trim()
                .Trim('"');

            if (string.IsNullOrWhiteSpace(assetName))
            {
                throw new InvalidDataException(
                    "The download URL did not provide a filename.");
            }

            var extension =
                Path.GetExtension(assetName);

            if (!SupportedExtensions.Contains(extension))
            {
                throw new InvalidDataException(
                    $"Direct URL packages must end in one of these supported types: {string.Join(", ", SupportedExtensions.OrderBy(x => x))}.");
            }

            var item = new RepositoryDownload
            {
                Provider = "Direct URL",
                Name = Path.GetFileNameWithoutExtension(assetName),
                Type = DetectRepositoryType(assetName),
                Version = "Direct download",
                Description =
                    "Direct HTTPS package supplied by the server administrator. Forrest will stage, inspect, back up, and record the package before installation.",
                AssetName = assetName,
                DownloadUrl = requestedUri.ToString(),
                SourceUrl = requestedUri.ToString(),
                SizeBytes =
                    response.Content.Headers.ContentLength ?? 0,
                RestartRequired = RequiresRestart(assetName),
                TrustedSource = false,
                Compatibility = DescribeCompatibility(assetName),
                InstallMode = FrameworkInstallMode.None,
                Resolver = DownloadResolver.Direct,
                StatusMessage =
                    "Direct administrator-supplied package. Forrest will validate and stage the download before installation."
            };

            return [Cache(item)];
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task<IReadOnlyList<RepositoryItemModel>> SearchGitHubAsync(
        string query,
        int page,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new InvalidOperationException(
                "Enter a plugin, extension, repository name, owner/repository value, or GitHub repository URL.");
        }

        var exactMatch = GitHubRepositoryRegex.Match(query);
        if (exactMatch.Success &&
            query.Contains("/", StringComparison.Ordinal))
        {
            var exactResults = await LoadGitHubReleaseAssetsAsync(
                exactMatch.Groups["owner"].Value,
                exactMatch.Groups["repo"].Value,
                cancellationToken);

            if (exactResults.Count > 0)
                return exactResults;

            return
            [
                Cache(CreateGitHubSourceOnlyItem(
                    exactMatch.Groups["owner"].Value,
                    exactMatch.Groups["repo"].Value,
                    "The repository was found, but its recent releases did not contain a supported ZIP, BSP, VPK, SMX, NAV, RES, or TXT asset."))
            ];
        }

        var repositories = new Dictionary<string, GitHubRepositorySearchResult>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var searchSuffix in new[]
                 {
                     "sourcemod in:name,description,topics",
                     "tf2 in:name,description,topics"
                 })
        {
            var searchExpression =
                $"{query} {searchSuffix}";

            var searchUrl =
                "https://api.github.com/search/repositories" +
                $"?q={Uri.EscapeDataString(searchExpression)}" +
                "&sort=stars&order=desc&per_page=6" +
                $"&page={page}";

            using var response = await _http.GetAsync(
                searchUrl,
                cancellationToken);

            response.EnsureSuccessStatusCode();

            await using var stream =
                await response.Content.ReadAsStreamAsync(
                    cancellationToken);

            using var document = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: cancellationToken);

            if (!document.RootElement.TryGetProperty(
                    "items",
                    out var items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var repositoryElement in items.EnumerateArray())
            {
                var fullName = GetString(
                    repositoryElement,
                    "full_name");

                var parts = fullName.Split(
                    '/',
                    StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length != 2)
                    continue;

                repositories.TryAdd(
                    fullName,
                    new GitHubRepositorySearchResult
                    {
                        Owner = parts[0],
                        Repository = parts[1],
                        FullName = fullName,
                        Description = GetString(
                            repositoryElement,
                            "description"),
                        SourceUrl = GetString(
                            repositoryElement,
                            "html_url"),
                        Stars = GetInt64(
                            repositoryElement,
                            "stargazers_count")
                    });
            }
        }

        var results = new List<RepositoryItemModel>();

        foreach (var repository in repositories.Values
                     .OrderByDescending(x => x.Stars)
                     .Take(8))
        {
            try
            {
                var assets = await LoadGitHubReleaseAssetsAsync(
                    repository.Owner,
                    repository.Repository,
                    cancellationToken);

                if (assets.Count > 0)
                {
                    results.AddRange(assets);
                    continue;
                }

                results.Add(Cache(CreateGitHubSourceOnlyItem(
                    repository.Owner,
                    repository.Repository,
                    "Repository matched the search, but no supported downloadable release asset was found.")));
            }
            catch (HttpRequestException ex)
            {
                results.Add(Cache(CreateGitHubSourceOnlyItem(
                    repository.Owner,
                    repository.Repository,
                    $"Repository matched the search, but release discovery failed: {ex.Message}")));
            }
        }

        return results;
    }

    private async Task<List<RepositoryItemModel>> LoadGitHubReleaseAssetsAsync(
        string owner,
        string repository,
        CancellationToken cancellationToken)
    {
        var url =
            $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/" +
            $"{Uri.EscapeDataString(repository)}/releases?per_page=8";

        using var response = await _http.GetAsync(
            url,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(
                cancellationToken);

        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken);

        var items = new List<RepositoryItemModel>();

        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return items;

        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty(
                    "draft",
                    out var draft) &&
                draft.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var tag = GetString(release, "tag_name");
            var releaseName = GetString(release, "name");
            var description = StripHtml(
                GetString(release, "body"));
            var sourceUrl = GetString(release, "html_url");

            if (!release.TryGetProperty(
                    "assets",
                    out var assets) ||
                assets.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var asset in assets.EnumerateArray())
            {
                var assetName = GetString(asset, "name");
                var extension =
                    Path.GetExtension(assetName);

                if (!SupportedExtensions.Contains(extension))
                    continue;

                var downloadUrl = GetString(
                    asset,
                    "browser_download_url");

                if (string.IsNullOrWhiteSpace(downloadUrl))
                    continue;

                var item = new RepositoryDownload
                {
                    Provider = "GitHub Search",
                    Name = string.IsNullOrWhiteSpace(releaseName)
                        ? $"{owner}/{repository}"
                        : $"{owner}/{repository} — {releaseName}",
                    Type = DetectRepositoryType(assetName),
                    Version = tag,
                    Description = string.IsNullOrWhiteSpace(description)
                        ? $"Release asset from {owner}/{repository}."
                        : description,
                    AssetName = assetName,
                    DownloadUrl = downloadUrl,
                    SourceUrl = string.IsNullOrWhiteSpace(sourceUrl)
                        ? $"https://github.com/{owner}/{repository}"
                        : sourceUrl,
                    SizeBytes = GetInt64(asset, "size"),
                    RestartRequired =
                        RequiresRestart(assetName),
                    TrustedSource =
                        owner.Equals(
                            "alliedmodders",
                            StringComparison.OrdinalIgnoreCase),
                    Compatibility =
                        DescribeCompatibility(assetName),
                    InstallMode =
                        owner.Equals("alliedmodders", StringComparison.OrdinalIgnoreCase) &&
                        repository.Contains("metamod", StringComparison.OrdinalIgnoreCase)
                            ? FrameworkInstallMode.MetaMod
                            : owner.Equals("alliedmodders", StringComparison.OrdinalIgnoreCase) &&
                              repository.Contains("sourcemod", StringComparison.OrdinalIgnoreCase)
                                ? FrameworkInstallMode.SourceMod
                                : FrameworkInstallMode.None,
                    Resolver = DownloadResolver.Direct,
                    StatusMessage =
                        "Installable GitHub release asset."
                };

                items.Add(Cache(item));
            }

            if (items.Count > 0)
                break;
        }

        return items;
    }

    private static RepositoryDownload CreateGitHubSourceOnlyItem(
        string owner,
        string repository,
        string reason)
    {
        return new RepositoryDownload
        {
            Provider = "GitHub Search",
            Name = $"{owner}/{repository}",
            Type = "Repository Source",
            Version = "No installable release",
            Description = reason,
            AssetName = "No supported release asset",
            SourceUrl = $"https://github.com/{owner}/{repository}",
            RestartRequired = false,
            TrustedSource = false,
            Installable = false,
            Compatibility = "Source repository only",
            StatusMessage =
                "Open the source page to review the project. Forrest cannot safely install source-only repositories."
        };
    }

    private async Task<IReadOnlyList<RepositoryItemModel>>
        SearchSteamWorkshopAsync(
            string query,
            CancellationToken cancellationToken)
    {
        var match = SteamWorkshopRegex.Match(query);
        if (!match.Success ||
            !long.TryParse(
                match.Groups["id"].Value,
                out var itemId) ||
            itemId <= 0)
        {
            throw new InvalidOperationException(
                "Enter a Steam Workshop item URL or published-file ID. Workshop-wide text search requires a Steam Web API key and is intentionally not requested by Forrest.");
        }

        using var content = new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["itemcount"] = "1",
                ["publishedfileids[0]"] = itemId.ToString()
            });

        using var response = await _http.PostAsync(
            "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/",
            content,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(
                cancellationToken);

        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty(
                "response",
                out var responseElement) ||
            !responseElement.TryGetProperty(
                "publishedfiledetails",
                out var details) ||
            details.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var detail = details.EnumerateArray().FirstOrDefault();
        if (detail.ValueKind != JsonValueKind.Object)
            return [];

        var resultCode = GetInt64(detail, "result");
        if (resultCode != 1)
        {
            throw new InvalidOperationException(
                $"Steam returned result code {resultCode} for Workshop item {itemId}.");
        }

        var item = new RepositoryDownload
        {
            Provider = "Steam Workshop Item",
            Name = GetString(detail, "title"),
            Type = "Workshop Item",
            Version = GetString(detail, "time_updated"),
            Description = StripHtml(
                GetString(detail, "description")),
            AssetName = GetString(detail, "filename"),
            SourceUrl =
                $"https://steamcommunity.com/sharedfiles/filedetails/?id={itemId}",
            PreviewUrl = GetString(detail, "preview_url"),
            SizeBytes = GetInt64(detail, "file_size"),
            RestartRequired = false,
            TrustedSource = false,
            Compatibility =
                "TF2 Workshop · availability depends on SteamCMD anonymous download permissions",
            InstallMode = FrameworkInstallMode.SteamWorkshop,
            Resolver = DownloadResolver.Direct,
            WorkshopId = itemId,
            StatusMessage =
                "Steam Workshop metadata resolved. Installation still depends on anonymous SteamCMD workshop download permission."
        };

        if (string.IsNullOrWhiteSpace(item.Name))
            item.Name = $"Steam Workshop Item {itemId}";

        return [Cache(item)];
    }

    private async Task<ContentImportResult> InstallSteamWorkshopAsync(
        RepositoryDownload item,
        bool restartIfNeeded,
        CancellationToken cancellationToken)
    {
        var download = await _steamCmd.DownloadWorkshopItemAsync(
            item.WorkshopId,
            cancellationToken);

        if (!download.Success)
            return ContentImportResult.Fail(download.Message);

        var staging = Path.Combine(
            _settings.DataDirectory,
            "Repository",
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

            await using var stream = File.OpenRead(archivePath);
            var formFile = new FormFile(
                stream,
                0,
                stream.Length,
                "file",
                Path.GetFileName(archivePath));

            var result = await _content.ImportAsync(
                formFile,
                restartIfNeeded,
                cancellationToken);

            if (result.Success)
            {
                await _log.WriteAsync(
                    "Repository",
                    $"Installed Steam Workshop item {item.WorkshopId}.");
            }

            return result;
        }
        finally
        {
            try
            {
                Directory.Delete(staging, true);
            }
            catch
            {
                // Temporary cleanup can wait.
            }
        }
    }

    private async Task<IReadOnlyList<RepositoryItemModel>> SearchGameBananaAsync(
        string query,
        int page,
        CancellationToken cancellationToken)
    {
        var targets = new List<(string Type, int Id)>();
        var urlMatch = GameBananaUrlRegex.Match(query);

        if (urlMatch.Success)
        {
            targets.Add((
                SingularGameBananaType(
                    urlMatch.Groups["kind"].Value),
                int.Parse(urlMatch.Groups["id"].Value)));
        }
        else if (int.TryParse(query, out var directId) &&
                 directId > 0)
        {
            targets.Add(("Map", directId));
            targets.Add(("Mod", directId));
        }
        else if (string.IsNullOrWhiteSpace(query))
        {
            foreach (var type in new[] { "Map", "Mod" })
            {
                var newUrl =
                    "https://api.gamebanana.com/Core/List/New" +
                    $"?itemtype={type}&gameid=297&page={page}" +
                    "&include_updated=1&format=json_min";

                foreach (var id in await LoadGameBananaTargetIdsAsync(
                             newUrl,
                             cancellationToken))
                {
                    targets.Add((type, id));
                }
            }
        }
        else
        {
            foreach (var type in new[] { "Map", "Mod" })
            {
                var likeUrl =
                    "https://api.gamebanana.com/Core/List/Like" +
                    $"?itemtype={type}&field=name&match=" +
                    Uri.EscapeDataString(query) +
                    "&format=json_min";

                targets.AddRange(
                    (await LoadGameBananaTargetIdsAsync(
                        likeUrl,
                        cancellationToken))
                    .Select(id => (type, id)));
            }
        }

        var uniqueTargets = targets
            .Where(x => x.Id > 0)
            .Distinct()
            .Take(24)
            .ToArray();

        var results = new List<RepositoryItemModel>();

        foreach (var target in uniqueTargets)
        {
            try
            {
                results.AddRange(
                    await LoadGameBananaItemAsync(
                        target.Type,
                        target.Id,
                        cancellationToken));
            }
            catch
            {
                // An ID can be valid for Map but not Mod, or vice versa.
            }
        }

        return results
            .GroupBy(
                item => $"{item.SourceUrl}|{item.AssetName}",
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private async Task<List<int>>
        LoadGameBananaTargetIdsAsync(
            string url,
            CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(
            url,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(
                cancellationToken);

        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken);

        return ExtractGameBananaIds(document.RootElement)
            .Where(id => id > 0)
            .Distinct()
            .Take(30)
            .ToList();
    }

    private async Task<List<RepositoryItemModel>> LoadGameBananaItemAsync(
        string itemType,
        int itemId,
        CancellationToken cancellationToken)
    {
        var fields =
            "name,description,Files().aFiles," +
            "Url().sProfileUrl," +
            "Preview().sStructuredDataFullsizeUrl," +
            "Owner().name,udate";

        var url =
            "https://api.gamebanana.com/Core/Item/Data" +
            $"?itemtype={Uri.EscapeDataString(itemType)}" +
            $"&itemid={itemId}" +
            $"&fields={Uri.EscapeDataString(fields)}" +
            "&return_keys=1&format=json_min";

        using var response = await _http.GetAsync(
            url,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(
                cancellationToken);

        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken);

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            HasGameBananaError(root))
        {
            return [];
        }

        var name = GetStringByCandidates(
            root,
            "name",
            "_sName",
            "sName");

        var description = StripHtml(
            GetStringByCandidates(
                root,
                "description",
                "_sDescription",
                "sDescription"));

        var sourceUrl = GetStringByCandidates(
            root,
            "Url().sProfileUrl",
            "sProfileUrl",
            "profileUrl",
            "profile_url");

        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            var section = itemType.Equals(
                "Map",
                StringComparison.OrdinalIgnoreCase)
                ? "maps"
                : itemType.Equals(
                    "Tool",
                    StringComparison.OrdinalIgnoreCase)
                    ? "tools"
                    : "mods";

            sourceUrl = $"https://gamebanana.com/{section}/{itemId}";
        }

        var previewUrl = GetStringByCandidates(
            root,
            "Preview().sStructuredDataFullsizeUrl",
            "sStructuredDataFullsizeUrl",
            "previewUrl",
            "preview_url");

        var version = GetStringByCandidates(
            root,
            "udate",
            "_tsDateUpdated",
            "dateUpdated");

        var results = new List<RepositoryItemModel>();

        foreach (var file in EnumerateGameBananaFiles(root))
        {
            if (file.ValueKind != JsonValueKind.Object)
                continue;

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

            if (string.IsNullOrWhiteSpace(downloadUrl))
                continue;

            if (downloadUrl.StartsWith(
                    "//",
                    StringComparison.Ordinal))
            {
                downloadUrl = "https:" + downloadUrl;
            }
            else if (downloadUrl.StartsWith(
                         "/",
                         StringComparison.Ordinal))
            {
                downloadUrl = "https://gamebanana.com" + downloadUrl;
            }

            if (!Uri.TryCreate(
                    downloadUrl,
                    UriKind.Absolute,
                    out var downloadUri) ||
                !downloadUri.Scheme.Equals(
                    Uri.UriSchemeHttps,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(assetName))
            {
                assetName = Path.GetFileName(
                    downloadUri.LocalPath);
            }

            var extension = Path.GetExtension(assetName);
            if (!SupportedExtensions.Contains(extension))
                continue;

            var item = new RepositoryDownload
            {
                Provider = "GameBanana Maps & Mods",
                Name = string.IsNullOrWhiteSpace(name)
                    ? $"{itemType} {itemId}"
                    : name,
                Type = itemType,
                Version = version,
                Description = description,
                AssetName = assetName,
                DownloadUrl = downloadUri.ToString(),
                SourceUrl = sourceUrl,
                PreviewUrl = previewUrl,
                SizeBytes = GetInt64ByCandidates(
                    file,
                    "_nFilesize",
                    "nFilesize",
                    "fileSize",
                    "filesize",
                    "size"),
                RestartRequired = RequiresRestart(assetName),
                TrustedSource = false,
                Compatibility =
                    "TF2 · GameBanana community package · inspect publisher requirements",
                Resolver = DownloadResolver.Direct,
                StatusMessage =
                    "Community package. Forrest will stage, inspect, back up, and record installed files."
            };

            results.Add(Cache(item));
        }

        return results;
    }

    private async Task<ContentImportResult> InstallFrameworkAsync(
        RepositoryDownload item,
        string archivePath,
        bool restartIfNeeded,
        CancellationToken cancellationToken)
    {
        var status = await _server.GetStatusAsync(cancellationToken);
        if (status.IsRunning && !restartIfNeeded)
        {
            return ContentImportResult.Fail(
                $"{item.Name} updates core server files. Use Install & Restart while the server is running.");
        }

        var wasRunning = status.IsRunning;
        if (wasRunning)
        {
            var stop = await _server.StopAsync(cancellationToken);
            if (!stop.Success)
                return ContentImportResult.Fail(
                    $"Could not stop the server for the framework update: {stop.Message}");
        }

        var stage = Path.Combine(
            _settings.DataDirectory,
            "Repository",
            "FrameworkStaging",
            Guid.NewGuid().ToString("N"));

        var backup = Path.Combine(
            _settings.DataDirectory,
            "Backups",
            "Frameworks",
            DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" +
            item.InstallMode);

        var installed = new List<string>();

        try
        {
            Directory.CreateDirectory(stage);
            ExtractZipSafely(archivePath, stage);

            var packageRoot = LocatePackageRoot(stage);
            var tfRoot = Path.Combine(_settings.Current.ServerPath, "tf");

            switch (item.InstallMode)
            {
                case FrameworkInstallMode.SourceMod:
                {
                    var sourceRoot = Path.Combine(packageRoot, "addons", "sourcemod");
                    if (!Directory.Exists(sourceRoot))
                        throw new InvalidDataException(
                            "The package does not contain addons/sourcemod.");

                    var destinationRoot = Path.Combine(tfRoot, "addons", "sourcemod");

                    foreach (var folder in new[]
                             {
                                 "bin",
                                 "extensions",
                                 "gamedata",
                                 "translations"
                             })
                    {
                        var source = Path.Combine(sourceRoot, folder);
                        if (!Directory.Exists(source))
                            continue;

                        BackupDirectory(
                            Path.Combine(destinationRoot, folder),
                            Path.Combine(backup, "addons", "sourcemod", folder));

                        CopyDirectory(
                            source,
                            Path.Combine(destinationRoot, folder),
                            installed,
                            Path.Combine("addons", "sourcemod", folder));
                    }

                    var sourcePlugins = Path.Combine(sourceRoot, "plugins");
                    var destinationPlugins = Path.Combine(destinationRoot, "plugins");
                    Directory.CreateDirectory(destinationPlugins);

                    if (Directory.Exists(sourcePlugins))
                    {
                        foreach (var plugin in Directory.EnumerateFiles(
                                     sourcePlugins,
                                     "*.smx",
                                     SearchOption.TopDirectoryOnly))
                        {
                            var destination = Path.Combine(
                                destinationPlugins,
                                Path.GetFileName(plugin));

                            BackupFile(
                                destination,
                                Path.Combine(
                                    backup,
                                    "addons",
                                    "sourcemod",
                                    "plugins",
                                    Path.GetFileName(plugin)));

                            File.Copy(plugin, destination, true);
                            installed.Add(Path.Combine(
                                "addons",
                                "sourcemod",
                                "plugins",
                                Path.GetFileName(plugin)));
                        }
                    }

                    break;
                }

                case FrameworkInstallMode.MetaMod:
                {
                    var source = Path.Combine(packageRoot, "addons", "metamod");
                    if (!Directory.Exists(source))
                        throw new InvalidDataException(
                            "The package does not contain addons/metamod.");

                    var destination = Path.Combine(tfRoot, "addons", "metamod");

                    BackupDirectory(
                        destination,
                        Path.Combine(backup, "addons", "metamod"));

                    CopyDirectory(
                        source,
                        destination,
                        installed,
                        Path.Combine("addons", "metamod"));

                    break;
                }

                default:
                    throw new InvalidOperationException(
                        "Unknown framework installation mode.");
            }

            await _log.WriteAsync(
                "Repository",
                $"Updated {item.Name}. Existing configuration and custom plugins were preserved.");

            if (wasRunning)
            {
                var restart = await _server.StartAsync(cancellationToken);
                if (!restart.Success)
                    return ContentImportResult.Fail(
                        $"Framework files were updated, but the server did not restart: {restart.Message}");
            }

            return ContentImportResult.Ok(
                wasRunning
                    ? $"{item.Name} was updated and the server restarted."
                    : $"{item.Name} was updated. Start the server when ready.",
                true,
                installed);
        }
        catch (Exception ex)
        {
            await _log.WriteAsync(
                "Repository",
                $"Framework update failed: {ex.Message}",
                "Error");

            if (wasRunning)
            {
                try
                {
                    await _server.StartAsync(cancellationToken);
                }
                catch
                {
                    // The original error is more useful to the user.
                }
            }

            return ContentImportResult.Fail(
                $"Framework update failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(stage))
                    Directory.Delete(stage, true);
            }
            catch
            {
                // Temporary cleanup can wait.
            }
        }
    }

    private static void ExtractZipSafely(
        string archivePath,
        string destinationRoot)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var safeRoot = Path.GetFullPath(destinationRoot) +
            Path.DirectorySeparatorChar;

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            var relative = entry.FullName
                .Replace('/', Path.DirectorySeparatorChar)
                .TrimStart(Path.DirectorySeparatorChar);

            var destination = Path.GetFullPath(
                Path.Combine(destinationRoot, relative));

            if (!destination.StartsWith(
                    safeRoot,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "The framework archive contains an unsafe path.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, true);
        }
    }

    private static string LocatePackageRoot(string stage)
    {
        if (Directory.Exists(Path.Combine(stage, "addons")))
            return stage;

        var candidates = Directory.EnumerateDirectories(
                stage,
                "*",
                SearchOption.AllDirectories)
            .Where(path => Directory.Exists(Path.Combine(path, "addons")))
            .OrderBy(path => path.Count(ch => ch == Path.DirectorySeparatorChar))
            .ToArray();

        return candidates.FirstOrDefault() ?? stage;
    }

    private static void BackupDirectory(
        string source,
        string backup)
    {
        if (!Directory.Exists(source))
            return;

        CopyDirectory(source, backup, null, string.Empty);
    }

    private static void BackupFile(
        string source,
        string backup)
    {
        if (!File.Exists(source))
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.Copy(source, backup, true);
    }

    private static void CopyDirectory(
        string source,
        string destination,
        ICollection<string>? installed,
        string relativeRoot)
    {
        Directory.CreateDirectory(destination);

        foreach (var directory in Directory.EnumerateDirectories(
                     source,
                     "*",
                     SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }

        foreach (var file in Directory.EnumerateFiles(
                     source,
                     "*",
                     SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destinationFile = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            File.Copy(file, destinationFile, true);

            installed?.Add(
                string.IsNullOrWhiteSpace(relativeRoot)
                    ? relative
                    : Path.Combine(relativeRoot, relative));
        }
    }

    private async Task<Uri> ResolveDownloadUriAsync(
        RepositoryDownload item,
        CancellationToken cancellationToken)
    {
        return item.Resolver switch
        {
            DownloadResolver.GitHubLatestRelease =>
                await ResolveGitHubLatestAssetAsync(
                    item,
                    cancellationToken),
            DownloadResolver.AlliedModdersLatestPointer =>
                await ResolveAlliedModdersPointerAsync(
                    item,
                    cancellationToken),
            _ => ResolveDirectUri(item)
        };
    }

    private static Uri ResolveDirectUri(
        RepositoryDownload item)
    {
        if (!Uri.TryCreate(
                item.DownloadUrl,
                UriKind.Absolute,
                out var uri))
        {
            throw new InvalidDataException(
                "The repository entry does not contain a valid download URL.");
        }

        return uri;
    }

    private async Task<Uri> ResolveAlliedModdersPointerAsync(
        RepositoryDownload item,
        CancellationToken cancellationToken)
    {
        var uri = ResolveDirectUri(item);

        using var response = await _http.GetAsync(
            uri,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        var latestFileName = (await response.Content.ReadAsStringAsync(
            cancellationToken)).Trim();

        latestFileName = latestFileName
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty)
            .Trim();

        if (string.IsNullOrWhiteSpace(latestFileName) ||
            latestFileName.IndexOfAny(
                Path.GetInvalidFileNameChars()) >= 0 ||
            latestFileName.Contains('/') ||
            latestFileName.Contains('\\') ||
            !latestFileName.EndsWith(
                ".zip",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"The official latest-build pointer returned an invalid file name: '{latestFileName}'.");
        }

        item.AssetName = latestFileName;
        item.DownloadUrl = new Uri(uri, latestFileName).ToString();
        return new Uri(item.DownloadUrl);
    }

    private async Task<Uri> ResolveGitHubLatestAssetAsync(
        RepositoryDownload item,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.GitHubOwner) ||
            string.IsNullOrWhiteSpace(item.GitHubRepository))
        {
            throw new InvalidDataException(
                "The curated GitHub entry is missing its repository identity.");
        }

        var url =
            $"https://api.github.com/repos/{Uri.EscapeDataString(item.GitHubOwner)}/" +
            $"{Uri.EscapeDataString(item.GitHubRepository)}/releases?per_page=10";

        using var response = await _http.GetAsync(
            url,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(
                cancellationToken);

        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken);

        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException(
                "GitHub returned an unexpected release response.");
        }

        var candidates = new List<GitHubAssetCandidate>();
        var use64Bit = _settings.Current.ServerExecutable.Contains(
            "64",
            StringComparison.OrdinalIgnoreCase);

        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty(
                    "draft",
                    out var draft) &&
                draft.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var releaseTag = GetString(release, "tag_name");
            var releaseUrl = GetString(release, "html_url");
            var prerelease =
                release.TryGetProperty(
                    "prerelease",
                    out var prereleaseValue) &&
                prereleaseValue.ValueKind == JsonValueKind.True;

            if (!release.TryGetProperty(
                    "assets",
                    out var assets) ||
                assets.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var asset in assets.EnumerateArray())
            {
                var assetName = GetString(asset, "name");
                var extension = Path.GetExtension(assetName);

                if (!SupportedExtensions.Contains(extension))
                    continue;

                var downloadUrl = GetString(
                    asset,
                    "browser_download_url");

                if (string.IsNullOrWhiteSpace(downloadUrl))
                    continue;

                var score = ScoreGitHubAsset(
                    assetName,
                    item.AssetPattern,
                    use64Bit,
                    prerelease);

                candidates.Add(new GitHubAssetCandidate
                {
                    Name = assetName,
                    DownloadUrl = downloadUrl,
                    ReleaseUrl = releaseUrl,
                    ReleaseTag = releaseTag,
                    SizeBytes = GetInt64(asset, "size"),
                    Score = score
                });
            }
        }

        var selected = candidates
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.SizeBytes)
            .FirstOrDefault();

        if (selected is null)
        {
            throw new InvalidDataException(
                $"No supported release asset was found for {item.GitHubOwner}/{item.GitHubRepository}.");
        }

        if (selected.Score < -50)
        {
            throw new InvalidDataException(
                $"Only architecture-incompatible release assets were found for {item.GitHubOwner}/{item.GitHubRepository}.");
        }

        item.AssetName = selected.Name;
        item.DownloadUrl = selected.DownloadUrl;
        item.SizeBytes = selected.SizeBytes;
        item.Version = string.IsNullOrWhiteSpace(selected.ReleaseTag)
            ? item.Version
            : selected.ReleaseTag;

        if (!string.IsNullOrWhiteSpace(selected.ReleaseUrl))
            item.SourceUrl = selected.ReleaseUrl;

        return new Uri(selected.DownloadUrl);
    }

    private static int ScoreGitHubAsset(
        string assetName,
        string assetPattern,
        bool use64Bit,
        bool prerelease)
    {
        var score = prerelease ? -10 : 10;
        var lower = assetName.ToLowerInvariant();
        var extension = Path.GetExtension(lower);

        if (!string.IsNullOrWhiteSpace(assetPattern) &&
            lower.Contains(
                assetPattern.ToLowerInvariant(),
                StringComparison.Ordinal))
        {
            score += 100;
        }

        if (lower.Contains("windows", StringComparison.Ordinal) ||
            lower.Contains("win", StringComparison.Ordinal))
        {
            score += 35;
        }

        if (extension == ".zip")
            score += 25;
        else if (extension == ".smx")
            score += 20;

        if (lower.Contains("source", StringComparison.Ordinal) ||
            lower.Contains("src", StringComparison.Ordinal) ||
            lower.Contains("symbols", StringComparison.Ordinal) ||
            lower.Contains("debug", StringComparison.Ordinal))
        {
            score -= 40;
        }

        var indicates64 =
            lower.Contains("x64", StringComparison.Ordinal) ||
            lower.Contains("win64", StringComparison.Ordinal) ||
            lower.Contains("amd64", StringComparison.Ordinal);

        var indicates32 =
            lower.Contains("x86", StringComparison.Ordinal) ||
            lower.Contains("win32", StringComparison.Ordinal) ||
            lower.Contains("32bit", StringComparison.Ordinal);

        if (use64Bit)
        {
            if (indicates64)
                score += 30;
            if (indicates32 && !indicates64)
                score -= 100;
        }
        else
        {
            if (indicates32)
                score += 30;
            if (indicates64 && !indicates32)
                score -= 100;
        }

        return score;
    }

    private RepositoryItemModel Cache(
        RepositoryDownload item)
    {
        item.Id = Guid.NewGuid().ToString("N");
        item.LastSeen = DateTimeOffset.Now;
        _cache[item.Id] = item;

        return new RepositoryItemModel
        {
            Id = item.Id,
            Provider = item.Provider,
            Name = item.Name,
            Type = item.Type,
            Version = item.Version,
            Description = item.Description,
            AssetName = item.AssetName,
            SourceUrl = item.SourceUrl,
            PreviewUrl = item.PreviewUrl,
            SizeBytes = item.SizeBytes,
            RestartRequired = item.RestartRequired,
            TrustedSource = item.TrustedSource,
            Installable = item.Installable,
            StatusMessage = item.StatusMessage,
            Compatibility = item.Compatibility
        };
    }

    private void PruneCache()
    {
        var cutoff = DateTimeOffset.Now.AddHours(-2);
        foreach (var pair in _cache)
        {
            if (pair.Value.LastSeen < cutoff)
                _cache.TryRemove(pair.Key, out _);
        }
    }

    private static string NormalizeProvider(string? provider)
    {
        var value = (provider ?? string.Empty).Trim();

        return value.ToLowerInvariant() switch
        {
            "github" or "github search" => "GitHub Search",
            "gamebanana" or "gamebanana maps & mods" =>
                "GameBanana Maps & Mods",
            "steam workshop" or "steam workshop item" or "workshop" =>
                "Steam Workshop Item",
            "direct" or "direct url" => "Direct URL",
            "curated" or "curated catalog" or "" => "Curated Catalog",
            _ => value
        };
    }

    private void SetProviderHealth(
        string provider,
        bool healthy,
        string message,
        int resultCount,
        bool fromCache)
    {
        _providerHealth[NormalizeProvider(provider)] =
            new RepositoryProviderHealthModel
            {
                Provider = NormalizeProvider(provider),
                Healthy = healthy,
                Message = message,
                ResultCount = resultCount,
                FromCache = fromCache
            };
    }

    private string GetSearchCachePath(
        string provider,
        string query,
        int page)
    {
        var key = $"{NormalizeProvider(provider)}|{query.Trim()}|{page}";
        var hash = Convert.ToHexString(
                SHA256.HashData(
                    Encoding.UTF8.GetBytes(key)))
            .ToLowerInvariant();

        return Path.Combine(
            _cacheDirectory,
            hash + ".json");
    }

    private void SaveSearchCache(
        string provider,
        string query,
        int page,
        IReadOnlyList<RepositoryItemModel> results)
    {
        try
        {
            var downloads = results
                .Select(result =>
                    _cache.TryGetValue(result.Id, out var download)
                        ? download
                        : null)
                .Where(download => download is not null)
                .Cast<RepositoryDownload>()
                .Select(download => download.CloneForStorage())
                .ToArray();

            if (downloads.Length == 0)
                return;

            Directory.CreateDirectory(_cacheDirectory);
            File.WriteAllText(
                GetSearchCachePath(provider, query, page),
                JsonSerializer.Serialize(downloads, _json),
                new UTF8Encoding(false));
        }
        catch
        {
            // Search remains usable even if a cache file cannot be written.
        }
    }

    private IReadOnlyList<RepositoryItemModel> LoadSearchCache(
        string provider,
        string query,
        int page)
    {
        try
        {
            var path = GetSearchCachePath(
                provider,
                query,
                page);

            if (!File.Exists(path))
                return [];

            var age = DateTimeOffset.UtcNow -
                      new DateTimeOffset(
                          File.GetLastWriteTimeUtc(path),
                          TimeSpan.Zero);

            if (age > TimeSpan.FromDays(14))
                return [];

            var downloads = JsonSerializer.Deserialize<RepositoryDownload[]>(
                File.ReadAllText(path),
                _json) ?? [];

            return downloads
                .Where(download =>
                    !string.IsNullOrWhiteSpace(download.Name))
                .Select(download =>
                {
                    download.Id = string.Empty;
                    download.LastSeen = DateTimeOffset.Now;
                    download.StatusMessage =
                        string.IsNullOrWhiteSpace(download.StatusMessage)
                            ? "Loaded from Forrest's repository cache."
                            : download.StatusMessage +
                              " Loaded from Forrest's repository cache.";
                    return Cache(download);
                })
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static IEnumerable<int> ExtractGameBananaIds(
        JsonElement element)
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
            element.TryGetInt32(out var directId))
        {
            yield return directId;
            yield break;
        }

        if (element.ValueKind != JsonValueKind.Object)
            yield break;

        foreach (var property in element.EnumerateObject())
        {
            var normalized = NormalizeJsonKey(property.Name);

            if (normalized is "id" or "itemid" or "submissionid")
            {
                if (property.Value.TryGetInt32(out var numericId))
                {
                    yield return numericId;
                }
                else if (property.Value.ValueKind == JsonValueKind.String &&
                         int.TryParse(
                             property.Value.GetString(),
                             out numericId))
                {
                    yield return numericId;
                }

                continue;
            }

            if (int.TryParse(property.Name, out var keyedId) &&
                property.Value.ValueKind is
                    JsonValueKind.Object or
                    JsonValueKind.Array)
            {
                yield return keyedId;
            }

            if (property.Value.ValueKind is
                    JsonValueKind.Object or
                    JsonValueKind.Array)
            {
                foreach (var id in ExtractGameBananaIds(property.Value))
                    yield return id;
            }
        }
    }

    private static bool HasGameBananaError(
        JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var property in element.EnumerateObject())
        {
            if (!NormalizeJsonKey(property.Name).Contains(
                    "error",
                    StringComparison.Ordinal))
            {
                continue;
            }

            return property.Value.ValueKind switch
            {
                JsonValueKind.Null => false,
                JsonValueKind.False => false,
                JsonValueKind.String =>
                    !string.IsNullOrWhiteSpace(
                        property.Value.GetString()),
                _ => true
            };
        }

        return false;
    }

    private static IEnumerable<JsonElement> EnumerateGameBananaFiles(
        JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var key = NormalizeJsonKey(property.Name);
                if (key.Contains("afiles", StringComparison.Ordinal) ||
                    key is "files" or "filelist")
                {
                    foreach (var file in EnumerateFileContainer(
                                 property.Value))
                    {
                        yield return file;
                    }
                }
            }

            foreach (var property in element.EnumerateObject())
            {
                if (property.Value.ValueKind is
                        JsonValueKind.Object or
                        JsonValueKind.Array)
                {
                    foreach (var file in EnumerateGameBananaFiles(
                                 property.Value))
                    {
                        yield return file;
                    }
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

        if (!string.IsNullOrWhiteSpace(
                GetStringByCandidates(
                    container,
                    "_sDownloadUrl",
                    "sDownloadUrl",
                    "downloadUrl",
                    "download_url",
                    "download")))
        {
            yield return container;
            yield break;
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
        if (element.ValueKind != JsonValueKind.Object)
            return string.Empty;

        var normalizedCandidates = candidates
            .Select(NormalizeJsonKey)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var property in element.EnumerateObject())
        {
            if (!normalizedCandidates.Contains(
                    NormalizeJsonKey(property.Name)))
            {
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.String)
                return property.Value.GetString() ?? string.Empty;

            if (property.Value.ValueKind == JsonValueKind.Number)
                return property.Value.ToString();
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                var nested = GetStringByCandidates(
                    property.Value,
                    candidates);

                if (!string.IsNullOrWhiteSpace(nested))
                    return nested;
            }
        }

        return string.Empty;
    }

    private static long GetInt64ByCandidates(
        JsonElement element,
        params string[] candidates)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return 0;

        var normalizedCandidates = candidates
            .Select(NormalizeJsonKey)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var property in element.EnumerateObject())
        {
            if (!normalizedCandidates.Contains(
                    NormalizeJsonKey(property.Name)))
            {
                continue;
            }

            if (property.Value.TryGetInt64(out var value))
                return value;

            if (property.Value.ValueKind == JsonValueKind.String &&
                long.TryParse(
                    property.Value.GetString(),
                    out value))
            {
                return value;
            }
        }

        return 0;
    }

    private static string NormalizeJsonKey(
        string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (char.IsLetterOrDigit(character))
                builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString();
    }

    private static void CollectIds(
        JsonElement element,
        ISet<int> ids)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                if (element.TryGetInt32(out var value) &&
                    value > 0)
                {
                    ids.Add(value);
                }
                break;

            case JsonValueKind.Array:
                foreach (var child in element.EnumerateArray())
                    CollectIds(child, ids);
                break;

            case JsonValueKind.Object:
                foreach (var property in
                         element.EnumerateObject())
                {
                    if (property.Name.Contains(
                            "id",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        CollectIds(property.Value, ids);
                    }
                    else if (property.Value.ValueKind is
                                 JsonValueKind.Array or
                                 JsonValueKind.Object)
                    {
                        CollectIds(property.Value, ids);
                    }
                }
                break;
        }
    }

    private static JsonElement? FindArray(
        JsonElement element,
        string nameFragment)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in
                     element.EnumerateObject())
            {
                if (property.Name.Contains(
                        nameFragment,
                        StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind ==
                        JsonValueKind.Array)
                {
                    return property.Value;
                }

                var nested = FindArray(
                    property.Value,
                    nameFragment);

                if (nested is not null)
                    return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                var nested = FindArray(
                    child,
                    nameFragment);

                if (nested is not null)
                    return nested;
            }
        }

        return null;
    }

    private static string FindString(
        JsonElement element,
        string nameFragment)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in
                     element.EnumerateObject())
            {
                if (property.Name.Contains(
                        nameFragment,
                        StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind ==
                        JsonValueKind.String)
                {
                    return property.Value.GetString() ??
                           string.Empty;
                }

                if (property.Value.ValueKind is
                        JsonValueKind.Object or
                        JsonValueKind.Array)
                {
                    var nested = FindString(
                        property.Value,
                        nameFragment);

                    if (!string.IsNullOrWhiteSpace(nested))
                        return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                var nested = FindString(
                    child,
                    nameFragment);

                if (!string.IsNullOrWhiteSpace(nested))
                    return nested;
            }
        }

        return string.Empty;
    }

    private static long FindInt64(
        JsonElement element,
        string nameFragment)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return 0;

        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Contains(
                    nameFragment,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.TryGetInt64(out var value))
                return value;

            if (property.Value.ValueKind ==
                    JsonValueKind.String &&
                long.TryParse(
                    property.Value.GetString(),
                    out value))
            {
                return value;
            }
        }

        return 0;
    }

    private static string GetString(
        JsonElement element,
        string name)
    {
        return element.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static long GetInt64(
        JsonElement element,
        string name)
    {
        return element.TryGetProperty(name, out var value) &&
               value.TryGetInt64(out var result)
            ? result
            : 0;
    }

    private static string SingularGameBananaType(
        string value) =>
        value.ToLowerInvariant() switch
        {
            "maps" => "Map",
            "tools" => "Tool",
            _ => "Mod"
        };

    private static string DetectRepositoryType(
        string assetName)
    {
        var extension =
            Path.GetExtension(assetName).ToLowerInvariant();

        if (extension is ".bsp" or ".bz2" ||
            assetName.Contains(
                "map",
                StringComparison.OrdinalIgnoreCase))
        {
            return "Map Package";
        }

        if (extension == ".smx")
            return "SourceMod Plugin";

        if (extension == ".vpk")
            return "VPK Mod";

        return "Add-on Package";
    }

    private static bool RequiresRestart(
        string assetName)
    {
        var extension =
            Path.GetExtension(assetName).ToLowerInvariant();

        return extension is ".vpk" or ".zip" ||
               assetName.Contains(
                   "sourcemod",
                   StringComparison.OrdinalIgnoreCase) ||
               assetName.Contains(
                   "metamod",
                   StringComparison.OrdinalIgnoreCase);
    }

    private static string DescribeCompatibility(
        string assetName)
    {
        if (assetName.Contains(
                "windows",
                StringComparison.OrdinalIgnoreCase))
        {
            return "Windows";
        }

        return "Review publisher compatibility";
    }

    private static string StripHtml(
        string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var withoutTags = Regex.Replace(
            value,
            "<[^>]+>",
            " ");

        return System.Net.WebUtility.HtmlDecode(
                Regex.Replace(
                    withoutTags,
                    @"\s+",
                    " "))
            .Trim();
    }

    private static string SafeFileName(
        string value)
    {
        var fileName = Path.GetFileName(value);
        foreach (var invalid in
                 Path.GetInvalidFileNameChars())
        {
            fileName = fileName.Replace(invalid, '_');
        }

        return string.IsNullOrWhiteSpace(fileName)
            ? "repository-download.zip"
            : fileName;
    }

    public void Dispose()
    {
        _http.Dispose();
        _cache.Clear();
    }

    private sealed class RepositoryDownload
    {
        public RepositoryDownload()
        {
        }

        public string Id { get; set; } = string.Empty;
        public string Provider { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string AssetName { get; set; } = string.Empty;
        public string DownloadUrl { get; set; } = string.Empty;
        public string SourceUrl { get; set; } = string.Empty;
        public string PreviewUrl { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public bool RestartRequired { get; set; }
        public bool TrustedSource { get; set; }
        public bool Installable { get; set; } = true;
        public string StatusMessage { get; set; } = string.Empty;
        public string Compatibility { get; set; } = string.Empty;
        public DateTimeOffset LastSeen { get; set; }
        public FrameworkInstallMode InstallMode { get; set; }
        public DownloadResolver Resolver { get; set; }
        public long WorkshopId { get; set; }
        public string GitHubOwner { get; set; } = string.Empty;
        public string GitHubRepository { get; set; } = string.Empty;
        public string AssetPattern { get; set; } = string.Empty;

        public RepositoryDownload CloneForStorage()
        {
            return new RepositoryDownload
            {
                Provider = Provider,
                Name = Name,
                Type = Type,
                Version = Version,
                Description = Description,
                AssetName = AssetName,
                DownloadUrl = DownloadUrl,
                SourceUrl = SourceUrl,
                PreviewUrl = PreviewUrl,
                SizeBytes = SizeBytes,
                RestartRequired = RestartRequired,
                TrustedSource = TrustedSource,
                Installable = Installable,
                StatusMessage = StatusMessage,
                Compatibility = Compatibility,
                InstallMode = InstallMode,
                Resolver = Resolver,
                WorkshopId = WorkshopId,
                GitHubOwner = GitHubOwner,
                GitHubRepository = GitHubRepository,
                AssetPattern = AssetPattern
            };
        }
    }

    private sealed class GitHubRepositorySearchResult
    {
        public string Owner { get; set; } = string.Empty;
        public string Repository { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string SourceUrl { get; set; } = string.Empty;
        public long Stars { get; set; }
    }

    private sealed class GitHubAssetCandidate
    {
        public string Name { get; set; } = string.Empty;
        public string DownloadUrl { get; set; } = string.Empty;
        public string ReleaseUrl { get; set; } = string.Empty;
        public string ReleaseTag { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public int Score { get; set; }
    }

    private enum DownloadResolver
    {
        Direct,
        AlliedModdersLatestPointer,
        GitHubLatestRelease
    }

    private enum FrameworkInstallMode
    {
        None,
        SourceMod,
        MetaMod,
        SteamWorkshop
    }
}
