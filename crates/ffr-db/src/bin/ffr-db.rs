//! Command-line tool `ffr-db` for building and inspecting the local SQLite game database.

use std::env;
use std::path::{Path, PathBuf};
use std::process::ExitCode;
use std::time::{Duration, Instant};

use clap::{Args, Parser, Subcommand};
use ffr_data::FFR_DEPS_ENV;
use ffr_db::{
    BuildInputs, BuildOptions, DbError, DbRelationRow, GameDb, RelationChange, RelationComparison,
    RelationKind, ResolvedBuildPaths, Stage, build, compare_relations, hash_database,
    read_relations_from_path, resolve_db_path,
};
use serde::Serialize;

#[derive(Debug, Parser)]
#[command(
    name = "ffr-db",
    version,
    about = "Local SQLite game database builder and read-only query tool"
)]
struct Cli {
    #[command(subcommand)]
    command: Command,
}

#[derive(Debug, Subcommand)]
enum Command {
    /// Build the local SQLite database from game export directories
    Build(BuildArgs),
    /// Compute the full file SHA-256 hash and canonical content hash of a database file
    Hash(HashArgs),
    /// Show database file size, meta entries, and table row counts
    Stats(DbTargetArgs),
    /// Execute a single read-only SQL query and print one JSON object per line
    Sql(SqlArgs),
    /// Show the EXPLAIN QUERY PLAN output for a read-only SQL query
    Explain(SqlArgs),
    /// Run read-latency benchmarks against the database (cold first run + repeated p50/p99)
    Bench(BenchArgs),
    /// Inspect registered table relations and hit rates, or compare two databases
    Relations(RelationsArgs),
}

#[derive(Debug, Args)]
struct BuildArgs {
    /// DataTable and localization export directory (default: $FFR_DEPS/ffr/export)
    #[arg(long, value_name = "DIR")]
    export: Option<PathBuf>,

    /// Full asset export directory (default: $FFR_DEPS/ffr/export-full)
    #[arg(long, value_name = "DIR")]
    full: Option<PathBuf>,

    /// Asset inventory directory (default: $FFR_DEPS/ffr/inventory)
    #[arg(long, value_name = "DIR")]
    inventory: Option<PathBuf>,

    /// Level export directory (default: $FFR_DEPS/ffr/export-full/maps)
    #[arg(long, value_name = "DIR")]
    maps: Option<PathBuf>,

    /// Reflection dump file (.jmap); repeatable and merged in order (skips reflection stage if omitted)
    #[arg(long = "jmap", value_name = "FILE")]
    jmaps: Vec<PathBuf>,

    /// Live snapshot directory; must be passed explicitly (skips snapshots stage if omitted)
    #[arg(long, value_name = "DIR")]
    snapshots: Option<PathBuf>,

    /// Run only the specified stages (comma-separated, e.g. text,battle)
    #[arg(long, value_name = "STAGES", value_delimiter = ',')]
    stages: Option<Vec<String>>,

    /// Output database file path (default: $FFR_DEPS/ffr/db/ffr.sqlite)
    #[arg(long, value_name = "FILE")]
    out: Option<PathBuf>,

    /// Parallel scanning thread count (default: auto-detected, capped at 8; also configurable via FFR_DB_THREADS)
    #[arg(long, value_name = "N")]
    threads: Option<usize>,
}

#[derive(Debug, Args)]
struct HashArgs {
    /// Database file path (default when omitted: $FFR_DEPS/ffr/db/ffr.sqlite)
    #[arg(value_name = "FILE")]
    path: Option<PathBuf>,

    /// Print hash output as a single-line JSON object
    #[arg(long)]
    json: bool,
}

#[derive(Debug, Args)]
struct DbTargetArgs {
    /// Database file path (default: $FFR_DEPS/ffr/db/ffr.sqlite)
    #[arg(long, value_name = "FILE")]
    db: Option<PathBuf>,
}

#[derive(Debug, Args)]
struct SqlArgs {
    /// Database file path (default: $FFR_DEPS/ffr/db/ffr.sqlite)
    #[arg(long, value_name = "FILE")]
    db: Option<PathBuf>,

    /// Read-only SQL statement to execute
    #[arg(value_name = "SQL")]
    query: String,
}

