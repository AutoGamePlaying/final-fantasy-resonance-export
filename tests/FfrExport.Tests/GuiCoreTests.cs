using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FfrExport.Gui.Core;
using Xunit;

namespace FfrExport.Tests;

public sealed class GuiCoreTests
{
    [Fact]
    public void GameScanner_DiscoversSteamGamesAndValidatesManualDirectory()
    {
        using var workspace = new TempWorkspace("ffr-gui-scanner");

        var steamRoot = Path.Combine(workspace.Root, "Steam");
        var steamappsDir = Path.Combine(steamRoot, "steamapps");
        var gameDir = Path.Combine(steamappsDir, "common", "FINAL FANTASY RESONANCE");
        var paksDir = Path.Combine(gameDir, "FFRS", "Content", "Paks");
        var win64Dir = Path.Combine(gameDir, "FFRS", "Binaries", "Win64");
        Directory.CreateDirectory(paksDir);
        Directory.CreateDirectory(win64Dir);
        File.WriteAllBytes(Path.Combine(win64Dir, "FFRS-Win64-Shipping.exe"), [0x4D, 0x5A]);

        File.WriteAllText(
            Path.Combine(steamappsDir, "appmanifest_3259780.acf"),
            """
            "AppState"
            {
            	"appid"		"3259780"
            	"name"		"FINAL FANTASY RESONANCE"
            	"installdir"		"FINAL FANTASY RESONANCE"
            	"buildid"		"24250053"
            }
            """,
            Encoding.UTF8);

        var discovered = GameScanner.ScanSteamGamesInRoots([steamRoot]);
        var entry = Assert.Single(discovered);
        Assert.Equal("ffr", entry.GameCode);
        Assert.Equal("FINAL FANTASY RESONANCE", entry.DisplayName);
        Assert.Equal("24250053", entry.SteamBuildId);
        Assert.Equal(PathSupport.TrimTrailingSeparators(Path.GetFullPath(gameDir)), entry.GameDirectory);
        Assert.False(entry.IsManual);

        // Manual validation accepts quoted paths and reads steamapps manifest buildid.
        var manualOk = GameScanner.ValidateManualGameDirectory($"  \"{gameDir}\"  ");
        Assert.True(manualOk.IsValid);
        Assert.NotNull(manualOk.Entry);
        Assert.True(manualOk.Entry.IsManual);
        Assert.Equal("24250053", manualOk.Entry.SteamBuildId);

        // Missing executable is rejected with a clear Chinese error.
        var missingExeDir = Path.Combine(workspace.Root, "BrokenGame");
        Directory.CreateDirectory(Path.Combine(missingExeDir, "FFRS", "Content", "Paks"));
        var missingExe = GameScanner.ValidateManualGameDirectory(missingExeDir);
        Assert.False(missingExe.IsValid);
        Assert.Contains("FFRS-Win64-Shipping.exe", missingExe.ErrorMessage, StringComparison.Ordinal);

        // Missing Paks directory is rejected.
        var emptyDir = Path.Combine(workspace.Root, "NotAGame");
        Directory.CreateDirectory(emptyDir);
        var missingPaks = GameScanner.ValidateManualGameDirectory(emptyDir);
        Assert.False(missingPaks.IsValid);
        Assert.Contains("FFRS/Content/Paks", missingPaks.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void MappingDiscovery_FollowsUe4ssThenWin64PriorityAndPicksNewestUsmap()
    {
        using var langScope = Localization.UseLanguageScope("zh-Hans");
        using var workspace = new TempWorkspace("ffr-gui-mappings");

        var gameDir = Path.Combine(workspace.Root, "Game");
        var win64Dir = Path.Combine(gameDir, "FFRS", "Binaries", "Win64");
        var ue4ssDir = Path.Combine(win64Dir, "ue4ss");
        Directory.CreateDirectory(ue4ssDir);

        var emptyAgpUsmapDir = Path.Combine(workspace.AgpHomeDir, AgpPaths.ToolFolderName, "usmap");

        // 1. None found -> Chinese one-click guidance
        var emptyResult = MappingDiscovery.DiscoverUsmap(gameDir, agpUsmapDirectoryOverride: emptyAgpUsmapDir);
        Assert.Null(emptyResult.Selected);
        Assert.Empty(emptyResult.Candidates);
        Assert.Contains("一键获取 .usmap", emptyResult.NotFoundGuidance, StringComparison.Ordinal);

        // 2. Only Win64 has .usmap -> fallback finds newest in Win64
        var win64Old = Path.Combine(win64Dir, "old.usmap");
        var win64New = Path.Combine(win64Dir, "new.usmap");
        File.WriteAllBytes(win64Old, [1]);
        File.WriteAllBytes(win64New, [2]);
        File.SetLastWriteTimeUtc(win64Old, new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(win64New, new DateTime(2026, 11, 24, 12, 30, 0, DateTimeKind.Utc));

        var win64Result = MappingDiscovery.DiscoverUsmap(gameDir, agpUsmapDirectoryOverride: emptyAgpUsmapDir);
        Assert.NotNull(win64Result.Selected);
        Assert.Equal("new.usmap", win64Result.Selected.FileName);
        Assert.Equal("Win64", win64Result.Selected.SourceLabel);
        Assert.Equal(2, win64Result.Candidates.Count);

        // 3. Once ue4ss/ has .usmap files, ue4ss/ takes priority over Win64 and picks the newest inside ue4ss/.
        var ue4ssOld = Path.Combine(ue4ssDir, "dump-older.usmap");
        var ue4ssNew = Path.Combine(ue4ssDir, "dump-latest.usmap");
        File.WriteAllBytes(ue4ssOld, [3]);
        File.WriteAllBytes(ue4ssNew, [4]);
        File.SetLastWriteTimeUtc(ue4ssOld, new DateTime(2026, 11, 21, 9, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(ue4ssNew, new DateTime(2026, 11, 25, 16, 45, 0, DateTimeKind.Utc));

        var ue4ssResult = MappingDiscovery.DiscoverUsmap(gameDir, agpUsmapDirectoryOverride: emptyAgpUsmapDir);
        Assert.NotNull(ue4ssResult.Selected);
        Assert.Equal("dump-latest.usmap", ue4ssResult.Selected.FileName);
        Assert.Equal("ue4ss", ue4ssResult.Selected.SourceLabel);
        Assert.Equal(2, ue4ssResult.Candidates.Count);
        Assert.Null(ue4ssResult.NotFoundGuidance);

        // 3b. Unified agp/ffr-export/usmap/ is also searched and wins when newest or equal-mtime.
        Directory.CreateDirectory(emptyAgpUsmapDir);
        var agpUsmap = Path.Combine(emptyAgpUsmapDir, "FFRS-24250053-af38d4a0.usmap");
        File.WriteAllBytes(agpUsmap, [5]);
        File.SetLastWriteTimeUtc(agpUsmap, new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc));

        var agpResult = MappingDiscovery.DiscoverUsmap(gameDir, agpUsmapDirectoryOverride: emptyAgpUsmapDir);
        Assert.NotNull(agpResult.Selected);
        Assert.Equal("FFRS-24250053-af38d4a0.usmap", agpResult.Selected.FileName);
        Assert.Equal("agp/usmap", agpResult.Selected.SourceLabel);
        Assert.Equal(3, agpResult.Candidates.Count);

        var formattedUsmap = MappingDiscovery.FormatUsmapDisplay(
            ue4ssResult.Selected,
            ue4ssResult.Candidates.Count,
            TimeZoneInfo.Utc);
        Assert.Contains("dump-latest.usmap", formattedUsmap, StringComparison.Ordinal);
        Assert.Contains("2026-11-25 16:45", formattedUsmap, StringComparison.Ordinal);
        Assert.Contains("共找到 2 份", formattedUsmap, StringComparison.Ordinal);
    }

    [Fact]
    public void GuiPaths_ComputesDefaultOutputPathResolvesCliAndChecksDirectorySafety()
    {
        using var workspace = new TempWorkspace("ffr-gui-paths");

        var fakeAgpHome = workspace.AgpHomeDir;
        var defaultDbDir = GuiPaths.ResolveDefaultOutputRoot(agpHomeOverride: fakeAgpHome);
        Assert.Equal(Path.Combine(fakeAgpHome, "final-fantasy-resonance-export", "db"), defaultDbDir);

        var defaultOut = GuiPaths.BuildDefaultOutputDirectory(
            outputDirectoryOverride: null,
            agpHomeOverride: fakeAgpHome);
        Assert.Equal(defaultDbDir, defaultOut);

        var customRoot = Path.Combine(workspace.Root, "CustomExports");
        var customOut = GuiPaths.BuildDefaultOutputDirectory(
            outputDirectoryOverride: customRoot,
            agpHomeOverride: fakeAgpHome);
        Assert.Equal(customRoot, customOut);

        Assert.True(GuiPaths.IsDefaultDbDirectory(defaultDbDir, fakeAgpHome));
        Assert.False(GuiPaths.IsDefaultDbDirectory(customRoot, fakeAgpHome));
        Assert.Null(GuiPaths.NormalizeOutputDirectoryForSettings(defaultDbDir, fakeAgpHome));
        Assert.Equal(customRoot, GuiPaths.NormalizeOutputDirectoryForSettings(customRoot, fakeAgpHome));

        // CLI lookup checks sibling executable and produces a Chinese error when missing.
        var binDir = Path.Combine(workspace.Root, "AppDir");
        Directory.CreateDirectory(binDir);
        var missingCli = GuiPaths.ResolveCliExecutable(binDir, isWindowsOverride: true);
        Assert.False(missingCli.Found);
        Assert.Equal("ffr-export.exe", missingCli.FileName);
        Assert.Contains("ffr-export.exe", missingCli.ErrorMessage, StringComparison.Ordinal);

        File.WriteAllBytes(Path.Combine(binDir, "ffr-export.exe"), [0x4D, 0x5A]);
        var foundCli = GuiPaths.ResolveCliExecutable(binDir, isWindowsOverride: true);
        Assert.True(foundCli.Found);
        Assert.Equal(Path.Combine(binDir, "ffr-export.exe"), foundCli.ExpectedPath);

        // Directory inspection classifies not-exists, empty, own previous build, foreign non-empty, overlap, and file.
        var gameDir = Path.Combine(workspace.Root, "GameRoot");
        Directory.CreateDirectory(gameDir);

        var notExists = GuiPaths.InspectOutputDirectory(Path.Combine(workspace.Root, "FreshOut"), gameDir);
        Assert.Equal(OutputDirectoryStatus.NotExists, notExists.Status);

        var emptyDir = Path.Combine(workspace.Root, "EmptyOut");
        Directory.CreateDirectory(emptyDir);
        Assert.Equal(OutputDirectoryStatus.ExistsEmpty, GuiPaths.InspectOutputDirectory(emptyDir, gameDir).Status);

        var ownDir = Path.Combine(workspace.Root, "OwnBuildOut");
        Directory.CreateDirectory(ownDir);
        File.WriteAllText(
            Path.Combine(ownDir, GuiPaths.BuildMetadataFileName),
            """{"command":"build-db","cue4ParseVersion":"1.2.2.202611","status":"completed"}""",
            Encoding.UTF8);
        Assert.Equal(OutputDirectoryStatus.ExistsPreviousBuild, GuiPaths.InspectOutputDirectory(ownDir, gameDir).Status);

        var foreignDir = Path.Combine(workspace.Root, "ForeignOut");
        Directory.CreateDirectory(foreignDir);
        File.WriteAllText(Path.Combine(foreignDir, "user-notes.txt"), "hello", Encoding.UTF8);
        var foreignCheck = GuiPaths.InspectOutputDirectory(foreignDir, gameDir);
        Assert.Equal(OutputDirectoryStatus.ExistsForeignNonEmpty, foreignCheck.Status);
        Assert.Equal(1, foreignCheck.EntryCount);
        Assert.False(foreignCheck.IsProtectedDirectory);

        var protectedForeign = GuiPaths.InspectOutputDirectory(foreignDir, gameDir, [foreignDir]);
        Assert.Equal(OutputDirectoryStatus.ExistsForeignNonEmpty, protectedForeign.Status);
        Assert.True(protectedForeign.IsProtectedDirectory);
        Assert.Throws<InvalidOperationException>(() => GuiPaths.ClearDirectoryContents(foreignDir, [foreignDir]));

        GuiPaths.ClearDirectoryContents(foreignDir);
        Assert.Empty(Directory.EnumerateFileSystemEntries(foreignDir));

        var overlapCheck = GuiPaths.InspectOutputDirectory(Path.Combine(gameDir, "sub"), gameDir);
        Assert.Equal(OutputDirectoryStatus.OverlapsGameDirectory, overlapCheck.Status);

        var filePath = Path.Combine(workspace.Root, "existing-file.txt");
        File.WriteAllText(filePath, "x", Encoding.UTF8);
        Assert.Equal(OutputDirectoryStatus.TargetIsFile, GuiPaths.InspectOutputDirectory(filePath, gameDir).Status);
    }

    [Fact]
    public void BuildCliCommand_AssemblesArgumentsParsesStepProgressAndUsesUtf8Pipes()
    {
        // When OutputDirectory is null (default db/ target), --out is omitted so build-db uses staging -> db/ replacement.
        var argsDefaultDb = BuildCliCommand.BuildArguments(new BuildCommandRequest(
            GameDirectory: "/games/FINAL FANTASY RESONANCE",
            UsmapPath: "/games/ue4ss/FFRS.usmap",
            OutputDirectory: null,
            SteamBuildId: "24250053",
            Force: false));
        Assert.DoesNotContain("--out", argsDefaultDb);
        var parsedDefaultDb = Program.ParseBuildDbArgs(argsDefaultDb.Skip(1).ToArray());
        Assert.False(parsedDefaultDb.HasExplicitOutput);
        Assert.Equal(string.Empty, parsedDefaultDb.OutputArgument);
        Assert.Equal("24250053", parsedDefaultDb.SteamBuildId);

        var argsDefault = BuildCliCommand.BuildArguments(new BuildCommandRequest(
            GameDirectory: "/games/FINAL FANTASY RESONANCE",
            UsmapPath: "/games/ue4ss/FFRS.usmap",
            OutputDirectory: "/out/ffr-24250053",
            SteamBuildId: "24250053",
            Force: false));

        Assert.Equal(
            [
                "build-db",
                "--game", "/games/FINAL FANTASY RESONANCE",
                "--usmap", "/games/ue4ss/FFRS.usmap",
                "--out", "/out/ffr-24250053",
                "--steam-buildid", "24250053",
                "--progress-json",
            ],
            argsDefault);

        // Verify the assembled args after "build-db" parse identically through FfrExport's real CLI parser.
        var parsedDefault = Program.ParseBuildDbArgs(argsDefault.Skip(1).ToArray());
        Assert.Equal("/games/FINAL FANTASY RESONANCE", parsedDefault.GameDirectory);
        Assert.Equal("/games/ue4ss/FFRS.usmap", parsedDefault.UsmapPath);
        Assert.Equal("/out/ffr-24250053", parsedDefault.OutputArgument);
        Assert.Equal("24250053", parsedDefault.SteamBuildId);
        Assert.False(parsedDefault.Force);
        Assert.True(parsedDefault.ProgressJson);

        var argsWithOptions = BuildCliCommand.BuildArguments(new BuildCommandRequest(
            GameDirectory: "/games/FFRS",
            UsmapPath: "/dumps/Mappings.usmap",
            OutputDirectory: "/out/ffr-unknown",
            SteamBuildId: null,
            Force: true,
            Language: "ja",
            ProgressJson: true));
        Assert.Contains("--lang", argsWithOptions);
        Assert.Contains("ja", argsWithOptions);
        Assert.Contains("--progress-json", argsWithOptions);
        Assert.DoesNotContain("--jmap", argsWithOptions);
        var parsedWithOptions = Program.ParseBuildDbArgs(argsWithOptions.Skip(1).ToArray());
        Assert.Null(parsedWithOptions.SteamBuildId);
        Assert.True(parsedWithOptions.Force);
        Assert.True(parsedWithOptions.ProgressJson);

        // Progress parser tracks language-independent "@@progress {...}" lines monotonically.
        var previousPercent = 0;
        for (var step = 1; step <= 5; step++)
        {
            var progressLine = ProgressProtocol.FormatProgressLine(step, 5, $"Stage {step}");
            Assert.True(BuildCliCommand.TryParseStepProgress(progressLine, out var parsed));
            Assert.Equal(step, parsed.CurrentStep);
            Assert.Equal(5, parsed.TotalSteps);
            Assert.Equal($"Stage {step}", parsed.Title);
            Assert.True(parsed.Percent > previousPercent);
            Assert.InRange(parsed.Percent, 1, 95);
            previousPercent = parsed.Percent;
        }

        Assert.False(BuildCliCommand.TryParseStepProgress("plain log line", out _));
        Assert.False(BuildCliCommand.TryParseStepProgress("==> 步骤 1/5：旧格式不再解析", out _));
        Assert.False(BuildCliCommand.TryParseStepProgress("==> Step 1/5: human readable only", out _));
        Assert.False(BuildCliCommand.TryParseStepProgress(ProgressProtocol.FormatProgressLine(0, 5, "bad"), out _));
        Assert.False(BuildCliCommand.TryParseStepProgress(ProgressProtocol.FormatProgressLine(6, 5, "oob"), out _));

        // ProcessStartInfo forces UTF-8 for stdout and stderr with no console window, and forwards AGP_HOME.
        var startInfo = BuildCliCommand.CreateStartInfo("/app/ffr-export", argsDefault, agpHomeOverride: "/data/agp-active");
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
        Assert.Equal(Encoding.UTF8.WebName, startInfo.StandardOutputEncoding?.WebName);
        Assert.Equal(Encoding.UTF8.WebName, startInfo.StandardErrorEncoding?.WebName);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.Equal("/data/agp-active", startInfo.Environment[AgpPaths.AgpHomeEnvVar]);
    }

    [Fact]
    public void BuildReportReader_ParsesStructuredBuildJsonAndExplainsUsmapOnlyVerdicts()
    {
        using var langScope = Localization.UseLanguageScope("zh-Hans");
        using var workspace = new TempWorkspace("ffr-gui-report");

        // 1. Matched (game files + .usmap)
        var matchedDir = Path.Combine(workspace.Root, "matched-usmap-only");
        Directory.CreateDirectory(matchedDir);
        File.WriteAllText(
            Path.Combine(matchedDir, "ffr.sqlite.build.json"),
            JsonSerializer.Serialize(new
            {
                format = 1,
                command = "build-db",
                status = "completed",
                inputs = new { },
                database = new
                {
                    file_name = "ffr.sqlite",
                    size = 123456L,
                    file_sha256 = "aaaa000000000000000000000000000000000000000000000000000000000001",
                    content_sha256 = "bbbb000000000000000000000000000000000000000000000000000000000002",
                },
                known_build_check = new
                {
                    status = "matched",
                    message = "与登记的版本一致",
                    source = "file",
                    matched_registered_at = "2026-11-26",
                    file_sha256_mismatch_only = false,
                    table_diffs = Array.Empty<object>(),
                },
                export_exit_codes = new { datatable = 0, assets = 0, maps = 0 },
                timings_ms = new { total = 4200L },
            }),
            Encoding.UTF8);

        var matched = BuildReportReader.ReadFromOutputDirectory(matchedDir);
        Assert.Equal(BuildComparisonVerdict.Matched, matched.Verdict);
        Assert.Equal("✓", matched.VerdictSymbol);
        Assert.Equal("与登记的版本一致", matched.VerdictTitle);
        Assert.Equal(Path.Combine(matchedDir, "ffr.sqlite"), matched.DatabasePath);
        Assert.Equal("aaaa000000000000000000000000000000000000000000000000000000000001", matched.FileSha256);
        Assert.Equal("bbbb000000000000000000000000000000000000000000000000000000000002", matched.ContentSha256);
        Assert.Contains("游戏文件 + .usmap", matched.VerdictExplanation, StringComparison.Ordinal);
        Assert.DoesNotContain(".jmap", matched.VerdictExplanation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2026-11-26", matched.VerdictExplanation, StringComparison.Ordinal);
        Assert.False(matched.HasPartialExportFailure);

        var clipboard = BuildReportReader.FormatClipboardHashText(matched);
        Assert.Contains(matched.FileSha256, clipboard, StringComparison.Ordinal);
        Assert.Contains(matched.ContentSha256!, clipboard, StringComparison.Ordinal);
        Assert.Contains("✓ 与登记的版本一致", clipboard, StringComparison.Ordinal);

        // 2. New version (with fallback *.build.json discovery)
        var newVerDir = Path.Combine(workspace.Root, "new-version");
        Directory.CreateDirectory(newVerDir);
        File.WriteAllText(
            Path.Combine(newVerDir, "custom.build.json"),
            JsonSerializer.Serialize(new
            {
                status = "completed",
                database = new
                {
                    file_name = "custom.sqlite",
                    file_sha256 = "cccc000000000000000000000000000000000000000000000000000000000003",
                    content_sha256 = "dddd000000000000000000000000000000000000000000000000000000000004",
                },
                known_build_check = new
                {
                    status = "new_game_version",
                    source = "embedded",
                },
            }),
            Encoding.UTF8);

        var newVersion = BuildReportReader.ReadFromOutputDirectory(newVerDir);
        Assert.Equal(BuildComparisonVerdict.NewVersion, newVersion.Verdict);
        Assert.Equal("✗", newVersion.VerdictSymbol);
        Assert.Equal("新版本，未登记", newVersion.VerdictTitle);
        Assert.Equal(Path.Combine(newVerDir, "custom.sqlite"), newVersion.DatabasePath);
        Assert.Contains("游戏文件 + .usmap", newVersion.VerdictExplanation, StringComparison.Ordinal);
        Assert.DoesNotContain(".jmap", newVersion.VerdictExplanation, StringComparison.OrdinalIgnoreCase);

        // 3. Hash mismatch with table diffs + partial export failure
        var mismatchDir = Path.Combine(workspace.Root, "hash-mismatch");
        Directory.CreateDirectory(mismatchDir);
        File.WriteAllText(
            Path.Combine(mismatchDir, "ffr.sqlite.build.json"),
            JsonSerializer.Serialize(new
            {
                status = "completed",
                database = new
                {
                    file_name = "ffr.sqlite",
                    file_sha256 = "eeee000000000000000000000000000000000000000000000000000000000005",
                    content_sha256 = "ffff000000000000000000000000000000000000000000000000000000000006",
                },
                known_build_check = new
                {
                    status = "hash_mismatch",
                    file_sha256_mismatch_only = false,
                    table_diffs = new object[] { new { name = "text", kind = "changed" } },
                },
                export_exit_codes = new { datatable = 0, assets = 1, maps = 0 },
            }),
            Encoding.UTF8);

        var mismatch = BuildReportReader.ReadFromOutputDirectory(mismatchDir);
        Assert.Equal(BuildComparisonVerdict.HashMismatch, mismatch.Verdict);
        Assert.Equal("✗", mismatch.VerdictSymbol);
        Assert.Equal("哈希不同", mismatch.VerdictTitle);
        Assert.Equal(1, mismatch.TableDiffCount);
        Assert.True(mismatch.HasPartialExportFailure);
        Assert.Contains("1 张表", mismatch.VerdictExplanation, StringComparison.Ordinal);
        Assert.DoesNotContain(".jmap", mismatch.VerdictExplanation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GuiSettingsStore_PersistsToUnifiedAgpPathMigratesLegacyIgnoresObsoleteFieldsAndHandlesCorruptFiles()
    {
        using var workspace = new TempWorkspace("ffr-gui-settings");

        var settingsPath = GuiSettingsStore.GetDefaultSettingsPath(agpHomeOverride: workspace.AgpHomeDir);
        Assert.Equal(Path.Combine(workspace.AgpHomeDir, "final-fantasy-resonance-export", "settings.json"), settingsPath);

        // Missing file returns defaults.
        var initial = GuiSettingsStore.Load(settingsPath);
        Assert.Null(initial.OutputRootDirectory);
        Assert.Null(initial.Language);

        // Legacy %APPDATA%\ffr-export\settings.json containing obsolete include_jmap is migrated cleanly without error.
        var legacyAppData = Path.Combine(workspace.Root, "LegacyAppData");
        var legacyPath = GuiSettingsStore.GetLegacySettingsPath(legacyAppData)!;
        var legacyRoot = Path.Combine(workspace.Root, "Legacy Exports");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
        File.WriteAllText(
            legacyPath,
            JsonSerializer.Serialize(new
            {
                output_root_directory = legacyRoot,
                include_jmap = true,
                language = "zh-Hans",
            }),
            Encoding.UTF8);
        Assert.True(File.Exists(legacyPath));

        var migratedResult = GuiSettingsStore.LoadWithDiagnostics(
            settingsPath,
            legacySettingsPathOverride: legacyPath);
        Assert.Equal(legacyPath, migratedResult.MigratedFromPath);
        Assert.Null(migratedResult.WarningMessage);
        Assert.Equal(legacyRoot, migratedResult.Settings.OutputRootDirectory);
        Assert.Equal("zh-Hans", migratedResult.Settings.Language);
        Assert.True(File.Exists(settingsPath));
        Assert.False(File.Exists(legacyPath));
        Assert.True(File.Exists(legacyPath + ".migrated"));
        Assert.DoesNotContain("jmap", File.ReadAllText(settingsPath, Encoding.UTF8), StringComparison.OrdinalIgnoreCase);

        // Reading an existing settings.json with legacy IncludeJmap / include_jmap fields succeeds without warning.
        var legacyFieldsPath = Path.Combine(workspace.Root, "old-include-jmap-settings.json");
        var oldOutRoot = Path.Combine(workspace.Root, "Old Output");
        File.WriteAllText(
            legacyFieldsPath,
            JsonSerializer.Serialize(new
            {
                output_root_directory = oldOutRoot,
                include_jmap = true,
                IncludeJmap = true,
                jmap_paths = new[] { "/old/title.jmap" },
                language = "ja",
            }),
            Encoding.UTF8);
        var loadedOldFields = GuiSettingsStore.LoadWithDiagnostics(legacyFieldsPath, allowLegacyMigration: false);
        Assert.Null(loadedOldFields.WarningMessage);
        Assert.Equal(oldOutRoot, loadedOldFields.Settings.OutputRootDirectory);
        Assert.Equal("ja", loadedOldFields.Settings.Language);

        // Save and reload roundtrip (including Language setting).
        var customRoot = Path.Combine(workspace.Root, "My Exports");
        GuiSettingsStore.Save(new GuiSettings(customRoot, "ja"), settingsPath);
        Assert.True(File.Exists(settingsPath));
        Assert.DoesNotContain("jmap", File.ReadAllText(settingsPath, Encoding.UTF8), StringComparison.OrdinalIgnoreCase);

        var reloaded = GuiSettingsStore.Load(settingsPath);
        Assert.Equal(customRoot, reloaded.OutputRootDirectory);
        Assert.Equal("ja", reloaded.Language);

        // Existing new settings file is NOT overwritten by a newly placed legacy file.
        GuiSettingsStore.Save(new GuiSettings(Path.Combine(workspace.Root, "IgnoredLegacy"), "en"), legacyPath);
        var noOverwrite = GuiSettingsStore.LoadWithDiagnostics(
            settingsPath,
            legacySettingsPathOverride: legacyPath);
        Assert.Null(noOverwrite.MigratedFromPath);
        Assert.Equal(customRoot, noOverwrite.Settings.OutputRootDirectory);
        Assert.True(File.Exists(legacyPath));

        // Corrupt JSON degrades safely to defaults.
        File.WriteAllText(settingsPath, "{ invalid json", Encoding.UTF8);
        var fallback = GuiSettingsStore.Load(settingsPath);
        Assert.Null(fallback.OutputRootDirectory);
        Assert.Null(fallback.Language);
    }

    [Fact]
    public void GuiStartupLog_WritesStartupBannerToSelectedRootWithIntegrityAndNeverFallsBackToTemp()
    {
        using var langScope = Localization.UseLanguageScope("zh-Hans");
        using var workspace = new TempWorkspace("ffr-gui-startup-log");

        var userProfile = Path.Combine(workspace.Root, "UserHome");
        var localLow = Path.Combine(workspace.Root, "LocalLow");
        var expectedPrimaryDir = Path.Combine(userProfile, ".agp", "final-fantasy-resonance-export", "logs");
        Assert.Equal(expectedPrimaryDir, GuiStartupLog.GetPrimaryLogDirectory(userProfileOverride: userProfile));

        var lowIntegrity = ProcessIntegritySupport.ClassifyRid(ProcessIntegritySupport.SecurityMandatoryLowRid);
        var primaryAgp = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow,
            integrityOverride: ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Medium));
        Assert.True(primaryAgp.Success);

        var info = new GuiStartupInfo(
            Version: "0.2.0",
            GitCommit: "abc123def456",
            OsVersion: "TestOS 10.0",
            DotNetVersion: ".NET 10.0.0",
            ProcessBitness: "64-bit (X64)",
            CurrentDirectory: workspace.Root,
            ExecutablePath: Path.Combine(workspace.Root, "ffr-export-gui.exe"),
            DpiSetting: "PerMonitorV2 (SetPerMonitorV2=True)",
            Mode: "gui",
            IntegrityLevel: primaryAgp.Integrity.FormatForLog(),
            DataRoot: primaryAgp.ToolRoot);

        var fixedTime = new DateTimeOffset(2026, 11, 26, 10, 15, 30, TimeSpan.FromHours(9));
        var session = GuiStartupLog.StartSession(
            info,
            nowOverride: fixedTime,
            agpRootResolution: primaryAgp);

        Assert.True(session.IsWritable);
        Assert.False(session.UsedFallbackDirectory);
        Assert.Equal(expectedPrimaryDir, session.LogDirectory);
        Assert.Equal(Path.Combine(expectedPrimaryDir, "gui-20261126-101530.log"), session.LogFilePath);
        Assert.True(File.Exists(session.LogFilePath));

        var lines = File.ReadAllLines(session.LogFilePath!, Encoding.UTF8);
        Assert.True(lines.Length >= 2);
        var banner = lines[0];
        Assert.Contains("mode=gui", banner, StringComparison.Ordinal);
        Assert.Contains("version=0.2.0", banner, StringComparison.Ordinal);
        Assert.Contains("git=abc123def456", banner, StringComparison.Ordinal);
        Assert.Contains("integrity=\"Medium (0x2000)\"", banner, StringComparison.Ordinal);
        Assert.Contains("os=\"TestOS 10.0\"", banner, StringComparison.Ordinal);
        Assert.Contains("dotnet=\".NET 10.0.0\"", banner, StringComparison.Ordinal);
        Assert.Contains("bits=\"64-bit (X64)\"", banner, StringComparison.Ordinal);
        Assert.Contains("dpi=\"PerMonitorV2 (SetPerMonitorV2=True)\"", banner, StringComparison.Ordinal);
        Assert.Contains($"cwd=\"{workspace.Root}\"", banner, StringComparison.Ordinal);
        Assert.Contains("ffr-export-gui.exe", banner, StringComparison.Ordinal);
        Assert.Contains($"data_root=\"{primaryAgp.ToolRoot}\"", banner, StringComparison.Ordinal);
        Assert.Contains("进程完整性级别：中完整性（Medium IL）", lines[1], StringComparison.Ordinal);

        // Same-second launch avoids overwriting the existing log file.
        var secondSession = GuiStartupLog.StartSession(
            info,
            nowOverride: fixedTime,
            agpRootResolution: primaryAgp);
        Assert.True(secondSession.IsWritable);
        Assert.NotEqual(session.LogFilePath, secondSession.LogFilePath);
        Assert.Equal(Path.Combine(expectedPrimaryDir, "gui-20261126-101530-2.log"), secondSession.LogFilePath);

        // Low IL + blocked ~/.agp writes logs to LocalLow/.agp/final-fantasy-resonance-export/logs and records integrity + skipped candidate.
        var blockingFile = Path.Combine(workspace.Root, "blocked-user-home");
        File.WriteAllText(blockingFile, "not a directory", Encoding.UTF8);
        const string logOriginDir = @"C:\Users\Alice\Downloads\Extracted";
        const string logSampleBin = @"C:\Users\Alice\Downloads\Extracted\final-fantasy-resonance-export\bin";
        const string logSampleExe = @"C:\Users\Alice\Downloads\Extracted\final-fantasy-resonance-export\bin\ffr-export-gui.exe";
        var lowFallbackOrigin = IntegrityLabelSupport.AnalyzeLabelChain(
            logSampleExe,
            [
                new PathMandatoryLabel(logSampleExe, false, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(logSampleBin, true, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(logOriginDir, true, true, true, ProcessIntegrityLevel.Low, 0x1000, false),
            ],
            isWindowsOverride: true,
            userProfileOverride: @"C:\Users\Alice",
            localAppDataLowOverride: @"C:\Users\Alice\AppData\LocalLow");
        var lowFallbackAgp = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: blockingFile,
            localAppDataLowOverride: localLow,
            integrityOverride: lowIntegrity,
            labelOriginOverride: lowFallbackOrigin);
        Assert.True(lowFallbackAgp.Success);
        Assert.Equal(AgpRootSource.LocalAppDataLow, lowFallbackAgp.Source);

        var lowInfo = info with
        {
            IntegrityLevel = lowIntegrity.FormatForLog(),
            DataRoot = lowFallbackAgp.ToolRoot,
        };
        var fallbackSession = GuiStartupLog.StartSession(
            lowInfo,
            nowOverride: fixedTime,
            agpRootResolution: lowFallbackAgp);

        Assert.True(fallbackSession.IsWritable);
        Assert.True(fallbackSession.UsedFallbackDirectory);
        Assert.Equal(Path.Combine(localLow, ".agp", "final-fantasy-resonance-export", "logs"), fallbackSession.LogDirectory);
        Assert.NotNull(fallbackSession.LogFilePath);
        var fallbackText = File.ReadAllText(fallbackSession.LogFilePath!, Encoding.UTF8);
        Assert.Contains("integrity=\"Low (0x1000)\"", fallbackText, StringComparison.Ordinal);
        Assert.Contains("低完整性（Low IL）", fallbackText, StringComparison.Ordinal);
        Assert.Contains(logOriginDir, fallbackText, StringComparison.Ordinal);
        Assert.Contains("[WARN] 跳过不可写候选目录", fallbackText, StringComparison.Ordinal);

        // When log creation fails or all AGP roots failed, StartSession degrades safely WITHOUT writing to %TEMP%.
        var deniedSession = GuiStartupLog.StartSession(
            info,
            nowOverride: fixedTime.AddSeconds(5),
            logsDirectoryOverride: Path.Combine(workspace.Root, "DeniedLogs"),
            directoryCreatorOverride: _ => throw new UnauthorizedAccessException("模拟无权创建日志目录"));
        Assert.False(deniedSession.IsWritable);
        Assert.Null(deniedSession.LogFilePath);
        Assert.Contains("模拟无权创建日志目录", deniedSession.LastWriteError, StringComparison.Ordinal);

        var allFailedAgp = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: Path.Combine(workspace.Root, "C1"),
            localAppDataLowOverride: Path.Combine(workspace.Root, "C2"),
            writeProbeOverride: _ => new AgpWriteProbeResult(false, "拒绝访问"),
            integrityOverride: ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Medium));
        Assert.False(allFailedAgp.Success);

        var totalFailure = GuiStartupLog.StartSession(
            info,
            nowOverride: fixedTime,
            agpRootResolution: allFailedAgp);
        Assert.False(totalFailure.IsWritable);
        Assert.Null(totalFailure.LogFilePath);
        Assert.NotNull(totalFailure.LastWriteError);
    }

    [Fact]
    public void GuiStartupLog_RetainsLatestTenLogsAndPreservesUnrelatedFiles()
    {
        using var workspace = new TempWorkspace("ffr-gui-log-retention");

        var logsDir = Path.Combine(workspace.Root, "UserHome", ".agp", "final-fantasy-resonance-export", "logs");
        Directory.CreateDirectory(logsDir);

        var baseTime = new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 13; i++)
        {
            var stamp = baseTime.AddMinutes(i);
            var filePath = Path.Combine(logsDir, GuiStartupLog.BuildLogFileName(stamp));
            File.WriteAllText(filePath, $"log {i}\n", Encoding.UTF8);
            File.SetLastWriteTimeUtc(filePath, stamp.UtcDateTime);
        }

        // Unrelated files in the directory must never be pruned.
        var unrelatedFile = Path.Combine(logsDir, "other-tool.log");
        File.WriteAllText(unrelatedFile, "keep me", Encoding.UTF8);

        var info = GuiStartupLog.CollectStartupInfo(typeof(GuiCoreTests).Assembly, "PerMonitorV2", "gui");
        var newestTime = baseTime.AddMinutes(20);
        var session = GuiStartupLog.StartSession(
            info,
            nowOverride: newestTime,
            logsDirectoryOverride: logsDir,
            maxRetainedLogs: GuiStartupLog.DefaultMaxRetainedLogs);

        Assert.True(session.IsWritable);
        Assert.True(File.Exists(unrelatedFile));

        var remainingGuiLogs = Directory.EnumerateFiles(logsDir, "gui-*.log")
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(10, remainingGuiLogs.Length);
        Assert.Contains(Path.GetFileName(session.LogFilePath), remainingGuiLogs);

        // Oldest 4 pre-existing logs (minutes 0..3) were pruned; minutes 4..12 plus newest (20) remain.
        for (var i = 0; i < 4; i++)
        {
            Assert.DoesNotContain(GuiStartupLog.BuildLogFileName(baseTime.AddMinutes(i)), remainingGuiLogs);
        }

        for (var i = 4; i < 13; i++)
        {
            Assert.Contains(GuiStartupLog.BuildLogFileName(baseTime.AddMinutes(i)), remainingGuiLogs);
        }

        // Even with backwards clock skew, the newly created active log file is always retained.
        var skewedSession = GuiStartupLog.StartSession(
            info,
            nowOverride: baseTime.AddHours(-1),
            logsDirectoryOverride: logsDir,
            maxRetainedLogs: GuiStartupLog.DefaultMaxRetainedLogs);
        Assert.NotNull(skewedSession.LogFilePath);
        Assert.True(File.Exists(skewedSession.LogFilePath));
        Assert.Equal(10, Directory.EnumerateFiles(logsDir, "gui-*.log").Count());
    }

    [Fact]
    public void GuiStartupLog_FormatsFullExceptionChainCrashDialogAndSelfTestError()
    {
        using var langScope = Localization.UseLanguageScope("zh-Hans");
        using var workspace = new TempWorkspace("ffr-gui-exception-format");

        Exception captured;
        try
        {
            try
            {
                throw new UnauthorizedAccessException("底层拒绝访问");
            }
            catch (Exception innerMost)
            {
                throw new IOException("中层读取失败", innerMost);
            }
        }
        catch (Exception outer)
        {
            captured = new InvalidOperationException("顶层窗口初始化失败", outer);
        }

        var formatted = GuiStartupLog.FormatExceptionDetails("MainForm 构造", captured);
        Assert.Contains("阶段：MainForm 构造", formatted, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException", formatted, StringComparison.Ordinal);
        Assert.Contains("顶层窗口初始化失败", formatted, StringComparison.Ordinal);
        Assert.Contains("HResult：0x", formatted, StringComparison.Ordinal);
        Assert.Contains("堆栈跟踪：", formatted, StringComparison.Ordinal);
        Assert.Contains("InnerException (depth 1)", formatted, StringComparison.Ordinal);
        Assert.Contains("System.IO.IOException", formatted, StringComparison.Ordinal);
        Assert.Contains("中层读取失败", formatted, StringComparison.Ordinal);
        Assert.Contains("InnerException (depth 2)", formatted, StringComparison.Ordinal);
        Assert.Contains("System.UnauthorizedAccessException", formatted, StringComparison.Ordinal);
        Assert.Contains("底层拒绝访问", formatted, StringComparison.Ordinal);

        // AggregateException includes every inner branch.
        var aggregate = new AggregateException(
            "并行初始化失败",
            new ArgumentException("参数 A 无效"),
            new InvalidDataException("数据 B 损坏"));
        var aggText = GuiStartupLog.FormatExceptionDetails("AggregateTest", aggregate);
        Assert.Contains("AggregateException.InnerExceptions[0]", aggText, StringComparison.Ordinal);
        Assert.Contains("AggregateException.InnerExceptions[1]", aggText, StringComparison.Ordinal);
        Assert.Contains("参数 A 无效", aggText, StringComparison.Ordinal);
        Assert.Contains("数据 B 损坏", aggText, StringComparison.Ordinal);

        // Crash dialog text states startup failure in Chinese, includes exception message, log path, and developer note.
        var fakeLogPath = Path.Combine(workspace.Root, "gui-20261126-101530.log");
        var dialog = GuiStartupLog.FormatCrashDialogMessage(captured, fakeLogPath);
        Assert.Contains("窗口程序启动失败", dialog, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException: 顶层窗口初始化失败", dialog, StringComparison.Ordinal);
        Assert.Contains("IOException: 中层读取失败", dialog, StringComparison.Ordinal);
        Assert.Contains(fakeLogPath, dialog, StringComparison.Ordinal);
        Assert.Contains("发送给开发者", dialog, StringComparison.Ordinal);

        // Crash dialog degrades cleanly when the log file could not be written.
        var noLogDialog = GuiStartupLog.FormatCrashDialogMessage(captured, null, "磁盘空间不足");
        Assert.Contains("窗口程序启动失败", noLogDialog, StringComparison.Ordinal);
        Assert.Contains("未能写入日志文件", noLogDialog, StringComparison.Ordinal);
        Assert.Contains("磁盘空间不足", noLogDialog, StringComparison.Ordinal);

        // Self-test stderr report includes exception details and log path.
        var selfTestErr = GuiStartupLog.FormatSelfTestFailureMessage(captured, fakeLogPath);
        Assert.Contains("窗口程序自检失败", selfTestErr, StringComparison.Ordinal);
        Assert.Contains(fakeLogPath, selfTestErr, StringComparison.Ordinal);
        Assert.Contains("System.UnauthorizedAccessException", selfTestErr, StringComparison.Ordinal);

        // Session WriteException persists the full formatted trace to disk.
        var session = GuiStartupLog.StartSession(
            GuiStartupLog.CollectStartupInfo(typeof(GuiCoreTests).Assembly, "PerMonitorV2", "self-test"),
            logsDirectoryOverride: Path.Combine(workspace.Root, "LocalAppData", "agp", "ffr-export", "logs"));
        session.WriteException("self-test", captured);
        var diskLog = File.ReadAllText(session.LogFilePath!, Encoding.UTF8);
        Assert.Contains("顶层窗口初始化失败", diskLog, StringComparison.Ordinal);
        Assert.Contains("底层拒绝访问", diskLog, StringComparison.Ordinal);
    }

    [Fact]
    public void GuiFallbacks_HandleCorruptOrDeniedSettingsFontOutputSteamAndMappings()
    {
        using var langScope = Localization.UseLanguageScope("zh-Hans");
        using var workspace = new TempWorkspace("ffr-gui-fallbacks");

        // 1. Settings load diagnostics: missing -> no warning; corrupt / permission denied / invalid path -> warning + defaults.
        var missingSettings = GuiSettingsStore.LoadWithDiagnostics(Path.Combine(workspace.Root, "missing.json"));
        Assert.Equal(GuiSettings.Default, missingSettings.Settings);
        Assert.Null(missingSettings.WarningMessage);

        var corruptPath = Path.Combine(workspace.Root, "corrupt.json");
        File.WriteAllText(corruptPath, "{ not valid json", Encoding.UTF8);
        var corruptSettings = GuiSettingsStore.LoadWithDiagnostics(corruptPath);
        Assert.Equal(GuiSettings.Default, corruptSettings.Settings);
        Assert.Contains("已损坏", corruptSettings.WarningMessage, StringComparison.Ordinal);

        var deniedSettings = GuiSettingsStore.LoadWithDiagnostics(
            corruptPath,
            fileReaderOverride: _ => throw new UnauthorizedAccessException("拒绝读取设置"));
        Assert.Equal(GuiSettings.Default, deniedSettings.Settings);
        Assert.Contains("无权读取配置文件", deniedSettings.WarningMessage, StringComparison.Ordinal);

        var invalidPathSettings = GuiSettingsStore.LoadWithDiagnostics("bad\0settings.json");
        Assert.Equal(GuiSettings.Default, invalidPathSettings.Settings);
        Assert.NotNull(invalidPathSettings.WarningMessage);

        // 2. Font fallback chain: preferred -> MessageBoxFont (same style) -> MessageBoxFont (regular) -> DefaultFont.
        var okFont = GuiFontFallback.ResolveUiFont(
            "Microsoft YaHei UI",
            9.5f,
            isBold: true,
            tryCreatePreferred: (name, _, _) => $"{name}-Bold",
            tryCreateMessageBoxFont: (_, _) => "MsgBox",
            getFallbackDefaultFont: () => "Default");
        Assert.Equal("Microsoft YaHei UI-Bold", okFont.Font);
        Assert.True(okFont.IsOwned);
        Assert.False(okFont.UsedFallback);
        Assert.Null(okFont.WarningMessage);

        var msgBoxFallback = GuiFontFallback.ResolveUiFont(
            "Microsoft YaHei UI",
            9.5f,
            isBold: false,
            tryCreatePreferred: (_, _, _) => throw new ArgumentException("字体不存在"),
            tryCreateMessageBoxFont: (_, bold) => bold ? "MsgBox-Bold" : "MsgBox-Regular",
            getFallbackDefaultFont: () => "Default");
        Assert.Equal("MsgBox-Regular", msgBoxFallback.Font);
        Assert.True(msgBoxFallback.IsOwned);
        Assert.True(msgBoxFallback.UsedFallback);
        Assert.Contains("MessageBoxFont", msgBoxFallback.WarningMessage, StringComparison.Ordinal);

        var regularMsgBoxFallback = GuiFontFallback.ResolveUiFont(
            "Microsoft YaHei UI",
            11f,
            isBold: true,
            tryCreatePreferred: (_, _, _) => null,
            tryCreateMessageBoxFont: (_, bold) => bold ? throw new ArgumentException("不支持粗体") : "MsgBox-Regular",
            getFallbackDefaultFont: () => "Default");
        Assert.Equal("MsgBox-Regular", regularMsgBoxFallback.Font);
        Assert.True(regularMsgBoxFallback.UsedFallback);

        var defaultFontFallback = GuiFontFallback.ResolveUiFont(
            "Microsoft YaHei UI",
            9.5f,
            isBold: true,
            tryCreatePreferred: (_, _, _) => throw new ArgumentException("缺失"),
            tryCreateMessageBoxFont: (_, _) => throw new InvalidOperationException("系统字体异常"),
            getFallbackDefaultFont: () => "ControlDefault");
        Assert.Equal("ControlDefault", defaultFontFallback.Font);
        Assert.False(defaultFontFallback.IsOwned);
        Assert.True(defaultFontFallback.UsedFallback);

        var monoFallback = GuiFontFallback.ResolveMonoFont(
            "Consolas",
            9f,
            tryCreatePreferred: (_, _) => throw new ArgumentException("缺少 Consolas"),
            tryCreateGenericMonospace: _ => null,
            tryCreateMessageBoxFont: (_, _) => "MsgBox-MonoFallback",
            getFallbackDefaultFont: () => "ControlDefault");
        Assert.Equal("MsgBox-MonoFallback", monoFallback.Font);
        Assert.True(monoFallback.UsedFallback);

        // 3. Default output directory fallback when ~/.agp is unwritable falls back to LocalLow\.agp (never TEMP).
        var blockedProfile = Path.Combine(workspace.Root, "BlockedProfile");
        var writableLocalLow = Path.Combine(workspace.Root, "WritableLocalLow");
        var expectedLocalLowDb = Path.Combine(writableLocalLow, ".agp", "final-fantasy-resonance-export", "db");
        var lowIntegrity = ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Low);
        AgpWriteProbeResult BlockedProfileProbe(string path) => path.StartsWith(blockedProfile, StringComparison.Ordinal)
            ? new AgpWriteProbeResult(false, "拒绝访问")
            : new AgpWriteProbeResult(true);

        const string syntheticProfile = @"C:\Users\Alice";
        const string syntheticLocalLow = @"C:\Users\Alice\AppData\LocalLow";

        // 3a. Case A: Low label inherited from a non-LocalLow directory offers repair buttons and omits LocalLow move tip.
        const string downloadsOrigin = @"C:\Users\Alice\Downloads\Extracted";
        const string downloadsBin = @"C:\Users\Alice\Downloads\Extracted\final-fantasy-resonance-export\bin";
        const string downloadsExe = @"C:\Users\Alice\Downloads\Extracted\final-fantasy-resonance-export\bin\ffr-export-gui.exe";
        var nonLocalLowOrigin = IntegrityLabelSupport.AnalyzeLabelChain(
            downloadsExe,
            [
                new PathMandatoryLabel(downloadsExe, false, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(downloadsBin, true, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(downloadsOrigin, true, true, true, ProcessIntegrityLevel.Low, 0x1000, false),
            ],
            isWindowsOverride: true,
            userProfileOverride: syntheticProfile,
            localAppDataLowOverride: syntheticLocalLow);

        var primaryFallback = GuiPaths.ResolveDefaultOutputRootSafe(
            agpHomeOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: blockedProfile,
            localAppDataLowOverride: writableLocalLow,
            writeProbeOverride: BlockedProfileProbe,
            integrityOverride: lowIntegrity,
            labelOriginOverride: nonLocalLowOrigin);
        Assert.True(primaryFallback.UsedFallback);
        Assert.Equal(expectedLocalLowDb, primaryFallback.Path);
        Assert.Contains("LocalLow", primaryFallback.WarningMessage, StringComparison.Ordinal);
        Assert.Contains(downloadsOrigin, primaryFallback.WarningMessage, StringComparison.Ordinal);
        Assert.Contains("复制修复命令", primaryFallback.WarningMessage, StringComparison.Ordinal);
        Assert.Contains("以管理员身份修复", primaryFallback.WarningMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(IntegrityLabelSupport.RecommendedMoveTargetDisplay, primaryFallback.WarningMessage, StringComparison.Ordinal);

        // 3b. Case B: Low label inherited from AppData\LocalLow additionally recommends moving to %USERPROFILE%\.agp\...\bin\.
        const string localLowBin = @"C:\Users\Alice\AppData\LocalLow\final-fantasy-resonance-export\bin";
        const string localLowExe = @"C:\Users\Alice\AppData\LocalLow\final-fantasy-resonance-export\bin\ffr-export-gui.exe";
        var localLowOrigin = IntegrityLabelSupport.AnalyzeLabelChain(
            localLowExe,
            [
                new PathMandatoryLabel(localLowExe, false, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(localLowBin, true, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(syntheticLocalLow, true, true, true, ProcessIntegrityLevel.Low, 0x1000, false),
            ],
            isWindowsOverride: true,
            userProfileOverride: syntheticProfile,
            localAppDataLowOverride: syntheticLocalLow);

        var localLowOriginFallback = GuiPaths.ResolveDefaultOutputRootSafe(
            agpHomeOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: blockedProfile,
            localAppDataLowOverride: writableLocalLow,
            writeProbeOverride: BlockedProfileProbe,
            integrityOverride: lowIntegrity,
            labelOriginOverride: localLowOrigin);
        Assert.True(localLowOriginFallback.UsedFallback);
        Assert.Equal(expectedLocalLowDb, localLowOriginFallback.Path);
        Assert.Contains("LocalLow", localLowOriginFallback.WarningMessage, StringComparison.Ordinal);
        Assert.Contains(syntheticLocalLow, localLowOriginFallback.WarningMessage, StringComparison.Ordinal);
        Assert.Contains("复制修复命令", localLowOriginFallback.WarningMessage, StringComparison.Ordinal);
        Assert.Contains("以管理员身份修复", localLowOriginFallback.WarningMessage, StringComparison.Ordinal);
        Assert.Contains(IntegrityLabelSupport.RecommendedMoveTargetDisplay, localLowOriginFallback.WarningMessage, StringComparison.Ordinal);

        // 3c. Case C: Executable itself has no Low label -> points to Low IL parent process and omits repair buttons.
        const string normalExe = @"D:\Tools\ffr\bin\ffr-export-gui.exe";
        var notLowOrigin = IntegrityLabelSupport.AnalyzeLabelChain(
            normalExe,
            [
                new PathMandatoryLabel(normalExe, false, true, false, ProcessIntegrityLevel.Medium, null, false),
            ],
            isWindowsOverride: true,
            userProfileOverride: syntheticProfile,
            localAppDataLowOverride: syntheticLocalLow);

        var parentProcessLowFallback = GuiPaths.ResolveDefaultOutputRootSafe(
            agpHomeOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: blockedProfile,
            localAppDataLowOverride: writableLocalLow,
            writeProbeOverride: BlockedProfileProbe,
            integrityOverride: lowIntegrity,
            labelOriginOverride: notLowOrigin);
        Assert.True(parentProcessLowFallback.UsedFallback);
        Assert.Equal(expectedLocalLowDb, parentProcessLowFallback.Path);
        Assert.Contains("LocalLow", parentProcessLowFallback.WarningMessage, StringComparison.Ordinal);
        Assert.Contains("可能是由低完整性级别的父进程启动的", parentProcessLowFallback.WarningMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("复制修复命令", parentProcessLowFallback.WarningMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("以管理员身份修复", parentProcessLowFallback.WarningMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(IntegrityLabelSupport.RecommendedMoveTargetDisplay, parentProcessLowFallback.WarningMessage, StringComparison.Ordinal);

        var badSavedRoot = GuiPaths.BuildDefaultOutputDirectorySafe(
            outputDirectoryOverride: "bad\0saved-root",
            agpHomeOverride: workspace.AgpHomeDir,
            writeProbeOverride: _ => new AgpWriteProbeResult(true),
            isWindowsOverride: true,
            integrityOverride: ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Medium));
        Assert.True(badSavedRoot.UsedFallback);
        Assert.Equal(Path.Combine(workspace.AgpHomeDir, "final-fantasy-resonance-export", "db"), badSavedRoot.Path);
        Assert.Contains("上次保存的输出目录无效", badSavedRoot.WarningMessage, StringComparison.Ordinal);

        // 4. Steam scan fallback on registry permission error and unreadable Steam library directory.
        var registryDenied = GameScanner.ScanSteamGamesSafe(
            isWindowsOverride: true,
            windowsRegistryReader: () => throw new UnauthorizedAccessException("注册表访问被拒绝"),
            defaultWindowsCandidatesOverride: [Path.Combine(workspace.Root, "NonExistentSteam")]);
        Assert.Empty(registryDenied.Games);
        Assert.Contains("注册表", registryDenied.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("手动选择游戏目录", registryDenied.ErrorMessage, StringComparison.Ordinal);

        var restrictedSteamRoot = Path.Combine(workspace.Root, "RestrictedSteam");
        Directory.CreateDirectory(Path.Combine(restrictedSteamRoot, "steamapps"));
        var dirDenied = GameScanner.ScanSteamGamesSafe(
            isWindowsOverride: true,
            windowsRegistryReader: () => restrictedSteamRoot,
            defaultWindowsCandidatesOverride: [],
            steamDirectoryAccessProbe: _ => throw new UnauthorizedAccessException("Steam 目录无读权限"));
        Assert.Empty(dirDenied.Games);
        Assert.Contains("无权访问", dirDenied.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("手动选择游戏目录", dirDenied.ErrorMessage, StringComparison.Ordinal);

        // 5. .usmap discovery reports permission errors (e.g. Program Files) without throwing.
        var protectedGameDir = Path.Combine(workspace.Root, "ProtectedGame");
        var usmapDenied = MappingDiscovery.DiscoverUsmap(
            protectedGameDir,
            fileEnumeratorOverride: _ => throw new UnauthorizedAccessException("Program Files 拒绝读取"));
        Assert.Null(usmapDenied.Selected);
        Assert.Contains("无权读取目录", usmapDenied.ScanError, StringComparison.Ordinal);
        Assert.Contains("选择 .usmap", usmapDenied.NotFoundGuidance, StringComparison.Ordinal);

        // Partial permission failure: ue4ss denied, Win64 readable -> still selects Win64 .usmap and preserves warning.
        var partialGameDir = Path.Combine(workspace.Root, "PartialGame");
        var win64Usmap = Path.Combine(partialGameDir, "FFRS", "Binaries", "Win64", "fallback.usmap");
        Directory.CreateDirectory(Path.GetDirectoryName(win64Usmap)!);
        File.WriteAllBytes(win64Usmap, [1, 2, 3]);
        var partialUsmap = MappingDiscovery.DiscoverUsmap(
            partialGameDir,
            fileEnumeratorOverride: dir =>
            {
                if (dir.EndsWith("ue4ss", StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnauthorizedAccessException("ue4ss 无读权限");
                }

                if (dir.EndsWith("usmap", StringComparison.OrdinalIgnoreCase))
                {
                    return [];
                }

                return [win64Usmap];
            });
        Assert.NotNull(partialUsmap.Selected);
        Assert.Equal("fallback.usmap", partialUsmap.Selected.FileName);
        Assert.Contains("ue4ss 无读权限", partialUsmap.ScanError, StringComparison.Ordinal);

        // Edge timestamps near MinValue do not throw ArgumentOutOfRangeException on negative timezone offsets.
        var minusOffsetZone = TimeZoneInfo.CreateCustomTimeZone("TestMinus", TimeSpan.FromHours(-8), "TestMinus", "TestMinus");
        var formattedEdge = MappingDiscovery.FormatModifiedDate(DateTimeOffset.MinValue.AddHours(1), minusOffsetZone);
        Assert.Contains("0001-01-01", formattedEdge, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildCliCommand_RunsChildProcessWithUtf8OutputAndSupportsCancellation()
    {
        var cliHostDll = Path.Combine(AppContext.BaseDirectory, "cli-host", "FfrExport.TestCliHost.dll");
        Assert.True(File.Exists(cliHostDll));

        var dotnetExe = ResolveDotnetForTest();
        var stdoutLines = new List<string>();
        var stderrLines = new List<string>();

        // Running an invalid subcommand with --lang zh-Hans verifies UTF-8 Chinese stderr streaming through BuildCliCommand.RunAsync.
        var exitCode = await BuildCliCommand.RunAsync(
            dotnetExe,
            ["exec", cliHostDll, "--lang", "zh-Hans", "unknown-gui-probe"],
            line =>
            {
                lock (stdoutLines)
                {
                    stdoutLines.Add(line);
                }
            },
            line =>
            {
                lock (stderrLines)
                {
                    stderrLines.Add(line);
                }
            },
            CancellationToken.None);

        Assert.Equal(2, exitCode);
        Assert.Contains(stderrLines, line => line.Contains("未知子命令", StringComparison.Ordinal));

        // Verify pre-cancelled token cancels before spawning.
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                BuildCliCommand.RunAsync(
                    dotnetExe,
                    ["exec", cliHostDll, "unknown-gui-probe"],
                    _ => { },
                    _ => { },
                    preCancelled.Token));
        }

        // Verify live cancellation terminates an active child process tree cleanly.
        var (sleepExe, sleepArgs) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "ping -n 30 127.0.0.1 > nul" })
            : ("/bin/sh", new[] { "-c", "sleep 30" });
        using var liveCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BuildCliCommand.RunAsync(
                sleepExe,
                sleepArgs,
                _ => { },
                _ => { },
                liveCts.Token));
    }

    [Fact]
    public async Task DirectFfrExportProcess_RedirectedPipesEmitBomlessUtf8ChineseAndStepProgress()
    {
        using var workspace = new TempWorkspace("ffr-direct-utf8");
        var (exePath, prefixArgs) = ResolveDirectFfrExportInvocation();

        // 1. Direct invocation with an invalid subcommand must emit valid UTF-8 Chinese on stderr (no TestCliHost).
        var errStdout = new List<string>();
        var errStderr = new List<string>();
        var invalidExit = await BuildCliCommand.RunAsync(
            exePath,
            [.. prefixArgs, "--lang", "zh-Hans", "unknown-utf8-probe"],
            line =>
            {
                lock (errStdout)
                {
                    errStdout.Add(line);
                }
            },
            line =>
            {
                lock (errStderr)
                {
                    errStderr.Add(line);
                }
            },
            CancellationToken.None);

        Assert.Equal(2, invalidExit);
        Assert.NotEmpty(errStderr);
        Assert.False(errStderr[0].StartsWith('\uFEFF'), "重定向 stderr 不得包含 UTF-8 BOM");
        var stderrText = string.Join(Environment.NewLine, errStderr);
        Assert.Contains("错误：未知子命令：unknown-utf8-probe", stderrText, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', stderrText);

        // 2. Direct build-db invocation on synthetic fixtures must emit UTF-8 Chinese stdout matching "==> 步骤 n/m".
        var gameDir = Path.Combine(workspace.Root, "Synthetic Game");
        var paksDir = Path.Combine(gameDir, "FFRS", "Content", "Paks");
        var binDir = Path.Combine(gameDir, "FFRS", "Binaries", "Win64");
        Directory.CreateDirectory(paksDir);
        Directory.CreateDirectory(binDir);

        var peBytes = SyntheticFixtureBuilder.BuildMinimalPeWithVersionResource(
            fileVersion: (1, 0, 0, 0),
            productVersion: (1, 0, 0, 0),
            stringFileVersion: "1.0.0.0",
            stringProductVersion: "1.0.0.0",
            sectionName: ".link",
            pe32Plus: true);
        await File.WriteAllBytesAsync(Path.Combine(binDir, "FFRS-Win64-Shipping.exe"), peBytes);

        var arBytes = SyntheticFixtureBuilder.BuildAssetRegistry([
            new("/Game/Textures/T_Sample", "/Game/Textures", "T_Sample", "Texture2D"),
        ]);
        var zhLocres = SyntheticFixtureBuilder.BuildLocres(new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["ST_Demo"] = new Dictionary<string, string> { ["Title"] = "示例" },
        });
        var enLocres = SyntheticFixtureBuilder.BuildLocres(new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["ST_Demo"] = new Dictionary<string, string> { ["Title"] = "Sample" },
        });
        var jaLocres = SyntheticFixtureBuilder.BuildLocres(new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["ST_Demo"] = new Dictionary<string, string> { ["Title"] = "サンプル" },
        });
        var pakBytes = SyntheticFixtureBuilder.BuildPak([
            new("FFRS/AssetRegistry.bin", arBytes),
            new("FFRS/Content/Localization/Game/zh-Hans/Game.locres", zhLocres),
            new("FFRS/Content/Localization/Game/en/Game.locres", enLocres),
            new("FFRS/Content/Localization/Game/ja/Game.locres", jaLocres),
            new("FFRS/Config/DefaultGame.ini", Encoding.UTF8.GetBytes("[/Script/Test]\nKey=Value\n")),
        ]);
        await File.WriteAllBytesAsync(Path.Combine(paksDir, "Fixture-Windows.pak"), pakBytes);

        var usmapPath = Path.Combine(workspace.Root, "Mappings.usmap");
        await File.WriteAllBytesAsync(usmapPath, SyntheticFixtureBuilder.BuildUsmap());

        var fakeDbExe = CopyFakeFfrDbTo(Path.Combine(workspace.Root, "fake-db"));
        var outDir = Path.Combine(workspace.Root, "out-utf8");

        var buildStdout = new List<string>();
        var buildStderr = new List<string>();
        var parsedSteps = new List<StepProgress>();

        var buildExit = await BuildCliCommand.RunAsync(
            exePath,
            [
                .. prefixArgs,
                "--lang", "zh-Hans",
                "build-db",
                "--game", gameDir,
                "--usmap", usmapPath,
                "--out", outDir,
                "--ffr-db", fakeDbExe,
                "--progress-json",
            ],
            line =>
            {
                lock (buildStdout)
                {
                    buildStdout.Add(line);
                    if (BuildCliCommand.TryParseStepProgress(line, out var step))
                    {
                        parsedSteps.Add(step);
                    }
                }
            },
            line =>
            {
                lock (buildStderr)
                {
                    buildStderr.Add(line);
                }
            },
            CancellationToken.None);

        Assert.Equal(0, buildExit);
        Assert.NotEmpty(buildStdout);
        Assert.False(buildStdout[0].StartsWith('\uFEFF'), "重定向 stdout 不得包含 UTF-8 BOM");
        var stdoutText = string.Join(Environment.NewLine, buildStdout);
        Assert.DoesNotContain('\uFFFD', stdoutText);
        Assert.Contains("==> 步骤 1/5：识别游戏版本与输入哈希", stdoutText, StringComparison.Ordinal);
        Assert.Contains("建库完成：", stdoutText, StringComparison.Ordinal);
        Assert.Equal([1, 2, 3, 4, 5], parsedSteps.Select(s => s.CurrentStep).ToArray());
        Assert.All(parsedSteps, s => Assert.Equal(5, s.TotalSteps));

        var report = BuildReportReader.ReadFromOutputDirectory(outDir);
        Assert.Equal(BuildComparisonVerdict.NewVersion, report.Verdict);
    }

    [Fact]
    public void GuiProject_EnforcesStrictWinFormsSettingsSharesSteamLocatorAndContainsNoForbiddenTokens()
    {
        var root = TestHarness.FindRepoRoot();
        var guiDir = Path.Combine(root, "src", "FfrExport.Gui");
        var csproj = File.ReadAllText(Path.Combine(guiDir, "FfrExport.Gui.csproj"), Encoding.UTF8);

        Assert.Contains("<OutputType>WinExe</OutputType>", csproj, StringComparison.Ordinal);
        Assert.Contains("<TargetFramework>net10.0-windows</TargetFramework>", csproj, StringComparison.Ordinal);
        Assert.Contains("<UseWindowsForms>true</UseWindowsForms>", csproj, StringComparison.Ordinal);
        Assert.Contains("<EnableWindowsTargeting>true</EnableWindowsTargeting>", csproj, StringComparison.Ordinal);
        Assert.Contains("<AssemblyName>ffr-export-gui</AssemblyName>", csproj, StringComparison.Ordinal);
        Assert.Contains("<Nullable>enable</Nullable>", csproj, StringComparison.Ordinal);
        Assert.Contains("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", csproj, StringComparison.Ordinal);
        Assert.Contains(@"..\FfrExport\SteamLocator.cs", csproj, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(guiDir, "SteamLocator.cs")), "SteamLocator 应共享链接而不是复制一份");

        var programCs = File.ReadAllText(Path.Combine(guiDir, "Program.cs"), Encoding.UTF8);
        Assert.Contains("Application.ThreadException", programCs, StringComparison.Ordinal);
        Assert.Contains("AppDomain.CurrentDomain.UnhandledException", programCs, StringComparison.Ordinal);
        Assert.Contains("Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException)", programCs, StringComparison.Ordinal);
        Assert.Contains("new MainForm(", programCs, StringComparison.Ordinal);
        Assert.Contains("form.CreateControl()", programCs, StringComparison.Ordinal);
        Assert.Contains("ProcessIntegritySupport.DetectCurrent()", programCs, StringComparison.Ordinal);

        var mainFormCs = File.ReadAllText(Path.Combine(guiDir, "MainForm.cs"), Encoding.UTF8);
        Assert.Contains("Gui_BtnCleanupUe4ss", mainFormCs, StringComparison.Ordinal);
        Assert.Contains("agpHomeOverride: _activeAgpRoot", mainFormCs, StringComparison.Ordinal);
        Assert.Contains("StatusStrip", mainFormCs, StringComparison.Ordinal);

        string[] forbiddenTokens = ["OodleHelper", "DownloadOodle", "HttpClient", "WebClient"];
        var linuxRootRegex = new Regex(@"/root/", RegexOptions.CultureInvariant);
        var windowsDriveRegex = new Regex(@"(?<![A-Za-z0-9+.-])[A-Za-z]:[\\/]", RegexOptions.CultureInvariant);

        foreach (var file in Directory.EnumerateFiles(guiDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var content = File.ReadAllText(file, Encoding.UTF8);
            foreach (var token in forbiddenTokens)
            {
                Assert.False(content.Contains(token, StringComparison.Ordinal), $"{file} 不得包含 {token}");
            }

            Assert.False(
                content.Contains("jmap", StringComparison.OrdinalIgnoreCase),
                $"{file} 不得再包含 .jmap / jmap 相关逻辑");

            Assert.DoesNotMatch(linuxRootRegex, content);
            Assert.DoesNotMatch(windowsDriveRegex, content);
        }

        // Verify GUI core public/internal API surface no longer exposes any jmap members.
        Type[] guiCoreTypes =
        [
            typeof(BuildCommandRequest),
            typeof(BuildCliCommand),
            typeof(BuildReportSummary),
            typeof(BuildReportReader),
            typeof(GuiSettings),
            typeof(GuiSettingsStore),
            typeof(MappingDiscovery),
        ];
        foreach (var type in guiCoreTypes)
        {
            var members = type.GetMembers(
                System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Static);
            Assert.DoesNotContain(members, m => m.Name.Contains("jmap", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void AgpPaths_CandidateOrderLowIntegrityExplicitAgpHomeAndAllUnwritableHandling()
    {
        using var langScope = Localization.UseLanguageScope("zh-Hans");
        using var workspace = new TempWorkspace("ffr-agp-candidates");

        var envAgp = Path.Combine(workspace.Root, "EnvAgp");
        var localLow = Path.Combine(workspace.Root, "LocalLow");
        var userProfile = Path.Combine(workspace.Root, "UserHome");
        var savedCustom = Path.Combine(workspace.Root, "SavedCustom");
        Directory.CreateDirectory(localLow);

        var expectedDotAgp = Path.Combine(userProfile, ".agp");
        var expectedLocalLowDotAgp = Path.Combine(localLow, ".agp");

        // 1. Integrity level RID classification & injection
        Assert.Equal(ProcessIntegrityLevel.Untrusted, ProcessIntegritySupport.ClassifyRid(0x0000).Level);
        Assert.Equal(ProcessIntegrityLevel.Low, ProcessIntegritySupport.ClassifyRid(0x1000).Level);
        Assert.True(ProcessIntegritySupport.ClassifyRid(0x1000).IsLowOrUntrusted);
        Assert.Equal(ProcessIntegrityLevel.Medium, ProcessIntegritySupport.ClassifyRid(0x2000).Level);
        Assert.Equal(ProcessIntegrityLevel.Medium, ProcessIntegritySupport.ClassifyRid(0x2100).Level);
        Assert.Equal(ProcessIntegrityLevel.High, ProcessIntegritySupport.ClassifyRid(0x3000).Level);
        Assert.Equal(ProcessIntegrityLevel.System, ProcessIntegritySupport.ClassifyRid(0x4000).Level);
        var injectedLow = ProcessIntegritySupport.DetectCurrent(
            () => ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Low));
        var mediumIntegrity = ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Medium);
        Assert.Equal(ProcessIntegrityLevel.Low, injectedLow.Level);
        Assert.Equal("低完整性（Low IL）", injectedLow.DisplayText);

        var lowOriginDir = Path.Combine(localLow, "Extracted");
        var lowSampleBin = Path.Combine(lowOriginDir, "final-fantasy-resonance-export", "bin");
        var lowSampleExe = Path.Combine(lowSampleBin, "ffr-export-gui.exe");
        var sampleOrigin = IntegrityLabelSupport.AnalyzeLabelChain(
            lowSampleExe,
            [
                new PathMandatoryLabel(lowSampleExe, false, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(lowSampleBin, true, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(lowOriginDir, true, true, true, ProcessIntegrityLevel.Low, 0x1000, false),
            ],
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow);

        // 2. Explicit AGP_HOME fails immediately without falling back when unwritable.
        var envProbed = new List<string>();
        var envFail = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: envAgp,
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow,
            writeProbeOverride: path =>
            {
                envProbed.Add(path);
                return new AgpWriteProbeResult(false, "拒绝写入 AGP_HOME");
            },
            integrityOverride: mediumIntegrity);
        Assert.False(envFail.Success);
        Assert.Equal(AgpRootSource.AgpHomeEnv, envFail.Source);
        Assert.Equal([envAgp], envProbed);
        Assert.Contains("AGP_HOME", envFail.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("不会自动回退", envFail.ErrorMessage, StringComparison.Ordinal);

        // 3. Exact candidate probe order per packs.md section 1:
        //    Windows: %USERPROFILE%\.agp -> %USERPROFILE%\AppData\LocalLow\.agp -> %USERPROFILE%\AppData\LocalLow\agp-location.txt
        //    Legacy paths (%LOCALAPPDATA%\agp, <exe>\agp-data, %USERPROFILE%\agp) are NEVER probed.
        Assert.True(AgpPaths.TrySaveLocationFile(savedCustom, out _, localAppDataLowOverride: localLow, isWindowsOverride: true));
        Assert.Equal(Path.Combine(localLow, "agp-location.txt"), AgpPaths.GetSavedLocationFilePath(localAppDataLowOverride: localLow, isWindowsOverride: true));
        Assert.Equal(savedCustom, AgpPaths.TryReadLocationFile(localAppDataLowOverride: localLow, isWindowsOverride: true));

        var probedOrderWin = new List<string>();
        var allFailed = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow,
            writeProbeOverride: path =>
            {
                probedOrderWin.Add(path);
                return new AgpWriteProbeResult(false, "权限不足");
            },
            integrityOverride: injectedLow,
            labelOriginOverride: sampleOrigin);
        Assert.False(allFailed.Success);
        Assert.Equal(
            [expectedDotAgp, expectedLocalLowDotAgp, savedCustom],
            probedOrderWin);
        Assert.Contains("AGP_HOME", allFailed.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("解除锁定", allFailed.ErrorMessage, StringComparison.Ordinal);

        // Linux/macOS: ONLY probes ~/.agp (never LocalLow or agp-location.txt).
        var probedOrderUnix = new List<string>();
        var unixFailed = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: string.Empty,
            isWindowsOverride: false,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow,
            writeProbeOverride: path =>
            {
                probedOrderUnix.Add(path);
                return new AgpWriteProbeResult(false, "permission denied");
            },
            integrityOverride: mediumIntegrity);
        Assert.False(unixFailed.Success);
        Assert.Equal([expectedDotAgp], probedOrderUnix);

        // GUI all-failed message mentions security software / Low IL, choosing folder, and admin only as last resort.
        var guiAllFailedMedium = AgpPaths.FormatAllCandidatesFailedGuiMessage(
            allFailed with { Integrity = mediumIntegrity });
        Assert.Contains("安全软件", guiAllFailedMedium, StringComparison.Ordinal);
        Assert.Contains("白名单", guiAllFailedMedium, StringComparison.Ordinal);
        Assert.Contains("选择文件夹", guiAllFailedMedium, StringComparison.Ordinal);
        Assert.Contains("最后手段", guiAllFailedMedium, StringComparison.Ordinal);

        // 4. Low IL with ~/.agp blocked picks LocalLow\.agp and formats concrete Low IL origin & repair banner.
        var lowLocalLowWin = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow,
            writeProbeOverride: path => path == expectedLocalLowDotAgp
                ? new AgpWriteProbeResult(true)
                : new AgpWriteProbeResult(false, "拒绝访问"),
            integrityOverride: injectedLow,
            labelOriginOverride: sampleOrigin);
        Assert.True(lowLocalLowWin.Success);
        Assert.Equal(expectedLocalLowDotAgp, lowLocalLowWin.AgpRoot);
        Assert.Equal(AgpRootSource.LocalAppDataLow, lowLocalLowWin.Source);
        Assert.True(lowLocalLowWin.UsedFallback);
        Assert.Equal(Path.Combine(expectedLocalLowDotAgp, "final-fantasy-resonance-export"), lowLocalLowWin.ToolRoot);

        var lowBanner = AgpPaths.FormatGuiBannerMessage(lowLocalLowWin);
        Assert.NotNull(lowBanner);
        Assert.Contains("低完整性级别", lowBanner, StringComparison.Ordinal);
        Assert.Contains($"程序文件的低完整性标记来自“{lowOriginDir}”", lowBanner, StringComparison.Ordinal);
        Assert.Contains("复制修复命令", lowBanner, StringComparison.Ordinal);
        Assert.Contains("以管理员身份修复", lowBanner, StringComparison.Ordinal);
        Assert.Contains(IntegrityLabelSupport.RecommendedMoveTargetDisplay, lowBanner, StringComparison.Ordinal);
        Assert.Contains("LocalLow", lowBanner, StringComparison.Ordinal);

        // 5. Fallback to saved LocalLow\agp-location.txt displays "数据目录：...（原因：%USERPROFILE%\.agp 不可写）".
        var savedWin = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow,
            writeProbeOverride: path => path == savedCustom
                ? new AgpWriteProbeResult(true)
                : new AgpWriteProbeResult(false, "拒绝访问"),
            integrityOverride: mediumIntegrity);
        Assert.True(savedWin.Success);
        Assert.Equal(savedCustom, savedWin.AgpRoot);
        Assert.Equal(AgpRootSource.SavedLocationFile, savedWin.Source);
        Assert.Contains("数据目录：", AgpPaths.FormatGuiBannerMessage(savedWin), StringComparison.Ordinal);
        Assert.Contains(@"%USERPROFILE%\.agp 不可写", AgpPaths.FormatGuiBannerMessage(savedWin), StringComparison.Ordinal);
        Assert.Contains("数据目录：", AgpPaths.FormatCliFallbackNotice(savedWin), StringComparison.Ordinal);
        Assert.Contains(@"%USERPROFILE%\.agp 不可写", AgpPaths.FormatCliFallbackNotice(savedWin), StringComparison.Ordinal);

        // Saved location file is NOT read if ~/.agp already succeeds.
        var defaultOkProbed = new List<string>();
        var defaultOk = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: userProfile,
            localAppDataLowOverride: localLow,
            writeProbeOverride: path =>
            {
                defaultOkProbed.Add(path);
                return new AgpWriteProbeResult(true);
            },
            integrityOverride: mediumIntegrity);
        Assert.True(defaultOk.Success);
        Assert.Equal(expectedDotAgp, defaultOk.AgpRoot);
        Assert.Equal([expectedDotAgp], defaultOkProbed);

        // 6. Real write probe creates <agpRoot>/final-fantasy-resonance-export/tmp and cleans up the probe file afterwards.
        var realProbeRoot = Path.Combine(workspace.Root, "RealProbe");
        var probeRes = AgpPaths.ProbeDirectoryWritable(realProbeRoot);
        Assert.True(probeRes.IsWritable);
        var realTmpDir = AgpPaths.GetTempDirectoryForAgpRoot(realProbeRoot);
        Assert.Equal(Path.Combine(realProbeRoot, "final-fantasy-resonance-export", "tmp"), realTmpDir);
        Assert.True(Directory.Exists(realTmpDir));
        Assert.Empty(Directory.EnumerateFiles(realTmpDir));

        // 7. User-selected directory saves %USERPROFILE%\AppData\LocalLow\agp-location.txt when writable,
        //    and still succeeds if LocalLow is blocked.
        var manualDir = Path.Combine(workspace.Root, "ManualChosen");
        var accepted = AgpPaths.TryAcceptUserSelectedAgpRoot(
            manualDir,
            mediumIntegrity,
            localAppDataLowOverride: localLow,
            isWindowsOverride: true);
        Assert.True(accepted.Success);
        Assert.True(accepted.LocationFileSaved);
        Assert.Equal(manualDir, AgpPaths.TryReadLocationFile(localAppDataLowOverride: localLow, isWindowsOverride: true));

        var blockingLocalLowPath = Path.Combine(workspace.Root, "blocked-locallow-file");
        File.WriteAllText(blockingLocalLowPath, "occupy path", Encoding.UTF8);
        var acceptedReadOnlyLocalLow = AgpPaths.TryAcceptUserSelectedAgpRoot(
            manualDir,
            mediumIntegrity,
            localAppDataLowOverride: blockingLocalLowPath,
            isWindowsOverride: true);
        Assert.True(acceptedReadOnlyLocalLow.Success);
        Assert.False(acceptedReadOnlyLocalLow.LocationFileSaved);
        Assert.NotNull(acceptedReadOnlyLocalLow.LocationFileSaveError);
    }

    [Fact]
    public void AgpPaths_TryConfigureProcessTempDirectory_RedirectsTempAndTmpToDataRootTmpOnWindowsOnly()
    {
        using var workspace = new TempWorkspace("ffr-agp-process-temp");
        var previousTemp = Environment.GetEnvironmentVariable("TEMP");
        var previousTmp = Environment.GetEnvironmentVariable("TMP");

        try
        {
            var mediumIntegrity = ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Medium);
            var resolution = AgpPaths.ResolveWritableAgpRoot(
                agpHomeEnvOverride: workspace.AgpHomeDir,
                isWindowsOverride: true,
                integrityOverride: mediumIntegrity);
            Assert.True(resolution.Success);

            var expectedTmpDir = AgpPaths.GetTempDirectoryForAgpRoot(workspace.AgpHomeDir);

            // Windows: creates <dataRoot>\tmp and redirects both TEMP and TMP to it.
            var winConfigured = AgpPaths.TryConfigureProcessTempDirectory(
                resolution,
                out var configuredDir,
                out var winError,
                isWindowsOverride: true);
            Assert.True(winConfigured);
            Assert.Null(winError);
            Assert.Equal(expectedTmpDir, configuredDir);
            Assert.True(Directory.Exists(expectedTmpDir));
            Assert.Equal(expectedTmpDir, Environment.GetEnvironmentVariable("TEMP"));
            Assert.Equal(expectedTmpDir, Environment.GetEnvironmentVariable("TMP"));

            // Non-Windows: creates tmp directory but leaves TEMP/TMP untouched.
            var sentinelTemp = Path.Combine(workspace.Root, "non-windows-sentinel");
            Environment.SetEnvironmentVariable("TEMP", sentinelTemp);
            Environment.SetEnvironmentVariable("TMP", sentinelTemp);
            var unixConfigured = AgpPaths.TryConfigureProcessTempDirectory(
                resolution,
                out var unixDir,
                out var unixError,
                isWindowsOverride: false);
            Assert.True(unixConfigured);
            Assert.Null(unixError);
            Assert.Equal(expectedTmpDir, unixDir);
            Assert.Equal(sentinelTemp, Environment.GetEnvironmentVariable("TEMP"));
            Assert.Equal(sentinelTemp, Environment.GetEnvironmentVariable("TMP"));

            // Failed resolution returns false without touching TEMP/TMP.
            var failedResolution = AgpPaths.ResolveWritableAgpRoot(
                agpHomeEnvOverride: Path.Combine(workspace.Root, "UnwritableEnv"),
                isWindowsOverride: true,
                writeProbeOverride: _ => new AgpWriteProbeResult(false, "拒绝访问"),
                integrityOverride: mediumIntegrity);
            Assert.False(failedResolution.Success);

            var failedConfigured = AgpPaths.TryConfigureProcessTempDirectory(
                failedResolution,
                out var failedDir,
                out var failedError,
                isWindowsOverride: true);
            Assert.False(failedConfigured);
            Assert.Null(failedDir);
            Assert.False(string.IsNullOrWhiteSpace(failedError));
            Assert.Equal(sentinelTemp, Environment.GetEnvironmentVariable("TEMP"));
            Assert.Equal(sentinelTemp, Environment.GetEnvironmentVariable("TMP"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMP", previousTemp);
            Environment.SetEnvironmentVariable("TMP", previousTmp);
        }
    }

    [Fact]
    public async Task Ue4ssCleanupElevation_BuildsRequiredArgsParsesResultFilesAndHandlesUacCancellation()
    {
        using var workspace = new TempWorkspace("ffr-gui-elevation");
        var fixedTime = new DateTimeOffset(2026, 11, 27, 15, 20, 30, TimeSpan.FromHours(9));

        // 1. Result file path format and same-second collision handling.
        var resultPath1 = Ue4ssCleanupElevation.BuildElevatedResultFilePath(workspace.AgpHomeDir, fixedTime);
        var expectedLogsDir = AgpPaths.GetLogsDirectoryForAgpRoot(workspace.AgpHomeDir);
        Assert.Equal(Path.Combine(expectedLogsDir, "uninstall-elevated-20261127-152030.json"), resultPath1);

        Directory.CreateDirectory(expectedLogsDir);
        await File.WriteAllTextAsync(resultPath1, "{}");
        var resultPath2 = Ue4ssCleanupElevation.BuildElevatedResultFilePath(workspace.AgpHomeDir, fixedTime);
        Assert.Equal(Path.Combine(expectedLogsDir, "uninstall-elevated-20261127-152030-2.json"), resultPath2);

        // 2. Elevated arguments always contain --agp-home, --result-file, --yes (and optional --include-foreign / --lang)
        //    and round-trip cleanly through FfrExport's real CLI parser.
        var reqOwn = new ElevatedCleanupRequest(
            GameDirectory: "/games/FINAL FANTASY RESONANCE",
            IncludeForeign: false,
            ActiveAgpRoot: workspace.AgpHomeDir,
            ResultFilePath: resultPath2,
            Language: "zh-Hans");
        var argsOwn = Ue4ssCleanupElevation.BuildElevatedUninstallArguments(reqOwn);
        Assert.Equal("uninstall-ue4ss", argsOwn[0]);
        Assert.Contains("--yes", argsOwn);
        Assert.Contains("--agp-home", argsOwn);
        Assert.Contains(workspace.AgpHomeDir, argsOwn);
        Assert.Contains("--result-file", argsOwn);
        Assert.Contains(resultPath2, argsOwn);
        Assert.Contains("--lang", argsOwn);
        Assert.Contains("zh-Hans", argsOwn);
        Assert.DoesNotContain("--include-foreign", argsOwn);

        var parsedOwn = UsmapFetcher.ParseUninstallUe4ssArgs(argsOwn.Skip(1).ToArray());
        Assert.Equal("/games/FINAL FANTASY RESONANCE", parsedOwn.GameDirectory);
        Assert.True(parsedOwn.Yes);
        Assert.False(parsedOwn.IncludeForeign);
        Assert.Equal(workspace.AgpHomeDir, parsedOwn.AgpHome);
        Assert.Equal(resultPath2, parsedOwn.ResultFile);

        var reqForeign = reqOwn with { IncludeForeign = true, Language = "ja" };
        var argsForeign = Ue4ssCleanupElevation.BuildElevatedUninstallArguments(reqForeign);
        Assert.Contains("--include-foreign", argsForeign);
        var parsedForeign = UsmapFetcher.ParseUninstallUe4ssArgs(argsForeign.Skip(1).ToArray());
        Assert.True(parsedForeign.IncludeForeign);
        Assert.True(parsedForeign.Yes);
        Assert.Equal(workspace.AgpHomeDir, parsedForeign.AgpHome);
        Assert.Equal(resultPath2, parsedForeign.ResultFile);

        // 3. ProcessStartInfo uses ShellExecute + runas without redirected stdio.
        var startInfo = Ue4ssCleanupElevation.CreateElevatedStartInfo("/app/ffr-export.exe", argsForeign);
        Assert.True(startInfo.UseShellExecute);
        Assert.Equal("runas", startInfo.Verb);
        Assert.False(startInfo.RedirectStandardOutput);
        Assert.False(startInfo.RedirectStandardError);
        Assert.Contains("--agp-home", startInfo.ArgumentList);
        Assert.Contains("--result-file", startInfo.ArgumentList);
        Assert.Contains("--yes", startInfo.ArgumentList);

        // 4. UAC "No" (Win32Exception NativeErrorCode = 1223) returns UacCancelled without throwing.
        using (Localization.UseLanguageScope("zh-Hans"))
        {
            var uacCancelRun = await Ue4ssCleanupElevation.RunElevatedAsync(
                "/app/ffr-export.exe",
                reqOwn,
                processRunnerOverride: _ => throw new Win32Exception(Ue4ssCleanupElevation.ErrorCancelled, "Operation canceled by user"));
            Assert.True(uacCancelRun.UacCancelled);
            Assert.Null(uacCancelRun.ExitCode);
            Assert.Null(uacCancelRun.LaunchError);
            var cancelLog = Ue4ssCleanupElevation.FormatResultForLog(uacCancelRun);
            Assert.Contains(cancelLog, line => line.Contains("已取消，没有做任何更改", StringComparison.Ordinal));
            Assert.Contains("已取消，没有做任何更改", Ue4ssCleanupElevation.FormatResultSummaryForDialog(uacCancelRun), StringComparison.Ordinal);
        }

        // 5. Simulated elevated run writing a valid result JSON file is parsed and formatted cleanly.
        var successResultFile = Path.Combine(expectedLogsDir, "uninstall-elevated-success.json");
        var reqSuccess = reqForeign with { ResultFilePath = successResultFile };
        var syntheticDoc = new Ue4ssCleanupResultDocument(
            Format: 1,
            Status: ProgressProtocol.CleanupStatusCompleted,
            Outcome: "backed_up_foreign_install",
            ExitCode: 0,
            RemovedFiles: 6,
            RemovedDirs: 2,
            RemainingFilesInUe4ss: 0,
            BackupDirectory: Path.Combine(workspace.AgpHomeDir, "final-fantasy-resonance-export", "ue4ss-backup", "20261127-152030"),
            BlockedPath: null,
            Reason: null,
            Message: "Moved non-managed UE4SS to backup.",
            Messages: ["Moved non-managed UE4SS to backup.", "Archived .usmap files are unaffected."]);

        using (Localization.UseLanguageScope("en"))
        {
            var elevatedSuccess = await Ue4ssCleanupElevation.RunElevatedAsync(
                "/app/ffr-export.exe",
                reqSuccess,
                processRunnerOverride: si =>
                {
                    Assert.True(si.UseShellExecute);
                    Assert.Equal("runas", si.Verb);
                    TextOutput.WriteTextAtomic(successResultFile, ProgressProtocol.SerializeUe4ssCleanupResult(syntheticDoc));
                    return Task.FromResult(0);
                });

            Assert.False(elevatedSuccess.UacCancelled);
            Assert.Equal(0, elevatedSuccess.ExitCode);
            Assert.Null(elevatedSuccess.ReadError);
            Assert.NotNull(elevatedSuccess.Result);
            Assert.Equal(ProgressProtocol.CleanupStatusCompleted, elevatedSuccess.Result.Status);
            Assert.Equal(6, elevatedSuccess.Result.RemovedFiles);
            Assert.Equal(syntheticDoc.BackupDirectory, elevatedSuccess.Result.BackupDirectory);

            var formattedLog = string.Join("\n", Ue4ssCleanupElevation.FormatResultForLog(elevatedSuccess));
            Assert.Contains("exit code: 0", formattedLog, StringComparison.Ordinal);
            Assert.Contains("removed 6 file(s) and 2 director(ies)", formattedLog, StringComparison.Ordinal);
            Assert.Contains(syntheticDoc.BackupDirectory!, formattedLog, StringComparison.Ordinal);
            Assert.Contains("Moved non-managed UE4SS to backup.", formattedLog, StringComparison.Ordinal);
        }

        // 6. Missing or corrupt result files degrade safely with a clear error message.
        Assert.False(Ue4ssCleanupElevation.TryReadResultFile(Path.Combine(workspace.Root, "missing.json"), out var missingDoc, out var missingErr));
        Assert.Null(missingDoc);
        Assert.False(string.IsNullOrWhiteSpace(missingErr));

        var corruptFile = Path.Combine(workspace.Root, "corrupt-result.json");
        await File.WriteAllTextAsync(corruptFile, "{ not valid json");
        Assert.False(Ue4ssCleanupElevation.TryReadResultFile(corruptFile, out var corruptDoc, out var corruptErr));
        Assert.Null(corruptDoc);
        Assert.False(string.IsNullOrWhiteSpace(corruptErr));
    }

    [Fact]
    public async Task UsmapFetchElevation_BuildsRequiredArgsTailsProgressLogParsesResultsHandlesUacAndLowIlHint()
    {
        using var workspace = new TempWorkspace("ffr-gui-fetch-elevation");
        var fixedTime = new DateTimeOffset(2026, 11, 30, 12, 34, 56, TimeSpan.FromHours(9));
        var expectedLogsDir = AgpPaths.GetLogsDirectoryForAgpRoot(workspace.AgpHomeDir);

        // 1. Result and log file paths use fetch-elevated-<timestamp>.* and avoid same-second collisions.
        var resultPath1 = UsmapFetchElevation.BuildElevatedResultFilePath(workspace.AgpHomeDir, fixedTime);
        var logPath1 = UsmapFetchElevation.BuildElevatedLogFilePath(workspace.AgpHomeDir, fixedTime);
        Assert.Equal(Path.Combine(expectedLogsDir, "fetch-elevated-20261130-123456.json"), resultPath1);
        Assert.Equal(Path.Combine(expectedLogsDir, "fetch-elevated-20261130-123456.log"), logPath1);

        Directory.CreateDirectory(expectedLogsDir);
        await File.WriteAllTextAsync(resultPath1, "{}");
        await File.WriteAllTextAsync(logPath1, string.Empty);
        var resultPath2 = UsmapFetchElevation.BuildElevatedResultFilePath(workspace.AgpHomeDir, fixedTime);
        var logPath2 = UsmapFetchElevation.BuildElevatedLogFilePath(workspace.AgpHomeDir, fixedTime);
        Assert.Equal(Path.Combine(expectedLogsDir, "fetch-elevated-20261130-123456-2.json"), resultPath2);
        Assert.Equal(Path.Combine(expectedLogsDir, "fetch-elevated-20261130-123456-2.log"), logPath2);

        // 2. Elevated arguments always contain --yes, --agp-home, --result-file, --log-file, --progress-json,
        //    plus original --game, --timeout, and --lang, and round-trip cleanly through CLI parser.
        var req = new ElevatedFetchUsmapRequest(
            GameDirectory: "/games/FINAL FANTASY RESONANCE",
            ActiveAgpRoot: workspace.AgpHomeDir,
            ResultFilePath: resultPath2,
            LogFilePath: logPath2,
            TimeoutSeconds: 240,
            Language: "zh-Hans");
        var args = UsmapFetchElevation.BuildElevatedFetchArguments(req);
        Assert.Equal("fetch-usmap", args[0]);
        Assert.Contains("--game", args);
        Assert.Contains("/games/FINAL FANTASY RESONANCE", args);
        Assert.Contains("--timeout", args);
        Assert.Contains("240", args);
        Assert.Contains("--yes", args);
        Assert.Contains("--progress-json", args);
        Assert.Contains("--agp-home", args);
        Assert.Contains(workspace.AgpHomeDir, args);
        Assert.Contains("--result-file", args);
        Assert.Contains(resultPath2, args);
        Assert.Contains("--log-file", args);
        Assert.Contains(logPath2, args);
        Assert.Contains("--lang", args);
        Assert.Contains("zh-Hans", args);

        var parsed = UsmapFetcher.ParseFetchUsmapArgs(args.Skip(1).ToArray());
        Assert.Equal("/games/FINAL FANTASY RESONANCE", parsed.GameDirectory);
        Assert.Equal(240, parsed.TimeoutSeconds);
        Assert.True(parsed.Yes);
        Assert.True(parsed.ProgressJson);
        Assert.Equal(workspace.AgpHomeDir, parsed.AgpHome);
        Assert.Equal(resultPath2, parsed.ResultFile);
        Assert.Equal(logPath2, parsed.LogFile);

        // 3. ProcessStartInfo uses ShellExecute + runas without redirected stdio.
        var startInfo = UsmapFetchElevation.CreateElevatedStartInfo("/app/ffr-export.exe", args);
        Assert.True(startInfo.UseShellExecute);
        Assert.Equal("runas", startInfo.Verb);
        Assert.False(startInfo.RedirectStandardOutput);
        Assert.False(startInfo.RedirectStandardError);
        Assert.Contains("--yes", startInfo.ArgumentList);
        Assert.Contains("--agp-home", startInfo.ArgumentList);
        Assert.Contains("--result-file", startInfo.ArgumentList);
        Assert.Contains("--log-file", startInfo.ArgumentList);

        // 4. ElevatedLogFileTailer reads shared log incrementally with FileShare.ReadWrite and handles split UTF-8 lines.
        var incrementalLogPath = Path.Combine(expectedLogsDir, "tail-incremental.log");
        var tailer = new ElevatedLogFileTailer(incrementalLogPath);
        Assert.Empty(tailer.ReadNewLines());

        using (var writer = TextOutput.CreateSharedLogStreamWriter(incrementalLogPath))
        {
            writer.WriteLine(ProgressProtocol.FormatProgressLine(1, 6, "检查环境"));
            var chunk1 = tailer.ReadNewLines();
            var line1 = Assert.Single(chunk1);
            Assert.True(BuildCliCommand.TryParseStepProgress(line1, out var step1));
            Assert.Equal(1, step1.CurrentStep);
            Assert.Equal(6, step1.TotalSteps);
            Assert.Equal("检查环境", step1.Title);

            // Partial line without trailing newline is buffered until newline arrives.
            writer.Write("部分中文行");
            writer.Flush();
            Assert.Empty(tailer.ReadNewLines());

            writer.WriteLine("已完成");
            var chunk2 = tailer.ReadNewLines();
            Assert.Equal(["部分中文行已完成"], chunk2);

            writer.Write("末尾无换行");
            writer.Flush();
        }

        Assert.Equal(["末尾无换行"], tailer.ReadNewLines(flushTrailingPartial: true));

        // 5. Simulated elevated fetch streams @@progress + human log lines live, parses final result JSON, and resolves .usmap.
        var liveResultFile = Path.Combine(expectedLogsDir, "fetch-elevated-live.json");
        var liveLogFile = Path.Combine(expectedLogsDir, "fetch-elevated-live.log");
        var archivedUsmapPath = Path.Combine(
            AgpPaths.GetUsmapDirectoryForAgpRoot(workspace.AgpHomeDir),
            "FFRS-24250053-abcd1234.usmap");
        var liveReq = req with { ResultFilePath = liveResultFile, LogFilePath = liveLogFile, Language = "en" };

        var observedSteps = new List<StepProgress>();
        var observedHumanLines = new List<string>();
        string? observedProtocolUsmap = null;

        using (Localization.UseLanguageScope("en"))
        {
            var runResult = await UsmapFetchElevation.RunElevatedAsync(
                "/app/ffr-export.exe",
                liveReq,
                onLogLine: line =>
                {
                    if (BuildCliCommand.TryParseStepProgress(line, out var step))
                    {
                        lock (observedSteps)
                        {
                            observedSteps.Add(step);
                        }
                    }

                    if (BuildCliCommand.TryParseFetchedUsmapPath(line, out var u))
                    {
                        observedProtocolUsmap = u;
                    }

                    if (!ProgressProtocol.IsMachineProtocolLine(line))
                    {
                        lock (observedHumanLines)
                        {
                            observedHumanLines.Add(line);
                        }
                    }
                },
                processRunnerOverride: async si =>
                {
                    Assert.True(si.UseShellExecute);
                    Assert.Equal("runas", si.Verb);

                    using (var logWriter = TextOutput.CreateSharedLogStreamWriter(liveLogFile))
                    {
                        logWriter.WriteLine(ProgressProtocol.FormatProgressLine(1, 6, "Check environment"));
                        logWriter.WriteLine("==> Step 1/6: Check environment");
                        await Task.Delay(35);

                        logWriter.WriteLine(ProgressProtocol.FormatProgressLine(2, 6, "Install UE4SS"));
                        logWriter.WriteLine("Installed UE4SS v4.0.0");
                        await Task.Delay(35);

                        logWriter.WriteLine(ProgressProtocol.FormatProgressLine(5, 6, "Archive .usmap"));
                        logWriter.WriteLine(ProgressProtocol.FormatUsmapLine(archivedUsmapPath));
                        logWriter.WriteLine($"Saved .usmap: {archivedUsmapPath}");

                        logWriter.WriteLine(ProgressProtocol.FormatProgressLine(6, 6, "Clean up temp mod"));
                    }

                    var doc = new FetchUsmapResultDocument(
                        Format: 1,
                        Status: ProgressProtocol.FetchStatusCompleted,
                        ExitCode: 0,
                        IntegrityLevel: "High (0x3000)",
                        UsmapPath: archivedUsmapPath,
                        SourceUsmapPath: "/games/FFRS/FFRS/Binaries/Win64/ue4ss/FFRS.usmap",
                        InstalledUe4ss: true,
                        Message: $"Saved .usmap: {archivedUsmapPath}");
                    TextOutput.WriteTextAtomic(liveResultFile, ProgressProtocol.SerializeFetchUsmapResult(doc));
                    return 0;
                },
                pollIntervalOverride: TimeSpan.FromMilliseconds(15));

            Assert.False(runResult.UacCancelled);
            Assert.Equal(0, runResult.ExitCode);
            Assert.Null(runResult.ReadError);
            Assert.NotNull(runResult.Result);
            Assert.Equal(ProgressProtocol.FetchStatusCompleted, runResult.Result.Status);
            Assert.Equal("High (0x3000)", runResult.Result.IntegrityLevel);
            Assert.Equal(archivedUsmapPath, runResult.Result.UsmapPath);
            Assert.Equal(archivedUsmapPath, UsmapFetchElevation.ResolveFetchedUsmapPath(runResult, observedProtocolUsmap));

            Assert.Equal([1, 2, 5, 6], observedSteps.Select(s => s.CurrentStep).ToArray());
            Assert.All(observedSteps, s => Assert.Equal(6, s.TotalSteps));
            Assert.Contains("Installed UE4SS v4.0.0", observedHumanLines);
            Assert.Equal(archivedUsmapPath, observedProtocolUsmap);

            var formattedLog = string.Join("\n", UsmapFetchElevation.FormatResultForLog(runResult));
            Assert.Contains("exit code: 0", formattedLog, StringComparison.Ordinal);
            Assert.Contains(archivedUsmapPath, formattedLog, StringComparison.Ordinal);
        }

        // 6. UAC "No" (Win32Exception NativeErrorCode = 1223) returns UacCancelled and reports no changes made.
        using (Localization.UseLanguageScope("zh-Hans"))
        {
            var uacCancel = await UsmapFetchElevation.RunElevatedAsync(
                "/app/ffr-export.exe",
                req,
                processRunnerOverride: _ => throw new Win32Exception(UsmapFetchElevation.ErrorCancelled, "Operation canceled by user"));
            Assert.True(uacCancel.UacCancelled);
            Assert.Null(uacCancel.ExitCode);
            Assert.Null(uacCancel.LaunchError);
            Assert.Contains(
                UsmapFetchElevation.FormatResultForLog(uacCancel),
                line => line.Contains("已取消，没有做任何更改", StringComparison.Ordinal));
            Assert.Contains(
                "已取消，没有做任何更改",
                UsmapFetchElevation.FormatResultSummaryForDialog(uacCancel),
                StringComparison.Ordinal);
        }

        // 7. Elevation dialog content includes the extra zip unblock explanation ONLY under Low / Untrusted IL.
        var mediumIntegrity = ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Medium);
        var lowIntegrity = ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Low);
        var untrustedIntegrity = ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Untrusted);

        using (Localization.UseLanguageScope("zh-Hans"))
        {
            var mediumDialog = UsmapFetchElevation.BuildElevationDialogContent(@"C:\Game\Win64\dwmapi.dll", mediumIntegrity);
            Assert.Equal("以管理员身份获取 .usmap", mediumDialog.ElevateButtonText);
            Assert.Equal("取消", mediumDialog.CancelButtonText);
            Assert.Null(mediumDialog.LowIntegrityHint);

            var lowDialog = UsmapFetchElevation.BuildElevationDialogContent(@"C:\Game\Win64\dwmapi.dll", lowIntegrity);
            Assert.NotNull(lowDialog.LowIntegrityHint);
            Assert.Contains("低完整性标记", lowDialog.LowIntegrityHint, StringComparison.Ordinal);
            Assert.Contains("右键 zip", lowDialog.LowIntegrityHint, StringComparison.Ordinal);
            Assert.Contains("解除锁定", lowDialog.LowIntegrityHint, StringComparison.Ordinal);
            Assert.Contains("资源管理器重新解压", lowDialog.LowIntegrityHint, StringComparison.Ordinal);

            var untrustedDialog = UsmapFetchElevation.BuildElevationDialogContent(@"C:\Game\Win64", untrustedIntegrity);
            Assert.NotNull(untrustedDialog.LowIntegrityHint);
        }

        using (Localization.UseLanguageScope("en"))
        {
            var lowDialogEn = UsmapFetchElevation.BuildElevationDialogContent(@"C:\Game\Win64", lowIntegrity);
            Assert.Equal("Fetch .usmap as Administrator", lowDialogEn.ElevateButtonText);
            Assert.Equal("Cancel", lowDialogEn.CancelButtonText);
            Assert.NotNull(lowDialogEn.LowIntegrityHint);
            Assert.Contains("Low IL", lowDialogEn.LowIntegrityHint, StringComparison.Ordinal);
            Assert.Contains("Unblock", lowDialogEn.LowIntegrityHint, StringComparison.Ordinal);
        }

        using (Localization.UseLanguageScope("ja"))
        {
            var lowDialogJa = UsmapFetchElevation.BuildElevationDialogContent(@"C:\Game\Win64", lowIntegrity);
            Assert.Equal("管理者として .usmap を取得", lowDialogJa.ElevateButtonText);
            Assert.Equal("キャンセル", lowDialogJa.CancelButtonText);
            Assert.NotNull(lowDialogJa.LowIntegrityHint);
            Assert.Contains("ブロック解除", lowDialogJa.LowIntegrityHint, StringComparison.Ordinal);
        }

        // 8. Missing or corrupt result JSON degrades safely with a clear error message.
        Assert.False(UsmapFetchElevation.TryReadResultFile(Path.Combine(workspace.Root, "no-such-fetch.json"), out var missingDoc, out var missingErr));
        Assert.Null(missingDoc);
        Assert.False(string.IsNullOrWhiteSpace(missingErr));

        var badJsonFile = Path.Combine(workspace.Root, "bad-fetch.json");
        await File.WriteAllTextAsync(badJsonFile, "{ invalid");
        Assert.False(UsmapFetchElevation.TryReadResultFile(badJsonFile, out var badDoc, out var badErr));
        Assert.Null(badDoc);
        Assert.False(string.IsNullOrWhiteSpace(badErr));
    }

    private static (string ExecutablePath, string[] PrefixArgs) ResolveDirectFfrExportInvocation()
    {
        var apphostName = OperatingSystem.IsWindows() ? "FfrExport.exe" : "FfrExport";
        var apphostPath = Path.Combine(AppContext.BaseDirectory, apphostName);
        if (File.Exists(apphostPath)
            && (OperatingSystem.IsWindows() || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_ROOT"))))
        {
            return (apphostPath, []);
        }

        var ffrExportDll = Path.Combine(AppContext.BaseDirectory, "FfrExport.dll");
        Assert.True(File.Exists(ffrExportDll), $"找不到 FfrExport.dll：{ffrExportDll}");
        return (ResolveDotnetForTest(), ["exec", ffrExportDll]);
    }

    private static string CopyFakeFfrDbTo(string directory)
    {
        var sourceDir = Path.Combine(AppContext.BaseDirectory, "fake-ffr-db");
        Directory.CreateDirectory(directory);
        foreach (var srcFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, srcFile);
            var dstFile = Path.Combine(directory, relative);
            var dstParent = Path.GetDirectoryName(dstFile);
            if (!string.IsNullOrEmpty(dstParent))
            {
                Directory.CreateDirectory(dstParent);
            }

            File.Copy(srcFile, dstFile, overwrite: true);
        }

        var exeName = OperatingSystem.IsWindows() ? "FfrExport.FakeFfrDb.exe" : "FfrExport.FakeFfrDb";
        var exePath = Path.Combine(directory, exeName);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                exePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return exePath;
    }

    private static string ResolveDotnetForTest()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            var candidate = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var repoDotnet = Path.Combine(
            TestHarness.FindRepoRoot(),
            ".deps",
            "dotnet",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return File.Exists(repoDotnet) ? repoDotnet : "dotnet";
    }
}
