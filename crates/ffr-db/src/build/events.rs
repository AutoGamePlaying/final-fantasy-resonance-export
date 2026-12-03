//! Events area (`12_events`) import stage.
//!
//! Imports:
//! 1. Per-battle-group events (`Event/BattleEvent/DT_BtlEventDataBundle`) into `battle_event`,
//!    `battle_event_trigger`, and `battle_event_play`.
//! 2. Global common battle events (`Event/BattleEvent/DT_BtlCmnEventDataBundle`) into
//!    `battle_common_event`, `battle_common_event_trigger`, and `battle_common_event_play`.
//! 3. Active Time Chat / field chat events (`Chat/Event/CDT_ChatEventData` + its parent subtables)
//!    and all `ChatRowData` dialogue tables into `chat_event`, `chat_line`,
//!    `chat_event_untranslated`, and `chat_line_untranslated`.
//! 4. Unpacked quest board clear conditions and event links (`Quest/CDT_QuestBoardData`) into
//!    `quest_board_condition` and `quest_board_event`.
//!
//! Missing upstream targets (`talk_event`, `unit`, or chat dialogue tables) and corrupt chat
//! JSON files are recorded in `build_issue` without aborting the build.

use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::{Path, PathBuf};

use ffr_data::events::{
    BATTLE_COMMON_EVENT_BUNDLE_PACKAGE, BATTLE_COMMON_EVENT_BUNDLE_TABLE,
    BATTLE_EVENT_BUNDLE_PACKAGE, BATTLE_EVENT_BUNDLE_TABLE, BattleCommonEvent, BattleEvent,
    CHAT_EVENT_DATA_PACKAGE, CHAT_EVENT_DATA_TABLE, CHAT_LINE_ROW_STRUCT, ChatEvent,
    QUEST_BOARD_DATA_TABLE, extract_composite_parent_tables, parse_battle_common_events,
    parse_battle_events, parse_chat_event_row, parse_chat_lines_ordered, parse_quest_board_details,
};
use ffr_data::world::{
    load_ordered_datatable_rows, parse_ordered_datatable_json, talk_table_relative_path,
};
use ffr_data::{
    DEFAULT_LOCRES_LANGUAGES, DataStore, FTextValue, MODEL_LANGUAGE, NATIVE_LANGUAGE,
    ResolveOptions, TextResolver, datatable_dir, datatable_relative_path_to_json,
    is_safe_language_tag, localization_dir,
};
use rusqlite::{Connection, params};
use serde_json::Value;

use crate::build::datatable::json_files_under;
use crate::build::{
    ImportCtx, StageStats, UePathLookup, format_untranslated_table_counts, relative_label_under,
};
use crate::error::{DbError, Result};
use crate::record::encode_doc;
use crate::util::path_to_slash_string;

const GAME_DATATABLE_PREFIX: &str = "/Game/Datatable/";

/// Import battle events, battle common events, chat events/lines, and quest board subtables.
pub fn import(ctx: &mut ImportCtx<'_>) -> Result<StageStats> {
    let store = ctx.require_data_store()?;
    let export_root = store.export_root();

    let btl_event_file = datatable_relative_path_to_json(BATTLE_EVENT_BUNDLE_TABLE, export_root)
        .filter(|p| p.is_file());
    let btl_cmn_file =
        datatable_relative_path_to_json(BATTLE_COMMON_EVENT_BUNDLE_TABLE, export_root)
            .filter(|p| p.is_file());
    let chat_cdt_file =
        datatable_relative_path_to_json(CHAT_EVENT_DATA_TABLE, export_root).filter(|p| p.is_file());
    let quest_board_file = datatable_relative_path_to_json(QUEST_BOARD_DATA_TABLE, export_root)
        .filter(|p| p.is_file());

    let asset_pkgs = load_asset_package_lookup(ctx.tx())?;
    let dt_tables = load_dt_table_lookup(ctx.tx())?;
    let chat_tables = discover_chat_row_tables(ctx, export_root, &asset_pkgs, &dt_tables)?;

    if btl_event_file.is_none()
        && btl_cmn_file.is_none()
        && chat_cdt_file.is_none()
        && chat_tables.is_empty()
        && quest_board_file.is_none()
    {
        return Ok(StageStats::skipped(
            "导出目录缺少战斗事件、聊天事件与委托任务数据表，跳过 events 阶段",
        ));
    }

    let talk_event_ids = load_string_id_set(ctx.tx(), "talk_event", "id")?;
    let unit_ids = load_i64_id_set(ctx.tx(), "unit", "id")?;
    let languages = discover_languages(export_root)?;
    let non_native_langs: Vec<String> = languages
        .iter()
        .filter(|l| l.as_str() != NATIVE_LANGUAGE)
        .cloned()
        .collect();
    let resolver = store.text_resolver();

    let mut total_rows: u64 = 0;
    let mut loaded_files: u64 = 0;
    let mut summary_parts: Vec<String> = Vec::new();
    let mut skipped_parts: Vec<String> = Vec::new();

    // 1. Per-battle-group events (`DT_BtlEventDataBundle`).
    if btl_event_file.is_some() {
        let stats = import_battle_events(ctx, store, &asset_pkgs, &dt_tables, &talk_event_ids)?;
        loaded_files += 1;
        total_rows = total_rows.saturating_add(stats.total_rows());
        summary_parts.push(format!(
            "battle_event={}, battle_event_trigger={}, battle_event_play={}",
            stats.events, stats.triggers, stats.plays
        ));
    } else {
        skipped_parts.push(format!("战斗事件（缺少 {BATTLE_EVENT_BUNDLE_TABLE}）"));
    }

    // 2. Global common battle events (`DT_BtlCmnEventDataBundle`).
    if btl_cmn_file.is_some() {
        let stats =
            import_battle_common_events(ctx, store, &asset_pkgs, &dt_tables, &talk_event_ids)?;
        loaded_files += 1;
        total_rows = total_rows.saturating_add(stats.total_rows());
        summary_parts.push(format!(
            "battle_common_event={}, battle_common_event_trigger={}, battle_common_event_play={}",
            stats.events, stats.triggers, stats.plays
        ));
    } else {
        skipped_parts.push(format!(
            "共用战斗事件（缺少 {BATTLE_COMMON_EVENT_BUNDLE_TABLE}）"
        ));
    }

    // 3. Chat events (`CDT_ChatEventData` + subtables) and `ChatRowData` dialogue lines.
    if chat_cdt_file.is_some() || !chat_tables.is_empty() {
        let stats = import_chat_events_and_lines(
            ctx,
            store,
            chat_cdt_file.as_deref(),
            &asset_pkgs,
            &dt_tables,
            chat_tables,
            &unit_ids,
            resolver,
            &non_native_langs,
        )?;
        loaded_files = loaded_files.saturating_add(stats.loaded_files);
        total_rows = total_rows.saturating_add(stats.total_rows());
        let ev_untrans = format_untranslated_table_counts(
            "chat_event_untranslated",
            &non_native_langs,
            &stats.chat_event_untrans_by_lang,
        );
        let line_untrans = format_untranslated_table_counts(
            "chat_line_untranslated",
            &non_native_langs,
            &stats.chat_line_untrans_by_lang,
        );
        summary_parts.push(format!(
            "chat_event={}, chat_line={}, {ev_untrans}, {line_untrans}",
            stats.chat_events, stats.chat_lines
        ));
    } else {
        skipped_parts.push(format!("聊天事件（缺少 {CHAT_EVENT_DATA_TABLE}）"));
    }

    // 4. Quest board condition and event subtables (`Quest/CDT_QuestBoardData`).
    if quest_board_file.is_some() {
        let stats = import_quest_board_details(ctx, store, &talk_event_ids)?;
        loaded_files += 1;
        total_rows = total_rows.saturating_add(stats.total_rows());
        summary_parts.push(format!(
            "quest_board_condition={}, quest_board_event={}",
            stats.conditions, stats.events
        ));
    } else {
        skipped_parts.push(format!("委托任务子表（缺少 {QUEST_BOARD_DATA_TABLE}）"));
    }

    if !skipped_parts.is_empty() {
        summary_parts.push(format!("跳过：{}", skipped_parts.join("；")));
    }

    ctx.record_dir_source(export_root, Some(loaded_files))?;
    Ok(StageStats::ok_with_note(
        total_rows,
        summary_parts.join("；"),
    ))
}

