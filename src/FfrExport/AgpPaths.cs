using System.Runtime.InteropServices;
using System.Text;

namespace FfrExport;

internal enum AgpRootSource
{
    AgpHomeEnv,
    DefaultDotAgp,
    LocalAppDataLow,
    SavedLocationFile,
    UserSelected,
}

internal sealed record AgpWriteProbeResult(
    bool IsWritable,
    string? ErrorMessage = null);

internal sealed record AgpCandidateFailure(
    AgpRootSource Source,
    string Label,
    string Path,
    string Reason);

internal sealed record AgpRootResolution(
    bool Success,
    string? AgpRoot,
    AgpRootSource Source,
    ProcessIntegrityInfo Integrity,
    bool UsedFallback,
    string? FallbackReason,
    string? PrimaryFailureReason,
    IReadOnlyList<AgpCandidateFailure> Failures,
    string? ErrorMessage,
    bool LocationFileSaved = false,
    string? LocationFileSaveError = null,
    bool? IsWindowsContext = null,
    IntegrityLabelOriginReport? LabelOrigin = null)
{
    internal string? ToolRoot => string.IsNullOrWhiteSpace(AgpRoot)
        ? null
        : AgpPaths.ResolveToolRootForAgpRoot(AgpRoot);
}

/// <summary>
/// Single source of truth for the unified ~/.agp/final-fantasy-resonance-export/ directory layout
/// shared by both the CLI (ffr-export) and WinForms GUI (ffr-export-gui).
/// Never touches %TEMP% / TMP; probes candidate roots in strict specification order using
/// temporary probe files inside &lt;root&gt;/final-fantasy-resonance-export/tmp/.
/// </summary>
internal static class AgpPaths
{
    internal const string AgpHomeEnvVar = "AGP_HOME";
    internal const string DotAgpFolderName = ".agp";
    internal const string SavedLocationFileName = "agp-location.txt";
    internal const string ToolFolderName = "final-fantasy-resonance-export";
    internal const string BinSubfolderName = "bin";
    internal const string DbSubfolderName = "db";
    internal const string PreviousSubfolderName = "previous";
    internal const string StagingPrefix = "staging-";
    internal const string ExportSubfolderName = "export";
    internal const string UsmapSubfolderName = "usmap";
    internal const string CacheSubfolderName = "cache";
    internal const string LogsSubfolderName = "logs";
    internal const string TempSubfolderName = "tmp";
    internal const string Ue4ssBackupSubfolderName = "ue4ss-backup";
    internal const string MigratedConflictsSubfolderName = "migrated-conflicts";
    internal const string SettingsFileName = "settings.json";
    internal const string DefaultDatabaseFileName = "ffr.sqlite";
    internal const string DefaultBuildMetadataFileName = "ffr.sqlite.build.json";
    internal const string DefaultDbManifestFileName = "ffr.sqlite.manifest.json";

    // Legacy layout names used exclusively as migration sources, never as active data roots.
    internal const string LegacyAgpFolderName = "agp";
    internal const string LegacyPortableAgpFolderName = "agp-data";
    internal const string LegacyToolFolderName = "ffr-export";
    internal const string LegacyDownloadsSubfolderName = "downloads";
    internal const string LegacyOutputSubfolderName = "output";

    private static readonly Guid FolderIdLocalAppDataLow = new("A520A1A4-1780-4FF6-BD18-167343C5AF16");

    internal static bool IsAgpHomeEnvironmentOverrideActive()
    {
        return !string.IsNullOrWhiteSpace(SafeGetEnvironmentVariable(AgpHomeEnvVar));
    }

