//! Text area (`01_text`) import stage and post-stage inline text finalization.

use std::collections::{BTreeMap, BTreeSet};
use std::time::Instant;

use ffr_data::{
    DEFAULT_LOCRES_LANGUAGES, NATIVE_LANGUAGE, UNTRANSLATED_REASON_MISSING_IN_LOCRES,
    datatable_dir, load_localization, localization_dir, localization_file,
    parse_string_table_document, untranslated_reason_code,
};
use rusqlite::{Connection, params};

use crate::build::datatable::{export_type, json_files_under, read_export_json};
use crate::build::{ImportCtx, StageReport, StageStats};
use crate::error::{DbError, Result};
use crate::schema::LangCol;

/// Origin value stored in `text.origin` for entries loaded from `Localization/<lang>.json`.
pub(crate) const TEXT_ORIGIN_LOCRES: &str = "locres";
/// Origin value stored in `text.origin` for entries backfilled from `string_table_entry`.
pub(crate) const TEXT_ORIGIN_STRING_TABLE: &str = "string_table";
/// Origin value stored in `text.origin` for inline `FText` entries backfilled after domain stages.
pub(crate) const TEXT_ORIGIN_INLINE: &str = "inline";

struct TextRowDraft {
    ja: Option<String>,
    en: Option<String>,
    zh: Option<String>,
    origin: &'static str,
}

#[derive(Default)]
struct InlineCandidate {
    values: BTreeSet<String>,
    by_lang: BTreeMap<String, BTreeSet<String>>,
}