struct BattleEventImportStats {
    events: u64,
    triggers: u64,
    plays: u64,
}

impl BattleEventImportStats {
    fn total_rows(&self) -> u64 {
        self.events + self.triggers + self.plays
    }
}

fn import_battle_events(
    ctx: &ImportCtx<'_>,
    store: &DataStore,
    asset_pkgs: &UePathLookup<()>,
    dt_tables: &UePathLookup<DtTableMeta>,
    talk_event_ids: &BTreeSet<String>,
) -> Result<BattleEventImportStats> {
    let table = store.data_table(BATTLE_EVENT_BUNDLE_TABLE)?;
    let source_table_path =
        canonicalize_ue_package(BATTLE_EVENT_BUNDLE_PACKAGE, asset_pkgs, dt_tables);
    let parsed = parse_battle_events(&table, &source_table_path, BATTLE_EVENT_BUNDLE_TABLE)?;

    let mut by_id: BTreeMap<i64, BattleEvent> = BTreeMap::new();
    for ev in parsed {
        if let Some(existing) = by_id.get(&ev.id) {
            ctx.record_issue(
                "duplicate_battle_event_id",
                &format!("battle_event:{}", ev.id),
                &format!(
                    "{} 中出现重复的战斗事件编号 {}（保留 {}，跳过 {}）",
                    source_table_path, ev.id, existing.row_key, ev.row_key
                ),
            )?;
            continue;
        }
        by_id.insert(ev.id, ev);
    }

    let check_talk_refs = !talk_event_ids.is_empty();
    let tx = ctx.tx();
    let mut insert_event = tx
        .prepare_cached(
            "INSERT INTO battle_event (id, row_key, source_table_path, doc) \
             VALUES (?1, ?2, ?3, ?4)",
        )
        .map_err(|err| DbError::sqlite("准备写入 battle_event", err))?;
    let mut insert_trigger = tx
        .prepare_cached(
            "INSERT INTO battle_event_trigger \
             (battle_event_id, trigger_ord, condition_kind, parameters, play_condition) \
             VALUES (?1, ?2, ?3, ?4, ?5)",
        )
        .map_err(|err| DbError::sqlite("准备写入 battle_event_trigger", err))?;
    let mut insert_play = tx
        .prepare_cached(
            "INSERT INTO battle_event_play \
             (battle_event_id, trigger_ord, play_ord, talk_event_id, weight, move_type, move_target_point) \
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
        )
        .map_err(|err| DbError::sqlite("准备写入 battle_event_play", err))?;

    let mut stats = BattleEventImportStats {
        events: 0,
        triggers: 0,
        plays: 0,
    };

    for ev in by_id.values() {
        let doc = encode_doc("battle_event", ev.id, ev)?;
        insert_event
            .execute(params![ev.id, ev.row_key, ev.source_table_path, doc])
            .map_err(|err| DbError::sqlite(format!("写入 battle_event {}", ev.id), err))?;
        stats.events += 1;

        for (trig_ord, trig) in ev.triggers.iter().enumerate() {
            let trig_i64 = i64::try_from(trig_ord).unwrap_or(i64::MAX);
            let params_json = serde_json::to_string(&trig.parameters).map_err(|source| {
                DbError::DocSerialize {
                    table: "battle_event_trigger".to_owned(),
                    key: format!("{}:{trig_ord}", ev.id),
                    source,
                }
            })?;
            insert_trigger
                .execute(params![
                    ev.id,
                    trig_i64,
                    trig.condition_kind,
                    params_json,
                    trig.play_condition,
                ])
                .map_err(|err| {
                    DbError::sqlite(
                        format!("写入 battle_event_trigger ({}, {trig_ord})", ev.id),
                        err,
                    )
                })?;
            stats.triggers += 1;

            for (play_ord, play) in trig.events.iter().enumerate() {
                let play_i64 = i64::try_from(play_ord).unwrap_or(i64::MAX);
                if check_talk_refs && !talk_event_ids.contains(&play.talk_event_id) {
                    ctx.record_issue(
                        "dangling_talk_event",
                        &format!("battle_event:{}", ev.id),
                        &format!(
                            "战斗事件 {}（{}）第 {} 条触发第 {} 个播放项引用的事件编号 {} 不存在于 talk_event 表",
                            ev.id, ev.row_key, trig_ord, play_ord, play.talk_event_id
                        ),
                    )?;
                }
                insert_play
                    .execute(params![
                        ev.id,
                        trig_i64,
                        play_i64,
                        play.talk_event_id,
                        play.weight,
                        play.move_type,
                        play.move_target_point,
                    ])
                    .map_err(|err| {
                        DbError::sqlite(
                            format!("写入 battle_event_play ({}, {trig_ord}, {play_ord})", ev.id),
                            err,
                        )
                    })?;
                stats.plays += 1;
            }
        }
    }

    Ok(stats)
}