    /// <summary>
    /// Resolves a writable AGP root directory in strict priority order (per packs.md section 1):
    /// 1. AGP_HOME environment variable (points to the root itself; fails immediately without falling back if unwritable);
    /// 2. Default root: %USERPROFILE%\.agp on Windows, $HOME/.agp on Linux/macOS;
    /// 3. Windows only: %USERPROFILE%\AppData\LocalLow\.agp when the default root is not writable (e.g. Low IL);
    /// 4. Windows only: saved custom root from %USERPROFILE%\AppData\LocalLow\agp-location.txt, read ONLY if steps 1-3 all failed.
    /// Every candidate is verified by creating &lt;root&gt;/final-fantasy-resonance-export/tmp/, writing a small probe file, and deleting it.
    /// </summary>
    internal static AgpRootResolution ResolveWritableAgpRoot(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        Func<string, AgpWriteProbeResult>? writeProbeOverride = null,
        ProcessIntegrityInfo? integrityOverride = null,
        IntegrityLabelOriginReport? labelOriginOverride = null)
    {
        var integrity = integrityOverride ?? ProcessIntegritySupport.DetectCurrent();
        var probe = writeProbeOverride ?? ProbeDirectoryWritable;
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var labelOrigin = labelOriginOverride;
        if (labelOrigin is null && integrity.IsLowOrUntrusted && isWindows && OperatingSystem.IsWindows())
        {
            labelOrigin = IntegrityLabelSupport.InspectExecutableOrigin(
                isWindowsOverride: true,
                userProfileOverride: userProfileOverride,
                localAppDataLowOverride: localAppDataLowOverride);
        }

        var failures = new List<AgpCandidateFailure>();

        // 1. Explicit AGP_HOME: must succeed or fail directly without falling back.
        var rawAgpHome = agpHomeEnvOverride is not null
            ? agpHomeEnvOverride
            : SafeGetEnvironmentVariable(AgpHomeEnvVar);
        if (!string.IsNullOrWhiteSpace(rawAgpHome))
        {
            if (!TryNormalizePath(rawAgpHome, out var normalizedEnvHome))
            {
                var err = L.Format("Agp_EnvInvalidPath", AgpHomeEnvVar, rawAgpHome);
                var invalidPath = L.Get("Common_InvalidPath");
                failures.Add(new AgpCandidateFailure(AgpRootSource.AgpHomeEnv, AgpHomeEnvVar, rawAgpHome, invalidPath));
                return new AgpRootResolution(
                    Success: false,
                    AgpRoot: null,
                    Source: AgpRootSource.AgpHomeEnv,
                    Integrity: integrity,
                    UsedFallback: false,
                    FallbackReason: null,
                    PrimaryFailureReason: invalidPath,
                    Failures: failures,
                    ErrorMessage: err,
                    IsWindowsContext: isWindows,
                    LabelOrigin: labelOrigin);
            }

            var envProbe = InvokeProbeSafely(probe, normalizedEnvHome);
            if (envProbe.IsWritable)
            {
                return new AgpRootResolution(
                    Success: true,
                    AgpRoot: normalizedEnvHome,
                    Source: AgpRootSource.AgpHomeEnv,
                    Integrity: integrity,
                    UsedFallback: false,
                    FallbackReason: null,
                    PrimaryFailureReason: null,
                    Failures: failures,
                    ErrorMessage: null,
                    IsWindowsContext: isWindows,
                    LabelOrigin: labelOrigin);
            }

            var reason = string.IsNullOrWhiteSpace(envProbe.ErrorMessage) ? L.Get("Common_NotWritable") : envProbe.ErrorMessage!;
            failures.Add(new AgpCandidateFailure(AgpRootSource.AgpHomeEnv, AgpHomeEnvVar, normalizedEnvHome, reason));
            var envErr = L.Format("Agp_EnvNotWritable", AgpHomeEnvVar, normalizedEnvHome, reason);
            return new AgpRootResolution(
                Success: false,
                AgpRoot: null,
                Source: AgpRootSource.AgpHomeEnv,
                Integrity: integrity,
                UsedFallback: false,
                FallbackReason: null,
                PrimaryFailureReason: reason,
                Failures: failures,
                ErrorMessage: envErr,
                IsWindowsContext: isWindows,
                LabelOrigin: labelOrigin);
        }

        var primaryLabel = GetPrimaryRootDisplayLabel(isWindows);
        var comparer = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        string? primaryFailureReason = null;

        var userProfile = userProfileOverride is not null
            ? userProfileOverride
            : ResolveUserProfile(isWindows);

        // 2. Default root: %USERPROFILE%\.agp (Windows) / $HOME/.agp (Linux/macOS).
        if (!string.IsNullOrWhiteSpace(userProfile)
            && TryNormalizePath(Path.Combine(userProfile.Trim(), DotAgpFolderName), out var defaultDotAgp))
        {
            seen.Add(defaultDotAgp);
            var primaryProbe = InvokeProbeSafely(probe, defaultDotAgp);
            if (primaryProbe.IsWritable)
            {
                return new AgpRootResolution(
                    Success: true,
                    AgpRoot: defaultDotAgp,
                    Source: AgpRootSource.DefaultDotAgp,
                    Integrity: integrity,
                    UsedFallback: false,
                    FallbackReason: null,
                    PrimaryFailureReason: null,
                    Failures: failures,
                    ErrorMessage: null,
                    IsWindowsContext: isWindows,
                    LabelOrigin: labelOrigin);
            }

            primaryFailureReason = string.IsNullOrWhiteSpace(primaryProbe.ErrorMessage)
                ? L.Get("Common_NotWritable")
                : primaryProbe.ErrorMessage!;
            failures.Add(new AgpCandidateFailure(AgpRootSource.DefaultDotAgp, primaryLabel, defaultDotAgp, primaryFailureReason));
        }
        else
        {
            primaryFailureReason = L.Get("Agp_CannotReadUserProfile");
            failures.Add(new AgpCandidateFailure(
                AgpRootSource.DefaultDotAgp,
                primaryLabel,
                L.Get("Common_NotSet"),
                primaryFailureReason));
        }

        // 3. Windows only: %USERPROFILE%\AppData\LocalLow\.agp (writable even under Low Integrity Level).
        if (isWindows)
        {
            var localLowDir = localAppDataLowOverride is not null
                ? localAppDataLowOverride
                : ResolveWindowsLocalAppDataLow(userProfile);

            if (!string.IsNullOrWhiteSpace(localLowDir)
                && TryNormalizePath(Path.Combine(localLowDir.Trim(), DotAgpFolderName), out var localLowDotAgp)
                && seen.Add(localLowDotAgp))
            {
                var localLowProbe = InvokeProbeSafely(probe, localLowDotAgp);
                if (localLowProbe.IsWritable)
                {
                    return new AgpRootResolution(
                        Success: true,
                        AgpRoot: localLowDotAgp,
                        Source: AgpRootSource.LocalAppDataLow,
                        Integrity: integrity,
                        UsedFallback: true,
                        FallbackReason: L.Format("Agp_PrimaryNotWritable", primaryLabel),
                        PrimaryFailureReason: primaryFailureReason,
                        Failures: failures,
                        ErrorMessage: null,
                        IsWindowsContext: isWindows,
                        LabelOrigin: labelOrigin);
                }

                var failReason = string.IsNullOrWhiteSpace(localLowProbe.ErrorMessage)
                    ? L.Get("Common_NotWritable")
                    : localLowProbe.ErrorMessage!;
                failures.Add(new AgpCandidateFailure(
                    AgpRootSource.LocalAppDataLow,
                    @"%USERPROFILE%\AppData\LocalLow\.agp",
                    localLowDotAgp,
                    failReason));
            }

            // 4. Only read %USERPROFILE%\AppData\LocalLow\agp-location.txt after steps 1-3 all failed.
            var savedLocation = TryReadLocationFile(
                localAppDataLowOverride: localLowDir,
                userProfileOverride: userProfile,
                isWindowsOverride: true);
            if (!string.IsNullOrWhiteSpace(savedLocation) && seen.Add(savedLocation))
            {
                var savedProbe = InvokeProbeSafely(probe, savedLocation);
                if (savedProbe.IsWritable)
                {
                    return new AgpRootResolution(
                        Success: true,
                        AgpRoot: savedLocation,
                        Source: AgpRootSource.SavedLocationFile,
                        Integrity: integrity,
                        UsedFallback: true,
                        FallbackReason: L.Format("Agp_PrimaryNotWritable", primaryLabel),
                        PrimaryFailureReason: primaryFailureReason,
                        Failures: failures,
                        ErrorMessage: null,
                        IsWindowsContext: isWindows,
                        LabelOrigin: labelOrigin);
                }

                var savedReason = string.IsNullOrWhiteSpace(savedProbe.ErrorMessage)
                    ? L.Get("Common_NotWritable")
                    : savedProbe.ErrorMessage!;
                failures.Add(new AgpCandidateFailure(
                    AgpRootSource.SavedLocationFile,
                    SavedLocationFileName,
                    savedLocation,
                    savedReason));
            }
        }

        var allFailedMessage = FormatAllCandidatesFailedCliMessage(failures, integrity, isWindows);
        return new AgpRootResolution(
            Success: false,
            AgpRoot: null,
            Source: AgpRootSource.DefaultDotAgp,
            Integrity: integrity,
            UsedFallback: true,
            FallbackReason: L.Format("Agp_PrimaryNotWritable", primaryLabel),
            PrimaryFailureReason: primaryFailureReason,
            Failures: failures,
            ErrorMessage: allFailedMessage,
            IsWindowsContext: isWindows,
            LabelOrigin: labelOrigin);
    }

