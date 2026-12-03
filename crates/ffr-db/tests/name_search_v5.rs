//! Equivalence tests comparing schema v5 direct object-table name search (`unit_fts`,
//! `skill_fts`, `map_fts`, `item_fts`, partial covering indexes, and `COLLATE NOCASE` indexes)
//! against the legacy v4 derived-table design (`unit_name`, `skill_name`, `world_name`, and
//! `*_fts`) on the same self-authored synthetic data.

use std::collections::HashSet;
use std::fs;
use std::path::Path;

use ffr_db::testing::{assert_uses_index, build_temp_db, fixture_area_dir};
use ffr_db::{BuildInputs, Stage};
use rusqlite::{Connection, params};
use serde_json::{Value, json};

fn copy_dir_recursive(src: &Path, dst: &Path) {
    fs::create_dir_all(dst).expect("create target dir");
    for entry in fs::read_dir(src).expect("read source dir") {
        let entry = entry.expect("dir entry");
        let from = entry.path();
        let to = dst.join(entry.file_name());
        if entry.file_type().expect("file type").is_dir() {
            copy_dir_recursive(&from, &to);
        } else {
            fs::copy(&from, &to).expect("copy fixture file");
        }
    }
}

fn read_json(path: &Path) -> Value {
    serde_json::from_str(&fs::read_to_string(path).expect("read json")).expect("parse json")
}

fn write_json(path: &Path, value: &Value) {
    fs::write(
        path,
        serde_json::to_string_pretty(value).expect("serialize json"),
    )
    .expect("write json");
}

fn like_pattern(query: &str) -> String {
    let mut escaped = String::with_capacity(query.len() + 2);
    escaped.push('%');
    for ch in query.chars() {
        if matches!(ch, '\\' | '%' | '_') {
            escaped.push('\\');
        }
        escaped.push(ch);
    }
    escaped.push('%');
    escaped
}

fn legacy_fts_phrase(lang_col: &str, query: &str) -> String {
    let escaped = query.replace('"', "\"\"");
    format!("{lang_col} : \"{escaped}\"")
}

fn lang_to_legacy_col(lang: &str) -> Option<&'static str> {
    match lang {
        "ja" => Some("ja"),
        "en" => Some("en"),
        "zh-Hans" => Some("zh"),
        _ => None,
    }
}