fn import_battle_common_events(
    ctx: &ImportCtx<'_>,
    store: &DataStore,
    asset_pkgs: &UePathLookup<()>,
    dt_tables: &UePathLookup<DtTableMeta>,
    talk_event_ids: &BTreeSet<String>,
) -> Result<BattleEventImportStats> {
    let table = store.data_table(BATTLE_COMMON_EVENT_BUNDLE_TABLE)?;
    let source_table_path =
        canonicalize_ue_package(BATTLE_COMMON_EVENT_BUNDLE_PACKAGE, asset_pkgs, dt_tables);
    let events: Vec<BattleCommonEvent> =
        parse_battle_common_events(&table, &source_table_path, BATTLE_COMMON_EVENT_BUNDLE_TABLE)?;

    let check_talk_refs = !talk_event_ids.is_empty();
    let tx = ctx.tx();
    let mut insert_event = tx
        .prepare_cached(
            "INSERT INTO battle_common_event (row_key, condition_kind, source_table_path, doc) \
             VALUES (?1, ?2, ?3, ?4)",
        )
        .map_err(|err| DbError::sqlite("准备写入 battle_common_event", err))?;
    let mut insert_trigger = tx
        .prepare_cached(
            "INSERT INTO battle_common_event_trigger \
             (common_event_row_key, trigger_ord, condition_kind, parameters, play_condition) \
             VALUES (?1, ?2, ?3, ?4, ?5)",
        )
        .map_err(|err| DbError::sqlite("准备写入 battle_common_event_trigger", err))?;
    let mut insert_play = tx
        .prepare_cached(
            "INSERT INTO battle_common_event_play \
             (common_event_row_key, trigger_ord, play_ord, talk_event_id, weight, move_type, move_target_point) \
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
        )
        .map_err(|err| DbError::sqlite("准备写入 battle_common_event_play", err))?;

    let mut stats = BattleEventImportStats {
        events: 0,
        triggers: 0,
        plays: 0,
    };

    for ev in &events {
        let doc = encode_doc("battle_common_event", &ev.row_key, ev)?;
        insert_event
            .execute(params![
                ev.row_key,
                ev.condition_kind,
                ev.source_table_path,
                doc
            ])
            .map_err(|err| {
                DbError::sqlite(format!("写入 battle_common_event {}", ev.row_key), err)
            })?;
        stats.events += 1;

        for (trig_ord, trig) in ev.triggers.iter().enumerate() {
            let trig_i64 = i64::try_from(trig_ord).unwrap_or(i64::MAX);
            let params_json = serde_json::to_string(&trig.parameters).map_err(|source| {
                DbError::DocSerialize {
                    table: "battle_common_event_trigger".to_owned(),
                    key: format!("{}:{trig_ord}", ev.row_key),
                    source,
                }
            })?;
            insert_trigger
                .execute(params![
                    ev.row_key,
                    trig_i64,
                    trig.condition_kind,
                    params_json,
                    trig.play_condition,
                ])
                .map_err(|err| {
                    DbError::sqlite(
                        format!(
                            "写入 battle_common_event_trigger ({}, {trig_ord})",
                            ev.row_key
                        ),
                        err,
                    )
                })?;
            stats.triggers += 1;

            for (play_ord, play) in trig.events.iter().enumerate() {
                let play_i64 = i64::try_from(play_ord).unwrap_or(i64::MAX);
                if check_talk_refs && !talk_event_ids.contains(&play.talk_event_id) {
                    ctx.record_issue(
                        "dangling_talk_event",
                        &format!("battle_common_event:{}", ev.row_key),
                        &format!(
                            "共用战斗事件 {} 第 {} 条触发第 {} 个播放项引用的事件编号 {} 不存在于 talk_event 表",
                            ev.row_key, trig_ord, play_ord, play.talk_event_id
                        ),
                    )?;
                }
                insert_play
                    .execute(params![
                        ev.row_key,
                        trig_i64,
                        play_i64,
                        play.talk_event_id,
                        play.weight,
                        play.move_type,
                        play.move_target_point,
                    ])
                    .map_err(|err| {
                        DbError::sqlite(
                            format!(
                                "写入 battle_common_event_play ({}, {trig_ord}, {play_ord})",
                                ev.row_key
                            ),
                            err,
                        )
                    })?;
                stats.plays += 1;
            }
        }
    }

    Ok(stats)
}