    /// <summary>
    /// Enumerates candidate AGP roots in specification priority order strictly without creating directories or probing writes.
    /// Used for read-only lookups such as early language preference discovery.
    /// </summary>
    internal static IReadOnlyList<string> EnumerateCandidateAgpRootsReadOnly(
        string? agpHomeOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        var rawEnv = agpHomeOverride is not null
            ? agpHomeOverride
            : SafeGetEnvironmentVariable(AgpHomeEnvVar);
        if (!string.IsNullOrWhiteSpace(rawEnv))
        {
            return TryNormalizePath(rawEnv, out var normalizedEnv) ? [normalizedEnv] : [];
        }

        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var candidates = new List<string>();
        var seen = new HashSet<string>(isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void TryAdd(string? raw)
        {
            if (!string.IsNullOrWhiteSpace(raw)
                && TryNormalizePath(raw, out var normalized)
                && seen.Add(normalized))
            {
                candidates.Add(normalized);
            }
        }

        var userProfile = userProfileOverride is not null
            ? userProfileOverride
            : ResolveUserProfile(isWindows);

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            TryAdd(Path.Combine(userProfile.Trim(), DotAgpFolderName));
        }

        if (isWindows)
        {
            var localLow = localAppDataLowOverride is not null
                ? localAppDataLowOverride
                : ResolveWindowsLocalAppDataLow(userProfile);
            if (!string.IsNullOrWhiteSpace(localLow))
            {
                TryAdd(Path.Combine(localLow.Trim(), DotAgpFolderName));
            }

            var savedLocation = TryReadLocationFile(
                localAppDataLowOverride: localLow,
                userProfileOverride: userProfile,
                isWindowsOverride: true);
            if (!string.IsNullOrWhiteSpace(savedLocation))
            {
                TryAdd(savedLocation);
            }
        }

        return candidates;
    }

    /// <summary>
    /// Resolves a writable AGP root for CLI execution, printing a concise localized fallback/Low IL notice
    /// when applicable and throwing an IOException with actionable guidance if no candidate is writable.
    /// </summary>
    internal static AgpRootResolution ResolveWritableAgpRootOrThrow(
        TextWriter? noticeOutput = null,
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        Func<string, AgpWriteProbeResult>? writeProbeOverride = null,
        ProcessIntegrityInfo? integrityOverride = null,
        IntegrityLabelOriginReport? labelOriginOverride = null)
    {
        var resolution = ResolveWritableAgpRoot(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            writeProbeOverride: writeProbeOverride,
            integrityOverride: integrityOverride,
            labelOriginOverride: labelOriginOverride);

        if (!resolution.Success)
        {
            throw new IOException(resolution.ErrorMessage ?? L.Get("Agp_FallbackNoWritable"));
        }

        if (noticeOutput is not null)
        {
            var notice = FormatCliFallbackNotice(resolution);
            if (!string.IsNullOrWhiteSpace(notice))
            {
                noticeOutput.WriteLine(notice);
            }
        }

        return resolution;
    }