#[derive(Debug, Args)]
struct BenchArgs {
    /// Database file path (default: $FFR_DEPS/ffr/db/ffr.sqlite)
    #[arg(long, value_name = "FILE")]
    db: Option<PathBuf>,

    /// Number of repeated iterations per read benchmark (default: 1000)
    #[arg(long, default_value_t = 1000, value_name = "N")]
    iterations: usize,
}

#[derive(Debug, Args)]
struct RelationsArgs {
    /// Database file path (default when omitted: $FFR_DEPS/ffr/db/ffr.sqlite)
    #[arg(value_name = "DB", conflicts_with = "compare")]
    db: Option<PathBuf>,

    /// Compare relation coverage between an older database and a newer database
    #[arg(long, num_args = 2, value_names = ["OLD_DB", "NEW_DB"])]
    compare: Option<Vec<PathBuf>>,

    /// Print output as JSON
    #[arg(long)]
    json: bool,
}

fn main() -> ExitCode {
    match run() {
        Ok(code) => code,
        Err(err) => {
            eprintln!("错误：{err}");
            ExitCode::FAILURE
        }
    }
}

fn run() -> ffr_db::Result<ExitCode> {
    let cli = Cli::parse();
    match cli.command {
        Command::Build(args) => {
            run_build(args)?;
            Ok(ExitCode::SUCCESS)
        }
        Command::Hash(args) => {
            run_hash(args)?;
            Ok(ExitCode::SUCCESS)
        }
        Command::Stats(args) => {
            run_stats(args)?;
            Ok(ExitCode::SUCCESS)
        }
        Command::Sql(args) => {
            run_sql(args)?;
            Ok(ExitCode::SUCCESS)
        }
        Command::Explain(args) => {
            run_explain(args)?;
            Ok(ExitCode::SUCCESS)
        }
        Command::Bench(args) => {
            run_bench(args)?;
            Ok(ExitCode::SUCCESS)
        }
        Command::Relations(args) => Ok(run_relations(args)),
    }
}

fn run_build(args: BuildArgs) -> ffr_db::Result<()> {
    let stages = match args.stages {
        Some(names) => {
            let mut parsed = Vec::with_capacity(names.len());
            for name in names {
                parsed.push(Stage::parse(&name)?);
            }
            Some(parsed)
        }
        None => None,
    };

    let explicit_inputs = BuildInputs {
        export: args.export,
        full: args.full,
        inventory: args.inventory,
        maps: args.maps,
        jmaps: args.jmaps,
        snapshots: args.snapshots,
    };
    let resolved =
        ResolvedBuildPaths::resolve(explicit_inputs, args.out, env::var_os(FFR_DEPS_ENV))?;

    let options = BuildOptions {
        inputs: resolved.inputs,
        output: resolved.output,
        stages,
        game_build_id: None,
        threads: args.threads,
    };

    let report = build(&options)?;

    println!(
        "构建完成：{}（schema v{}，耗时 {} ms）",
        report.output.display(),
        report.schema_version,
        report.total_millis
    );
    println!("清单文件：{}", report.manifest_path.display());
    println!("文件哈希（file_sha256）：{}", report.file_sha256);
    println!("内容哈希（content_sha256）：{}", report.content_sha256);
    println!("阶段报告：");
    for stage in &report.stages {
        let note_suffix = if stage.note.is_empty() {
            String::new()
        } else {
            format!("  说明={}", stage.note)
        };
        println!(
            "  {:<12} {:<8} rows={:<8} millis={:<6}{note_suffix}",
            stage.stage,
            stage.status.as_str(),
            stage.rows,
            stage.millis
        );
    }

    if report.total_issues == 0 {
        println!("构建问题（build_issue）：0 条");
    } else {
        println!("构建问题（build_issue）：共 {} 条", report.total_issues);
        for item in &report.issues {
            println!("  {:<12} {:<24} {}", item.stage, item.kind, item.count);
        }
    }
    Ok(())
}

fn run_hash(args: HashArgs) -> ffr_db::Result<()> {
    let db_path = resolve_db_path(args.path.as_deref())?;
    let report = hash_database(&db_path)?;

    if args.json {
        let json = serde_json::to_string(&report).map_err(|err| ffr_db::DbError::DocSerialize {
            table: "<hash>".to_owned(),
            key: db_path.display().to_string(),
            source: err,
        })?;
        println!("{json}");
    } else {
        println!("数据库：{}", db_path.display());
        println!(
            "格式版本：v{}（schema v{}，SQLite {}）",
            report.format, report.schema_version, report.sqlite_version
        );
        println!("文件哈希（file_sha256）：{}", report.file_sha256);
        println!("内容哈希（content_sha256）：{}", report.content_sha256);
        println!("普通表哈希（共 {} 张）：", report.tables.len());
        for table in &report.tables {
            println!("  {:<28} {:>8}  {}", table.name, table.rows, table.sha256);
        }
    }
    Ok(())
}