#[derive(Debug, Clone)]
struct ChatTableSource {
    canonical_ue_path: String,
    rel_path: String,
    json_path: Option<PathBuf>,
    dt_table_id: Option<i64>,
}

/// ASCII case-insensitive catalog of `ChatRowData` tables with deterministic sorted iteration.
#[derive(Debug, Default)]
struct ChatTableCatalog {
    lookup: UePathLookup<()>,
    tables: BTreeMap<String, ChatTableSource>,
}

impl ChatTableCatalog {
    fn is_empty(&self) -> bool {
        self.tables.is_empty()
    }

    fn contains(&self, path: &str) -> bool {
        self.lookup.contains(path)
    }

    fn canonical_path(&self, path: &str) -> Option<&str> {
        self.lookup.get_entry(path).map(|(canon, _)| canon)
    }

    fn insert(&mut self, src: ChatTableSource) {
        let key = src.canonical_ue_path.clone();
        self.lookup.insert(key.clone(), ());
        self.tables.entry(key).or_insert(src);
    }
}

struct ChatImportStats {
    chat_events: u64,
    chat_event_untrans: u64,
    chat_event_untrans_by_lang: BTreeMap<String, u64>,
    chat_lines: u64,
    chat_line_untrans: u64,
    chat_line_untrans_by_lang: BTreeMap<String, u64>,
    loaded_files: u64,
}

impl ChatImportStats {
    fn total_rows(&self) -> u64 {
        self.chat_events + self.chat_event_untrans + self.chat_lines + self.chat_line_untrans
    }
}

