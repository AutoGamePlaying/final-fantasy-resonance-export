using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using FfrExport.Gui.Core;
using Xunit;

namespace FfrExport.Tests;

public sealed class LowIntegrityDiagnosticsAndRepairTests
{
    [Fact]
    public void IntegrityLabelSupport_AnalyzesAncestorOriginDirectFileReadFailureAndNotLow()
    {
        using var langScope = Localization.UseLanguageScope("zh-Hans");

        const string userProfile = @"C:\Users\Alice";
        const string localLow = @"C:\Users\Alice\AppData\LocalLow";

        // 1. Inherited Low IL from Downloads folder -> finds first non-inherited Low directory; repair targets bin/ only.
        const string dlOrigin = @"C:\Users\Alice\Downloads\Extracted";
        const string dlBin = @"C:\Users\Alice\Downloads\Extracted\final-fantasy-resonance-export\bin";
        const string dlExe = @"C:\Users\Alice\Downloads\Extracted\final-fantasy-resonance-export\bin\ffr-export-gui.exe";
        var dlChain = new[]
        {
            new PathMandatoryLabel(dlExe, false, true, true, ProcessIntegrityLevel.Low, ProcessIntegritySupport.SecurityMandatoryLowRid, true),
            new PathMandatoryLabel(dlBin, true, true, true, ProcessIntegrityLevel.Low, ProcessIntegritySupport.SecurityMandatoryLowRid, true),
            new PathMandatoryLabel(@"C:\Users\Alice\Downloads\Extracted\final-fantasy-resonance-export", true, true, true, ProcessIntegrityLevel.Low, ProcessIntegritySupport.SecurityMandatoryLowRid, true),
            new PathMandatoryLabel(dlOrigin, true, true, true, ProcessIntegrityLevel.Low, ProcessIntegritySupport.SecurityMandatoryLowRid, false),
            new PathMandatoryLabel(@"C:\Users\Alice\Downloads", true, true, false, ProcessIntegrityLevel.Medium, null, false),
        };

        var dlReport = IntegrityLabelSupport.AnalyzeLabelChain(
            executablePath: dlExe,
            chain: dlChain,
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);
        Assert.Equal(IntegrityLabelOriginKind.AncestorDirectory, dlReport.Kind);
        Assert.Equal(dlOrigin, dlReport.OriginPath);
        Assert.False(dlReport.IsOriginUnderLocalAppDataLow);
        Assert.True(dlReport.RepairPlan.CanOfferRepair);
        Assert.Equal(dlBin, dlReport.RepairPlan.TargetDirectory);
        Assert.Equal(
            $@"icacls ""{dlBin}"" /setintegritylevel ""(OI)(CI)M"" /T /C",
            dlReport.RepairPlan.PowerShellCommand);
        Assert.Equal(
            [dlBin, "/setintegritylevel", "(OI)(CI)M", "/T", "/C"],
            dlReport.RepairPlan.IcaclsArguments);

        // 2. Inherited Low IL from AppData\LocalLow -> flags IsOriginUnderLocalAppDataLow and targets bin/ (never LocalLow itself).
        const string llBin = @"C:\Users\Alice\AppData\LocalLow\final-fantasy-resonance-export\bin";
        const string llExe = @"C:\Users\Alice\AppData\LocalLow\final-fantasy-resonance-export\bin\ffr-export-gui.exe";
        var llReport = IntegrityLabelSupport.InspectExecutableOrigin(
            executablePath: llExe,
            executablePathIsDirectoryOverride: false,
            isWindowsOverride: true,
            labelReaderOverride: (path, isDir) => path switch
            {
                llExe => new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                llBin => new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                @"C:\Users\Alice\AppData\LocalLow\final-fantasy-resonance-export" => new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                localLow => new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, false),
                _ => new PathMandatoryLabel(path, isDir, true, false, ProcessIntegrityLevel.Medium, null, false),
            },
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);
        Assert.Equal(IntegrityLabelOriginKind.AncestorDirectory, llReport.Kind);
        Assert.Equal(localLow, llReport.OriginPath);
        Assert.True(llReport.IsOriginUnderLocalAppDataLow);
        Assert.True(llReport.RepairPlan.CanOfferRepair);
        Assert.Equal(llBin, llReport.RepairPlan.TargetDirectory);
        // Stops walking right after finding the first non-inherited Low ancestor (4 entries, does not inspect AppData or C:\).
        Assert.Equal(4, llReport.InspectedChain.Count);