/// Import multilingual localization text (one row per `(ns, key)` with `ja`, `en`, `zh`, `origin`
/// columns into `text`; untranslated and missing-in-locres non-native entries into
/// `text_untranslated`) and string table entries in deterministic natural key order.
pub fn import(ctx: &mut ImportCtx<'_>) -> Result<StageStats> {
    let export_root = ctx.require_data_store()?.export_root();
    let loc_dir = localization_dir(export_root);
    let table_root = datatable_dir(export_root);
    let table_files = json_files_under(&table_root)?;

    let mut languages: BTreeSet<&'static str> = BTreeSet::new();
    // Group by `(ns, key)` -> `lang -> value` so iteration follows natural `(ns, key)` order
    // while giving O(1) access to the native `"ja"` string for untranslated detection.
    let mut text_by_key: BTreeMap<(String, String), BTreeMap<&'static str, String>> =
        BTreeMap::new();
    for language in DEFAULT_LOCRES_LANGUAGES {
        let path = localization_file(export_root, language);
        if !path.is_file() {
            continue;
        }
        let catalog = load_localization(&path)?;
        languages.insert(language);
        for (namespace, entries) in catalog.namespaces {
            for (key, value) in entries {
                let by_lang = text_by_key.entry((namespace.clone(), key)).or_default();
                by_lang.insert(language, value);
            }
        }
    }

    let mut string_tables: BTreeMap<String, ffr_data::StringTable> = BTreeMap::new();
    for file in &table_files {
        let document = read_export_json(file)?;
        if export_type(&document) != Some("StringTable") {
            continue;
        }
        let label = file.display().to_string();
        let table = parse_string_table_document(&document, &label)?;
        let table_id = format!("{}.{}", table.package_path, table.name);
        string_tables.insert(table_id, table);
    }

    let language_count = languages.len() as u64;
    let string_table_count = string_tables.len() as u64;

    if language_count == 0 && string_table_count == 0 {
        return Ok(StageStats::skipped("未实现"));
    }

    // Map `(ns, key)` -> first `source` string in deterministic `table_id` order.
    let mut string_table_sources: BTreeMap<(String, String), String> = BTreeMap::new();
    for table in string_tables.values() {
        for (key, source) in &table.entries {
            string_table_sources
                .entry((table.table_namespace.clone(), key.clone()))
                .or_insert_with(|| source.clone());
        }
    }

    let non_native_langs: Vec<&'static str> = languages
        .iter()
        .copied()
        .filter(|&lang| lang != NATIVE_LANGUAGE)
        .collect();

    let mut text_rows: BTreeMap<(String, String), TextRowDraft> = BTreeMap::new();
    let mut untranslated_rows: BTreeMap<(String, String, &'static str), (String, &'static str)> =
        BTreeMap::new();
    let mut locres_row_count = 0_u64;
    let mut string_table_text_count = 0_u64;

    // 1. Locres rows (`origin = 'locres'`).
    for ((namespace, key), by_lang) in &text_by_key {
        let ja_raw = by_lang.get(NATIVE_LANGUAGE).map(String::as_str);
        let mut ja_col: Option<String> = None;
        let mut en_col: Option<String> = None;
        let mut zh_col: Option<String> = None;

        for (&language, value) in by_lang {
            if let Some(reason) = untranslated_reason_code(language, value, ja_raw) {
                untranslated_rows.insert(
                    (namespace.clone(), key.clone(), language),
                    (value.clone(), reason),
                );
            } else {
                match LangCol::from_lang(language) {
                    Some(LangCol::Ja) => ja_col = Some(value.clone()),
                    Some(LangCol::En) => en_col = Some(value.clone()),
                    Some(LangCol::Zh) => zh_col = Some(value.clone()),
                    None => {}
                }
            }
        }

        // If a non-empty native source exists (from `ja` locres or a StringTable) and a loaded
        // non-native locres catalog lacks `(namespace, key)`, record `missing_in_locres`.
        let missing_source = ja_raw.filter(|s| !s.is_empty()).or_else(|| {
            string_table_sources
                .get(&(namespace.clone(), key.clone()))
                .map(String::as_str)
                .filter(|s| !s.is_empty())
        });
        if let Some(source) = missing_source {
            for &lang in &non_native_langs {
                if !by_lang.contains_key(lang) {
                    untranslated_rows.insert(
                        (namespace.clone(), key.clone(), lang),
                        (source.to_owned(), UNTRANSLATED_REASON_MISSING_IN_LOCRES),
                    );
                }
            }
        }

        if ja_col.is_some() || en_col.is_some() || zh_col.is_some() {
            text_rows.insert(
                (namespace.clone(), key.clone()),
                TextRowDraft {
                    ja: ja_col,
                    en: en_col,
                    zh: zh_col,
                    origin: TEXT_ORIGIN_LOCRES,
                },
            );
            locres_row_count = locres_row_count.saturating_add(1);
        }
    }

    // 2. Backfill non-empty `string_table_entry` keys that have no locres row
    //    (`origin = 'string_table'`). Empty-source entries are placeholder slots, not text.
    for ((namespace, key), source) in &string_table_sources {
        if source.is_empty() || text_by_key.contains_key(&(namespace.clone(), key.clone())) {
            continue;
        }
        text_rows.insert(
            (namespace.clone(), key.clone()),
            TextRowDraft {
                ja: Some(source.clone()),
                en: None,
                zh: None,
                origin: TEXT_ORIGIN_STRING_TABLE,
            },
        );
        string_table_text_count = string_table_text_count.saturating_add(1);

        for &lang in &non_native_langs {
            untranslated_rows.insert(
                (namespace.clone(), key.clone(), lang),
                (source.clone(), UNTRANSLATED_REASON_MISSING_IN_LOCRES),
            );
        }
    }

    let mut text_row_count = 0_u64;
    let mut untranslated_count = 0_u64;
    let mut string_entry_count = 0_u64;
    let mut untranslated_by_lang: BTreeMap<String, u64> = non_native_langs
        .iter()
        .map(|&lang| (lang.to_owned(), 0_u64))
        .collect();

    {
        let tx = ctx.tx();
        let mut insert_language = tx
            .prepare_cached("INSERT INTO text_language (lang, column_name) VALUES (?1, ?2)")
            .map_err(|err| DbError::sqlite("准备写入 text_language", err))?;
        let mut insert_text = tx
            .prepare_cached(
                "INSERT INTO text (id, ns, key, ja, en, zh, origin) \
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
            )
            .map_err(|err| DbError::sqlite("准备写入 text", err))?;
        let mut insert_untranslated = tx
            .prepare_cached(
                "INSERT INTO text_untranslated (ns, key, lang, value, reason) \
                 VALUES (?1, ?2, ?3, ?4, ?5)",
            )
            .map_err(|err| DbError::sqlite("准备写入 text_untranslated", err))?;
        let mut insert_string_table = tx
            .prepare_cached("INSERT INTO string_table (table_id, ns) VALUES (?1, ?2)")
            .map_err(|err| DbError::sqlite("准备写入 string_table", err))?;
        let mut insert_string_entry = tx
            .prepare_cached(
                "INSERT INTO string_table_entry (table_id, key, source) VALUES (?1, ?2, ?3)",
            )
            .map_err(|err| DbError::sqlite("准备写入 string_table_entry", err))?;

        for &language in &languages {
            let column_name = LangCol::from_lang(language)
                .expect("DEFAULT_LOCRES_LANGUAGES must map to a schema v4 column")
                .column();
            insert_language
                .execute(params![language, column_name])
                .map_err(|err| DbError::sqlite(format!("写入语言 {language}"), err))?;
        }

        let mut text_id = 0_i64;
        for ((namespace, key), row) in &text_rows {
            text_id = text_id.saturating_add(1);
            insert_text
                .execute(params![
                    text_id, namespace, key, row.ja, row.en, row.zh, row.origin,
                ])
                .map_err(|err| DbError::sqlite(format!("写入文本 {namespace}/{key}"), err))?;
            text_row_count = text_row_count.saturating_add(1);
        }

        for ((namespace, key, language), (value, reason)) in &untranslated_rows {
            insert_untranslated
                .execute(params![namespace, key, language, value, reason])
                .map_err(|err| {
                    DbError::sqlite(
                        format!("写入未翻译文本 {namespace}/{key}（{language}）"),
                        err,
                    )
                })?;
            *untranslated_by_lang
                .entry((*language).to_owned())
                .or_insert(0) += 1;
            untranslated_count = untranslated_count.saturating_add(1);
        }

        for (table_id, table) in &string_tables {
            insert_string_table
                .execute(params![table_id, table.table_namespace])
                .map_err(|err| DbError::sqlite(format!("写入字符串表 {table_id}"), err))?;
            for (key, source) in &table.entries {
                insert_string_entry
                    .execute(params![table_id, key, source])
                    .map_err(|err| {
                        DbError::sqlite(format!("写入字符串表条目 {table_id}/{key}"), err)
                    })?;
                string_entry_count = string_entry_count.saturating_add(1);
            }
        }

        let mut rebuild_fts = tx
            .prepare_cached(
                "INSERT INTO text_fts (rowid, ja, en, zh) \
                 SELECT id, ja, en, zh FROM text ORDER BY id",
            )
            .map_err(|err| DbError::sqlite("准备构建 text_fts", err))?;
        rebuild_fts
            .execute([])
            .map_err(|err| DbError::sqlite("构建 text_fts", err))?;
    }

    if string_table_count > 0 {
        ctx.record_dir_source(&table_root, Some(string_table_count))?;
    }
    if loc_dir.is_dir() {
        ctx.record_dir_source(&loc_dir, Some(language_count))?;
    }

    let note = format_text_stage_note(
        text_row_count,
        locres_row_count,
        string_table_text_count,
        0,
        untranslated_count,
        &untranslated_by_lang,
        string_table_count,
        string_entry_count,
        None,
    );
    Ok(StageStats::ok_with_note(
        text_row_count
            .saturating_add(untranslated_count)
            .saturating_add(string_entry_count),
        note,
    ))
}