#[allow(clippy::too_many_arguments)]
fn import_chat_events_and_lines(
    ctx: &ImportCtx<'_>,
    store: &DataStore,
    chat_cdt_file: Option<&Path>,
    asset_pkgs: &UePathLookup<()>,
    dt_tables: &UePathLookup<DtTableMeta>,
    mut chat_tables: ChatTableCatalog,
    unit_ids: &BTreeSet<i64>,
    resolver: &TextResolver,
    non_native_langs: &[String],
) -> Result<ChatImportStats> {
    let mut stats = ChatImportStats {
        chat_events: 0,
        chat_event_untrans: 0,
        chat_event_untrans_by_lang: BTreeMap::new(),
        chat_lines: 0,
        chat_line_untrans: 0,
        chat_line_untrans_by_lang: BTreeMap::new(),
        loaded_files: 0,
    };

    let export_root = store.export_root();

    // Step 1: Parse and import `CDT_ChatEventData` (resolving each row's subtable via ParentTables).
    if let Some(cdt_path) = chat_cdt_file {
        let parent_packages = extract_composite_parent_tables(cdt_path)?;
        let mut row_source_map: BTreeMap<String, String> = BTreeMap::new();
        for parent_pkg in &parent_packages {
            let canon_parent = canonicalize_ue_package(parent_pkg, asset_pkgs, dt_tables);
            if let Some(rel) = talk_table_relative_path(&canon_parent)
                && let Some(parent_json) = datatable_relative_path_to_json(&rel, export_root)
                && parent_json.is_file()
            {
                let parent_table = store.data_table(&rel)?;
                stats.loaded_files += 1;
                for row_key in parent_table.rows.keys() {
                    row_source_map.insert(row_key.clone(), canon_parent.clone());
                }
            }
        }

        let cdt_canon = canonicalize_ue_package(CHAT_EVENT_DATA_PACKAGE, asset_pkgs, dt_tables);
        let cdt_table = store.data_table(CHAT_EVENT_DATA_TABLE)?;
        stats.loaded_files += 1;

        let mut events: Vec<ChatEvent> = Vec::with_capacity(cdt_table.rows.len());
        for (row_key, raw_row) in &cdt_table.rows {
            let source_table_path = row_source_map
                .get(row_key)
                .cloned()
                .unwrap_or_else(|| cdt_canon.clone());
            let mut event =
                parse_chat_event_row(row_key, raw_row, &source_table_path, CHAT_EVENT_DATA_TABLE)?;

            if let Some(raw_talk_path) = event.talk_table_path.clone() {
                if let Some(canon_path) = chat_tables.canonical_path(&raw_talk_path) {
                    let canon_owned = canon_path.to_owned();
                    if canon_owned != raw_talk_path {
                        event.talk_table_path_raw = Some(raw_talk_path);
                    }
                    event.talk_table_path = Some(canon_owned);
                } else if let Some(extra) = try_register_referenced_chat_table(
                    &raw_talk_path,
                    export_root,
                    asset_pkgs,
                    dt_tables,
                )? {
                    let canon_owned = extra.canonical_ue_path.clone();
                    chat_tables.insert(extra);
                    if canon_owned != raw_talk_path {
                        event.talk_table_path_raw = Some(raw_talk_path);
                    }
                    event.talk_table_path = Some(canon_owned);
                } else {
                    ctx.record_issue(
                        "dangling_chat_table",
                        &format!("chat_event:{}", event.id),
                        &format!(
                            "聊天事件 {} 引用的台词表 {} 不存在于导出目录与 dt_table 表",
                            event.id, raw_talk_path
                        ),
                    )?;
                }
            }

            if !unit_ids.is_empty() {
                for &uid in &event.required_units {
                    if !unit_ids.contains(&uid) {
                        ctx.record_issue(
                            "dangling_unit_ref",
                            &format!("chat_event:{}", event.id),
                            &format!(
                                "聊天事件 {} 的 required_units 引用的单位编号 {} 不存在于 unit 表",
                                event.id, uid
                            ),
                        )?;
                    }
                }
            }

            events.push(event);
        }
        events.sort_by(|a, b| a.id.cmp(&b.id));

        let tx = ctx.tx();
        let mut insert_event = tx
            .prepare_cached(
                "INSERT INTO chat_event ( \
                    id, source_table_path, \
                    title_ns, title_key, title_ja, title_en, title_zh, \
                    talk_table_path, talk_table_path_raw, cue_sheet, \
                    is_register_list, is_header_visible, is_header_key_guide_hide, \
                    is_header_anim_skip, is_typewriter_effect_skip, is_mysidia_ladar, \
                    required_units, on_flags, doc \
                 ) VALUES ( \
                    ?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, \
                    ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19 \
                 )",
            )
            .map_err(|err| DbError::sqlite("准备写入 chat_event", err))?;
        let mut insert_event_untrans = tx
            .prepare_cached(
                "INSERT INTO chat_event_untranslated \
                 (chat_event_id, field, lang, text_ns, text_key, value) \
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
            )
            .map_err(|err| DbError::sqlite("准备写入 chat_event_untranslated", err))?;

        for event in &events {
            let (title_ns, title_key) = extract_ftext_key(resolver, &event.title);
            let (title_ja, title_en, title_zh) = resolve_three_langs(resolver, &event.title);
            let required_units_json =
                serde_json::to_string(&event.required_units).map_err(|source| {
                    DbError::DocSerialize {
                        table: "chat_event".to_owned(),
                        key: event.id.clone(),
                        source,
                    }
                })?;
            let on_flags_json =
                serde_json::to_string(&event.on_flags).map_err(|source| DbError::DocSerialize {
                    table: "chat_event".to_owned(),
                    key: event.id.clone(),
                    source,
                })?;
            let doc = encode_doc("chat_event", &event.id, event)?;

            insert_event
                .execute(params![
                    event.id,
                    event.source_table_path,
                    title_ns,
                    title_key,
                    title_ja,
                    title_en,
                    title_zh,
                    event.talk_table_path,
                    event.talk_table_path_raw,
                    event.cue_sheet,
                    i64::from(event.is_register_list),
                    i64::from(event.is_header_visible),
                    i64::from(event.is_header_key_guide_hide),
                    i64::from(event.is_header_anim_skip),
                    i64::from(event.is_typewriter_effect_skip),
                    i64::from(event.is_mysidia_ladar),
                    required_units_json,
                    on_flags_json,
                    doc,
                ])
                .map_err(|err| DbError::sqlite(format!("写入 chat_event {}", event.id), err))?;
            stats.chat_events += 1;

            for lang in non_native_langs {
                if let Some((ns, key, val, _reason)) =
                    resolver.untranslated_entry(&event.title, lang)
                {
                    insert_event_untrans
                        .execute(params![event.id, "title", lang, ns, key, val])
                        .map_err(|err| {
                            DbError::sqlite(
                                format!("写入 chat_event_untranslated ({}, {lang})", event.id),
                                err,
                            )
                        })?;
                    *stats
                        .chat_event_untrans_by_lang
                        .entry(lang.clone())
                        .or_insert(0) += 1;
                    stats.chat_event_untrans += 1;
                }
            }
        }
    }

    // Step 2: Import all discovered `ChatRowData` tables into `chat_line` and `chat_line_untranslated`
    // in natural PRIMARY KEY `(table_path, row)` order, while preserving original JSON row order in `ord`.
    let tx = ctx.tx();
    let mut insert_line = tx
        .prepare_cached(
            "INSERT INTO chat_line ( \
                table_path, row, ord, speaker, emotion, \
                text_ns, text_key, text_ja, text_en, text_zh, voice, doc \
             ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12)",
        )
        .map_err(|err| DbError::sqlite("准备写入 chat_line", err))?;
    let mut insert_line_untrans = tx
        .prepare_cached(
            "INSERT INTO chat_line_untranslated \
             (table_path, row, field, lang, text_ns, text_key, value) \
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
        )
        .map_err(|err| DbError::sqlite("准备写入 chat_line_untranslated", err))?;

    for (canon_path, src) in &chat_tables.tables {
        let ordered_rows = load_chat_table_rows_ordered(tx, src)?;
        if src.json_path.as_ref().is_some_and(|p| p.is_file()) {
            stats.loaded_files += 1;
        }
        let mut lines =
            parse_chat_lines_ordered(canon_path, &ordered_rows, &src.rel_path, |table_id| {
                resolver
                    .load_string_table_by_id(table_id)
                    .map(|t| t.table_namespace.clone())
            })?;
        lines.sort_by(|a, b| a.row_key.cmp(&b.row_key));

        for line in lines {
            let (text_ja, text_en, text_zh) = resolve_three_langs(resolver, &line.content);
            let doc = encode_doc(
                "chat_line",
                format!("{}:{}", line.table_path, line.row_key),
                &line,
            )?;
            insert_line
                .execute(params![
                    line.table_path,
                    line.row_key,
                    i64::try_from(line.ord).unwrap_or(i64::MAX),
                    line.speaker,
                    line.emotion,
                    line.text_ns,
                    line.text_key,
                    text_ja,
                    text_en,
                    text_zh,
                    line.voice,
                    doc,
                ])
                .map_err(|err| {
                    DbError::sqlite(
                        format!("写入 chat_line ({}:{})", line.table_path, line.row_key),
                        err,
                    )
                })?;
            stats.chat_lines += 1;

            for lang in non_native_langs {
                if let Some((ns, key, val, _reason)) =
                    resolver.untranslated_entry(&line.content, lang)
                {
                    insert_line_untrans
                        .execute(params![
                            line.table_path,
                            line.row_key,
                            "text",
                            lang,
                            ns,
                            key,
                            val,
                        ])
                        .map_err(|err| {
                            DbError::sqlite(
                                format!(
                                    "写入 chat_line_untranslated ({}:{}, {lang})",
                                    line.table_path, line.row_key
                                ),
                                err,
                            )
                        })?;
                    *stats
                        .chat_line_untrans_by_lang
                        .entry(lang.clone())
                        .or_insert(0) += 1;
                    stats.chat_line_untrans += 1;
                }
            }
        }
    }

    Ok(stats)
}

