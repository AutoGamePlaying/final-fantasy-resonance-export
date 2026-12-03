//! Integration and CLI tests for the `db_relation` registry and `ffr-db relations` command.
//!
//! Covers:
//! - Schema integrity via `PRAGMA table_info` and `PRAGMA foreign_key_list` on a built database.
//! - Exact `ref_count` and `hit_count` calculations on synthetic data with deliberate dangling
//!   references (including declared FKs, implicit joins, composite keys, and conditional joins).
//! - End-to-end CLI execution of `ffr-db relations <db> [--json]` and
//!   `ffr-db relations --compare <old> <new> [--json]`, including regression/removal failure exit
//!   codes and clear diagnostics for pre-v5 databases lacking `db_relation`.
//! - Cross-build reproducibility of `db_relation` and database hashes.

use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::Path;
use std::process::Command;

use ffr_db::relations::{DbRelationRow, RELATIONS, RelationKind};
use ffr_db::testing::{build_fixture_db, build_temp_db, fixture_area_dir};
use ffr_db::{BuildInputs, BuildOptions, GameDb, Stage, build, hash_database};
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

fn write_file(root: &Path, rel: &str, content: &str) {
    let path = root.join(rel);
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).expect("create fixture parent dir");
    }
    fs::write(&path, content).expect("write fixture file");
}

fn read_json(path: &Path) -> Value {
    serde_json::from_str(&fs::read_to_string(path).expect("read json")).expect("parse json")
}

fn write_json(path: &Path, value: &Value) {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).expect("create parent dir");
    }
    fs::write(
        path,
        serde_json::to_string_pretty(value).expect("serialize json"),
    )
    .expect("write json");
}

fn find_relation<'a>(
    rows: &'a [DbRelationRow],
    from_table: &str,
    from_columns: &str,
    to_table: &str,
    to_columns: &str,
    condition: Option<&str>,
) -> &'a DbRelationRow {
    rows.iter()
        .find(|r| {
            r.from_table == from_table
                && r.from_columns == from_columns
                && r.to_table == to_table
                && r.to_columns == to_columns
                && r.condition.as_deref() == condition
        })
        .unwrap_or_else(|| {
            panic!(
                "missing relation {from_table}.{from_columns} -> {to_table}.{to_columns} [{condition:?}]"
            )
        })
}

