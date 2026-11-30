using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FfrExport;

internal sealed record AgpMigrationFileRecord(
    string SourcePath,
    string DestinationPath,
    string RelativePath,
    bool IsConflict,
    bool IsBackup,
    bool UsedCrossVolumeCopy);

internal sealed record AgpMigrationFailure(
    string SourcePath,
    string TargetPath,
    string Reason,
    bool IsBackupPreserved);

internal sealed record AgpMigrationSourceResult(
    string SourceRoot,
    bool SkippedAlreadyMigrated,
    bool SkippedEmpty,
    int MovedCount,
    int ConflictCount,
    int FailureCount,
    bool MarkerWritten,
    string? MarkerError);

internal sealed record AgpMigrationReport(
    bool DryRun,
    string TargetToolRoot,
    string? ConflictDirectory,
    IReadOnlyList<AgpMigrationSourceResult> Sources,
    IReadOnlyList<AgpMigrationFileRecord> MovedFiles,
    IReadOnlyList<AgpMigrationFileRecord> ConflictFiles,
    IReadOnlyList<AgpMigrationFailure> Failures,
    string? CopiedCurrentDatabaseFrom,
    string? CopiedCurrentDatabaseTo,
    IReadOnlyList<string> CopiedCurrentDatabaseFiles)
{
    internal bool HasAnyAction =>
        MovedFiles.Count > 0
        || ConflictFiles.Count > 0
        || CopiedCurrentDatabaseFiles.Count > 0
        || Failures.Count > 0;
}

internal interface IMigrationFileOperations
{
    void MoveFile(string sourcePath, string destinationPath);

    bool IsCrossVolumeMoveError(Exception exception);

    void CopyFile(string sourcePath, string destinationPath, bool overwrite);

    void DeleteFile(string path);

    long GetFileLength(string path);

    string ComputeSha256Lower(string path);
}

internal sealed class PhysicalMigrationFileOperations : IMigrationFileOperations
{
    private const int Win32FacilityMask = unchecked((int)0xFFFF0000);
    private const int Win32FacilityCode = unchecked((int)0x80070000);
    private const int Win32ErrorNotSameDevice = 17;
    private const int UnixErrnoExdev = 18;

    internal static readonly PhysicalMigrationFileOperations Instance = new();

    private PhysicalMigrationFileOperations()
    {
    }

    public void MoveFile(string sourcePath, string destinationPath)
    {
        File.Move(PathSupport.ToIoPath(sourcePath), PathSupport.ToIoPath(destinationPath), overwrite: false);
    }

    public bool IsCrossVolumeMoveError(Exception exception)
    {
        if (exception is not IOException ioEx)
        {
            return false;
        }

        var hr = ioEx.HResult;
        if ((hr & Win32FacilityMask) == Win32FacilityCode
            && (hr & 0xFFFF) == Win32ErrorNotSameDevice)
        {
            return true;
        }

        if (!OperatingSystem.IsWindows() && (hr == UnixErrnoExdev || (hr & 0xFFFF) == UnixErrnoExdev))
        {
            return true;
        }

        return ioEx.Message.Contains("cross-device", StringComparison.OrdinalIgnoreCase)
            || ioEx.Message.Contains("different disk drive", StringComparison.OrdinalIgnoreCase);
    }

    public void CopyFile(string sourcePath, string destinationPath, bool overwrite)
    {
        File.Copy(PathSupport.ToIoPath(sourcePath), PathSupport.ToIoPath(destinationPath), overwrite);
    }

    public void DeleteFile(string path)
    {
        File.Delete(PathSupport.ToIoPath(path));
    }

    public long GetFileLength(string path)
    {
        return new FileInfo(PathSupport.ToIoPath(path)).Length;
    }

    public string ComputeSha256Lower(string path)
    {
        using var stream = new FileStream(
            PathSupport.ToIoPath(path),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);
        using var sha = SHA256.Create();
        return Convert.ToHexStringLower(sha.ComputeHash(stream));
    }
}

/// <summary>
/// Migrates legacy ffr-export data directories to &lt;agpRoot&gt;/final-fantasy-resonance-export/
/// according to packs.md section 6:
/// - Same-volume rename, cross-volume copy -> verify -> delete source;
/// - Conflicts never overwrite; displaced files move into migrated-conflicts/&lt;timestamp&gt;/;
/// - Leaves MIGRATED-TO.txt in each migrated source so repeat runs are idempotent;
/// - ue4ss-backup/ is moved without ever deleting backups on failure or conflict;
/// - Unmovable files are logged and reported without aborting;
/// - Copies a recognizable legacy current database into db/ffr.sqlite when db/ffr.sqlite does not yet exist.
/// </summary>
internal static class AgpMigration
{
    internal const string MigratedMarkerFileName = "MIGRATED-TO.txt";
    private const int MaxDetailedGuiLogFiles = 20;

    private static readonly string[] DatabaseCompanionFileNames =
    [
        AgpPaths.DefaultDatabaseFileName,
        AgpPaths.DefaultBuildMetadataFileName,
        AgpPaths.DefaultDbManifestFileName,
    ];

    /// <summary>
    /// Runs automatic first-launch migration only when the active root was resolved from standard
    /// user locations (not from an explicit AGP_HOME environment override, which keeps tests and
    /// isolated runs from touching host user data).
    /// Also migrates data back from %USERPROFILE%\AppData\LocalLow\.agp\final-fantasy-resonance-export
    /// (packs.md section 7.7) when running at normal integrity level and able to write ~/.agp.
    /// </summary>
    internal static AgpMigrationReport? RunAutoIfApplicable(
        AgpRootResolution resolution,
        TextWriter? output = null,
        string? executableDirectoryOverride = null,
        string? localAppDataLowOverride = null,
        string? userProfileOverride = null,
        string? localAppDataOverride = null,
        DateTimeOffset? nowOverride = null)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        if (!resolution.Success
            || string.IsNullOrWhiteSpace(resolution.AgpRoot)
            || resolution.Source == AgpRootSource.AgpHomeEnv)
        {
            return null;
        }

