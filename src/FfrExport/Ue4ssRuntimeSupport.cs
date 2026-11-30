using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FfrExport;

internal sealed class Ue4ssCleanupAccessException : IOException
{
    internal Ue4ssCleanupAccessException(string targetPath, string reason, Exception innerException)
        : base(innerException.Message, innerException)
    {
        TargetPath = targetPath;
        Reason = reason;
    }

    internal string TargetPath { get; }

    internal string Reason { get; }

    internal bool IsAccessDenied =>
        string.Equals(Reason, ProgressProtocol.CleanupReasonAccessDenied, StringComparison.Ordinal);

    internal bool IsFileInUse =>
        string.Equals(Reason, ProgressProtocol.CleanupReasonInUse, StringComparison.Ordinal);
}

internal enum Ue4ssInstallState
{
    NotInstalled,
    InstalledByFfrExport,
    InstalledByUser,
    PartialUnknown,
}

internal sealed record Ue4ssInspection(
    Ue4ssInstallState State,
    string Win64Directory,
    string Ue4ssDirectory,
    string MarkerPath,
    bool HasDwmapiDll,
    bool HasUe4ssDll,
    bool HasValidMarker,
    string? InstalledVersion);

internal sealed record Ue4ssCleanupPlan(
    Ue4ssInspection Inspection,
    string[] MarkerFilesToDelete,
    string[] MarkerDirectoriesToClean,
    string[] RemnantPathsToDelete,
    string[] ForeignPathsToMove,
    string? MarkerReadError = null)
{
    internal bool IsForeignUe4ss =>
        Inspection.State is Ue4ssInstallState.InstalledByUser or Ue4ssInstallState.PartialUnknown;

    internal bool HasOurManagedInstall =>
        Inspection.State == Ue4ssInstallState.InstalledByFfrExport && Inspection.HasValidMarker;

    internal bool HasRemnants => RemnantPathsToDelete.Length > 0;

    internal bool HasForeignItems => ForeignPathsToMove.Length > 0;

    internal bool HasAnythingDetected =>
        HasOurManagedInstall
        || HasRemnants
        || HasForeignItems
        || Inspection.State != Ue4ssInstallState.NotInstalled
        || File.Exists(PathSupport.ToIoPath(Inspection.MarkerPath));
}

/// <summary>
/// Shared UE4SS runtime inspection, cleanup preview, temporary mod cleanup, and game process lifecycle helpers
/// linked into both FfrExport (CLI) and FfrExport.Gui (WinForms) without pulling CUE4Parse or network dependencies.
/// </summary>
internal static class Ue4ssRuntimeSupport
{
    internal const string GameProcessName = "FFRS-Win64-Shipping";
    internal const string GameExeFileName = "FFRS-Win64-Shipping.exe";
    internal const string RelativeWin64Subpath = "FFRS/Binaries/Win64";
    internal const string RelativeUe4ssSubpath = "FFRS/Binaries/Win64/ue4ss";
    internal const string DwmapiFileName = "dwmapi.dll";
    internal const string Ue4ssDllFileName = "UE4SS.dll";
    internal const string MarkerFileName = ".installed-by-ffr-export.json";
    internal const string DumpModName = "FfrUsmapDump";
    internal const string EnabledTxtFileName = "enabled.txt";
    internal const string ModsTxtFileName = "mods.txt";
    internal const string DoneMarkerFileName = "ffr-export-usmap.done";
    internal const string SteamRunGameUri = "steam://rungameid/3259780";
    internal const string InstalledByIdentifier = "ffr-export";
    internal const string BlockedPathExceptionDataKey = "FfrExport.BlockedPath";

    private static readonly UTF8Encoding Utf8WithoutBom = new(false);

    internal static string GetWin64Directory(string gameDirectory)
    {
        return SteamLocator.CombineRelativeSubpath(
            PathSupport.TrimTrailingSeparators(Path.GetFullPath(gameDirectory)),
            RelativeWin64Subpath);
    }

    internal static string GetUe4ssDirectory(string gameDirectory)
    {
        return Path.Combine(GetWin64Directory(gameDirectory), "ue4ss");
    }