/// Build a self-contained synthetic dataset (cloned from `links` + `world` treasure boxes +
/// synthetic battle events, chat events, and a level with both valid and deliberately dangling
/// treasure boxes and event/chat triggers).
fn create_synthetic_relations_fixture(root: &Path) -> BuildInputs {
    copy_dir_recursive(&fixture_area_dir("links"), root);

    let export = root.join("export");
    let full = root.join("export-full");
    let maps = root.join("maps");
    let dt = export.join("FFRS/Content/Datatable");

    // 1. Augment `CDT_MapData_Prod.json` with map 3002 (`sameMapId = 3099`), and copy
    //    `CDT_MapGimmickTreasureBox.json` from `world` fixture with known chests:
    //    (3001, 10), (3001, 11), and shared-map (3099, 0).
    let map_path = dt.join("Map/CDT_MapData_Prod.json");
    let mut map_doc = read_json(&map_path);
    let base_map = map_doc[0]["Rows"]["MockShrine"].clone();
    let map_rows = map_doc[0]["Rows"].as_object_mut().expect("map Rows");
    let mut map_3002 = base_map;
    map_3002["ID"] = json!(3002);
    map_3002["sameMapId"] = json!(3099);
    map_3002["Level"]["AssetPathName"] =
        json!("/Game/Map/Mock/MockSharedTown_PL.MockSharedTown_PL");
    map_rows.insert("MockSharedTown".to_owned(), map_3002);
    write_json(&map_path, &map_doc);

    let tb_src = fixture_area_dir("world").join(
        "export/FFRS/Content/Datatable/Map/Gimmick/TreasureBox/CDT_MapGimmickTreasureBox.json",
    );
    let tb_dst = dt.join("Map/Gimmick/TreasureBox/CDT_MapGimmickTreasureBox.json");
    let mut tb_doc = read_json(&tb_src);
    let tb_rows = tb_doc[0]["Rows"].as_object_mut().expect("tb Rows");
    tb_rows.insert(
        "Mock_Chest_10".to_owned(),
        json!({
            "mapId": 3001,
            "ID": 10,
            "ItemId": 1,
            "ItemNum": 2,
            "Money": 0,
            "IsTrap": false,
            "battleGroupId": -1,
            "battleFinishEventId": "None"
        }),
    );
    tb_rows.insert(
        "Mock_Chest_11".to_owned(),
        json!({
            "mapId": 3001,
            "ID": 11,
            "ItemId": 1002,
            "ItemNum": 1,
            "Money": 0,
            "IsTrap": false,
            "battleGroupId": -1,
            "battleFinishEventId": "None"
        }),
    );
    tb_rows.insert(
        "Mock_Chest_SameMap_3099_0".to_owned(),
        json!({
            "mapId": 3099,
            "ID": 0,
            "ItemId": 1,
            "ItemNum": 3,
            "Money": 0,
            "IsTrap": false,
            "battleGroupId": -1,
            "battleFinishEventId": "None"
        }),
    );
    write_json(&tb_dst, &tb_doc);

    // 2. Augment `DT_BattleGroup.json`:
    //    - existing 9001 has battleEventId = -1 (-> NULL)
    //    - 9002 has battleEventId = 2 (hits battle_event.id = 2)
    //    - 9003 has battleEventId = 999 (dangling)
    //    - 9004 has battleEventId = 0 (-> NULL)
    let bg_path = dt.join("Encount/DT_BattleGroup.json");
    let mut bg_doc = read_json(&bg_path);
    let base_bg = bg_doc[0]["Rows"]["MockGroup"].clone();
    let bg_rows = bg_doc[0]["Rows"].as_object_mut().expect("bg Rows");
    for (name, id, ev_id) in [
        ("MockBgHit", 9002, 2),
        ("MockBgDangling", 9003, 999),
        ("MockBgZero", 9004, 0),
    ] {
        let mut row = base_bg.clone();
        row["ID"] = json!(id);
        row["battleEventId"] = json!(ev_id);
        bg_rows.insert(name.to_owned(), row);
    }
    write_json(&bg_path, &bg_doc);

    // 3. Battle event bundle: EventId = 2 plays 1 hitting talk_event (`EV_STORY_01`) and
    //    1 dangling talk_event (`EV_MISSING_BTL`).
    write_file(
        &export,
        "FFRS/Content/Datatable/Event/BattleEvent/DT_BtlEventDataBundle.json",
        r#"[{
  "Type": "DataTable",
  "Name": "DT_BtlEventDataBundle",
  "Package": "/Game/Datatable/Event/BattleEvent/DT_BtlEventDataBundle",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'BTL_EVENT_DATA_BUNDLE'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "Row_2": {
      "EventId": 2,
      "eventDataList": [
        {
          "eventCondition": "eBtlEventCondition::BattleBegin",
          "ParameterList": [],
          "playSetting": {
            "Condition": "None",
            "EventList": [
              {
                "EventId": "EV_STORY_01",
                "Weight": 1,
                "MoveInfo": { "MoveType": "eMapMoveType::Walk", "MoveTargetPoint": null }
              },
              {
                "EventId": "EV_MISSING_BTL",
                "Weight": 1,
                "MoveInfo": { "MoveType": "eMapMoveType::Walk", "MoveTargetPoint": null }
              }
            ]
          }
        }
      ]
    }
  }
}]"#,
    );

    // 4. Composite chat event `ATC01` referencing `DT_MockChat_ATC01` (valid) and
    //    `ATC02` referencing a missing chat table (dangling `chat_event.talk_table_path`).
    write_file(
        &export,
        "FFRS/Content/Datatable/Chat/Event/DT_ChatEventData.json",
        r#"[{
  "Type": "DataTable",
  "Name": "DT_ChatEventData",
  "Package": "/Game/Datatable/Chat/Event/DT_ChatEventData",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'ChatEventData'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "ATC01": {
      "Title": { "CultureInvariantString": "Mock Chat 1" },
      "TalkDataTable": {
        "AssetPathName": "/Game/Datatable/Chat/Text/DT_MockChat_ATC01.DT_MockChat_ATC01",
        "SubPathString": ""
      },
      "CueSheetName": "",
      "IsRegisterList": true,
      "IsHeaderVisible": true,
      "IsHeaderKeyGuideHide": false,
      "IsHeaderAnimSkip": false,
      "IsTypewriterEffectSkip": false,
      "IsMysidiaLadar": false,
      "RequiredUnitList": [],
      "OnFlagList": []
    },
    "ATC02": {
      "Title": { "CultureInvariantString": "Mock Chat Dangling Table" },
      "TalkDataTable": {
        "AssetPathName": "/Game/Datatable/Chat/Text/DT_MockChat_Missing.DT_MockChat_Missing",
        "SubPathString": ""
      },
      "CueSheetName": "",
      "IsRegisterList": false,
      "IsHeaderVisible": false,
      "IsHeaderKeyGuideHide": false,
      "IsHeaderAnimSkip": false,
      "IsTypewriterEffectSkip": false,
      "IsMysidiaLadar": false,
      "RequiredUnitList": [],
      "OnFlagList": []
    }
  }
}]"#,
    );
    write_file(
        &export,
        "FFRS/Content/Datatable/Chat/Event/CDT_ChatEventData.json",
        r#"[{
  "Type": "CompositeDataTable",
  "Name": "CDT_ChatEventData",
  "Package": "/Game/Datatable/Chat/Event/CDT_ChatEventData",
  "Properties": {
    "ParentTables": [
      {
        "ObjectName": "DataTable'DT_ChatEventData'",
        "ObjectPath": "/Game/Datatable/Chat/Event/DT_ChatEventData.0"
      }
    ],
    "RowStruct": { "ObjectName": "Class'ChatEventData'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "ATC01": {
      "Title": { "CultureInvariantString": "Mock Chat 1" },
      "TalkDataTable": {
        "AssetPathName": "/Game/Datatable/Chat/Text/DT_MockChat_ATC01.DT_MockChat_ATC01",
        "SubPathString": ""
      },
      "CueSheetName": "",
      "IsRegisterList": true,
      "IsHeaderVisible": true,
      "IsHeaderKeyGuideHide": false,
      "IsHeaderAnimSkip": false,
      "IsTypewriterEffectSkip": false,
      "IsMysidiaLadar": false,
      "RequiredUnitList": [],
      "OnFlagList": []
    },
    "ATC02": {
      "Title": { "CultureInvariantString": "Mock Chat Dangling Table" },
      "TalkDataTable": {
        "AssetPathName": "/Game/Datatable/Chat/Text/DT_MockChat_Missing.DT_MockChat_Missing",
        "SubPathString": ""
      },
      "CueSheetName": "",
      "IsRegisterList": false,
      "IsHeaderVisible": false,
      "IsHeaderKeyGuideHide": false,
      "IsHeaderAnimSkip": false,
      "IsTypewriterEffectSkip": false,
      "IsMysidiaLadar": false,
      "RequiredUnitList": [],
      "OnFlagList": []
    }
  }
}]"#,
    );
    write_file(
        &export,
        "FFRS/Content/Datatable/Chat/Text/DT_MockChat_ATC01.json",
        r#"[{
  "Type": "DataTable",
  "Name": "DT_MockChat_ATC01",
  "Package": "/Game/Datatable/Chat/Text/DT_MockChat_ATC01",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'ChatRowData'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "Line_01": {
      "UnitId": 462,
      "ContentText": { "CultureInvariantString": "Hello chat!" },
      "Voice": "",
      "IsVoiceValid": false
    }
  }
}]"#,
    );

    // 5. Add a dedicated synthetic level with:
    //    - 6 treasure boxes covering direct (2), same_map (1), actor_only (1), missing (1), opened NULL (1)
    //    - 2 chat triggers (`ATC01` hits chat_event, `ATC99` misses chat_event)
    //    - 1 dangling talk trigger (`EV_MISSING_TRIG`)
    write_json(
        &maps.join("RelSynthetic_GD.json"),
        &json!({
            "schemaVersion": 1,
            "level": {
                "name": "RelSynthetic_GD",
                "outputFile": "RelSynthetic_GD.json",
                "path": "FFRS/Content/Map/RelSynthetic_GD.umap",
                "packagePath": "/Game/Map/RelSynthetic_GD",
                "sublevelType": "GD",
                "persistentLevel": "RelSynthetic_PL",
                "persistentLevels": ["RelSynthetic_PL"],
                "mapId": 3002,
                "mapIds": [3002],
                "mapRowKey": "RelSynthetic",
                "mapType": "eMapType::Dungeon",
                "streamingLevels": [],
                "actorCount": 0,
                "gameActorCount": 0,
                "engineActorCount": 0
            },
            "actors": [],
            "summary": {
                "mapUnits": [],
                "treasureBoxes": [
                    {
                        "actorName": "BP_RelChest_Hit1",
                        "label": null,
                        "class": "/Game/BP/BP_TreasureBox.BP_TreasureBox_C",
                        "uniqueId": 101,
                        "chestId": 10,
                        "mapId": 3001,
                        "itemId": 1,
                        "itemNum": 2,
                        "money": null,
                        "isTrap": false,
                        "battleGroupId": null,
                        "battleFinishEventId": null,
                        "visibleCondition": null,
                        "location": { "x": 10.0, "y": 20.0, "z": 0.0 }
                    },
                    {
                        "actorName": "BP_RelChest_Hit2",
                        "label": null,
                        "class": "/Game/BP/BP_TreasureBox.BP_TreasureBox_C",
                        "uniqueId": 102,
                        "chestId": 11,
                        "mapId": 3001,
                        "itemId": 1002,
                        "itemNum": 1,
                        "money": null,
                        "isTrap": false,
                        "battleGroupId": null,
                        "battleFinishEventId": null,
                        "visibleCondition": null,
                        "location": { "x": 30.0, "y": 40.0, "z": 0.0 }
                    },
                    {
                        "actorName": "BP_RelChest_SameMap",
                        "label": null,
                        "class": "/Game/BP/BP_TreasureBox.BP_TreasureBox_C",
                        "uniqueId": 105,
                        "chestId": 0,
                        "mapId": 3002,
                        "itemId": null,
                        "itemNum": null,
                        "money": null,
                        "isTrap": null,
                        "battleGroupId": null,
                        "battleFinishEventId": null,
                        "visibleCondition": null,
                        "location": { "x": 40.0, "y": 50.0, "z": 0.0 }
                    },
                    {
                        "actorName": "BP_RelChest_ActorOnly",
                        "label": null,
                        "class": "/Game/BP/BP_TreasureBox.BP_TreasureBox_C",
                        "uniqueId": 103,
                        "chestId": 99,
                        "mapId": 5030,
                        "itemId": 1,
                        "itemNum": 2,
                        "money": null,
                        "isTrap": false,
                        "battleGroupId": null,
                        "battleFinishEventId": null,
                        "visibleCondition": null,
                        "location": { "x": 50.0, "y": 60.0, "z": 0.0 }
                    },
                    {
                        "actorName": "BP_RelChest_Missing",
                        "label": null,
                        "class": "/Game/BP/BP_TreasureBox.BP_TreasureBox_C",
                        "uniqueId": 106,
                        "chestId": 98,
                        "mapId": 5030,
                        "itemId": null,
                        "itemNum": null,
                        "money": null,
                        "isTrap": null,
                        "battleGroupId": null,
                        "battleFinishEventId": null,
                        "visibleCondition": null,
                        "location": { "x": 60.0, "y": 70.0, "z": 0.0 }
                    },
                    {
                        "actorName": "BP_RelChest_OpenedNull",
                        "label": null,
                        "class": "/Game/BP/BP_TreasureBox.BP_TreasureBox_C",
                        "uniqueId": 104,
                        "chestId": null,
                        "mapId": 3001,
                        "itemId": null,
                        "itemNum": null,
                        "money": null,
                        "isTrap": null,
                        "battleGroupId": null,
                        "battleFinishEventId": null,
                        "visibleCondition": null,
                        "location": { "x": 70.0, "y": 80.0, "z": 0.0 }
                    }
                ],
                "eventTriggers": [
                    {
                        "actorName": "BP_RelTrig_ChatHit",
                        "label": null,
                        "class": "/Game/BP/BP_ChatTrigger.BP_ChatTrigger_C",
                        "uniqueId": 201,
                        "interactType": null,
                        "visibleCondition": null,
                        "flagCondition": null,
                        "interactEventId": "ATC01",
                        "events": [],
                        "location": { "x": 100.0, "y": 0.0, "z": 0.0 }
                    },
                    {
                        "actorName": "BP_RelTrig_ChatMiss",
                        "label": null,
                        "class": "/Game/BP/BP_ChatTrigger.BP_ChatTrigger_C",
                        "uniqueId": 202,
                        "interactType": null,
                        "visibleCondition": null,
                        "flagCondition": null,
                        "interactEventId": "ATC99",
                        "events": [],
                        "location": { "x": 110.0, "y": 0.0, "z": 0.0 }
                    },
                    {
                        "actorName": "BP_RelTrig_TalkMiss",
                        "label": null,
                        "class": "/Game/BP/BP_EventTrigger.BP_EventTrigger_C",
                        "uniqueId": 203,
                        "interactType": null,
                        "visibleCondition": null,
                        "flagCondition": null,
                        "interactEventId": "EV_MISSING_TRIG",
                        "events": [],
                        "location": { "x": 120.0, "y": 0.0, "z": 0.0 }
                    }
                ],
                "transitions": [],
                "transitionPoints": [],
                "savePoints": [],
                "shops": [],
                "inns": [],
                "gimmicks": [],
                "encounterZones": []
            }
        }),
    );

    BuildInputs {
        export: Some(export),
        full: Some(full),
        inventory: None,
        maps: Some(maps),
        jmaps: Vec::new(),
        snapshots: None,
    }
}

