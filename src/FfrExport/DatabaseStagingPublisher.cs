using System.Globalization;

namespace FfrExport;

internal sealed class DatabaseInUseException : IOException
{
    internal DatabaseInUseException(
        string lockedPath,
        string stagingDirectory,
        Exception? innerException = null)
        : base(L.Format("BuildDb_DatabaseInUse", lockedPath, stagingDirectory), innerException)
    {
        LockedPath = lockedPath;
        StagingDirectory = stagingDirectory;
    }

    internal string LockedPath { get; }

    internal string StagingDirectory { get; }
}

internal sealed record DatabasePublishResult(
    string DatabasePath,
    string BuildMetadataPath,
    string? DbManifestPath,
    string? PreviousDirectory,
    IReadOnlyList<string> PublishedFiles,
    IReadOnlyList<string> BackedUpFiles);

internal interface IDatabaseFileOperations
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    void CreateDirectory(string path);

    void EnsureFileNotInUse(string path);

    void MoveFile(string sourcePath, string destinationPath);

    void MoveDirectory(string sourcePath, string destinationPath);

    void DeleteDirectory(string path, bool recursive);

    bool IsDirectoryEmpty(string path);

    bool IsFileInUseError(Exception exception);
}

internal sealed class PhysicalDatabaseFileOperations : IDatabaseFileOperations
{
    internal static readonly PhysicalDatabaseFileOperations Instance = new();

    private PhysicalDatabaseFileOperations()
    {
    }

    public bool FileExists(string path) => File.Exists(PathSupport.ToIoPath(path));

    public bool DirectoryExists(string path) => Directory.Exists(PathSupport.ToIoPath(path));

    public void CreateDirectory(string path) => Directory.CreateDirectory(PathSupport.ToIoPath(path));

    public void EnsureFileNotInUse(string path)
    {
        var ioPath = PathSupport.ToIoPath(path);
        if (!File.Exists(ioPath))
        {
            return;
        }

        // Open exclusively with FileShare.None to detect readers/writers (such as an agent reading SQLite)
        // before mutating any file in db/.
        using var stream = new FileStream(
            ioPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);
    }

    public void MoveFile(string sourcePath, string destinationPath)
    {
        File.Move(PathSupport.ToIoPath(sourcePath), PathSupport.ToIoPath(destinationPath), overwrite: false);
    }

    public void MoveDirectory(string sourcePath, string destinationPath)
    {
        Directory.Move(PathSupport.ToIoPath(sourcePath), PathSupport.ToIoPath(destinationPath));
    }

    public void DeleteDirectory(string path, bool recursive)
    {
        Directory.Delete(PathSupport.ToIoPath(path), recursive);
    }

    public bool IsDirectoryEmpty(string path)
    {
        var ioPath = PathSupport.ToIoPath(path);
        return !Directory.Exists(ioPath) || !Directory.EnumerateFileSystemEntries(ioPath).Any();
    }

    public bool IsFileInUseError(Exception exception)
    {
        return Ue4ssRuntimeSupport.TryClassifyAccessFailure(exception, out var reason)
            && string.Equals(reason, ProgressProtocol.CleanupReasonInUse, StringComparison.Ordinal);
    }
}

/// <summary>
/// Manages staged database builds under &lt;toolRoot&gt;/db/staging-&lt;timestamp&gt;/ and atomically
/// promotes the built ffr.sqlite (+ .build.json + .manifest.json) into &lt;toolRoot&gt;/db/,
/// keeping only the single immediately preceding version under &lt;toolRoot&gt;/db/previous/.
/// If any current database file is locked by another process, leaves db/ untouched and preserves
/// the newly built files inside the staging directory.
/// </summary>
internal static class DatabaseStagingPublisher
{
    internal static readonly string[] ManagedFileNames =
    [
        AgpPaths.DefaultDatabaseFileName,
        AgpPaths.DefaultBuildMetadataFileName,
        AgpPaths.DefaultDbManifestFileName,
    ];

    internal static string AllocateStagingDirectory(
        string dbDirectory,
        DateTimeOffset? nowOverride = null)
    {
        var fullDbDir = PathSupport.TrimTrailingSeparators(Path.GetFullPath(dbDirectory));
        Directory.CreateDirectory(PathSupport.ToIoPath(fullDbDir));

        var stamp = (nowOverride ?? DateTimeOffset.Now).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var folderName = attempt == 0
                ? $"{AgpPaths.StagingPrefix}{stamp}"
                : string.Create(CultureInfo.InvariantCulture, $"{AgpPaths.StagingPrefix}{stamp}-{attempt + 1}");
            var candidate = Path.Combine(fullDbDir, folderName);
            var ioCandidate = PathSupport.ToIoPath(candidate);
            if (!Directory.Exists(ioCandidate) && !File.Exists(ioCandidate))
            {
                Directory.CreateDirectory(ioCandidate);
                return candidate;
            }
        }

