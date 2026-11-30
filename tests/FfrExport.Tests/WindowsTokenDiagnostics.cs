using System.Globalization;
using System.Runtime.InteropServices;

namespace FfrExport.Tests;

/// <summary>
/// Queries the current Windows process token for elevation and SeBackupPrivilege / SeRestorePrivilege
/// status via Win32 P/Invoke so skipped ACL tests report actionable diagnostics independent of locale.
/// </summary>
internal static class WindowsTokenDiagnostics
{
    private const uint TokenQuery = 0x0008;
    private const int TokenPrivilegesClass = 3;
    private const int TokenElevationClass = 20;

    internal const uint SePrivilegeEnabledByDefault = 0x00000001;
    internal const uint SePrivilegeEnabled = 0x00000002;
    internal const uint SePrivilegeRemoved = 0x00000004;

    internal const string SeBackupPrivilegeName = "SeBackupPrivilege";
    internal const string SeRestorePrivilegeName = "SeRestorePrivilege";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LuidAndAttributes
    {
        public Luid Luid;
        public uint Attributes;
    }

    internal sealed record Snapshot(
        bool? TokenIsElevated,
        bool IsPrivilegedProcess,
        string IntegrityLabel,
        string SeBackupPrivilegeState,
        string SeRestorePrivilegeState,
        string? DiagnosticError = null)
    {
        internal string FormatSummary()
        {
            var elevatedText = TokenIsElevated.HasValue
                ? TokenIsElevated.Value.ToString()
                : $"Unknown (IsPrivilegedProcess={IsPrivilegedProcess})";
            var summary = string.Create(
                CultureInfo.InvariantCulture,
                $"elevated={elevatedText}, integrity={IntegrityLabel}, {SeBackupPrivilegeName}={SeBackupPrivilegeState}, {SeRestorePrivilegeName}={SeRestorePrivilegeState}");
            return string.IsNullOrWhiteSpace(DiagnosticError)
                ? summary
                : $"{summary}, tokenError={DiagnosticError}";
        }
    }

