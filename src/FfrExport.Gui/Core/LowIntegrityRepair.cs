using System.ComponentModel;
using System.Diagnostics;

namespace FfrExport.Gui.Core;

internal sealed record ElevatedIntegrityRepairRunResult(
    bool UacCancelled,
    int? ExitCode,
    string TargetDirectory,
    string CommandDisplay,
    string? LaunchError);

/// <summary>
/// Non-WinForms orchestration helpers for repairing Low Integrity Level on the program's own
/// directory (bin/ or exe directory) via icacls with UAC elevation ("runas"), plus formatting
/// copy-command and completion prompts. Mirrors the UAC cancellation handling from 41a.
/// </summary>
internal static class LowIntegrityRepair
{
    /// <summary>
    /// Win32 ERROR_CANCELLED: returned in Win32Exception.NativeErrorCode when the user clicks "No" on UAC.
    /// </summary>
    internal const int ErrorCancelled = Ue4ssCleanupElevation.ErrorCancelled;

    internal static string ResolveIcaclsExecutablePath(
        bool? isWindowsOverride = null,
        string? systemDirectoryOverride = null)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (!isWindows)
        {
            return "icacls.exe";
        }

        var systemDir = systemDirectoryOverride is not null
            ? systemDirectoryOverride.Trim()
            : SafeGetSystemDirectory();
        if (!string.IsNullOrWhiteSpace(systemDir))
        {
            var trimmed = systemDir.TrimEnd('\\', '/');
            return $"{trimmed}\\icacls.exe";
        }

        return "icacls.exe";
    }

    internal static ProcessStartInfo CreateElevatedRepairStartInfo(
        string targetDirectory,
        string? icaclsExecutableOverride = null,
        bool? isWindowsOverride = null,
        string? userProfileOverride = null,
        string? localAppDataLowOverride = null,
        string? localAppDataOverride = null,
        string? appDataOverride = null)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new ArgumentException(L.Get("GuiCore_PathEmpty"), nameof(targetDirectory));
        }

        if (IntegrityLabelSupport.IsProtectedRepairDirectory(
            targetDirectory,
            isWindowsOverride: isWindowsOverride,
            userProfileOverride: userProfileOverride,
            localAppDataLowOverride: localAppDataLowOverride,
            localAppDataOverride: localAppDataOverride,
            appDataOverride: appDataOverride))
        {
            throw new InvalidOperationException(L.Format("LowIl_ProtectedTargetDirRefused", targetDirectory));
        }

        var icaclsPath = !string.IsNullOrWhiteSpace(icaclsExecutableOverride)
            ? icaclsExecutableOverride.Trim()
            : ResolveIcaclsExecutablePath(isWindowsOverride: isWindowsOverride);
        var arguments = IntegrityLabelSupport.BuildIcaclsRepairArguments(targetDirectory);

        var startInfo = new ProcessStartInfo
        {
            FileName = icaclsPath,
            WorkingDirectory = Path.GetDirectoryName(icaclsPath) ?? string.Empty,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    internal static async Task<ElevatedIntegrityRepairRunResult> RunElevatedRepairAsync(
        LowIntegrityRepairPlan plan,
        Func<ProcessStartInfo, Task<int>>? processRunnerOverride = null,
        string? icaclsExecutableOverride = null,
        bool? isWindowsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!plan.CanOfferRepair || string.IsNullOrWhiteSpace(plan.TargetDirectory))
        {
            return new ElevatedIntegrityRepairRunResult(
                UacCancelled: false,
                ExitCode: null,
                TargetDirectory: plan.TargetDirectory ?? string.Empty,
                CommandDisplay: plan.PowerShellCommand ?? string.Empty,
                LaunchError: plan.UnsafeTargetReason ?? L.Get("LowIl_ExePathUnavailable"));
        }

        ProcessStartInfo startInfo;
        try
        {
            startInfo = CreateElevatedRepairStartInfo(
                plan.TargetDirectory,
                icaclsExecutableOverride: icaclsExecutableOverride,
                isWindowsOverride: isWindowsOverride);
        }
        catch (Exception exception)
        {
            return new ElevatedIntegrityRepairRunResult(
                UacCancelled: false,
                ExitCode: null,
                TargetDirectory: plan.TargetDirectory,
                CommandDisplay: plan.PowerShellCommand ?? string.Empty,
                LaunchError: exception.Message);
        }

        try
        {
            var exitCode = processRunnerOverride is not null
                ? await processRunnerOverride(startInfo).ConfigureAwait(false)
                : await StartAndWaitElevatedProcessAsync(startInfo).ConfigureAwait(false);

            return new ElevatedIntegrityRepairRunResult(
                UacCancelled: false,
                ExitCode: exitCode,
                TargetDirectory: plan.TargetDirectory,
                CommandDisplay: plan.PowerShellCommand ?? string.Empty,
                LaunchError: null);
        }
        catch (Win32Exception win32Exception) when (win32Exception.NativeErrorCode == ErrorCancelled)
        {
            return new ElevatedIntegrityRepairRunResult(
                UacCancelled: true,
                ExitCode: null,
                TargetDirectory: plan.TargetDirectory,
                CommandDisplay: plan.PowerShellCommand ?? string.Empty,
                LaunchError: null);
        }
        catch (Exception exception)
        {
            return new ElevatedIntegrityRepairRunResult(
                UacCancelled: false,
                ExitCode: null,
                TargetDirectory: plan.TargetDirectory,
                CommandDisplay: plan.PowerShellCommand ?? string.Empty,
                LaunchError: exception.Message);
        }
    }

    internal static string FormatCopyConfirmationMessage(
        LowIntegrityRepairPlan plan,
        IntegrityLabelOriginReport? origin = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var command = plan.PowerShellCommand ?? string.Empty;
        var baseMessage = L.Format("LowIl_CopyCommandBody", command);
        if (origin?.IsOriginUnderLocalAppDataLow == true)
        {
            return baseMessage + Environment.NewLine + Environment.NewLine + L.Get("Agp_GuiBannerLowIlLocalLowMoveTip");
        }

        return baseMessage;
    }

    internal static string FormatElevatedResultMessage(
        ElevatedIntegrityRepairRunResult result,
        IntegrityLabelOriginReport? origin = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.UacCancelled)
        {
            return L.Get("LowIl_FixUacCancelledBody");
        }

        if (!string.IsNullOrWhiteSpace(result.LaunchError))
        {
            return L.Format("LowIl_FixLaunchFailedBody", result.LaunchError);
        }

        if (result.ExitCode == 0)
        {
            var successMessage = L.Format("LowIl_FixSucceededBody", result.TargetDirectory);
            if (origin?.IsOriginUnderLocalAppDataLow == true)
            {
                return successMessage + Environment.NewLine + Environment.NewLine + L.Get("Agp_GuiBannerLowIlLocalLowMoveTip");
            }

            return successMessage;
        }

        return L.Format("LowIl_FixFailedExitBody", result.ExitCode ?? 2, result.TargetDirectory);
    }

    private static string SafeGetSystemDirectory()
    {
        try
        {
            return Environment.SystemDirectory;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<int> StartAndWaitElevatedProcessAsync(ProcessStartInfo startInfo)
    {
        using var process = await Task.Run(() =>
            Process.Start(startInfo)
            ?? throw new InvalidOperationException(L.Format("GuiCore_LaunchCliFailed", startInfo.FileName)))
            .ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        return process.ExitCode;
    }
}