fn install_legacy_name_tables(conn: &Connection) {
    conn.execute_batch(
        "CREATE TABLE unit_name (
            unit_id INTEGER PRIMARY KEY,
            ja TEXT,
            en TEXT,
            zh TEXT
        );
        CREATE VIRTUAL TABLE unit_name_fts USING fts5(
            ja, en, zh,
            content='unit_name',
            content_rowid='unit_id',
            tokenize='trigram'
        );
        CREATE INDEX idx_unit_name_col_ja ON unit_name(ja, unit_id) WHERE ja IS NOT NULL;
        CREATE INDEX idx_unit_name_col_en ON unit_name(en, unit_id) WHERE en IS NOT NULL;
        CREATE INDEX idx_unit_name_col_zh ON unit_name(zh, unit_id) WHERE zh IS NOT NULL;

        CREATE TABLE skill_name (
            skill_id INTEGER PRIMARY KEY,
            ja TEXT,
            en TEXT,
            zh TEXT
        );
        CREATE VIRTUAL TABLE skill_name_fts USING fts5(
            ja, en, zh,
            content='skill_name',
            content_rowid='skill_id',
            tokenize='trigram'
        );
        CREATE INDEX idx_skill_name_col_ja ON skill_name(ja, skill_id) WHERE ja IS NOT NULL;
        CREATE INDEX idx_skill_name_col_en ON skill_name(en, skill_id) WHERE en IS NOT NULL;
        CREATE INDEX idx_skill_name_col_zh ON skill_name(zh, skill_id) WHERE zh IS NOT NULL;

        CREATE TABLE world_name (
            id INTEGER PRIMARY KEY,
            entity_kind TEXT NOT NULL,
            entity_id INTEGER NOT NULL,
            ja TEXT,
            en TEXT,
            zh TEXT,
            en_lower TEXT,
            UNIQUE (entity_kind, entity_id)
        );
        CREATE VIRTUAL TABLE world_name_fts USING fts5(
            ja, en, zh,
            content='world_name',
            content_rowid='id',
            tokenize='trigram'
        );
        CREATE INDEX idx_world_name_ja ON world_name(entity_kind, ja, entity_id) WHERE ja IS NOT NULL;
        CREATE INDEX idx_world_name_en_lower ON world_name(entity_kind, en_lower, entity_id) WHERE en_lower IS NOT NULL;
        CREATE INDEX idx_world_name_zh ON world_name(entity_kind, zh, entity_id) WHERE zh IS NOT NULL;",
    )
    .expect("create legacy name tables");

    conn.execute_batch(
        "INSERT INTO unit_name (unit_id, ja, en, zh)
         SELECT id, name_ja, name_en, name_zh FROM unit
         WHERE name_ja IS NOT NULL OR name_en IS NOT NULL OR name_zh IS NOT NULL
         ORDER BY id;
         INSERT INTO unit_name_fts (rowid, ja, en, zh)
         SELECT unit_id, ja, en, zh FROM unit_name ORDER BY unit_id;

         INSERT INTO skill_name (skill_id, ja, en, zh)
         SELECT id, name_ja, name_en, name_zh FROM skill
         WHERE name_ja IS NOT NULL OR name_en IS NOT NULL OR name_zh IS NOT NULL
         ORDER BY id;
         INSERT INTO skill_name_fts (rowid, ja, en, zh)
         SELECT skill_id, ja, en, zh FROM skill_name ORDER BY skill_id;",
    )
    .expect("populate legacy battle name tables");

    let mut row_id = 0_i64;
    for (kind, table) in [("item", "item"), ("map", "map")] {
        let sql = format!(
            "SELECT id, name_ja, name_en, name_zh FROM {table} \
             WHERE name_ja IS NOT NULL OR name_en IS NOT NULL OR name_zh IS NOT NULL \
             ORDER BY id"
        );
        type WorldNameTuple = (i64, Option<String>, Option<String>, Option<String>);
        let mut sel = conn.prepare(&sql).expect("prepare world select");
        let rows: Vec<WorldNameTuple> = sel
            .query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)))
            .expect("query world rows")
            .collect::<std::result::Result<Vec<_>, _>>()
            .expect("collect world rows");

        for (entity_id, ja, en, zh) in rows {
            let ja = ja.filter(|s| !s.trim().is_empty());
            let en = en.filter(|s| !s.trim().is_empty());
            let zh = zh.filter(|s| !s.trim().is_empty());
            if ja.is_none() && en.is_none() && zh.is_none() {
                continue;
            }
            row_id += 1;
            let en_lower = en.as_deref().map(str::to_lowercase);
            conn.execute(
                "INSERT INTO world_name (id, entity_kind, entity_id, ja, en, zh, en_lower) \
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
                params![row_id, kind, entity_id, ja, en, zh, en_lower],
            )
            .expect("insert world_name");
            conn.execute(
                "INSERT INTO world_name_fts (rowid, ja, en, zh) VALUES (?1, ?2, ?3, ?4)",
                params![row_id, ja, en, zh],
            )
            .expect("insert world_name_fts");
        }
    }
}

struct LegacyBattleTable {
    entity_table: &'static str,
    name_table: &'static str,
    pk_col: &'static str,
    fts_table: &'static str,
    idx_prefix: &'static str,
}

const LEGACY_UNIT: LegacyBattleTable = LegacyBattleTable {
    entity_table: "unit",
    name_table: "unit_name",
    pk_col: "unit_id",
    fts_table: "unit_name_fts",
    idx_prefix: "idx_unit_name_col",
};

const LEGACY_SKILL: LegacyBattleTable = LegacyBattleTable {
    entity_table: "skill",
    name_table: "skill_name",
    pk_col: "skill_id",
    fts_table: "skill_name_fts",
    idx_prefix: "idx_skill_name_col",
};

