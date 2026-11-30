using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace FfrExport;

internal enum IntegrityLabelOriginKind
{
    NotApplicable = 0,
    AncestorDirectory = 1,
    ExecutableDirect = 2,
    ExecutableNotLow = 3,
    ReadFailed = 4,
    OriginNotFound = 5,
    Unavailable = 6,
}

internal readonly record struct ParsedMandatoryLabelAce(
    ProcessIntegrityLevel Level,
    uint RawRid,
    byte AceFlags,
    uint PolicyMask)
{
    internal bool IsInherited => (AceFlags & IntegrityLabelSupport.InheritedAceFlag) != 0;

    internal bool IsInheritOnly => (AceFlags & IntegrityLabelSupport.InheritOnlyAceFlag) != 0;

    internal bool PropagatesToChildren =>
        (AceFlags & (IntegrityLabelSupport.ObjectInheritAceFlag | IntegrityLabelSupport.ContainerInheritAceFlag)) != 0;

    internal bool IsLowOrUntrusted => Level is ProcessIntegrityLevel.Low or ProcessIntegrityLevel.Untrusted;
}

internal sealed record PathMandatoryLabel(
    string Path,
    bool IsDirectory,
    bool ReadSucceeded,
    bool HasLabel,
    ProcessIntegrityLevel Level,
    uint? RawRid,
    bool IsInherited,
    byte RawAceFlags = 0,
    uint RawPolicyMask = 0,
    int? Win32ErrorCode = null,
    string? ReadError = null)
{
    internal bool IsLowOrUntrusted =>
        ReadSucceeded
        && HasLabel
        && Level is ProcessIntegrityLevel.Low or ProcessIntegrityLevel.Untrusted;

    internal string FormatDisplayLevel()
    {
        if (!ReadSucceeded)
        {
            return L.Get("Integrity_Unknown");
        }

        return ProcessIntegritySupport.FromLevel(Level, RawRid).DisplayText;
    }

    internal string FormatTechnicalSummary()
    {
        if (!ReadSucceeded)
        {
            if (Win32ErrorCode.HasValue && !string.IsNullOrWhiteSpace(ReadError))
            {
                return string.Create(CultureInfo.InvariantCulture, $"Error (Win32={Win32ErrorCode.Value}: {ReadError})");
            }

            return !string.IsNullOrWhiteSpace(ReadError)
                ? $"Error ({ReadError})"
                : "Error";
        }

        if (!HasLabel)
        {
            return "Medium (default, no explicit label)";
        }

        var levelText = ProcessIntegritySupport.FromLevel(Level, RawRid).FormatForLog();
        var inheritanceText = IsInherited ? "inherited" : "explicit";
        return $"{levelText} [{inheritanceText}]";
    }
}

internal sealed record LowIntegrityRepairPlan(
    string? TargetDirectory,
    bool IsTargetSafe,
    string? UnsafeTargetReason,
    string? PowerShellCommand,
    IReadOnlyList<string> IcaclsArguments)
{
    internal bool CanOfferRepair =>
        IsTargetSafe
        && !string.IsNullOrWhiteSpace(TargetDirectory)
        && !string.IsNullOrWhiteSpace(PowerShellCommand)
        && IcaclsArguments.Count > 0;
}

internal sealed record IntegrityLabelOriginReport(
    IntegrityLabelOriginKind Kind,
    string? ExecutablePath,
    PathMandatoryLabel? ExecutableLabel,
    string? OriginPath,
    PathMandatoryLabel? OriginLabel,
    string? FailedPath,
    int? Win32ErrorCode,
    string? ErrorReason,
    bool IsOriginUnderLocalAppDataLow,
    IReadOnlyList<PathMandatoryLabel> InspectedChain,
    LowIntegrityRepairPlan RepairPlan);

/// <summary>
/// Inspects Windows NTFS Mandatory Integrity Labels (SACL SYSTEM_MANDATORY_LABEL_ACE) via
/// GetNamedSecurityInfoW + LABEL_SECURITY_INFORMATION, traces inherited Low/Untrusted labels
/// back to the first non-inherited ancestor directory, and builds safe icacls repair commands
/// strictly scoped to the program's own directory.
/// </summary>
internal static class IntegrityLabelSupport
{
    internal const string RecommendedMoveTargetDisplay = @"%USERPROFILE%\.agp\final-fantasy-resonance-export\bin\";
    internal const string IcaclsSetIntegritySwitch = "/setintegritylevel";
    internal const string IcaclsMediumRecursiveLevel = "(OI)(CI)M";

    internal const byte ObjectInheritAceFlag = 0x01;
    internal const byte ContainerInheritAceFlag = 0x02;
    internal const byte InheritOnlyAceFlag = 0x08;
    internal const byte InheritedAceFlag = 0x10;

    private const int SeFileObject = 1;
    private const uint LabelSecurityInformation = 0x00000010;
    private const int AclSizeInformationClass = 2;
    private const byte SystemMandatoryLabelAceType = 0x11;
    private const byte SecurityMandatoryLabelAuthorityByte5 = 16;
    private const int MinimumMandatoryLabelAceSize = 16;
    private const int MaxAncestorWalkDepth = 256;

    [StructLayout(LayoutKind.Sequential)]
    private struct AclSizeInformation
    {
        public uint AceCount;
        public uint AclBytesInUse;
        public uint AclBytesFree;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AceHeader
    {
        public byte AceType;
        public byte AceFlags;
        public ushort AceSize;
    }