/// Post-stage finalization: scan every companion `*_untranslated` table, backfill inline texts
/// whose `(text_ns, text_key)` is not yet in `text` (with `origin = 'inline'`, `ja = source`,
/// matching `text_fts` entries, and `text_untranslated` rows with `reason = 'missing_in_locres'`),
/// record `build_issue(kind = 'inline_text_conflict')` when one `(ns, key)` has multiple distinct
/// originals, and update the `text` stage report accordingly.
pub(crate) fn finalize_inline_texts(
    conn: &mut Connection,
    text_report: &mut StageReport,
) -> Result<()> {
    let start = Instant::now();
    let tx = conn
        .transaction()
        .map_err(|err| DbError::sqlite("开启内联文本收尾补入事务", err))?;

    let companion_tables = discover_companion_untranslated_tables(&tx)?;
    if companion_tables.is_empty() {
        return Ok(());
    }

    let non_native_langs = load_non_native_languages(&tx)?;
    let existing_text_keys = load_existing_text_keys(&tx)?;
    let mut existing_untranslated = load_existing_untranslated_keys(&tx)?;
    let mut next_text_id: i64 = tx
        .query_row("SELECT COALESCE(MAX(id), 0) FROM text", [], |row| {
            row.get(0)
        })
        .map_err(|err| DbError::sqlite("查询 text 最大 id", err))?;

    let mut candidates: BTreeMap<(String, String), InlineCandidate> = BTreeMap::new();
    for table in &companion_tables {
        let sql = format!("SELECT text_ns, text_key, lang, value FROM \"{table}\"");
        let mut stmt = tx
            .prepare(&sql)
            .map_err(|err| DbError::sqlite(format!("准备扫描伴随表 {table}"), err))?;
        let mut rows = stmt
            .query([])
            .map_err(|err| DbError::sqlite(format!("扫描伴随表 {table}"), err))?;
        while let Some(row) = rows
            .next()
            .map_err(|err| DbError::sqlite(format!("读取伴随表 {table} 行"), err))?
        {
            let ns: String = row
                .get(0)
                .map_err(|err| DbError::sqlite(format!("读取 {table}.text_ns"), err))?;
            let key: String = row
                .get(1)
                .map_err(|err| DbError::sqlite(format!("读取 {table}.text_key"), err))?;
            let lang: String = row
                .get(2)
                .map_err(|err| DbError::sqlite(format!("读取 {table}.lang"), err))?;
            let value: String = row
                .get(3)
                .map_err(|err| DbError::sqlite(format!("读取 {table}.value"), err))?;
            if value.is_empty() {
                continue;
            }
            let entry = candidates.entry((ns, key)).or_default();
            entry.values.insert(value.clone());
            entry.by_lang.entry(lang).or_default().insert(value);
        }
    }

    let mut added_text_rows = 0_u64;
    let mut added_untrans_rows = 0_u64;
    let mut added_untrans_by_lang: BTreeMap<String, u64> = non_native_langs
        .iter()
        .map(|lang| (lang.clone(), 0_u64))
        .collect();
    let mut conflict_count = 0_u64;

    {
        let mut insert_text = tx
            .prepare_cached(
                "INSERT INTO text (id, ns, key, ja, en, zh, origin) \
                 VALUES (?1, ?2, ?3, ?4, NULL, NULL, ?5)",
            )
            .map_err(|err| DbError::sqlite("准备补入内联 text", err))?;
        let mut insert_fts = tx
            .prepare_cached("INSERT INTO text_fts (rowid, ja, en, zh) VALUES (?1, ?2, NULL, NULL)")
            .map_err(|err| DbError::sqlite("准备补入内联 text_fts", err))?;
        let mut insert_untrans = tx
            .prepare_cached(
                "INSERT INTO text_untranslated (ns, key, lang, value, reason) \
                 VALUES (?1, ?2, ?3, ?4, ?5)",
            )
            .map_err(|err| DbError::sqlite("准备补入内联 text_untranslated", err))?;
        let mut insert_issue = tx
            .prepare_cached(
                "INSERT INTO build_issue (stage, kind, subject, detail) \
                 VALUES ('text', 'inline_text_conflict', ?1, ?2)",
            )
            .map_err(|err| DbError::sqlite("准备写入内联文本冲突 build_issue", err))?;

        for ((ns, key), candidate) in candidates {
            if !existing_text_keys.contains(&(ns.clone(), key.clone())) {
                let mut iter = candidate.values.iter();
                let Some(chosen) = iter.next() else {
                    continue;
                };
                let others: Vec<&str> = iter.map(String::as_str).collect();
                if !others.is_empty() {
                    let subject = format!("{ns}|{key}");
                    let detail = format_inline_conflict_detail(chosen, &others);
                    insert_issue
                        .execute(params![subject, detail])
                        .map_err(|err| {
                            DbError::sqlite(format!("写入内联文本冲突 {ns}/{key}"), err)
                        })?;
                    conflict_count = conflict_count.saturating_add(1);
                }

                next_text_id = next_text_id.saturating_add(1);
                insert_text
                    .execute(params![next_text_id, ns, key, chosen, TEXT_ORIGIN_INLINE])
                    .map_err(|err| DbError::sqlite(format!("补入内联文本 {ns}/{key}"), err))?;
                insert_fts
                    .execute(params![next_text_id, chosen])
                    .map_err(|err| DbError::sqlite(format!("补入内联文本索引 {ns}/{key}"), err))?;
                added_text_rows = added_text_rows.saturating_add(1);

                let target_langs: BTreeSet<&str> = non_native_langs
                    .iter()
                    .map(String::as_str)
                    .chain(candidate.by_lang.keys().map(String::as_str))
                    .collect();
                for lang in target_langs {
                    if existing_untranslated.insert((ns.clone(), key.clone(), lang.to_owned())) {
                        insert_untrans
                            .execute(params![
                                ns,
                                key,
                                lang,
                                chosen,
                                UNTRANSLATED_REASON_MISSING_IN_LOCRES
                            ])
                            .map_err(|err| {
                                DbError::sqlite(
                                    format!("补入内联未翻译文本 {ns}/{key}（{lang}）"),
                                    err,
                                )
                            })?;
                        *added_untrans_by_lang.entry(lang.to_owned()).or_insert(0) += 1;
                        added_untrans_rows = added_untrans_rows.saturating_add(1);
                    }
                }
            } else {
                // `(ns, key)` already has a `locres`/`string_table` row in `text`; ensure any
                // partial-language inline missing entry is also reflected in `text_untranslated`.
                let mut missing_langs: Vec<&str> = Vec::new();
                let mut missing_vals: BTreeSet<&str> = BTreeSet::new();
                for (lang, vals) in &candidate.by_lang {
                    if !existing_untranslated.contains(&(ns.clone(), key.clone(), lang.clone())) {
                        missing_langs.push(lang.as_str());
                        for val in vals {
                            missing_vals.insert(val.as_str());
                        }
                    }
                }
                let mut iter = missing_vals.iter().copied();
                let Some(chosen) = iter.next() else {
                    continue;
                };
                let others: Vec<&str> = iter.collect();
                if !others.is_empty() {
                    let subject = format!("{ns}|{key}");
                    let detail = format_inline_conflict_detail(chosen, &others);
                    insert_issue
                        .execute(params![subject, detail])
                        .map_err(|err| {
                            DbError::sqlite(format!("写入内联文本冲突 {ns}/{key}"), err)
                        })?;
                    conflict_count = conflict_count.saturating_add(1);
                }
                for lang in missing_langs {
                    if existing_untranslated.insert((ns.clone(), key.clone(), lang.to_owned())) {
                        insert_untrans
                            .execute(params![
                                ns,
                                key,
                                lang,
                                chosen,
                                UNTRANSLATED_REASON_MISSING_IN_LOCRES
                            ])
                            .map_err(|err| {
                                DbError::sqlite(
                                    format!("补入部分缺译内联文本 {ns}/{key}（{lang}）"),
                                    err,
                                )
                            })?;
                        *added_untrans_by_lang.entry(lang.to_owned()).or_insert(0) += 1;
                        added_untrans_rows = added_untrans_rows.saturating_add(1);
                    }
                }
            }
        }
    }

    if added_text_rows == 0 && added_untrans_rows == 0 {
        tx.commit()
            .map_err(|err| DbError::sqlite("提交空内联文本收尾事务", err))?;
        return Ok(());
    }

    let (locres_count, st_text_count, inline_count) = query_text_counts_by_origin(&tx)?;
    let total_text_rows = locres_count
        .saturating_add(st_text_count)
        .saturating_add(inline_count);
    let (total_untranslated, final_untrans_by_lang) =
        query_untranslated_counts_by_lang(&tx, &non_native_langs)?;
    let string_table_count: u64 = query_u64(&tx, "SELECT COUNT(*) FROM string_table")?;
    let string_entry_count: u64 = query_u64(&tx, "SELECT COUNT(*) FROM string_table_entry")?;

    tx.commit()
        .map_err(|err| DbError::sqlite("提交内联文本收尾补入事务", err))?;

    let backfill_summary = InlineBackfillSummary {
        text_rows: added_text_rows,
        untranslated_rows: added_untrans_rows,
        untranslated_by_lang: added_untrans_by_lang,
        conflicts: conflict_count,
    };
    text_report.rows = total_text_rows
        .saturating_add(total_untranslated)
        .saturating_add(string_entry_count);
    text_report.millis = text_report
        .millis
        .saturating_add(start.elapsed().as_millis() as u64);
    text_report.note = format_text_stage_note(
        total_text_rows,
        locres_count,
        st_text_count,
        inline_count,
        total_untranslated,
        &final_untrans_by_lang,
        string_table_count,
        string_entry_count,
        Some(&backfill_summary),
    );
    Ok(())
}