fn legacy_battle_lookup_ids(
    conn: &Connection,
    spec: &LegacyBattleTable,
    query: &str,
    lang: &str,
) -> Vec<i64> {
    if query.is_empty() || lang.is_empty() {
        return Vec::new();
    }
    let Some(col) = lang_to_legacy_col(lang) else {
        return Vec::new();
    };
    let name_col = format!("name_{col}");
    let mut results = Vec::new();
    let mut seen = HashSet::new();

    let exact_sql = format!(
        "SELECT id FROM {} WHERE {name_col} = ?1 ORDER BY id",
        spec.entity_table
    );
    let mut exact_stmt = conn.prepare(&exact_sql).expect("prepare exact");
    for id in exact_stmt
        .query_map([query], |r| r.get::<_, i64>(0))
        .expect("query exact")
        .map(|r| r.expect("row"))
    {
        if seen.insert(id) {
            results.push(id);
        }
    }

    let contains_ids: Vec<i64> = if query.chars().count() >= 3 {
        let fts_sql = format!(
            "SELECT e.id FROM {fts} \
             JOIN {ent} e ON e.id = {fts}.rowid \
             WHERE {fts} MATCH ?1 AND e.{name_col} != ?2 \
             ORDER BY e.id",
            fts = spec.fts_table,
            ent = spec.entity_table,
        );
        let mut stmt = conn.prepare(&fts_sql).expect("prepare fts");
        let phrase = legacy_fts_phrase(col, query);
        stmt.query_map(params![phrase, query], |r| r.get::<_, i64>(0))
            .expect("query fts")
            .map(|r| r.expect("row"))
            .collect()
    } else {
        let like_sql = format!(
            "SELECT e.id FROM {name} n INDEXED BY {idx}_{col} \
             JOIN {ent} e ON e.id = n.{pk} \
             WHERE n.{col} IS NOT NULL AND n.{col} LIKE ?1 ESCAPE '\\' AND n.{col} != ?2 \
             ORDER BY e.id",
            name = spec.name_table,
            idx = spec.idx_prefix,
            ent = spec.entity_table,
            pk = spec.pk_col,
        );
        let mut stmt = conn.prepare(&like_sql).expect("prepare like");
        let pattern = like_pattern(query);
        stmt.query_map(params![pattern, query], |r| r.get::<_, i64>(0))
            .expect("query like")
            .map(|r| r.expect("row"))
            .collect()
    };

    for id in contains_ids {
        if seen.insert(id) {
            results.push(id);
        }
    }
    results
}

fn legacy_world_lookup_ids(
    conn: &Connection,
    entity_kind: &str,
    query: &str,
    lang: &str,
) -> Vec<i64> {
    let needle = query.trim();
    if needle.is_empty() {
        return Vec::new();
    }
    let Some(col) = lang_to_legacy_col(lang) else {
        return Vec::new();
    };
    if needle.chars().count() >= 3 {
        let phrase = legacy_fts_phrase(col, needle);
        let mut stmt = conn
            .prepare(
                "SELECT w.entity_id FROM world_name_fts \
                 JOIN world_name w ON w.id = world_name_fts.rowid \
                 WHERE world_name_fts MATCH ?1 AND w.entity_kind = ?2 \
                 ORDER BY w.entity_id",
            )
            .expect("prepare world fts");
        stmt.query_map(params![phrase, entity_kind], |r| r.get::<_, i64>(0))
            .expect("query world fts")
            .map(|r| r.expect("row"))
            .collect()
    } else if col == "en" {
        let lower = needle.to_lowercase();
        let mut stmt = conn
            .prepare(
                "SELECT w.entity_id FROM world_name w INDEXED BY idx_world_name_en_lower \
                 WHERE w.entity_kind = ?1 AND w.en_lower IS NOT NULL AND instr(w.en_lower, ?2) > 0 \
                 ORDER BY w.entity_id",
            )
            .expect("prepare world en short");
        stmt.query_map(params![entity_kind, lower], |r| r.get::<_, i64>(0))
            .expect("query world en short")
            .map(|r| r.expect("row"))
            .collect()
    } else {
        let pattern = like_pattern(needle);
        let sql = format!(
            "SELECT w.entity_id FROM world_name w INDEXED BY idx_world_name_{col} \
             WHERE w.entity_kind = ?1 AND w.{col} IS NOT NULL AND w.{col} LIKE ?2 ESCAPE '\\' \
             ORDER BY w.entity_id"
        );
        let mut stmt = conn.prepare(&sql).expect("prepare world short");
        stmt.query_map(params![entity_kind, pattern], |r| r.get::<_, i64>(0))
            .expect("query world short")
            .map(|r| r.expect("row"))
            .collect()
    }
}