        var unique = Path.Combine(fullDbDir, $"{AgpPaths.StagingPrefix}{stamp}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(PathSupport.ToIoPath(unique));
        return unique;
    }

    internal static DatabasePublishResult PublishFromStaging(
        string dbDirectory,
        string stagingDirectory,
        IDatabaseFileOperations? fileOpsOverride = null,
        Func<string>? nonceOverride = null)
    {
        var ops = fileOpsOverride ?? PhysicalDatabaseFileOperations.Instance;
        var fullDbDir = PathSupport.TrimTrailingSeparators(Path.GetFullPath(dbDirectory));
        var fullStagingDir = PathSupport.TrimTrailingSeparators(Path.GetFullPath(stagingDirectory));
        var previousDir = Path.Combine(fullDbDir, AgpPaths.PreviousSubfolderName);

        var stagingSqlite = Path.Combine(fullStagingDir, AgpPaths.DefaultDatabaseFileName);
        if (!ops.FileExists(stagingSqlite))
        {
            throw new FileNotFoundException(L.Format("BuildDb_SqliteMissingAfterBuild", stagingSqlite));
        }

        var stagingBuildMeta = Path.Combine(fullStagingDir, AgpPaths.DefaultBuildMetadataFileName);
        if (!ops.FileExists(stagingBuildMeta))
        {
            throw new FileNotFoundException(L.Format("BuildDb_MetadataMissingInStaging", stagingBuildMeta));
        }

        ops.CreateDirectory(fullDbDir);

        var stagedFileNames = ManagedFileNames
            .Where(name => ops.FileExists(Path.Combine(fullStagingDir, name)))
            .ToArray();

        var existingCurrentNames = ManagedFileNames
            .Where(name => ops.FileExists(Path.Combine(fullDbDir, name)))
            .ToArray();

        // Pre-flight check: verify no active file (or previous file to be replaced) is locked before moving anything.
        foreach (var name in existingCurrentNames)
        {
            var currentPath = Path.Combine(fullDbDir, name);
            try
            {
                ops.EnsureFileNotInUse(currentPath);
            }
            catch (Exception exception) when (ops.IsFileInUseError(exception))
            {
                throw new DatabaseInUseException(currentPath, fullStagingDir, exception);
            }
        }

        if (existingCurrentNames.Length > 0 && ops.DirectoryExists(previousDir))
        {
            foreach (var name in ManagedFileNames)
            {
                var prevFile = Path.Combine(previousDir, name);
                if (!ops.FileExists(prevFile))
                {
                    continue;
                }

                try
                {
                    ops.EnsureFileNotInUse(prevFile);
                }
                catch (Exception exception) when (ops.IsFileInUseError(exception))
                {
                    throw new DatabaseInUseException(prevFile, fullStagingDir, exception);
                }
            }
        }

        var nonce = nonceOverride?.Invoke() ?? $"{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}";
        var previousNextDir = Path.Combine(fullDbDir, $".previous-next-{nonce}");
        var previousOldDir = Path.Combine(fullDbDir, $".previous-old-{nonce}");

        var movedToPrevious = new List<(string FileName, string SourcePath, string BackupPath)>();
        var movedToCurrent = new List<(string FileName, string StagingPath, string CurrentPath)>();
        var rotatedOldPrevious = false;
        var promotedNewPrevious = false;

        void RollbackSafely()
        {
            // 1. Move any already-promoted new files back into staging so staging remains intact.
            for (var i = movedToCurrent.Count - 1; i >= 0; i--)
            {
                var item = movedToCurrent[i];
                try
                {
                    if (ops.FileExists(item.CurrentPath))
                    {
                        ops.MoveFile(item.CurrentPath, item.StagingPath);
                    }
                }
                catch
                {
                    // Best-effort rollback.
                }
            }

            // 2. Restore any old current files moved into previous (or previous-next).
            var backupContainer = promotedNewPrevious ? previousDir : previousNextDir;
            for (var i = movedToPrevious.Count - 1; i >= 0; i--)
            {
                var item = movedToPrevious[i];
                var currentBackupPath = Path.Combine(backupContainer, item.FileName);
                try
                {
                    if (ops.FileExists(currentBackupPath))
                    {
                        ops.MoveFile(currentBackupPath, item.SourcePath);
                    }
                }
                catch
                {
                    // Best-effort rollback.
                }
            }

            // 3. Remove empty temporary/new previous container and restore the prior previous/ directory if rotated.
            try
            {
                if (ops.DirectoryExists(backupContainer) && ops.IsDirectoryEmpty(backupContainer))
                {
                    ops.DeleteDirectory(backupContainer, recursive: false);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }

            if (rotatedOldPrevious && ops.DirectoryExists(previousOldDir) && !ops.DirectoryExists(previousDir))
            {
                try
                {
                    ops.MoveDirectory(previousOldDir, previousDir);
                }
                catch
                {
                    // Best-effort rollback.
                }
            }
        }

        // Phase 1: Move existing current files out of db/ into db/previous/ (keeping only one previous version).
        if (existingCurrentNames.Length > 0)
        {
            ops.CreateDirectory(previousNextDir);

            foreach (var name in existingCurrentNames)
            {
                var currentPath = Path.Combine(fullDbDir, name);
                var backupPath = Path.Combine(previousNextDir, name);
                try
                {
                    ops.MoveFile(currentPath, backupPath);
                    movedToPrevious.Add((name, currentPath, backupPath));
                }
                catch (Exception exception)
                {
                    RollbackSafely();
                    if (ops.IsFileInUseError(exception))
                    {
                        throw new DatabaseInUseException(currentPath, fullStagingDir, exception);
                    }

                    throw;
                }
            }

            if (ops.DirectoryExists(previousDir))
            {
                try
                {
                    ops.MoveDirectory(previousDir, previousOldDir);
                    rotatedOldPrevious = true;
                }
                catch (Exception exception)
                {
                    RollbackSafely();
                    if (ops.IsFileInUseError(exception))
                    {
                        throw new DatabaseInUseException(previousDir, fullStagingDir, exception);
                    }

                    throw;
                }
            }

            try
            {
                ops.MoveDirectory(previousNextDir, previousDir);
                promotedNewPrevious = true;
            }
            catch (Exception exception)
            {
                RollbackSafely();
                if (ops.IsFileInUseError(exception))
                {
                    throw new DatabaseInUseException(previousDir, fullStagingDir, exception);
                }

                throw;
            }
        }

        // Phase 2: Move newly built files from staging into db/.
        foreach (var name in stagedFileNames)
        {
            var stagedPath = Path.Combine(fullStagingDir, name);
            var targetPath = Path.Combine(fullDbDir, name);
            try
            {
                ops.MoveFile(stagedPath, targetPath);
                movedToCurrent.Add((name, stagedPath, targetPath));
            }
            catch (Exception exception)
            {
                RollbackSafely();
                if (ops.IsFileInUseError(exception))
                {
                    throw new DatabaseInUseException(targetPath, fullStagingDir, exception);
                }

                throw;
            }
        }

        // Phase 3: Best-effort cleanup of the displaced previous-old directory and now-empty staging directory.
        if (rotatedOldPrevious && ops.DirectoryExists(previousOldDir))
        {
            try
            {
                ops.DeleteDirectory(previousOldDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup; db/ and db/previous/ are already consistent.
            }
        }

        if (ops.DirectoryExists(fullStagingDir) && ops.IsDirectoryEmpty(fullStagingDir))
        {
            try
            {
                ops.DeleteDirectory(fullStagingDir, recursive: false);
            }
            catch
            {
                // Best-effort cleanup of empty staging directory.
            }
        }

        var publishedDbPath = Path.Combine(fullDbDir, AgpPaths.DefaultDatabaseFileName);
        var publishedMetaPath = Path.Combine(fullDbDir, AgpPaths.DefaultBuildMetadataFileName);
        var publishedManifestPath = stagedFileNames.Contains(AgpPaths.DefaultDbManifestFileName, StringComparer.Ordinal)
            ? Path.Combine(fullDbDir, AgpPaths.DefaultDbManifestFileName)
            : null;

        return new DatabasePublishResult(
            DatabasePath: publishedDbPath,
            BuildMetadataPath: publishedMetaPath,
            DbManifestPath: publishedManifestPath,
            PreviousDirectory: existingCurrentNames.Length > 0 ? previousDir : null,
            PublishedFiles: stagedFileNames,
            BackedUpFiles: existingCurrentNames);
    }

    internal static void MoveKeepJsonToExportDirectory(string stagingJsonRoot, string targetExportDirectory)
    {
        var fullJsonRoot = PathSupport.TrimTrailingSeparators(Path.GetFullPath(stagingJsonRoot));
        var fullTargetDir = PathSupport.TrimTrailingSeparators(Path.GetFullPath(targetExportDirectory));
        var ioJsonRoot = PathSupport.ToIoPath(fullJsonRoot);
        if (!Directory.Exists(ioJsonRoot))
        {
            return;
        }

        Directory.CreateDirectory(PathSupport.ToIoPath(fullTargetDir));

        string[] stageSubdirs = ["export", "inventory", "export-full"];
        foreach (var subdir in stageSubdirs)
        {
            var sourceSub = Path.Combine(fullJsonRoot, subdir);
            var ioSourceSub = PathSupport.ToIoPath(sourceSub);
            if (!Directory.Exists(ioSourceSub))
            {
                continue;
            }

            var destSub = Path.Combine(fullTargetDir, subdir);
            var ioDestSub = PathSupport.ToIoPath(destSub);
            if (Directory.Exists(ioDestSub))
            {
                Directory.Delete(ioDestSub, recursive: true);
            }

            Directory.Move(ioSourceSub, ioDestSub);
        }

        if (Directory.Exists(ioJsonRoot) && !Directory.EnumerateFileSystemEntries(ioJsonRoot).Any())
        {
            Directory.Delete(ioJsonRoot, recursive: false);
        }
    }
}
