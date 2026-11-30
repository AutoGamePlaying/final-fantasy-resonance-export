using System.Text;
using System.Text.Json;
using FfrExport.Gui.Core;
using Xunit;

namespace FfrExport.Tests;

public sealed class AgpLayoutAndMigrationTests
{
    [Fact]
    public void DatabaseStagingPublisher_PromotesToDbRotatesSinglePreviousAndCleansEmptyStaging()
    {
        using var workspace = new TempWorkspace("ffr-staging-publish");
        var dbDir = AgpPaths.GetDbDirectoryForAgpRoot(workspace.AgpHomeDir);
        var previousDir = AgpPaths.GetDbPreviousDirectoryForAgpRoot(workspace.AgpHomeDir);
        var t1 = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.FromHours(9));

        // Build #1: staging -> db/ (no previous yet, empty staging removed).
        var staging1 = DatabaseStagingPublisher.AllocateStagingDirectory(dbDir, t1);
        Assert.Equal(Path.Combine(dbDir, "staging-20261130-100000"), staging1);
        WriteStagedArtifacts(staging1, "v1");

        var res1 = DatabaseStagingPublisher.PublishFromStaging(dbDir, staging1);
        Assert.Equal(Path.Combine(dbDir, "ffr.sqlite"), res1.DatabasePath);
        Assert.Equal(Path.Combine(dbDir, "ffr.sqlite.build.json"), res1.BuildMetadataPath);
        Assert.Equal(Path.Combine(dbDir, "ffr.sqlite.manifest.json"), res1.DbManifestPath);
        Assert.Null(res1.PreviousDirectory);
        Assert.Empty(res1.BackedUpFiles);
        Assert.Equal("v1", ReadDbMarker(dbDir, "ffr.sqlite"));
        Assert.Equal("v1", ReadDbMarker(dbDir, "ffr.sqlite.build.json"));
        Assert.Equal("v1", ReadDbMarker(dbDir, "ffr.sqlite.manifest.json"));
        Assert.False(Directory.Exists(previousDir));
        Assert.False(Directory.Exists(staging1));

        // Build #2: v1 moves to db/previous/, v2 promoted to db/.
        var staging2 = DatabaseStagingPublisher.AllocateStagingDirectory(dbDir, t1.AddMinutes(1));
        WriteStagedArtifacts(staging2, "v2");

        var res2 = DatabaseStagingPublisher.PublishFromStaging(dbDir, staging2);
        Assert.Equal(previousDir, res2.PreviousDirectory);
        Assert.Equal(3, res2.BackedUpFiles.Count);
        Assert.Equal("v2", ReadDbMarker(dbDir, "ffr.sqlite"));
        Assert.Equal("v2", ReadDbMarker(dbDir, "ffr.sqlite.build.json"));
        Assert.Equal("v2", ReadDbMarker(dbDir, "ffr.sqlite.manifest.json"));
        Assert.Equal("v1", ReadDbMarker(previousDir, "ffr.sqlite"));
        Assert.Equal("v1", ReadDbMarker(previousDir, "ffr.sqlite.build.json"));
        Assert.Equal("v1", ReadDbMarker(previousDir, "ffr.sqlite.manifest.json"));
        Assert.False(Directory.Exists(staging2));

        // Build #3: v2 replaces db/previous/ (v1 discarded, only 1 prior version retained), v3 in db/.
        var staging3 = DatabaseStagingPublisher.AllocateStagingDirectory(dbDir, t1.AddMinutes(2));
        WriteStagedArtifacts(staging3, "v3");