fn run_stats(args: DbTargetArgs) -> ffr_db::Result<()> {
    let db_path = resolve_db_path(args.db.as_deref())?;
    let db = GameDb::open(&db_path)?;
    let stats = db.stats()?;

    println!("数据库：{}", stats.path.display());
    println!(
        "文件大小：{} 字节（{}）",
        stats.file_size_bytes,
        format_bytes(stats.file_size_bytes)
    );
    println!("元信息（meta）：");
    for (key, value) in &stats.meta {
        println!("  {key} = {value}");
    }
    println!("数据表行数：");
    for table in &stats.tables {
        println!("  {:<28} {}", table.name, table.rows);
    }
    Ok(())
}

fn run_sql(args: SqlArgs) -> ffr_db::Result<()> {
    let db_path = resolve_db_path(args.db.as_deref())?;
    let db = GameDb::open(&db_path)?;
    let rows = db.query_readonly_json(&args.query)?;
    for row in rows {
        let line = serde_json::to_string(&row).map_err(|err| ffr_db::DbError::DocSerialize {
            table: "<sql>".to_owned(),
            key: "<row>".to_owned(),
            source: err,
        })?;
        println!("{line}");
    }
    Ok(())
}

fn run_explain(args: SqlArgs) -> ffr_db::Result<()> {
    let db_path = resolve_db_path(args.db.as_deref())?;
    let db = GameDb::open(&db_path)?;
    let plan = db.explain_query_plan(&args.query)?;
    for step in plan {
        println!("id={} parent={}  {}", step.id, step.parent, step.detail);
    }
    Ok(())
}

struct BenchRow {
    name: String,
    hits: usize,
    cold: Duration,
    p50: Duration,
    p99: Duration,
}

