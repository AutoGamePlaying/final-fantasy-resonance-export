namespace FfrExport;

internal sealed record DoctorOptions(
    bool ShowHelp,
    string? ExplicitAgpHome,
    string? TargetPath);

/// <summary>
/// Implements `ffr-export doctor` to report the current process integrity level, executable
/// mandatory integrity label and source directory, inspected ancestor chain, active AGP data root,
/// pending LocalLow fallback data, and the exact non-admin PowerShell repair command when needed.
/// </summary>
internal static class DoctorCommand
{
    internal static DoctorOptions ParseArgs(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var showHelp = false;
        string? explicitAgpHome = null;
        string? targetPath = null;

        for (var index = 0; index < args.Length; index++)
        {
            var token = args[index];
            if (token is "--help" or "-h")
            {
                showHelp = true;
                continue;
            }

            if (token.StartsWith("--lang=", StringComparison.Ordinal))
            {
                var langValue = token["--lang=".Length..];
                if (!Localization.TryNormalizeLanguageCode(langValue, out _))
                {
                    throw new ArgumentException(L.Format("Common_UnsupportedLanguage", langValue));
                }

                continue;
            }

            if (token.StartsWith("--agp-home=", StringComparison.Ordinal))
            {
                explicitAgpHome = token["--agp-home=".Length..];
                if (string.IsNullOrWhiteSpace(explicitAgpHome))
                {
                    throw new ArgumentException(L.Format("UninstallUe4ss_EmptyOptionValue", "--agp-home"));
                }

                continue;
            }

            if (token.StartsWith("--target=", StringComparison.Ordinal))
            {
                targetPath = token["--target=".Length..];
                if (string.IsNullOrWhiteSpace(targetPath))
                {
                    throw new ArgumentException(L.Format("UninstallUe4ss_EmptyOptionValue", "--target"));
                }

                continue;
            }

            switch (token)
            {
                case "--agp-home":
                    explicitAgpHome = RequireValue(args, ref index, "--agp-home");
                    if (string.IsNullOrWhiteSpace(explicitAgpHome))
                    {
                        throw new ArgumentException(L.Format("UninstallUe4ss_EmptyOptionValue", "--agp-home"));
                    }

                    break;
                case "--target":
                    targetPath = RequireValue(args, ref index, "--target");
                    if (string.IsNullOrWhiteSpace(targetPath))
                    {
                        throw new ArgumentException(L.Format("UninstallUe4ss_EmptyOptionValue", "--target"));
                    }

                    break;
                case "--lang":
                    var rawLang = RequireValue(args, ref index, "--lang");
                    if (!Localization.TryNormalizeLanguageCode(rawLang, out _))
                    {
                        throw new ArgumentException(L.Format("Common_UnsupportedLanguage", rawLang));
                    }

                    break;
                default:
                    throw new ArgumentException(L.Format("Cli_UnknownArg", "doctor", token));
            }
        }

        return new DoctorOptions(showHelp, explicitAgpHome, targetPath);
    }

    internal static int Run(
        string[] args,
        TextWriter? outputOverride = null,
        bool? isWindowsOverride = null,
        ProcessIntegrityInfo? integrityOverride = null,
        string? currentExecutableOverride = null,
        bool? currentExecutableIsDirectoryOverride = null,
        Func<string, bool, PathMandatoryLabel>? labelReaderOverride = null,
        IntegrityLabelOriginReport? labelOriginOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        Func<string, AgpWriteProbeResult>? writeProbeOverride = null)
    {
        var output = outputOverride ?? Console.Out;
        var options = ParseArgs(args);
        if (options.ShowHelp)
        {
            Program.PrintHelp(output);
            return 0;
        }

        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var integrity = integrityOverride ?? ProcessIntegritySupport.DetectCurrent();

        var effectiveTargetPath = !string.IsNullOrWhiteSpace(options.TargetPath)
            ? options.TargetPath
            : currentExecutableOverride;
        var effectiveTargetIsDir = !string.IsNullOrWhiteSpace(options.TargetPath)
            ? (bool?)null
            : currentExecutableIsDirectoryOverride;

        var labelOrigin = labelOriginOverride ?? IntegrityLabelSupport.InspectExecutableOrigin(
            executablePath: effectiveTargetPath,
            executablePathIsDirectoryOverride: effectiveTargetIsDir,
            isWindowsOverride: isWindows,
            labelReaderOverride: labelReaderOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride);

        var agpResolution = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: options.ExplicitAgpHome,
            isWindowsOverride: isWindows,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            writeProbeOverride: writeProbeOverride,
            integrityOverride: integrity,
            labelOriginOverride: labelOrigin);