#[test]
fn db_relation_matches_pragma_table_info_and_foreign_keys() {
    let test_db = build_fixture_db("links").expect("build links fixture db");
    let db = test_db.db();
    let conn = Connection::open(test_db.path()).expect("open sqlite for pragma checks");

    let rows = db.relations().expect("read db_relation");
    assert_eq!(rows.len(), RELATIONS.len());

    // Build table -> columns lookup directly from PRAGMA table_info on the built SQLite DB.
    let mut tbl_stmt = conn
        .prepare(
            "SELECT name FROM sqlite_master \
             WHERE type = 'table' AND name NOT LIKE 'sqlite_%' \
             ORDER BY name",
        )
        .expect("prepare sqlite_master");
    let tables: Vec<String> = tbl_stmt
        .query_map([], |row| row.get(0))
        .expect("query tables")
        .collect::<std::result::Result<Vec<_>, _>>()
        .expect("collect tables");

    let mut cols_by_table: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
    let mut actual_fks: BTreeSet<(String, String, String, String)> = BTreeSet::new();

    for table in &tables {
        let pragma_cols = format!("PRAGMA table_info(\"{table}\")");
        let mut cstmt = conn.prepare(&pragma_cols).expect("prepare pragma");
        let cols: BTreeSet<String> = cstmt
            .query_map([], |row| row.get::<_, String>(1))
            .expect("query pragma")
            .collect::<std::result::Result<BTreeSet<_>, _>>()
            .expect("collect cols");
        cols_by_table.insert(table.clone(), cols);

        let pragma_fk = format!("PRAGMA foreign_key_list(\"{table}\")");
        let mut fstmt = conn.prepare(&pragma_fk).expect("prepare fk pragma");
        type FkGroupMap = BTreeMap<i64, (String, Vec<(i64, String, String)>)>;
        let mut grouped: FkGroupMap = BTreeMap::new();
        let fk_iter = fstmt
            .query_map([], |row| {
                Ok((
                    row.get::<_, i64>(0)?,
                    row.get::<_, i64>(1)?,
                    row.get::<_, String>(2)?,
                    row.get::<_, String>(3)?,
                    row.get::<_, String>(4)?,
                ))
            })
            .expect("query fk pragma");
        for item in fk_iter {
            let (id, seq, to_table, from_col, to_col) = item.expect("fk row");
            let entry = grouped.entry(id).or_insert_with(|| (to_table, Vec::new()));
            entry.1.push((seq, from_col, to_col));
        }
        for (_id, (to_table, mut pairs)) in grouped {
            pairs.sort_by_key(|(seq, _, _)| *seq);
            let from_cols = pairs
                .iter()
                .map(|(_, f, _)| f.as_str())
                .collect::<Vec<_>>()
                .join(",");
            let to_cols = pairs
                .iter()
                .map(|(_, _, t)| t.as_str())
                .collect::<Vec<_>>()
                .join(",");
            actual_fks.insert((table.clone(), from_cols, to_table, to_cols));
        }
    }

    let mut declared_in_registry: BTreeSet<(String, String, String, String)> = BTreeSet::new();
    for (idx, row) in rows.iter().enumerate() {
        assert_eq!(row.id, (idx + 1) as i64);
        assert!(
            row.hit_count <= row.ref_count,
            "hit_count > ref_count in {row:?}"
        );

        let from_cols_set = cols_by_table
            .get(&row.from_table)
            .unwrap_or_else(|| panic!("unknown from_table {}", row.from_table));
        for col in row.from_columns.split(',').map(str::trim) {
            assert!(
                from_cols_set.contains(col),
                "missing column {}.{}",
                row.from_table,
                col
            );
        }

        let to_cols_set = cols_by_table
            .get(&row.to_table)
            .unwrap_or_else(|| panic!("unknown to_table {}", row.to_table));
        for col in row.to_columns.split(',').map(str::trim) {
            assert!(
                to_cols_set.contains(col),
                "missing column {}.{}",
                row.to_table,
                col
            );
        }

        if row.kind == RelationKind::DeclaredFk {
            declared_in_registry.insert((
                row.from_table.clone(),
                row.from_columns.clone(),
                row.to_table.clone(),
                row.to_columns.clone(),
            ));
        }
    }

    assert_eq!(
        declared_in_registry, actual_fks,
        "declared_fk rows in db_relation must exactly match schema FOREIGN KEYs"
    );

    // Spot-check a known dangling reference in the shared `links` fixture (`EV_MISSING_NEXT`).
    let talk_next = find_relation(
        &rows,
        "talk_event_next",
        "next_event",
        "talk_event",
        "id",
        None,
    );
    assert_eq!(talk_next.ref_count, 3);
    assert_eq!(talk_next.hit_count, 2);
}