fn run_bench(args: BenchArgs) -> ffr_db::Result<()> {
    let iterations = args.iterations.max(1);
    let db_path = resolve_db_path(args.db.as_deref())?;

    // 1. Measure cold and repeated GameDb::open before touching the file elsewhere.
    let open_start = Instant::now();
    let probe_db = GameDb::open(&db_path)?;
    let open_cold = open_start.elapsed();

    let open_runs = iterations.min(100);
    let mut open_samples = Vec::with_capacity(open_runs);
    for _ in 0..open_runs {
        let t = Instant::now();
        let handle = GameDb::open(&db_path)?;
        open_samples.push(t.elapsed());
        drop(handle);
    }
    open_samples.sort_unstable();
    let open_p50 = percentile(&open_samples, 50);
    let open_p99 = percentile(&open_samples, 99);

    let file_size = std::fs::metadata(&db_path).map(|m| m.len()).unwrap_or(0);
    println!(
        "基准数据库：{}（{}，每项重复 {} 次）",
        db_path.display(),
        format_bytes(file_size),
        iterations
    );
    println!(
        "GameDb::open：首次 {:.3} ms | p50 {:.3} ms | p99 {:.3} ms（重复 {} 次）",
        ms(open_cold),
        ms(open_p50),
        ms(open_p99),
        open_runs
    );

    // Discover real sample keys present in this database so bench runs meaningfully on any build.
    let sample_unit_id = if probe_db.unit(2)?.is_some() {
        2
    } else {
        first_i64(&probe_db, "SELECT id FROM unit ORDER BY id LIMIT 1")?.unwrap_or(2)
    };
    let sample_skill_id = if probe_db.skill(220010)?.is_some() {
        220010
    } else {
        first_i64(&probe_db, "SELECT id FROM skill ORDER BY id LIMIT 1")?.unwrap_or(1)
    };
    let sample_group_id = if probe_db.battle_group(1)?.is_some() {
        1
    } else {
        first_i64(&probe_db, "SELECT id FROM battle_group ORDER BY id LIMIT 1")?.unwrap_or(1)
    };
    let sample_map_id = if probe_db.map(3001)?.is_some() {
        3001
    } else {
        first_i64(&probe_db, "SELECT id FROM map ORDER BY id LIMIT 1")?.unwrap_or(3001)
    };
    let sample_level_name = probe_db
        .map(sample_map_id)?
        .map(|m| m.level_name)
        .unwrap_or_else(|| "Dng_01Gra_43_PL".to_owned());
    let sample_item_id = if probe_db.item(1)?.is_some() {
        1
    } else {
        first_i64(&probe_db, "SELECT id FROM item ORDER BY id LIMIT 1")?.unwrap_or(1)
    };
    let sample_shop_id = if probe_db.shop(2)?.is_some() {
        2
    } else {
        first_i64(&probe_db, "SELECT id FROM shop ORDER BY id LIMIT 1")?.unwrap_or(1)
    };
    let sample_quest_id = if probe_db.quest(10)?.is_some() {
        10
    } else {
        first_i64(&probe_db, "SELECT id FROM quest ORDER BY id LIMIT 1")?.unwrap_or(1)
    };
    let sample_dt = first_dt_row_key(&probe_db)?;
    let sample_asset = first_string(&probe_db, "SELECT path FROM asset ORDER BY path LIMIT 1")?;
    let sample_class = first_string(
        &probe_db,
        "SELECT short_name FROM ue_class WHERE short_name != '' ORDER BY path LIMIT 1",
    )?;
    let sample_level_actor = first_level_actor_pos(&probe_db)?;
    drop(probe_db);

    let mut rows = Vec::new();
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("unit({sample_unit_id})"),
        |db| Ok(usize::from(db.unit(sample_unit_id)?.is_some())),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("enemy_profile({sample_unit_id})"),
        |db| Ok(usize::from(db.enemy_profile(sample_unit_id)?.is_some())),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        "enemies_by_exact_name_zh(\"钢蝠\")",
        |db| Ok(db.enemies_by_exact_name_zh("钢蝠")?.len()),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("skills_of_unit({sample_unit_id})"),
        |db| Ok(db.skills_of_unit(sample_unit_id)?.len()),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("skill({sample_skill_id})"),
        |db| Ok(usize::from(db.skill(sample_skill_id)?.is_some())),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        "skills_by_exact_name_zh(\"火炎\")",
        |db| Ok(db.skills_by_exact_name_zh("火炎")?.len()),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("battle_group({sample_group_id})"),
        |db| {
            Ok(db
                .battle_group(sample_group_id)?
                .map_or(0, |g| g.members.len()))
        },
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        "enemies_in_chapter(1)",
        |db| Ok(db.enemies_in_chapter(1)?.len()),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("map({sample_map_id})"),
        |db| Ok(usize::from(db.map(sample_map_id)?.is_some())),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("map_by_level(\"{sample_level_name}\")"),
        |db| Ok(usize::from(db.map_by_level(&sample_level_name)?.is_some())),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("map_contents({sample_map_id})"),
        |db| Ok(usize::from(db.map_contents(sample_map_id)?.is_some())),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("item({sample_item_id})"),
        |db| Ok(usize::from(db.item(sample_item_id)?.is_some())),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("item_sources({sample_item_id})"),
        |db| Ok(db.item_sources(sample_item_id)?.len()),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("shop({sample_shop_id})"),
        |db| Ok(db.shop(sample_shop_id)?.map_or(0, |s| s.stock.len())),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        format!("quest({sample_quest_id})"),
        |db| Ok(usize::from(db.quest(sample_quest_id)?.is_some())),
    )?);
    rows.push(bench_case(&db_path, iterations, "chapter(1)", |db| {
        Ok(usize::from(db.chapter(1)?.is_some()))
    })?);
    rows.push(bench_case(
        &db_path,
        iterations,
        "main_scenario_for_progress(1020)",
        |db| Ok(usize::from(db.main_scenario_for_progress(1020)?.is_some())),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        "text(\"ST_UnitName\",\"UnitName2\",\"zh-Hans\")",
        |db| {
            Ok(usize::from(
                db.text("ST_UnitName", "UnitName2", "zh-Hans")?.is_some(),
            ))
        },
    )?);
    if let Some((table_path, row_name)) = sample_dt {
        rows.push(bench_case(
            &db_path,
            iterations,
            format!("dt_row(\"{table_path}\",\"{row_name}\")"),
            |db| Ok(usize::from(db.dt_row(&table_path, &row_name)?.is_some())),
        )?);
    }
    if let Some(asset_path) = sample_asset {
        rows.push(bench_case(&db_path, iterations, "asset(<sample>)", |db| {
            Ok(usize::from(db.asset(&asset_path)?.is_some()))
        })?);
    }
    if let Some(class_name) = sample_class {
        rows.push(bench_case(
            &db_path,
            iterations,
            format!("ue_class(\"{class_name}\")"),
            |db| Ok(usize::from(db.ue_class(&class_name)?.is_some())),
        )?);
    }
    if let Some((level_name, pos)) = sample_level_actor {
        rows.push(bench_case(
            &db_path,
            iterations,
            format!("actors_near(\"{level_name}\", r=1500)"),
            |db| {
                Ok(db
                    .actors_near(
                        ffr_db::query::levels::ActorScope::Level(&level_name),
                        pos,
                        1500.0,
                        None,
                    )?
                    .len())
            },
        )?);
    }

    // Text search: 2-char and 4-char zh-Hans queries.
    rows.push(bench_case(
        &db_path,
        iterations,
        "search_text(\"钢蝠\", zh-Hans, 20) [2字]",
        |db| Ok(db.search_text("钢蝠", Some("zh-Hans"), 20)?.len()),
    )?);
    rows.push(bench_case(
        &db_path,
        iterations,
        "search_text(\"无法战斗\", zh-Hans, 20) [4字]",
        |db| Ok(db.search_text("无法战斗", Some("zh-Hans"), 20)?.len()),
    )?);

    println!();
    println!(
        "{:<46} {:>6} {:>10} {:>10} {:>10}",
        "查询", "命中", "首次(ms)", "p50(ms)", "p99(ms)"
    );
    println!("{}", "-".repeat(86));
    for row in &rows {
        println!(
            "{:<46} {:>6} {:>10.3} {:>10.3} {:>10.3}",
            row.name,
            row.hits,
            ms(row.cold),
            ms(row.p50),
            ms(row.p99),
        );
    }
    Ok(())
}