        // 3. Non-bin layout (exe directly in app folder) -> repair targets exe's own directory.
        const string flatDir = @"D:\Tools\FFR Export";
        const string flatExe = @"D:\Tools\FFR Export\ffr-export-gui.exe";
        var flatPlan = IntegrityLabelSupport.BuildRepairPlan(
            flatExe,
            executablePathIsDirectory: false,
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);
        Assert.True(flatPlan.CanOfferRepair);
        Assert.Equal(flatDir, flatPlan.TargetDirectory);

        // 4. Explicit (non-inherited) Low IL directly on executable file -> ExecutableDirect.
        var directReport = IntegrityLabelSupport.InspectExecutableOrigin(
            executablePath: flatExe,
            executablePathIsDirectoryOverride: false,
            isWindowsOverride: true,
            labelReaderOverride: (path, isDir) => new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, false),
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);
        Assert.Equal(IntegrityLabelOriginKind.ExecutableDirect, directReport.Kind);
        Assert.Equal(flatExe, directReport.OriginPath);
        Assert.Single(directReport.InspectedChain);

        // 5. Exe itself is Medium (no Low label) -> ExecutableNotLow, never guesses.
        var notLowReport = IntegrityLabelSupport.InspectExecutableOrigin(
            executablePath: flatExe,
            executablePathIsDirectoryOverride: false,
            isWindowsOverride: true,
            labelReaderOverride: (path, isDir) => new PathMandatoryLabel(path, isDir, true, false, ProcessIntegrityLevel.Medium, null, false),
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);
        Assert.Equal(IntegrityLabelOriginKind.ExecutableNotLow, notLowReport.Kind);
        Assert.Null(notLowReport.OriginPath);
        Assert.Contains("未带低完整性标记", IntegrityLabelSupport.FormatCauseSentence(notLowReport), StringComparison.Ordinal);

        // 6. Ancestor directory read failure (e.g. Win32=5 Access Denied) -> ReadFailed, never guesses.
        var readFailReport = IntegrityLabelSupport.InspectExecutableOrigin(
            executablePath: dlExe,
            executablePathIsDirectoryOverride: false,
            isWindowsOverride: true,
            labelReaderOverride: (path, isDir) => path == dlOrigin
                ? new PathMandatoryLabel(path, isDir, false, false, ProcessIntegrityLevel.Unknown, null, false, Win32ErrorCode: 5, ReadError: "Access is denied")
                : new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);
        Assert.Equal(IntegrityLabelOriginKind.ReadFailed, readFailReport.Kind);
        Assert.Equal(dlOrigin, readFailReport.FailedPath);
        Assert.Equal(5, readFailReport.Win32ErrorCode);
        Assert.Contains("无法读取", IntegrityLabelSupport.FormatCauseSentence(readFailReport), StringComparison.Ordinal);
        Assert.Contains(dlOrigin, IntegrityLabelSupport.FormatCauseSentence(readFailReport), StringComparison.Ordinal);

        // 7. All ancestors readable up to root without non-inherited Low -> OriginNotFound, never guesses.
        var notFoundReport = IntegrityLabelSupport.InspectExecutableOrigin(
            executablePath: flatExe,
            executablePathIsDirectoryOverride: false,
            isWindowsOverride: true,
            labelReaderOverride: (path, isDir) => path == flatExe
                ? new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, true)
                : new PathMandatoryLabel(path, isDir, true, false, ProcessIntegrityLevel.Medium, null, false),
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);
        Assert.Equal(IntegrityLabelOriginKind.OriginNotFound, notFoundReport.Kind);
        Assert.Null(notFoundReport.OriginPath);

        // 8. Protected directories (drive root, Windows, UserProfile, AppData\LocalLow itself) are refused for recursive icacls.
        foreach (var protectedDir in new[]
        {
            @"C:\",
            @"C:\Windows",
            @"C:\Windows\System32",
            @"C:\Program Files",
            userProfile,
            @"C:\Users\Alice\AppData",
            localLow,
        })
        {
            Assert.True(
                IntegrityLabelSupport.IsProtectedRepairDirectory(
                    protectedDir,
                    isWindowsOverride: true,
                    userProfileOverride: userProfile,
                    localAppDataLowOverride: localLow),
                $"Expected protected directory to be refused: {protectedDir}");
        }

        // Exe dropped directly inside LocalLow -> repair plan refuses recursive icacls on LocalLow itself.
        var directInLocalLowPlan = IntegrityLabelSupport.BuildRepairPlan(
            @"C:\Users\Alice\AppData\LocalLow\ffr-export-gui.exe",
            executablePathIsDirectory: false,
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);
        Assert.False(directInLocalLowPlan.CanOfferRepair);
        Assert.False(directInLocalLowPlan.IsTargetSafe);
        Assert.False(string.IsNullOrWhiteSpace(directInLocalLowPlan.UnsafeTargetReason));

        // 9. SelectBestMandatoryLabelAce prioritizes non-inherited Low ACE on directories and ignores INHERIT_ONLY on files.
        var ioLowAce = new ParsedMandatoryLabelAce(
            ProcessIntegrityLevel.Low,
            0x1000,
            IntegrityLabelSupport.ObjectInheritAceFlag | IntegrityLabelSupport.ContainerInheritAceFlag | IntegrityLabelSupport.InheritOnlyAceFlag,
            0x1);
        var effectiveMediumAce = new ParsedMandatoryLabelAce(
            ProcessIntegrityLevel.Medium,
            0x2000,
            IntegrityLabelSupport.InheritedAceFlag,
            0x1);
        var chosenForDir = IntegrityLabelSupport.SelectBestMandatoryLabelAce([effectiveMediumAce, ioLowAce], isDirectory: true);
        Assert.True(chosenForDir.HasValue);
        Assert.Equal(ProcessIntegrityLevel.Low, chosenForDir.Value.Level);
        Assert.False(chosenForDir.Value.IsInherited);

        var chosenForFile = IntegrityLabelSupport.SelectBestMandatoryLabelAce([ioLowAce, effectiveMediumAce], isDirectory: false);
        Assert.True(chosenForFile.HasValue);
        Assert.Equal(ProcessIntegrityLevel.Medium, chosenForFile.Value.Level);
    }

    [Fact]
    public void BuildPowerShellRepairCommand_QuotesSpacesChineseTrailingSlashAndPowerShellMetaChars()
    {
        // Standard path
        Assert.Equal(
            @"icacls ""D:\Tools\ffr\bin"" /setintegritylevel ""(OI)(CI)M"" /T /C",
            IntegrityLabelSupport.BuildPowerShellRepairCommand(@"D:\Tools\ffr\bin"));

        // Spaces and Chinese characters
        Assert.Equal(
            @"icacls ""C:\Users\测试 用户\下载目录\共鸣 导出\bin"" /setintegritylevel ""(OI)(CI)M"" /T /C",
            IntegrityLabelSupport.BuildPowerShellRepairCommand(@"C:\Users\测试 用户\下载目录\共鸣 导出\bin"));

        // Trailing separator must be trimmed so icacls never sees a trailing \" escape
        Assert.Equal(
            @"icacls ""C:\Users\测试 用户\ffr\bin"" /setintegritylevel ""(OI)(CI)M"" /T /C",
            IntegrityLabelSupport.BuildPowerShellRepairCommand(@"C:\Users\测试 用户\ffr\bin\"));

        // PowerShell double-quoted metacharacters ($ and `) are escaped for PowerShell, while raw icacls args remain literal
        const string dollarDir = @"C:\Users\Alice\foo$bar\baz`qux\bin";
        Assert.Equal(
            "icacls \"C:\\Users\\Alice\\foo`$bar\\baz``qux\\bin\" /setintegritylevel \"(OI)(CI)M\" /T /C",
            IntegrityLabelSupport.BuildPowerShellRepairCommand(dollarDir));
        Assert.Equal(
            [dollarDir, "/setintegritylevel", "(OI)(CI)M", "/T", "/C"],
            IntegrityLabelSupport.BuildIcaclsRepairArguments(dollarDir));
    }

    [Fact]
    public async Task LowIntegrityBannerAndElevatedRepair_LocalizeAllLanguagesAndHandleUacCancel()
    {
        const string userProfile = @"C:\Users\Alice";
        const string localLow = @"C:\Users\Alice\AppData\LocalLow";
        const string downloadsOrigin = @"C:\Users\Alice\Downloads\Game Tools";
        const string dlBin = @"C:\Users\Alice\Downloads\Game Tools\final-fantasy-resonance-export\bin";
        const string dlExe = @"C:\Users\Alice\Downloads\Game Tools\final-fantasy-resonance-export\bin\ffr-export-gui.exe";
        const string llBin = @"C:\Users\Alice\AppData\LocalLow\final-fantasy-resonance-export\bin";
        const string llExe = @"C:\Users\Alice\AppData\LocalLow\final-fantasy-resonance-export\bin\ffr-export-gui.exe";

        var lowIl = ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Low);

        var dlOriginReport = IntegrityLabelSupport.AnalyzeLabelChain(
            dlExe,
            [
                new PathMandatoryLabel(dlExe, false, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(dlBin, true, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(downloadsOrigin, true, true, true, ProcessIntegrityLevel.Low, 0x1000, false),
            ],
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);

        var llOriginReport = IntegrityLabelSupport.AnalyzeLabelChain(
            llExe,
            [
                new PathMandatoryLabel(llExe, false, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(llBin, true, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(localLow, true, true, true, ProcessIntegrityLevel.Low, 0x1000, false),
            ],
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);

        var baseResolution = new AgpRootResolution(
            Success: true,
            AgpRoot: @"C:\Users\Alice\AppData\LocalLow\.agp",
            Source: AgpRootSource.LocalAppDataLow,
            Integrity: lowIl,
            UsedFallback: true,
            FallbackReason: null,
            PrimaryFailureReason: "Access denied",
            Failures: [],
            ErrorMessage: null,
            IsWindowsContext: true,
            LabelOrigin: dlOriginReport);

        // 1. Banner text across en / zh-Hans / ja: names the exact origin directory, omits LocalLow move tip when not under LocalLow,
        //    and includes %USERPROFILE%\.agp\final-fantasy-resonance-export\bin\ move tip when origin IS under AppData\LocalLow.
        foreach (var (lang, expectedOriginSnippet, expectedCopyBtn, expectedAdminBtn) in new[]
        {
            ("en", $"comes from \"{downloadsOrigin}\"", "Copy Fix Command", "Fix as Administrator"),
            ("zh-Hans", $"程序文件的低完整性标记来自“{downloadsOrigin}”", "复制修复命令", "以管理员身份修复"),
            ("ja", $"「{downloadsOrigin}」から継承", "修復コマンドをコピー", "管理者として修復"),
        })
        {
            using var scope = Localization.UseLanguageScope(lang);
            var bannerDl = AgpPaths.FormatGuiBannerMessage(baseResolution);
            Assert.NotNull(bannerDl);
            Assert.Contains(expectedOriginSnippet, bannerDl, StringComparison.Ordinal);
            Assert.Contains(expectedCopyBtn, bannerDl, StringComparison.Ordinal);
            Assert.Contains(expectedAdminBtn, bannerDl, StringComparison.Ordinal);
            Assert.DoesNotContain(IntegrityLabelSupport.RecommendedMoveTargetDisplay, bannerDl, StringComparison.Ordinal);

            var bannerLl = AgpPaths.FormatGuiBannerMessage(baseResolution with { LabelOrigin = llOriginReport });
            Assert.NotNull(bannerLl);
            Assert.Contains(localLow, bannerLl, StringComparison.Ordinal);
            Assert.Contains(IntegrityLabelSupport.RecommendedMoveTargetDisplay, bannerLl, StringComparison.Ordinal);

            var copyMsg = LowIntegrityRepair.FormatCopyConfirmationMessage(llOriginReport.RepairPlan, llOriginReport);
            Assert.Contains(llOriginReport.RepairPlan.PowerShellCommand!, copyMsg, StringComparison.Ordinal);
            Assert.Contains(IntegrityLabelSupport.RecommendedMoveTargetDisplay, copyMsg, StringComparison.Ordinal);
        }

        // 2. Elevated repair ProcessStartInfo uses ShellExecute + runas and targets ONLY bin/ (never origin).
        var startInfo = LowIntegrityRepair.CreateElevatedRepairStartInfo(
            llBin,
            icaclsExecutableOverride: @"C:\Windows\System32\icacls.exe",
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);
        Assert.Equal(@"C:\Windows\System32\icacls.exe", startInfo.FileName);
        Assert.True(startInfo.UseShellExecute);
        Assert.Equal("runas", startInfo.Verb);
        Assert.Equal(ProcessWindowStyle.Hidden, startInfo.WindowStyle);
        Assert.Equal([llBin, "/setintegritylevel", "(OI)(CI)M", "/T", "/C"], startInfo.ArgumentList);

        // Protected LocalLow directory itself is refused even if called directly.
        Assert.Throws<InvalidOperationException>(() =>
            LowIntegrityRepair.CreateElevatedRepairStartInfo(
                localLow,
                isWindowsOverride: true,
                userProfileOverride: userProfile,
                localAppDataLowOverride: localLow));

        // 3. Simulated elevated run: exit 0 -> success prompt to reopen; Win32 ERROR_CANCELLED (1223) -> 41a cancellation flow; non-zero -> error.
        using (Localization.UseLanguageScope("zh-Hans"))
        {
            var okRes = await LowIntegrityRepair.RunElevatedRepairAsync(
                llOriginReport.RepairPlan,
                processRunnerOverride: si =>
                {
                    Assert.Equal("runas", si.Verb);
                    Assert.Equal(llBin, si.ArgumentList[0]);
                    return Task.FromResult(0);
                },
                icaclsExecutableOverride: @"C:\Windows\System32\icacls.exe",
                isWindowsOverride: true);
            Assert.False(okRes.UacCancelled);
            Assert.Equal(0, okRes.ExitCode);
            Assert.Null(okRes.LaunchError);
            var okMsg = LowIntegrityRepair.FormatElevatedResultMessage(okRes, llOriginReport);
            Assert.Contains("重新打开本程序", okMsg, StringComparison.Ordinal);
            Assert.Contains(IntegrityLabelSupport.RecommendedMoveTargetDisplay, okMsg, StringComparison.Ordinal);

            var uacCancelRes = await LowIntegrityRepair.RunElevatedRepairAsync(
                dlOriginReport.RepairPlan,
                processRunnerOverride: _ => throw new Win32Exception(LowIntegrityRepair.ErrorCancelled, "Canceled by user"),
                icaclsExecutableOverride: @"C:\Windows\System32\icacls.exe",
                isWindowsOverride: true);
            Assert.True(uacCancelRes.UacCancelled);
            Assert.Null(uacCancelRes.ExitCode);
            Assert.Null(uacCancelRes.LaunchError);
            var cancelMsg = LowIntegrityRepair.FormatElevatedResultMessage(uacCancelRes, dlOriginReport);
            Assert.Contains("已取消，没有做任何更改", cancelMsg, StringComparison.Ordinal);

            var failExitRes = await LowIntegrityRepair.RunElevatedRepairAsync(
                dlOriginReport.RepairPlan,
                processRunnerOverride: _ => Task.FromResult(5),
                icaclsExecutableOverride: @"C:\Windows\System32\icacls.exe",
                isWindowsOverride: true);
            Assert.False(failExitRes.UacCancelled);
            Assert.Equal(5, failExitRes.ExitCode);
            Assert.Contains("5", LowIntegrityRepair.FormatElevatedResultMessage(failExitRes, dlOriginReport), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DoctorCommand_ReportsIntegrityOriginRepairCommandPendingLocalLowAndSubprocessSmoke()
    {
        using var workspace = new TempWorkspace("ffr-doctor-test");
        var fakeUserProfile = Path.Combine(workspace.Root, "UserProfile");
        var fakeLocalLow = Path.Combine(fakeUserProfile, "AppData", "LocalLow");
        var pendingFallbackToolDir = Path.Combine(fakeLocalLow, ".agp", AgpPaths.ToolFolderName);
        Directory.CreateDirectory(Path.Combine(pendingFallbackToolDir, "usmap"));
        File.WriteAllText(Path.Combine(pendingFallbackToolDir, "usmap", "FFRS.usmap"), "dummy", Encoding.UTF8);

        // 1. Low IL with inherited label from AppData\LocalLow prints level, exe label, origin dir, chain, repair cmd, and move suggestion.
        const string llBin = @"C:\Users\测试\AppData\LocalLow\final-fantasy-resonance-export\bin";
        const string llExe = @"C:\Users\测试\AppData\LocalLow\final-fantasy-resonance-export\bin\ffr-export.exe";
        const string llOrigin = @"C:\Users\测试\AppData\LocalLow";

        foreach (var (lang, expectedMoveSnippet) in new[]
        {
            ("en", IntegrityLabelSupport.RecommendedMoveTargetDisplay),
            ("zh-Hans", IntegrityLabelSupport.RecommendedMoveTargetDisplay),
            ("ja", IntegrityLabelSupport.RecommendedMoveTargetDisplay),
        })
        {
            using var scope = Localization.UseLanguageScope(lang);
            var writer = new StringWriter();
            var exitCode = DoctorCommand.Run(
                ["--agp-home", workspace.AgpHomeDir],
                outputOverride: writer,
                isWindowsOverride: true,
                integrityOverride: ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Low),
                currentExecutableOverride: llExe,
                currentExecutableIsDirectoryOverride: false,
                labelReaderOverride: (path, isDir) => path switch
                {
                    llExe => new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                    llBin => new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                    @"C:\Users\测试\AppData\LocalLow\final-fantasy-resonance-export" => new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                    llOrigin => new PathMandatoryLabel(path, isDir, true, true, ProcessIntegrityLevel.Low, 0x1000, false),
                    _ => new PathMandatoryLabel(path, isDir, true, false, ProcessIntegrityLevel.Medium, null, false),
                },
                userProfileOverride: @"C:\Users\测试",
                localAppDataLowOverride: llOrigin);
            Assert.Equal(0, exitCode);
            var output = writer.ToString();
            Assert.Contains("=== ffr-export doctor ===", output, StringComparison.Ordinal);
            Assert.Contains("Low (0x1000)", output, StringComparison.Ordinal);
            Assert.Contains(llExe, output, StringComparison.Ordinal);
            Assert.Contains(llOrigin, output, StringComparison.Ordinal);
            Assert.Contains($@"icacls ""{llBin}"" /setintegritylevel ""(OI)(CI)M"" /T /C", output, StringComparison.Ordinal);
            Assert.Contains(expectedMoveSnippet, output, StringComparison.Ordinal);
        }

        // 2. Normal Medium IL with pending LocalLow\.agp data reports normal status + pending fallback path.
        using (Localization.UseLanguageScope("en"))
        {
            var writer = new StringWriter();
            var exitCode = DoctorCommand.Run(
                [],
                outputOverride: writer,
                isWindowsOverride: true,
                integrityOverride: ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Medium),
                currentExecutableOverride: @"D:\Tools\ffr\bin\ffr-export.exe",
                currentExecutableIsDirectoryOverride: false,
                labelReaderOverride: (path, isDir) => new PathMandatoryLabel(path, isDir, true, false, ProcessIntegrityLevel.Medium, null, false),
                userProfileOverride: fakeUserProfile,
                localAppDataLowOverride: fakeLocalLow);
            Assert.Equal(0, exitCode);
            var output = writer.ToString();
            Assert.Contains("no integrity repair needed", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(pendingFallbackToolDir, output, StringComparison.Ordinal);
            Assert.DoesNotContain("/setintegritylevel", output, StringComparison.Ordinal);
        }

        // 3. Real CLI subprocess smoke checks (--help mentions doctor, doctor succeeds, invalid flag returns 2).
        var help = await TestHarness.RunCliAsync(["--lang", "en", "--help"], agpHome: workspace.AgpHomeDir);
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("doctor", help.Stdout, StringComparison.Ordinal);

        var cliDoctor = await TestHarness.RunCliAsync(
            ["--lang", "en", "doctor", "--agp-home", workspace.AgpHomeDir],
            agpHome: workspace.AgpHomeDir);
        Assert.True(cliDoctor.ExitCode == 0, $"stdout:\n{cliDoctor.Stdout}\nstderr:\n{cliDoctor.Stderr}");
        Assert.Contains("=== ffr-export doctor ===", cliDoctor.Stdout, StringComparison.Ordinal);
        Assert.Contains("Process integrity level:", cliDoctor.Stdout, StringComparison.Ordinal);

        var badArg = await TestHarness.RunCliAsync(["--lang", "en", "doctor", "--unknown-flag"], agpHome: workspace.AgpHomeDir);
        Assert.Equal(2, badArg.ExitCode);
    }

    [SkippableFact]
    public void WindowsRealIcacls_DetectsInheritedLowOriginAndRepairsOnlyProgramDirWithoutAdmin()
    {
        if (!OperatingSystem.IsWindows())
        {
            TestSkip.Skip(
                "Real Windows GetNamedSecurityInfoW + icacls mandatory integrity label test runs only on Windows; "
                + "cross-platform origin tracing and command generation are verified on Linux.");
        }

        using var workspace = new TempWorkspace("ffr-win-il-origin");
        // Include spaces and Chinese characters to verify real Windows Unicode + quoting handling end-to-end.
        var parentDir = Path.Combine(workspace.Root, "低完整性 来源目录");
        var appDir = Path.Combine(parentDir, AgpPaths.ToolFolderName);
        var binDir = Path.Combine(appDir, AgpPaths.BinSubfolderName);
        var sampleExe = Path.Combine(binDir, "sample-app.exe");
        var directFile = Path.Combine(workspace.Root, "direct-low.exe");
        var normalFile = Path.Combine(workspace.Root, "normal-medium.exe");

        Directory.CreateDirectory(parentDir);

        try
        {
            // 1. Stamp parent directory with Low IL + (OI)(CI) inheritance (allowed for standard users without admin).
            var (setLowExit, setLowOut, setLowErr) = RunIcacls([parentDir, "/setintegritylevel", "(OI)(CI)L"]);
            Assert.True(setLowExit == 0, $"icacls set Low failed (exit {setLowExit})\nstdout: {setLowOut}\nstderr: {setLowErr}");

            // Create child directories and file AFTER stamping parent so NTFS inheritance applies automatically.
            Directory.CreateDirectory(binDir);
            File.WriteAllBytes(sampleExe, [0x4D, 0x5A]);

            var exeLabel = IntegrityLabelSupport.ReadWindowsMandatoryLabel(sampleExe, isDirectory: false);
            Assert.True(exeLabel.ReadSucceeded, exeLabel.ReadError);
            Assert.True(exeLabel.HasLabel);
            Assert.Equal(ProcessIntegrityLevel.Low, exeLabel.Level);
            Assert.True(exeLabel.IsInherited, $"Expected inherited Low label on {sampleExe}, got flags=0x{exeLabel.RawAceFlags:X2}");

            var binLabel = IntegrityLabelSupport.ReadWindowsMandatoryLabel(binDir, isDirectory: true);
            Assert.True(binLabel.ReadSucceeded, binLabel.ReadError);
            Assert.True(binLabel.HasLabel);
            Assert.Equal(ProcessIntegrityLevel.Low, binLabel.Level);
            Assert.True(binLabel.IsInherited, $"Expected inherited Low label on {binDir}, got flags=0x{binLabel.RawAceFlags:X2}");

            var parentLabel = IntegrityLabelSupport.ReadWindowsMandatoryLabel(parentDir, isDirectory: true);
            Assert.True(parentLabel.ReadSucceeded, parentLabel.ReadError);
            Assert.True(parentLabel.HasLabel);
            Assert.Equal(ProcessIntegrityLevel.Low, parentLabel.Level);
            Assert.False(parentLabel.IsInherited, $"Expected explicit (non-inherited) Low label on {parentDir}, got flags=0x{parentLabel.RawAceFlags:X2}");

            // 2. InspectExecutableOrigin traces inherited exe -> bin -> app -> parentDir (source).
            var originReport = IntegrityLabelSupport.InspectExecutableOrigin(sampleExe);
            Assert.Equal(IntegrityLabelOriginKind.AncestorDirectory, originReport.Kind);
            Assert.Equal(parentDir, originReport.OriginPath, StringComparer.OrdinalIgnoreCase);
            Assert.True(originReport.RepairPlan.CanOfferRepair);
            Assert.Equal(binDir, originReport.RepairPlan.TargetDirectory, StringComparer.OrdinalIgnoreCase);

            // 3. Execute the generated icacls repair arguments on binDir ONLY (no admin required from Medium IL process).
            var (repairExit, repairOut, repairErr) = RunIcacls(originReport.RepairPlan.IcaclsArguments);
            Assert.True(repairExit == 0, $"icacls repair failed (exit {repairExit})\nstdout: {repairOut}\nstderr: {repairErr}");

            // sampleExe is now Medium while parentDir STILL retains its explicit Low label (repair never touched parentDir).
            var repairedExeLabel = IntegrityLabelSupport.ReadWindowsMandatoryLabel(sampleExe, isDirectory: false);
            Assert.True(repairedExeLabel.ReadSucceeded, repairedExeLabel.ReadError);
            Assert.Equal(ProcessIntegrityLevel.Medium, repairedExeLabel.Level);
            Assert.False(repairedExeLabel.IsLowOrUntrusted);

            var parentAfterRepair = IntegrityLabelSupport.ReadWindowsMandatoryLabel(parentDir, isDirectory: true);
            Assert.True(parentAfterRepair.ReadSucceeded, parentAfterRepair.ReadError);
            Assert.Equal(ProcessIntegrityLevel.Low, parentAfterRepair.Level);
            Assert.False(parentAfterRepair.IsInherited);

            // 4. Direct non-inherited Low on a file -> ExecutableDirect.
            File.WriteAllBytes(directFile, [0x4D, 0x5A]);
            var (directExit, directOut, directErr) = RunIcacls([directFile, "/setintegritylevel", "L"]);
            Assert.True(directExit == 0, $"icacls direct Low failed (exit {directExit})\nstdout: {directOut}\nstderr: {directErr}");
            var directOrigin = IntegrityLabelSupport.InspectExecutableOrigin(directFile);
            Assert.Equal(IntegrityLabelOriginKind.ExecutableDirect, directOrigin.Kind);
            Assert.Equal(directFile, directOrigin.OriginPath, StringComparer.OrdinalIgnoreCase);

            // 5. Normal file without Low label -> ExecutableNotLow.
            File.WriteAllBytes(normalFile, [0x4D, 0x5A]);
            var normalOrigin = IntegrityLabelSupport.InspectExecutableOrigin(normalFile);
            Assert.Equal(IntegrityLabelOriginKind.ExecutableNotLow, normalOrigin.Kind);
            Assert.Null(normalOrigin.OriginPath);
        }
        finally
        {
            // Restore Medium integrity so temp cleanup succeeds cleanly.
            if (Directory.Exists(parentDir))
            {
                _ = RunIcacls([parentDir, "/setintegritylevel", "(OI)(CI)M", "/T", "/C"]);
            }

            if (File.Exists(directFile))
            {
                _ = RunIcacls([directFile, "/setintegritylevel", "M"]);
            }
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunIcacls(IReadOnlyList<string> arguments)
    {
        var icaclsPath = LowIntegrityRepair.ResolveIcaclsExecutablePath();
        var startInfo = new ProcessStartInfo
        {
            FileName = icaclsPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start {icaclsPath}");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }
}