        var res3 = DatabaseStagingPublisher.PublishFromStaging(dbDir, staging3);
        Assert.Equal(previousDir, res3.PreviousDirectory);
        Assert.Equal("v3", ReadDbMarker(dbDir, "ffr.sqlite"));
        Assert.Equal("v2", ReadDbMarker(previousDir, "ffr.sqlite"));
        Assert.Equal("v2", ReadDbMarker(previousDir, "ffr.sqlite.build.json"));
        Assert.Equal("v2", ReadDbMarker(previousDir, "ffr.sqlite.manifest.json"));
        Assert.False(Directory.Exists(staging3));
        Assert.Empty(Directory.EnumerateDirectories(dbDir, ".previous-*"));
    }

    [Fact]
    public void DatabaseStagingPublisher_InjectedFileInUsePreservesStagingAndRollsBackDbAcrossLanguages()
    {
        using var workspace = new TempWorkspace("ffr-staging-inuse-di");
        var dbDir = AgpPaths.GetDbDirectoryForAgpRoot(workspace.AgpHomeDir);
        var previousDir = AgpPaths.GetDbPreviousDirectoryForAgpRoot(workspace.AgpHomeDir);
        var t0 = new DateTimeOffset(2026, 11, 30, 11, 0, 0, TimeSpan.FromHours(9));

        // Seed v1 in db/previous/ and v2 in db/.
        var s1 = DatabaseStagingPublisher.AllocateStagingDirectory(dbDir, t0);
        WriteStagedArtifacts(s1, "v1");
        DatabaseStagingPublisher.PublishFromStaging(dbDir, s1);

        var s2 = DatabaseStagingPublisher.AllocateStagingDirectory(dbDir, t0.AddMinutes(1));
        WriteStagedArtifacts(s2, "v2");
        DatabaseStagingPublisher.PublishFromStaging(dbDir, s2);

        // 1. Pre-flight lock on current db/ffr.sqlite -> throws DatabaseInUseException; db/, previous/, staging all intact.
        var s3 = DatabaseStagingPublisher.AllocateStagingDirectory(dbDir, t0.AddMinutes(2));
        WriteStagedArtifacts(s3, "v3");
        var currentSqlite = Path.Combine(dbDir, "ffr.sqlite");

        var preFlightOps = new InjectedLockDatabaseFileOperations(
            lockOnEnsurePath: currentSqlite,
            lockOnMoveSourcePath: null);

        foreach (var (lang, expectedSnippet) in new[]
        {
            ("en", "Close any program currently using the database"),
            ("zh-Hans", "先关闭正在使用数据库的程序"),
            ("ja", "データベースを使用中のプログラム"),
        })
        {
            using var langScope = Localization.UseLanguageScope(lang);
            var ex = Assert.Throws<DatabaseInUseException>(() =>
                DatabaseStagingPublisher.PublishFromStaging(dbDir, s3, fileOpsOverride: preFlightOps));
            Assert.Equal(currentSqlite, ex.LockedPath);
            Assert.Equal(s3, ex.StagingDirectory);
            Assert.Contains(expectedSnippet, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(s3, ex.Message, StringComparison.Ordinal);
        }

        Assert.Equal("v2", ReadDbMarker(dbDir, "ffr.sqlite"));
        Assert.Equal("v1", ReadDbMarker(previousDir, "ffr.sqlite"));
        Assert.Equal("v3", ReadDbMarker(s3, "ffr.sqlite"));
        Assert.Equal("v3", ReadDbMarker(s3, "ffr.sqlite.build.json"));
        Assert.Equal("v3", ReadDbMarker(s3, "ffr.sqlite.manifest.json"));

        // 2. Mid-move sharing violation on ffr.sqlite.build.json after ffr.sqlite already moved -> rolls back completely.
        var midMoveOps = new InjectedLockDatabaseFileOperations(
            lockOnEnsurePath: null,
            lockOnMoveSourcePath: Path.Combine(dbDir, "ffr.sqlite.build.json"));
        using (Localization.UseLanguageScope("en"))
        {
            var midEx = Assert.Throws<DatabaseInUseException>(() =>
                DatabaseStagingPublisher.PublishFromStaging(dbDir, s3, fileOpsOverride: midMoveOps));
            Assert.Equal(Path.Combine(dbDir, "ffr.sqlite.build.json"), midEx.LockedPath);
            Assert.Equal(s3, midEx.StagingDirectory);
        }

        Assert.Equal("v2", ReadDbMarker(dbDir, "ffr.sqlite"));
        Assert.Equal("v2", ReadDbMarker(dbDir, "ffr.sqlite.build.json"));
        Assert.Equal("v2", ReadDbMarker(dbDir, "ffr.sqlite.manifest.json"));
        Assert.Equal("v1", ReadDbMarker(previousDir, "ffr.sqlite"));
        Assert.Equal("v3", ReadDbMarker(s3, "ffr.sqlite"));
        Assert.Empty(Directory.EnumerateDirectories(dbDir, ".previous-*"));

        // 3. Once unlocked, publishing from the preserved staging directory succeeds cleanly.
        var recovered = DatabaseStagingPublisher.PublishFromStaging(dbDir, s3);
        Assert.Equal("v3", ReadDbMarker(dbDir, "ffr.sqlite"));
        Assert.Equal("v2", ReadDbMarker(previousDir, "ffr.sqlite"));
        Assert.False(Directory.Exists(s3));
        Assert.Equal(Path.Combine(dbDir, "ffr.sqlite"), recovered.DatabasePath);
    }

    [SkippableFact]
    public async Task DatabaseStagingPublisher_WindowsRealFileShareNoneLockPreservesStagingAndRecoversAfterUnlock()
    {
        if (!OperatingSystem.IsWindows())
        {
            TestSkip.Skip(
                "Real OS FileShare.None locking is enforced only on Windows; "
                + "Linux is covered by DatabaseStagingPublisher_InjectedFileInUsePreservesStagingAndRollsBackDbAcrossLanguages.");
        }

        using var workspace = new TempWorkspace("ffr-staging-win-lock");
        var (gameDir, usmapPath, fakeDbExe) = await CreateMinimalBuildDbFixtureAsync(workspace.Root);
        var dbDir = AgpPaths.GetDbDirectoryForAgpRoot(workspace.AgpHomeDir);
        var currentSqlite = Path.Combine(dbDir, "ffr.sqlite");

        // 1. First build establishes db/ffr.sqlite.
        var first = await TestHarness.RunCliAsync(
            ["--lang", "en", "build-db", "--game", gameDir, "--usmap", usmapPath, "--ffr-db", fakeDbExe, "--agp-home", workspace.AgpHomeDir],
            agpHome: workspace.AgpHomeDir);
        Assert.True(first.ExitCode == 0, $"stdout:\n{first.Stdout}\nstderr:\n{first.Stderr}");
        Assert.True(File.Exists(currentSqlite));

        // 2. Hold db/ffr.sqlite exclusively via FileShare.None (does not rely on icacls).
        string preservedStagingDir;
        using (new FileStream(currentSqlite, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var lockedRun = await TestHarness.RunCliAsync(
                ["--lang", "en", "build-db", "--game", gameDir, "--usmap", usmapPath, "--ffr-db", fakeDbExe, "--agp-home", workspace.AgpHomeDir],
                agpHome: workspace.AgpHomeDir);
            Assert.Equal(ProgressProtocol.ExitCodeFileInUse, lockedRun.ExitCode);
            Assert.Contains("Close any program currently using the database", lockedRun.Stderr, StringComparison.OrdinalIgnoreCase);

            preservedStagingDir = Assert.Single(Directory.EnumerateDirectories(dbDir, "staging-*"));
            Assert.True(File.Exists(Path.Combine(preservedStagingDir, "ffr.sqlite")));
            Assert.True(File.Exists(Path.Combine(preservedStagingDir, "ffr.sqlite.build.json")));
            Assert.True(File.Exists(Path.Combine(preservedStagingDir, "ffr.sqlite.manifest.json")));
            Assert.True(File.Exists(currentSqlite));
        }

        // 3. Releasing the lock allows promotion from the preserved staging directory to succeed.
        var published = DatabaseStagingPublisher.PublishFromStaging(dbDir, preservedStagingDir);
        Assert.Equal(currentSqlite, published.DatabasePath);
        Assert.True(File.Exists(Path.Combine(dbDir, "previous", "ffr.sqlite")));
        Assert.False(Directory.Exists(preservedStagingDir));
    }

    [Fact]
    public async Task BuildDbCli_DefaultStagingPreviousKeepJsonToExportAndExplicitOutIsolation()
    {
        using var workspace = new TempWorkspace("ffr-builddb-layout");
        var (gameDir, usmapPath, fakeDbExe) = await CreateMinimalBuildDbFixtureAsync(workspace.Root);

        var customAgpRoot = Path.Combine(workspace.Root, "custom-agp-root");
        var dbDir = AgpPaths.GetDbDirectoryForAgpRoot(customAgpRoot);
        var previousDir = AgpPaths.GetDbPreviousDirectoryForAgpRoot(customAgpRoot);
        var exportDir = AgpPaths.GetExportDirectoryForAgpRoot(customAgpRoot);

        // 1. --agp-home overrides AGP_HOME env var and builds into <customAgpRoot>/final-fantasy-resonance-export/db/.
        var run1 = await TestHarness.RunCliAsync(
            ["--lang", "en", "build-db", "--game", gameDir, "--usmap", usmapPath, "--ffr-db", fakeDbExe, "--agp-home", customAgpRoot],
            agpHome: workspace.AgpHomeDir);
        Assert.True(run1.ExitCode == 0, $"stdout:\n{run1.Stdout}\nstderr:\n{run1.Stderr}");
        Assert.True(File.Exists(Path.Combine(dbDir, "ffr.sqlite")));
        Assert.True(File.Exists(Path.Combine(dbDir, "ffr.sqlite.build.json")));
        Assert.True(File.Exists(Path.Combine(dbDir, "ffr.sqlite.manifest.json")));
        Assert.False(Directory.Exists(previousDir));
        Assert.Empty(Directory.EnumerateDirectories(dbDir, "staging-*"));
        Assert.False(File.Exists(AgpPaths.GetCurrentDatabaseFilePathForAgpRoot(workspace.AgpHomeDir)));

        // 2. Second build with --keep-json rotates previous DB into db/previous/ and moves JSON into <project>/export/.
        var run2 = await TestHarness.RunCliAsync(
            ["--lang", "en", "build-db", "--game", gameDir, "--usmap", usmapPath, "--ffr-db", fakeDbExe, "--agp-home", customAgpRoot, "--keep-json"],
            agpHome: workspace.AgpHomeDir);
        Assert.True(run2.ExitCode == 0, $"stdout:\n{run2.Stdout}\nstderr:\n{run2.Stderr}");
        Assert.True(File.Exists(Path.Combine(dbDir, "ffr.sqlite")));
        Assert.True(File.Exists(Path.Combine(previousDir, "ffr.sqlite")));
        Assert.True(File.Exists(Path.Combine(previousDir, "ffr.sqlite.build.json")));
        Assert.True(File.Exists(Path.Combine(previousDir, "ffr.sqlite.manifest.json")));
        Assert.True(Directory.Exists(Path.Combine(exportDir, "export")));
        Assert.True(Directory.Exists(Path.Combine(exportDir, "inventory")));
        Assert.True(Directory.Exists(Path.Combine(exportDir, "export-full")));
        Assert.Empty(Directory.EnumerateDirectories(dbDir, "staging-*"));

        // 3. Explicit --out writes only to that directory and leaves db/ and db/previous/ untouched.
        var dbBefore = File.GetLastWriteTimeUtc(Path.Combine(dbDir, "ffr.sqlite"));
        var explicitOut = Path.Combine(workspace.Root, "explicit-out");
        var run3 = await TestHarness.RunCliAsync(
            ["--lang", "en", "build-db", "--game", gameDir, "--usmap", usmapPath, "--ffr-db", fakeDbExe, "--out", explicitOut],
            agpHome: customAgpRoot);
        Assert.True(run3.ExitCode == 0, $"stdout:\n{run3.Stdout}\nstderr:\n{run3.Stderr}");
        Assert.True(File.Exists(Path.Combine(explicitOut, "ffr.sqlite")));
        Assert.True(File.Exists(Path.Combine(explicitOut, "ffr.sqlite.build.json")));
        Assert.True(File.Exists(Path.Combine(explicitOut, "ffr.sqlite.manifest.json")));
        Assert.Equal(dbBefore, File.GetLastWriteTimeUtc(Path.Combine(dbDir, "ffr.sqlite")));
    }

    [Fact]
    public void AgpMigration_MovesLegacyDataCopiesCurrentDbHandlesConflictsRepeatsDryRunAndPreservesBackups()
    {
        using var langScope = Localization.UseLanguageScope("zh-Hans");
        using var workspace = new TempWorkspace("ffr-agp-migration");

        var targetAgpRoot = Path.Combine(workspace.Root, "target-dot-agp");
        var targetToolRoot = AgpPaths.ResolveToolRootForAgpRoot(targetAgpRoot);
        var legacySource1 = Path.Combine(workspace.Root, "legacy-localappdata", "agp", "ffr-export");
        var legacySource2 = Path.Combine(workspace.Root, "legacy-portable", "agp-data", "ffr-export");

        // Populate legacySource1 with usmap, downloads -> cache, ue4ss-backup, logs, settings.json, and two legacy output DBs.
        WriteFile(Path.Combine(legacySource1, "usmap", "FFRS-old.usmap"), "usmap-1");
        WriteFile(Path.Combine(legacySource1, "downloads", "UE4SS_v4.0.0.zip"), "zip-bytes");
        WriteFile(Path.Combine(legacySource1, "ue4ss-backup", "20261126-100000", "dwmapi.dll"), "backup-dwmapi-1");
        WriteFile(Path.Combine(legacySource1, "logs", "gui-20261126-100000.log"), "log-1");
        WriteFile(
            Path.Combine(legacySource1, "settings.json"),
            JsonSerializer.Serialize(new
            {
                output_root_directory = Path.Combine(legacySource1, "output"),
                language = "ja",
            }));

        var oldDbDir = Path.Combine(legacySource1, "output", "ffr-24250000");
        var newDbDir = Path.Combine(legacySource1, "output", "ffr-24250053");
        WriteFile(Path.Combine(oldDbDir, "ffr.sqlite"), "old-sqlite");
        WriteFile(Path.Combine(oldDbDir, "ffr.sqlite.build.json"), """{"command":"build-db","status":"completed"}""");
        File.SetLastWriteTimeUtc(Path.Combine(oldDbDir, "ffr.sqlite"), new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc));

        WriteFile(Path.Combine(newDbDir, "ffr.sqlite"), "newest-sqlite");
        WriteFile(Path.Combine(newDbDir, "ffr.sqlite.build.json"), """{"command":"build-db","status":"completed"}""");
        WriteFile(Path.Combine(newDbDir, "ffr.sqlite.manifest.json"), """{"format":1}""");
        File.SetLastWriteTimeUtc(Path.Combine(newDbDir, "ffr.sqlite"), new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc));

        // Populate legacySource2 with a conflicting usmap AND a conflicting ue4ss-backup file.
        WriteFile(Path.Combine(legacySource2, "usmap", "FFRS-old.usmap"), "usmap-2-conflict");
        WriteFile(Path.Combine(legacySource2, "ue4ss-backup", "20261126-100000", "dwmapi.dll"), "backup-dwmapi-2-conflict");

        // Pre-populate a file in target to also verify target-side conflict preservation.
        WriteFile(Path.Combine(targetToolRoot, "logs", "gui-20261126-100000.log"), "existing-target-log");

        var fixedTime = new DateTimeOffset(2026, 11, 30, 12, 30, 0, TimeSpan.FromHours(9));

        // 1. Dry-run reports planned moves, conflicts, and current DB copy without changing a single file on disk.
        var dryReport = AgpMigration.Migrate(
            targetAgpRoot: targetAgpRoot,
            dryRun: true,
            explicitLegacySourcesOverride: [legacySource1, legacySource2],
            nowOverride: fixedTime);
        Assert.True(dryReport.DryRun);
        Assert.True(dryReport.HasAnyAction);
        Assert.NotEmpty(dryReport.MovedFiles);
        Assert.NotEmpty(dryReport.ConflictFiles);
        Assert.Equal(3, dryReport.CopiedCurrentDatabaseFiles.Count);
        Assert.Empty(dryReport.Failures);
        Assert.True(File.Exists(Path.Combine(legacySource1, "usmap", "FFRS-old.usmap")));
        Assert.False(File.Exists(Path.Combine(legacySource1, AgpMigration.MigratedMarkerFileName)));
        Assert.False(File.Exists(Path.Combine(targetToolRoot, "db", "ffr.sqlite")));
        Assert.False(File.Exists(Path.Combine(targetToolRoot, "cache", "UE4SS_v4.0.0.zip")));

        // 2. Real migration moves files, maps downloads/ -> cache/, saves conflicts to migrated-conflicts/,
        //    copies latest legacy DB into db/, normalizes legacy default output_root_directory, and writes MIGRATED-TO.txt.
        var report = AgpMigration.Migrate(
            targetAgpRoot: targetAgpRoot,
            dryRun: false,
            explicitLegacySourcesOverride: [legacySource1, legacySource2],
            nowOverride: fixedTime);
        Assert.False(report.DryRun);
        Assert.Empty(report.Failures);
        Assert.Equal(targetToolRoot, report.TargetToolRoot);

        // downloads/ mapped to cache/
        Assert.Equal("zip-bytes", File.ReadAllText(Path.Combine(targetToolRoot, "cache", "UE4SS_v4.0.0.zip"), Encoding.UTF8));
        Assert.False(File.Exists(Path.Combine(legacySource1, "downloads", "UE4SS_v4.0.0.zip")));

        // usmap and ue4ss-backup moved from source 1; conflicting copies from source 2 and target preserved in migrated-conflicts/
        Assert.Equal("usmap-1", File.ReadAllText(Path.Combine(targetToolRoot, "usmap", "FFRS-old.usmap"), Encoding.UTF8));
        Assert.Equal("backup-dwmapi-1", File.ReadAllText(Path.Combine(targetToolRoot, "ue4ss-backup", "20261126-100000", "dwmapi.dll"), Encoding.UTF8));
        Assert.Equal("existing-target-log", File.ReadAllText(Path.Combine(targetToolRoot, "logs", "gui-20261126-100000.log"), Encoding.UTF8));

        Assert.NotNull(report.ConflictDirectory);
        Assert.Equal(Path.Combine(targetToolRoot, "migrated-conflicts", "20261130-123000"), report.ConflictDirectory);
        Assert.Equal("log-1", File.ReadAllText(Path.Combine(report.ConflictDirectory!, "logs", "gui-20261126-100000.log"), Encoding.UTF8));
        Assert.Equal("usmap-2-conflict", File.ReadAllText(Path.Combine(report.ConflictDirectory!, "usmap", "FFRS-old.usmap"), Encoding.UTF8));
        Assert.Equal(
            "backup-dwmapi-2-conflict",
            File.ReadAllText(Path.Combine(report.ConflictDirectory!, "ue4ss-backup", "20261126-100000", "dwmapi.dll"), Encoding.UTF8));

        // Latest legacy DB copied into db/ alongside its build.json and manifest.json.
        Assert.Equal("newest-sqlite", File.ReadAllText(Path.Combine(targetToolRoot, "db", "ffr.sqlite"), Encoding.UTF8));
        Assert.True(File.Exists(Path.Combine(targetToolRoot, "db", "ffr.sqlite.build.json")));
        Assert.True(File.Exists(Path.Combine(targetToolRoot, "db", "ffr.sqlite.manifest.json")));

        // Migrated settings.json cleared legacy default output_root_directory while preserving language="ja".
        var migratedSettings = GuiSettingsStore.Load(AgpPaths.GetSettingsFilePathForAgpRoot(targetAgpRoot));
        Assert.Null(migratedSettings.OutputRootDirectory);
        Assert.Equal("ja", migratedSettings.Language);

        // MIGRATED-TO.txt written in both legacy roots pointing to targetToolRoot.
        foreach (var src in new[] { legacySource1, legacySource2 })
        {
            var marker = Path.Combine(src, AgpMigration.MigratedMarkerFileName);
            Assert.True(File.Exists(marker));
            Assert.Contains(targetToolRoot, File.ReadAllText(marker, Encoding.UTF8), StringComparison.Ordinal);
        }

        // GUI log lines explain what moved and where.
        var guiLines = AgpMigration.FormatGuiLogLines(report);
        Assert.Contains(guiLines, line => line.Contains(targetToolRoot, StringComparison.Ordinal));
        Assert.Contains(guiLines, line => line.Contains(legacySource1, StringComparison.Ordinal));
        Assert.Contains(guiLines, line => line.Contains("db", StringComparison.Ordinal));
        Assert.Contains(guiLines, line => line.Contains("migrated-conflicts", StringComparison.Ordinal));

        // 3. Repeat run sees MIGRATED-TO.txt and skips both sources safely.
        var repeatReport = AgpMigration.Migrate(
            targetAgpRoot: targetAgpRoot,
            dryRun: false,
            explicitLegacySourcesOverride: [legacySource1, legacySource2],
            nowOverride: fixedTime.AddMinutes(5));
        Assert.False(repeatReport.HasAnyAction);
        Assert.Empty(repeatReport.MovedFiles);
        Assert.Empty(repeatReport.ConflictFiles);
        Assert.Empty(repeatReport.Failures);
        Assert.All(repeatReport.Sources, s => Assert.True(s.SkippedAlreadyMigrated));
    }

    [Fact]
    public void AgpMigration_CrossVolumeCopyVerifyDeleteAndUnmovableBackupPreservation()
    {
        using var langScope = Localization.UseLanguageScope("en");
        using var workspace = new TempWorkspace("ffr-agp-mig-xvol");

        var targetAgpRoot = Path.Combine(workspace.Root, "target-agp");
        var legacySource = Path.Combine(workspace.Root, "legacy-src", "ffr-export");
        var normalFile = Path.Combine(legacySource, "usmap", "FFRS.usmap");
        var backupFile = Path.Combine(legacySource, "ue4ss-backup", "20261126-120000", "UE4SS.dll");
        WriteFile(normalFile, "usmap-payload-12345");
        WriteFile(backupFile, "important-user-ue4ss-backup");

        // 1. Cross-volume move succeeds via copy -> size+SHA256 verify -> delete source.
        var crossVolOps = new SimulatedMigrationFileOperations(forceCrossVolume: true);
        var xvolReport = AgpMigration.Migrate(
            targetAgpRoot: targetAgpRoot,
            dryRun: false,
            explicitLegacySourcesOverride: [legacySource],
            fileOpsOverride: crossVolOps);
        Assert.Empty(xvolReport.Failures);
        Assert.Equal(2, xvolReport.MovedFiles.Count);
        Assert.All(xvolReport.MovedFiles, f => Assert.True(f.UsedCrossVolumeCopy));
        Assert.False(File.Exists(normalFile));
        Assert.False(File.Exists(backupFile));
        Assert.Equal("usmap-payload-12345", File.ReadAllText(Path.Combine(targetAgpRoot, "final-fantasy-resonance-export", "usmap", "FFRS.usmap"), Encoding.UTF8));
        Assert.Equal("important-user-ue4ss-backup", File.ReadAllText(Path.Combine(targetAgpRoot, "final-fantasy-resonance-export", "ue4ss-backup", "20261126-120000", "UE4SS.dll"), Encoding.UTF8));

        // 2. Hash mismatch during cross-volume verification keeps source intact and leaves no target file.
        var legacyCorrupt = Path.Combine(workspace.Root, "legacy-corrupt", "ffr-export");
        var corruptBackup = Path.Combine(legacyCorrupt, "ue4ss-backup", "20261126-130000", "dwmapi.dll");
        var okFile = Path.Combine(legacyCorrupt, "logs", "cli-20261126-130000.log");
        WriteFile(corruptBackup, "precious-backup");
        WriteFile(okFile, "normal-log");

        var corruptOps = new SimulatedMigrationFileOperations(
            forceCrossVolume: true,
            corruptHashForSourceFileName: "dwmapi.dll");
        var failReport = AgpMigration.Migrate(
            targetAgpRoot: targetAgpRoot,
            dryRun: false,
            explicitLegacySourcesOverride: [legacyCorrupt],
            fileOpsOverride: corruptOps);

        // Non-failing file still moved (migration never aborts), while backup stayed safely in place with IsBackupPreserved=true.
        Assert.Single(failReport.MovedFiles);
        Assert.True(File.Exists(Path.Combine(targetAgpRoot, "final-fantasy-resonance-export", "logs", "cli-20261126-130000.log")));
        var failure = Assert.Single(failReport.Failures);
        Assert.True(failure.IsBackupPreserved);
        Assert.Equal(corruptBackup, failure.SourcePath);
        Assert.True(File.Exists(corruptBackup));
        Assert.Equal("precious-backup", File.ReadAllText(corruptBackup, Encoding.UTF8));
        Assert.False(File.Exists(Path.Combine(targetAgpRoot, "final-fantasy-resonance-export", "ue4ss-backup", "20261126-130000", "dwmapi.dll")));
        Assert.False(File.Exists(Path.Combine(legacyCorrupt, AgpMigration.MigratedMarkerFileName)));

        var cliLines = AgpMigration.FormatCliLines(failReport);
        Assert.Contains(cliLines, line => line.Contains("kept intact in place", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AgpMigration_DiscoversAllLegacySourcesAndAutoMigrationSkipsAgpHomeOverride()
    {
        using var workspace = new TempWorkspace("ffr-agp-mig-discover");
        var targetRoot = Path.Combine(workspace.Root, "target", "final-fantasy-resonance-export");
        var localAppData = Path.Combine(workspace.Root, "WinLocalAppData");
        var localLow = Path.Combine(workspace.Root, "WinLocalLow");
        var userProfile = Path.Combine(workspace.Root, "WinUserProfile");
        var exeDir = Path.Combine(workspace.Root, "WinExeDir");
        var savedLegacyRoot = Path.Combine(workspace.Root, "SavedLegacyAgp");

        var win1 = Path.Combine(localAppData, "agp", "ffr-export");
        var win2 = Path.Combine(localLow, "agp", "ffr-export");
        var win3 = Path.Combine(exeDir, "agp-data", "ffr-export");
        var win4 = Path.Combine(userProfile, "agp", "ffr-export");
        var win5 = Path.Combine(savedLegacyRoot, "ffr-export");
        foreach (var dir in new[] { win1, win2, win3, win4, win5 })
        {
            Directory.CreateDirectory(dir);
        }

        Directory.CreateDirectory(exeDir);
        File.WriteAllText(Path.Combine(exeDir, AgpPaths.SavedLocationFileName), savedLegacyRoot + "\n", Encoding.UTF8);

        var discoveredWin = AgpMigration.DiscoverLegacySourceDirectories(
            targetToolRoot: targetRoot,
            isWindowsOverride: true,
            localAppDataOverride: localAppData,
            localAppDataLowOverride: localLow,
            userProfileOverride: userProfile,
            executableDirectoryOverride: exeDir);
        Assert.Equal([win1, win2, win3, win4, win5], discoveredWin);

        // RunAutoIfApplicable skips when root came from explicit AGP_HOME env override.
        var envResolution = AgpPaths.ResolveWritableAgpRoot(agpHomeEnvOverride: workspace.AgpHomeDir);
        Assert.Equal(AgpRootSource.AgpHomeEnv, envResolution.Source);
        Assert.Null(AgpMigration.RunAutoIfApplicable(envResolution));
    }

    [Fact]
    public void AgpMigration_MovesLocalLowFallbackBackToDefaultDotAgpAndPreservesOtherProjects()
    {
        using var langScope = Localization.UseLanguageScope("zh-Hans");
        using var workspace = new TempWorkspace("ffr-agp-locallow-return");

        var fakeUserProfile = Path.Combine(workspace.Root, "FakeUserProfile");
        var fakeLocalLow = Path.Combine(fakeUserProfile, "AppData", "LocalLow");
        var fakeLocalAppData = Path.Combine(fakeUserProfile, "AppData", "Local");
        var fakeExeDir = Path.Combine(workspace.Root, "FakeBin");
        Directory.CreateDirectory(fakeExeDir);

        // Target is default ~/.agp under fakeUserProfile.
        var defaultDotAgp = Path.Combine(fakeUserProfile, ".agp");
        var targetToolRoot = AgpPaths.ResolveToolRootForAgpRoot(defaultDotAgp);

        // Seed LocalLow\.agp\final-fantasy-resonance-export (Low IL fallback per packs.md section 7.7)
        var localLowFallbackToolDir = Path.Combine(fakeLocalLow, ".agp", AgpPaths.ToolFolderName);
        WriteFile(Path.Combine(localLowFallbackToolDir, "db", "ffr.sqlite"), "locallow-db-v1");
        WriteFile(Path.Combine(localLowFallbackToolDir, "db", "ffr.sqlite.build.json"), """{"command":"build-db","status":"completed"}""");
        WriteFile(Path.Combine(localLowFallbackToolDir, "db", "ffr.sqlite.manifest.json"), """{"format":1}""");
        WriteFile(Path.Combine(localLowFallbackToolDir, "usmap", "FFRS-low.usmap"), "locallow-usmap");
        WriteFile(Path.Combine(localLowFallbackToolDir, "ue4ss-backup", "20261130-100000", "dwmapi.dll"), "locallow-ue4ss-backup");
        WriteFile(
            Path.Combine(localLowFallbackToolDir, "settings.json"),
            JsonSerializer.Serialize(new
            {
                output_root_directory = Path.Combine(localLowFallbackToolDir, "db"),
                language = "zh-Hans",
            }));

        // Seed sibling project under LocalLow\.agp\agp — MUST NEVER be touched (each tool migrates only its own project folder).
        var siblingProjectFile = Path.Combine(fakeLocalLow, ".agp", "agp", "config.toml");
        WriteFile(siblingProjectFile, "framework_only = true\n");

        // Also seed legacy section-6 location LocalLow\agp\ffr-export to confirm it stays in the migration list.
        var legacyLocalLowDir = Path.Combine(fakeLocalLow, "agp", "ffr-export");
        WriteFile(Path.Combine(legacyLocalLowDir, "logs", "legacy-locallow.log"), "old-locallow-log");

        // Pre-seed a conflicting usmap in target to ensure conflicts never overwrite and go to migrated-conflicts/.
        WriteFile(Path.Combine(targetToolRoot, "usmap", "FFRS-low.usmap"), "existing-target-usmap");

        var fixedTime = new DateTimeOffset(2026, 11, 30, 14, 0, 0, TimeSpan.FromHours(9));

        // 1. While still running at Low IL, RunAutoIfApplicable must NOT pull data out of LocalLow\.agp.
        var lowSampleBin = Path.Combine(fakeLocalLow, AgpPaths.ToolFolderName, AgpPaths.BinSubfolderName);
        var lowSampleExe = Path.Combine(lowSampleBin, "ffr-export-gui.exe");
        var lowIlOrigin = IntegrityLabelSupport.AnalyzeLabelChain(
            lowSampleExe,
            [
                new PathMandatoryLabel(lowSampleExe, false, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(lowSampleBin, true, true, true, ProcessIntegrityLevel.Low, 0x1000, true),
                new PathMandatoryLabel(fakeLocalLow, true, true, true, ProcessIntegrityLevel.Low, 0x1000, false),
            ],
            isWindowsOverride: true,
            userProfileOverride: fakeUserProfile,
            localAppDataLowOverride: fakeLocalLow);
        var lowIlResolution = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: fakeUserProfile,
            localAppDataLowOverride: fakeLocalLow,
            integrityOverride: ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Low),
            labelOriginOverride: lowIlOrigin);
        Assert.True(lowIlResolution.Success);
        var lowAutoReport = AgpMigration.RunAutoIfApplicable(
            lowIlResolution,
            executableDirectoryOverride: fakeExeDir,
            localAppDataLowOverride: fakeLocalLow,
            userProfileOverride: fakeUserProfile,
            localAppDataOverride: fakeLocalAppData,
            nowOverride: fixedTime);
        Assert.NotNull(lowAutoReport);
        Assert.True(File.Exists(Path.Combine(localLowFallbackToolDir, "db", "ffr.sqlite")));
        Assert.False(File.Exists(Path.Combine(localLowFallbackToolDir, AgpMigration.MigratedMarkerFileName)));

        // 2. Running normally (Medium IL) with ~/.agp writable automatically moves LocalLow\.agp\final-fantasy-resonance-export
        //    (and legacy LocalLow\agp\ffr-export) into ~/.agp\final-fantasy-resonance-export following section 6 rules.
        var normalResolution = AgpPaths.ResolveWritableAgpRoot(
            agpHomeEnvOverride: string.Empty,
            isWindowsOverride: true,
            userProfileOverride: fakeUserProfile,
            localAppDataLowOverride: fakeLocalLow,
            integrityOverride: ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Medium));
        Assert.True(normalResolution.Success);
        Assert.Equal(AgpRootSource.DefaultDotAgp, normalResolution.Source);
        Assert.Equal(defaultDotAgp, normalResolution.AgpRoot);

        var returnReport = AgpMigration.RunAutoIfApplicable(
            normalResolution,
            executableDirectoryOverride: fakeExeDir,
            localAppDataLowOverride: fakeLocalLow,
            userProfileOverride: fakeUserProfile,
            localAppDataOverride: fakeLocalAppData,
            nowOverride: fixedTime);
        Assert.NotNull(returnReport);
        Assert.Empty(returnReport!.Failures);
        Assert.True(returnReport.HasAnyAction);

        // Database, backup, settings, and legacy LocalLow log all landed under ~/.agp\final-fantasy-resonance-export.
        Assert.Equal("locallow-db-v1", File.ReadAllText(Path.Combine(targetToolRoot, "db", "ffr.sqlite"), Encoding.UTF8));
        Assert.True(File.Exists(Path.Combine(targetToolRoot, "db", "ffr.sqlite.build.json")));
        Assert.True(File.Exists(Path.Combine(targetToolRoot, "db", "ffr.sqlite.manifest.json")));
        Assert.Equal(
            "locallow-ue4ss-backup",
            File.ReadAllText(Path.Combine(targetToolRoot, "ue4ss-backup", "20261130-100000", "dwmapi.dll"), Encoding.UTF8));
        Assert.Equal("old-locallow-log", File.ReadAllText(Path.Combine(targetToolRoot, "logs", "legacy-locallow.log"), Encoding.UTF8));

        // Settings normalized LocalLow default db path back to null while preserving language.
        var migratedSettings = GuiSettingsStore.Load(AgpPaths.GetSettingsFilePathForAgpRoot(defaultDotAgp));
        Assert.Null(migratedSettings.OutputRootDirectory);
        Assert.Equal("zh-Hans", migratedSettings.Language);

        // Existing target file was NOT overwritten; conflicting file moved to migrated-conflicts/.
        Assert.Equal("existing-target-usmap", File.ReadAllText(Path.Combine(targetToolRoot, "usmap", "FFRS-low.usmap"), Encoding.UTF8));
        Assert.NotNull(returnReport.ConflictDirectory);
        Assert.Equal(
            "locallow-usmap",
            File.ReadAllText(Path.Combine(returnReport.ConflictDirectory!, "usmap", "FFRS-low.usmap"), Encoding.UTF8));

        // MIGRATED-TO.txt written in LocalLow\.agp\final-fantasy-resonance-export; sibling project untouched.
        Assert.True(File.Exists(Path.Combine(localLowFallbackToolDir, AgpMigration.MigratedMarkerFileName)));
        Assert.True(File.Exists(siblingProjectFile));
        Assert.Equal("framework_only = true\n", File.ReadAllText(siblingProjectFile, Encoding.UTF8));

        // 3. Repeat run skips cleanly via MIGRATED-TO.txt.
        var repeatReport = AgpMigration.RunAutoIfApplicable(
            normalResolution,
            executableDirectoryOverride: fakeExeDir,
            localAppDataLowOverride: fakeLocalLow,
            userProfileOverride: fakeUserProfile,
            localAppDataOverride: fakeLocalAppData,
            nowOverride: fixedTime.AddMinutes(1));
        Assert.NotNull(repeatReport);
        Assert.False(repeatReport!.HasAnyAction);

        // 4. Explicit `migrate --agp-home <tempAgp>` with a fake LocalLow directory also migrates LocalLow\.agp back.
        var tempAgpHome = Path.Combine(workspace.Root, "temp-agp-home");
        var secondFakeLocalLow = Path.Combine(workspace.Root, "SecondFakeLocalLow");
        var secondFallbackDir = Path.Combine(secondFakeLocalLow, ".agp", AgpPaths.ToolFolderName);
        WriteFile(Path.Combine(secondFallbackDir, "cache", "UE4SS_v4.0.0.zip"), "cached-zip");

        var cliMigrateOut = new StringWriter();
        var cliMigrateExit = Program.RunMigrate(
            ["--agp-home", tempAgpHome],
            outputOverride: cliMigrateOut,
            isWindowsOverride: true,
            localAppDataLowOverride: secondFakeLocalLow,
            userProfileOverride: Path.Combine(workspace.Root, "UnusedProfile"),
            localAppDataOverride: Path.Combine(workspace.Root, "UnusedLocalAppData"),
            integrityOverride: ProcessIntegritySupport.FromLevel(ProcessIntegrityLevel.Medium));
        Assert.Equal(0, cliMigrateExit);
        Assert.Equal(
            "cached-zip",
            File.ReadAllText(Path.Combine(tempAgpHome, AgpPaths.ToolFolderName, "cache", "UE4SS_v4.0.0.zip"), Encoding.UTF8));
        Assert.True(File.Exists(Path.Combine(secondFallbackDir, AgpMigration.MigratedMarkerFileName)));
    }

    [Fact]
    public async Task MigrateCli_SupportsDryRunRealRunAndIdempotentRepeat()
    {
        using var workspace = new TempWorkspace("ffr-cli-migrate");
        var targetAgp = Path.Combine(workspace.Root, "new-agp-root");
        var legacyIsolatedDir = Path.Combine(workspace.Root, "legacy-isolated", "ffr-export");
        WriteFile(Path.Combine(legacyIsolatedDir, "usmap", "FFRS-cli.usmap"), "cli-usmap");
        WriteFile(Path.Combine(legacyIsolatedDir, "downloads", "UE4SS_v4.0.0.zip"), "cli-zip");

        // 1. Cross-platform isolated test of Program.RunMigrate (--dry-run, real run, repeat run, invalid flag).
        using (Localization.UseLanguageScope("en"))
        {
            var dryOut = new StringWriter();
            var dryExit = Program.RunMigrate(
                ["--dry-run", "--agp-home", targetAgp],
                outputOverride: dryOut,
                explicitLegacySourcesOverride: [legacyIsolatedDir]);
            Assert.Equal(0, dryExit);
            Assert.Contains("[dry-run]", dryOut.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(legacyIsolatedDir, "usmap", "FFRS-cli.usmap")));
            Assert.False(File.Exists(Path.Combine(targetAgp, "final-fantasy-resonance-export", "usmap", "FFRS-cli.usmap")));

            var runOut = new StringWriter();
            var runExit = Program.RunMigrate(
                ["--agp-home", targetAgp],
                outputOverride: runOut,
                explicitLegacySourcesOverride: [legacyIsolatedDir]);
            Assert.Equal(0, runExit);
            Assert.Equal("cli-usmap", File.ReadAllText(Path.Combine(targetAgp, "final-fantasy-resonance-export", "usmap", "FFRS-cli.usmap"), Encoding.UTF8));
            Assert.Equal("cli-zip", File.ReadAllText(Path.Combine(targetAgp, "final-fantasy-resonance-export", "cache", "UE4SS_v4.0.0.zip"), Encoding.UTF8));
            Assert.True(File.Exists(Path.Combine(legacyIsolatedDir, AgpMigration.MigratedMarkerFileName)));

            var repeatOut = new StringWriter();
            var repeatExit = Program.RunMigrate(
                ["--agp-home", targetAgp],
                outputOverride: repeatOut,
                explicitLegacySourcesOverride: [legacyIsolatedDir]);
            Assert.Equal(0, repeatExit);
            Assert.Contains("MIGRATED-TO.txt", repeatOut.ToString(), StringComparison.Ordinal);

            Assert.Throws<ArgumentException>(() => Program.RunMigrate(["--unknown-flag"], outputOverride: new StringWriter()));
        }

        // 2. Real CLI subprocess smoke check (read-only --dry-run, --help, and bad option on all platforms).
        var helpRes = await TestHarness.RunCliAsync(["--help"], agpHome: workspace.AgpHomeDir);
        Assert.Equal(0, helpRes.ExitCode);
        Assert.Contains("migrate", helpRes.Stdout, StringComparison.Ordinal);

        var badArgRes = await TestHarness.RunCliAsync(["--lang", "en", "migrate", "--bogus"], agpHome: workspace.AgpHomeDir);
        Assert.Equal(2, badArgRes.ExitCode);

        var safeDrySubprocess = await TestHarness.RunCliAsync(
            ["--lang", "en", "migrate", "--dry-run", "--agp-home", targetAgp],
            agpHome: workspace.AgpHomeDir);
        Assert.True(safeDrySubprocess.ExitCode == 0, $"stdout:\n{safeDrySubprocess.Stdout}\nstderr:\n{safeDrySubprocess.Stderr}");

        // 3. On Unix, HOME and XDG_DATA_HOME fully isolate child process discovery, so also run end-to-end mutating CLI.
        if (!OperatingSystem.IsWindows())
        {
            var sandboxHome = Path.Combine(workspace.Root, "unix-sandbox-home");
            var sandboxXdg = Path.Combine(workspace.Root, "unix-sandbox-xdg");
            var targetUnixAgp = Path.Combine(workspace.Root, "unix-target-agp");
            var legacyUnixDir = Path.Combine(sandboxXdg, "agp", "ffr-export");
            Directory.CreateDirectory(sandboxHome);
            WriteFile(Path.Combine(legacyUnixDir, "usmap", "FFRS-unix.usmap"), "unix-usmap");
            WriteFile(Path.Combine(legacyUnixDir, "downloads", "UE4SS_v4.0.0.zip"), "unix-zip");

            var unixEnv = new Dictionary<string, string?>
            {
                ["HOME"] = sandboxHome,
                ["XDG_DATA_HOME"] = sandboxXdg,
            };

            var unixDry = await TestHarness.RunCliAsync(
                ["--lang", "en", "migrate", "--dry-run", "--agp-home", targetUnixAgp],
                agpHome: workspace.AgpHomeDir,
                extraEnv: unixEnv);
            Assert.True(unixDry.ExitCode == 0, $"stdout:\n{unixDry.Stdout}\nstderr:\n{unixDry.Stderr}");
            Assert.True(File.Exists(Path.Combine(legacyUnixDir, "usmap", "FFRS-unix.usmap")));

            var unixRun = await TestHarness.RunCliAsync(
                ["--lang", "en", "migrate", "--agp-home", targetUnixAgp],
                agpHome: workspace.AgpHomeDir,
                extraEnv: unixEnv);
            Assert.True(unixRun.ExitCode == 0, $"stdout:\n{unixRun.Stdout}\nstderr:\n{unixRun.Stderr}");
            Assert.Equal("unix-usmap", File.ReadAllText(Path.Combine(targetUnixAgp, "final-fantasy-resonance-export", "usmap", "FFRS-unix.usmap"), Encoding.UTF8));
            Assert.Equal("unix-zip", File.ReadAllText(Path.Combine(targetUnixAgp, "final-fantasy-resonance-export", "cache", "UE4SS_v4.0.0.zip"), Encoding.UTF8));
            Assert.True(File.Exists(Path.Combine(legacyUnixDir, AgpMigration.MigratedMarkerFileName)));
        }
    }

    private static void WriteStagedArtifacts(string stagingDir, string marker)
    {
        WriteFile(Path.Combine(stagingDir, "ffr.sqlite"), $"SQLite:{marker}");
        WriteFile(Path.Combine(stagingDir, "ffr.sqlite.build.json"), $"Build:{marker}");
        WriteFile(Path.Combine(stagingDir, "ffr.sqlite.manifest.json"), $"Manifest:{marker}");
    }

    private static string ReadDbMarker(string dir, string fileName)
    {
        var text = File.ReadAllText(Path.Combine(dir, fileName), Encoding.UTF8);
        var idx = text.IndexOf(':');
        return idx >= 0 ? text[(idx + 1)..] : text;
    }

    private static void WriteFile(string path, string content)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    private static async Task<(string GameDir, string UsmapPath, string FakeDbExe)> CreateMinimalBuildDbFixtureAsync(string root)
    {
        var gameDir = Path.Combine(root, "Synthetic Game");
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

        var usmapPath = Path.Combine(root, "Mappings.usmap");
        await File.WriteAllBytesAsync(usmapPath, SyntheticFixtureBuilder.BuildUsmap());

        var sourceDir = Path.Combine(AppContext.BaseDirectory, "fake-ffr-db");
        var fakeDbDir = Path.Combine(root, "fake-db");
        Directory.CreateDirectory(fakeDbDir);
        foreach (var srcFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, srcFile);
            var dstFile = Path.Combine(fakeDbDir, relative);
            var dstParent = Path.GetDirectoryName(dstFile);
            if (!string.IsNullOrEmpty(dstParent))
            {
                Directory.CreateDirectory(dstParent);
            }

            File.Copy(srcFile, dstFile, overwrite: true);
        }

        var exeName = OperatingSystem.IsWindows() ? "FfrExport.FakeFfrDb.exe" : "FfrExport.FakeFfrDb";
        var exePath = Path.Combine(fakeDbDir, exeName);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                exePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return (gameDir, usmapPath, exePath);
    }

    private sealed class InjectedLockDatabaseFileOperations : IDatabaseFileOperations
    {
        private readonly string? _lockOnEnsurePath;
        private readonly string? _lockOnMoveSourcePath;
        private readonly IDatabaseFileOperations _inner = PhysicalDatabaseFileOperations.Instance;

        public InjectedLockDatabaseFileOperations(string? lockOnEnsurePath, string? lockOnMoveSourcePath)
        {
            _lockOnEnsurePath = lockOnEnsurePath;
            _lockOnMoveSourcePath = lockOnMoveSourcePath;
        }

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void EnsureFileNotInUse(string path)
        {
            if (_lockOnEnsurePath is not null
                && string.Equals(Path.GetFullPath(path), Path.GetFullPath(_lockOnEnsurePath), StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    "The process cannot access the file because it is being used by another process.",
                    unchecked((int)0x80070020));
            }

            _inner.EnsureFileNotInUse(path);
        }

        public void MoveFile(string sourcePath, string destinationPath)
        {
            if (_lockOnMoveSourcePath is not null
                && string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(_lockOnMoveSourcePath), StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    "The process cannot access the file because it is being used by another process.",
                    unchecked((int)0x80070020));
            }

            _inner.MoveFile(sourcePath, destinationPath);
        }

        public void MoveDirectory(string sourcePath, string destinationPath) => _inner.MoveDirectory(sourcePath, destinationPath);

        public void DeleteDirectory(string path, bool recursive) => _inner.DeleteDirectory(path, recursive);

        public bool IsDirectoryEmpty(string path) => _inner.IsDirectoryEmpty(path);

        public bool IsFileInUseError(Exception exception) => _inner.IsFileInUseError(exception);
    }

    private sealed class SimulatedMigrationFileOperations : IMigrationFileOperations
    {
        private readonly bool _forceCrossVolume;
        private readonly string? _corruptHashForSourceFileName;
        private readonly IMigrationFileOperations _inner = PhysicalMigrationFileOperations.Instance;

        public SimulatedMigrationFileOperations(bool forceCrossVolume, string? corruptHashForSourceFileName = null)
        {
            _forceCrossVolume = forceCrossVolume;
            _corruptHashForSourceFileName = corruptHashForSourceFileName;
        }

        public void MoveFile(string sourcePath, string destinationPath)
        {
            if (_forceCrossVolume)
            {
                throw new IOException("Invalid cross-device link", unchecked((int)0x80070011));
            }

            _inner.MoveFile(sourcePath, destinationPath);
        }

        public bool IsCrossVolumeMoveError(Exception exception) => _inner.IsCrossVolumeMoveError(exception);

        public void CopyFile(string sourcePath, string destinationPath, bool overwrite) => _inner.CopyFile(sourcePath, destinationPath, overwrite);

        public void DeleteFile(string path) => _inner.DeleteFile(path);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public string ComputeSha256Lower(string path)
        {
            if (_corruptHashForSourceFileName is not null
                && path.Contains(".migrate-", StringComparison.Ordinal)
                && Path.GetFileName(path).StartsWith(_corruptHashForSourceFileName, StringComparison.OrdinalIgnoreCase))
            {
                return new string('f', 64);
            }

            return _inner.ComputeSha256Lower(path);
        }
    }
}