    internal static string GetInstallMarkerPath(string gameDirectory)
    {
        return Path.Combine(GetUe4ssDirectory(gameDirectory), MarkerFileName);
    }

    internal static string GetDumpModDirectory(string gameDirectory)
    {
        return Path.Combine(GetUe4ssDirectory(gameDirectory), "Mods", DumpModName);
    }

    internal static string GetDoneMarkerPath(string gameDirectory)
    {
        return Path.Combine(GetUe4ssDirectory(gameDirectory), DoneMarkerFileName);
    }

    /// <summary>
    /// Returns true only when the marker file ue4ss/.installed-by-ffr-export.json exists
    /// and contains valid metadata written by ffr-export.
    /// </summary>
    internal static bool HasOwnInstallMarker(string? gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return false;
        }

        try
        {
            var markerPath = GetInstallMarkerPath(gameDirectory);
            return TryReadMarkerHeader(markerPath, out _);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Inspects whether UE4SS is installed in the given game directory and distinguishes between
    /// a user's pre-existing installation and an installation managed by ffr-export.
    /// </summary>
    internal static Ue4ssInspection InspectUe4ssState(string gameDirectory)
    {
        var win64Dir = GetWin64Directory(gameDirectory);
        var ue4ssDir = Path.Combine(win64Dir, "ue4ss");
        var dwmapiPath = Path.Combine(win64Dir, DwmapiFileName);
        var ue4ssDllPath = Path.Combine(ue4ssDir, Ue4ssDllFileName);
        var markerPath = Path.Combine(ue4ssDir, MarkerFileName);

        var hasDwmapi = File.Exists(PathSupport.ToIoPath(dwmapiPath));
        var hasUe4ssDll = File.Exists(PathSupport.ToIoPath(ue4ssDllPath));
        var hasValidMarker = TryReadMarkerHeader(markerPath, out var version);

        Ue4ssInstallState state;
        if (hasDwmapi && hasUe4ssDll)
        {
            state = hasValidMarker
                ? Ue4ssInstallState.InstalledByFfrExport
                : Ue4ssInstallState.InstalledByUser;
        }
        else if (!hasDwmapi && !hasUe4ssDll && !hasValidMarker)
        {
            state = Ue4ssInstallState.NotInstalled;
        }
        else if (hasValidMarker)
        {
            state = Ue4ssInstallState.InstalledByFfrExport;
        }
        else
        {
            state = Ue4ssInstallState.PartialUnknown;
        }

        return new Ue4ssInspection(
            state,
            win64Dir,
            ue4ssDir,
            markerPath,
            hasDwmapi,
            hasUe4ssDll,
            hasValidMarker,
            version);
    }

    /// <summary>
    /// Builds a read-only preview of all files and directories that would be deleted or moved
    /// during UE4SS cleanup, used by both the GUI confirmation dialog and CLI preview.
    /// </summary>
    internal static Ue4ssCleanupPlan InspectCleanupPlan(string gameDirectory)
    {
        var inspection = InspectUe4ssState(gameDirectory);
        var remnants = CollectOurRemnantRelativePaths(inspection.Win64Directory, inspection.Ue4ssDirectory);
        var markerFiles = new List<string>();
        var markerDirs = new List<string>();
        string? markerReadError = null;

        if (inspection.State == Ue4ssInstallState.InstalledByFfrExport && inspection.HasValidMarker)
        {
            if (TryReadMarkerManifestPaths(inspection.MarkerPath, out var rawFiles, out var rawDirs, out var err))
            {
                foreach (var relFile in rawFiles)
                {
                    if (TryResolveSafeRelativeUnderWin64(inspection.Win64Directory, relFile, out var fullFile)
                        && File.Exists(PathSupport.ToIoPath(fullFile)))
                    {
                        markerFiles.Add(relFile.Replace('\\', '/'));
                    }
                }

                var markerRel = $"ue4ss/{MarkerFileName}";
                if (File.Exists(PathSupport.ToIoPath(inspection.MarkerPath))
                    && !markerFiles.Contains(markerRel, StringComparer.OrdinalIgnoreCase))
                {
                    markerFiles.Add(markerRel);
                }

                foreach (var relDir in rawDirs)
                {
                    if (TryResolveSafeRelativeUnderWin64(inspection.Win64Directory, relDir, out var fullDir)
                        && Directory.Exists(PathSupport.ToIoPath(fullDir)))
                    {
                        markerDirs.Add(relDir.Replace('\\', '/') + "/");
                    }
                }
            }
            else
            {
                markerReadError = err;
            }
        }

        var foreignItems = new List<string>();
        if (inspection.State is Ue4ssInstallState.InstalledByUser or Ue4ssInstallState.PartialUnknown)
        {
            if (inspection.HasDwmapiDll)
            {
                foreignItems.Add(DwmapiFileName);
            }

            if (Directory.Exists(PathSupport.ToIoPath(inspection.Ue4ssDirectory)))
            {
                foreignItems.Add("ue4ss/");
            }
        }

        return new Ue4ssCleanupPlan(
            inspection,
            [.. markerFiles.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)],
            [.. markerDirs.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)],
            remnants,
            [.. foreignItems],
            markerReadError);
    }

    internal static string FormatCleanupPreviewText(
        Ue4ssCleanupPlan plan,
        bool includeForeign,
        string backupRootPreview)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var sb = new StringBuilder();
        sb.AppendLine(L.Format("Ue4ss_PreviewWin64Dir", plan.Inspection.Win64Directory));
        sb.AppendLine();

        if (plan.HasOurManagedInstall)
        {
            sb.AppendLine(L.Get("Ue4ss_PreviewOwnHeader"));
            if (plan.MarkerFilesToDelete.Length == 0)
            {
                sb.AppendLine(L.Get("Ue4ss_PreviewOwnNoneLeft"));
            }
            else
            {
                foreach (var file in plan.MarkerFilesToDelete)
                {
                    sb.AppendLine(L.Format("Ue4ss_PreviewTagDelete", file));
                }
            }

            if (plan.MarkerDirectoriesToClean.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine(L.Get("Ue4ss_PreviewEmptyDirsHeader"));
                foreach (var dir in plan.MarkerDirectoriesToClean)
                {
                    sb.AppendLine(L.Format("Ue4ss_PreviewTagCleanDir", dir));
                }
            }

            if (plan.HasRemnants)
            {
                sb.AppendLine();
                sb.AppendLine(L.Get("Ue4ss_PreviewAlsoRemnantsHeader"));
                foreach (var remnant in plan.RemnantPathsToDelete)
                {
                    sb.AppendLine(L.Format("Ue4ss_PreviewTagDeleteRemnant", remnant));
                }
            }

            return sb.ToString().TrimEnd();
        }

        if (plan.IsForeignUe4ss)
        {
            sb.AppendLine(L.Get("Ue4ss_PreviewForeignRemnantsHeader"));
            if (plan.HasRemnants)
            {
                foreach (var remnant in plan.RemnantPathsToDelete)
                {
                    sb.AppendLine(L.Format("Ue4ss_PreviewTagDeleteRemnant", remnant));
                }
            }
            else
            {
                sb.AppendLine(L.Get("Ue4ss_PreviewNoRemnants"));
            }

            sb.AppendLine();
            if (includeForeign)
            {
                sb.AppendLine(L.Format("Ue4ss_PreviewForeignMoveHeader", backupRootPreview));
                foreach (var item in plan.ForeignPathsToMove)
                {
                    sb.AppendLine(L.Format("Ue4ss_PreviewTagMoveToBackup", item));
                }

                sb.AppendLine();
                sb.AppendLine(L.Get("Ue4ss_PreviewRestoreNote"));
            }
            else
            {
                sb.AppendLine(L.Get("Ue4ss_PreviewForeignKeepHeader"));
                foreach (var item in plan.ForeignPathsToMove)
                {
                    sb.AppendLine(L.Format("Ue4ss_PreviewTagKeep", item));
                }
            }

            return sb.ToString().TrimEnd();
        }

        if (plan.HasRemnants)
        {
            sb.AppendLine(L.Get("Ue4ss_PreviewRemnantsOnlyHeader"));
            foreach (var remnant in plan.RemnantPathsToDelete)
            {
                sb.AppendLine(L.Format("Ue4ss_PreviewTagDeleteRemnant", remnant));
            }

            return sb.ToString().TrimEnd();
        }

        return L.Get("Ue4ss_PreviewNothingFound");
    }

    internal static string[] CollectOurRemnantRelativePaths(string win64Dir, string ue4ssDir)
    {
        var items = new List<string>();
        var dumpModDir = Path.Combine(ue4ssDir, "Mods", DumpModName);
        if (Directory.Exists(PathSupport.ToIoPath(dumpModDir)))
        {
            items.Add($"ue4ss/Mods/{DumpModName}/");
        }

        var donePath = Path.Combine(ue4ssDir, DoneMarkerFileName);
        if (File.Exists(PathSupport.ToIoPath(donePath)))
        {
            items.Add($"ue4ss/{DoneMarkerFileName}");
        }

        var ioUe4ssDir = PathSupport.ToIoPath(ue4ssDir);
        if (Directory.Exists(ioUe4ssDir))
        {
            try
            {
                foreach (var rawFile in Directory.EnumerateFiles(ioUe4ssDir, "*.tmp", SearchOption.TopDirectoryOnly))
                {
                    var fileName = Path.GetFileName(rawFile);
                    if (!string.IsNullOrEmpty(fileName))
                    {
                        items.Add($"ue4ss/{fileName}");
                    }
                }
            }
            catch
            {
                // Ignore enumeration failures during best-effort preview.
            }
        }

        return items
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Cleans all remnants created by ffr-export inside the game directory:
    /// ue4ss/Mods/FfrUsmapDump/, ue4ss/ffr-export-usmap.done, and *.tmp files directly inside ue4ss/.
    /// Strips the ReadOnly attribute only on files being deleted.
    /// When throwOnAccessError is true, UnauthorizedAccessException and sharing-violation IOException
    /// are surfaced as Ue4ssCleanupAccessException with the exact failing path.
    /// </summary>
    internal static (int RemovedFiles, int RemovedDirs) CleanOurRemnants(
        string gameDirectory,
        bool removeEmptyParentDirs = false,
        Action<string>? log = null,
        bool throwOnAccessError = false,
        Action<string>? beforeDeleteHook = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return (0, 0);
        }

        var removedFiles = 0;
        var removedDirs = 0;
        var ue4ssDir = GetUe4ssDirectory(gameDirectory);
        var modsDir = Path.Combine(ue4ssDir, "Mods");
        var dumpModDir = Path.Combine(modsDir, DumpModName);

        var ioDumpModDir = PathSupport.ToIoPath(dumpModDir);
        if (Directory.Exists(ioDumpModDir))
        {
            try
            {
                DeleteDirectoryTreeClearingReadOnly(
                    dumpModDir,
                    ref removedFiles,
                    ref removedDirs,
                    deleteRootItself: true,
                    deferredFileFullPath: null,
                    beforeDeleteHook: beforeDeleteHook);
            }
            catch (Ue4ssCleanupAccessException) when (throwOnAccessError)
            {
                throw;
            }
            catch (Exception exception)
            {
                log?.Invoke(L.Format("Ue4ss_WarnRemoveDumpModDir", dumpModDir, exception.Message));
            }
        }

        var donePath = Path.Combine(ue4ssDir, DoneMarkerFileName);
        if (TryDeleteExistingFile(donePath, log, throwOnAccessError, beforeDeleteHook))
        {
            removedFiles++;
        }

        var ioUe4ssDir = PathSupport.ToIoPath(ue4ssDir);
        if (Directory.Exists(ioUe4ssDir))
        {
            string[] tmpFiles = [];
            try
            {
                tmpFiles = Directory.EnumerateFiles(ioUe4ssDir, "*.tmp", SearchOption.TopDirectoryOnly)
                    .Select(Path.GetFullPath)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception exception) when (throwOnAccessError && TryClassifyAccessFailure(exception, out var reason))
            {
                throw new Ue4ssCleanupAccessException(ue4ssDir, reason, exception);
            }
            catch (Exception exception)
            {
                log?.Invoke(L.Format("Ue4ss_WarnScanTmpFiles", ue4ssDir, exception.Message));
            }

            foreach (var tmpFile in tmpFiles)
            {
                if (TryDeleteExistingFile(tmpFile, log, throwOnAccessError, beforeDeleteHook))
                {
                    removedFiles++;
                }
            }
        }

        if (removeEmptyParentDirs)
        {
            if (DeleteEmptyDirectory(modsDir, throwOnAccessError, beforeDeleteHook))
            {
                removedDirs++;
            }

            if (DeleteEmptyDirectory(ue4ssDir, throwOnAccessError, beforeDeleteHook))
            {
                removedDirs++;
            }
        }

        return (removedFiles, removedDirs);
    }

    internal static bool TryClassifyAccessFailure(Exception exception, out string reason)
    {
        const int Win32FacilityMask = unchecked((int)0xFFFF0000);
        const int Win32FacilityCode = unchecked((int)0x80070000);
        const int Win32ErrorAccessDenied = 5;
        const int Win32ErrorWriteProtect = 19;
        const int Win32ErrorSharingViolation = 32;
        const int Win32ErrorLockViolation = 33;
        const int Win32ErrorUserMappedFile = 1224;
        const int UnixErrnoTxtBsy = 26;

        Exception? current = exception;
        for (var depth = 0; depth < 8 && current is not null; depth++)
        {
            if (current is Ue4ssCleanupAccessException cleanupEx)
            {
                reason = cleanupEx.Reason;
                return true;
            }

            if (current is UnauthorizedAccessException)
            {
                reason = ProgressProtocol.CleanupReasonAccessDenied;
                return true;
            }

            if (current is IOException ioEx)
            {
                var hr = ioEx.HResult;
                if ((hr & Win32FacilityMask) == Win32FacilityCode)
                {
                    var win32Code = hr & 0xFFFF;
                    if (win32Code is Win32ErrorSharingViolation or Win32ErrorLockViolation or Win32ErrorUserMappedFile)
                    {
                        reason = ProgressProtocol.CleanupReasonInUse;
                        return true;
                    }

                    if (win32Code is Win32ErrorAccessDenied or Win32ErrorWriteProtect)
                    {
                        reason = ProgressProtocol.CleanupReasonAccessDenied;
                        return true;
                    }
                }
                else if (!OperatingSystem.IsWindows() && hr == UnixErrnoTxtBsy)
                {
                    reason = ProgressProtocol.CleanupReasonInUse;
                    return true;
                }
            }

            current = current.InnerException;
        }

        reason = string.Empty;
        return false;
    }

    internal static bool IsAccessDeniedFailure(Exception exception)
    {
        return TryClassifyAccessFailure(exception, out var reason)
            && string.Equals(reason, ProgressProtocol.CleanupReasonAccessDenied, StringComparison.Ordinal);
    }

    internal static string? TryGetAccessDeniedPath(Exception exception)
    {
        Exception? current = exception;
        for (var depth = 0; depth < 8 && current is not null; depth++)
        {
            if (current is Ue4ssCleanupAccessException cleanupEx
                && cleanupEx.IsAccessDenied
                && !string.IsNullOrWhiteSpace(cleanupEx.TargetPath))
            {
                return cleanupEx.TargetPath;
            }

            if (current.Data.Contains(BlockedPathExceptionDataKey)
                && current.Data[BlockedPathExceptionDataKey] is string dataPath
                && !string.IsNullOrWhiteSpace(dataPath))
            {
                return dataPath;
            }

            current = current.InnerException;
        }

        return null;
    }

    /// <summary>
    /// Deletes a single existing file after clearing its ReadOnly attribute if set.
    /// Classifies permission and sharing/lock failures into Ue4ssCleanupAccessException with the exact path.
    /// </summary>
    internal static bool DeleteFileClearingReadOnly(
        string fullPath,
        Action<string>? beforeDeleteHook = null)
    {
        var ioPath = PathSupport.ToIoPath(fullPath);
        if (!File.Exists(ioPath))
        {
            return false;
        }

        try
        {
            beforeDeleteHook?.Invoke(fullPath);
            var attrs = File.GetAttributes(ioPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(ioPath, attrs & ~FileAttributes.ReadOnly);
            }

            File.Delete(ioPath);
            return true;
        }
        catch (Exception exception) when (TryClassifyAccessFailure(exception, out var reason))
        {
            throw new Ue4ssCleanupAccessException(fullPath, reason, exception);
        }
    }

    internal static bool DeleteEmptyDirectory(
        string dirPath,
        bool throwOnAccessError = false,
        Action<string>? beforeDeleteHook = null)
    {
        var ioDir = PathSupport.ToIoPath(dirPath);
        if (!Directory.Exists(ioDir))
        {
            return false;
        }

        try
        {
            if (Directory.EnumerateFileSystemEntries(ioDir).Any())
            {
                return false;
            }

            beforeDeleteHook?.Invoke(dirPath);
            Directory.Delete(ioDir, recursive: false);
            return true;
        }
        catch (Exception exception) when (TryClassifyAccessFailure(exception, out var reason))
        {
            if (throwOnAccessError)
            {
                throw new Ue4ssCleanupAccessException(dirPath, reason, exception);
            }

            return false;
        }
        catch when (!throwOnAccessError)
        {
            // Ignore locked or non-empty directory cleanup failures when running best-effort.
            return false;
        }
    }

    /// <summary>
    /// Recursively deletes a directory tree one file and subdirectory at a time, stripping the
    /// ReadOnly attribute only on files being deleted and optionally deferring one sentinel file
    /// (such as ue4ss/UE4SS.dll) until all sibling files and subdirectories are removed.
    /// </summary>
    internal static void DeleteDirectoryTreeClearingReadOnly(
        string rootDir,
        ref int removedFiles,
        ref int removedDirs,
        bool deleteRootItself = true,
        string? deferredFileFullPath = null,
        Action<string>? beforeDeleteHook = null)
    {
        var fullRoot = PathSupport.TrimTrailingSeparators(Path.GetFullPath(rootDir));
        var normalizedDeferred = string.IsNullOrWhiteSpace(deferredFileFullPath)
            ? null
            : PathSupport.TrimTrailingSeparators(Path.GetFullPath(deferredFileFullPath));
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        DeleteDirectoryTreeRecursive(
            fullRoot,
            deleteThisDirectory: deleteRootItself,
            normalizedDeferred,
            pathComparison,
            ref removedFiles,
            ref removedDirs,
            beforeDeleteHook);
    }

    private static void DeleteDirectoryTreeRecursive(
        string currentDir,
        bool deleteThisDirectory,
        string? normalizedDeferredFile,
        StringComparison pathComparison,
        ref int removedFiles,
        ref int removedDirs,
        Action<string>? beforeDeleteHook)
    {
        var ioDir = PathSupport.ToIoPath(currentDir);
        if (!Directory.Exists(ioDir))
        {
            return;
        }

        string[] subdirs;
        string[] files;
        try
        {
            subdirs = Directory.EnumerateDirectories(ioDir, "*", SearchOption.TopDirectoryOnly)
                .Select(path => PathSupport.TrimTrailingSeparators(Path.GetFullPath(path)))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            files = Directory.EnumerateFiles(ioDir, "*", SearchOption.TopDirectoryOnly)
                .Select(path => PathSupport.TrimTrailingSeparators(Path.GetFullPath(path)))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (TryClassifyAccessFailure(exception, out var reason))
        {
            throw new Ue4ssCleanupAccessException(currentDir, reason, exception);
        }

        foreach (var subdir in subdirs)
        {
            DeleteDirectoryTreeRecursive(
                subdir,
                deleteThisDirectory: true,
                normalizedDeferredFile,
                pathComparison,
                ref removedFiles,
                ref removedDirs,
                beforeDeleteHook);
        }

        string? deferredMatch = null;
        foreach (var file in files)
        {
            if (normalizedDeferredFile is not null
                && string.Equals(file, normalizedDeferredFile, pathComparison))
            {
                deferredMatch = file;
                continue;
            }

            if (DeleteFileClearingReadOnly(file, beforeDeleteHook))
            {
                removedFiles++;
            }
        }

        if (deferredMatch is not null && DeleteFileClearingReadOnly(deferredMatch, beforeDeleteHook))
        {
            removedFiles++;
        }

        if (deleteThisDirectory && DeleteEmptyDirectory(currentDir, throwOnAccessError: true, beforeDeleteHook))
        {
            removedDirs++;
        }
    }

    internal static bool TryReadMarkerHeader(string markerPath, out string? version)
    {
        version = null;
        try
        {
            var ioPath = PathSupport.ToIoPath(markerPath);
            if (!File.Exists(ioPath))
            {
                return false;
            }

            var json = File.ReadAllText(ioPath, Utf8WithoutBom);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!doc.RootElement.TryGetProperty("installed_by", out var installedByProp)
                || installedByProp.ValueKind != JsonValueKind.String
                || !string.Equals(installedByProp.GetString(), InstalledByIdentifier, StringComparison.Ordinal))
            {
                return false;
            }

            if (!doc.RootElement.TryGetProperty("files", out var filesProp)
                || filesProp.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            if (doc.RootElement.TryGetProperty("ue4ss_version", out var versionProp)
                && versionProp.ValueKind == JsonValueKind.String)
            {
                version = versionProp.GetString();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Disables and removes the temporary FfrUsmapDump mod and completion marker without touching
    /// mods.txt, UE4SS core files, or any other mods.
    /// When throwOnAccessError is true, access-denied failures surface as Ue4ssCleanupAccessException
    /// with the exact blocked path.
    /// </summary>
    internal static void DisableAndRemoveDumpMod(
        string gameDirectory,
        Action<string>? log = null,
        bool throwOnAccessError = false,
        Action<string>? beforeDeleteHook = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return;
        }

        try
        {
            var modDir = GetDumpModDirectory(gameDirectory);
            var enabledTxt = Path.Combine(modDir, EnabledTxtFileName);
            var ioEnabled = PathSupport.ToIoPath(enabledTxt);
            if (File.Exists(ioEnabled))
            {
                try
                {
                    DeleteFileClearingReadOnly(enabledTxt, beforeDeleteHook);
                }
                catch (Ue4ssCleanupAccessException accessEx) when (throwOnAccessError && accessEx.IsAccessDenied)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    log?.Invoke(L.Format("Ue4ss_WarnDeleteEnabledTxt", enabledTxt, exception.Message));
                }
            }

            var ioModDir = PathSupport.ToIoPath(modDir);
            if (Directory.Exists(ioModDir))
            {
                try
                {
                    var tmpFiles = 0;
                    var tmpDirs = 0;
                    DeleteDirectoryTreeClearingReadOnly(
                        modDir,
                        ref tmpFiles,
                        ref tmpDirs,
                        deleteRootItself: true,
                        deferredFileFullPath: null,
                        beforeDeleteHook: beforeDeleteHook);
                }
                catch (Ue4ssCleanupAccessException accessEx) when (throwOnAccessError && accessEx.IsAccessDenied)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    log?.Invoke(L.Format("Ue4ss_WarnRemoveDumpModDir", modDir, exception.Message));
                }
            }

            var donePath = GetDoneMarkerPath(gameDirectory);
            if (throwOnAccessError)
            {
                TryDeleteFileThrowingOnAccessDenied(donePath, beforeDeleteHook);
                TryDeleteFileThrowingOnAccessDenied(donePath + ".tmp", beforeDeleteHook);
            }
            else
            {
                TryDeleteFileQuietly(donePath);
                TryDeleteFileQuietly(donePath + ".tmp");
            }
        }
        catch (Ue4ssCleanupAccessException accessEx) when (throwOnAccessError && accessEx.IsAccessDenied)
        {
            throw;
        }
        catch (Exception exception)
        {
            log?.Invoke(L.Format("Ue4ss_WarnDisableDumpMod", exception.Message));
        }
    }

    internal static bool IsGameProcessRunning()
    {
        var processes = Process.GetProcessesByName(GameProcessName);
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>
    /// Attempts graceful shutdown via CloseMainWindow first, waits up to gracefulWait (15s by default),
    /// then terminates any remaining FFRS-Win64-Shipping processes.
    /// </summary>
    internal static async Task CloseGameProcessesAsync(
        TimeSpan gracefulWait,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var processes = Process.GetProcessesByName(GameProcessName);
        if (processes.Length == 0)
        {
            return;
        }

        try
        {
            log?.Invoke(L.Format("Ue4ss_ClosingGameProcesses", GameExeFileName, processes.Length));
            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        _ = process.CloseMainWindow();
                    }
                }
                catch
                {
                    // Ignore races where the process exited or has no main window yet.
                }
            }

            var deadline = DateTimeOffset.UtcNow + gracefulWait;
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (AllExited(processes))
                {
                    log?.Invoke(L.Get("Ue4ss_GameClosedGracefully"));
                    return;
                }

                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        log?.Invoke(L.Format("Ue4ss_GameForceKill", (int)Math.Ceiling(gracefulWait.TotalSeconds), process.Id));
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(5000);
                    }
                }
                catch
                {
                    // Ignore races where the process exited between HasExited and Kill.
                }
            }
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static bool TryReadMarkerManifestPaths(
        string markerPath,
        out List<string> files,
        out List<string> directories,
        out string? errorMessage)
    {
        files = [];
        directories = [];
        errorMessage = null;
        try
        {
            var json = File.ReadAllText(PathSupport.ToIoPath(markerPath), Utf8WithoutBom);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("files", out var filesProp)
                && filesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in filesProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var val = item.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            files.Add(val);
                        }
                    }
                }
            }

            if (doc.RootElement.TryGetProperty("directories", out var dirsProp)
                && dirsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dirsProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var val = item.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            directories.Add(val);
                        }
                    }
                }
            }

            return true;
        }
        catch (Exception exception)
        {
            errorMessage = exception.Message;
            return false;
        }
    }

    private static bool TryResolveSafeRelativeUnderWin64(string win64Dir, string rawRelative, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawRelative))
        {
            return false;
        }

        var normalized = rawRelative.Replace('\\', '/');
        if (normalized.StartsWith('/')
            || normalized.Contains('\0', StringComparison.Ordinal)
            || (normalized.Length >= 2 && normalized[1] == ':'))
        {
            return false;
        }

        foreach (var segment in normalized.Split('/'))
        {
            if (string.IsNullOrEmpty(segment) || segment == "." || segment == "..")
            {
                return false;
            }
        }

        try
        {
            var fullWin64 = PathSupport.TrimTrailingSeparators(Path.GetFullPath(win64Dir));
            var combined = Path.GetFullPath(SteamLocator.CombineRelativeSubpath(fullWin64, normalized));
            if (!PathSupport.IsSameOrDescendantPath(fullWin64, combined))
            {
                return false;
            }

            fullPath = combined;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDeleteExistingFile(
        string path,
        Action<string>? log,
        bool throwOnAccessError = false,
        Action<string>? beforeDeleteHook = null)
    {
        try
        {
            return DeleteFileClearingReadOnly(path, beforeDeleteHook);
        }
        catch (Ue4ssCleanupAccessException) when (throwOnAccessError)
        {
            throw;
        }
        catch (Exception exception)
        {
            log?.Invoke(L.Format("Ue4ss_WarnDeleteRemnantFile", path, exception.Message));
            return false;
        }
    }

    private static bool AllExited(Process[] processes)
    {
        foreach (var process in processes)
        {
            try
            {
                if (!process.HasExited)
                {
                    return false;
                }
            }
            catch
            {
                // Treat inaccessible or already-terminated handles as exited.
            }
        }

        return true;
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            DeleteFileClearingReadOnly(path);
        }
        catch
        {
            // Ignore cleanup errors for stale temporary files.
        }
    }

    private static void TryDeleteFileThrowingOnAccessDenied(string path, Action<string>? beforeDeleteHook)
    {
        try
        {
            DeleteFileClearingReadOnly(path, beforeDeleteHook);
        }
        catch (Ue4ssCleanupAccessException accessEx) when (accessEx.IsAccessDenied)
        {
            throw;
        }
        catch
        {
            // Ignore non-permission cleanup errors for stale temporary files.
        }
    }
}