struct QuestBoardDetailsStats {
    conditions: u64,
    events: u64,
}

impl QuestBoardDetailsStats {
    fn total_rows(&self) -> u64 {
        self.conditions + self.events
    }
}

fn import_quest_board_details(
    ctx: &ImportCtx<'_>,
    store: &DataStore,
    talk_event_ids: &BTreeSet<String>,
) -> Result<QuestBoardDetailsStats> {
    let table = store.data_table(QUEST_BOARD_DATA_TABLE)?;
    let details = parse_quest_board_details(&table, QUEST_BOARD_DATA_TABLE)?;
    let check_talk_refs = !talk_event_ids.is_empty();

    let tx = ctx.tx();
    let mut insert_cond = tx
        .prepare_cached(
            "INSERT INTO quest_board_condition \
             (quest_board_row_key, ord, condition_id, delivery_quantity, destinations) \
             VALUES (?1, ?2, ?3, ?4, ?5)",
        )
        .map_err(|err| DbError::sqlite("准备写入 quest_board_condition", err))?;
    let mut insert_event = tx
        .prepare_cached(
            "INSERT INTO quest_board_event (quest_board_row_key, ord, talk_event_id) \
             VALUES (?1, ?2, ?3)",
        )
        .map_err(|err| DbError::sqlite("准备写入 quest_board_event", err))?;

    let mut stats = QuestBoardDetailsStats {
        conditions: 0,
        events: 0,
    };

    for entry in &details {
        for (ord, cond) in entry.clear_conditions.iter().enumerate() {
            let ord_i64 = i64::try_from(ord).unwrap_or(i64::MAX);
            let dest_json = serde_json::to_string(&cond.destinations).map_err(|source| {
                DbError::DocSerialize {
                    table: "quest_board_condition".to_owned(),
                    key: format!("{}:{ord}", entry.row_key),
                    source,
                }
            })?;
            insert_cond
                .execute(params![
                    entry.row_key,
                    ord_i64,
                    cond.condition_id,
                    cond.delivery_quantity,
                    dest_json,
                ])
                .map_err(|err| {
                    DbError::sqlite(
                        format!("写入 quest_board_condition ({}, {ord})", entry.row_key),
                        err,
                    )
                })?;
            stats.conditions += 1;
        }

        for (ord, talk_event_id) in entry.event_ids.iter().enumerate() {
            let ord_i64 = i64::try_from(ord).unwrap_or(i64::MAX);
            if check_talk_refs && !talk_event_ids.contains(talk_event_id) {
                ctx.record_issue(
                    "dangling_talk_event",
                    &format!("quest_board:{}", entry.row_key),
                    &format!(
                        "委托任务 {} 第 {} 个关联事件引用的事件编号 {} 不存在于 talk_event 表",
                        entry.row_key, ord, talk_event_id
                    ),
                )?;
            }
            insert_event
                .execute(params![entry.row_key, ord_i64, talk_event_id])
                .map_err(|err| {
                    DbError::sqlite(
                        format!("写入 quest_board_event ({}, {ord})", entry.row_key),
                        err,
                    )
                })?;
            stats.events += 1;
        }
    }

    Ok(stats)
}

#[derive(Debug, Clone)]
struct DtTableMeta {
    table_id: i64,
    rel_path: String,
    row_struct: String,
}

