using System.Text;
using System.Text.Json;

namespace FfrExport.Gui.Core;

internal sealed record CliExecutableLookup(
    bool Found,
    string ExpectedPath,
    string FileName,
    string? ErrorMessage);

internal enum OutputDirectoryStatus
{
    InvalidPath,
    OverlapsGameDirectory,
    TargetIsFile,
    NotExists,
    ExistsEmpty,
    ExistsPreviousBuild,
    ExistsForeignNonEmpty,
}

internal sealed record OutputDirectoryInspection(
    OutputDirectoryStatus Status,
    string NormalizedPath,
    int EntryCount,
    bool IsProtectedDirectory,
    string? ErrorMessage);

internal sealed record OutputRootResolution(
    string Path,
    bool UsedFallback,
    string? WarningMessage);

internal sealed record OutputDirectoryBuildResult(
    string Path,
    bool UsedFallback,
    string? WarningMessage);

/// <summary>
/// Pure path calculations, CLI executable lookup, and output directory safety checks for the GUI.
/// Uses the unified AgpPaths writable root resolution without ever touching %TEMP%.
/// </summary>
internal static class GuiPaths
{
    internal const string BuildMetadataFileName = "ffr.sqlite.build.json";
    internal const string CliExecutableWindows = "ffr-export.exe";
    internal const string CliExecutableUnix = "ffr-export";

    private static readonly UTF8Encoding Utf8WithoutBom = new(false);

    /// <summary>
    /// Resolves the default database directory (&lt;agpRoot&gt;/final-fantasy-resonance-export/db).
    /// </summary>
    internal static string ResolveDefaultOutputRoot(
        string? agpHomeOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(agpHomeOverride)
            && AgpPaths.TryNormalizePath(agpHomeOverride, out var normalizedAgp))
        {
            return AgpPaths.GetDbDirectoryForAgpRoot(normalizedAgp);
        }

