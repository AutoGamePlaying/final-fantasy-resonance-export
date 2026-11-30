using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace FfrExport.Gui.Core;

internal sealed record ElevatedFetchUsmapRequest(
    string GameDirectory,
    string ActiveAgpRoot,
    string ResultFilePath,
    string LogFilePath,
    int? TimeoutSeconds = null,
    string? Language = null);

internal sealed record ElevatedFetchUsmapRunResult(
    bool UacCancelled,
    int? ExitCode,
    string ResultFilePath,
    string LogFilePath,
    FetchUsmapResultDocument? Result,
    string? ReadError,
    string? LaunchError);

internal sealed record FetchElevationDialogContent(
    string Title,
    string Headline,
    string PathLabel,
    string DeniedPathText,
    string Explanation,
    string? LowIntegrityHint,
    string ElevateButtonText,
    string CancelButtonText);

/// <summary>
/// Incremental byte-offset reader for a shared UTF-8 log file written concurrently by an elevated child process.
/// Opens the file with FileShare.ReadWrite on each poll tick and buffers incomplete trailing lines so
/// multi-byte UTF-8 characters and JSON protocol lines are never split mid-write.
/// </summary>
internal sealed class ElevatedLogFileTailer
{
    private readonly string _logFilePath;
    private readonly List<byte> _pendingLineBytes = [];
    private long _byteOffset;

    internal ElevatedLogFileTailer(string logFilePath)
    {
        _logFilePath = logFilePath;
    }

    internal IReadOnlyList<string> ReadNewLines(bool flushTrailingPartial = false)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(_logFilePath))
        {
            var ioPath = PathSupport.ToIoPath(_logFilePath);
            if (File.Exists(ioPath))
            {
                try
                {
                    using var stream = new FileStream(
                        ioPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);

                    if (stream.Length < _byteOffset)
                    {
                        _byteOffset = 0;
                        _pendingLineBytes.Clear();
                    }

                    if (stream.Length > _byteOffset)
                    {
                        stream.Seek(_byteOffset, SeekOrigin.Begin);
                        var buffer = new byte[4096];
                        int bytesRead;
                        while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            _byteOffset += bytesRead;
                            AppendChunkAndExtractLines(buffer.AsSpan(0, bytesRead), lines);
                        }
                    }
                }
                catch (FileNotFoundException)
                {
                    // Elevated child has not created the log file yet.
                }
                catch (DirectoryNotFoundException)
                {
                    // Log directory does not exist yet.
                }
                catch (IOException)
                {
                    // Transient share/flush contention; retry on the next poll tick.
                }
                catch (UnauthorizedAccessException)
                {
                    // Transient open contention; retry on the next poll tick.
                }
            }
        }

        if (flushTrailingPartial && _pendingLineBytes.Count > 0)
        {
            lines.Add(DecodePendingLine());
        }

        return lines;
    }

    private void AppendChunkAndExtractLines(ReadOnlySpan<byte> chunk, List<string> lines)
    {
        for (var i = 0; i < chunk.Length; i++)
        {
            var b = chunk[i];
            if (b == (byte)'\n')
            {
                lines.Add(DecodePendingLine());
            }
            else
            {
                _pendingLineBytes.Add(b);
            }
        }
    }

    private string DecodePendingLine()
    {
        var count = _pendingLineBytes.Count;
        if (count > 0 && _pendingLineBytes[count - 1] == (byte)'\r')
        {
            count--;
        }

        var line = count == 0
            ? string.Empty
            : TextOutput.Utf8WithoutBom.GetString(_pendingLineBytes.ToArray(), 0, count);
        _pendingLineBytes.Clear();
        return line;
    }
}

/// <summary>
/// Non-WinForms orchestration helpers for retrying `fetch-usmap` with elevation (UAC "runas").
/// Builds elevated CLI arguments (--yes, --agp-home, --result-file, --log-file, --progress-json, --lang),
/// tails the shared log file in real time to drive progress bars and log output, handles UAC cancellation
/// (Win32 ERROR_CANCELLED = 1223), and parses the final structured JSON result file.
/// </summary>
internal static class UsmapFetchElevation
{
    internal const int ErrorCancelled = Ue4ssCleanupElevation.ErrorCancelled;
    private static readonly TimeSpan DefaultLogPollInterval = TimeSpan.FromMilliseconds(150);