fn bench_case<F>(
    db_path: &Path,
    iterations: usize,
    name: impl Into<String>,
    mut f: F,
) -> ffr_db::Result<BenchRow>
where
    F: FnMut(&GameDb) -> ffr_db::Result<usize>,
{
    let db = GameDb::open(db_path)?;
    let cold_start = Instant::now();
    let hits = f(&db)?;
    let cold = cold_start.elapsed();

    let mut samples = Vec::with_capacity(iterations);
    for _ in 0..iterations {
        let start = Instant::now();
        let _ = f(&db)?;
        samples.push(start.elapsed());
    }
    samples.sort_unstable();

    Ok(BenchRow {
        name: name.into(),
        hits,
        cold,
        p50: percentile(&samples, 50),
        p99: percentile(&samples, 99),
    })
}

fn percentile(sorted: &[Duration], pct: usize) -> Duration {
    if sorted.is_empty() {
        return Duration::ZERO;
    }
    let rank = (sorted.len() * pct).div_ceil(100);
    let idx = rank.saturating_sub(1).min(sorted.len() - 1);
    sorted[idx]
}

fn ms(duration: Duration) -> f64 {
    duration.as_secs_f64() * 1000.0
}

fn first_i64(db: &GameDb, sql: &str) -> ffr_db::Result<Option<i64>> {
    let rows = db.query_readonly_json(sql)?;
    Ok(rows
        .first()
        .and_then(|row| row.values().next())
        .and_then(|v| v.as_i64()))
}

fn first_string(db: &GameDb, sql: &str) -> ffr_db::Result<Option<String>> {
    let rows = db.query_readonly_json(sql)?;
    Ok(rows
        .first()
        .and_then(|row| row.values().next())
        .and_then(|v| v.as_str())
        .map(ToOwned::to_owned))
}