    /// <summary>
    /// Validates a manually chosen root folder by running the same write probe and best-effort persisting
    /// the path to %USERPROFILE%\AppData\LocalLow\agp-location.txt.
    /// </summary>
    internal static AgpRootResolution TryAcceptUserSelectedAgpRoot(
        string? rawSelectedDirectory,
        ProcessIntegrityInfo integrity,
        IReadOnlyList<AgpCandidateFailure>? priorFailures = null,
        string? localAppDataLowOverride = null,
        string? userProfileOverride = null,
        Func<string, AgpWriteProbeResult>? writeProbeOverride = null,
        bool? isWindowsOverride = null,
        IntegrityLabelOriginReport? labelOrigin = null)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var primaryLabel = GetPrimaryRootDisplayLabel(isWindows);
        var existingFailures = priorFailures is null ? new List<AgpCandidateFailure>() : [.. priorFailures];
        var primaryFailure = existingFailures.FirstOrDefault(f => f.Source == AgpRootSource.DefaultDotAgp)?.Reason;

        if (!TryNormalizePath(rawSelectedDirectory, out var normalized))
        {
            return new AgpRootResolution(
                Success: false,
                AgpRoot: null,
                Source: AgpRootSource.UserSelected,
                Integrity: integrity,
                UsedFallback: true,
                FallbackReason: L.Format("Agp_PrimaryNotWritable", primaryLabel),
                PrimaryFailureReason: primaryFailure,
                Failures: existingFailures,
                ErrorMessage: L.Format("Agp_SelectedInvalidPath", rawSelectedDirectory),
                IsWindowsContext: isWindows,
                LabelOrigin: labelOrigin);
        }

        var probe = writeProbeOverride ?? ProbeDirectoryWritable;
        var probeResult = InvokeProbeSafely(probe, normalized);
        if (!probeResult.IsWritable)
        {
            var reason = string.IsNullOrWhiteSpace(probeResult.ErrorMessage) ? L.Get("Common_NotWritable") : probeResult.ErrorMessage!;
            existingFailures.Add(new AgpCandidateFailure(AgpRootSource.UserSelected, L.Get("Agp_ManualSelectionLabel"), normalized, reason));
            return new AgpRootResolution(
                Success: false,
                AgpRoot: null,
                Source: AgpRootSource.UserSelected,
                Integrity: integrity,
                UsedFallback: true,
                FallbackReason: L.Format("Agp_PrimaryNotWritable", primaryLabel),
                PrimaryFailureReason: primaryFailure,
                Failures: existingFailures,
                ErrorMessage: L.Format("Agp_SelectedNotWritable", normalized, reason),
                IsWindowsContext: isWindows,
                LabelOrigin: labelOrigin);
        }

        var saved = TrySaveLocationFile(
            normalized,
            out var saveError,
            localAppDataLowOverride: localAppDataLowOverride,
            userProfileOverride: userProfileOverride,
            isWindowsOverride: isWindows);