    internal static string BuildElevatedResultFilePath(string activeAgpRoot, DateTimeOffset? nowOverride = null)
    {
        return BuildUniqueLogArtifactPath(activeAgpRoot, "fetch-elevated", ".json", nowOverride);
    }

    internal static string BuildElevatedLogFilePath(string activeAgpRoot, DateTimeOffset? nowOverride = null)
    {
        return BuildUniqueLogArtifactPath(activeAgpRoot, "fetch-elevated", ".log", nowOverride);
    }

    internal static FetchElevationDialogContent BuildElevationDialogContent(
        string? deniedPath,
        ProcessIntegrityInfo integrity)
    {
        ArgumentNullException.ThrowIfNull(integrity);

        var pathText = string.IsNullOrWhiteSpace(deniedPath)
            ? L.Get("Common_Unknown")
            : deniedPath;
        var lowIlHint = integrity.IsLowOrUntrusted
            ? L.Format("FetchUsmap_ElevationLowIlHint", integrity.DisplayText)
            : null;

        return new FetchElevationDialogContent(
            Title: L.Get("Cleanup_ElevationTitle"),
            Headline: L.Get("FetchUsmap_ElevationHeadline"),
            PathLabel: L.Get("Cleanup_ElevationPathLabel"),
            DeniedPathText: pathText,
            Explanation: L.Get("FetchUsmap_ElevationExplanation"),
            LowIntegrityHint: lowIlHint,
            ElevateButtonText: L.Get("FetchUsmap_BtnElevateRetry"),
            CancelButtonText: L.Get("Gui_BtnCancel"));
    }