fn first_dt_row_key(db: &GameDb) -> ffr_db::Result<Option<(String, String)>> {
    let rows = db.query_readonly_json(
        "SELECT t.path, r.row_name \
         FROM dt_table t \
         JOIN dt_row r ON r.table_id = t.id \
         WHERE t.path = '/Game/Datatable/Unit/DT_UnitParameter' \
         ORDER BY r.row_name LIMIT 1",
    )?;
    let row = match rows.first() {
        Some(r) => Some(r.clone()),
        None => db
            .query_readonly_json(
                "SELECT t.path, r.row_name \
                 FROM dt_table t \
                 JOIN dt_row r ON r.table_id = t.id \
                 LIMIT 1",
            )?
            .into_iter()
            .next(),
    };
    Ok(row.and_then(|obj| {
        Some((
            obj.get("path")?.as_str()?.to_owned(),
            obj.get("row_name")?.as_str()?.to_owned(),
        ))
    }))
}

fn first_level_actor_pos(
    db: &GameDb,
) -> ffr_db::Result<Option<(String, ffr_data::assets::level::Vec3)>> {
    let rows = db.query_readonly_json(
        "SELECT l.name, a.x, a.y, a.z \
         FROM actor a \
         JOIN level l ON l.id = a.level_id \
         WHERE a.x IS NOT NULL AND a.y IS NOT NULL AND a.z IS NOT NULL \
         LIMIT 1",
    )?;
    Ok(rows.first().and_then(|obj| {
        Some((
            obj.get("name")?.as_str()?.to_owned(),
            ffr_data::assets::level::Vec3 {
                x: obj.get("x")?.as_f64()?,
                y: obj.get("y")?.as_f64()?,
                z: obj.get("z")?.as_f64()?,
            },
        ))
    }))
}

fn format_bytes(bytes: u64) -> String {
    const KIB: f64 = 1024.0;
    const MIB: f64 = 1024.0 * 1024.0;
    const GIB: f64 = 1024.0 * 1024.0 * 1024.0;
    let b = bytes as f64;
    if b >= GIB {
        format!("{:.2} GiB", b / GIB)
    } else if b >= MIB {
        format!("{:.2} MiB", b / MIB)
    } else if b >= KIB {
        format!("{:.2} KiB", b / KIB)
    } else {
        format!("{bytes} B")
    }
}

#[derive(Serialize)]
struct RelationJsonRow {
    id: i64,
    from_table: String,
    from_columns: String,
    to_table: String,
    to_columns: String,
    kind: RelationKind,
    condition: Option<String>,
    ref_count: u64,
    hit_count: u64,
    hit_rate: Option<f64>,
    note: String,
}

impl From<&DbRelationRow> for RelationJsonRow {
    fn from(row: &DbRelationRow) -> Self {
        Self {
            id: row.id,
            from_table: row.from_table.clone(),
            from_columns: row.from_columns.clone(),
            to_table: row.to_table.clone(),
            to_columns: row.to_columns.clone(),
            kind: row.kind,
            condition: row.condition.clone(),
            ref_count: row.ref_count,
            hit_count: row.hit_count,
            hit_rate: row.hit_rate(),
            note: row.note.clone(),
        }
    }
}

#[derive(Serialize)]
struct RelationsListJson {
    database: String,
    total: usize,
    relations: Vec<RelationJsonRow>,
}

#[derive(Serialize)]
struct RelationChangeJson {
    from_table: String,
    from_columns: String,
    to_table: String,
    to_columns: String,
    condition: Option<String>,
    old_ref_count: u64,
    old_hit_count: u64,
    old_hit_rate: Option<f64>,
    new_ref_count: u64,
    new_hit_count: u64,
    new_hit_rate: Option<f64>,
}

impl From<&RelationChange> for RelationChangeJson {
    fn from(ch: &RelationChange) -> Self {
        Self {
            from_table: ch.from_table.clone(),
            from_columns: ch.from_columns.clone(),
            to_table: ch.to_table.clone(),
            to_columns: ch.to_columns.clone(),
            condition: ch.condition.clone(),
            old_ref_count: ch.old_ref_count,
            old_hit_count: ch.old_hit_count,
            old_hit_rate: ch.old_hit_rate(),
            new_ref_count: ch.new_ref_count,
            new_hit_count: ch.new_hit_count,
            new_hit_rate: ch.new_hit_rate(),
        }
    }
}

#[derive(Serialize)]
struct RelationsCompareJson {
    old_database: String,
    new_database: String,
    ok: bool,
    old_total: usize,
    new_total: usize,
    unchanged: usize,
    regressed: Vec<RelationChangeJson>,
    improved: Vec<RelationChangeJson>,
    removed: Vec<RelationJsonRow>,
    added: Vec<RelationJsonRow>,
}