fn load_asset_package_lookup(conn: &Connection) -> Result<UePathLookup<()>> {
    let mut lookup = UePathLookup::new();
    let mut stmt = conn
        .prepare_cached("SELECT package_name FROM asset ORDER BY package_name")
        .map_err(|err| DbError::sqlite("准备读取 asset.package_name", err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite("读取 asset.package_name", err))?;
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代 asset.package_name", err))?
    {
        let pkg: String = row
            .get(0)
            .map_err(|err| DbError::sqlite("读取 asset.package_name 列", err))?;
        lookup.insert(pkg, ());
    }
    Ok(lookup)
}

fn load_dt_table_lookup(conn: &Connection) -> Result<UePathLookup<DtTableMeta>> {
    let mut lookup = UePathLookup::new();
    let mut stmt = conn
        .prepare_cached("SELECT id, path, row_struct FROM dt_table ORDER BY path")
        .map_err(|err| DbError::sqlite("准备读取 dt_table", err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite("读取 dt_table", err))?;
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代 dt_table", err))?
    {
        let table_id: i64 = row
            .get(0)
            .map_err(|err| DbError::sqlite("读取 dt_table.id", err))?;
        let raw_path: String = row
            .get(1)
            .map_err(|err| DbError::sqlite("读取 dt_table.path", err))?;
        let row_struct: String = row
            .get(2)
            .map_err(|err| DbError::sqlite("读取 dt_table.row_struct", err))?;
        let (ue_path, rel_path) = if let Some(rel) = raw_path.strip_prefix(GAME_DATATABLE_PREFIX) {
            (raw_path.clone(), rel.to_owned())
        } else if raw_path.starts_with('/') {
            (raw_path.clone(), raw_path.clone())
        } else {
            (format!("{GAME_DATATABLE_PREFIX}{raw_path}"), raw_path)
        };
        lookup.insert(
            ue_path,
            DtTableMeta {
                table_id,
                rel_path,
                row_struct,
            },
        );
    }
    Ok(lookup)
}

fn canonicalize_ue_package(
    raw_ue_path: &str,
    asset_pkgs: &UePathLookup<()>,
    dt_tables: &UePathLookup<DtTableMeta>,
) -> String {
    if let Some((canon, _)) = asset_pkgs.get_entry(raw_ue_path) {
        return canon.to_owned();
    }
    if let Some((canon, _)) = dt_tables.get_entry(raw_ue_path) {
        return canon.to_owned();
    }
    raw_ue_path.to_owned()
}

fn discover_chat_row_tables(
    ctx: &ImportCtx<'_>,
    export_root: &Path,
    asset_pkgs: &UePathLookup<()>,
    dt_tables: &UePathLookup<DtTableMeta>,
) -> Result<ChatTableCatalog> {
    let mut catalog = ChatTableCatalog::default();
    let dt_root = datatable_dir(export_root);
    let chat_root = dt_root.join("Chat");

    // 1. Scan `<export>/FFRS/Content/Datatable/Chat/**/*.json` for all `ChatRowData` tables.
    if chat_root.is_dir() {
        for file in json_files_under(&chat_root)? {
            let rel_label = relative_label_under(export_root, "export", &file);
            let raw = match fs::read_to_string(&file) {
                Ok(raw) => raw,
                Err(err) => {
                    ctx.record_issue(
                        "parse_error",
                        &rel_label,
                        &format!("读取导出文件失败：{err}"),
                    )?;
                    continue;
                }
            };
            let ordered =
                match parse_ordered_datatable_json(&raw, &rel_label, Path::new(&rel_label)) {
                    Ok(ordered) => ordered,
                    Err(err) => {
                        ctx.record_issue(
                            "parse_error",
                            &rel_label,
                            &format!("解析导出 JSON 失败：{err}"),
                        )?;
                        continue;
                    }
                };
            if ordered.row_struct != CHAT_LINE_ROW_STRUCT {
                continue;
            }
            let Some(rel_path) = relative_dt_path(&dt_root, &file) else {
                continue;
            };
            let raw_ue_path = format!("{GAME_DATATABLE_PREFIX}{rel_path}");
            let canon_ue_path = canonicalize_ue_package(&raw_ue_path, asset_pkgs, dt_tables);
            let dt_table_id = dt_tables.get(&canon_ue_path).map(|m| m.table_id);
            catalog.insert(ChatTableSource {
                canonical_ue_path: canon_ue_path,
                rel_path,
                json_path: Some(file),
                dt_table_id,
            });
        }
    }

    // 2. Also include any `ChatRowData` table present in `dt_table` (e.g. outside `Chat/`).
    let conn = ctx.tx();
    let mut stmt = conn
        .prepare_cached("SELECT id, path FROM dt_table WHERE row_struct = ?1 ORDER BY path")
        .map_err(|err| DbError::sqlite("准备读取 ChatRowData 数据表", err))?;
    let mut rows = stmt
        .query([CHAT_LINE_ROW_STRUCT])
        .map_err(|err| DbError::sqlite("读取 ChatRowData 数据表", err))?;
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代 ChatRowData 数据表", err))?
    {
        let table_id: i64 = row
            .get(0)
            .map_err(|err| DbError::sqlite("读取 dt_table.id", err))?;
        let raw_path: String = row
            .get(1)
            .map_err(|err| DbError::sqlite("读取 dt_table.path", err))?;
        let (ue_path, rel_path) = if let Some(rel) = raw_path.strip_prefix(GAME_DATATABLE_PREFIX) {
            (raw_path.clone(), rel.to_owned())
        } else if raw_path.starts_with('/') {
            (raw_path.clone(), raw_path.clone())
        } else {
            (format!("{GAME_DATATABLE_PREFIX}{raw_path}"), raw_path)
        };
        let canon_ue_path = canonicalize_ue_package(&ue_path, asset_pkgs, dt_tables);
        if catalog.contains(&canon_ue_path) {
            continue;
        }
        let json_path =
            datatable_relative_path_to_json(&rel_path, export_root).filter(|p| p.is_file());
        catalog.insert(ChatTableSource {
            canonical_ue_path: canon_ue_path,
            rel_path,
            json_path,
            dt_table_id: Some(table_id),
        });
    }

    Ok(catalog)
}

fn try_register_referenced_chat_table(
    raw_ue_path: &str,
    export_root: &Path,
    asset_pkgs: &UePathLookup<()>,
    dt_tables: &UePathLookup<DtTableMeta>,
) -> Result<Option<ChatTableSource>> {
    let canon_ue_path = canonicalize_ue_package(raw_ue_path, asset_pkgs, dt_tables);
    let Some(rel_path) = talk_table_relative_path(&canon_ue_path) else {
        return Ok(None);
    };
    if let Some(json_path) = datatable_relative_path_to_json(&rel_path, export_root)
        && json_path.is_file()
    {
        let ordered = load_ordered_datatable_rows(&json_path)?;
        if ordered.row_struct == CHAT_LINE_ROW_STRUCT {
            let dt_table_id = dt_tables.get(&canon_ue_path).map(|m| m.table_id);
            return Ok(Some(ChatTableSource {
                canonical_ue_path: canon_ue_path,
                rel_path,
                json_path: Some(json_path),
                dt_table_id,
            }));
        }
    }
    if let Some(meta) = dt_tables.get(&canon_ue_path)
        && meta.row_struct == CHAT_LINE_ROW_STRUCT
    {
        return Ok(Some(ChatTableSource {
            canonical_ue_path: canon_ue_path,
            rel_path: meta.rel_path.clone(),
            json_path: None,
            dt_table_id: Some(meta.table_id),
        }));
    }
    Ok(None)
}

fn load_chat_table_rows_ordered(
    conn: &Connection,
    src: &ChatTableSource,
) -> Result<Vec<(String, Value)>> {
    if let Some(json_path) = src.json_path.as_deref()
        && json_path.is_file()
    {
        let ordered = load_ordered_datatable_rows(json_path)?;
        return Ok(ordered.rows);
    }
    let Some(table_id) = src.dt_table_id else {
        return Ok(Vec::new());
    };
    let mut stmt = conn
        .prepare_cached("SELECT row_name, doc FROM dt_row WHERE table_id = ?1 ORDER BY rowid")
        .map_err(|err| DbError::sqlite("准备按顺序读取 dt_row", err))?;
    let mut rows = stmt
        .query([table_id])
        .map_err(|err| DbError::sqlite("读取 dt_row", err))?;
    let mut out = Vec::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代 dt_row", err))?
    {
        let row_name: String = row
            .get(0)
            .map_err(|err| DbError::sqlite("读取 dt_row.row_name", err))?;
        let raw_doc: String = row
            .get(1)
            .map_err(|err| DbError::sqlite("读取 dt_row.doc", err))?;
        let val: Value =
            serde_json::from_str(&raw_doc).map_err(|source| DbError::DocDeserialize {
                table: "dt_row".to_owned(),
                key: format!("{}/{row_name}", src.rel_path),
                source,
            })?;
        out.push((row_name, val));
    }
    Ok(out)
}

fn relative_dt_path(dt_root: &Path, file: &Path) -> Option<String> {
    let rel = file.strip_prefix(dt_root).ok()?;
    let rel_slash = path_to_slash_string(rel);
    let stripped = rel_slash.strip_suffix(".json").unwrap_or(&rel_slash);
    if stripped.is_empty() {
        None
    } else {
        Some(stripped.to_owned())
    }
}

fn load_string_id_set(conn: &Connection, table: &str, column: &str) -> Result<BTreeSet<String>> {
    let sql = format!("SELECT {column} FROM {table} ORDER BY {column}");
    let mut stmt = conn
        .prepare_cached(&sql)
        .map_err(|err| DbError::sqlite(format!("准备读取 {table}.{column}"), err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite(format!("读取 {table}.{column}"), err))?;
    let mut set = BTreeSet::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite(format!("迭代 {table}.{column}"), err))?
    {
        set.insert(
            row.get(0)
                .map_err(|err| DbError::sqlite(format!("读取 {table}.{column} 值"), err))?,
        );
    }
    Ok(set)
}

fn load_i64_id_set(conn: &Connection, table: &str, column: &str) -> Result<BTreeSet<i64>> {
    let sql = format!("SELECT {column} FROM {table} ORDER BY {column}");
    let mut stmt = conn
        .prepare_cached(&sql)
        .map_err(|err| DbError::sqlite(format!("准备读取 {table}.{column}"), err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite(format!("读取 {table}.{column}"), err))?;
    let mut set = BTreeSet::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite(format!("迭代 {table}.{column}"), err))?
    {
        set.insert(
            row.get(0)
                .map_err(|err| DbError::sqlite(format!("读取 {table}.{column} 值"), err))?,
        );
    }
    Ok(set)
}

fn discover_languages(export_root: &Path) -> Result<Vec<String>> {
    let mut langs: BTreeSet<String> = DEFAULT_LOCRES_LANGUAGES
        .iter()
        .map(|s| (*s).to_owned())
        .collect();
    let loc_dir = localization_dir(export_root);
    if loc_dir.is_dir() {
        let entries =
            fs::read_dir(&loc_dir).map_err(|err| DbError::io("读取本地化目录", &loc_dir, err))?;
        for entry in entries {
            let entry = entry.map_err(|err| DbError::io("遍历本地化目录", &loc_dir, err))?;
            let path = entry.path();
            if path.is_file()
                && path.extension().and_then(|e| e.to_str()) == Some("json")
                && let Some(stem) = path.file_stem().and_then(|s| s.to_str())
                && stem != "manifest"
                && is_safe_language_tag(stem)
            {
                langs.insert(stem.to_owned());
            }
        }
    }
    Ok(langs.into_iter().collect())
}

fn extract_ftext_key(
    resolver: &TextResolver,
    value: &FTextValue,
) -> (Option<String>, Option<String>) {
    match value {
        FTextValue::StringTable { table_id, key, .. } => {
            let ns = resolver
                .load_string_table_by_id(table_id)
                .map(|table| table.table_namespace.clone())
                .unwrap_or_else(|| fallback_table_namespace(table_id));
            (Some(ns), Some(key.clone()))
        }
        FTextValue::Inline { namespace, key, .. } => (Some(namespace.clone()), Some(key.clone())),
        FTextValue::CultureInvariant { .. } => (None, None),
    }
}

fn fallback_table_namespace(table_id: &str) -> String {
    let trimmed = table_id.trim();
    if let Some((_, after_dot)) = trimmed.rsplit_once('.')
        && !after_dot.is_empty()
    {
        return after_dot.to_owned();
    }
    trimmed.rsplit('/').next().unwrap_or(trimmed).to_owned()
}

fn resolve_three_langs(
    resolver: &TextResolver,
    value: &FTextValue,
) -> (Option<String>, Option<String>, Option<String>) {
    (
        resolve_lang_strict(resolver, value, NATIVE_LANGUAGE),
        resolve_lang_strict(resolver, value, "en"),
        resolve_lang_strict(resolver, value, MODEL_LANGUAGE),
    )
}

fn resolve_lang_strict(resolver: &TextResolver, value: &FTextValue, lang: &str) -> Option<String> {
    resolver
        .resolve_with(value, Some(lang), ResolveOptions::strict())
        .text
        .filter(|text| !text.is_empty())
}