#[test]
fn synthetic_fixture_counts_hits_and_deliberate_dangling_refs() {
    let dir = tempfile::tempdir().expect("create synthetic fixture dir");
    let inputs = create_synthetic_relations_fixture(dir.path());
    let test_db = build_temp_db(
        "relations-synthetic",
        inputs,
        Some(vec![
            Stage::Text,
            Stage::Datatable,
            Stage::Battle,
            Stage::World,
            Stage::Levels,
            Stage::Links,
            Stage::Events,
        ]),
    )
    .expect("build synthetic db");

    let rows = test_db.db().relations().expect("read db_relation");

    // 1. Declared FK: dt_row.table_id -> dt_table.id (100% hit).
    let dt_fk = find_relation(&rows, "dt_row", "table_id", "dt_table", "id", None);
    assert_eq!(dt_fk.kind, RelationKind::DeclaredFk);
    assert!(dt_fk.ref_count > 0);
    assert_eq!(dt_fk.hit_count, dt_fk.ref_count);

    // 2. Treasure box composite key: 3 matched (`direct` 2 + `same_map` 1 -> 3/3);
    //    `actor_only`, `missing`, and pre-opened NULL chests are excluded from ref_count.
    let tb_rel = find_relation(
        &rows,
        "level_object",
        "treasure_data_map_id,treasure_id",
        "treasure_box",
        "map_id,id",
        Some("kind = 'treasure_box' AND treasure_match IN ('direct', 'same_map')"),
    );
    assert_eq!(tb_rel.kind, RelationKind::Implicit);
    assert_eq!(tb_rel.ref_count, 3);
    assert_eq!(tb_rel.hit_count, 3);

    // 2b. Actor-carried item ID: 3 non-NULL (`itemId = 1`, `1002`, `1`), 2 hit (1002 missing).
    let actor_item_rel = find_relation(
        &rows,
        "level_object",
        "actor_item_id",
        "item",
        "id",
        Some("kind = 'treasure_box'"),
    );
    assert_eq!(actor_item_rel.kind, RelationKind::Implicit);
    assert_eq!(actor_item_rel.ref_count, 3);
    assert_eq!(actor_item_rel.hit_count, 2);

    // 3. battle_group.battle_event_id -> battle_event.id:
    //    9002 (2) hits, 9003 (999) misses, 9001 (-1) and 9004 (0) normalized to NULL.
    let bg_ev = find_relation(
        &rows,
        "battle_group",
        "battle_event_id",
        "battle_event",
        "id",
        None,
    );
    assert_eq!(bg_ev.ref_count, 2);
    assert_eq!(bg_ev.hit_count, 1);

    // 4. battle_event_play.talk_event_id -> talk_event.id: EV_STORY_01 hits, EV_MISSING_BTL misses.
    let play_talk = find_relation(
        &rows,
        "battle_event_play",
        "talk_event_id",
        "talk_event",
        "id",
        None,
    );
    assert_eq!(play_talk.ref_count, 2);
    assert_eq!(play_talk.hit_count, 1);

    // 5. chat_event.talk_table_path -> chat_line.table_path: ATC01 hits, ATC02 misses.
    let chat_tbl = find_relation(
        &rows,
        "chat_event",
        "talk_table_path",
        "chat_line",
        "table_path",
        None,
    );
    assert_eq!(chat_tbl.ref_count, 2);
    assert_eq!(chat_tbl.hit_count, 1);

    // 6. Conditional multi-target split on level_object.ref_id (event_trigger) & level_object_talk:
    //    `ATC01` hits `chat_event`, `ATC99` misses `chat_event`;
    //    `EV_MISSING_TRIG` misses `talk_event` (alongside the existing `links` fixture triggers).
    let trig_chat = find_relation(
        &rows,
        "level_object",
        "ref_id",
        "chat_event",
        "id",
        Some("kind = 'event_trigger' AND ref_id LIKE 'ATC%'"),
    );
    assert_eq!(trig_chat.ref_count, 2);
    assert_eq!(trig_chat.hit_count, 1);

    let lot_chat = find_relation(
        &rows,
        "level_object_talk",
        "talk_event_id",
        "chat_event",
        "id",
        Some("talk_event_id LIKE 'ATC%'"),
    );
    assert_eq!(lot_chat.ref_count, 2);
    assert_eq!(lot_chat.hit_count, 1);

    let trig_talk = find_relation(
        &rows,
        "level_object",
        "ref_id",
        "talk_event",
        "id",
        Some("kind = 'event_trigger' AND ref_id NOT LIKE 'ATC%'"),
    );
    assert!(
        trig_talk.ref_count > trig_talk.hit_count,
        "expected deliberate dangling EV_MISSING_TRIG in trig_talk: {trig_talk:?}"
    );

    // 7. talk_event_next.next_event -> talk_event.id: 2 hits + 1 dangling (`EV_MISSING_NEXT`).
    let next_ev = find_relation(
        &rows,
        "talk_event_next",
        "next_event",
        "talk_event",
        "id",
        None,
    );
    assert_eq!(next_ev.ref_count, 3);
    assert_eq!(next_ev.hit_count, 2);
}