fn run_relations(args: RelationsArgs) -> ExitCode {
    if let Some(pair) = args.compare {
        let old_path = &pair[0];
        let new_path = &pair[1];
        let old_rows = match load_relations_english(old_path, "old") {
            Ok(rows) => rows,
            Err(code) => return code,
        };
        let new_rows = match load_relations_english(new_path, "new") {
            Ok(rows) => rows,
            Err(code) => return code,
        };
        let cmp = compare_relations(&old_rows, &new_rows);
        if args.json {
            let payload = RelationsCompareJson {
                old_database: old_path.display().to_string(),
                new_database: new_path.display().to_string(),
                ok: !cmp.has_failures(),
                old_total: cmp.old_total,
                new_total: cmp.new_total,
                unchanged: cmp.unchanged,
                regressed: cmp.regressed.iter().map(RelationChangeJson::from).collect(),
                improved: cmp.improved.iter().map(RelationChangeJson::from).collect(),
                removed: cmp.removed.iter().map(RelationJsonRow::from).collect(),
                added: cmp.added.iter().map(RelationJsonRow::from).collect(),
            };
            match serde_json::to_string_pretty(&payload) {
                Ok(text) => println!("{text}"),
                Err(err) => {
                    eprintln!("Error: failed to serialize comparison JSON: {err}");
                    return ExitCode::FAILURE;
                }
            }
        } else {
            print_relation_comparison(old_path, new_path, &cmp);
        }
        return if cmp.has_failures() {
            ExitCode::FAILURE
        } else {
            ExitCode::SUCCESS
        };
    }

    let db_path = match resolve_db_path(args.db.as_deref()) {
        Ok(path) => path,
        Err(DbError::MissingEnvVar { var }) => {
            eprintln!(
                "Error: environment variable {var} is not set; pass a database path explicitly or set {var}."
            );
            return ExitCode::FAILURE;
        }
        Err(err) => {
            eprintln!("Error: failed to resolve database path: {err}");
            return ExitCode::FAILURE;
        }
    };
    let rows = match load_relations_english(&db_path, "target") {
        Ok(rows) => rows,
        Err(code) => return code,
    };

    if args.json {
        let payload = RelationsListJson {
            database: db_path.display().to_string(),
            total: rows.len(),
            relations: rows.iter().map(RelationJsonRow::from).collect(),
        };
        match serde_json::to_string_pretty(&payload) {
            Ok(text) => println!("{text}"),
            Err(err) => {
                eprintln!("Error: failed to serialize relations JSON: {err}");
                return ExitCode::FAILURE;
            }
        }
    } else {
        print_relations_table(&db_path, &rows);
    }
    ExitCode::SUCCESS
}

fn load_relations_english(path: &Path, role: &str) -> Result<Vec<DbRelationRow>, ExitCode> {
    match read_relations_from_path(path) {
        Ok(rows) => Ok(rows),
        Err(DbError::MissingRelationTable {
            path,
            schema_version,
        }) => {
            let ver_hint = match schema_version {
                Some(v) => format!("schema v{v}; requires schema v5 or later with db_relation"),
                None => "unknown schema version; requires schema v5 or later with db_relation"
                    .to_owned(),
            };
            eprintln!(
                "Error: {role} database '{}' does not contain table 'db_relation' ({ver_hint}).",
                path.display()
            );
            Err(ExitCode::FAILURE)
        }
        Err(DbError::OpenFailed { path, detail }) => {
            eprintln!(
                "Error: failed to open {role} database '{}': {detail}",
                path.display()
            );
            Err(ExitCode::FAILURE)
        }
        Err(err) => {
            eprintln!(
                "Error: failed to read 'db_relation' from {role} database '{}': {err}",
                path.display()
            );
            Err(ExitCode::FAILURE)
        }
    }
}

fn format_hit_rate(ref_count: u64, hit_count: u64) -> String {
    if ref_count == 0 {
        "-".to_owned()
    } else {
        format!("{:.1}%", (hit_count as f64) * 100.0 / (ref_count as f64))
    }
}