#[test]
fn v5_object_table_name_search_matches_legacy_derived_tables_row_for_row() {
    // 1. Augment synthetic battle + world fixtures with extra multilingual & punctuation cases
    //    (curly apostrophe `’`, mixed case, untranslated kana, and all-NULL map name).
    let temp = tempfile::tempdir().expect("create temp workspace");
    let battle_export = temp.path().join("battle_export");
    copy_dir_recursive(&fixture_area_dir("battle").join("export"), &battle_export);

    let world_export = temp.path().join("world_export");
    copy_dir_recursive(&fixture_area_dir("world").join("export"), &world_export);
    {
        let loc_dir = world_export.join("Localization");
        for (file, map_val, item_val) in [
            ("ja.json", "賢者の塔", "職人の包丁"),
            ("en.json", "Sage’s Tower", "Chef’s Knife"),
            ("zh-Hans.json", "贤者之塔", "主厨菜刀"),
        ] {
            let p = loc_dir.join(file);
            let mut doc = read_json(&p);
            doc["ST_FakeWorld"]["Map_SageTower"] = json!(map_val);
            doc["ST_FakeWorld"]["Item_ChefKnife"] = json!(item_val);
            write_json(&p, &doc);
        }

        let st_path =
            world_export.join("FFRS/Content/Datatable/Strings/WorldFake/ST_FakeWorld.json");
        let mut st_doc = read_json(&st_path);
        let st_entries = st_doc[0]["StringTable"]["KeysToEntries"]
            .as_object_mut()
            .expect("ST_FakeWorld KeysToEntries");
        st_entries.insert("Map_SageTower".to_owned(), json!("賢者の塔"));
        st_entries.insert("Item_ChefKnife".to_owned(), json!("職人の包丁"));
        write_json(&st_path, &st_doc);

        // Add one map with a curly apostrophe in English and one unnamed map (all-NULL names).
        let map_path = world_export.join("FFRS/Content/Datatable/Map/CDT_MapData_Prod.json");
        let mut map_doc = read_json(&map_path);
        let base_map = map_doc[0]["Rows"]["FakeTown01"].clone();
        let map_rows = map_doc[0]["Rows"].as_object_mut().expect("map Rows");

        let mut sage_map = base_map.clone();
        sage_map["ID"] = json!(3990);
        sage_map["Level"] = json!({
            "AssetPathName": "/Game/Map/Dng/01Fake/Dng_SageTower_PL.Dng_SageTower_PL",
            "SubPathString": ""
        });
        sage_map["Name"] = json!({
            "TableId": "/Game/Datatable/Strings/WorldFake/ST_FakeWorld.ST_FakeWorld",
            "Key": "Map_SageTower",
            "SourceString": "賢者の塔",
            "LocalizedString": "賢者の塔"
        });
        map_rows.insert("Map_SageTower".to_owned(), sage_map);

        let mut null_map = base_map;
        null_map["ID"] = json!(3991);
        null_map["Level"] = json!({
            "AssetPathName": "/Game/Map/Dng/01Fake/Dng_Unnamed_PL.Dng_Unnamed_PL",
            "SubPathString": ""
        });
        null_map["Name"] = json!({ "CultureInvariantString": null });
        map_rows.insert("Map_Unnamed".to_owned(), null_map);
        write_json(&map_path, &map_doc);

        // Add one item with a curly apostrophe in English.
        let item_path =
            world_export.join("FFRS/Content/Datatable/Item/DT_ConsumablesItemData.json");
        let mut item_doc = read_json(&item_path);
        let base_item = item_doc[0]["Rows"]["FakeHerb"].clone();
        let item_rows = item_doc[0]["Rows"].as_object_mut().expect("item Rows");
        let mut knife_item = base_item;
        knife_item["ID"] = json!(9600);
        knife_item["Name"] = json!({
            "TableId": "/Game/Datatable/Strings/WorldFake/ST_FakeWorld.ST_FakeWorld",
            "Key": "Item_ChefKnife",
            "SourceString": "職人の包丁",
            "LocalizedString": "職人の包丁"
        });
        item_rows.insert("Item_ChefKnife".to_owned(), knife_item);
        write_json(&item_path, &item_doc);
    }

    let battle_db = build_temp_db(
        "equiv-battle",
        BuildInputs {
            export: Some(battle_export),
            ..BuildInputs::default()
        },
        Some(vec![Stage::Text, Stage::Battle]),
    )
    .expect("build battle db");

    let world_db = build_temp_db(
        "equiv-world",
        BuildInputs {
            export: Some(world_export),
            ..BuildInputs::default()
        },
        Some(vec![Stage::Text, Stage::World]),
    )
    .expect("build world db");

    // 2. Copy each built DB to a writable scratch copy and attach the legacy v4 derived tables.
    let battle_cmp_path = temp.path().join("battle_cmp.sqlite");
    fs::copy(battle_db.path(), &battle_cmp_path).expect("copy battle db");
    let battle_conn = Connection::open(&battle_cmp_path).expect("open battle copy");
    install_legacy_name_tables(&battle_conn);

    let world_cmp_path = temp.path().join("world_cmp.sqlite");
    fs::copy(world_db.path(), &world_cmp_path).expect("copy world db");
    let world_conn = Connection::open(&world_cmp_path).expect("open world copy");
    install_legacy_name_tables(&world_conn);

    // 3. Compare unit & skill name lookups across ja / en / zh-Hans (1-char, 2-char, 3+ chars,
    //    exact duplicates + contains, mixed case, untranslated, empty, missing).
    let battle_cases: &[(&str, &str)] = &[
        // ja: 1-char, 2-char, 3+ chars, exact, missing
        ("氷", "ja"),
        ("敵", "ja"),
        ("テス", "ja"),
        ("氷槍", "ja"),
        ("テスト未訳敵", "ja"),
        ("テスト氷槍", "ja"),
        ("存在しない", "ja"),
        // en: 1-char, 2-char, 3+ chars, mixed case, exact, missing
        ("c", "en"),
        ("F", "en"),
        ("ic", "en"),
        ("CO", "en"),
        ("guardian", "en"),
        ("GUARDIAN", "en"),
        ("Frostwing Prototype", "en"),
        ("frostwing prototype", "en"),
        ("Synth Ice Spike", "en"),
        ("synth ice", "en"),
        ("Untranslated Foe", "en"),
        ("NoSuchEntity", "en"),
        // zh-Hans: 1-char, 2-char, 3+ chars, exact+contains, untranslated rejection, empty
        ("兽", "zh-Hans"),
        ("冰", "zh-Hans"),
        ("霜翼", "zh-Hans"),
        ("冰刺", "zh-Hans"),
        ("霜翼试作兽", "zh-Hans"),
        ("试作冰刺", "zh-Hans"),
        ("テスト未訳敵", "zh-Hans"),
        ("", "zh-Hans"),
        ("不存在", "zh-Hans"),
    ];

    for &(query, lang) in battle_cases {
        let new_unit_ids: Vec<i64> = battle_db
            .db()
            .units_by_name(query, lang)
            .expect("new units_by_name")
            .into_iter()
            .map(|u| u.id)
            .collect();
        let old_unit_ids = legacy_battle_lookup_ids(&battle_conn, &LEGACY_UNIT, query, lang);
        assert_eq!(
            new_unit_ids, old_unit_ids,
            "units_by_name mismatch for query={query:?} lang={lang:?}"
        );

        let new_skill_ids: Vec<i64> = battle_db
            .db()
            .skills_by_name(query, lang)
            .expect("new skills_by_name")
            .into_iter()
            .map(|s| s.id)
            .collect();
        let old_skill_ids = legacy_battle_lookup_ids(&battle_conn, &LEGACY_SKILL, query, lang);
        assert_eq!(
            new_skill_ids, old_skill_ids,
            "skills_by_name mismatch for query={query:?} lang={lang:?}"
        );
    }

    // 4. Compare map & item name lookups across ja / en / zh-Hans (including curly apostrophe `’`,
    //    mixed case, 1-2 char covering index, 3+ char FTS5, untranslated, whitespace).
    let world_cases: &[(&str, &str)] = &[
        // ja
        ("港", "ja"),
        ("剣", "ja"),
        ("塔", "ja"),
        ("洞窟", "ja"),
        ("包丁", "ja"),
        ("テスト洞窟", "ja"),
        ("賢者の塔", "ja"),
        ("職人の包丁", "ja"),
        ("未翻訳", "ja"),
        ("存在しない", "ja"),
        // en
        ("a", "en"),
        ("’", "en"),
        ("ha", "en"),
        ("HA", "en"),
        ("sw", "en"),
        ("SW", "en"),
        ("cavern", "en"),
        ("CAVERN", "en"),
        ("herb", "en"),
        ("HERB", "en"),
        ("Sage’s Tower", "en"),
        ("sage’s tower", "en"),
        ("SAGE’S TOWER", "en"),
        ("Chef’s Knife", "en"),
        ("chef’s knife", "en"),
        ("  Harbor  ", "en"),
        ("Nonexistent", "en"),
        // zh-Hans
        ("洞", "zh-Hans"),
        ("剑", "zh-Hans"),
        ("塔", "zh-Hans"),
        ("港镇", "zh-Hans"),
        ("大剑", "zh-Hans"),
        ("菜刀", "zh-Hans"),
        ("微光洞窟", "zh-Hans"),
        ("玄铁大剑", "zh-Hans"),
        ("贤者之塔", "zh-Hans"),
        ("主厨菜刀", "zh-Hans"),
        ("未翻訳", "zh-Hans"),
        ("   ", "zh-Hans"),
    ];

    for &(query, lang) in world_cases {
        let new_map_ids: Vec<i64> = world_db
            .db()
            .maps_by_name(query, lang)
            .expect("new maps_by_name")
            .into_iter()
            .map(|m| m.id)
            .collect();
        let old_map_ids = legacy_world_lookup_ids(&world_conn, "map", query, lang);
        assert_eq!(
            new_map_ids, old_map_ids,
            "maps_by_name mismatch for query={query:?} lang={lang:?}"
        );

        let new_item_ids: Vec<i64> = world_db
            .db()
            .items_by_name(query, lang)
            .expect("new items_by_name")
            .into_iter()
            .map(|it| it.id)
            .collect();
        let old_item_ids = legacy_world_lookup_ids(&world_conn, "item", query, lang);
        assert_eq!(
            new_item_ids, old_item_ids,
            "items_by_name mismatch for query={query:?} lang={lang:?}"
        );
    }

    // 5. Compare exact case-insensitive English lookup (`name_en = ?1 COLLATE NOCASE` vs legacy
    //    `world_name.en_lower = lower(?1)`) on every map and item in original, lower, and UPPER
    //    case, and confirm the COLLATE NOCASE index is used.
    for (kind, table) in [("map", "map"), ("item", "item")] {
        let names: Vec<String> = world_conn
            .prepare(&format!(
                "SELECT DISTINCT name_en FROM {table} WHERE name_en IS NOT NULL ORDER BY name_en"
            ))
            .expect("prepare distinct names")
            .query_map([], |r| r.get::<_, String>(0))
            .expect("query names")
            .map(|r| r.expect("name"))
            .collect();
        assert!(!names.is_empty());

        let new_sql =
            format!("SELECT id FROM {table} WHERE name_en = ?1 COLLATE NOCASE ORDER BY id");
        assert_uses_index(&world_conn, &new_sql, [&names[0]], &[table]);

        let old_sql = "SELECT entity_id FROM world_name \
                       WHERE entity_kind = ?1 AND en_lower = ?2 ORDER BY entity_id";
        for original in &names {
            for probe in [
                original.clone(),
                original.to_lowercase(),
                original.to_uppercase(),
            ] {
                let new_ids: Vec<i64> = world_conn
                    .prepare(&new_sql)
                    .expect("prepare new nocase")
                    .query_map([&probe], |r| r.get::<_, i64>(0))
                    .expect("query new nocase")
                    .map(|r| r.expect("id"))
                    .collect();
                let old_ids: Vec<i64> = world_conn
                    .prepare(old_sql)
                    .expect("prepare old en_lower")
                    .query_map(params![kind, probe.to_lowercase()], |r| r.get::<_, i64>(0))
                    .expect("query old en_lower")
                    .map(|r| r.expect("id"))
                    .collect();
                assert_eq!(
                    new_ids, old_ids,
                    "COLLATE NOCASE vs en_lower mismatch on {table} for probe={probe:?}"
                );
            }
        }
    }

    // 6. Verify FTS5 integrity-check passes on all four object FTS5 tables (including unnamed map).
    for (conn, fts) in [
        (&battle_conn, "unit_fts"),
        (&battle_conn, "skill_fts"),
        (&world_conn, "map_fts"),
        (&world_conn, "item_fts"),
    ] {
        conn.execute(
            &format!("INSERT INTO {fts}({fts}) VALUES('integrity-check')"),
            [],
        )
        .unwrap_or_else(|err| panic!("{fts} integrity-check failed: {err}"));
    }
}