#[test]
fn cli_relations_list_json_compare_and_v4_error() {
    let bin = env!("CARGO_BIN_EXE_ffr-db");
    let work = tempfile::tempdir().expect("create temp dir");
    let inputs = create_synthetic_relations_fixture(&work.path().join("in"));

    let db_base = work.path().join("base.sqlite");
    build(&BuildOptions {
        inputs,
        output: db_base.clone(),
        stages: None,
        game_build_id: None,
        threads: None,
    })
    .expect("build base db");

    // 1. Plain table output: `ffr-db relations <db>`.
    let list_out = Command::new(bin)
        .args(["relations"])
        .arg(&db_base)
        .output()
        .expect("run ffr-db relations");
    assert!(
        list_out.status.success(),
        "relations list failed: {}",
        String::from_utf8_lossy(&list_out.stderr)
    );
    let stdout = String::from_utf8_lossy(&list_out.stdout);
    assert!(stdout.contains("Relations:"));
    assert!(stdout.contains("declared_fk"));
    assert!(stdout.contains("implicit"));
    assert!(
        stdout.contains(
            "level_object.(treasure_data_map_id,treasure_id) -> treasure_box.(map_id,id)"
        )
    );
    assert!(stdout.contains("level_object.actor_item_id -> item.id"));

    // 2. JSON output: `ffr-db relations <db> --json`.
    let json_out = Command::new(bin)
        .args(["relations", "--json"])
        .arg(&db_base)
        .output()
        .expect("run ffr-db relations --json");
    assert!(json_out.status.success());
    let json_val: Value = serde_json::from_slice(&json_out.stdout).expect("parse relations JSON");
    assert_eq!(
        json_val["total"].as_u64(),
        Some(u64::try_from(RELATIONS.len()).unwrap())
    );
    let arr = json_val["relations"]
        .as_array()
        .expect("relations JSON array");
    let tb_json = arr
        .iter()
        .find(|r| r["from_table"] == "level_object" && r["to_table"] == "treasure_box")
        .expect("treasure_box row in JSON");
    assert_eq!(tb_json["ref_count"], 3);
    assert_eq!(tb_json["hit_count"], 3);
    let rate = tb_json["hit_rate"].as_f64().expect("hit_rate float");
    assert!((rate - 1.0).abs() < 1e-9);

    let actor_item_json = arr
        .iter()
        .find(|r| r["from_table"] == "level_object" && r["from_columns"] == "actor_item_id")
        .expect("actor_item_id row in JSON");
    assert_eq!(actor_item_json["ref_count"], 3);
    assert_eq!(actor_item_json["hit_count"], 2);

    // 3. Identical comparison exits 0.
    let eq_out = Command::new(bin)
        .args(["relations", "--compare"])
        .arg(&db_base)
        .arg(&db_base)
        .output()
        .expect("run compare equal");
    assert!(eq_out.status.success());
    let eq_stdout = String::from_utf8_lossy(&eq_out.stdout);
    assert!(eq_stdout.contains("OK: no removed relations or hit-rate regressions."));

    // 4. Improved + added comparison exits 0.
    let db_improved = work.path().join("improved.sqlite");
    fs::copy(&db_base, &db_improved).expect("copy db for improved");
    {
        let conn = Connection::open(&db_improved).expect("open improved db");
        conn.execute(
            "UPDATE db_relation SET hit_count = 3 \
             WHERE from_table = 'level_object' AND from_columns = 'actor_item_id'",
            [],
        )
        .expect("bump hit_count");
        conn.execute(
            "INSERT INTO db_relation \
             (id, from_table, from_columns, to_table, to_columns, kind, condition, ref_count, hit_count, note) \
             VALUES (9999, 'map', 'id', 'map', 'id', 'implicit', NULL, 2, 2, '测试新增关联')",
            [],
        )
        .expect("insert added relation");
    }
    let imp_out = Command::new(bin)
        .args(["relations", "--compare"])
        .arg(&db_base)
        .arg(&db_improved)
        .output()
        .expect("run compare improved");
    assert!(
        imp_out.status.success(),
        "improved comparison should exit 0: {}",
        String::from_utf8_lossy(&imp_out.stdout)
    );
    let imp_stdout = String::from_utf8_lossy(&imp_out.stdout);
    assert!(imp_stdout.contains("Improved relations (1):"));
    assert!(imp_stdout.contains("Added relations (1):"));
    assert!(imp_stdout.contains("OK: no removed relations or hit-rate regressions."));

    // 5. Regressed hit-rate exits non-zero and prints the regressed relation.
    let db_regressed = work.path().join("regressed.sqlite");
    fs::copy(&db_base, &db_regressed).expect("copy db for regressed");
    {
        let conn = Connection::open(&db_regressed).expect("open regressed db");
        conn.execute(
            "UPDATE db_relation SET hit_count = 1 \
             WHERE from_table = 'level_object' AND to_table = 'treasure_box'",
            [],
        )
        .expect("drop hit_count");
    }
    let reg_out = Command::new(bin)
        .args(["relations", "--compare"])
        .arg(&db_base)
        .arg(&db_regressed)
        .output()
        .expect("run compare regressed");
    assert!(
        !reg_out.status.success(),
        "regressed comparison must fail with non-zero exit code"
    );
    let reg_stdout = String::from_utf8_lossy(&reg_out.stdout);
    assert!(reg_stdout.contains("Regressed relations (1):"));
    assert!(
        reg_stdout.contains(
            "level_object.(treasure_data_map_id,treasure_id) -> treasure_box.(map_id,id)"
        )
    );
    assert!(
        reg_stdout.contains("FAIL: detected 1 hit-rate regression(s) and 0 removed relation(s).")
    );

    // Verify JSON mode for `--compare` on failure as well.
    let reg_json_out = Command::new(bin)
        .args(["relations", "--json", "--compare"])
        .arg(&db_base)
        .arg(&db_regressed)
        .output()
        .expect("run compare regressed --json");
    assert!(!reg_json_out.status.success());
    let reg_json: Value = serde_json::from_slice(&reg_json_out.stdout).expect("parse compare JSON");
    assert_eq!(reg_json["ok"], false);
    assert_eq!(reg_json["regressed"].as_array().unwrap().len(), 1);

    // 6. Removed relation exits non-zero and prints the removed relation.
    let db_removed = work.path().join("removed.sqlite");
    fs::copy(&db_base, &db_removed).expect("copy db for removed");
    {
        let conn = Connection::open(&db_removed).expect("open removed db");
        conn.execute(
            "DELETE FROM db_relation \
             WHERE from_table = 'battle_group' AND from_columns = 'battle_event_id'",
            [],
        )
        .expect("delete relation row");
    }
    let rem_out = Command::new(bin)
        .args(["relations", "--compare"])
        .arg(&db_base)
        .arg(&db_removed)
        .output()
        .expect("run compare removed");
    assert!(
        !rem_out.status.success(),
        "removed relation comparison must fail with non-zero exit code"
    );
    let rem_stdout = String::from_utf8_lossy(&rem_out.stdout);
    assert!(rem_stdout.contains("Removed relations (1):"));
    assert!(rem_stdout.contains("battle_group.battle_event_id -> battle_event.id"));
    assert!(
        rem_stdout.contains("FAIL: detected 0 hit-rate regression(s) and 1 removed relation(s).")
    );

    // 7. Old v4 DB without `db_relation` produces clear English error and exits non-zero.
    let db_v4 = work.path().join("legacy_v4.sqlite");
    {
        let conn = Connection::open(&db_v4).expect("create fake v4 db");
        conn.execute_batch(
            "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);\n\
             PRAGMA user_version = 4;",
        )
        .expect("init fake v4 schema");
        conn.execute(
            "INSERT INTO meta (key, value) VALUES (?1, ?2)",
            params!["schema_version", "4"],
        )
        .expect("insert v4 schema_version");
    }
    let v4_list = Command::new(bin)
        .args(["relations"])
        .arg(&db_v4)
        .output()
        .expect("run relations on v4 db");
    assert!(!v4_list.status.success());
    let v4_list_err = String::from_utf8_lossy(&v4_list.stderr);
    assert!(v4_list_err.contains("db_relation"));
    assert!(v4_list_err.contains("schema v4"));

    let v4_cmp = Command::new(bin)
        .args(["relations", "--compare"])
        .arg(&db_v4)
        .arg(&db_base)
        .output()
        .expect("run compare with v4 old db");
    assert!(!v4_cmp.status.success());
    let v4_cmp_err = String::from_utf8_lossy(&v4_cmp.stderr);
    assert!(v4_cmp_err.contains("old database"));
    assert!(v4_cmp_err.contains("db_relation"));
    assert!(v4_cmp_err.contains("schema v4"));
}