    internal static IReadOnlyList<string> BuildElevatedFetchArguments(ElevatedFetchUsmapRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.GameDirectory))
        {
            throw new ArgumentException(L.Get("FetchUsmap_RequiresGame"), nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.ActiveAgpRoot))
        {
            throw new ArgumentException(L.Format("UninstallUe4ss_EmptyOptionValue", "--agp-home"), nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.ResultFilePath))
        {
            throw new ArgumentException(L.Format("UninstallUe4ss_EmptyOptionValue", "--result-file"), nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.LogFilePath))
        {
            throw new ArgumentException(L.Format("UninstallUe4ss_EmptyOptionValue", "--log-file"), nameof(request));
        }

        return BuildCliCommand.BuildFetchUsmapArguments(
            gameDirectory: request.GameDirectory,
            timeoutSeconds: request.TimeoutSeconds,
            yes: true,
            language: request.Language,
            progressJson: true,
            agpHome: request.ActiveAgpRoot,
            resultFile: request.ResultFilePath,
            logFile: request.LogFilePath);
    }

    internal static ProcessStartInfo CreateElevatedStartInfo(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null)
    {
        return Ue4ssCleanupElevation.CreateElevatedStartInfo(executablePath, arguments, workingDirectory);
    }

    internal static bool TryReadResultFile(
        string resultFilePath,
        out FetchUsmapResultDocument? result,
        out string? errorMessage)
    {
        result = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(resultFilePath))
        {
            errorMessage = L.Get("GuiCore_PathEmpty");
            return false;
        }

        var ioPath = PathSupport.ToIoPath(resultFilePath);
        if (!File.Exists(ioPath))
        {
            errorMessage = L.Format("Gui_FetchElevatedResultReadFailed", resultFilePath, L.Get("Common_Missing"));
            return false;
        }

        string rawJson;
        try
        {
            rawJson = File.ReadAllText(ioPath, TextOutput.Utf8WithoutBom);
        }
        catch (Exception exception)
        {
            errorMessage = L.Format("Gui_FetchElevatedResultReadFailed", resultFilePath, exception.Message);
            return false;
        }

        if (!ProgressProtocol.TryDeserializeFetchUsmapResult(rawJson, out var parsed, out var parseError) || parsed is null)
        {
            errorMessage = L.Format(
                "Gui_FetchElevatedResultReadFailed",
                resultFilePath,
                parseError ?? L.Get("Common_UnknownError"));
            return false;
        }

        result = parsed;
        return true;
    }

    internal static string? ResolveFetchedUsmapPath(
        ElevatedFetchUsmapRunResult runResult,
        string? fallbackProtocolUsmapPath = null)
    {
        ArgumentNullException.ThrowIfNull(runResult);

        if (!string.IsNullOrWhiteSpace(runResult.Result?.UsmapPath))
        {
            return runResult.Result.UsmapPath;
        }

        return string.IsNullOrWhiteSpace(fallbackProtocolUsmapPath)
            ? null
            : fallbackProtocolUsmapPath;
    }

    internal static async Task<ElevatedFetchUsmapRunResult> RunElevatedAsync(
        string executablePath,
        ElevatedFetchUsmapRequest request,
        Action<string>? onLogLine = null,
        Func<ProcessStartInfo, Task<int>>? processRunnerOverride = null,
        string? workingDirectory = null,
        TimeSpan? pollIntervalOverride = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var args = BuildElevatedFetchArguments(request);
        var startInfo = CreateElevatedStartInfo(executablePath, args, workingDirectory);

        EnsureAgpDirectoriesBestEffort(request);

        var tailer = new ElevatedLogFileTailer(request.LogFilePath);
        var pollInterval = pollIntervalOverride ?? DefaultLogPollInterval;
        if (pollInterval <= TimeSpan.Zero)
        {
            pollInterval = TimeSpan.FromMilliseconds(10);
        }

        void DrainLogLines(bool flushTrailing)
        {
            if (onLogLine is null)
            {
                return;
            }

            foreach (var line in tailer.ReadNewLines(flushTrailing))
            {
                onLogLine(line);
            }
        }

        int exitCode;
        try
        {
            var processTask = processRunnerOverride is not null
                ? Task.Run(() => processRunnerOverride(startInfo))
                : StartAndWaitElevatedProcessAsync(startInfo);

            while (!processTask.IsCompleted)
            {
                await Task.WhenAny(processTask, Task.Delay(pollInterval)).ConfigureAwait(false);
                DrainLogLines(flushTrailing: false);
            }

            exitCode = await processTask.ConfigureAwait(false);
            DrainLogLines(flushTrailing: true);
        }
        catch (Win32Exception win32Exception) when (win32Exception.NativeErrorCode == ErrorCancelled)
        {
            return new ElevatedFetchUsmapRunResult(
                UacCancelled: true,
                ExitCode: null,
                ResultFilePath: request.ResultFilePath,
                LogFilePath: request.LogFilePath,
                Result: null,
                ReadError: null,
                LaunchError: null);
        }
        catch (Exception exception)
        {
            return new ElevatedFetchUsmapRunResult(
                UacCancelled: false,
                ExitCode: null,
                ResultFilePath: request.ResultFilePath,
                LogFilePath: request.LogFilePath,
                Result: null,
                ReadError: null,
                LaunchError: exception.Message);
        }

        var readOk = TryReadResultFile(request.ResultFilePath, out var resultDoc, out var readError);
        return new ElevatedFetchUsmapRunResult(
            UacCancelled: false,
            ExitCode: exitCode,
            ResultFilePath: request.ResultFilePath,
            LogFilePath: request.LogFilePath,
            Result: readOk ? resultDoc : null,
            ReadError: readOk ? null : readError,
            LaunchError: null);
    }

    internal static IReadOnlyList<string> FormatResultForLog(ElevatedFetchUsmapRunResult runResult)
    {
        ArgumentNullException.ThrowIfNull(runResult);

        if (runResult.UacCancelled)
        {
            return [L.Get("Gui_FetchUacCancelledBody")];
        }

        if (!string.IsNullOrWhiteSpace(runResult.LaunchError))
        {
            return [L.Format("Gui_FetchElevatedLaunchFailed", runResult.LaunchError)];
        }

        var lines = new List<string>
        {
            L.Format("Gui_FetchElevatedResultHeader", runResult.ExitCode ?? 2),
        };

        if (runResult.Result is not null)
        {
            var doc = runResult.Result;
            if (!string.IsNullOrWhiteSpace(doc.UsmapPath))
            {
                lines.Add(L.Format("Gui_FetchElevatedSummaryUsmap", doc.UsmapPath));
            }

            if (!string.IsNullOrWhiteSpace(doc.BlockedPath))
            {
                lines.Add(L.Format(
                    "Gui_CleanupElevatedSummaryBlocked",
                    doc.BlockedPath,
                    doc.Reason ?? L.Get("Common_Unknown")));
            }
        }
        else if (!string.IsNullOrWhiteSpace(runResult.ReadError))
        {
            lines.Add(runResult.ReadError);
        }
        else
        {
            lines.Add(L.Format("Gui_FetchElevatedResultMissing", runResult.ExitCode ?? 2, runResult.ResultFilePath));
        }

        return lines;
    }

    internal static string FormatResultSummaryForDialog(ElevatedFetchUsmapRunResult runResult)
    {
        ArgumentNullException.ThrowIfNull(runResult);

        if (runResult.UacCancelled)
        {
            return L.Get("Gui_FetchUacCancelledBody");
        }

        if (!string.IsNullOrWhiteSpace(runResult.LaunchError))
        {
            return L.Format("Gui_FetchElevatedLaunchFailed", runResult.LaunchError);
        }

        if (runResult.Result is not null)
        {
            if (!string.IsNullOrWhiteSpace(runResult.Result.Message))
            {
                return runResult.Result.Message;
            }

            if (runResult.Result.Messages is { Length: > 0 })
            {
                return string.Join(Environment.NewLine, runResult.Result.Messages);
            }
        }

        if (!string.IsNullOrWhiteSpace(runResult.ReadError))
        {
            return runResult.ReadError;
        }

        return L.Format("Gui_FetchUsmapFailedExitBody", runResult.ExitCode ?? 2);
    }

    private static string BuildUniqueLogArtifactPath(
        string activeAgpRoot,
        string filePrefix,
        string extension,
        DateTimeOffset? nowOverride)
    {
        if (string.IsNullOrWhiteSpace(activeAgpRoot))
        {
            throw new ArgumentException(L.Get("GuiCore_PathEmpty"), nameof(activeAgpRoot));
        }

        var logsDir = AgpPaths.GetLogsDirectoryForAgpRoot(activeAgpRoot);
        var stamp = (nowOverride ?? DateTimeOffset.Now).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var fileName = attempt == 0
                ? $"{filePrefix}-{stamp}{extension}"
                : string.Create(CultureInfo.InvariantCulture, $"{filePrefix}-{stamp}-{attempt + 1}{extension}");
            var candidate = Path.Combine(logsDir, fileName);
            if (!File.Exists(PathSupport.ToIoPath(candidate)))
            {
                return candidate;
            }
        }

        return Path.Combine(logsDir, $"{filePrefix}-{stamp}-{Guid.NewGuid().ToString("N")[..8]}{extension}");
    }

    private static void EnsureAgpDirectoriesBestEffort(ElevatedFetchUsmapRequest request)
    {
        string?[] candidateDirs =
        [
            Path.GetDirectoryName(request.ResultFilePath),
            Path.GetDirectoryName(request.LogFilePath),
            AgpPaths.GetLogsDirectoryForAgpRoot(request.ActiveAgpRoot),
            AgpPaths.GetUsmapDirectoryForAgpRoot(request.ActiveAgpRoot),
            AgpPaths.GetCacheDirectoryForAgpRoot(request.ActiveAgpRoot),
        ];

        foreach (var dir in candidateDirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            try
            {
                Directory.CreateDirectory(PathSupport.ToIoPath(dir));
            }
            catch
            {
                // The elevated CLI also creates directories as needed while inheriting parent ACLs.
            }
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