fn print_relations_table(path: &Path, rows: &[DbRelationRow]) {
    let non_empty = rows.iter().filter(|r| r.ref_count > 0).count();
    let full_hit = rows
        .iter()
        .filter(|r| r.ref_count > 0 && r.hit_count == r.ref_count)
        .count();
    let below_100 = rows
        .iter()
        .filter(|r| r.ref_count > 0 && r.hit_count < r.ref_count)
        .count();
    let below_90 = rows
        .iter()
        .filter(|r| r.ref_count > 0 && (u128::from(r.hit_count) * 10 < u128::from(r.ref_count) * 9))
        .count();

    println!("Database: {}", path.display());
    println!(
        "Relations: {} total ({non_empty} non-empty, {full_hit} at 100%, {below_100} below 100%, {below_90} below 90%)",
        rows.len()
    );
    println!();
    println!(
        "{:>4}  {:<11}  {:>8}  {:>8}  {:>6}  Relation",
        "ID", "Kind", "Refs", "Hits", "Rate"
    );
    println!(
        "{}  {}  {}  {}  {}  {}",
        "-".repeat(4),
        "-".repeat(11),
        "-".repeat(8),
        "-".repeat(8),
        "-".repeat(6),
        "-".repeat(60)
    );
    for row in rows {
        println!(
            "{:>4}  {:<11}  {:>8}  {:>8}  {:>6}  {}",
            row.id,
            row.kind.as_str(),
            row.ref_count,
            row.hit_count,
            format_hit_rate(row.ref_count, row.hit_count),
            row.display_signature(),
        );
    }
}

fn print_relation_comparison(old_path: &Path, new_path: &Path, cmp: &RelationComparison) {
    println!("Compare relations:");
    println!(
        "  Old: {} ({} relations)",
        old_path.display(),
        cmp.old_total
    );
    println!(
        "  New: {} ({} relations)",
        new_path.display(),
        cmp.new_total
    );
    println!(
        "  Summary: unchanged={}, improved={}, added={}, regressed={}, removed={}",
        cmp.unchanged,
        cmp.improved.len(),
        cmp.added.len(),
        cmp.regressed.len(),
        cmp.removed.len()
    );

    if !cmp.removed.is_empty() {
        println!();
        println!("Removed relations ({}):", cmp.removed.len());
        for row in &cmp.removed {
            println!(
                "  - {} (old: {}/{}, {})",
                row.display_signature(),
                row.hit_count,
                row.ref_count,
                format_hit_rate(row.ref_count, row.hit_count),
            );
        }
    }

    if !cmp.regressed.is_empty() {
        println!();
        println!("Regressed relations ({}):", cmp.regressed.len());
        for ch in &cmp.regressed {
            let old_pct = ch.old_hit_rate().unwrap_or(0.0) * 100.0;
            let new_pct = ch.new_hit_rate().unwrap_or(0.0) * 100.0;
            let delta = new_pct - old_pct;
            println!(
                "  - {}: {}/{} ({:.1}%) -> {}/{} ({:.1}%) [{:+.1} pp]",
                ch.display_signature(),
                ch.old_hit_count,
                ch.old_ref_count,
                old_pct,
                ch.new_hit_count,
                ch.new_ref_count,
                new_pct,
                delta,
            );
        }
    }

    if !cmp.improved.is_empty() {
        println!();
        println!("Improved relations ({}):", cmp.improved.len());
        for ch in &cmp.improved {
            let old_pct = ch.old_hit_rate().unwrap_or(0.0) * 100.0;
            let new_pct = ch.new_hit_rate().unwrap_or(0.0) * 100.0;
            let delta = new_pct - old_pct;
            println!(
                "  - {}: {}/{} ({:.1}%) -> {}/{} ({:.1}%) [{:+.1} pp]",
                ch.display_signature(),
                ch.old_hit_count,
                ch.old_ref_count,
                old_pct,
                ch.new_hit_count,
                ch.new_ref_count,
                new_pct,
                delta,
            );
        }
    }

    if !cmp.added.is_empty() {
        println!();
        println!("Added relations ({}):", cmp.added.len());
        for row in &cmp.added {
            println!(
                "  - {} (new: {}/{}, {})",
                row.display_signature(),
                row.hit_count,
                row.ref_count,
                format_hit_rate(row.ref_count, row.hit_count),
            );
        }
    }

    println!();
    if cmp.has_failures() {
        println!(
            "FAIL: detected {} hit-rate regression(s) and {} removed relation(s).",
            cmp.regressed.len(),
            cmp.removed.len()
        );
    } else {
        println!("OK: no removed relations or hit-rate regressions.");
    }
}
