using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ForrestTF2Manager.Shared;
using Microsoft.AspNetCore.Http;

namespace ForrestTF2Manager.Service.Managers;

public sealed class ContentManager
{
    private const long MaximumPackageBytes = 2L * 1024 * 1024 * 1024;
    private const long MaximumExpandedBytes = 8L * 1024 * 1024 * 1024;
    private const int MaximumArchiveEntries = 25000;

    private static readonly HashSet<string> SupportedPackageExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".bsp", ".nav", ".res", ".txt", ".vpk", ".smx", ".sp",
            ".zip", ".7z", ".rar", ".tar", ".tgz", ".gz"
        };

    private static readonly HashSet<string> TfRoots =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "addons", "bin", "cfg", "custom", "download", "maps",
            "materials", "models", "particles", "resource", "scripts",
            "sound"
        };

    private static readonly HashSet<string> InstructionFileNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "readme", "install", "installation", "instructions", "configuration", "setup"
        };

    private readonly SettingsStore _settings;
    private readonly LogHub _log;
    private readonly ServerProcessManager _server;
    private readonly FastDlManager _fastDl;
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public ContentManager(
        SettingsStore settings,
        LogHub log,
        ServerProcessManager server,
        FastDlManager fastDl)
    {
        _settings = settings;
        _log = log;
        _server = server;
        _fastDl = fastDl;
        Directory.CreateDirectory(ManifestDirectory);
        Directory.CreateDirectory(DisabledDirectory);
        Directory.CreateDirectory(InstallReportDirectory);
        Directory.CreateDirectory(InstructionDirectory);
    }

    private string TfRoot => Path.Combine(_settings.Current.ServerPath, "tf");
    private string ManifestDirectory => Path.Combine(_settings.DataDirectory, "Content", "Manifests");
    private string DisabledDirectory => Path.Combine(_settings.DataDirectory, "Content", "Disabled");
    private string InstallReportDirectory => Path.Combine(_settings.DataDirectory, "Content", "InstallReports");
    private string InstructionDirectory => Path.Combine(_settings.DataDirectory, "Content", "Instructions");

    public IReadOnlyList<ContentItemModel> List()
    {
        Directory.CreateDirectory(ManifestDirectory);
        var items = new List<ContentItemModel>();
        foreach (var file in Directory.EnumerateFiles(ManifestDirectory, "*.json"))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<ContentManifest>(File.ReadAllText(file), _json);
                if (manifest is null) continue;
                items.Add(ToModel(manifest));
            }
            catch
            {
                // A damaged historical manifest should not prevent the manager from opening.
            }
        }

        return items
            .OrderBy(x => x.Type)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<ContentImportResult> ImportAsync(
        IFormFile file,
        bool restartIfNeeded,
        CancellationToken cancellationToken = default)
    {
        if (file.Length <= 0)
            return ContentImportResult.Fail("The selected package is empty.");
        if (file.Length > MaximumPackageBytes)
            return ContentImportResult.Fail("The selected package exceeds the 2 GB download/import safety limit.");

        var originalName = Path.GetFileName(file.FileName);
        if (!string.Equals(originalName, file.FileName, StringComparison.Ordinal))
            return ContentImportResult.Fail("The import filename contains an invalid path.");

        var uploadRoot = Path.Combine(
            _settings.DataDirectory,
            "Uploads",
            "Incoming",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(uploadRoot);
        var uploadedPath = Path.Combine(uploadRoot, originalName);

        try
        {
            await using (var stream = new FileStream(
                             uploadedPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             1024 * 1024,
                             true))
            {
                await file.CopyToAsync(stream, cancellationToken);
            }

            return await InstallPackageAsync(
                uploadedPath,
                originalName,
                restartIfNeeded,
                new ContentPackageInstallMetadata
                {
                    DisplayName = Path.GetFileNameWithoutExtension(originalName),
                    SourceName = "Manual import",
                    AllowSourceBuild = true
                },
                cancellationToken);
        }
        finally
        {
            try
            {
                if (Directory.Exists(uploadRoot))
                    Directory.Delete(uploadRoot, true);
            }
            catch
            {
                // A later cleanup pass can remove a locked temporary upload.
            }
        }
    }

    public async Task<ContentImportResult> InstallPackageAsync(
        string packagePath,
        string originalName,
        bool restartIfNeeded,
        ContentPackageInstallMetadata? metadata = null,
        CancellationToken cancellationToken = default)
    {
        metadata ??= new ContentPackageInstallMetadata();
        var installationId = Guid.NewGuid().ToString("N");
        var steps = new List<InstallationStepModel>();
        var workRoot = Path.Combine(
            _settings.DataDirectory,
            "Uploads",
            "Staging",
            installationId);
        var stagedPackage = Path.Combine(workRoot, "Package", Path.GetFileName(originalName));
        var extractRoot = Path.Combine(workRoot, "Extracted");
        var builtRoot = Path.Combine(workRoot, "Built");
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backupRoot = Path.Combine(
            _settings.DataDirectory,
            "Backups",
            "Content",
            timestamp + "-" + installationId);

        var committed = new List<CommittedFile>();
        var installed = new List<string>();
        var builtArtifacts = new List<string>();
        var configurationChanges = new List<string>();
        var detectedMaps = new List<string>();
        var detectedPlugins = new List<string>();
        var instructions = new List<string>();
        var packageName = FirstNonEmpty(metadata.DisplayName, Path.GetFileNameWithoutExtension(originalName));
        var packageType = FirstNonEmpty(metadata.DeclaredType, "TF2 Add-on Package");
        var packageVersion = metadata.Version;
        var reportPath = string.Empty;
        var manifestSaved = false;

        Directory.CreateDirectory(Path.GetDirectoryName(stagedPackage)!);
        Directory.CreateDirectory(extractRoot);
        Directory.CreateDirectory(builtRoot);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidatePackageExtension(originalName);
            var packageInfo = new FileInfo(packagePath);
            if (!packageInfo.Exists)
                throw new FileNotFoundException("The downloaded package could not be found.", packagePath);
            if (packageInfo.Length <= 0)
                throw new InvalidDataException("The downloaded package is empty.");
            if (packageInfo.Length > MaximumPackageBytes)
                throw new InvalidDataException("The downloaded package exceeds the 2 GB safety limit.");

            await AddStepAsync(
                steps,
                "Inspection",
                "Completed",
                $"Accepted '{originalName}' for managed installation.",
                $"Compressed size: {packageInfo.Length:N0} bytes. Installation ID: {installationId}.");

            File.Copy(packagePath, stagedPackage, true);
            await AddStepAsync(
                steps,
                "Staging",
                "Completed",
                "Copied the package into Forrest's isolated staging area.",
                stagedPackage);

            var contentRoot = await ExpandPackageAsync(
                stagedPackage,
                originalName,
                extractRoot,
                steps,
                cancellationToken);

            var definition = LoadPackageDefinition(contentRoot);
            if (definition is not null)
            {
                packageName = FirstNonEmpty(definition.Name, packageName);
                packageType = FirstNonEmpty(definition.Type, packageType);
                packageVersion = FirstNonEmpty(definition.Version, packageVersion);
                instructions.AddRange(definition.PostInstallInstructions.Where(x => !string.IsNullOrWhiteSpace(x)));
                await AddStepAsync(
                    steps,
                    "Manifest",
                    "Completed",
                    "Loaded forrest-package.json and applied its declared installation rules.",
                    $"Schema {definition.SchemaVersion}; {definition.Files.Count} file rule(s); {definition.ConfigEdits.Count} configuration edit(s); {definition.Build.Count} build rule(s).");
            }
            else
            {
                await AddStepAsync(
                    steps,
                    "Manifest",
                    "Info",
                    "No forrest-package.json was present; Forrest will use TF2-aware package detection.");
            }

            instructions.AddRange(metadata.PostInstallInstructions.Where(x => !string.IsNullOrWhiteSpace(x)));
            instructions.AddRange(PreserveInstructionDocuments(contentRoot, installationId, steps));

            var plan = BuildInstallPlan(contentRoot, definition, steps);
            if (plan.Count == 0)
            {
                throw new InvalidDataException(
                    "Forrest inspected the package but found no supported TF2 server files. " +
                    "The archive may contain client-only content, unsupported source code, or an unfamiliar folder layout. " +
                    "A package author can add forrest-package.json to declare exact destinations.");
            }

            packageType = DetectType(plan, packageType);
            await AddStepAsync(
                steps,
                "Analysis",
                "Completed",
                $"Identified this download as '{packageType}'.",
                BuildPlanSummary(plan));

            var compiled = await CompileSourcePawnAsync(
                contentRoot,
                builtRoot,
                plan,
                definition,
                metadata.AllowSourceBuild,
                steps,
                cancellationToken);
            foreach (var artifact in compiled)
            {
                if (plan.All(x => !x.RelativePath.Equals(artifact.RelativePath, StringComparison.OrdinalIgnoreCase)))
                    plan.Add(artifact);
                builtArtifacts.Add(artifact.RelativePath);
            }

            foreach (var item in plan
                         .GroupBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase)
                         .Select(group => group.Last())
                         .OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = SafeTfPath(item.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var backupPath = string.Empty;
                if (File.Exists(destination))
                {
                    backupPath = Path.Combine(backupRoot, item.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                    File.Copy(destination, backupPath, true);
                }

                File.Copy(item.SourcePath, destination, true);
                committed.Add(new CommittedFile(destination, backupPath));
                installed.Add(item.RelativePath);

                if (item.RelativePath.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase))
                {
                    var map = Path.GetFileNameWithoutExtension(item.RelativePath);
                    if (!detectedMaps.Contains(map, StringComparer.OrdinalIgnoreCase))
                        detectedMaps.Add(map);
                }

                if (item.RelativePath.EndsWith(".smx", StringComparison.OrdinalIgnoreCase))
                {
                    var plugin = Path.GetFileName(item.RelativePath);
                    if (!detectedPlugins.Contains(plugin, StringComparer.OrdinalIgnoreCase))
                        detectedPlugins.Add(plugin);
                }

                await AddStepAsync(
                    steps,
                    "File deployment",
                    "Completed",
                    $"Installed {item.RelativePath}.",
                    string.IsNullOrWhiteSpace(backupPath)
                        ? "New server file."
                        : $"The previous file was backed up to {backupPath}.");
            }

            if (definition is not null && definition.ConfigEdits.Count > 0)
            {
                foreach (var edit in definition.ConfigEdits)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var change = ApplyConfigurationEdit(edit, backupRoot, committed);
                    if (!string.IsNullOrWhiteSpace(change))
                    {
                        configurationChanges.Add(change);
                        await AddStepAsync(
                            steps,
                            "Configuration",
                            "Completed",
                            change);
                    }
                }
            }

            if (detectedMaps.Count > 0)
            {
                await AddStepAsync(
                    steps,
                    "Map registration",
                    "Completed",
                    $"Registered {detectedMaps.Count} map(s) with the live map inventory.",
                    "The Maps tab and dashboard selector read the TF2 maps directory directly, so no second import is required.");
            }

            var restartRequired = plan.Any(x => IsRestartSensitive(x.RelativePath));
            var manifest = new ContentManifest
            {
                Id = installationId,
                Name = packageName,
                Type = packageType,
                Version = packageVersion,
                Source = metadata.SourceName,
                SourceUrl = metadata.SourceUrl,
                SourceFile = originalName,
                InstalledAt = DateTimeOffset.Now,
                Enabled = true,
                RestartRequired = restartRequired,
                Files = installed.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                DetectedMaps = detectedMaps,
                DetectedPlugins = detectedPlugins,
                BuiltArtifacts = builtArtifacts,
                ConfigurationChanges = configurationChanges,
                PostInstallInstructions = instructions
            };

            SaveManifest(manifest);
            manifestSaved = true;
            await AddStepAsync(
                steps,
                "Management record",
                "Completed",
                "Saved a managed-content manifest for enable, disable, backup, and removal operations.");

            await _fastDl.SyncInstalledFilesAsync(installed, cancellationToken);
            await AddStepAsync(
                steps,
                "FastDL",
                "Completed",
                "Submitted installed downloadable assets to the configured FastDL synchronization pipeline.");

            var restarted = false;
            if (restartIfNeeded && restartRequired && (await _server.GetStatusAsync(cancellationToken)).IsRunning)
            {
                await AddStepAsync(
                    steps,
                    "Server activation",
                    "Started",
                    "Restarting the TF2 server so plugin/framework changes become active.");
                var restart = await _server.RestartAsync(false, cancellationToken);
                restarted = restart.Success;
                if (!restart.Success)
                {
                    throw new InvalidOperationException(
                        $"All package files were installed, but the required server restart failed: {restart.Message}");
                }

                await AddStepAsync(
                    steps,
                    "Server activation",
                    "Completed",
                    "The TF2 server restarted successfully.");
            }
            else if (restartRequired)
            {
                instructions.Add("Restart the TF2 server before relying on newly installed plugins, extensions, frameworks, or VPK content.");
                await AddStepAsync(
                    steps,
                    "Server activation",
                    "Warning",
                    "A server restart is required to fully activate this package.");
            }

            if (detectedPlugins.Count > 0)
            {
                instructions.Add(
                    "After the restart, confirm plugin status with the SourceMod command: sm plugins list");
            }

            var summary = BuildSuccessSummary(
                packageName,
                packageType,
                installed,
                detectedMaps,
                detectedPlugins,
                builtArtifacts,
                configurationChanges,
                restarted,
                restartRequired);

            await AddStepAsync(
                steps,
                "Completion",
                "Completed",
                summary);

            var result = new ContentImportResult
            {
                Success = true,
                Message = summary,
                Summary = summary,
                RestartRequired = restartRequired,
                Restarted = restarted,
                InstallationId = installationId,
                PackageName = packageName,
                PackageType = packageType,
                PackageVersion = packageVersion,
                InstalledFiles = installed,
                DetectedMaps = detectedMaps,
                DetectedPlugins = detectedPlugins,
                BuiltArtifacts = builtArtifacts,
                ConfigurationChanges = configurationChanges,
                PostInstallInstructions = instructions.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Steps = steps
            };

            reportPath = await SaveInstallationReportAsync(result, metadata, originalName, cancellationToken);
            result.InstallationReportPath = reportPath;
            manifest.InstallationSummary = summary;
            manifest.InstallationReportPath = reportPath;
            SaveManifest(manifest);
            return result;
        }
        catch (Exception ex)
        {
            await AddStepAsync(
                steps,
                "Failure",
                "Failed",
                ExplainInstallationFailure(ex, originalName),
                ex.ToString());

            await RollBackCommittedFilesAsync(committed, steps);
            if (manifestSaved)
            {
                try
                {
                    var manifestPath = ManifestPath(installationId);
                    if (File.Exists(manifestPath))
                        File.Delete(manifestPath);
                }
                catch
                {
                    // The report will identify the incomplete cleanup.
                }
            }

            var failure = new ContentImportResult
            {
                Success = false,
                Message = ExplainInstallationFailure(ex, originalName),
                Summary = "Installation failed and Forrest attempted to restore every changed file.",
                InstallationId = installationId,
                PackageName = packageName,
                PackageType = packageType,
                PackageVersion = packageVersion,
                InstalledFiles = installed,
                DetectedMaps = detectedMaps,
                DetectedPlugins = detectedPlugins,
                BuiltArtifacts = builtArtifacts,
                ConfigurationChanges = configurationChanges,
                PostInstallInstructions = instructions,
                Steps = steps
            };

            try
            {
                reportPath = await SaveInstallationReportAsync(failure, metadata, originalName, cancellationToken);
                failure.InstallationReportPath = reportPath;
                failure.Message += $" Detailed installation report: {reportPath}";
            }
            catch (Exception reportException)
            {
                failure.Message += $" The failure report could not be saved: {reportException.Message}";
            }

            await _log.WriteAsync("Package Installer", failure.Message, "Error");
            return failure;
        }
        finally
        {
            try
            {
                if (Directory.Exists(workRoot))
                    Directory.Delete(workRoot, true);
            }
            catch
            {
                // Temporary cleanup can be retried during a future maintenance pass.
            }
        }
    }

    public async Task<ApiResult> SetEnabledAsync(
        string id,
        bool enabled,
        bool restartIfNeeded,
        CancellationToken cancellationToken = default)
    {
        var manifest = LoadManifest(id);
        if (manifest is null)
            return ApiResult.Fail("The selected managed content item was not found.");
        if (manifest.Enabled == enabled)
            return ApiResult.Ok(enabled ? "Content is already enabled." : "Content is already disabled.");

        var disabledRoot = Path.Combine(DisabledDirectory, manifest.Id);
        foreach (var relative in manifest.Files)
        {
            var live = SafeTfPath(relative);
            var disabled = Path.Combine(disabledRoot, relative);
            if (enabled)
            {
                if (!File.Exists(disabled)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(live)!);
                if (File.Exists(live)) File.Delete(live);
                File.Move(disabled, live, true);
            }
            else
            {
                if (!File.Exists(live)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(disabled)!);
                File.Move(live, disabled, true);
            }
        }

        manifest.Enabled = enabled;
        SaveManifest(manifest);
        await _log.WriteAsync("Content", $"{(enabled ? "Enabled" : "Disabled")} '{manifest.Name}'.");
        if (restartIfNeeded && manifest.RestartRequired && (await _server.GetStatusAsync(cancellationToken)).IsRunning)
            return await _server.RestartAsync(false, cancellationToken);

        return ApiResult.Ok(
            $"'{manifest.Name}' was {(enabled ? "enabled" : "disabled")}." +
            (manifest.RestartRequired ? " Restart the server to fully apply the change." : string.Empty));
    }

    public async Task<ApiResult> RemoveAsync(
        string id,
        bool restartIfNeeded,
        CancellationToken cancellationToken = default)
    {
        var manifest = LoadManifest(id);
        if (manifest is null)
            return ApiResult.Fail("The selected managed content item was not found.");

        var backupRoot = Path.Combine(
            _settings.DataDirectory,
            "Backups",
            "Content",
            "Removed-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + id);
        var disabledRoot = Path.Combine(DisabledDirectory, manifest.Id);

        foreach (var relative in manifest.Files)
        {
            var live = SafeTfPath(relative);
            var disabled = Path.Combine(disabledRoot, relative);
            var source = File.Exists(live) ? live : disabled;
            if (!File.Exists(source)) continue;
            var backup = Path.Combine(backupRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            File.Move(source, backup, true);
        }

        var manifestPath = ManifestPath(id);
        if (File.Exists(manifestPath)) File.Delete(manifestPath);
        try
        {
            if (Directory.Exists(disabledRoot))
                Directory.Delete(disabledRoot, true);
        }
        catch
        {
        }

        await _log.WriteAsync("Content", $"Removed managed content '{manifest.Name}' to backup storage.");
        if (restartIfNeeded && manifest.RestartRequired && (await _server.GetStatusAsync(cancellationToken)).IsRunning)
            return await _server.RestartAsync(false, cancellationToken);

        return ApiResult.Ok(
            $"'{manifest.Name}' was removed and backed up." +
            (manifest.RestartRequired ? " Restart the server to fully apply the change." : string.Empty));
    }

    private async Task<string> ExpandPackageAsync(
        string packagePath,
        string originalName,
        string extractRoot,
        List<InstallationStepModel> steps,
        CancellationToken cancellationToken)
    {
        var extension = PackageExtension(originalName);
        if (!IsArchive(extension))
        {
            var singleRoot = Path.Combine(extractRoot, "SingleFile");
            Directory.CreateDirectory(singleRoot);
            var destination = Path.Combine(singleRoot, Path.GetFileName(originalName));
            File.Copy(packagePath, destination, true);
            await AddStepAsync(
                steps,
                "Archive extraction",
                "Completed",
                "The download is a directly installable TF2 file; no archive extraction was required.");
            return singleRoot;
        }

        if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ExtractZipSafely(packagePath, extractRoot);
        }
        else
        {
            await ExtractWithExternalToolAsync(
                packagePath,
                extension,
                extractRoot,
                cancellationToken);
        }

        ValidateExtractedTree(extractRoot);
        var files = Directory.EnumerateFiles(extractRoot, "*", SearchOption.AllDirectories).ToArray();
        var expandedBytes = files.Sum(file => new FileInfo(file).Length);
        if (files.Length > MaximumArchiveEntries)
            throw new InvalidDataException($"The archive contains {files.Length:N0} files; the safety limit is {MaximumArchiveEntries:N0}.");
        if (expandedBytes > MaximumExpandedBytes)
            throw new InvalidDataException("The expanded archive exceeds the 8 GB safety limit.");

        await AddStepAsync(
            steps,
            "Archive extraction",
            "Completed",
            $"Unarchived {files.Length:N0} file(s) into the isolated staging area.",
            $"Expanded size: {expandedBytes:N0} bytes.");
        return extractRoot;
    }


    private static void ValidateExtractedTree(string extractRoot)
    {
        var safeRoot = Path.GetFullPath(extractRoot) + Path.DirectorySeparatorChar;
        foreach (var entry in Directory.EnumerateFileSystemEntries(extractRoot, "*", SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(entry);
            if (!full.StartsWith(safeRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The archive extracted content outside Forrest's staging directory.");

            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException(
                    $"The archive contains a symbolic link or reparse point that cannot be installed safely: {Path.GetRelativePath(extractRoot, entry)}");
            }
        }
    }

    private static void ExtractZipSafely(string zipPath, string extractRoot)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaximumArchiveEntries)
            throw new InvalidDataException($"The ZIP package exceeds the {MaximumArchiveEntries:N0}-entry safety limit.");

        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            ValidateArchiveEntryName(entry.FullName);
            expanded += entry.Length;
            if (expanded > MaximumExpandedBytes)
                throw new InvalidDataException("The ZIP package exceeds the 8 GB expanded-size safety limit.");

            var destination = SafeChildPath(extractRoot, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, true);
        }
    }

    private static async Task ExtractWithExternalToolAsync(
        string archivePath,
        string extension,
        string extractRoot,
        CancellationToken cancellationToken)
    {
        var fileName = Path.GetFileName(archivePath);
        var isCompressedTar = extension is ".tar" or ".tgz" ||
                              fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase);
        if (isCompressedTar)
        {
            var tar = FindExecutable("tar.exe", "tar");
            if (string.IsNullOrWhiteSpace(tar))
            {
                throw new InvalidDataException(
                    "This TAR/TGZ package requires Windows tar.exe, but Forrest could not locate it. " +
                    "Install a current Windows build or extract the package to ZIP format.");
            }

            var list = await RunProcessAsync(tar, ["-tf", archivePath], Path.GetDirectoryName(archivePath)!, cancellationToken);
            if (list.ExitCode != 0)
                throw new InvalidDataException($"tar.exe could not inspect the archive: {FirstNonEmpty(list.Error, list.Output)}");
            foreach (var line in list.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                ValidateArchiveEntryName(line.Trim());

            var extract = await RunProcessAsync(tar, ["-xf", archivePath, "-C", extractRoot], Path.GetDirectoryName(archivePath)!, cancellationToken);
            if (extract.ExitCode != 0)
                throw new InvalidDataException($"tar.exe could not extract the archive: {FirstNonEmpty(extract.Error, extract.Output)}");
            return;
        }

        if (extension.Equals(".gz", StringComparison.OrdinalIgnoreCase))
        {
            var outputName = Path.GetFileNameWithoutExtension(fileName);
            if (string.IsNullOrWhiteSpace(outputName))
                throw new InvalidDataException("The GZip package does not provide a usable output filename.");
            ValidateArchiveEntryName(outputName);
            var destination = SafeChildPath(extractRoot, outputName);
            await using var input = File.OpenRead(archivePath);
            await using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: false);
            await using var output = new FileStream(
                destination,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024,
                useAsync: true);
            await gzip.CopyToAsync(output, cancellationToken);
            return;
        }

        var sevenZip = FindSevenZip();
        if (string.IsNullOrWhiteSpace(sevenZip))
        {
            throw new InvalidDataException(
                $"The {extension.ToUpperInvariant()} package requires 7-Zip. Install 7-Zip, then retry the installation, or use a ZIP package.");
        }

        var listResult = await RunProcessAsync(
            sevenZip,
            ["l", "-slt", archivePath],
            Path.GetDirectoryName(archivePath)!,
            cancellationToken);
        if (listResult.ExitCode != 0)
            throw new InvalidDataException($"7-Zip could not inspect the archive: {FirstNonEmpty(listResult.Error, listResult.Output)}");

        foreach (var line in listResult.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("Path = ", StringComparison.OrdinalIgnoreCase))
                continue;
            var value = line[7..].Trim();
            if (string.Equals(value, archivePath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(value), Path.GetFileName(archivePath), StringComparison.OrdinalIgnoreCase))
                continue;
            ValidateArchiveEntryName(value);
        }

        var result = await RunProcessAsync(
            sevenZip,
            ["x", "-y", $"-o{extractRoot}", archivePath],
            Path.GetDirectoryName(archivePath)!,
            cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidDataException($"7-Zip could not extract the archive: {FirstNonEmpty(result.Error, result.Output)}");
    }

    private List<PlannedFile> BuildInstallPlan(
        string contentRoot,
        ForrestPackageDefinition? definition,
        List<InstallationStepModel> steps)
    {
        var planned = new List<PlannedFile>();
        if (definition is not null && definition.Files.Count > 0)
        {
            foreach (var rule in definition.Files)
            {
                if (string.IsNullOrWhiteSpace(rule.Source) || string.IsNullOrWhiteSpace(rule.Destination))
                    throw new InvalidDataException("A forrest-package.json file rule is missing source or destination.");

                var source = SafeChildPath(contentRoot, rule.Source);
                if (File.Exists(source))
                {
                    planned.Add(CreatePlannedFile(source, rule.Destination));
                    continue;
                }

                if (!Directory.Exists(source))
                    throw new InvalidDataException($"The package manifest references a missing source path: {rule.Source}");

                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    var suffix = Path.GetRelativePath(source, file);
                    planned.Add(CreatePlannedFile(file, Path.Combine(rule.Destination, suffix)));
                }
            }

            return planned;
        }

        var allFiles = Directory.EnumerateFiles(contentRoot, "*", SearchOption.AllDirectories).ToArray();
        var sourceModPackage = allFiles.Any(path =>
            path.Contains("sourcemod", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(path).Equals(".smx", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(path).Equals(".sp", StringComparison.OrdinalIgnoreCase));

        foreach (var file in allFiles)
        {
            var name = Path.GetFileName(file);
            if (name.Equals("forrest-package.json", StringComparison.OrdinalIgnoreCase) || IsInstructionDocument(file))
                continue;

            var relativeSource = Path.GetRelativePath(contentRoot, file);
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension is ".bat" or ".cmd" or ".ps1" or ".vbs" or ".js" or ".msi" or ".com" or ".scr")
            {
                AddSynchronousStep(
                    steps,
                    "Safety inspection",
                    "Warning",
                    $"Skipped executable/script content that is not safe to run automatically: {relativeSource}");
                continue;
            }

            if (extension == ".exe" && !name.StartsWith("spcomp", StringComparison.OrdinalIgnoreCase))
            {
                AddSynchronousStep(
                    steps,
                    "Safety inspection",
                    "Warning",
                    $"Skipped an executable that is not a recognized SourcePawn compiler: {relativeSource}");
                continue;
            }

            var destination = NormalizeAutomaticDestination(relativeSource, extension, sourceModPackage);
            if (string.IsNullOrWhiteSpace(destination))
                continue;

            planned.Add(CreatePlannedFile(file, destination));
        }

        return planned;
    }

    private static PlannedFile CreatePlannedFile(string source, string destination)
    {
        var normalized = NormalizeRelativePath(destination);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new InvalidDataException("A package file resolved to an empty installation destination.");

        if (Path.GetExtension(source).Equals(".bsp", StringComparison.OrdinalIgnoreCase))
            ValidateBsp(source);

        if (Path.GetExtension(source).Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("addons" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"A DLL outside the TF2 addons/bin folders was rejected: {destination}");
        }

        return new PlannedFile(source, normalized);
    }

    private static string? NormalizeAutomaticDestination(
        string relativeSource,
        string extension,
        bool sourceModPackage)
    {
        var segments = relativeSource
            .Replace('/', Path.DirectorySeparatorChar)
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(x => x == ".."))
            return null;

        var tfIndex = Array.FindIndex(segments, x => x.Equals("tf", StringComparison.OrdinalIgnoreCase));
        if (tfIndex >= 0 && tfIndex < segments.Length - 1)
            return Path.Combine(segments[(tfIndex + 1)..]);

        var rootIndex = Array.FindIndex(segments, x => TfRoots.Contains(x));
        if (rootIndex >= 0)
            return Path.Combine(segments[rootIndex..]);

        var sourceModIndex = Array.FindIndex(segments, x => x.Equals("sourcemod", StringComparison.OrdinalIgnoreCase));
        if (sourceModIndex >= 0)
            return Path.Combine(["addons", .. segments[sourceModIndex..]]);

        var metamodIndex = Array.FindIndex(segments, x => x.Equals("metamod", StringComparison.OrdinalIgnoreCase));
        if (metamodIndex >= 0)
            return Path.Combine(["addons", .. segments[metamodIndex..]]);

        if (sourceModPackage)
        {
            var specialIndex = Array.FindIndex(segments, x =>
                x.Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
                x.Equals("scripting", StringComparison.OrdinalIgnoreCase) ||
                x.Equals("configs", StringComparison.OrdinalIgnoreCase) ||
                x.Equals("gamedata", StringComparison.OrdinalIgnoreCase) ||
                x.Equals("translations", StringComparison.OrdinalIgnoreCase) ||
                x.Equals("extensions", StringComparison.OrdinalIgnoreCase) ||
                x.Equals("data", StringComparison.OrdinalIgnoreCase));
            if (specialIndex >= 0)
                return Path.Combine(["addons", "sourcemod", .. segments[specialIndex..]]);
        }

        var name = segments[^1];
        return extension switch
        {
            ".bsp" or ".nav" or ".res" => Path.Combine("maps", name),
            ".txt" when segments.Length == 1 => Path.Combine("maps", name),
            ".vpk" => Path.Combine("custom", "ForrestManaged", name),
            ".smx" => Path.Combine("addons", "sourcemod", "plugins", name),
            ".sp" => Path.Combine("addons", "sourcemod", "scripting", name),
            ".inc" => Path.Combine("addons", "sourcemod", "scripting", "include", name),
            ".cfg" when sourceModPackage => Path.Combine("cfg", "sourcemod", name),
            ".exe" when name.StartsWith("spcomp", StringComparison.OrdinalIgnoreCase) =>
                Path.Combine("addons", "sourcemod", "scripting", name),
            _ => null
        };
    }

    private async Task<List<PlannedFile>> CompileSourcePawnAsync(
        string contentRoot,
        string builtRoot,
        List<PlannedFile> currentPlan,
        ForrestPackageDefinition? definition,
        bool allowSourceBuild,
        List<InstallationStepModel> steps,
        CancellationToken cancellationToken)
    {
        var sourceFiles = new List<SourcePawnBuildTarget>();
        if (definition is not null)
        {
            foreach (var build in definition.Build)
            {
                if (!build.Tool.Equals("sourcepawn", StringComparison.OrdinalIgnoreCase))
                {
                    await AddStepAsync(
                        steps,
                        "Build",
                        "Warning",
                        $"Skipped unsupported build tool '{build.Tool}'. v0.7.0 automatically supports SourcePawn builds only.");
                    continue;
                }

                var source = SafeChildPath(contentRoot, build.Source);
                if (!File.Exists(source))
                    throw new InvalidDataException($"The package build rule references a missing SourcePawn file: {build.Source}");
                var outputName = string.IsNullOrWhiteSpace(build.Output)
                    ? Path.GetFileNameWithoutExtension(source) + ".smx"
                    : Path.GetFileName(build.Output);
                sourceFiles.Add(new SourcePawnBuildTarget(source, outputName, build.IncludeDirectories));
            }
        }

        if (sourceFiles.Count == 0)
        {
            var existingSmx = currentPlan
                .Where(x => x.RelativePath.EndsWith(".smx", StringComparison.OrdinalIgnoreCase))
                .Select(x => Path.GetFileNameWithoutExtension(x.RelativePath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            sourceFiles.AddRange(
                Directory.EnumerateFiles(contentRoot, "*.sp", SearchOption.AllDirectories)
                    .Where(path => !PathContainsSegment(path, "include"))
                    .Where(path => !PathContainsSegment(path, "tests"))
                    .Where(path => !PathContainsSegment(path, "test"))
                    .Where(path => !PathContainsSegment(path, "examples"))
                    .Where(path => !existingSmx.Contains(Path.GetFileNameWithoutExtension(path)))
                    .Take(25)
                    .Select(path => new SourcePawnBuildTarget(
                        path,
                        Path.GetFileNameWithoutExtension(path) + ".smx",
                        [])));
        }

        if (sourceFiles.Count == 0)
            return [];

        if (!allowSourceBuild)
        {
            await AddStepAsync(
                steps,
                "Build",
                "Warning",
                $"Found {sourceFiles.Count} SourcePawn source file(s), but automatic compilation was disabled for this installation.");
            return [];
        }

        var compiler = FindSourcePawnCompiler(contentRoot);
        if (string.IsNullOrWhiteSpace(compiler))
        {
            var hasPrecompiledPlugin = currentPlan.Any(x => x.RelativePath.EndsWith(".smx", StringComparison.OrdinalIgnoreCase));
            var message =
                "SourcePawn source code was detected, but spcomp.exe/spcomp64.exe is not installed. " +
                "Install SourceMod first so Forrest can compile source-only plugins.";
            if (!hasPrecompiledPlugin)
                throw new InvalidDataException(message);

            await AddStepAsync(steps, "Build", "Warning", message);
            return [];
        }

        var includeDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var serverInclude = Path.Combine(TfRoot, "addons", "sourcemod", "scripting", "include");
        if (Directory.Exists(serverInclude)) includeDirectories.Add(serverInclude);
        foreach (var directory in Directory.EnumerateDirectories(contentRoot, "include", SearchOption.AllDirectories))
            includeDirectories.Add(directory);

        var built = new List<PlannedFile>();
        foreach (var target in sourceFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outputPath = Path.Combine(builtRoot, target.OutputName);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            var arguments = new List<string> { target.SourcePath, $"-o{outputPath}" };
            foreach (var include in includeDirectories.Concat(target.IncludeDirectories.Select(path => SafeChildPath(contentRoot, path))).Distinct(StringComparer.OrdinalIgnoreCase))
                arguments.Add($"-i{include}");

            await AddStepAsync(
                steps,
                "Build",
                "Started",
                $"Compiling SourcePawn plugin source '{Path.GetFileName(target.SourcePath)}'.",
                compiler);

            var process = await RunProcessAsync(
                compiler,
                arguments,
                Path.GetDirectoryName(target.SourcePath)!,
                cancellationToken);
            if (process.ExitCode != 0 || !File.Exists(outputPath))
            {
                throw new InvalidDataException(
                    $"SourcePawn compilation failed for '{Path.GetFileName(target.SourcePath)}'. " +
                    FirstNonEmpty(process.Error, process.Output, "The compiler did not provide additional output."));
            }

            built.Add(new PlannedFile(
                outputPath,
                Path.Combine("addons", "sourcemod", "plugins", Path.GetFileName(outputPath))));
            await AddStepAsync(
                steps,
                "Build",
                "Completed",
                $"Compiled {Path.GetFileName(target.SourcePath)} into {Path.GetFileName(outputPath)}.",
                Truncate(FirstNonEmpty(process.Output, process.Error), 1600));
        }

        return built;
    }

    private string ApplyConfigurationEdit(
        PackageConfigEdit edit,
        string backupRoot,
        List<CommittedFile> committed)
    {
        if (string.IsNullOrWhiteSpace(edit.Path))
            throw new InvalidDataException("A package configuration edit is missing its target path.");

        var relative = NormalizeRelativePath(edit.Path);
        var target = SafeTfPath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var existed = File.Exists(target);
        var original = existed ? File.ReadAllText(target) : string.Empty;
        var updated = original;
        var mode = FirstNonEmpty(edit.Mode, "append-if-missing").Trim().ToLowerInvariant();

        switch (mode)
        {
            case "append-if-missing":
            case "ensure-line":
            {
                var content = edit.Content.Trim();
                if (string.IsNullOrWhiteSpace(content))
                    throw new InvalidDataException($"Configuration edit for '{edit.Path}' has no content.");
                if (!updated.Contains(content, StringComparison.OrdinalIgnoreCase))
                    updated = updated.TrimEnd() + Environment.NewLine + content + Environment.NewLine;
                break;
            }
            case "replace":
            {
                if (string.IsNullOrEmpty(edit.Search))
                    throw new InvalidDataException($"Configuration replace edit for '{edit.Path}' has no search value.");
                if (!updated.Contains(edit.Search, StringComparison.Ordinal))
                    throw new InvalidDataException($"Configuration edit could not find the required text in '{edit.Path}': {edit.Search}");
                updated = updated.Replace(edit.Search, edit.Value, StringComparison.Ordinal);
                break;
            }
            case "set-convar":
            {
                var key = edit.Key.Trim();
                if (string.IsNullOrWhiteSpace(key))
                    throw new InvalidDataException($"set-convar edit for '{edit.Path}' has no key.");
                var escapedValue = edit.Value.Replace("\"", "\\\"");
                var line = $"{key} \"{escapedValue}\"";
                var regex = new Regex(
                    $@"(?im)^\s*{Regex.Escape(key)}\s+.*$",
                    RegexOptions.CultureInvariant);
                updated = regex.IsMatch(updated)
                    ? regex.Replace(updated, line, 1)
                    : updated.TrimEnd() + Environment.NewLine + line + Environment.NewLine;
                break;
            }
            default:
                throw new InvalidDataException($"Unsupported configuration edit mode '{edit.Mode}'.");
        }

        if (string.Equals(original, updated, StringComparison.Ordinal))
            return $"Verified configuration '{relative}'; no text change was necessary.";

        var backupPath = string.Empty;
        if (existed)
        {
            backupPath = Path.Combine(backupRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            File.Copy(target, backupPath, true);
        }

        File.WriteAllText(target, updated, new UTF8Encoding(false));
        committed.Add(new CommittedFile(target, backupPath));
        return existed
            ? $"Updated configuration '{relative}' after backing up the previous file."
            : $"Created configuration '{relative}'.";
    }

    private List<string> PreserveInstructionDocuments(
        string contentRoot,
        string installationId,
        List<InstallationStepModel> steps)
    {
        var candidates = Directory.EnumerateFiles(contentRoot, "*", SearchOption.AllDirectories)
            .Where(IsInstructionDocument)
            .OrderBy(path => Path.GetRelativePath(contentRoot, path).Count(ch => ch == Path.DirectorySeparatorChar))
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToArray();
        if (candidates.Length == 0)
            return [];

        var destinationRoot = Path.Combine(InstructionDirectory, installationId);
        Directory.CreateDirectory(destinationRoot);
        var instructions = new List<string>();
        foreach (var source in candidates)
        {
            var name = SafeInstructionFileName(Path.GetFileName(source));
            var destination = Path.Combine(destinationRoot, name);
            File.Copy(source, destination, true);
            instructions.Add($"Package documentation preserved at: {destination}");
            try
            {
                var text = File.ReadAllText(source);
                if (!string.IsNullOrWhiteSpace(text))
                    instructions.Add($"{Path.GetFileName(source)}:\n{Truncate(text.Trim(), 2600)}");
            }
            catch
            {
                // Binary/unusual documentation remains available at the preserved path.
            }
        }

        AddSynchronousStep(
            steps,
            "Documentation",
            "Completed",
            $"Preserved {candidates.Length} package instruction/documentation file(s) for post-install review.",
            destinationRoot);
        return instructions;
    }

    private async Task RollBackCommittedFilesAsync(
        List<CommittedFile> committed,
        List<InstallationStepModel> steps)
    {
        if (committed.Count == 0)
            return;

        await AddStepAsync(
            steps,
            "Rollback",
            "Started",
            $"Reversing {committed.Count} file change(s) from the failed installation.");

        var failures = new List<string>();
        foreach (var item in committed.AsEnumerable().Reverse())
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(item.BackupPath) && File.Exists(item.BackupPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(item.DestinationPath)!);
                    File.Copy(item.BackupPath, item.DestinationPath, true);
                }
                else if (File.Exists(item.DestinationPath))
                {
                    File.Delete(item.DestinationPath);
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{item.DestinationPath}: {ex.Message}");
            }
        }

        await AddStepAsync(
            steps,
            "Rollback",
            failures.Count == 0 ? "Completed" : "Warning",
            failures.Count == 0
                ? "Rollback completed; changed server files were restored or removed."
                : $"Rollback completed with {failures.Count} problem(s).",
            string.Join(Environment.NewLine, failures));
    }

    private async Task<string> SaveInstallationReportAsync(
        ContentImportResult result,
        ContentPackageInstallMetadata metadata,
        string sourceFile,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(InstallReportDirectory);
        var baseName = $"install-{DateTime.Now:yyyyMMdd-HHmmss}-{result.InstallationId}";
        var jsonPath = Path.Combine(InstallReportDirectory, baseName + ".json");
        var textPath = Path.Combine(InstallReportDirectory, baseName + ".log");
        result.InstallationReportPath = textPath;
        var document = new InstallationReportDocument
        {
            SourceFile = sourceFile,
            SourceName = metadata.SourceName,
            SourceUrl = metadata.SourceUrl,
            TrustedSource = metadata.TrustedSource,
            Result = result
        };

        await File.WriteAllTextAsync(
            jsonPath,
            JsonSerializer.Serialize(document, _json),
            new UTF8Encoding(false),
            cancellationToken);

        var text = new StringBuilder();
        text.AppendLine("FORREST TF2 MANAGER PACKAGE INSTALLATION REPORT");
        text.AppendLine($"Installation ID: {result.InstallationId}");
        text.AppendLine($"Package: {result.PackageName}");
        text.AppendLine($"Type: {result.PackageType}");
        text.AppendLine($"Version: {result.PackageVersion}");
        text.AppendLine($"Source file: {sourceFile}");
        text.AppendLine($"Source: {metadata.SourceName}");
        text.AppendLine($"Source URL: {metadata.SourceUrl}");
        text.AppendLine($"Result: {(result.Success ? "SUCCESS" : "FAILED")}");
        text.AppendLine($"Summary: {result.Summary}");
        text.AppendLine();
        text.AppendLine("INSTALLATION STEPS");
        foreach (var step in result.Steps)
        {
            text.AppendLine($"{step.Order:000} {step.Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{step.Phase}] [{step.Status}] {step.Message}");
            if (!string.IsNullOrWhiteSpace(step.Details))
                text.AppendLine("    " + step.Details.Replace(Environment.NewLine, Environment.NewLine + "    "));
        }

        AppendReportSection(text, "INSTALLED FILES", result.InstalledFiles);
        AppendReportSection(text, "MAPS", result.DetectedMaps);
        AppendReportSection(text, "PLUGINS", result.DetectedPlugins);
        AppendReportSection(text, "BUILT ARTIFACTS", result.BuiltArtifacts);
        AppendReportSection(text, "CONFIGURATION CHANGES", result.ConfigurationChanges);
        AppendReportSection(text, "POST-INSTALL INSTRUCTIONS", result.PostInstallInstructions);

        await File.WriteAllTextAsync(textPath, text.ToString(), new UTF8Encoding(false), cancellationToken);
        return textPath;
    }

    private static void AppendReportSection(StringBuilder builder, string title, IEnumerable<string> values)
    {
        var items = values.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        if (items.Length == 0) return;
        builder.AppendLine();
        builder.AppendLine(title);
        foreach (var item in items)
            builder.AppendLine("- " + item.Replace(Environment.NewLine, Environment.NewLine + "  "));
    }

    private ForrestPackageDefinition? LoadPackageDefinition(string contentRoot)
    {
        var manifestPath = Directory.EnumerateFiles(
                contentRoot,
                "forrest-package.json",
                SearchOption.AllDirectories)
            .OrderBy(path => Path.GetRelativePath(contentRoot, path).Split(Path.DirectorySeparatorChar).Length)
            .FirstOrDefault();
        if (manifestPath is null)
            return null;

        var definition = JsonSerializer.Deserialize<ForrestPackageDefinition>(File.ReadAllText(manifestPath), _json)
                         ?? throw new InvalidDataException("forrest-package.json could not be read.");
        if (definition.SchemaVersion is < 1 or > 1)
            throw new InvalidDataException($"Unsupported forrest-package.json schema version {definition.SchemaVersion}. This release supports schemaVersion 1.");
        return definition;
    }

    private static string BuildPlanSummary(IReadOnlyCollection<PlannedFile> plan)
    {
        var maps = plan.Count(x => x.RelativePath.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase));
        var plugins = plan.Count(x => x.RelativePath.EndsWith(".smx", StringComparison.OrdinalIgnoreCase));
        var source = plan.Count(x => x.RelativePath.EndsWith(".sp", StringComparison.OrdinalIgnoreCase));
        var configs = plan.Count(x => x.RelativePath.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase));
        var addons = plan.Count(x => x.RelativePath.StartsWith("addons" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        return $"Deployment plan: {plan.Count} file(s), {maps} map(s), {plugins} compiled plugin(s), {source} SourcePawn source file(s), {configs} configuration file(s), {addons} addons file(s).";
    }

    private static string BuildSuccessSummary(
        string packageName,
        string packageType,
        IReadOnlyCollection<string> installed,
        IReadOnlyCollection<string> maps,
        IReadOnlyCollection<string> plugins,
        IReadOnlyCollection<string> built,
        IReadOnlyCollection<string> configChanges,
        bool restarted,
        bool restartRequired)
    {
        var parts = new List<string>
        {
            $"Installed '{packageName}' as a {packageType}",
            $"deployed {installed.Count} managed file(s)"
        };
        if (maps.Count > 0) parts.Add($"registered {maps.Count} selectable map(s)");
        if (plugins.Count > 0) parts.Add($"installed {plugins.Count} SourceMod plugin(s)");
        if (built.Count > 0) parts.Add($"compiled {built.Count} source artifact(s)");
        if (configChanges.Count > 0) parts.Add($"applied {configChanges.Count} configuration change(s)");
        if (restarted) parts.Add("restarted the TF2 server successfully");
        else if (restartRequired) parts.Add("a server restart is still required");
        return string.Join("; ", parts) + ".";
    }

    private static string DetectType(IReadOnlyCollection<PlannedFile> files, string declaredType)
    {
        if (!string.IsNullOrWhiteSpace(declaredType) &&
            !declaredType.Equals("TF2 Add-on Package", StringComparison.OrdinalIgnoreCase))
            return declaredType;
        if (files.Any(x => x.RelativePath.Contains(Path.Combine("addons", "metamod"), StringComparison.OrdinalIgnoreCase)))
            return "MetaMod:Source Framework";
        if (files.Any(x => x.RelativePath.Contains(Path.Combine("addons", "sourcemod", "extensions"), StringComparison.OrdinalIgnoreCase)))
            return "SourceMod Extension";
        if (files.Any(x => x.RelativePath.Contains(Path.Combine("addons", "sourcemod", "bin"), StringComparison.OrdinalIgnoreCase)))
            return "SourceMod Framework";
        if (files.Any(x => x.RelativePath.EndsWith(".smx", StringComparison.OrdinalIgnoreCase) || x.RelativePath.EndsWith(".sp", StringComparison.OrdinalIgnoreCase)))
            return "SourceMod Plugin";
        if (files.Any(x => x.RelativePath.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase)))
            return "Map Package";
        if (files.Any(x => x.RelativePath.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)))
            return "VPK Mod";
        return "TF2 Add-on Package";
    }

    private static bool IsRestartSensitive(string relative) =>
        relative.StartsWith("addons" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        relative.StartsWith("custom" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        relative.Contains("pure_server_whitelist", StringComparison.OrdinalIgnoreCase);

    private static string ExplainInstallationFailure(Exception exception, string originalName)
    {
        var reason = exception switch
        {
            InvalidDataException => exception.Message,
            UnauthorizedAccessException =>
                "Windows denied access to a required server or ProgramData folder. Confirm the Forrest service account has write permission and retry.",
            IOException =>
                $"A file operation failed while installing '{originalName}': {exception.Message}. A server file may be locked, the disk may be full, or antivirus software may be holding the file.",
            OperationCanceledException => "The installation was canceled before completion.",
            _ => exception.Message
        };
        return $"Installation of '{originalName}' failed. {reason}";
    }

    private async Task AddStepAsync(
        List<InstallationStepModel> steps,
        string phase,
        string status,
        string message,
        string details = "")
    {
        var step = new InstallationStepModel
        {
            Order = steps.Count + 1,
            Timestamp = DateTimeOffset.Now,
            Phase = phase,
            Status = status,
            Message = message,
            Details = details
        };
        steps.Add(step);
        await _log.WriteAsync(
            "Package Installer",
            $"[{phase}] {message}" + (string.IsNullOrWhiteSpace(details) ? string.Empty : $" Details: {Truncate(details, 1800)}"),
            status.Equals("Failed", StringComparison.OrdinalIgnoreCase)
                ? "Error"
                : status.Equals("Warning", StringComparison.OrdinalIgnoreCase)
                    ? "Warning"
                    : "Info");
    }

    private static void AddSynchronousStep(
        List<InstallationStepModel> steps,
        string phase,
        string status,
        string message,
        string details = "") => steps.Add(new InstallationStepModel
    {
        Order = steps.Count + 1,
        Timestamp = DateTimeOffset.Now,
        Phase = phase,
        Status = status,
        Message = message,
        Details = details
    });

    private static async Task<ProcessResult> RunProcessAsync(
        string executable,
        IReadOnlyCollection<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"Windows could not start {Path.GetFileName(executable)}.");

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return new ProcessResult(process.ExitCode, await outputTask, await errorTask);
    }

    private string? FindSourcePawnCompiler(string contentRoot)
    {
        var candidates = new[]
        {
            Path.Combine(TfRoot, "addons", "sourcemod", "scripting", "spcomp64.exe"),
            Path.Combine(TfRoot, "addons", "sourcemod", "scripting", "spcomp.exe")
        };
        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return candidate;

        return Directory.EnumerateFiles(contentRoot, "spcomp*.exe", SearchOption.AllDirectories)
            .OrderByDescending(path => Path.GetFileName(path).Contains("64", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
    }

    private static string? FindSevenZip()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe")
        };
        return candidates.FirstOrDefault(File.Exists) ?? FindExecutable("7z.exe", "7z");
    }

    private static string? FindExecutable(params string[] names)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory.Trim(), name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private string SafeTfPath(string relative)
    {
        var root = Path.GetFullPath(TfRoot) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(TfRoot, NormalizeRelativePath(relative)));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Content attempted to escape the TF2 folder.");
        return full;
    }

    private static string SafeChildPath(string root, string relative)
    {
        ValidateArchiveEntryName(relative);
        var safeRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(safeRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The package contains an unsafe path that escapes its staging folder.");
        return full;
    }

    private static string NormalizeRelativePath(string relative)
    {
        ValidateArchiveEntryName(relative);
        var value = relative.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(value) || value.Split(Path.DirectorySeparatorChar).Any(x => x == ".."))
            throw new InvalidDataException("The package contains an unsafe relative destination path.");
        return value;
    }

    private static void ValidateArchiveEntryName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var normalized = value.Replace('\\', '/').Trim();
        if (normalized.StartsWith('/') ||
            normalized.StartsWith("//") ||
            Regex.IsMatch(normalized, @"^[A-Za-z]:") ||
            normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment == ".."))
        {
            throw new InvalidDataException($"The package contains an unsafe archive path: {value}");
        }
    }

    private static void ValidateBsp(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[4];
        if (stream.Read(signature) != 4 ||
            signature[0] != (byte)'V' || signature[1] != (byte)'B' ||
            signature[2] != (byte)'S' || signature[3] != (byte)'P')
        {
            throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a valid Source BSP map file.");
        }
    }

    private static void ValidatePackageExtension(string originalName)
    {
        var extension = PackageExtension(originalName);
        if (!SupportedPackageExtensions.Contains(extension))
        {
            throw new InvalidDataException(
                "Supported managed packages are BSP, NAV, RES, TXT, VPK, SMX, SourcePawn SP, ZIP, 7Z, RAR, TAR, TGZ, and GZip archives.");
        }
    }

    private static string PackageExtension(string name)
    {
        if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            return ".gz";
        return Path.GetExtension(name).ToLowerInvariant();
    }

    private static bool IsArchive(string extension) =>
        extension is ".zip" or ".7z" or ".rar" or ".tar" or ".tgz" or ".gz";

    private static bool IsInstructionDocument(string path)
    {
        var extension = Path.GetExtension(path);
        if (!extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".md", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".rtf", StringComparison.OrdinalIgnoreCase))
            return false;
        var stem = Path.GetFileNameWithoutExtension(path);
        return InstructionFileNames.Any(name => stem.Equals(name, StringComparison.OrdinalIgnoreCase) || stem.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase) || stem.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase));
    }

    private static bool PathContainsSegment(string path, string segment) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(value => value.Equals(segment, StringComparison.OrdinalIgnoreCase));

    private static string SafeInstructionFileName(string name)
    {
        foreach (var character in Path.GetInvalidFileNameChars())
            name = name.Replace(character, '_');
        return name;
    }

    private static string Truncate(string value, int length) =>
        string.IsNullOrWhiteSpace(value) || value.Length <= length
            ? value
            : value[..length] + "...";

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;

    private static string ManifestPath(string directory, string id) =>
        Path.Combine(directory, Path.GetFileName(id) + ".json");

    private string ManifestPath(string id) => ManifestPath(ManifestDirectory, id);

    private ContentManifest? LoadManifest(string id)
    {
        var path = ManifestPath(id);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<ContentManifest>(File.ReadAllText(path), _json);
        }
        catch
        {
            return null;
        }
    }

    private void SaveManifest(ContentManifest manifest) =>
        File.WriteAllText(ManifestPath(manifest.Id), JsonSerializer.Serialize(manifest, _json));

    private ContentItemModel ToModel(ContentManifest manifest)
    {
        long size = 0;
        var disabledRoot = Path.Combine(DisabledDirectory, manifest.Id);
        foreach (var relative in manifest.Files)
        {
            var path = manifest.Enabled ? SafeTfPath(relative) : Path.Combine(disabledRoot, relative);
            try
            {
                if (File.Exists(path)) size += new FileInfo(path).Length;
            }
            catch
            {
            }
        }

        return new ContentItemModel
        {
            Id = manifest.Id,
            Name = manifest.Name,
            Type = manifest.Type,
            Enabled = manifest.Enabled,
            RestartRequired = manifest.RestartRequired,
            SizeBytes = size,
            InstalledAt = manifest.InstalledAt,
            FileCount = manifest.Files.Count,
            Version = manifest.Version,
            Source = manifest.Source,
            InstallationSummary = manifest.InstallationSummary,
            InstallationReportPath = manifest.InstallationReportPath,
            DetectedMaps = manifest.DetectedMaps,
            DetectedPlugins = manifest.DetectedPlugins,
            PostInstallInstructions = manifest.PostInstallInstructions
        };
    }

    private sealed record PlannedFile(string SourcePath, string RelativePath);
    private sealed record CommittedFile(string DestinationPath, string BackupPath);
    private sealed record SourcePawnBuildTarget(string SourcePath, string OutputName, List<string> IncludeDirectories);
    private sealed record ProcessResult(int ExitCode, string Output, string Error);

    private sealed class ContentManifest
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string SourceUrl { get; set; } = string.Empty;
        public string SourceFile { get; set; } = string.Empty;
        public DateTimeOffset InstalledAt { get; set; }
        public bool Enabled { get; set; }
        public bool RestartRequired { get; set; }
        public string InstallationSummary { get; set; } = string.Empty;
        public string InstallationReportPath { get; set; } = string.Empty;
        public List<string> Files { get; set; } = [];
        public List<string> DetectedMaps { get; set; } = [];
        public List<string> DetectedPlugins { get; set; } = [];
        public List<string> BuiltArtifacts { get; set; } = [];
        public List<string> ConfigurationChanges { get; set; } = [];
        public List<string> PostInstallInstructions { get; set; } = [];
    }

    private sealed class ForrestPackageDefinition
    {
        public int SchemaVersion { get; set; } = 1;
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public List<PackageFileRule> Files { get; set; } = [];
        public List<PackageConfigEdit> ConfigEdits { get; set; } = [];
        public List<PackageBuildRule> Build { get; set; } = [];
        public List<string> PostInstallInstructions { get; set; } = [];
    }

    private sealed class PackageFileRule
    {
        public string Source { get; set; } = string.Empty;
        public string Destination { get; set; } = string.Empty;
    }

    private sealed class PackageConfigEdit
    {
        public string Path { get; set; } = string.Empty;
        public string Mode { get; set; } = "append-if-missing";
        public string Search { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
    }

    private sealed class PackageBuildRule
    {
        public string Tool { get; set; } = "sourcepawn";
        public string Source { get; set; } = string.Empty;
        public string Output { get; set; } = string.Empty;
        public List<string> IncludeDirectories { get; set; } = [];
    }

    private sealed class InstallationReportDocument
    {
        public string SourceFile { get; set; } = string.Empty;
        public string SourceName { get; set; } = string.Empty;
        public string SourceUrl { get; set; } = string.Empty;
        public bool TrustedSource { get; set; }
        public ContentImportResult Result { get; set; } = new();
    }
}