#[test]
fn db_relation_is_reproducible_across_builds() {
    let work = tempfile::tempdir().expect("create temp workspace");
    let inputs_a = create_synthetic_relations_fixture(&work.path().join("in_a"));
    let inputs_b = create_synthetic_relations_fixture(&work.path().join("in_b"));

    let db_a = work.path().join("out_a/game.sqlite");
    let db_b = work.path().join("out_b/game.sqlite");

    build(&BuildOptions {
        inputs: inputs_a,
        output: db_a.clone(),
        stages: None,
        game_build_id: None,
        threads: Some(1),
    })
    .expect("build db A");
    build(&BuildOptions {
        inputs: inputs_b,
        output: db_b.clone(),
        stages: None,
        game_build_id: None,
        threads: Some(4),
    })
    .expect("build db B");

    let hash_a = hash_database(&db_a).expect("hash A");
    let hash_b = hash_database(&db_b).expect("hash B");
    assert_eq!(hash_a.file_sha256, hash_b.file_sha256);
    assert_eq!(hash_a.content_sha256, hash_b.content_sha256);

    let rel_a = GameDb::open(&db_a)
        .expect("open A")
        .relations()
        .expect("relations A");
    let rel_b = GameDb::open(&db_b)
        .expect("open B")
        .relations()
        .expect("relations B");
    assert_eq!(rel_a, rel_b);
    assert_eq!(rel_a.len(), RELATIONS.len());
}