    internal static Snapshot QueryCurrentProcess()
    {
        var isPrivileged = Environment.IsPrivilegedProcess;
        var integrity = ProcessIntegritySupport.DetectCurrent().FormatForLog();

        if (!OperatingSystem.IsWindows())
        {
            return new Snapshot(
                TokenIsElevated: null,
                IsPrivilegedProcess: isPrivileged,
                IntegrityLabel: integrity,
                SeBackupPrivilegeState: "NotApplicable",
                SeRestorePrivilegeState: "NotApplicable");
        }

        var tokenHandle = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out tokenHandle)
                || tokenHandle == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                var errText = string.Create(CultureInfo.InvariantCulture, $"OpenProcessToken failed (Win32={err})");
                return new Snapshot(
                    TokenIsElevated: null,
                    IsPrivilegedProcess: isPrivileged,
                    IntegrityLabel: integrity,
                    SeBackupPrivilegeState: "Unknown",
                    SeRestorePrivilegeState: "Unknown",
                    DiagnosticError: errText);
            }

            var (tokenElevated, elevationError) = QueryTokenElevation(tokenHandle);
            var (privileges, privilegesError) = QueryAllTokenPrivileges(tokenHandle);
            var backupState = QueryPrivilegeState(privileges, privilegesError, SeBackupPrivilegeName);
            var restoreState = QueryPrivilegeState(privileges, privilegesError, SeRestorePrivilegeName);

            return new Snapshot(
                TokenIsElevated: tokenElevated,
                IsPrivilegedProcess: isPrivileged,
                IntegrityLabel: integrity,
                SeBackupPrivilegeState: backupState,
                SeRestorePrivilegeState: restoreState,
                DiagnosticError: elevationError);
        }
        catch (Exception exception)
        {
            return new Snapshot(
                TokenIsElevated: null,
                IsPrivilegedProcess: isPrivileged,
                IntegrityLabel: integrity,
                SeBackupPrivilegeState: "Unknown",
                SeRestorePrivilegeState: "Unknown",
                DiagnosticError: $"{exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (tokenHandle != IntPtr.Zero)
            {
                _ = CloseHandle(tokenHandle);
            }
        }
    }

    internal static string FormatPrivilegeAttributes(uint attributes)
    {
        if ((attributes & SePrivilegeRemoved) != 0)
        {
            return "Removed";
        }

        if ((attributes & SePrivilegeEnabled) != 0)
        {
            return (attributes & SePrivilegeEnabledByDefault) != 0
                ? "Enabled (Default)"
                : "Enabled";
        }

        return "Disabled";
    }

    private static (bool? IsElevated, string? Error) QueryTokenElevation(IntPtr tokenHandle)
    {
        var buffer = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            if (!GetTokenInformation(tokenHandle, TokenElevationClass, buffer, sizeof(int), out _))
            {
                var err = Marshal.GetLastWin32Error();
                return (null, string.Create(CultureInfo.InvariantCulture, $"GetTokenInformation(TokenElevation) failed (Win32={err})"));
            }

            return (Marshal.ReadInt32(buffer) != 0, null);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static (Dictionary<(uint LowPart, int HighPart), uint>? Privileges, string? Error) QueryAllTokenPrivileges(IntPtr tokenHandle)
    {
        _ = GetTokenInformation(tokenHandle, TokenPrivilegesClass, IntPtr.Zero, 0, out var requiredLength);
        if (requiredLength < sizeof(uint))
        {
            var err = Marshal.GetLastWin32Error();
            return (null, string.Create(CultureInfo.InvariantCulture, $"GetTokenInformation(TokenPrivileges) length query failed (Win32={err})"));
        }

        var buffer = Marshal.AllocHGlobal(requiredLength);
        try
        {
            if (!GetTokenInformation(tokenHandle, TokenPrivilegesClass, buffer, requiredLength, out var returnedLength))
            {
                var err = Marshal.GetLastWin32Error();
                return (null, string.Create(CultureInfo.InvariantCulture, $"GetTokenInformation(TokenPrivileges) read failed (Win32={err})"));
            }

            var effectiveLength = returnedLength > 0 ? Math.Min(returnedLength, requiredLength) : requiredLength;
            var count = Marshal.ReadInt32(buffer);
            const int HeaderSize = 4;
            const int EntrySize = 12;
            if (count < 0 || effectiveLength < HeaderSize || (effectiveLength - HeaderSize) / EntrySize < count)
            {
                return (null, string.Create(CultureInfo.InvariantCulture, $"Invalid TOKEN_PRIVILEGES buffer (count={count}, length={effectiveLength})"));
            }

            var map = new Dictionary<(uint LowPart, int HighPart), uint>(count);
            for (var i = 0; i < count; i++)
            {
                var offset = HeaderSize + (i * EntrySize);
                var lowPart = unchecked((uint)Marshal.ReadInt32(buffer, offset));
                var highPart = Marshal.ReadInt32(buffer, offset + 4);
                var attributes = unchecked((uint)Marshal.ReadInt32(buffer, offset + 8));
                map[(lowPart, highPart)] = attributes;
            }

            return (map, null);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string QueryPrivilegeState(
        IReadOnlyDictionary<(uint LowPart, int HighPart), uint>? tokenPrivileges,
        string? tokenPrivilegesError,
        string privilegeName)
    {
        if (tokenPrivileges is null)
        {
            return $"Unknown ({tokenPrivilegesError ?? "token privileges unavailable"})";
        }

        if (!LookupPrivilegeValueW(null, privilegeName, out var luid))
        {
            var err = Marshal.GetLastWin32Error();
            return string.Create(CultureInfo.InvariantCulture, $"Unknown (LookupPrivilegeValueW failed, Win32={err})");
        }

        return tokenPrivileges.TryGetValue((luid.LowPart, luid.HighPart), out var attributes)
            ? FormatPrivilegeAttributes(attributes)
            : "NotPresent";
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(
        [MarshalAs(UnmanagedType.LPWStr)] string? lpSystemName,
        [MarshalAs(UnmanagedType.LPWStr)] string lpName,
        out Luid lpLuid);
}