struct InlineBackfillSummary {
    text_rows: u64,
    untranslated_rows: u64,
    untranslated_by_lang: BTreeMap<String, u64>,
    conflicts: u64,
}

#[allow(clippy::too_many_arguments)]
fn format_text_stage_note(
    text_total: u64,
    locres_count: u64,
    string_table_text_count: u64,
    inline_count: u64,
    untranslated_total: u64,
    untranslated_by_lang: &BTreeMap<String, u64>,
    string_table_count: u64,
    string_entry_count: u64,
    backfill: Option<&InlineBackfillSummary>,
) -> String {
    let untrans_detail = format_lang_breakdown(
        "text_untranslated",
        untranslated_total,
        untranslated_by_lang,
    );
    let mut note = format!(
        "text={text_total}(locres={locres_count}, string_table={string_table_text_count}, inline={inline_count}), \
         {untrans_detail}, string_table={string_table_count}, string_table_entry={string_entry_count}"
    );
    if let Some(bf) = backfill {
        let bf_untrans = format_lang_breakdown(
            "text_untranslated",
            bf.untranslated_rows,
            &bf.untranslated_by_lang,
        );
        if bf.conflicts > 0 {
            note.push_str(&format!(
                "；内联收尾补入 text={}, {bf_untrans}, conflict={}",
                bf.text_rows, bf.conflicts
            ));
        } else {
            note.push_str(&format!(
                "；内联收尾补入 text={}, {bf_untrans}",
                bf.text_rows
            ));
        }
    }
    note
}