    /// <summary>
    /// Resolves the current executable file path (preferred) or falls back to AppContext.BaseDirectory
    /// when a concrete executable file path is unavailable.
    /// </summary>
    internal static string? ResolveCurrentExecutablePath(out bool isDirectory)
    {
        isDirectory = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            {
                return Environment.ProcessPath.Trim();
            }
        }
        catch
        {
            // Fall through to Process / BaseDirectory.
        }

        try
        {
            using var current = Process.GetCurrentProcess();
            if (!string.IsNullOrWhiteSpace(current.MainModule?.FileName))
            {
                return current.MainModule.FileName.Trim();
            }
        }
        catch
        {
            // Fall through to BaseDirectory.
        }

        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
        {
            isDirectory = true;
            return AppContext.BaseDirectory.Trim();
        }

        return null;
    }

    /// <summary>
    /// Inspects the target executable (or specified file) and, when it carries an inherited
    /// Low/Untrusted mandatory integrity label, walks parent directories up to the first
    /// non-inherited Low/Untrusted directory or read failure. Never guesses on read failure.
    /// </summary>
    internal static IntegrityLabelOriginReport InspectExecutableOrigin(
        string? executablePath = null,
        bool? executablePathIsDirectoryOverride = null,
        bool? isWindowsOverride = null,
        Func<string, bool, PathMandatoryLabel>? labelReaderOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        string? localAppDataOverride = null,
        string? appDataOverride = null)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        bool targetIsDirectory;
        string? effectivePath;
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            effectivePath = executablePath.Trim();
            if (executablePathIsDirectoryOverride.HasValue)
            {
                targetIsDirectory = executablePathIsDirectoryOverride.Value;
            }
            else
            {
                try
                {
                    targetIsDirectory = Directory.Exists(PathSupport.ToIoPath(effectivePath));
                }
                catch
                {
                    targetIsDirectory = false;
                }
            }
        }
        else
        {
            effectivePath = ResolveCurrentExecutablePath(out targetIsDirectory);
        }

        var repairPlan = BuildRepairPlan(
            effectivePath,
            executablePathIsDirectory: targetIsDirectory,
            isWindowsOverride: isWindows,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            localAppDataOverride: localAppDataOverride,
            appDataOverride: appDataOverride);

        if (string.IsNullOrWhiteSpace(effectivePath))
        {
            return new IntegrityLabelOriginReport(
                Kind: IntegrityLabelOriginKind.Unavailable,
                ExecutablePath: null,
                ExecutableLabel: null,
                OriginPath: null,
                OriginLabel: null,
                FailedPath: null,
                Win32ErrorCode: null,
                ErrorReason: L.Get("LowIl_ExePathUnavailable"),
                IsOriginUnderLocalAppDataLow: false,
                InspectedChain: [],
                RepairPlan: repairPlan);
        }

        if (labelReaderOverride is null && !isWindows)
        {
            return new IntegrityLabelOriginReport(
                Kind: IntegrityLabelOriginKind.NotApplicable,
                ExecutablePath: effectivePath,
                ExecutableLabel: null,
                OriginPath: null,
                OriginLabel: null,
                FailedPath: null,
                Win32ErrorCode: null,
                ErrorReason: L.Get("LowIl_WindowsOnly"),
                IsOriginUnderLocalAppDataLow: false,
                InspectedChain: [],
                RepairPlan: repairPlan);
        }

        var reader = labelReaderOverride ?? ReadWindowsMandatoryLabel;
        var paths = BuildAncestorInspectionPaths(effectivePath, isWindowsOverride: isWindows);
        if (paths.Count == 0)
        {
            return new IntegrityLabelOriginReport(
                Kind: IntegrityLabelOriginKind.Unavailable,
                ExecutablePath: effectivePath,
                ExecutableLabel: null,
                OriginPath: null,
                OriginLabel: null,
                FailedPath: effectivePath,
                Win32ErrorCode: null,
                ErrorReason: L.Get("Common_InvalidPath"),
                IsOriginUnderLocalAppDataLow: false,
                InspectedChain: [],
                RepairPlan: repairPlan);
        }

        var inspected = new List<PathMandatoryLabel>();
        var firstLabel = ReadLabelSafely(reader, paths[0], isDirectory: targetIsDirectory);
        inspected.Add(firstLabel);

        // Only walk parent directories when the executable itself carries an inherited Low/Untrusted label.
        if (firstLabel.ReadSucceeded && firstLabel.IsLowOrUntrusted && firstLabel.IsInherited)
        {
            for (var i = 1; i < paths.Count; i++)
            {
                var ancestorLabel = ReadLabelSafely(reader, paths[i], isDirectory: true);
                inspected.Add(ancestorLabel);
                if (!ancestorLabel.ReadSucceeded)
                {
                    break;
                }

                if (ancestorLabel.IsLowOrUntrusted && !ancestorLabel.IsInherited)
                {
                    break;
                }
            }
        }

        return AnalyzeLabelChain(
            executablePath: paths[0],
            chain: inspected,
            executablePathIsDirectory: targetIsDirectory,
            isWindowsOverride: isWindows,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            localAppDataOverride: localAppDataOverride,
            appDataOverride: appDataOverride);
    }

    /// <summary>
    /// Pure cross-platform analyzer that determines the mandatory integrity label origin from an ordered
    /// inspection chain [executable, parentDir1, parentDir2, ..., root].
    /// </summary>
    internal static IntegrityLabelOriginReport AnalyzeLabelChain(
        string? executablePath,
        IReadOnlyList<PathMandatoryLabel> chain,
        bool executablePathIsDirectory = false,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        string? localAppDataOverride = null,
        string? appDataOverride = null)
    {
        ArgumentNullException.ThrowIfNull(chain);

        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var effectiveExePath = !string.IsNullOrWhiteSpace(executablePath)
            ? executablePath
            : (chain.Count > 0 ? chain[0].Path : null);
        var repairPlan = BuildRepairPlan(
            effectiveExePath,
            executablePathIsDirectory: executablePathIsDirectory,
            isWindowsOverride: isWindows,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            localAppDataOverride: localAppDataOverride,
            appDataOverride: appDataOverride);

        if (chain.Count == 0)
        {
            return new IntegrityLabelOriginReport(
                Kind: IntegrityLabelOriginKind.Unavailable,
                ExecutablePath: effectiveExePath,
                ExecutableLabel: null,
                OriginPath: null,
                OriginLabel: null,
                FailedPath: effectiveExePath,
                Win32ErrorCode: null,
                ErrorReason: L.Get("LowIl_ExePathUnavailable"),
                IsOriginUnderLocalAppDataLow: false,
                InspectedChain: [],
                RepairPlan: repairPlan);
        }

        var exe = chain[0];
        if (!exe.ReadSucceeded)
        {
            return new IntegrityLabelOriginReport(
                Kind: IntegrityLabelOriginKind.ReadFailed,
                ExecutablePath: exe.Path,
                ExecutableLabel: exe,
                OriginPath: null,
                OriginLabel: null,
                FailedPath: exe.Path,
                Win32ErrorCode: exe.Win32ErrorCode,
                ErrorReason: exe.ReadError ?? L.Get("Common_UnknownError"),
                IsOriginUnderLocalAppDataLow: false,
                InspectedChain: chain,
                RepairPlan: repairPlan);
        }

        if (!exe.IsLowOrUntrusted)
        {
            return new IntegrityLabelOriginReport(
                Kind: IntegrityLabelOriginKind.ExecutableNotLow,
                ExecutablePath: exe.Path,
                ExecutableLabel: exe,
                OriginPath: null,
                OriginLabel: null,
                FailedPath: null,
                Win32ErrorCode: null,
                ErrorReason: null,
                IsOriginUnderLocalAppDataLow: false,
                InspectedChain: chain,
                RepairPlan: repairPlan);
        }

        if (!exe.IsInherited)
        {
            var directUnderLocalLow = IsPathUnderLocalAppDataLow(
                exe.Path,
                localAppDataLowOverride: localAppDataLowOverride,
                userProfileOverride: userProfileOverride);
            return new IntegrityLabelOriginReport(
                Kind: IntegrityLabelOriginKind.ExecutableDirect,
                ExecutablePath: exe.Path,
                ExecutableLabel: exe,
                OriginPath: exe.Path,
                OriginLabel: exe,
                FailedPath: null,
                Win32ErrorCode: null,
                ErrorReason: null,
                IsOriginUnderLocalAppDataLow: directUnderLocalLow,
                InspectedChain: chain,
                RepairPlan: repairPlan);
        }

        for (var i = 1; i < chain.Count; i++)
        {
            var ancestor = chain[i];
            if (!ancestor.ReadSucceeded)
            {
                return new IntegrityLabelOriginReport(
                    Kind: IntegrityLabelOriginKind.ReadFailed,
                    ExecutablePath: exe.Path,
                    ExecutableLabel: exe,
                    OriginPath: null,
                    OriginLabel: null,
                    FailedPath: ancestor.Path,
                    Win32ErrorCode: ancestor.Win32ErrorCode,
                    ErrorReason: ancestor.ReadError ?? L.Get("Common_UnknownError"),
                    IsOriginUnderLocalAppDataLow: false,
                    InspectedChain: chain,
                    RepairPlan: repairPlan);
            }

            if (ancestor.IsLowOrUntrusted && !ancestor.IsInherited)
            {
                var underLocalLow = IsPathUnderLocalAppDataLow(
                    ancestor.Path,
                    localAppDataLowOverride: localAppDataLowOverride,
                    userProfileOverride: userProfileOverride);
                return new IntegrityLabelOriginReport(
                    Kind: IntegrityLabelOriginKind.AncestorDirectory,
                    ExecutablePath: exe.Path,
                    ExecutableLabel: exe,
                    OriginPath: ancestor.Path,
                    OriginLabel: ancestor,
                    FailedPath: null,
                    Win32ErrorCode: null,
                    ErrorReason: null,
                    IsOriginUnderLocalAppDataLow: underLocalLow,
                    InspectedChain: chain,
                    RepairPlan: repairPlan);
            }
        }

        return new IntegrityLabelOriginReport(
            Kind: IntegrityLabelOriginKind.OriginNotFound,
            ExecutablePath: exe.Path,
            ExecutableLabel: exe,
            OriginPath: null,
            OriginLabel: null,
            FailedPath: null,
            Win32ErrorCode: null,
            ErrorReason: null,
            IsOriginUnderLocalAppDataLow: false,
            InspectedChain: chain,
            RepairPlan: repairPlan);
    }

    /// <summary>
    /// Selects the most relevant SYSTEM_MANDATORY_LABEL_ACE from a SACL's parsed mandatory label ACE list.
    /// Pure helper for cross-platform unit testing.
    /// </summary>
    internal static ParsedMandatoryLabelAce? SelectBestMandatoryLabelAce(
        IReadOnlyList<ParsedMandatoryLabelAce> aces,
        bool isDirectory)
    {
        ArgumentNullException.ThrowIfNull(aces);
        if (aces.Count == 0)
        {
            return null;
        }

        if (!isDirectory)
        {
            ParsedMandatoryLabelAce? bestEffective = null;
            foreach (var ace in aces)
            {
                if (ace.IsInheritOnly)
                {
                    continue;
                }

                if (bestEffective is null || ace.Level < bestEffective.Value.Level)
                {
                    bestEffective = ace;
                }
            }

            return bestEffective;
        }

        // For directories, prioritize an explicit (non-inherited) Low/Untrusted label that propagates
        // to children (or applies to the directory itself), then effective non-inherit-only labels.
        ParsedMandatoryLabelAce? bestExplicitLow = null;
        foreach (var ace in aces)
        {
            if (ace.IsLowOrUntrusted && !ace.IsInherited && (ace.PropagatesToChildren || !ace.IsInheritOnly))
            {
                if (bestExplicitLow is null || ace.Level < bestExplicitLow.Value.Level)
                {
                    bestExplicitLow = ace;
                }
            }
        }

        if (bestExplicitLow.HasValue)
        {
            return bestExplicitLow.Value;
        }

        ParsedMandatoryLabelAce? bestEffectiveDir = null;
        foreach (var ace in aces)
        {
            if (ace.IsInheritOnly)
            {
                continue;
            }

            if (bestEffectiveDir is null || ace.Level < bestEffectiveDir.Value.Level)
            {
                bestEffectiveDir = ace;
            }
        }

        if (bestEffectiveDir.HasValue)
        {
            return bestEffectiveDir.Value;
        }

        return aces[0];
    }

    /// <summary>
    /// Builds the ordered chain [targetPath, parent1, parent2, ..., root] for both Windows and Unix paths,
    /// working identically regardless of the host OS running unit tests.
    /// </summary>
    internal static IReadOnlyList<string> BuildAncestorInspectionPaths(
        string targetPath,
        bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return [];
        }

        var isWindows = isWindowsOverride ?? IsWindowsStylePath(targetPath) || OperatingSystem.IsWindows();
        var normalized = NormalizePathForPlatform(targetPath, isWindows);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return [];
        }

        var results = new List<string> { normalized };
        var current = normalized;
        for (var depth = 0; depth < MaxAncestorWalkDepth; depth++)
        {
            var parent = GetParentDirectoryForPlatform(current, isWindows);
            if (string.IsNullOrWhiteSpace(parent)
                || string.Equals(parent, current, isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                break;
            }

            results.Add(parent);
            current = parent;
        }

        return results;
    }

    /// <summary>
    /// Resolves the program's own directory to repair: the directory containing the executable
    /// (i.e. bin/ when laid out in bin/, or the exe's own folder otherwise). Never climbs above it.
    /// </summary>
    internal static string? ResolveProgramRepairDirectory(
        string? executablePath,
        bool executablePathIsDirectory = false,
        bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        var isWindows = isWindowsOverride ?? IsWindowsStylePath(executablePath) || OperatingSystem.IsWindows();
        var normalized = NormalizePathForPlatform(executablePath, isWindows);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (executablePathIsDirectory)
        {
            return normalized;
        }

        return GetParentDirectoryForPlatform(normalized, isWindows);
    }

    /// <summary>
    /// Builds a safety-checked repair plan scoped strictly to the program's own directory.
    /// </summary>
    internal static LowIntegrityRepairPlan BuildRepairPlan(
        string? executablePath,
        bool executablePathIsDirectory = false,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        string? localAppDataOverride = null,
        string? appDataOverride = null)
    {
        var isWindows = isWindowsOverride ?? (IsWindowsStylePath(executablePath) || OperatingSystem.IsWindows());
        var targetDir = ResolveProgramRepairDirectory(
            executablePath,
            executablePathIsDirectory: executablePathIsDirectory,
            isWindowsOverride: isWindows);
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return new LowIntegrityRepairPlan(
                TargetDirectory: null,
                IsTargetSafe: false,
                UnsafeTargetReason: L.Get("LowIl_ExePathUnavailable"),
                PowerShellCommand: null,
                IcaclsArguments: []);
        }

        if (IsProtectedRepairDirectory(
            targetDir,
            isWindowsOverride: isWindows,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            localAppDataOverride: localAppDataOverride,
            appDataOverride: appDataOverride))
        {
            return new LowIntegrityRepairPlan(
                TargetDirectory: targetDir,
                IsTargetSafe: false,
                UnsafeTargetReason: L.Format("LowIl_ProtectedTargetDirRefused", targetDir),
                PowerShellCommand: null,
                IcaclsArguments: []);
        }

        var psCommand = BuildPowerShellRepairCommand(targetDir);
        var icaclsArgs = BuildIcaclsRepairArguments(targetDir);
        return new LowIntegrityRepairPlan(
            TargetDirectory: targetDir,
            IsTargetSafe: true,
            UnsafeTargetReason: null,
            PowerShellCommand: psCommand,
            IcaclsArguments: icaclsArgs);
    }

    /// <summary>
    /// Formats the exact normal PowerShell command (no administrator required) that resets the program
    /// directory and its contents to Medium integrity level:
    /// icacls "&lt;programDir&gt;" /setintegritylevel "(OI)(CI)M" /T /C
    /// </summary>
    internal static string BuildPowerShellRepairCommand(string targetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);

        var isWindows = IsWindowsStylePath(targetDirectory) || OperatingSystem.IsWindows();
        var cleaned = TrimTrailingSeparatorsForCommand(NormalizePathForPlatform(targetDirectory, isWindows));
        var escaped = EscapeForPowerShellDoubleQuotedString(cleaned);
        return $"icacls \"{escaped}\" {IcaclsSetIntegritySwitch} \"{IcaclsMediumRecursiveLevel}\" /T /C";
    }

    /// <summary>
    /// Builds raw argument tokens for ProcessStartInfo.ArgumentList when invoking icacls.exe directly
    /// (without going through a shell).
    /// </summary>
    internal static IReadOnlyList<string> BuildIcaclsRepairArguments(string targetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);

        var isWindows = IsWindowsStylePath(targetDirectory) || OperatingSystem.IsWindows();
        var cleaned = TrimTrailingSeparatorsForCommand(NormalizePathForPlatform(targetDirectory, isWindows));
        return [cleaned, IcaclsSetIntegritySwitch, IcaclsMediumRecursiveLevel, "/T", "/C"];
    }

    /// <summary>
    /// Returns true when the given path is AppData\LocalLow itself or any subdirectory/file beneath it.
    /// </summary>
    internal static bool IsPathUnderLocalAppDataLow(
        string? path,
        string? localAppDataLowOverride = null,
        string? userProfileOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalizedCandidate = NormalizeWindowsComparisonPath(path);
        if (string.IsNullOrWhiteSpace(normalizedCandidate))
        {
            return false;
        }

        var userProfile = userProfileOverride is not null
            ? userProfileOverride
            : (OperatingSystem.IsWindows() ? AgpPaths.ResolveUserProfile(isWindows: true) : null);
        var localLow = localAppDataLowOverride is not null
            ? localAppDataLowOverride
            : (!string.IsNullOrWhiteSpace(userProfile) || OperatingSystem.IsWindows()
                ? AgpPaths.ResolveWindowsLocalAppDataLow(userProfile)
                : null);

        if (!string.IsNullOrWhiteSpace(localLow))
        {
            var normalizedLocalLow = NormalizeWindowsComparisonPath(localLow);
            if (!string.IsNullOrWhiteSpace(normalizedLocalLow)
                && IsSameOrDescendantNormalizedPath(normalizedLocalLow, normalizedCandidate, ignoreCase: true))
            {
                return true;
            }
        }

        // Fallback segment match for synthetic or redirected Windows paths containing \AppData\LocalLow.
        var segments = normalizedCandidate.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < segments.Length; i++)
        {
            if (string.Equals(segments[i], "AppData", StringComparison.OrdinalIgnoreCase)
                && string.Equals(segments[i + 1], "LocalLow", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Refuses recursive icacls /T on filesystem roots, Windows system directories, UserProfile,
    /// AppData, or AppData\LocalLow itself so integrity repair never damages OS or profile folders.
    /// Subfolders beneath LocalLow (e.g. LocalLow\final-fantasy-resonance-export\bin) remain allowed.
    /// </summary>
    internal static bool IsProtectedRepairDirectory(
        string? directoryPath,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        string? localAppDataOverride = null,
        string? appDataOverride = null)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return true;
        }

        var isWindows = isWindowsOverride ?? IsWindowsStylePath(directoryPath) || OperatingSystem.IsWindows();
        var normalized = NormalizePathForPlatform(directoryPath, isWindows);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return true;
        }

        // Reject filesystem roots (drive root, Unix root, UNC share root).
        if (IsRootPathForPlatform(normalized, isWindows))
        {
            return true;
        }

        var candidateComp = NormalizeWindowsComparisonPath(normalized);
        var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        bool MatchesAny(string? other)
        {
            if (string.IsNullOrWhiteSpace(other))
            {
                return false;
            }

            var otherComp = NormalizeWindowsComparisonPath(other);
            return !string.IsNullOrWhiteSpace(otherComp)
                && string.Equals(candidateComp, otherComp, comparison);
        }

        var userProfile = userProfileOverride is not null
            ? userProfileOverride
            : (isWindows && OperatingSystem.IsWindows() ? AgpPaths.ResolveUserProfile(isWindows: true) : null);
        if (MatchesAny(userProfile))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var profileComp = NormalizeWindowsComparisonPath(userProfile);
            if (MatchesAny($"{profileComp}/AppData")
                || MatchesAny($"{profileComp}/AppData/Local")
                || MatchesAny($"{profileComp}/AppData/LocalLow")
                || MatchesAny($"{profileComp}/AppData/Roaming"))
            {
                return true;
            }
        }

        var localLow = localAppDataLowOverride is not null
            ? localAppDataLowOverride
            : (isWindows && OperatingSystem.IsWindows() ? AgpPaths.ResolveWindowsLocalAppDataLow(userProfile) : null);
        if (MatchesAny(localLow))
        {
            return true;
        }

        var localAppData = localAppDataOverride is not null
            ? localAppDataOverride
            : (isWindows && OperatingSystem.IsWindows() ? AgpPaths.ResolveWindowsLocalAppData(userProfile) : null);
        if (MatchesAny(localAppData))
        {
            return true;
        }

        var appData = appDataOverride is not null
            ? appDataOverride
            : (isWindows && OperatingSystem.IsWindows() ? AgpPaths.SafeGetFolderPath(Environment.SpecialFolder.ApplicationData) : null);
        if (MatchesAny(appData))
        {
            return true;
        }

        if (isWindows)
        {
            // Protect well-known Windows roots and AppData\LocalLow itself even when env vars are overridden/absent.
            var segments = candidateComp.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2)
            {
                var last = segments[^1];
                var prev = segments[^2];
                if (string.Equals(prev, "AppData", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(last, "LocalLow", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(last, "Local", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(last, "Roaming", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            if (segments.Length == 2 && segments[0].Length == 2 && segments[0][1] == ':')
            {
                var topFolder = segments[1];
                if (string.Equals(topFolder, "Windows", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(topFolder, "Program Files", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(topFolder, "Program Files (x86)", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(topFolder, "Users", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(topFolder, "ProgramData", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (segments.Length == 3
                && segments[0].Length == 2
                && segments[0][1] == ':'
                && string.Equals(segments[1], "Windows", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(segments[2], "System32", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(segments[2], "SysWOW64", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (OperatingSystem.IsWindows())
            {
                Environment.SpecialFolder[] protectedFolders =
                [
                    Environment.SpecialFolder.Windows,
                    Environment.SpecialFolder.System,
                    Environment.SpecialFolder.ProgramFiles,
                    Environment.SpecialFolder.ProgramFilesX86,
                    Environment.SpecialFolder.CommonApplicationData,
                ];
                foreach (var folder in protectedFolders)
                {
                    if (MatchesAny(AgpPaths.SafeGetFolderPath(folder)))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    internal static string FormatCauseSentence(IntegrityLabelOriginReport? origin)
    {
        if (origin is null)
        {
            return L.Format("Agp_LowIlCauseUnknown", L.Get("Common_UnknownReason"));
        }

        return origin.Kind switch
        {
            IntegrityLabelOriginKind.AncestorDirectory when !string.IsNullOrWhiteSpace(origin.OriginPath) =>
                L.Format("Agp_LowIlCauseFromDir", origin.OriginPath),
            IntegrityLabelOriginKind.ExecutableDirect when !string.IsNullOrWhiteSpace(origin.OriginPath) =>
                L.Format("Agp_LowIlCauseDirectFile", origin.OriginPath),
            IntegrityLabelOriginKind.ExecutableNotLow =>
                L.Format(
                    "Agp_LowIlCauseProcessOnly",
                    origin.ExecutableLabel?.FormatDisplayLevel() ?? L.Get("Integrity_Medium")),
            IntegrityLabelOriginKind.ReadFailed =>
                L.Format(
                    "Agp_LowIlCauseReadFailed",
                    origin.FailedPath ?? origin.ExecutablePath ?? L.Get("Common_Unknown"),
                    origin.ErrorReason ?? L.Get("Common_UnknownError")),
            IntegrityLabelOriginKind.OriginNotFound =>
                L.Get("Agp_LowIlCauseOriginNotFound"),
            _ => L.Format(
                "Agp_LowIlCauseUnknown",
                origin.ErrorReason ?? L.Get("Common_UnknownReason")),
        };
    }

    /// <summary>
    /// Reads the Windows NTFS mandatory integrity label (SYSTEM_MANDATORY_LABEL_ACE in SACL)
    /// using GetNamedSecurityInfoW + LABEL_SECURITY_INFORMATION.
    /// </summary>
    internal static PathMandatoryLabel ReadWindowsMandatoryLabel(string path, bool isDirectory)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new PathMandatoryLabel(
                Path: path,
                IsDirectory: isDirectory,
                ReadSucceeded: false,
                HasLabel: false,
                Level: ProcessIntegrityLevel.Unknown,
                RawRid: null,
                IsInherited: false,
                ReadError: L.Get("LowIl_WindowsOnly"));
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return new PathMandatoryLabel(
                Path: string.Empty,
                IsDirectory: isDirectory,
                ReadSucceeded: false,
                HasLabel: false,
                Level: ProcessIntegrityLevel.Unknown,
                RawRid: null,
                IsInherited: false,
                ReadError: L.Get("Common_InvalidPath"));
        }

        var ioPath = PathSupport.ToIoPath(path);
        var pSecurityDescriptor = IntPtr.Zero;
        try
        {
            var win32Status = GetNamedSecurityInfoW(
                ioPath,
                SeFileObject,
                LabelSecurityInformation,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                out var pSacl,
                out pSecurityDescriptor);

            if (win32Status != 0)
            {
                var errCode = unchecked((int)win32Status);
                var win32Message = new Win32Exception(errCode).Message;
                return new PathMandatoryLabel(
                    Path: path,
                    IsDirectory: isDirectory,
                    ReadSucceeded: false,
                    HasLabel: false,
                    Level: ProcessIntegrityLevel.Unknown,
                    RawRid: null,
                    IsInherited: false,
                    Win32ErrorCode: errCode,
                    ReadError: string.Create(CultureInfo.InvariantCulture, $"GetNamedSecurityInfoW failed (Win32={errCode}: {win32Message})"));
            }

            if (pSacl == IntPtr.Zero)
            {
                // Absent SACL / mandatory label means Windows defaults the object to Medium integrity.
                return new PathMandatoryLabel(
                    Path: path,
                    IsDirectory: isDirectory,
                    ReadSucceeded: true,
                    HasLabel: false,
                    Level: ProcessIntegrityLevel.Medium,
                    RawRid: null,
                    IsInherited: false);
            }

            if (!GetAclInformation(
                pSacl,
                out var aclSizeInfo,
                (uint)Marshal.SizeOf<AclSizeInformation>(),
                AclSizeInformationClass))
            {
                var errCode = Marshal.GetLastWin32Error();
                var win32Message = new Win32Exception(errCode).Message;
                return new PathMandatoryLabel(
                    Path: path,
                    IsDirectory: isDirectory,
                    ReadSucceeded: false,
                    HasLabel: false,
                    Level: ProcessIntegrityLevel.Unknown,
                    RawRid: null,
                    IsInherited: false,
                    Win32ErrorCode: errCode,
                    ReadError: string.Create(CultureInfo.InvariantCulture, $"GetAclInformation failed (Win32={errCode}: {win32Message})"));
            }

            var parsedAces = new List<ParsedMandatoryLabelAce>();
            for (uint aceIndex = 0; aceIndex < aclSizeInfo.AceCount; aceIndex++)
            {
                if (!GetAce(pSacl, aceIndex, out var pAce) || pAce == IntPtr.Zero)
                {
                    var errCode = Marshal.GetLastWin32Error();
                    var win32Message = new Win32Exception(errCode).Message;
                    return new PathMandatoryLabel(
                        Path: path,
                        IsDirectory: isDirectory,
                        ReadSucceeded: false,
                        HasLabel: false,
                        Level: ProcessIntegrityLevel.Unknown,
                        RawRid: null,
                        IsInherited: false,
                        Win32ErrorCode: errCode,
                        ReadError: string.Create(CultureInfo.InvariantCulture, $"GetAce({aceIndex}) failed (Win32={errCode}: {win32Message})"));
                }

                var header = Marshal.PtrToStructure<AceHeader>(pAce);
                if (header.AceType != SystemMandatoryLabelAceType || header.AceSize < MinimumMandatoryLabelAceSize)
                {
                    continue;
                }

                var policyMask = unchecked((uint)Marshal.ReadInt32(pAce, 4));
                var sidPtr = IntPtr.Add(pAce, 8);
                if (!IsValidSid(sidPtr))
                {
                    continue;
                }

                var authorityPtr = GetSidIdentifierAuthority(sidPtr);
                if (authorityPtr == IntPtr.Zero || !IsMandatoryLabelAuthority(authorityPtr))
                {
                    continue;
                }

                var subAuthorityCountPtr = GetSidSubAuthorityCount(sidPtr);
                if (subAuthorityCountPtr == IntPtr.Zero)
                {
                    continue;
                }

                var subAuthorityCount = Marshal.ReadByte(subAuthorityCountPtr);
                if (subAuthorityCount == 0 || header.AceSize < 16 + (subAuthorityCount * 4))
                {
                    continue;
                }

                var ridPtr = GetSidSubAuthority(sidPtr, (uint)(subAuthorityCount - 1));
                if (ridPtr == IntPtr.Zero)
                {
                    continue;
                }

                var rid = unchecked((uint)Marshal.ReadInt32(ridPtr));
                var classified = ProcessIntegritySupport.ClassifyRid(rid);
                parsedAces.Add(new ParsedMandatoryLabelAce(
                    Level: classified.Level,
                    RawRid: rid,
                    AceFlags: header.AceFlags,
                    PolicyMask: policyMask));
            }

            var best = SelectBestMandatoryLabelAce(parsedAces, isDirectory);
            if (!best.HasValue)
            {
                return new PathMandatoryLabel(
                    Path: path,
                    IsDirectory: isDirectory,
                    ReadSucceeded: true,
                    HasLabel: false,
                    Level: ProcessIntegrityLevel.Medium,
                    RawRid: null,
                    IsInherited: false);
            }

            return new PathMandatoryLabel(
                Path: path,
                IsDirectory: isDirectory,
                ReadSucceeded: true,
                HasLabel: true,
                Level: best.Value.Level,
                RawRid: best.Value.RawRid,
                IsInherited: best.Value.IsInherited,
                RawAceFlags: best.Value.AceFlags,
                RawPolicyMask: best.Value.PolicyMask);
        }
        catch (Exception exception)
        {
            return new PathMandatoryLabel(
                Path: path,
                IsDirectory: isDirectory,
                ReadSucceeded: false,
                HasLabel: false,
                Level: ProcessIntegrityLevel.Unknown,
                RawRid: null,
                IsInherited: false,
                ReadError: $"{exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (pSecurityDescriptor != IntPtr.Zero)
            {
                _ = LocalFree(pSecurityDescriptor);
            }
        }
    }

    private static PathMandatoryLabel ReadLabelSafely(
        Func<string, bool, PathMandatoryLabel> reader,
        string path,
        bool isDirectory)
    {
        try
        {
            return reader(path, isDirectory);
        }
        catch (Exception exception)
        {
            return new PathMandatoryLabel(
                Path: path,
                IsDirectory: isDirectory,
                ReadSucceeded: false,
                HasLabel: false,
                Level: ProcessIntegrityLevel.Unknown,
                RawRid: null,
                IsInherited: false,
                ReadError: $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static bool IsMandatoryLabelAuthority(IntPtr authorityPtr)
    {
        return Marshal.ReadByte(authorityPtr, 0) == 0
            && Marshal.ReadByte(authorityPtr, 1) == 0
            && Marshal.ReadByte(authorityPtr, 2) == 0
            && Marshal.ReadByte(authorityPtr, 3) == 0
            && Marshal.ReadByte(authorityPtr, 4) == 0
            && Marshal.ReadByte(authorityPtr, 5) == SecurityMandatoryLabelAuthorityByte5;
    }

    private static string EscapeForPowerShellDoubleQuotedString(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        foreach (var ch in value)
        {
            if (ch is '`' or '$' or '"')
            {
                sb.Append('`');
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string TrimTrailingSeparatorsForCommand(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        // Preserve drive root or Unix root, otherwise strip all trailing separators
        // so icacls never sees \" at the end of a quoted argument.
        if (IsRootPathForPlatform(path, IsWindowsStylePath(path)))
        {
            return path;
        }

        return path.TrimEnd('\\', '/');
    }

    private static bool IsWindowsStylePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return true;
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        return trimmed.Contains('\\', StringComparison.Ordinal);
    }

    private static string NormalizePathForPlatform(string rawPath, bool isWindows)
    {
        var trimmed = rawPath.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.IndexOf('\0') >= 0)
        {
            return string.Empty;
        }

        // Resolve relative paths against the host OS filesystem when the path matches the current OS.
        if (OperatingSystem.IsWindows() == isWindows)
        {
            try
            {
                trimmed = Path.GetFullPath(trimmed);
            }
            catch
            {
                // Keep raw trimmed path if Path.GetFullPath rejects synthetic test characters.
            }
        }

        if (isWindows)
        {
            // Strip Win32 extended-length prefix if present so displayed paths and icacls targets stay clean.
            if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = @"\\" + trimmed[8..];
            }
            else if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                trimmed = trimmed[4..];
            }

            var backslashed = trimmed.Replace('/', '\\');
            if (backslashed.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var rest = CollapseRepeatedSeparators(backslashed[2..], '\\');
                backslashed = @"\\" + rest;
            }
            else
            {
                backslashed = CollapseRepeatedSeparators(backslashed, '\\');
            }

            if (backslashed.Length == 2 && char.IsAsciiLetter(backslashed[0]) && backslashed[1] == ':')
            {
                return backslashed + @"\";
            }

            if (IsRootPathForPlatform(backslashed, isWindows: true))
            {
                return backslashed.Length >= 3 && backslashed[1] == ':'
                    ? backslashed[..3]
                    : backslashed.TrimEnd('\\');
            }

            return backslashed.TrimEnd('\\');
        }

        var slashed = CollapseRepeatedSeparators(trimmed.Replace('\\', '/'), '/');
        if (slashed == "/")
        {
            return "/";
        }

        return slashed.TrimEnd('/');
    }

    private static string CollapseRepeatedSeparators(string input, char sep)
    {
        var sb = new StringBuilder(input.Length);
        var prevWasSep = false;
        foreach (var ch in input)
        {
            if (ch == sep)
            {
                if (!prevWasSep)
                {
                    sb.Append(ch);
                }

                prevWasSep = true;
            }
            else
            {
                sb.Append(ch);
                prevWasSep = false;
            }
        }

        return sb.ToString();
    }

    private static bool IsRootPathForPlatform(string normalizedPath, bool isWindows)
    {
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return true;
        }

        if (isWindows)
        {
            if (normalizedPath.Length == 3
                && char.IsAsciiLetter(normalizedPath[0])
                && normalizedPath[1] == ':'
                && normalizedPath[2] == '\\')
            {
                return true;
            }

            if (normalizedPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var uncParts = normalizedPath[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
                return uncParts.Length <= 2;
            }

            return false;
        }

        return normalizedPath == "/";
    }

    private static string? GetParentDirectoryForPlatform(string normalizedPath, bool isWindows)
    {
        if (string.IsNullOrEmpty(normalizedPath) || IsRootPathForPlatform(normalizedPath, isWindows))
        {
            return null;
        }

        var sep = isWindows ? '\\' : '/';
        var trimmed = normalizedPath.TrimEnd(sep);
        var lastSep = trimmed.LastIndexOf(sep);
        if (lastSep < 0)
        {
            return null;
        }

        if (isWindows)
        {
            if (lastSep == 2 && trimmed.Length >= 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            {
                return trimmed[..3];
            }

            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) && lastSep < 2)
            {
                return null;
            }

            return trimmed[..lastSep];
        }

        return lastSep == 0 ? "/" : trimmed[..lastSep];
    }

    private static string NormalizeWindowsComparisonPath(string rawPath)
    {
        var trimmed = rawPath.Trim();
        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "//" + trimmed[8..];
        }
        else if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            trimmed = trimmed[4..];
        }

        var slashed = trimmed.Replace('\\', '/');
        if (slashed.StartsWith("//", StringComparison.Ordinal))
        {
            slashed = "//" + CollapseRepeatedSeparators(slashed[2..], '/');
        }
        else
        {
            slashed = CollapseRepeatedSeparators(slashed, '/');
        }

        return slashed.Length > 1 ? slashed.TrimEnd('/') : slashed;
    }

    private static bool IsSameOrDescendantNormalizedPath(string parentSlash, string candidateSlash, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(parentSlash, candidateSlash, comparison))
        {
            return true;
        }

        var prefix = parentSlash.EndsWith('/') ? parentSlash : parentSlash + "/";
        return candidateSlash.StartsWith(prefix, comparison);
    }

    [DllImport("advapi32.dll", EntryPoint = "GetNamedSecurityInfoW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetNamedSecurityInfoW(
        [MarshalAs(UnmanagedType.LPWStr)] string pObjectName,
        int objectType,
        uint securityInfo,
        IntPtr ppsidOwner,
        IntPtr ppsidGroup,
        IntPtr ppDacl,
        out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAclInformation(
        IntPtr pAcl,
        out AclSizeInformation pAclInformation,
        uint nAclInformationLength,
        int dwAclInformationClass);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAce(
        IntPtr pAcl,
        uint dwAceIndex,
        out IntPtr pAce);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsValidSid(IntPtr pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr GetSidIdentifierAuthority(IntPtr pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