        var includeLocalLowFallback = resolution.Source == AgpRootSource.DefaultDotAgp
            && !resolution.Integrity.IsLowOrUntrusted;

        var report = Migrate(
            targetAgpRoot: resolution.AgpRoot,
            dryRun: false,
            isWindowsOverride: resolution.IsWindowsContext,
            localAppDataOverride: localAppDataOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            userProfileOverride: userProfileOverride,
            executableDirectoryOverride: executableDirectoryOverride,
            includeLocalLowFallback: includeLocalLowFallback,
            nowOverride: nowOverride);

        if (output is not null && report.HasAnyAction)
        {
            foreach (var line in FormatCliLines(report))
            {
                output.WriteLine(line);
            }
        }

        return report;
    }

    internal static string? TryFindPendingLocalLowFallbackDirectory(
        string? targetToolRoot,
        bool? isWindowsOverride = null,
        string? localAppDataLowOverride = null,
        string? userProfileOverride = null)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (!isWindows)
        {
            return null;
        }

        var userProfile = userProfileOverride is not null
            ? userProfileOverride
            : AgpPaths.ResolveUserProfile(isWindows: true);
        var localLow = localAppDataLowOverride is not null
            ? localAppDataLowOverride
            : AgpPaths.ResolveWindowsLocalAppDataLow(userProfile);
        if (string.IsNullOrWhiteSpace(localLow))
        {
            return null;
        }

        var candidateRaw = Path.Combine(localLow.Trim(), AgpPaths.DotAgpFolderName, AgpPaths.ToolFolderName);
        if (!AgpPaths.TryNormalizePath(candidateRaw, out var candidate))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(targetToolRoot)
            && AgpPaths.TryNormalizePath(targetToolRoot, out var normalizedTarget)
            && (PathSupport.IsSameOrDescendantPath(normalizedTarget, candidate)
                || PathSupport.IsSameOrDescendantPath(candidate, normalizedTarget)))
        {
            return null;
        }

        try
        {
            var ioCandidate = PathSupport.ToIoPath(candidate);
            if (!Directory.Exists(ioCandidate))
            {
                return null;
            }

            if (File.Exists(PathSupport.ToIoPath(Path.Combine(candidate, MigratedMarkerFileName))))
            {
                return null;
            }

            var ignoredFailures = new List<AgpMigrationFailure>();
            return EnumerateMigratableFilesSafe(candidate, ignoredFailures).Count > 0 ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    internal static IReadOnlyList<string> DiscoverLegacySourceDirectories(
        string targetToolRoot,
        bool? isWindowsOverride = null,
        string? localAppDataOverride = null,
        string? localAppDataLowOverride = null,
        string? xdgDataHomeOverride = null,
        string? userProfileOverride = null,
        string? executableDirectoryOverride = null,
        IReadOnlyList<string>? explicitLegacySourcesOverride = null,
        bool includeLocalLowFallback = true)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var comparer = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var normalizedTarget = PathSupport.TrimTrailingSeparators(Path.GetFullPath(targetToolRoot));
        var results = new List<string>();

        void TryAddLegacyToolDir(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !AgpPaths.TryNormalizePath(rawPath, out var normalized))
            {
                return;
            }

            if (PathSupport.IsSameOrDescendantPath(normalizedTarget, normalized)
                || PathSupport.IsSameOrDescendantPath(normalized, normalizedTarget))
            {
                return;
            }

            if (!seen.Add(normalized))
            {
                return;
            }

            try
            {
                if (Directory.Exists(PathSupport.ToIoPath(normalized)))
                {
                    results.Add(normalized);
                }
            }
            catch
            {
                // Ignore inaccessible candidate paths during discovery.
            }
        }

        if (explicitLegacySourcesOverride is not null)
        {
            foreach (var source in explicitLegacySourcesOverride)
            {
                TryAddLegacyToolDir(source);
            }

            return results;
        }

        var userProfile = userProfileOverride is not null
            ? userProfileOverride
            : AgpPaths.ResolveUserProfile(isWindows);
        var exeDir = AgpPaths.ResolveExecutableDirectory(executableDirectoryOverride);

        if (isWindows)
        {
            var localLow = localAppDataLowOverride is not null
                ? localAppDataLowOverride
                : AgpPaths.ResolveWindowsLocalAppDataLow(userProfile);

            // 0. %USERPROFILE%\AppData\LocalLow\.agp\final-fantasy-resonance-export
            //    (Low IL fallback directory per packs.md section 7.7; only this tool's own project folder).
            if (includeLocalLowFallback && !string.IsNullOrWhiteSpace(localLow))
            {
                TryAddLegacyToolDir(Path.Combine(localLow.Trim(), AgpPaths.DotAgpFolderName, AgpPaths.ToolFolderName));
            }

            // 1. %LOCALAPPDATA%\agp\ffr-export
            var localAppData = localAppDataOverride is not null
                ? localAppDataOverride
                : AgpPaths.ResolveWindowsLocalAppData(userProfile);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                TryAddLegacyToolDir(Path.Combine(localAppData.Trim(), AgpPaths.LegacyAgpFolderName, AgpPaths.LegacyToolFolderName));
            }

            // 2. %USERPROFILE%\AppData\LocalLow\agp\ffr-export
            if (!string.IsNullOrWhiteSpace(localLow))
            {
                TryAddLegacyToolDir(Path.Combine(localLow.Trim(), AgpPaths.LegacyAgpFolderName, AgpPaths.LegacyToolFolderName));
            }

            // 3. <exe>\agp-data\ffr-export
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                TryAddLegacyToolDir(Path.Combine(exeDir, AgpPaths.LegacyPortableAgpFolderName, AgpPaths.LegacyToolFolderName));
            }

            // 4. %USERPROFILE%\agp\ffr-export
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                TryAddLegacyToolDir(Path.Combine(userProfile.Trim(), AgpPaths.LegacyAgpFolderName, AgpPaths.LegacyToolFolderName));
            }

            // 5. Saved location from legacy <exe>\agp-location.txt and LocalLow\agp-location.txt
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                var legacyExeSaved = AgpPaths.TryReadLocationFileAtPath(Path.Combine(exeDir, AgpPaths.SavedLocationFileName));
                if (!string.IsNullOrWhiteSpace(legacyExeSaved))
                {
                    TryAddLegacyToolDir(Path.Combine(legacyExeSaved, AgpPaths.LegacyToolFolderName));
                }
            }

            var localLowSaved = AgpPaths.TryReadLocationFile(
                localAppDataLowOverride: localLow,
                userProfileOverride: userProfile,
                isWindowsOverride: true);
            if (!string.IsNullOrWhiteSpace(localLowSaved))
            {
                TryAddLegacyToolDir(Path.Combine(localLowSaved, AgpPaths.LegacyToolFolderName));
            }
        }
        else
        {
            // 1. $XDG_DATA_HOME/agp/ffr-export
            var xdgDataHome = xdgDataHomeOverride is not null
                ? xdgDataHomeOverride
                : AgpPaths.SafeGetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdgDataHome))
            {
                TryAddLegacyToolDir(Path.Combine(xdgDataHome.Trim(), AgpPaths.LegacyAgpFolderName, AgpPaths.LegacyToolFolderName));
            }

            // 2. ~/.local/share/agp/ffr-export
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                TryAddLegacyToolDir(Path.Combine(userProfile.Trim(), ".local", "share", AgpPaths.LegacyAgpFolderName, AgpPaths.LegacyToolFolderName));
            }

            // 3. <exe>/agp-data/ffr-export
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                TryAddLegacyToolDir(Path.Combine(exeDir, AgpPaths.LegacyPortableAgpFolderName, AgpPaths.LegacyToolFolderName));
            }

            // 4. ~/agp/ffr-export
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                TryAddLegacyToolDir(Path.Combine(userProfile.Trim(), AgpPaths.LegacyAgpFolderName, AgpPaths.LegacyToolFolderName));
            }

            // 5. Saved location from legacy <exe>/agp-location.txt
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                var legacyExeSaved = AgpPaths.TryReadLocationFileAtPath(Path.Combine(exeDir, AgpPaths.SavedLocationFileName));
                if (!string.IsNullOrWhiteSpace(legacyExeSaved))
                {
                    TryAddLegacyToolDir(Path.Combine(legacyExeSaved, AgpPaths.LegacyToolFolderName));
                }
            }
        }

        return results;
    }

    internal static AgpMigrationReport Migrate(
        string targetAgpRoot,
        bool dryRun = false,
        bool? isWindowsOverride = null,
        string? localAppDataOverride = null,
        string? localAppDataLowOverride = null,
        string? xdgDataHomeOverride = null,
        string? userProfileOverride = null,
        string? executableDirectoryOverride = null,
        IReadOnlyList<string>? explicitLegacySourcesOverride = null,
        IMigrationFileOperations? fileOpsOverride = null,
        DateTimeOffset? nowOverride = null,
        bool includeLocalLowFallback = true)
    {
        var ops = fileOpsOverride ?? PhysicalMigrationFileOperations.Instance;
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var now = nowOverride ?? DateTimeOffset.Now;
        var targetToolRoot = AgpPaths.ResolveToolRootForAgpRoot(targetAgpRoot);
        var targetDbDir = AgpPaths.GetDbDirectoryForAgpRoot(targetAgpRoot);
        var targetCurrentSqlite = AgpPaths.GetCurrentDatabaseFilePathForAgpRoot(targetAgpRoot);

        var legacySources = DiscoverLegacySourceDirectories(
            targetToolRoot: targetToolRoot,
            isWindowsOverride: isWindows,
            localAppDataOverride: localAppDataOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            xdgDataHomeOverride: xdgDataHomeOverride,
            userProfileOverride: userProfileOverride,
            executableDirectoryOverride: executableDirectoryOverride,
            explicitLegacySourcesOverride: explicitLegacySourcesOverride,
            includeLocalLowFallback: includeLocalLowFallback);

        var sourceResults = new List<AgpMigrationSourceResult>();
        var movedFiles = new List<AgpMigrationFileRecord>();
        var conflictFiles = new List<AgpMigrationFileRecord>();
        var failures = new List<AgpMigrationFailure>();
        var activeLegacySources = new List<string>();
        var legacyDefaultOutputRoots = new HashSet<string>(isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // Identify active legacy sources that have not been migrated yet.
        foreach (var sourceRoot in legacySources)
        {
            var markerPath = Path.Combine(sourceRoot, MigratedMarkerFileName);
            if (File.Exists(PathSupport.ToIoPath(markerPath)))
            {
                sourceResults.Add(new AgpMigrationSourceResult(
                    SourceRoot: sourceRoot,
                    SkippedAlreadyMigrated: true,
                    SkippedEmpty: false,
                    MovedCount: 0,
                    ConflictCount: 0,
                    FailureCount: 0,
                    MarkerWritten: false,
                    MarkerError: null));
                continue;
            }

            activeLegacySources.Add(sourceRoot);
            legacyDefaultOutputRoots.Add(PathSupport.TrimTrailingSeparators(Path.GetFullPath(Path.Combine(sourceRoot, AgpPaths.LegacyOutputSubfolderName))));
            legacyDefaultOutputRoots.Add(PathSupport.TrimTrailingSeparators(Path.GetFullPath(Path.Combine(sourceRoot, AgpPaths.DbSubfolderName))));
        }

        // Before moving files out of legacy output/, inspect recognizable legacy databases so we can copy
        // the latest one into <targetToolRoot>/db/ as the current database if db/ffr.sqlite does not exist yet
        // (and no active v1 source such as LocalLow\.agp\final-fantasy-resonance-export already supplies db/ffr.sqlite).
        string? copiedDbFrom = null;
        string? copiedDbTo = null;
        var copiedDbFiles = new List<string>();

        var hasDirectV1DatabaseSource = activeLegacySources.Any(source =>
            File.Exists(PathSupport.ToIoPath(Path.Combine(source, AgpPaths.DbSubfolderName, AgpPaths.DefaultDatabaseFileName))));

        if (activeLegacySources.Count > 0
            && !hasDirectV1DatabaseSource
            && !File.Exists(PathSupport.ToIoPath(targetCurrentSqlite)))
        {
            var bestLegacyDbDir = FindLatestRecognizableLegacyDatabaseDirectory(activeLegacySources, targetToolRoot);
            if (!string.IsNullOrWhiteSpace(bestLegacyDbDir))
            {
                copiedDbFrom = bestLegacyDbDir;
                copiedDbTo = targetCurrentSqlite;
                foreach (var fileName in DatabaseCompanionFileNames)
                {
                    var srcFile = Path.Combine(bestLegacyDbDir, fileName);
                    if (!File.Exists(PathSupport.ToIoPath(srcFile)))
                    {
                        continue;
                    }

                    var dstFile = Path.Combine(targetDbDir, fileName);
                    if (dryRun)
                    {
                        copiedDbFiles.Add(fileName);
                        continue;
                    }

                    try
                    {
                        Directory.CreateDirectory(PathSupport.ToIoPath(targetDbDir));
                        CopyFileAtomicallyForMigration(ops, srcFile, dstFile);
                        copiedDbFiles.Add(fileName);
                    }
                    catch (Exception exception)
                    {
                        failures.Add(new AgpMigrationFailure(
                            SourcePath: srcFile,
                            TargetPath: dstFile,
                            Reason: exception.Message,
                            IsBackupPreserved: false));
                    }
                }
            }
        }

        string? conflictDir = null;
        var plannedDestinations = new HashSet<string>(isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        string EnsureConflictDirectory()
        {
            if (conflictDir is not null)
            {
                return conflictDir;
            }

            var conflictsBase = AgpPaths.GetMigratedConflictsDirectoryForAgpRoot(targetAgpRoot);
            var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var name = attempt == 0 ? stamp : string.Create(CultureInfo.InvariantCulture, $"{stamp}-{attempt + 1}");
                var candidate = Path.Combine(conflictsBase, name);
                if (!Directory.Exists(PathSupport.ToIoPath(candidate)) && !File.Exists(PathSupport.ToIoPath(candidate)))
                {
                    conflictDir = candidate;
                    return conflictDir;
                }
            }

            conflictDir = Path.Combine(conflictsBase, $"{stamp}-{Guid.NewGuid().ToString("N")[..8]}");
            return conflictDir;
        }

        foreach (var sourceRoot in activeLegacySources)
        {
            var sourceFiles = EnumerateMigratableFilesSafe(sourceRoot, failures);
            if (sourceFiles.Count == 0)
            {
                sourceResults.Add(new AgpMigrationSourceResult(
                    SourceRoot: sourceRoot,
                    SkippedAlreadyMigrated: false,
                    SkippedEmpty: true,
                    MovedCount: 0,
                    ConflictCount: 0,
                    FailureCount: 0,
                    MarkerWritten: false,
                    MarkerError: null));
                continue;
            }

            var sourceMoved = 0;
            var sourceConflicts = 0;
            var sourceFailures = 0;

            foreach (var sourceFile in sourceFiles)
            {
                var relOriginal = PathSupport.NormalizeRelativePath(sourceRoot, sourceFile);
                var relMapped = MapLegacyRelativePath(relOriginal);
                var isBackup = IsBackupRelativePath(relMapped);
                var primaryDest = Path.GetFullPath(Path.Combine(targetToolRoot, relMapped.Replace('/', Path.DirectorySeparatorChar)));

                var alreadyExists = File.Exists(PathSupport.ToIoPath(primaryDest))
                    || Directory.Exists(PathSupport.ToIoPath(primaryDest))
                    || plannedDestinations.Contains(primaryDest);

                string finalDest;
                bool isConflict;
                if (alreadyExists)
                {
                    isConflict = true;
                    var conflictRoot = EnsureConflictDirectory();
                    var rawConflictDest = Path.GetFullPath(Path.Combine(conflictRoot, relMapped.Replace('/', Path.DirectorySeparatorChar)));
                    finalDest = AllocateUniqueDestinationFilePath(rawConflictDest, plannedDestinations);
                }
                else
                {
                    isConflict = false;
                    finalDest = primaryDest;
                }

                if (dryRun)
                {
                    plannedDestinations.Add(finalDest);
                    var record = new AgpMigrationFileRecord(
                        SourcePath: sourceFile,
                        DestinationPath: finalDest,
                        RelativePath: relMapped,
                        IsConflict: isConflict,
                        IsBackup: isBackup,
                        UsedCrossVolumeCopy: false);
                    if (isConflict)
                    {
                        conflictFiles.Add(record);
                        sourceConflicts++;
                    }
                    else
                    {
                        movedFiles.Add(record);
                        sourceMoved++;
                    }

                    continue;
                }

                try
                {
                    var destParent = Path.GetDirectoryName(finalDest);
                    if (!string.IsNullOrWhiteSpace(destParent))
                    {
                        Directory.CreateDirectory(PathSupport.ToIoPath(destParent));
                    }

                    var usedCrossVolume = MoveFileWithCrossVolumeFallback(ops, sourceFile, finalDest);
                    plannedDestinations.Add(finalDest);

                    var record = new AgpMigrationFileRecord(
                        SourcePath: sourceFile,
                        DestinationPath: finalDest,
                        RelativePath: relMapped,
                        IsConflict: isConflict,
                        IsBackup: isBackup,
                        UsedCrossVolumeCopy: usedCrossVolume);
                    if (isConflict)
                    {
                        conflictFiles.Add(record);
                        sourceConflicts++;
                    }
                    else
                    {
                        movedFiles.Add(record);
                        sourceMoved++;
                    }
                }
                catch (Exception exception)
                {
                    sourceFailures++;
                    failures.Add(new AgpMigrationFailure(
                        SourcePath: sourceFile,
                        TargetPath: finalDest,
                        Reason: exception.Message,
                        IsBackupPreserved: isBackup));
                }
            }

            var markerWritten = false;
            string? markerError = null;
            if (!dryRun)
            {
                // Remove empty subdirectories left behind inside the legacy source, while preserving the
                // legacy root folder itself so MIGRATED-TO.txt can be written there.
                PruneEmptySubdirectoriesOnly(sourceRoot);

                if (sourceFailures == 0)
                {
                    var markerPath = Path.Combine(sourceRoot, MigratedMarkerFileName);
                    try
                    {
                        var markerContent = BuildMigratedMarkerContent(targetToolRoot, now);
                        TextOutput.WriteText(markerPath, markerContent);
                        markerWritten = true;
                    }
                    catch (Exception exception)
                    {
                        markerError = exception.Message;
                        failures.Add(new AgpMigrationFailure(
                            SourcePath: sourceRoot,
                            TargetPath: markerPath,
                            Reason: exception.Message,
                            IsBackupPreserved: false));
                    }
                }
            }

            sourceResults.Add(new AgpMigrationSourceResult(
                SourceRoot: sourceRoot,
                SkippedAlreadyMigrated: false,
                SkippedEmpty: false,
                MovedCount: sourceMoved,
                ConflictCount: sourceConflicts,
                FailureCount: sourceFailures,
                MarkerWritten: markerWritten,
                MarkerError: markerError));
        }

        // If migrated settings.json still points at a legacy default <legacyRoot>/output folder,
        // clear output_root_directory so the GUI defaults cleanly to the new db/ directory.
        if (!dryRun && activeLegacySources.Count > 0)
        {
            TryNormalizeLegacyDefaultOutputRootInSettings(
                AgpPaths.GetSettingsFilePathForAgpRoot(targetAgpRoot),
                legacyDefaultOutputRoots,
                isWindows);
        }

        return new AgpMigrationReport(
            DryRun: dryRun,
            TargetToolRoot: targetToolRoot,
            ConflictDirectory: conflictFiles.Count > 0 ? conflictDir : null,
            Sources: sourceResults,
            MovedFiles: movedFiles,
            ConflictFiles: conflictFiles,
            Failures: failures,
            CopiedCurrentDatabaseFrom: copiedDbFiles.Count > 0 ? copiedDbFrom : null,
            CopiedCurrentDatabaseTo: copiedDbFiles.Count > 0 ? copiedDbTo : null,
            CopiedCurrentDatabaseFiles: copiedDbFiles);
    }

    internal static string MapLegacyRelativePath(string relativePathSlash)
    {
        var trimmed = relativePathSlash.TrimStart('/');
        var downloadsPrefix = AgpPaths.LegacyDownloadsSubfolderName + "/";
        if (trimmed.StartsWith(downloadsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return AgpPaths.CacheSubfolderName + "/" + trimmed[downloadsPrefix.Length..];
        }

        return trimmed;
    }

    internal static bool IsBackupRelativePath(string relativePathSlash)
    {
        var trimmed = relativePathSlash.TrimStart('/');
        var backupPrefix = AgpPaths.Ue4ssBackupSubfolderName + "/";
        return trimmed.StartsWith(backupPrefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool ShouldSkipTransientProbeFile(string relativePathSlash)
    {
        var trimmed = relativePathSlash.TrimStart('/');
        if (string.Equals(trimmed, MigratedMarkerFileName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var tmpPrefix = AgpPaths.TempSubfolderName + "/";
        if (trimmed.StartsWith(tmpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var leaf = Path.GetFileName(trimmed);
            if (leaf.StartsWith(".write-probe-", StringComparison.OrdinalIgnoreCase)
                && leaf.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static IReadOnlyList<string> FormatCliLines(AgpMigrationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var lines = new List<string>();

        if (report.DryRun)
        {
            lines.Add(L.Format("Migrate_DryRunHeader", report.TargetToolRoot));
        }
        else if (report.HasAnyAction)
        {
            lines.Add(L.Format("Migrate_Starting", report.TargetToolRoot));
        }

        if (!report.HasAnyAction && report.Sources.All(s => s.SkippedAlreadyMigrated || s.SkippedEmpty))
        {
            lines.Add(L.Format("Migrate_NothingToMigrate", report.TargetToolRoot));
            foreach (var skipped in report.Sources.Where(s => s.SkippedAlreadyMigrated))
            {
                lines.Add(L.Format("Migrate_SkippedAlreadyMigrated", skipped.SourceRoot, MigratedMarkerFileName));
            }

            return lines;
        }

        foreach (var source in report.Sources)
        {
            if (source.SkippedAlreadyMigrated)
            {
                lines.Add(L.Format("Migrate_SkippedAlreadyMigrated", source.SourceRoot, MigratedMarkerFileName));
            }
            else if (!source.SkippedEmpty)
            {
                lines.Add(L.Format("Migrate_SourceHeader", source.SourceRoot, source.MovedCount, source.ConflictCount, source.FailureCount));
            }
        }

        foreach (var moved in report.MovedFiles)
        {
            lines.Add(L.Format(
                report.DryRun ? "Migrate_DryRunMoveFile" : "Migrate_MovedFile",
                moved.SourcePath,
                moved.DestinationPath));
        }

        foreach (var conflict in report.ConflictFiles)
        {
            lines.Add(L.Format(
                report.DryRun ? "Migrate_DryRunConflictFile" : "Migrate_ConflictFile",
                conflict.SourcePath,
                conflict.DestinationPath));
        }

        if (!string.IsNullOrWhiteSpace(report.CopiedCurrentDatabaseFrom)
            && !string.IsNullOrWhiteSpace(report.CopiedCurrentDatabaseTo))
        {
            lines.Add(L.Format(
                report.DryRun ? "Migrate_DryRunCopyCurrentDb" : "Migrate_CopiedCurrentDb",
                report.CopiedCurrentDatabaseFrom,
                report.CopiedCurrentDatabaseTo,
                string.Join(", ", report.CopiedCurrentDatabaseFiles)));
        }

        foreach (var failure in report.Failures)
        {
            lines.Add(failure.IsBackupPreserved
                ? L.Format("Migrate_BackupPreservedOnFailure", failure.SourcePath, failure.Reason)
                : L.Format("Migrate_FailedFile", failure.SourcePath, failure.TargetPath, failure.Reason));
        }

        lines.Add(L.Format(
            report.DryRun ? "Migrate_DryRunSummary" : "Migrate_Summary",
            report.MovedFiles.Count,
            report.ConflictFiles.Count,
            report.CopiedCurrentDatabaseFiles.Count,
            report.Failures.Count,
            report.TargetToolRoot));

        return lines;
    }

    internal static IReadOnlyList<string> FormatGuiLogLines(AgpMigrationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!report.HasAnyAction)
        {
            return [];
        }

        var lines = new List<string>
        {
            L.Format("Migrate_GuiLogHeader", report.TargetToolRoot),
        };

        var activeSources = report.Sources
            .Where(s => !s.SkippedAlreadyMigrated && !s.SkippedEmpty)
            .ToArray();
        foreach (var source in activeSources)
        {
            lines.Add(L.Format(
                "Migrate_GuiLogMovedFromTo",
                source.SourceRoot,
                report.TargetToolRoot,
                source.MovedCount,
                source.ConflictCount));
        }

        var shown = 0;
        foreach (var moved in report.MovedFiles)
        {
            if (shown >= MaxDetailedGuiLogFiles)
            {
                lines.Add(L.Format("Migrate_GuiLogMoreFiles", report.MovedFiles.Count - shown));
                break;
            }

            lines.Add(L.Format("Migrate_MovedFile", moved.SourcePath, moved.DestinationPath));
            shown++;
        }

        if (!string.IsNullOrWhiteSpace(report.CopiedCurrentDatabaseFrom)
            && !string.IsNullOrWhiteSpace(report.CopiedCurrentDatabaseTo))
        {
            lines.Add(L.Format(
                "Migrate_GuiLogCurrentDbCopied",
                report.CopiedCurrentDatabaseFrom,
                report.CopiedCurrentDatabaseTo));
        }

        if (report.ConflictFiles.Count > 0 && !string.IsNullOrWhiteSpace(report.ConflictDirectory))
        {
            lines.Add(L.Format("Migrate_GuiLogConflicts", report.ConflictFiles.Count, report.ConflictDirectory));
        }

        foreach (var failure in report.Failures)
        {
            lines.Add(failure.IsBackupPreserved
                ? L.Format("Migrate_BackupPreservedOnFailure", failure.SourcePath, failure.Reason)
                : L.Format("Migrate_FailedFile", failure.SourcePath, failure.TargetPath, failure.Reason));
        }

        return lines;
    }

    private static bool MoveFileWithCrossVolumeFallback(
        IMigrationFileOperations ops,
        string sourceFile,
        string destinationFile)
    {
        try
        {
            ops.MoveFile(sourceFile, destinationFile);
            return false;
        }
        catch (Exception exception) when (ops.IsCrossVolumeMoveError(exception))
        {
            var tempDest = $"{destinationFile}.migrate-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp";
            try
            {
                ops.CopyFile(sourceFile, tempDest, overwrite: true);
                var srcLen = ops.GetFileLength(sourceFile);
                var dstLen = ops.GetFileLength(tempDest);
                if (srcLen != dstLen)
                {
                    throw new IOException(L.Format("Migrate_VerifySizeMismatch", sourceFile, srcLen, dstLen));
                }

                var srcSha = ops.ComputeSha256Lower(sourceFile);
                var dstSha = ops.ComputeSha256Lower(tempDest);
                if (!string.Equals(srcSha, dstSha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException(L.Format("Migrate_VerifyHashMismatch", sourceFile, srcSha, dstSha));
                }

                // tempDest and destinationFile are siblings in the target directory, so a same-directory atomic rename applies.
                File.Move(PathSupport.ToIoPath(tempDest), PathSupport.ToIoPath(destinationFile), overwrite: false);
            }
            catch
            {
                TryDeleteFileQuietly(ops, tempDest);
                throw;
            }

            // Delete source only after verified destination is firmly in place.
            ops.DeleteFile(sourceFile);
            return true;
        }
    }

    private static void CopyFileAtomicallyForMigration(
        IMigrationFileOperations ops,
        string sourceFile,
        string destinationFile)
    {
        var tempDest = $"{destinationFile}.migrate-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp";
        try
        {
            ops.CopyFile(sourceFile, tempDest, overwrite: true);
            var srcLen = ops.GetFileLength(sourceFile);
            var dstLen = ops.GetFileLength(tempDest);
            if (srcLen != dstLen)
            {
                throw new IOException(L.Format("Migrate_VerifySizeMismatch", sourceFile, srcLen, dstLen));
            }

            File.Move(PathSupport.ToIoPath(tempDest), PathSupport.ToIoPath(destinationFile), overwrite: false);
        }
        catch
        {
            TryDeleteFileQuietly(ops, tempDest);
            throw;
        }
    }

    private static List<string> EnumerateMigratableFilesSafe(
        string sourceRoot,
        List<AgpMigrationFailure> failures)
    {
        var files = new List<string>();
        var pendingDirs = new Stack<string>();
        pendingDirs.Push(sourceRoot);

        while (pendingDirs.Count > 0)
        {
            var currentDir = pendingDirs.Pop();
            var ioDir = PathSupport.ToIoPath(currentDir);

            IEnumerable<string> childFiles;
            try
            {
                childFiles = Directory.EnumerateFiles(ioDir, "*", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => path, StringComparer.Ordinal);
            }
            catch (Exception exception)
            {
                var relDir = PathSupport.NormalizeRelativePath(sourceRoot, currentDir);
                failures.Add(new AgpMigrationFailure(
                    SourcePath: currentDir,
                    TargetPath: currentDir,
                    Reason: exception.Message,
                    IsBackupPreserved: IsBackupRelativePath(relDir + "/")));
                continue;
            }

            foreach (var file in childFiles)
            {
                var fullFile = Path.GetFullPath(file);
                var rel = PathSupport.NormalizeRelativePath(sourceRoot, fullFile);
                if (ShouldSkipTransientProbeFile(rel))
                {
                    continue;
                }

                files.Add(fullFile);
            }

            IEnumerable<string> childDirs;
            try
            {
                childDirs = Directory.EnumerateDirectories(ioDir, "*", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(path => path, StringComparer.Ordinal);
            }
            catch (Exception exception)
            {
                var relDir = PathSupport.NormalizeRelativePath(sourceRoot, currentDir);
                failures.Add(new AgpMigrationFailure(
                    SourcePath: currentDir,
                    TargetPath: currentDir,
                    Reason: exception.Message,
                    IsBackupPreserved: IsBackupRelativePath(relDir + "/")));
                continue;
            }

            foreach (var dir in childDirs)
            {
                pendingDirs.Push(Path.GetFullPath(dir));
            }
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    private static string? FindLatestRecognizableLegacyDatabaseDirectory(
        IReadOnlyList<string> activeLegacySources,
        string targetToolRoot)
    {
        var searchRoots = new List<string>();
        var seenRoots = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void AddSearchRoot(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || !AgpPaths.TryNormalizePath(raw, out var normalized))
            {
                return;
            }

            if (seenRoots.Add(normalized) && Directory.Exists(PathSupport.ToIoPath(normalized)))
            {
                searchRoots.Add(normalized);
            }
        }

        // 1. Check saved output_root_directory in each legacy settings.json (and target settings.json if present).
        foreach (var source in activeLegacySources)
        {
            AddSearchRoot(TryReadOutputRootFromSettings(Path.Combine(source, AgpPaths.SettingsFileName)));
        }

        AddSearchRoot(TryReadOutputRootFromSettings(Path.Combine(targetToolRoot, AgpPaths.SettingsFileName)));

        // 2. Check legacy <source>/output/ directories.
        foreach (var source in activeLegacySources)
        {
            AddSearchRoot(Path.Combine(source, AgpPaths.LegacyOutputSubfolderName));
        }

        var candidates = new List<(string DirectoryPath, bool HasBuildMeta, DateTime LastWriteUtc)>();
        var seenDirs = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void InspectCandidateDir(string dirPath)
        {
            if (!seenDirs.Add(dirPath))
            {
                return;
            }

            var sqlitePath = Path.Combine(dirPath, AgpPaths.DefaultDatabaseFileName);
            var ioSqlite = PathSupport.ToIoPath(sqlitePath);
            if (!File.Exists(ioSqlite))
            {
                return;
            }

            try
            {
                var info = new FileInfo(ioSqlite);
                if (info.Length <= 0)
                {
                    return;
                }

                var hasMeta = File.Exists(PathSupport.ToIoPath(Path.Combine(dirPath, AgpPaths.DefaultBuildMetadataFileName)));
                candidates.Add((dirPath, hasMeta, info.LastWriteTimeUtc));
            }
            catch
            {
                // Ignore unreadable candidate databases.
            }
        }

        foreach (var root in searchRoots)
        {
            InspectCandidateDir(root);
            try
            {
                foreach (var childDir in Directory.EnumerateDirectories(PathSupport.ToIoPath(root), "*", SearchOption.TopDirectoryOnly))
                {
                    InspectCandidateDir(PathSupport.TrimTrailingSeparators(Path.GetFullPath(childDir)));
                }
            }
            catch
            {
                // Ignore unreadable search root.
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates
            .OrderByDescending(c => c.HasBuildMeta)
            .ThenByDescending(c => c.LastWriteUtc)
            .ThenBy(c => c.DirectoryPath, StringComparer.Ordinal)
            .First()
            .DirectoryPath;
    }

    private static string? TryReadOutputRootFromSettings(string settingsPath)
    {
        try
        {
            var ioPath = PathSupport.ToIoPath(settingsPath);
            if (!File.Exists(ioPath))
            {
                return null;
            }

            var json = File.ReadAllText(ioPath, TextOutput.Utf8WithoutBom);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("output_root_directory", out var prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                var val = prop.GetString()?.Trim();
                return string.IsNullOrWhiteSpace(val) ? null : val;
            }
        }
        catch
        {
            // Ignore unreadable settings during legacy DB discovery.
        }

        return null;
    }

    private static void TryNormalizeLegacyDefaultOutputRootInSettings(
        string targetSettingsPath,
        HashSet<string> legacyDefaultOutputRoots,
        bool isWindows)
    {
        try
        {
            var ioPath = PathSupport.ToIoPath(targetSettingsPath);
            if (!File.Exists(ioPath))
            {
                return;
            }

            var json = File.ReadAllText(ioPath, TextOutput.Utf8WithoutBom);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string? savedOutputRoot = null;
            if (doc.RootElement.TryGetProperty("output_root_directory", out var outProp)
                && outProp.ValueKind == JsonValueKind.String)
            {
                savedOutputRoot = outProp.GetString()?.Trim();
            }

            if (string.IsNullOrWhiteSpace(savedOutputRoot)
                || !AgpPaths.TryNormalizePath(savedOutputRoot, out var normalizedSaved))
            {
                return;
            }

            var isLegacyDefault = legacyDefaultOutputRoots.Contains(normalizedSaved)
                || IsLegacyDefaultOutputPathPattern(normalizedSaved, isWindows);
            if (!isLegacyDefault)
            {
                return;
            }

            string? language = null;
            if (doc.RootElement.TryGetProperty("language", out var langProp)
                && langProp.ValueKind == JsonValueKind.String)
            {
                language = langProp.GetString();
            }

            var updated = new Dictionary<string, string?>
            {
                ["output_root_directory"] = null,
                ["language"] = language,
            };
            var options = TextOutput.CreateSystemJsonOptions(writeIndented: true);
            TextOutput.WriteTextAtomic(targetSettingsPath, TextOutput.SerializeSystemJson(updated, options, trailingNewline: true));
        }
        catch
        {
            // Normalizing migrated legacy default path is best-effort.
        }
    }

    private static bool IsLegacyDefaultOutputPathPattern(string normalizedPath, bool isWindows)
    {
        var slashPath = normalizedPath.Replace('\\', '/');
        var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return slashPath.EndsWith($"/{AgpPaths.LegacyToolFolderName}/{AgpPaths.LegacyOutputSubfolderName}", comparison);
    }

    private static string AllocateUniqueDestinationFilePath(
        string candidatePath,
        HashSet<string> reservedPaths)
    {
        if (!File.Exists(PathSupport.ToIoPath(candidatePath)) && !reservedPaths.Contains(candidatePath))
        {
            return candidatePath;
        }

        var dir = Path.GetDirectoryName(candidatePath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(candidatePath);
        var ext = Path.GetExtension(candidatePath);
        for (var suffix = 2; suffix < 10_000; suffix++)
        {
            var next = Path.Combine(dir, string.Create(CultureInfo.InvariantCulture, $"{stem}-{suffix}{ext}"));
            if (!File.Exists(PathSupport.ToIoPath(next)) && !reservedPaths.Contains(next))
            {
                return next;
            }
        }

        return Path.Combine(dir, $"{stem}-{Guid.NewGuid().ToString("N")[..8]}{ext}");
    }

    private static void PruneEmptySubdirectoriesOnly(string rootDirectory)
    {
        try
        {
            var ioRoot = PathSupport.ToIoPath(rootDirectory);
            if (!Directory.Exists(ioRoot))
            {
                return;
            }

            var subdirs = Directory.EnumerateDirectories(ioRoot, "*", SearchOption.AllDirectories)
                .OrderByDescending(d => d.Length)
                .ThenByDescending(d => d, StringComparer.Ordinal)
                .ToArray();
            foreach (var dir in subdirs)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir, recursive: false);
                    }
                }
                catch
                {
                    // Never fail migration if a subdirectory cannot be pruned.
                }
            }
        }
        catch
        {
            // Best-effort empty directory cleanup.
        }
    }

    private static string BuildMigratedMarkerContent(string targetToolRoot, DateTimeOffset timestamp)
    {
        var sb = new StringBuilder();
        sb.Append("Migrated to: ").Append(targetToolRoot).Append(TextOutput.LineEnding);
        sb.Append("Migrated at: ").Append(timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)).Append(TextOutput.LineEnding);
        return sb.ToString();
    }

    private static void TryDeleteFileQuietly(IMigrationFileOperations ops, string path)
    {
        try
        {
            if (File.Exists(PathSupport.ToIoPath(path)))
            {
                ops.DeleteFile(path);
            }
        }
        catch
        {
            // Ignore temp cleanup errors.
        }
    }
}