fn format_lang_breakdown(label: &str, total: u64, by_lang: &BTreeMap<String, u64>) -> String {
    if by_lang.is_empty() {
        format!("{label}={total}")
    } else {
        let parts: Vec<String> = by_lang
            .iter()
            .map(|(lang, count)| format!("{lang}={count}"))
            .collect();
        format!("{label}={total}({})", parts.join(", "))
    }
}

fn format_inline_conflict_detail(chosen: &str, others: &[&str]) -> String {
    let total = others.len() + 1;
    let rest = others
        .iter()
        .map(|val| format!("「{val}」"))
        .collect::<Vec<_>>()
        .join("、");
    format!("内联文本存在多条不同原文（共 {total} 种，按排序采用「{chosen}」，其余：{rest}）")
}

fn discover_companion_untranslated_tables(conn: &Connection) -> Result<Vec<String>> {
    let mut stmt = conn
        .prepare_cached(
            "SELECT name FROM sqlite_master \
             WHERE type = 'table' \
               AND name LIKE '%\\_untranslated' ESCAPE '\\' \
               AND name != 'text_untranslated' \
             ORDER BY name",
        )
        .map_err(|err| DbError::sqlite("准备查询未翻译伴随表清单", err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite("查询未翻译伴随表清单", err))?;
    let mut out = Vec::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代未翻译伴随表清单", err))?
    {
        out.push(
            row.get(0)
                .map_err(|err| DbError::sqlite("读取伴随表名", err))?,
        );
    }
    Ok(out)
}

fn load_non_native_languages(conn: &Connection) -> Result<Vec<String>> {
    let mut stmt = conn
        .prepare_cached("SELECT lang FROM text_language WHERE lang != 'ja' ORDER BY lang")
        .map_err(|err| DbError::sqlite("准备读取非日文语言列表", err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite("读取非日文语言列表", err))?;
    let mut out = Vec::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代非日文语言列表", err))?
    {
        out.push(
            row.get(0)
                .map_err(|err| DbError::sqlite("读取 text_language.lang", err))?,
        );
    }
    Ok(out)
}

fn load_existing_text_keys(conn: &Connection) -> Result<BTreeSet<(String, String)>> {
    let mut stmt = conn
        .prepare_cached("SELECT ns, key FROM text")
        .map_err(|err| DbError::sqlite("准备读取已有 text 键", err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite("读取已有 text 键", err))?;
    let mut out = BTreeSet::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代已有 text 键", err))?
    {
        out.insert((
            row.get(0)
                .map_err(|err| DbError::sqlite("读取 text.ns", err))?,
            row.get(1)
                .map_err(|err| DbError::sqlite("读取 text.key", err))?,
        ));
    }
    Ok(out)
}

fn load_existing_untranslated_keys(
    conn: &Connection,
) -> Result<BTreeSet<(String, String, String)>> {
    let mut stmt = conn
        .prepare_cached("SELECT ns, key, lang FROM text_untranslated")
        .map_err(|err| DbError::sqlite("准备读取已有 text_untranslated 键", err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite("读取已有 text_untranslated 键", err))?;
    let mut out = BTreeSet::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代已有 text_untranslated 键", err))?
    {
        out.insert((
            row.get(0)
                .map_err(|err| DbError::sqlite("读取 text_untranslated.ns", err))?,
            row.get(1)
                .map_err(|err| DbError::sqlite("读取 text_untranslated.key", err))?,
            row.get(2)
                .map_err(|err| DbError::sqlite("读取 text_untranslated.lang", err))?,
        ));
    }
    Ok(out)
}

fn query_text_counts_by_origin(conn: &Connection) -> Result<(u64, u64, u64)> {
    let mut stmt = conn
        .prepare_cached("SELECT origin, COUNT(*) FROM text GROUP BY origin")
        .map_err(|err| DbError::sqlite("准备按 origin 统计 text 行数", err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite("按 origin 统计 text 行数", err))?;
    let mut locres = 0_u64;
    let mut string_table = 0_u64;
    let mut inline = 0_u64;
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("读取 text.origin 统计", err))?
    {
        let origin: String = row
            .get(0)
            .map_err(|err| DbError::sqlite("读取 text.origin", err))?;
        let count_i64: i64 = row
            .get(1)
            .map_err(|err| DbError::sqlite("读取 text 行数", err))?;
        let count = u64::try_from(count_i64).unwrap_or(0);
        match origin.as_str() {
            TEXT_ORIGIN_LOCRES => locres = count,
            TEXT_ORIGIN_STRING_TABLE => string_table = count,
            TEXT_ORIGIN_INLINE => inline = count,
            _ => {}
        }
    }
    Ok((locres, string_table, inline))
}

fn query_untranslated_counts_by_lang(
    conn: &Connection,
    non_native_langs: &[String],
) -> Result<(u64, BTreeMap<String, u64>)> {
    let mut by_lang: BTreeMap<String, u64> = non_native_langs
        .iter()
        .map(|lang| (lang.clone(), 0_u64))
        .collect();
    let mut stmt = conn
        .prepare_cached("SELECT lang, COUNT(*) FROM text_untranslated GROUP BY lang ORDER BY lang")
        .map_err(|err| DbError::sqlite("准备按语言统计 text_untranslated 行数", err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite("按语言统计 text_untranslated 行数", err))?;
    let mut total = 0_u64;
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("读取 text_untranslated 语言统计", err))?
    {
        let lang: String = row
            .get(0)
            .map_err(|err| DbError::sqlite("读取 text_untranslated.lang", err))?;
        let count_i64: i64 = row
            .get(1)
            .map_err(|err| DbError::sqlite("读取 text_untranslated 计数", err))?;
        let count = u64::try_from(count_i64).unwrap_or(0);
        by_lang.insert(lang, count);
        total = total.saturating_add(count);
    }
    Ok((total, by_lang))
}

fn query_u64(conn: &Connection, sql: &str) -> Result<u64> {
    let count_i64: i64 = conn
        .query_row(sql, [], |row| row.get(0))
        .map_err(|err| DbError::sqlite(format!("执行计数查询 {sql}"), err))?;
    Ok(u64::try_from(count_i64).unwrap_or(0))
}