        var pendingLocalLowFallback = AgpMigration.TryFindPendingLocalLowFallbackDirectory(
            targetToolRoot: agpResolution.ToolRoot,
            isWindowsOverride: isWindows,
            localAppDataLowOverride: localAppDataLowOverride,
            userProfileOverride: userProfileOverride);

        foreach (var line in FormatReportLines(integrity, labelOrigin, agpResolution, pendingLocalLowFallback))
        {
            output.WriteLine(line);
        }

        return 0;
    }

    internal static IReadOnlyList<string> FormatReportLines(
        ProcessIntegrityInfo integrity,
        IntegrityLabelOriginReport labelOrigin,
        AgpRootResolution agpResolution,
        string? pendingLocalLowFallbackDir = null)
    {
        ArgumentNullException.ThrowIfNull(integrity);
        ArgumentNullException.ThrowIfNull(labelOrigin);
        ArgumentNullException.ThrowIfNull(agpResolution);

        var lines = new List<string>
        {
            L.Get("Doctor_Header"),
            L.Format("Doctor_ProcessIntegrity", integrity.DisplayText, integrity.FormatForLog()),
            L.Format("Doctor_ExecutablePath", labelOrigin.ExecutablePath ?? L.Get("Common_Unknown")),
            L.Format("Doctor_ExecutableLabel", FormatExecutableLabel(labelOrigin)),
            L.Format("Doctor_LabelSource", FormatLabelSource(integrity, labelOrigin)),
        };

        var needsIntegrityAttention = integrity.IsLowOrUntrusted
            || labelOrigin.ExecutableLabel?.IsLowOrUntrusted == true
            || labelOrigin.Kind == IntegrityLabelOriginKind.ReadFailed;

        if (needsIntegrityAttention && labelOrigin.InspectedChain.Count > 0)
        {
            lines.Add(L.Get("Doctor_InspectedChainHeader"));
            foreach (var entry in labelOrigin.InspectedChain)
            {
                var isOrigin = !string.IsNullOrWhiteSpace(labelOrigin.OriginPath)
                    && string.Equals(entry.Path, labelOrigin.OriginPath, StringComparison.OrdinalIgnoreCase);
                lines.Add(isOrigin
                    ? L.Format("Doctor_InspectedChainSourceItem", entry.Path, entry.FormatTechnicalSummary())
                    : L.Format("Doctor_InspectedChainItem", entry.Path, entry.FormatTechnicalSummary()));
            }
        }

        if (agpResolution.Success && !string.IsNullOrWhiteSpace(agpResolution.ToolRoot))
        {
            lines.Add(L.Format("Doctor_DataDirActive", agpResolution.ToolRoot, agpResolution.Source));
        }
        else
        {
            lines.Add(L.Format(
                "Doctor_DataDirUnwritable",
                agpResolution.ErrorMessage ?? L.Get("Agp_FallbackNoWritable")));
        }

        if (!string.IsNullOrWhiteSpace(pendingLocalLowFallbackDir))
        {
            lines.Add(L.Format("Doctor_PendingLocalLowFallback", pendingLocalLowFallbackDir));
        }

        if (integrity.IsLowOrUntrusted || labelOrigin.ExecutableLabel?.IsLowOrUntrusted == true)
        {
            if (labelOrigin.Kind == IntegrityLabelOriginKind.ExecutableNotLow)
            {
                lines.Add(L.Get("Agp_GuiBannerLowIlLauncherHint"));
            }
            else if (labelOrigin.RepairPlan.CanOfferRepair
                && !string.IsNullOrWhiteSpace(labelOrigin.RepairPlan.TargetDirectory)
                && !string.IsNullOrWhiteSpace(labelOrigin.RepairPlan.PowerShellCommand))
            {
                lines.Add(L.Format("Doctor_ProgramDir", labelOrigin.RepairPlan.TargetDirectory));
                lines.Add(L.Get("Doctor_RepairCommandHeader"));
                lines.Add("  " + labelOrigin.RepairPlan.PowerShellCommand);
                lines.Add(L.Get("Doctor_RepairReopenHint"));
            }
            else
            {
                lines.Add(labelOrigin.RepairPlan.UnsafeTargetReason ?? L.Get("Agp_GuiBannerLowIlMoveOnlyHint"));
            }

            if (labelOrigin.IsOriginUnderLocalAppDataLow)
            {
                lines.Add(L.Get("Agp_GuiBannerLowIlLocalLowMoveTip"));
            }
        }
        else if (labelOrigin.Kind != IntegrityLabelOriginKind.ReadFailed)
        {
            lines.Add(L.Get("Doctor_StatusNormal"));
        }

        return lines;
    }

    private static string FormatExecutableLabel(IntegrityLabelOriginReport report)
    {
        if (report.ExecutableLabel is null)
        {
            return report.ErrorReason ?? L.Get("Integrity_Unknown");
        }

        var label = report.ExecutableLabel;
        if (!label.ReadSucceeded)
        {
            return L.Format("Doctor_LabelUnreadable", label.ReadError ?? L.Get("Common_UnknownError"));
        }

        if (!label.HasLabel)
        {
            return L.Format("Doctor_LabelDefault", label.FormatDisplayLevel());
        }

        return label.IsInherited
            ? L.Format("Doctor_LabelInherited", label.FormatDisplayLevel())
            : L.Format("Doctor_LabelExplicit", label.FormatDisplayLevel());
    }

    private static string FormatLabelSource(
        ProcessIntegrityInfo integrity,
        IntegrityLabelOriginReport report)
    {
        return report.Kind switch
        {
            IntegrityLabelOriginKind.AncestorDirectory when !string.IsNullOrWhiteSpace(report.OriginPath) =>
                L.Format("Doctor_SourceDirectory", report.OriginPath),
            IntegrityLabelOriginKind.ExecutableDirect when !string.IsNullOrWhiteSpace(report.OriginPath) =>
                L.Format("Doctor_SourceExecutableDirect", report.OriginPath),
            IntegrityLabelOriginKind.ExecutableNotLow =>
                integrity.IsLowOrUntrusted
                    ? IntegrityLabelSupport.FormatCauseSentence(report)
                    : L.Get("Doctor_SourceNoneNormal"),
            IntegrityLabelOriginKind.ReadFailed =>
                L.Format(
                    "Doctor_SourceReadFailed",
                    report.FailedPath ?? report.ExecutablePath ?? L.Get("Common_Unknown"),
                    report.ErrorReason ?? L.Get("Common_UnknownError")),
            IntegrityLabelOriginKind.OriginNotFound =>
                L.Get("Agp_LowIlCauseOriginNotFound"),
            IntegrityLabelOriginKind.NotApplicable =>
                report.ErrorReason ?? L.Get("LowIl_WindowsOnly"),
            _ => report.ErrorReason ?? L.Get("Common_Unknown"),
        };
    }

    private static string RequireValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException(L.Format("Common_OptionRequiresValue", option));
        }

        index++;
        return args[index];
    }
}