        return AgpPaths.GetDbDirectory(
            agpHomeEnvOverride: agpHomeOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);
    }

    /// <summary>
    /// Resolves the default database directory safely through the AgpPaths writable candidate chain
    /// (AGP_HOME -> ~/.agp -> Windows LocalLow\.agp -> Windows LocalLow\agp-location.txt),
    /// never falling back to %TEMP%.
    /// </summary>
    internal static OutputRootResolution ResolveDefaultOutputRootSafe(
        string? agpHomeOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        Func<string, AgpWriteProbeResult>? writeProbeOverride = null,
        ProcessIntegrityInfo? integrityOverride = null,
        IntegrityLabelOriginReport? labelOriginOverride = null)
    {
        var resolution = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: agpHomeOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            writeProbeOverride: writeProbeOverride,
            integrityOverride: integrityOverride,
            labelOriginOverride: labelOriginOverride);

        if (resolution.Success && !string.IsNullOrWhiteSpace(resolution.AgpRoot))
        {
            var dbDir = AgpPaths.GetDbDirectoryForAgpRoot(resolution.AgpRoot);
            var warning = resolution.UsedFallback ? AgpPaths.FormatGuiBannerMessage(resolution) : null;
            return new OutputRootResolution(dbDir, resolution.UsedFallback, warning);
        }

        return new OutputRootResolution(
            AgpPaths.DbSubfolderName,
            UsedFallback: true,
            WarningMessage: resolution.ErrorMessage
                ?? L.Get("GuiCore_DefaultOutputAllUnwritable"));
    }

    internal static bool IsDefaultDbDirectory(
        string? candidatePath,
        string activeAgpRoot,
        bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(activeAgpRoot))
        {
            return false;
        }

        if (!TryNormalizeDirectoryPath(candidatePath, out var normalizedCandidate, out _))
        {
            return false;
        }

        var defaultDbDir = AgpPaths.GetDbDirectoryForAgpRoot(activeAgpRoot);
        var comparison = (isWindowsOverride ?? OperatingSystem.IsWindows())
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(normalizedCandidate, defaultDbDir, comparison);
    }

    internal static bool TryNormalizeDirectoryPath(
        string? rawPath,
        out string normalizedPath,
        out string? errorMessage)
    {
        normalizedPath = string.Empty;
        errorMessage = null;

        var cleaned = CleanPathInput(rawPath);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            errorMessage = L.Get("GuiCore_PathEmpty");
            return false;
        }

        if (cleaned.IndexOf('\0') >= 0)
        {
            errorMessage = L.Get("GuiCore_PathContainsNull");
            return false;
        }

        try
        {
            var full = PathSupport.TrimTrailingSeparators(Path.GetFullPath(cleaned));
            if (string.IsNullOrWhiteSpace(full))
            {
                errorMessage = L.Get("Common_InvalidPath");
                return false;
            }

            normalizedPath = full;
            return true;
        }
        catch (Exception exception)
        {
            errorMessage = exception.Message;
            return false;
        }
    }

    /// <summary>
    /// Computes the default output directory: uses the custom directory override when valid,
    /// otherwise defaults directly to &lt;agpRoot&gt;/final-fantasy-resonance-export/db.
    /// </summary>
    internal static string BuildDefaultOutputDirectory(
        string? outputDirectoryOverride = null,
        string? agpHomeOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(outputDirectoryOverride)
            && TryNormalizeDirectoryPath(outputDirectoryOverride, out var normalizedOverride, out _))
        {
            return normalizedOverride;
        }

        return ResolveDefaultOutputRoot(agpHomeOverride: agpHomeOverride);
    }

    /// <summary>
    /// Computes the default output directory safely and returns any fallback warning caused by a
    /// malformed saved path or inaccessible primary data root.
    /// </summary>
    internal static OutputDirectoryBuildResult BuildDefaultOutputDirectorySafe(
        string? outputDirectoryOverride = null,
        string? agpHomeOverride = null,
        Func<string, AgpWriteProbeResult>? writeProbeOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        ProcessIntegrityInfo? integrityOverride = null,
        IntegrityLabelOriginReport? labelOriginOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(outputDirectoryOverride))
        {
            if (TryNormalizeDirectoryPath(outputDirectoryOverride, out var normalizedOverride, out var overrideError))
            {
                return new OutputDirectoryBuildResult(normalizedOverride, UsedFallback: false, WarningMessage: null);
            }

            var fallback = ResolveDefaultOutputRootSafe(
                agpHomeOverride: agpHomeOverride,
                isWindowsOverride: isWindowsOverride,
                userProfileOverride: userProfileOverride,
                localAppDataLowOverride: localAppDataLowOverride,
                writeProbeOverride: writeProbeOverride,
                integrityOverride: integrityOverride,
                labelOriginOverride: labelOriginOverride);
            var warning = L.Format("GuiCore_SavedOutputInvalidFallback", outputDirectoryOverride, overrideError, fallback.Path);
            return new OutputDirectoryBuildResult(fallback.Path, UsedFallback: true, WarningMessage: warning);
        }

        var resolved = ResolveDefaultOutputRootSafe(
            agpHomeOverride: agpHomeOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            writeProbeOverride: writeProbeOverride,
            integrityOverride: integrityOverride,
            labelOriginOverride: labelOriginOverride);
        return new OutputDirectoryBuildResult(resolved.Path, resolved.UsedFallback, resolved.WarningMessage);
    }

    /// <summary>
    /// Normalizes a chosen output directory for persistence in settings.json; returns null when the
    /// path equals the default db/ directory so settings follow the active AGP root automatically.
    /// </summary>
    internal static string? NormalizeOutputDirectoryForSettings(
        string? outputDirectory,
        string activeAgpRoot,
        bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory)
            || !TryNormalizeDirectoryPath(outputDirectory, out var normalized, out _))
        {
            return null;
        }

        return IsDefaultDbDirectory(normalized, activeAgpRoot, isWindowsOverride)
            ? null
            : normalized;
    }

    /// <summary>
    /// Locates the sibling ffr-export CLI executable next to the GUI executable.
    /// </summary>
    internal static CliExecutableLookup ResolveCliExecutable(
        string? executableDirectoryOverride = null,
        bool? isWindowsOverride = null)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var fileName = isWindows ? CliExecutableWindows : CliExecutableUnix;
        var baseDir = string.IsNullOrWhiteSpace(executableDirectoryOverride)
            ? AppContext.BaseDirectory
            : executableDirectoryOverride.Trim();

        string normalizedBaseDir;
        try
        {
            normalizedBaseDir = PathSupport.TrimTrailingSeparators(Path.GetFullPath(baseDir));
        }
        catch (Exception exception)
        {
            return new CliExecutableLookup(
                false,
                baseDir,
                fileName,
                L.Format("GuiCore_CliLookupInvalidBaseDir", fileName, baseDir, exception.Message));
        }

        var expectedPath = Path.Combine(normalizedBaseDir, fileName);

        try
        {
            if (File.Exists(PathSupport.ToIoPath(expectedPath)))
            {
                return new CliExecutableLookup(true, expectedPath, fileName, null);
            }
        }
        catch (Exception exception)
        {
            return new CliExecutableLookup(
                false,
                expectedPath,
                fileName,
                L.Format("GuiCore_CliLookupCheckFailed", fileName, expectedPath, exception.Message));
        }

        var dbFileName = isWindows ? "ffr-db.exe" : "ffr-db";
        var errorMessage = L.Format("GuiCore_CliNotFound", fileName, expectedPath, dbFileName);
        return new CliExecutableLookup(false, expectedPath, fileName, errorMessage);
    }

    /// <summary>
    /// Inspects a candidate output directory before starting an export so the GUI can prompt before
    /// overwriting an existing directory that was or was not created by this tool.
    /// </summary>
    internal static OutputDirectoryInspection InspectOutputDirectory(
        string? rawOutputDirectory,
        string? gameDirectory,
        IReadOnlyCollection<string>? additionalProtectedDirectories = null)
    {
        var cleaned = CleanPathInput(rawOutputDirectory);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return new OutputDirectoryInspection(
                OutputDirectoryStatus.InvalidPath,
                string.Empty,
                0,
                false,
                L.Get("GuiCore_OutputEmpty"));
        }

        string fullOutputPath;
        try
        {
            fullOutputPath = PathSupport.TrimTrailingSeparators(Path.GetFullPath(cleaned));
        }
        catch (Exception exception)
        {
            return new OutputDirectoryInspection(
                OutputDirectoryStatus.InvalidPath,
                cleaned,
                0,
                false,
                L.Format("GuiCore_OutputInvalidPath", cleaned, exception.Message));
        }

        if (!string.IsNullOrWhiteSpace(gameDirectory))
        {
            try
            {
                var fullGamePath = PathSupport.TrimTrailingSeparators(Path.GetFullPath(gameDirectory));
                if (PathSupport.IsSameOrDescendantPath(fullGamePath, fullOutputPath)
                    || PathSupport.IsSameOrDescendantPath(fullOutputPath, fullGamePath))
                {
                    return new OutputDirectoryInspection(
                        OutputDirectoryStatus.OverlapsGameDirectory,
                        fullOutputPath,
                        0,
                        true,
                        L.Format("GuiCore_OutputOverlapsGame", fullOutputPath));
                }
            }
            catch
            {
                // Ignore invalid gameDirectory here; game validation reports it separately.
            }
        }

        var ioPath = PathSupport.ToIoPath(fullOutputPath);
        if (File.Exists(ioPath))
        {
            return new OutputDirectoryInspection(
                OutputDirectoryStatus.TargetIsFile,
                fullOutputPath,
                0,
                false,
                L.Format("GuiCore_OutputIsFile", fullOutputPath));
        }

        if (!Directory.Exists(ioPath))
        {
            return new OutputDirectoryInspection(
                OutputDirectoryStatus.NotExists,
                fullOutputPath,
                0,
                false,
                null);
        }

        int entryCount;
        try
        {
            entryCount = Directory.EnumerateFileSystemEntries(ioPath).Count();
        }
        catch (Exception exception)
        {
            return new OutputDirectoryInspection(
                OutputDirectoryStatus.InvalidPath,
                fullOutputPath,
                0,
                false,
                L.Format("GuiCore_OutputReadFailed", fullOutputPath, exception.Message));
        }

        if (entryCount == 0)
        {
            return new OutputDirectoryInspection(
                OutputDirectoryStatus.ExistsEmpty,
                fullOutputPath,
                0,
                false,
                null);
        }

        if (IsOwnBuildDbOutputDirectory(ioPath))
        {
            return new OutputDirectoryInspection(
                OutputDirectoryStatus.ExistsPreviousBuild,
                fullOutputPath,
                entryCount,
                false,
                null);
        }

        var isProtected = IsProtectedDirectory(fullOutputPath, additionalProtectedDirectories);
        return new OutputDirectoryInspection(
            OutputDirectoryStatus.ExistsForeignNonEmpty,
            fullOutputPath,
            entryCount,
            isProtected,
            isProtected
                ? L.Format("GuiCore_OutputProtectedRefused", fullOutputPath)
                : null);
    }

    /// <summary>
    /// Removes all files and subdirectories inside a user-confirmed non-protected directory.
    /// </summary>
    internal static void ClearDirectoryContents(
        string directoryPath,
        IReadOnlyCollection<string>? additionalProtectedDirectories = null)
    {
        var fullPath = PathSupport.TrimTrailingSeparators(Path.GetFullPath(directoryPath));
        if (IsProtectedDirectory(fullPath, additionalProtectedDirectories))
        {
            throw new InvalidOperationException(L.Format("GuiCore_RefuseClearProtected", fullPath));
        }

        var ioPath = PathSupport.ToIoPath(fullPath);
        if (!Directory.Exists(ioPath))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(ioPath))
        {
            File.Delete(file);
        }

        foreach (var subdir in Directory.EnumerateDirectories(ioPath))
        {
            Directory.Delete(subdir, recursive: true);
        }
    }

    internal static bool IsOwnBuildDbOutputDirectory(string ioOutputDirectory)
    {
        var metadataPath = Path.Combine(ioOutputDirectory, BuildMetadataFileName);
        if (!File.Exists(metadataPath))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metadataPath, Utf8WithoutBom));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!doc.RootElement.TryGetProperty("command", out var commandProp)
                || commandProp.ValueKind != JsonValueKind.String
                || !string.Equals(commandProp.GetString(), "build-db", StringComparison.Ordinal))
            {
                return false;
            }

            return doc.RootElement.TryGetProperty("cue4ParseVersion", out _);
        }
        catch (JsonException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    internal static bool IsProtectedDirectory(
        string fullDirectoryPath,
        IReadOnlyCollection<string>? additionalProtectedDirectories = null)
    {
        var normalized = PathSupport.TrimTrailingSeparators(Path.GetFullPath(fullDirectoryPath));
        var pathRoot = Path.GetPathRoot(normalized);
        if (!string.IsNullOrEmpty(pathRoot))
        {
            var normalizedRoot = PathSupport.TrimTrailingSeparators(pathRoot);
            if (PathsEqual(normalized, normalizedRoot))
            {
                return true;
            }
        }

        var specialFolders = new[]
        {
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.Windows,
        };

        foreach (var folder in specialFolders)
        {
            var folderPath = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(folderPath) && PathsEqual(normalized, folderPath))
            {
                return true;
            }
        }

        if (additionalProtectedDirectories is not null)
        {
            foreach (var extra in additionalProtectedDirectories)
            {
                if (!string.IsNullOrWhiteSpace(extra) && PathsEqual(normalized, extra))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static string CleanPathInput(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return string.Empty;
        }

        var cleaned = rawInput.Trim();
        while (cleaned.Length >= 2
            && ((cleaned[0] == '"' && cleaned[^1] == '"')
                || (cleaned[0] == '\'' && cleaned[^1] == '\'')))
        {
            cleaned = cleaned[1..^1].Trim();
        }

        return cleaned;
    }

    internal static string? SanitizePathSegment(string? value)
    {
        return AgpPaths.SanitizePathSegment(value);
    }

    private static bool PathsEqual(string left, string right)
    {
        var a = PathSupport.TrimTrailingSeparators(Path.GetFullPath(left));
        var b = PathSupport.TrimTrailingSeparators(Path.GetFullPath(right));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(a, b, comparison);
    }
}