        return new AgpRootResolution(
            Success: true,
            AgpRoot: normalized,
            Source: AgpRootSource.UserSelected,
            Integrity: integrity,
            UsedFallback: true,
            FallbackReason: L.Format("Agp_PrimaryNotWritable", primaryLabel),
            PrimaryFailureReason: primaryFailure,
            Failures: existingFailures,
            ErrorMessage: null,
            LocationFileSaved: saved,
            LocationFileSaveError: saveError,
            IsWindowsContext: isWindows,
            LabelOrigin: labelOrigin);
    }

    /// <summary>
    /// Verifies that an AGP root candidate is genuinely writable by creating
    /// &lt;agpRoot&gt;/final-fantasy-resonance-export/tmp/, writing a small probe file, and deleting it immediately.
    /// </summary>
    internal static AgpWriteProbeResult ProbeDirectoryWritable(string agpRootPath)
    {
        if (!TryNormalizePath(agpRootPath, out var normalizedRoot))
        {
            return new AgpWriteProbeResult(false, L.Get("Common_InvalidPath"));
        }

        var tmpDir = GetTempDirectoryForAgpRoot(normalizedRoot);
        var probeFile = Path.Combine(
            tmpDir,
            $".write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");

        try
        {
            var ioTmpDir = PathSupport.ToIoPath(tmpDir);
            if (File.Exists(ioTmpDir))
            {
                return new AgpWriteProbeResult(false, L.Format("Agp_PathOccupiedByFile", tmpDir));
            }

            Directory.CreateDirectory(ioTmpDir);

            var ioProbeFile = PathSupport.ToIoPath(probeFile);
            using (var stream = new FileStream(
                ioProbeFile,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None))
            {
                ReadOnlySpan<byte> payload = "ok\n"u8;
                stream.Write(payload);
                stream.Flush();
            }

            File.Delete(ioProbeFile);
            return new AgpWriteProbeResult(true, null);
        }
        catch (Exception exception)
        {
            TryDeleteFileQuietly(probeFile);
            return new AgpWriteProbeResult(false, $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static string GetPrimaryRootDisplayLabel(bool isWindows)
    {
        return isWindows ? @"%USERPROFILE%\.agp" : "~/.agp";
    }

    private static string ResolveLocalizedFallbackReason(AgpRootResolution resolution)
    {
        if (resolution.IsWindowsContext.HasValue)
        {
            var primaryLabel = GetPrimaryRootDisplayLabel(resolution.IsWindowsContext.Value);
            return L.Format("Agp_PrimaryNotWritable", primaryLabel);
        }

        return string.IsNullOrWhiteSpace(resolution.FallbackReason)
            ? L.Format("Agp_PrimaryNotWritable", GetPrimaryRootDisplayLabel(OperatingSystem.IsWindows()))
            : resolution.FallbackReason;
    }

    internal static string? FormatCliFallbackNotice(
        AgpRootResolution resolution,
        IntegrityLabelOriginReport? labelOriginOverride = null)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        if (!resolution.Success || string.IsNullOrWhiteSpace(resolution.ToolRoot))
        {
            return null;
        }

        var lines = new List<string>();
        if (resolution.UsedFallback)
        {
            var reason = ResolveLocalizedFallbackReason(resolution);
            lines.Add(L.Format("Agp_CliNoticeDataDir", resolution.ToolRoot, reason));
        }

        if (resolution.Integrity.IsLowOrUntrusted)
        {
            var origin = labelOriginOverride ?? resolution.LabelOrigin;
            var cause = IntegrityLabelSupport.FormatCauseSentence(origin);
            lines.Add(L.Format("Agp_CliNoticeLowIl", resolution.Integrity.DisplayText, cause));
            if (origin?.Kind != IntegrityLabelOriginKind.ExecutableNotLow
                && origin?.RepairPlan.CanOfferRepair == true
                && !string.IsNullOrWhiteSpace(origin.RepairPlan.PowerShellCommand))
            {
                lines.Add(L.Format("Agp_CliNoticeLowIlRepair", origin.RepairPlan.PowerShellCommand));
            }

            if (origin?.IsOriginUnderLocalAppDataLow == true)
            {
                lines.Add(L.Get("Agp_GuiBannerLowIlLocalLowMoveTip"));
            }
        }

        return lines.Count > 0 ? string.Join(Environment.NewLine, lines) : null;
    }

    internal static string? FormatGuiBannerMessage(
        AgpRootResolution resolution,
        IntegrityLabelOriginReport? labelOriginOverride = null)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        if (!resolution.Success || string.IsNullOrWhiteSpace(resolution.ToolRoot))
        {
            return null;
        }

        if (resolution.Integrity.IsLowOrUntrusted)
        {
            var origin = labelOriginOverride ?? resolution.LabelOrigin;
            var cause = IntegrityLabelSupport.FormatCauseSentence(origin);

            string headline;
            if (resolution.Source == AgpRootSource.LocalAppDataLow)
            {
                headline = L.Format("Agp_GuiBannerLowIlLocalLow", resolution.Integrity.DisplayText, cause, resolution.ToolRoot);
            }
            else if (resolution.UsedFallback)
            {
                var reason = ResolveLocalizedFallbackReason(resolution);
                headline = L.Format("Agp_GuiBannerLowIlFallback", resolution.Integrity.DisplayText, cause, resolution.ToolRoot, reason);
            }
            else
            {
                headline = L.Format("Agp_GuiBannerLowIl", resolution.Integrity.DisplayText, cause);
            }

            var parts = new List<string> { headline };
            if (origin?.Kind == IntegrityLabelOriginKind.ExecutableNotLow)
            {
                parts.Add(L.Get("Agp_GuiBannerLowIlLauncherHint"));
            }
            else if (origin is not null && !origin.RepairPlan.CanOfferRepair)
            {
                parts.Add(L.Get("Agp_GuiBannerLowIlMoveOnlyHint"));
            }
            else
            {
                parts.Add(L.Get("Agp_GuiBannerLowIlRepairHint"));
                if (origin?.IsOriginUnderLocalAppDataLow == true)
                {
                    parts.Add(L.Get("Agp_GuiBannerLowIlLocalLowMoveTip"));
                }
            }

            return string.Join(Environment.NewLine, parts);
        }

        if (resolution.UsedFallback)
        {
            var reason = ResolveLocalizedFallbackReason(resolution);
            return L.Format("Agp_CliNoticeDataDir", resolution.ToolRoot, reason);
        }

        return null;
    }

    internal static string FormatAllCandidatesFailedGuiMessage(AgpRootResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        var sb = new StringBuilder();
        sb.AppendLine(L.Get("Agp_GuiAllFailedIntro"));
        sb.AppendLine();

        if (resolution.Integrity.IsLowOrUntrusted)
        {
            sb.AppendLine(L.Format("Agp_GuiAllFailedLowIl1", resolution.Integrity.DisplayText));
            sb.AppendLine(L.Get("Agp_GuiAllFailedLowIl2"));
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine(L.Get("Agp_GuiAllFailedAv1"));
            sb.AppendLine(L.Get("Agp_GuiAllFailedAv2"));
            sb.AppendLine();
        }

        if (resolution.Failures.Count > 0)
        {
            sb.AppendLine(L.Get("Agp_GuiAllFailedTriedHeader"));
            foreach (var failure in resolution.Failures)
            {
                sb.AppendLine(L.Format("Agp_GuiAllFailedTriedItem", failure.Label, failure.Path, failure.Reason));
            }

            sb.AppendLine();
        }

        sb.AppendLine(L.Get("Agp_GuiAllFailedAction"));
        sb.Append(L.Get("Agp_GuiAllFailedLastResort"));
        return sb.ToString();
    }

    internal static string FormatAllCandidatesFailedCliMessage(
        IReadOnlyList<AgpCandidateFailure> failures,
        ProcessIntegrityInfo integrity,
        bool isWindows)
    {
        var sb = new StringBuilder();
        sb.Append(L.Get("Agp_CliAllFailedPrefix"));
        sb.Append(integrity.IsLowOrUntrusted
            ? L.Get("Agp_CliAllFailedLowIl")
            : L.Get("Agp_CliAllFailedAv"));

        sb.Append(isWindows
            ? L.Format("Agp_CliAllFailedEnvWindows", AgpHomeEnvVar)
            : L.Format("Agp_CliAllFailedEnvUnix", AgpHomeEnvVar));

        if (failures.Count > 0)
        {
            sb.Append(L.Get("Agp_CliAllFailedDetailsPrefix"));
            sb.Append(string.Join(L.Get("Common_SemicolonSeparator"), failures.Select(f => $"{f.Label}({f.Path})={f.Reason}")));
            sb.Append(L.Get("Agp_CliAllFailedDetailsSuffix"));
        }

        sb.Append(L.Get("Agp_CliAllFailedLastResort"));
        return sb.ToString();
    }

    /// <summary>
    /// Returns the specification pointer file path: %USERPROFILE%\AppData\LocalLow\agp-location.txt.
    /// </summary>
    internal static string? GetSavedLocationFilePath(
        string? localAppDataLowOverride = null,
        string? userProfileOverride = null,
        bool? isWindowsOverride = null)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var userProfile = userProfileOverride is not null
            ? userProfileOverride
            : ResolveUserProfile(isWindows);

        var localLowDir = localAppDataLowOverride is not null
            ? localAppDataLowOverride
            : ResolveWindowsLocalAppDataLow(userProfile);

        if (string.IsNullOrWhiteSpace(localLowDir)
            || !TryNormalizePath(localLowDir, out var normalizedLocalLow))
        {
            return null;
        }

        return Path.Combine(normalizedLocalLow, SavedLocationFileName);
    }

    /// <summary>
    /// Reads the saved custom root from %USERPROFILE%\AppData\LocalLow\agp-location.txt.
    /// </summary>
    internal static string? TryReadLocationFile(
        string? localAppDataLowOverride = null,
        string? userProfileOverride = null,
        bool? isWindowsOverride = null)
    {
        var locationPath = GetSavedLocationFilePath(
            localAppDataLowOverride: localAppDataLowOverride,
            userProfileOverride: userProfileOverride,
            isWindowsOverride: isWindowsOverride);
        return TryReadLocationFileAtPath(locationPath);
    }

    internal static string? TryReadLocationFileAtPath(string? locationFilePath)
    {
        if (string.IsNullOrWhiteSpace(locationFilePath))
        {
            return null;
        }

        try
        {
            var ioPath = PathSupport.ToIoPath(locationFilePath);
            if (!File.Exists(ioPath))
            {
                return null;
            }

            var raw = File.ReadAllText(ioPath, TextOutput.Utf8WithoutBom);
            var firstLine = raw
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(firstLine))
            {
                return null;
            }

            return TryNormalizePath(firstLine, out var normalized) ? normalized : null;
        }
        catch
        {
            return null;
        }
    }

    internal static bool TrySaveLocationFile(
        string agpRootPath,
        out string? errorMessage,
        string? localAppDataLowOverride = null,
        string? userProfileOverride = null,
        bool? isWindowsOverride = null)
    {
        errorMessage = null;
        try
        {
            var locationPath = GetSavedLocationFilePath(
                localAppDataLowOverride: localAppDataLowOverride,
                userProfileOverride: userProfileOverride,
                isWindowsOverride: isWindowsOverride);
            if (string.IsNullOrWhiteSpace(locationPath))
            {
                errorMessage = L.Get("Agp_CannotReadLocalLow");
                return false;
            }

            TextOutput.WriteTextAtomic(locationPath, agpRootPath + TextOutput.LineEnding);
            return true;
        }
        catch (Exception exception)
        {
            errorMessage = $"{exception.GetType().Name}: {exception.Message}";
            return false;
        }
    }

    /// <summary>
    /// Resolves the root AGP directory using the writable candidate priority order.
    /// Throws IOException if AGP_HOME is unwritable or no candidate directory is writable.
    /// </summary>
    internal static string ResolveAgpHome(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        Func<string, AgpWriteProbeResult>? writeProbeOverride = null)
    {
        var resolved = ResolveWritableAgpRoot(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            writeProbeOverride: writeProbeOverride);

        if (!resolved.Success || string.IsNullOrWhiteSpace(resolved.AgpRoot))
        {
            throw new IOException(resolved.ErrorMessage ?? L.Get("Agp_ResolveFailedFallback"));
        }

        return resolved.AgpRoot;
    }

    internal static string ResolveToolRootForAgpRoot(string agpRoot)
    {
        return PathSupport.TrimTrailingSeparators(Path.GetFullPath(Path.Combine(agpRoot, ToolFolderName)));
    }

    internal static string GetDbDirectoryForAgpRoot(string agpRoot)
    {
        return PathSupport.TrimTrailingSeparators(
            Path.GetFullPath(Path.Combine(ResolveToolRootForAgpRoot(agpRoot), DbSubfolderName)));
    }

    internal static string GetDbPreviousDirectoryForAgpRoot(string agpRoot)
    {
        return PathSupport.TrimTrailingSeparators(
            Path.GetFullPath(Path.Combine(GetDbDirectoryForAgpRoot(agpRoot), PreviousSubfolderName)));
    }

    internal static string GetCurrentDatabaseFilePathForAgpRoot(string agpRoot)
    {
        return Path.GetFullPath(Path.Combine(GetDbDirectoryForAgpRoot(agpRoot), DefaultDatabaseFileName));
    }

    internal static string GetCurrentBuildMetadataPathForAgpRoot(string agpRoot)
    {
        return Path.GetFullPath(Path.Combine(GetDbDirectoryForAgpRoot(agpRoot), DefaultBuildMetadataFileName));
    }

    internal static string GetCurrentDbManifestPathForAgpRoot(string agpRoot)
    {
        return Path.GetFullPath(Path.Combine(GetDbDirectoryForAgpRoot(agpRoot), DefaultDbManifestFileName));
    }

    internal static string GetExportDirectoryForAgpRoot(string agpRoot)
    {
        return PathSupport.TrimTrailingSeparators(
            Path.GetFullPath(Path.Combine(ResolveToolRootForAgpRoot(agpRoot), ExportSubfolderName)));
    }

    internal static string GetUsmapDirectoryForAgpRoot(string agpRoot)
    {
        return PathSupport.TrimTrailingSeparators(
            Path.GetFullPath(Path.Combine(ResolveToolRootForAgpRoot(agpRoot), UsmapSubfolderName)));
    }

    internal static string GetCacheDirectoryForAgpRoot(string agpRoot)
    {
        return PathSupport.TrimTrailingSeparators(
            Path.GetFullPath(Path.Combine(ResolveToolRootForAgpRoot(agpRoot), CacheSubfolderName)));
    }

    internal static string GetLogsDirectoryForAgpRoot(string agpRoot)
    {
        return PathSupport.TrimTrailingSeparators(
            Path.GetFullPath(Path.Combine(ResolveToolRootForAgpRoot(agpRoot), LogsSubfolderName)));
    }

    internal static string GetTempDirectoryForAgpRoot(string agpRoot)
    {
        return PathSupport.TrimTrailingSeparators(
            Path.GetFullPath(Path.Combine(ResolveToolRootForAgpRoot(agpRoot), TempSubfolderName)));
    }

    internal static string GetUe4ssBackupDirectoryForAgpRoot(string agpRoot)
    {
        return PathSupport.TrimTrailingSeparators(
            Path.GetFullPath(Path.Combine(ResolveToolRootForAgpRoot(agpRoot), Ue4ssBackupSubfolderName)));
    }

    internal static string GetMigratedConflictsDirectoryForAgpRoot(string agpRoot)
    {
        return PathSupport.TrimTrailingSeparators(
            Path.GetFullPath(Path.Combine(ResolveToolRootForAgpRoot(agpRoot), MigratedConflictsSubfolderName)));
    }

    internal static string GetSettingsFilePathForAgpRoot(string agpRoot)
    {
        return Path.GetFullPath(Path.Combine(ResolveToolRootForAgpRoot(agpRoot), SettingsFileName));
    }

    /// <summary>
    /// Ensures the tool tmp subdirectory exists under the resolved data root and redirects
    /// process-local TEMP/TMP environment variables to it on Windows so framework internals
    /// (such as single-file WinForms Application.EnableVisualStyles activation context) never
    /// attempt to write temporary files into system %TEMP%.
    /// </summary>
    internal static bool TryConfigureProcessTempDirectory(
        AgpRootResolution resolution,
        out string? tempDirectory,
        out string? error,
        bool? isWindowsOverride = null)
    {
        tempDirectory = null;
        error = null;
        if (!resolution.Success || string.IsNullOrWhiteSpace(resolution.AgpRoot))
        {
            error = L.Get("Agp_TempRootNotReady");
            return false;
        }

        return TryConfigureProcessTempDirectoryForAgpRoot(
            resolution.AgpRoot,
            out tempDirectory,
            out error,
            isWindowsOverride);
    }

    internal static bool TryConfigureProcessTempDirectoryForAgpRoot(
        string agpRoot,
        out string? tempDirectory,
        out string? error,
        bool? isWindowsOverride = null)
    {
        tempDirectory = null;
        error = null;
        if (!TryNormalizePath(agpRoot, out var normalizedRoot))
        {
            error = L.Get("Agp_TempRootInvalid");
            return false;
        }

        try
        {
            var tmpDir = GetTempDirectoryForAgpRoot(normalizedRoot);
            Directory.CreateDirectory(PathSupport.ToIoPath(tmpDir));
            if (isWindowsOverride ?? OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("TEMP", tmpDir);
                Environment.SetEnvironmentVariable("TMP", tmpDir);
            }

            tempDirectory = tmpDir;
            return true;
        }
        catch (Exception exception)
        {
            error = $"{exception.GetType().Name}: {exception.Message}";
            return false;
        }
    }

    internal static string ResolveToolRoot(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        var agpHome = ResolveAgpHome(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);
        return ResolveToolRootForAgpRoot(agpHome);
    }

    internal static string GetDbDirectory(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        var agpHome = ResolveAgpHome(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);
        return GetDbDirectoryForAgpRoot(agpHome);
    }

    internal static string GetExportDirectory(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        var agpHome = ResolveAgpHome(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);
        return GetExportDirectoryForAgpRoot(agpHome);
    }

    internal static string GetUsmapDirectory(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        var agpHome = ResolveAgpHome(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);
        return GetUsmapDirectoryForAgpRoot(agpHome);
    }

    internal static string GetCacheDirectory(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        var agpHome = ResolveAgpHome(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);
        return GetCacheDirectoryForAgpRoot(agpHome);
    }

    internal static string GetLogsDirectory(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        var agpHome = ResolveAgpHome(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);
        return GetLogsDirectoryForAgpRoot(agpHome);
    }

    internal static string GetTempDirectory(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        var agpHome = ResolveAgpHome(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);
        return GetTempDirectoryForAgpRoot(agpHome);
    }

    internal static string GetUe4ssBackupDirectory(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        var agpHome = ResolveAgpHome(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);
        return GetUe4ssBackupDirectoryForAgpRoot(agpHome);
    }

    internal static string GetSettingsFilePath(
        string? agpHomeEnvOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null)
    {
        var agpHome = ResolveAgpHome(
            agpHomeEnvOverride: agpHomeEnvOverride,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);
        return GetSettingsFilePathForAgpRoot(agpHome);
    }

    internal static string? SanitizePathSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')
            {
                sb.Append(ch);
            }
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    internal static bool TryNormalizePath(string? rawPath, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        var trimmed = rawPath.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            return false;
        }

        try
        {
            var full = PathSupport.TrimTrailingSeparators(Path.GetFullPath(trimmed));
            if (string.IsNullOrWhiteSpace(full))
            {
                return false;
            }

            normalizedPath = full;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string ResolveExecutableDirectory(string? executableDirectoryOverride)
    {
        if (!string.IsNullOrWhiteSpace(executableDirectoryOverride)
            && TryNormalizePath(executableDirectoryOverride, out var normalizedOverride))
        {
            return normalizedOverride;
        }

        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory)
            && TryNormalizePath(AppContext.BaseDirectory, out var normalizedBase))
        {
            return normalizedBase;
        }

        try
        {
            return PathSupport.TrimTrailingSeparators(Directory.GetCurrentDirectory());
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static string? ResolveUserProfile(bool isWindows)
    {
        if (!isWindows)
        {
            var unixHome = SafeGetEnvironmentVariable("HOME");
            if (!string.IsNullOrWhiteSpace(unixHome))
            {
                return unixHome;
            }
        }

        var profile = SafeGetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            return profile;
        }

        return isWindows
            ? SafeGetEnvironmentVariable("USERPROFILE")
            : SafeGetEnvironmentVariable("HOME");
    }

    internal static string? ResolveWindowsLocalAppData(string? userProfile = null)
    {
        var localAppData = SafeGetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return localAppData;
        }

        var envLocal = SafeGetEnvironmentVariable("LOCALAPPDATA");
        if (!string.IsNullOrWhiteSpace(envLocal))
        {
            return envLocal;
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            return Path.Combine(userProfile.Trim(), "AppData", "Local");
        }

        return null;
    }

    internal static string? ResolveWindowsLocalAppDataLow(string? userProfile)
    {
        if (OperatingSystem.IsWindows())
        {
            var known = TryGetWindowsKnownFolderPath(FolderIdLocalAppDataLow);
            if (!string.IsNullOrWhiteSpace(known))
            {
                return known;
            }
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            return Path.Combine(userProfile.Trim(), "AppData", "LocalLow");
        }

        return null;
    }

    private static string? TryGetWindowsKnownFolderPath(Guid folderId)
    {
        var pathPtr = IntPtr.Zero;
        try
        {
            var hr = SHGetKnownFolderPath(in folderId, 0, IntPtr.Zero, out pathPtr);
            if (hr == 0 && pathPtr != IntPtr.Zero)
            {
                return Marshal.PtrToStringUni(pathPtr);
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pathPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pathPtr);
            }
        }
    }

    private static AgpWriteProbeResult InvokeProbeSafely(
        Func<string, AgpWriteProbeResult> probe,
        string path)
    {
        try
        {
            return probe(path);
        }
        catch (Exception exception)
        {
            return new AgpWriteProbeResult(false, $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            var ioPath = PathSupport.ToIoPath(path);
            if (File.Exists(ioPath))
            {
                File.Delete(ioPath);
            }
        }
        catch
        {
            // Ignore probe cleanup errors.
        }
    }

    internal static string? SafeGetFolderPath(Environment.SpecialFolder folder)
    {
        try
        {
            return Environment.GetFolderPath(folder);
        }
        catch
        {
            return null;
        }
    }

    internal static string? SafeGetEnvironmentVariable(string name)
    {
        try
        {
            return Environment.GetEnvironmentVariable(name);
        }
        catch
        {
            return null;
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(
        in Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);
}
