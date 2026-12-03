//! Schema v5 integration tests covering key/path prefix completion, canonical casing + `*_raw`
//! preservation, exact `=` cross-table joins, sentinel `-1` -> `NULL` conversion, real `-1` PK
//! preservation, renamed columns/indexes, and schema version compatibility checks.

use std::fs;
use std::path::Path;

use ffr_db::testing::{build_temp_db, fixture_area_dir};
use ffr_db::{BuildInputs, DbError, GameDb, SCHEMA_VERSION, Stage};
use rusqlite::Connection;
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

fn write_json(path: &Path, value: &Value) {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).expect("create parent dir");
    }
    fs::write(
        path,
        serde_json::to_string_pretty(value).expect("serialize json"),
    )
    .expect("write json file");
}

fn read_json(path: &Path) -> Value {
    serde_json::from_str(&fs::read_to_string(path).expect("read json file")).expect("parse json")
}

#[test]
fn v5_path_prefix_canonicalization_raw_columns_and_exact_joins() {
    let dir = tempfile::tempdir().expect("create tempdir");
    let src_root = fixture_area_dir("links");
    let work_root = dir.path().join("links-v5");
    copy_dir_recursive(&src_root, &work_root);

    let export_dir = work_root.join("export");
    let full_dir = work_root.join("export-full");
    let maps_dir = work_root.join("maps");
    let inventory_dir = work_root.join("inventory");
    fs::create_dir_all(&inventory_dir).expect("create inventory dir");

    let dt_root = export_dir.join("FFRS/Content/Datatable");

    // 1. DataTable whose on-disk path (`Sound/Se`) differs in case from `asset.package_name`
    //    (`Sound/SE`), mirroring the real 8 `DT_EventSE_C01..C08` tables.
    write_json(
        &dt_root.join("Asset/Sound/Se/DT_MockSE.json"),
        &json!([{
            "Type": "DataTable",
            "Name": "DT_MockSE",
            "Package": "/Game/Datatable/Asset/Sound/Se/DT_MockSE",
            "Properties": {
                "RowStruct": { "ObjectName": "Class'MockSeRow'" }
            },
            "Rows": {
                "SE_01": { "ID": 1 }
            }
        }]),
    );

    // 2. Talk table whose on-disk folder (`Dialog`) differs in case from `asset.package_name` and
    //    `talk_event` (`DIalog`), with deliberately non-alphabetical keys (`Line_Z` before `Line_A`)
    //    to verify Linux builds still resolve the on-disk file case-insensitively and preserve `ord`.
    let dialog_raw = r#"[
  {
    "Type": "DataTable",
    "Name": "DT_MockDialog",
    "Package": "/Game/Datatable/Event/Text/DIalog/DT_MockDialog",
    "Properties": {
      "RowStruct": { "ObjectName": "Class'TalkEventRowData'" }
    },
    "Rows": {
      "Line_Z": {
        "TalkId": 0,
        "WindowType": "ETalkEventWindowType::Normal",
        "Speaker": "Hero",
        "Emotion": "ETalkSpeakerEmotion::Normal",
        "WindowPosition": "ETalkEventWindowPosition::Lower",
        "ContentText": { "CultureInvariantString": "First line in JSON order" },
        "Voice": "",
        "IsVoiceValid": false
      },
      "Line_A": {
        "TalkId": -1,
        "WindowType": "ETalkEventWindowType::Normal",
        "Speaker": "None",
        "Emotion": "ETalkSpeakerEmotion::Normal",
        "WindowPosition": "ETalkEventWindowPosition::Lower",
        "ContentText": { "CultureInvariantString": "Second line in JSON order" },
        "Voice": "",
        "IsVoiceValid": false
      }
    }
  }
]"#;
    let dialog_path = dt_root.join("Event/Text/Dialog/DT_MockDialog.json");
    fs::create_dir_all(dialog_path.parent().expect("dialog parent")).expect("mkdir Dialog");
    fs::write(&dialog_path, dialog_raw).expect("write DT_MockDialog.json");

    // 3. Regional encounter pool to test `/Game/Datatable/` prefix completion on `encounter` and
    //    `enemy_chapter`, plus case-mismatched `level_object(encounter_zone).ref_id`.
    write_json(
        &dt_root.join("Encount/01Mock/DT_01Mock_Encount.json"),
        &json!([{
            "Type": "DataTable",
            "Name": "DT_01Mock_Encount",
            "Package": "/Game/Datatable/Encount/01Mock/DT_01Mock_Encount",
            "Properties": {
                "RowStruct": { "ObjectName": "Class'ENCOUNT_GROUP_DATA'" }
            },
            "Rows": {
                "Pool_1": {
                    "battleGroupId": 9001,
                    "encountRatio": 100
                }
            }
        }]),
    );

    // 4. Add chapter main-event talk table so `enemy_chapter` populates DataTable provenance.
    write_json(
        &dt_root.join("Event/TalkEvent/MainEvent/DT_TalkEventData_Chapter01.json"),
        &json!([{
            "Type": "DataTable",
            "Name": "DT_TalkEventData_Chapter01",
            "Package": "/Game/Datatable/Event/TalkEvent/MainEvent/DT_TalkEventData_Chapter01",
            "Properties": {
                "RowStruct": { "ObjectName": "Class'TalkEventData'" }
            },
            "Rows": {
                "CH01_BOSS": {
                    "encountGroupId": 9001
                }
            }
        }]),
    );

    // 5. Add talk events with case-mismatched `sequence_path` (`mock` vs `Mock`), `DIalog` talk
    //    table reference, and missing targets (for `_raw = NULL` + `build_issue` verification).
    let talk_path = dt_root.join("Event/TalkEvent/CDT_TalkEventData_Prod.json");
    let mut talk_doc = read_json(&talk_path);
    let talk_rows = talk_doc[0]["Rows"]
        .as_object_mut()
        .expect("talk event Rows object");
    talk_rows.insert(
        "EV_CASE_TEST".to_owned(),
        json!({
            "Category": { "TagName": "Event.Category.Mock" },
            "Description": "",
            "EventType": "ETalkEventType::Sequence",
            "TalkEventDataTable": {
                "AssetPathName": "/Game/Datatable/Event/Text/DIalog/DT_MockDialog.DT_MockDialog",
                "SubPathString": ""
            },
            "EventSequence": {
                "AssetPathName": "/Game/Sequencer/Event/mock/SEQ_Mock_01.SEQ_Mock_01",
                "SubPathString": ""
            },
            "EventBlueprint": { "AssetPathName": "", "SubPathString": "" },
            "IsSkipConfirm": false,
            "encountGroupId": -1,
            "ArgList": [],
            "ContinuousEventList": [],
            "ChoicesBranchEventList": [],
            "CustomChoiceDialogDataList": []
        }),
    );
    talk_rows.insert(
        "EV_UNRESOLVED_REFS".to_owned(),
        json!({
            "Category": { "TagName": "Event.Category.Mock" },
            "Description": "",
            "EventType": "ETalkEventType::Sequence",
            "TalkEventDataTable": {
                "AssetPathName": "/Game/Datatable/Event/Text/Missing/DT_NoSuch.DT_NoSuch",
                "SubPathString": ""
            },
            "EventSequence": {
                "AssetPathName": "/Game/Sequencer/Event/Missing/SEQ_NoSuch.SEQ_NoSuch",
                "SubPathString": ""
            },
            "EventBlueprint": { "AssetPathName": "", "SubPathString": "" },
            "IsSkipConfirm": false,
            "encountGroupId": -1,
            "ArgList": [],
            "ContinuousEventList": [],
            "ChoicesBranchEventList": [],
            "CustomChoiceDialogDataList": []
        }),
    );
    write_json(&talk_path, &talk_doc);

    // 6. Change `DT_MapUnitAsset` unit 10 to reference lowercase `/Game/Chara/mock/pc0010.pc0010`
    //    while `registry.jsonl` has `/Game/Chara/Mock/pc0010`.
    let map_unit_path = dt_root.join("Asset/Map/DT_MapUnitAsset.json");
    let mut map_unit_doc = read_json(&map_unit_path);
    map_unit_doc[0]["Rows"]["テスト勇者"]["animationAssetList"][0]["Ss6Project"]["AssetPathName"] =
        json!("/Game/Chara/mock/pc0010.pc0010");
    write_json(&map_unit_path, &map_unit_doc);

    // 7. Add a case-mismatched `encounterZones` entry to `MockTown_EV.json` (`encount` vs `Encount`).
    let level_path = maps_dir.join("MockTown_EV.json");
    let mut level_doc = read_json(&level_path);
    level_doc["summary"]["encounterZones"] = json!([{
        "actorName": "BP_EncZone_Case",
        "label": "MockEncZone",
        "class": "/Script/mucha.CPP_MockUnit",
        "kind": "area",
        "id": 701,
        "encountDatatable": "/Game/Datatable/encount/01Mock/DT_01Mock_Encount",
        "terrainDatatables": [],
        "visibleCondition": null,
        "flagCondition": null,
        "location": { "x": 0.0, "y": 0.0, "z": 0.0 }
    }]);
    write_json(&level_path, &level_doc);

    // 8. Authoritative `registry.jsonl` with canonical UE package names.
    let reg_entries = [
        json!({
            "path": "FFRS/Content/Datatable/Asset/Sound/Se/DT_MockSE.uasset",
            "packageName": "/Game/Datatable/Asset/Sound/SE/DT_MockSE",
            "primaryClass": "DataTable",
            "assetClasses": ["DataTable"],
            "assetName": "DT_MockSE",
            "size": 100, "packageSize": 100, "bulkSize": 0,
            "matchedInVfs": true,
            "category": "datatable", "decision": "export", "tags": {}
        }),
        json!({
            "path": "FFRS/Content/Datatable/Event/Text/Dialog/DT_MockDialog.uasset",
            "packageName": "/Game/Datatable/Event/Text/DIalog/DT_MockDialog",
            "primaryClass": "DataTable",
            "assetClasses": ["DataTable"],
            "assetName": "DT_MockDialog",
            "size": 100, "packageSize": 100, "bulkSize": 0,
            "matchedInVfs": true,
            "category": "datatable", "decision": "export", "tags": {}
        }),
        json!({
            "path": "FFRS/Content/Datatable/Encount/01Mock/DT_01Mock_Encount.uasset",
            "packageName": "/Game/Datatable/Encount/01Mock/DT_01Mock_Encount",
            "primaryClass": "DataTable",
            "assetClasses": ["DataTable"],
            "assetName": "DT_01Mock_Encount",
            "size": 100, "packageSize": 100, "bulkSize": 0,
            "matchedInVfs": true,
            "category": "datatable", "decision": "export", "tags": {}
        }),
        json!({
            "path": "FFRS/Content/Sequencer/Event/Mock/SEQ_Mock_01.uasset",
            "packageName": "/Game/Sequencer/Event/Mock/SEQ_Mock_01",
            "primaryClass": "LevelSequence",
            "assetClasses": ["LevelSequence"],
            "assetName": "SEQ_Mock_01",
            "size": 100, "packageSize": 100, "bulkSize": 0,
            "matchedInVfs": true,
            "category": "sequence", "decision": "export", "tags": {}
        }),
        json!({
            "path": "FFRS/Content/Map/Mock/MockTown_EV.umap",
            "packageName": "/Game/Map/Mock/mocktown_ev",
            "primaryClass": "World",
            "assetClasses": ["World"],
            "assetName": "MockTown_EV",
            "size": 100, "packageSize": 100, "bulkSize": 0,
            "matchedInVfs": true,
            "category": "map", "decision": "export", "tags": {}
        }),
        json!({
            "path": "FFRS/Content/Chara/Mock/pc0010.uasset",
            "packageName": "/Game/Chara/Mock/pc0010",
            "primaryClass": "Ss6Project",
            "assetClasses": ["Ss6Project"],
            "assetName": "pc0010",
            "size": 100, "packageSize": 100, "bulkSize": 0,
            "matchedInVfs": true,
            "category": "other", "decision": "skip", "tags": {}
        }),
    ];
    let reg_jsonl: String = reg_entries
        .iter()
        .map(|v| serde_json::to_string(v).expect("encode registry line"))
        .collect::<Vec<_>>()
        .join("\n");
    fs::write(
        inventory_dir.join("registry.jsonl"),
        format!("{reg_jsonl}\n"),
    )
    .expect("write registry.jsonl");

    // ---- Build A: full build WITH `--inventory` ----
    let test_db = build_temp_db(
        "v5-with-inventory",
        BuildInputs {
            export: Some(export_dir.clone()),
            full: Some(full_dir.clone()),
            inventory: Some(inventory_dir),
            maps: Some(maps_dir.clone()),
            ..BuildInputs::default()
        },
        None,
    )
    .expect("build v5 db with inventory");
    let db = test_db.db();

    assert_eq!(test_db.report().schema_version, 5);
    assert_eq!(SCHEMA_VERSION, 5);

    db.with_conn(|conn| {
        // A1. `dt_table.path` has `/Game/Datatable/` prefix and canonical `asset.package_name` case.
        let se_join: i64 = conn
            .query_row(
                "SELECT COUNT(*) FROM dt_table dt \
                 JOIN asset a ON a.package_name = dt.path \
                 WHERE dt.path = '/Game/Datatable/Asset/Sound/SE/DT_MockSE'",
                [],
                |row| row.get(0),
            )
            .expect("query SE dt_table exact join");
        assert_eq!(se_join, 1, "Sound/Se must canonicalize to Sound/SE");

        let dialog_join: i64 = conn
            .query_row(
                "SELECT COUNT(*) FROM dt_table dt \
                 JOIN asset a ON a.package_name = dt.path \
                 WHERE dt.path = '/Game/Datatable/Event/Text/DIalog/DT_MockDialog'",
                [],
                |row| row.get(0),
            )
            .expect("query DIalog dt_table exact join");
        assert_eq!(dialog_join, 1, "Dialog must canonicalize to DIalog");

        // A2. `encounter.pool_path` & `enemy_chapter.source_ref` have `/Game/Datatable/` prefix
        //     and join `dt_table.path` via `=`.
        let enc_join: (String, Option<String>) = conn
            .query_row(
                "SELECT e.pool_path, e.pool_path_raw FROM encounter e \
                 JOIN dt_table dt ON dt.path = e.pool_path \
                 WHERE e.row_key = 'Pool_1'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .expect("query encounter exact join");
        assert_eq!(
            enc_join,
            (
                "/Game/Datatable/Encount/01Mock/DT_01Mock_Encount".to_owned(),
                None
            )
        );

        let ec_join: i64 = conn
            .query_row(
                "SELECT COUNT(*) FROM enemy_chapter ec \
                 JOIN dt_table dt ON dt.path = ec.source_ref \
                 WHERE ec.source = 'main-story-event' \
                   AND ec.source_ref = '/Game/Datatable/Event/TalkEvent/MainEvent/DT_TalkEventData_Chapter01'",
                [],
                |row| row.get(0),
            )
            .expect("query enemy_chapter exact join");
        assert!(ec_join >= 1, "enemy_chapter.source_ref must join dt_table.path by =");

        // A3. `talk_event` case-mismatched `sequence_path` canonicalizes to `sequence.path`,
        //     keeps raw in `sequence_path_raw`, and joins `sequence.path` by `=`.
        let ev_row: (Option<String>, Option<String>, Option<String>, Option<String>) = conn
            .query_row(
                "SELECT te.sequence_path, te.sequence_path_raw, te.talk_table_path, te.talk_table_path_raw \
                 FROM talk_event te \
                 JOIN sequence s ON s.path = te.sequence_path \
                 JOIN dt_table dt ON dt.path = te.talk_table_path \
                 WHERE te.id = 'EV_CASE_TEST'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
            )
            .expect("query EV_CASE_TEST exact joins");
        assert_eq!(
            ev_row,
            (
                Some("/Game/Sequencer/Event/Mock/SEQ_Mock_01".to_owned()),
                Some("/Game/Sequencer/Event/mock/SEQ_Mock_01".to_owned()),
                Some("/Game/Datatable/Event/Text/DIalog/DT_MockDialog".to_owned()),
                None,
            )
        );

        // A4. Unresolved references keep original path and leave `*_raw` NULL.
        let unres_row: (Option<String>, Option<String>, Option<String>, Option<String>) = conn
            .query_row(
                "SELECT sequence_path, sequence_path_raw, talk_table_path, talk_table_path_raw \
                 FROM talk_event WHERE id = 'EV_UNRESOLVED_REFS'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
            )
            .expect("query EV_UNRESOLVED_REFS");
        assert_eq!(
            unres_row,
            (
                Some("/Game/Sequencer/Event/Missing/SEQ_NoSuch".to_owned()),
                None,
                Some("/Game/Datatable/Event/Text/Missing/DT_NoSuch".to_owned()),
                None,
            )
        );

        // A5. `level.package_path` canonicalizes to `asset.package_name` with `package_path_raw`.
        let level_row: (String, Option<String>) = conn
            .query_row(
                "SELECT l.package_path, l.package_path_raw FROM level l \
                 JOIN asset a ON a.package_name = l.package_path \
                 WHERE l.name = 'MockTown_EV'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .expect("query level exact join");
        assert_eq!(
            level_row,
            (
                "/Game/Map/Mock/mocktown_ev".to_owned(),
                Some("/Game/Map/Mock/MockTown_EV".to_owned()),
            )
        );

        // A6. `level_object` (`encounter_zone`) `ref_id` canonicalizes to `dt_table.path` with `ref_id_raw`.
        let ez_row: (Option<String>, Option<String>) = conn
            .query_row(
                "SELECT lo.ref_id, lo.ref_id_raw FROM level_object lo \
                 JOIN dt_table dt ON dt.path = lo.ref_id \
                 WHERE lo.kind = 'encounter_zone'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .expect("query encounter_zone exact join");
        assert_eq!(
            ez_row,
            (
                Some("/Game/Datatable/Encount/01Mock/DT_01Mock_Encount".to_owned()),
                Some("/Game/Datatable/encount/01Mock/DT_01Mock_Encount".to_owned()),
            )
        );

        // A7. `map_unit.primary_asset_path` canonicalizes to `asset.package_name` with `_raw`.
        let mu_row: (Option<String>, Option<String>) = conn
            .query_row(
                "SELECT mu.primary_asset_path, mu.primary_asset_path_raw FROM map_unit mu \
                 JOIN asset a ON a.package_name = mu.primary_asset_path \
                 WHERE mu.id = 10",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .expect("query map_unit exact join");
        assert_eq!(
            mu_row,
            (
                Some("/Game/Chara/Mock/pc0010".to_owned()),
                Some("/Game/Chara/mock/pc0010".to_owned()),
            )
        );

        Ok(())
    })
    .expect("verify build A sql assertions");

    // Verify `talk_lines` preserves original JSON order (`Line_Z` -> `Line_A`) on Linux even when
    // canonical `DIalog` differs from on-disk `Dialog`, and converts `"None"` speaker to `None`.
    let dialog_lines = db
        .talk_lines("EV_CASE_TEST", "ja")
        .expect("talk_lines EV_CASE_TEST");
    assert_eq!(dialog_lines.len(), 2);
    assert_eq!(dialog_lines[0].row_key, "Line_Z");
    assert_eq!(dialog_lines[0].ord, 0);
    assert_eq!(dialog_lines[0].speaker.as_deref(), Some("Hero"));
    assert_eq!(dialog_lines[1].row_key, "Line_A");
    assert_eq!(dialog_lines[1].ord, 1);
    assert_eq!(dialog_lines[1].speaker, None);

    // Verify unresolved issues recorded without aborting.
    let issues = db.build_issues().expect("build issues");
    assert!(
        issues
            .iter()
            .any(|i| i.kind == "dangling_talk_table" && i.subject == "EV_UNRESOLVED_REFS")
    );
    assert!(
        issues
            .iter()
            .any(|i| i.kind == "dangling_talk_sequence" && i.subject == "EV_UNRESOLVED_REFS")
    );

    // ---- Build B: export-only build WITHOUT `--inventory` ----
    // Here `dt_table.path` uses disk casing (`Dialog`), while `EV_CASE_TEST` references `DIalog`.
    // Both `talk_event.talk_table_path` and `talk_line.table_path` must canonicalize to `Dialog`,
    // record `DIalog` in `*_raw`, and still join `dt_table.path` via `=`!
    let test_db_no_inv = build_temp_db(
        "v5-without-inventory",
        BuildInputs {
            export: Some(export_dir),
            full: Some(full_dir),
            maps: Some(maps_dir),
            ..BuildInputs::default()
        },
        None,
    )
    .expect("build v5 db without inventory");
    let db_no_inv = test_db_no_inv.db();

    db_no_inv
        .with_conn(|conn| {
            let te_row: (Option<String>, Option<String>) = conn
                .query_row(
                    "SELECT te.talk_table_path, te.talk_table_path_raw FROM talk_event te \
                     JOIN dt_table dt ON dt.path = te.talk_table_path \
                     WHERE te.id = 'EV_CASE_TEST'",
                    [],
                    |row| Ok((row.get(0)?, row.get(1)?)),
                )
                .expect("query EV_CASE_TEST without inventory");
            assert_eq!(
                te_row,
                (
                    Some("/Game/Datatable/Event/Text/Dialog/DT_MockDialog".to_owned()),
                    Some("/Game/Datatable/Event/Text/DIalog/DT_MockDialog".to_owned()),
                )
            );

            let tl_rows: Vec<(String, Option<String>, String)> = {
                let mut stmt = conn
                    .prepare(
                        "SELECT tl.table_path, tl.table_path_raw, tl.row \
                         FROM talk_line tl \
                         JOIN dt_table dt ON dt.path = tl.table_path \
                         WHERE tl.table_path = '/Game/Datatable/Event/Text/Dialog/DT_MockDialog' \
                         ORDER BY tl.ord",
                    )
                    .expect("prepare talk_line join");
                stmt.query_map([], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)))
                    .expect("query talk_line join")
                    .collect::<Result<Vec<_>, _>>()
                    .expect("collect talk_line join")
            };
            assert_eq!(
                tl_rows,
                vec![
                    (
                        "/Game/Datatable/Event/Text/Dialog/DT_MockDialog".to_owned(),
                        Some("/Game/Datatable/Event/Text/DIalog/DT_MockDialog".to_owned()),
                        "Line_Z".to_owned(),
                    ),
                    (
                        "/Game/Datatable/Event/Text/Dialog/DT_MockDialog".to_owned(),
                        Some("/Game/Datatable/Event/Text/DIalog/DT_MockDialog".to_owned()),
                        "Line_A".to_owned(),
                    ),
                ]
            );
            Ok(())
        })
        .expect("verify build B sql assertions");

    let no_inv_lines = db_no_inv
        .talk_lines("EV_CASE_TEST", "ja")
        .expect("talk_lines without inventory");
    assert_eq!(no_inv_lines.len(), 2);
    assert_eq!(no_inv_lines[0].row_key, "Line_Z");
    assert_eq!(no_inv_lines[1].row_key, "Line_A");
}

#[test]
fn v5_sentinel_minus_one_to_null_keeps_real_pk_minus_one_and_renames_columns() {
    let dir = tempfile::tempdir().expect("create tempdir");
    let src_root = fixture_area_dir("links");
    let work_root = dir.path().join("links-sentinels");
    copy_dir_recursive(&src_root, &work_root);

    let export_dir = work_root.join("export");
    let full_dir = work_root.join("export-full");
    let maps_dir = work_root.join("maps");
    let dt_root = export_dir.join("FFRS/Content/Datatable");

    // 1. `battle_group.battle_event_id`: 9001 has `-1`, add 9002 with valid `77`, and add 9003
    //    with `0` (also means no battle event; `DT_BtlEventDataBundle` EventId starts at 2).
    let bg_path = dt_root.join("Encount/DT_BattleGroup.json");
    let mut bg_doc = read_json(&bg_path);
    let mut bg_valid = bg_doc[0]["Rows"]["MockGroup"].clone();
    bg_valid["ID"] = json!(9002);
    bg_valid["battleEventId"] = json!(77);
    let mut bg_zero = bg_doc[0]["Rows"]["MockGroup"].clone();
    bg_zero["ID"] = json!(9003);
    bg_zero["battleEventId"] = json!(0);
    let bg_rows = bg_doc[0]["Rows"].as_object_mut().expect("bg Rows");
    bg_rows.insert("MockGroupWithEvent".to_owned(), bg_valid);
    bg_rows.insert("MockGroupZeroEvent".to_owned(), bg_zero);
    write_json(&bg_path, &bg_doc);

    // 2. `unit_ai.ai_id`: 462 has `1`; add unit 1001 with `aiId = -1`.
    let ai_path = dt_root.join("Unit/AI/DT_BtlUnitAIParameter.json");
    let mut ai_doc = read_json(&ai_path);
    let mut ai_neg = ai_doc[0]["Rows"]["テスト敵"].clone();
    ai_neg["ID"] = json!(1001);
    ai_neg["aiId"] = json!(-1);
    ai_doc[0]["Rows"]
        .as_object_mut()
        .expect("ai Rows")
        .insert("PlayableUnitNoAi".to_owned(), ai_neg);
    write_json(&ai_path, &ai_doc);

    // 3. `command_skill.id = -1` (real PK row!) copied from battle fixture.
    fs::copy(
        fixture_area_dir("battle")
            .join("export/FFRS/Content/Datatable/Skill/DT_CommandSkillData.json"),
        dt_root.join("Skill/DT_CommandSkillData.json"),
    )
    .expect("copy DT_CommandSkillData.json");

    // 4. `map.group_id`: 3001 has `1`; add map 3002 with `GroupId = -1` (and no transition points).
    let map_path = dt_root.join("Map/CDT_MapData_Prod.json");
    let mut map_doc = read_json(&map_path);
    let mut map_neg = map_doc[0]["Rows"]["MockShrine"].clone();
    map_neg["ID"] = json!(3002);
    map_neg["GroupId"] = json!(-1);
    map_neg["Level"]["AssetPathName"] = json!("/Game/Map/Mock/MockEmpty_PL.MockEmpty_PL");
    map_doc[0]["Rows"]
        .as_object_mut()
        .expect("map Rows")
        .insert("MockNoGroup".to_owned(), map_neg);
    write_json(&map_path, &map_doc);

    // 5. `region.id = -1` (real PK row!).
    write_json(
        &dt_root.join("Map/DT_MapRegionData.json"),
        &json!([{
            "Type": "DataTable",
            "Name": "DT_MapRegionData",
            "Package": "/Game/Datatable/Map/DT_MapRegionData",
            "Properties": {
                "RowStruct": { "ObjectName": "Class'MAP_REGION_DATA'" }
            },
            "Rows": {
                "UnsetRegion": {
                    "ID": -1,
                    "IslandType": "eMapIslandType::None"
                }
            }
        }]),
    );

    // 6. `quest_board`: add placeholder (`QuestId = -1, QuestBoardID = -1`) and valid (`1001, 2`).
    write_json(
        &dt_root.join("Quest/CDT_QuestBoardData.json"),
        &json!([{
            "Type": "CompositeDataTable",
            "Name": "CDT_QuestBoardData",
            "Package": "/Game/Datatable/Quest/CDT_QuestBoardData",
            "Properties": {
                "RowStruct": { "ObjectName": "Class'Quest_BaseMenu_Data'" }
            },
            "Rows": {
                "NewRow": {
                    "QuestType": "eQuestType::None",
                    "QuestBoardID": -1,
                    "QuestId": -1,
                    "QuestName": { "CultureInvariantString": null },
                    "Description": { "CultureInvariantString": null },
                    "MapName": { "CultureInvariantString": null },
                    "Condition": "",
                    "ClearConditionList": [],
                    "RewardList": [],
                    "RequestData": { "EventList": [] }
                },
                "ValidQuest": {
                    "QuestType": "eQuestType::Delivery",
                    "QuestBoardID": 2,
                    "QuestId": 1001,
                    "QuestName": { "CultureInvariantString": "Test Board Quest" },
                    "Description": { "CultureInvariantString": "Desc" },
                    "MapName": { "CultureInvariantString": "Town" },
                    "Condition": "",
                    "ClearConditionList": [],
                    "RewardList": [],
                    "RequestData": { "EventList": [] }
                }
            }
        }]),
    );

    // 7. `map_edge.to_point`: fixture already has `BP_EventOnly_Neg1` (event-only -1 -> NULL) and
    //    `BP_DefaultPoint_Neg1` (non-event-only -1 targeting map 3001 which HAS point 0 -> 0).
    //    Add `BP_Unresolved_Neg1` (non-event-only -1 targeting map 3002 which has NO point 0 ->
    //    NULL + `unresolved_transition_point` issue).
    let graph_path = maps_dir.join("_graph.json");
    let mut graph_doc = read_json(&graph_path);
    graph_doc["maps"]["3001"]["exits"]
        .as_array_mut()
        .expect("exits array")
        .push(json!({
            "kind": "transition_trigger",
            "sourceLevel": "MockTown_EV",
            "actorName": "BP_Unresolved_Neg1",
            "uniqueId": 53,
            "targetMapId": 3002,
            "targetPointId": -1,
            "isSameMap": false,
            "isAutoTransition": false,
            "isEventOnly": false,
            "condition": null,
            "location": { "x": 40.0, "y": 10.0, "z": 0.0 }
        }));
    write_json(&graph_path, &graph_doc);

    // 8. `talk_event_next.choice_index` with `-1` -> NULL, and `talk_line.speaker` with
    //    `"-1"`, `"None"`, `""` -> NULL while `"空白"` stays `"空白"`.
    let talk_path = dt_root.join("Event/TalkEvent/CDT_TalkEventData_Prod.json");
    let mut talk_doc = read_json(&talk_path);
    talk_doc[0]["Rows"]["EV_STORY_01"]["ChoicesBranchEventList"]
        .as_array_mut()
        .expect("ChoicesBranchEventList")
        .push(json!({
            "Index": -1,
            "EventList": [{ "Condition": "", "EventId": "EV_BRANCH_A" }]
        }));
    write_json(&talk_path, &talk_doc);

    let story_path = dt_root.join("Event/Text/DT_MockStory_01.json");
    let mut story_doc = read_json(&story_path);
    let story_rows = story_doc[0]["Rows"].as_object_mut().expect("story Rows");
    for (row_key, speaker) in [
        ("Line_Neg1", "-1"),
        ("Line_None", "None"),
        ("Line_Empty", ""),
        ("Line_BlankLabel", "空白"),
    ] {
        story_rows.insert(
            row_key.to_owned(),
            json!({
                "TalkId": -1,
                "WindowType": "ETalkEventWindowType::Caption_Telop",
                "Speaker": speaker,
                "Emotion": "ETalkSpeakerEmotion::Normal",
                "WindowPosition": "ETalkEventWindowPosition::Center",
                "ContentText": { "CultureInvariantString": format!("Line {row_key}") },
                "Voice": "",
                "IsVoiceValid": false
            }),
        );
    }
    write_json(&story_path, &story_doc);

    let test_db = build_temp_db(
        "v5-sentinels",
        BuildInputs {
            export: Some(export_dir),
            full: Some(full_dir),
            maps: Some(maps_dir),
            ..BuildInputs::default()
        },
        Some(vec![
            Stage::Text,
            Stage::Datatable,
            Stage::Battle,
            Stage::World,
            Stage::InputUi,
            Stage::Levels,
            Stage::Sequences,
            Stage::Links,
        ]),
    )
    .expect("build v5 sentinel test db");
    let db = test_db.db();

    // Typed API checks (`Option<i64>` / `Option<String>`).
    assert_eq!(
        db.battle_group(9001)
            .expect("bg 9001")
            .expect("exists")
            .group
            .battle_event_id,
        None
    );
    assert_eq!(
        db.battle_group(9002)
            .expect("bg 9002")
            .expect("exists")
            .group
            .battle_event_id,
        Some(77)
    );
    assert_eq!(
        db.battle_group(9003)
            .expect("bg 9003")
            .expect("exists")
            .group
            .battle_event_id,
        None
    );
    assert_eq!(
        db.unit_ai(1001).expect("ai 1001").expect("exists").ai_id,
        None
    );
    assert_eq!(
        db.unit_ai(462).expect("ai 462").expect("exists").ai_id,
        Some(1)
    );
    assert_eq!(
        db.map(3002).expect("map 3002").expect("exists").group_id,
        None
    );
    assert_eq!(
        db.map(3001).expect("map 3001").expect("exists").group_id,
        Some(1)
    );
    let qb_valid = db
        .quest_board(1001)
        .expect("qb 1001")
        .expect("valid quest board entry");
    assert_eq!(qb_valid.quest_id, Some(1001));
    assert_eq!(qb_valid.quest_board_id, Some(2));
    assert!(!qb_valid.is_placeholder());

    // Real PK `-1` rows preserved!
    assert_eq!(
        db.command_skill(-1)
            .expect("cmd -1")
            .expect("command_skill -1 preserved")
            .id,
        -1
    );
    assert_eq!(
        db.inn(-1).expect("inn -1").expect("inn -1 preserved").id,
        -1
    );

    // Direct SQL assertions on NULL conversions, real PKs, and renamed columns/indexes.
    db.with_conn(|conn| {
        let bg_null: Option<i64> = conn
            .query_row(
                "SELECT battle_event_id FROM battle_group WHERE id = 9001",
                [],
                |row| row.get(0),
            )
            .expect("battle_group 9001");
        assert_eq!(bg_null, None);

        let bg_zero_null: Option<i64> = conn
            .query_row(
                "SELECT battle_event_id FROM battle_group WHERE id = 9003",
                [],
                |row| row.get(0),
            )
            .expect("battle_group 9003");
        assert_eq!(bg_zero_null, None);

        let ai_null: Option<i64> = conn
            .query_row("SELECT ai_id FROM unit_ai WHERE unit_id = 1001", [], |row| {
                row.get(0)
            })
            .expect("unit_ai 1001");
        assert_eq!(ai_null, None);

        let map_null: Option<i64> = conn
            .query_row("SELECT group_id FROM map WHERE id = 3002", [], |row| {
                row.get(0)
            })
            .expect("map 3002");
        assert_eq!(map_null, None);

        let qb_placeholder: (Option<i64>, Option<i64>, i64) = conn
            .query_row(
                "SELECT quest_id, quest_board_id, is_placeholder FROM quest_board WHERE row_key = 'NewRow'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .expect("quest_board NewRow");
        assert_eq!(qb_placeholder, (None, None, 1));

        let region_pk: i64 = conn
            .query_row("SELECT id FROM region WHERE id = -1", [], |row| row.get(0))
            .expect("region -1 preserved");
        assert_eq!(region_pk, -1);

        // `map_edge.to_point`: event-only -1 -> NULL, unresolved -1 -> NULL, fallback-to-0 -> 0.
        for (actor, expected) in [
            ("BP_EventOnly_Neg1", None),
            ("BP_Unresolved_Neg1", None),
            ("BP_DefaultPoint_Neg1", Some(0_i64)),
        ] {
            let actual: Option<i64> = conn
                .query_row(
                    "SELECT to_point FROM map_edge WHERE actor_name = ?1",
                    [actor],
                    |row| row.get(0),
                )
                .expect("map_edge to_point");
            assert_eq!(actual, expected, "map_edge {actor} to_point mismatch");
        }

        // `talk_event_next.choice_index` `-1` -> NULL.
        let null_choices: i64 = conn
            .query_row(
                "SELECT COUNT(*) FROM talk_event_next \
                 WHERE event = 'EV_STORY_01' AND kind = 'choice' AND choice_index IS NULL",
                [],
                |row| row.get(0),
            )
            .expect("count null choice_index");
        assert_eq!(null_choices, 1);

        // `talk_line.speaker`: `"-1"`, `"None"`, `""` -> NULL; `"空白"` preserved.
        for (row_name, expected) in [
            ("Line_Neg1", None),
            ("Line_None", None),
            ("Line_Empty", None),
            ("Line_BlankLabel", Some("空白".to_owned())),
            ("Line_Z", Some("テロップ".to_owned())),
        ] {
            let actual: Option<String> = conn
                .query_row(
                    "SELECT speaker FROM talk_line WHERE row = ?1",
                    [row_name],
                    |row| row.get(0),
                )
                .expect("talk_line speaker");
            assert_eq!(actual, expected, "talk_line {row_name} speaker mismatch");
        }

        // Renamed columns and indexes exist, old names do not.
        for (table, expected_col, removed_col) in [
            ("blueprint_component", "blueprint_path", "blueprint_id"),
            ("widget_node", "blueprint_path", "blueprint_id"),
            ("class_ref", "blueprint_path", "blueprint_id"),
            ("class_ref", "ue_class_path", "ue_class_id"),
            ("map_unit", "primary_asset_path", "primary_asset"),
        ] {
            let mut stmt = conn
                .prepare(&format!("PRAGMA table_info(\"{table}\")"))
                .expect("prepare table_info");
            let cols: Vec<String> = stmt
                .query_map([], |row| row.get(1))
                .expect("query table_info")
                .collect::<Result<Vec<_>, _>>()
                .expect("collect table_info");
            assert!(
                cols.iter().any(|c| c == expected_col),
                "{table} missing renamed column {expected_col}: {cols:?}"
            );
            assert!(
                !cols.iter().any(|c| c == removed_col),
                "{table} still contains old column {removed_col}: {cols:?}"
            );
        }

        for expected_idx in [
            "idx_class_ref_blueprint_path",
            "idx_class_ref_ue_class_path",
        ] {
            let exists: bool = conn
                .query_row(
                    "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = ?1)",
                    [expected_idx],
                    |row| row.get(0),
                )
                .expect("check renamed index");
            assert!(exists, "missing renamed index {expected_idx}");
        }

        Ok(())
    })
    .expect("verify sentinel sql assertions");

    // Verify `unresolved_transition_point` issue still emitted for `BP_Unresolved_Neg1`.
    let issues = db.build_issues().expect("build issues");
    assert!(
        issues
            .iter()
            .any(|i| i.kind == "unresolved_transition_point"
                && i.subject.contains("BP_Unresolved_Neg1")),
        "expected unresolved_transition_point for BP_Unresolved_Neg1: {issues:?}"
    );

    // Verify opening an older v4 database is rejected with `SchemaVersionMismatch`.
    let old_db_path = dir.path().join("old_v4.sqlite");
    fs::copy(test_db.path(), &old_db_path).expect("copy db for version check");
    {
        let conn = Connection::open(&old_db_path).expect("open rw copy");
        conn.execute(
            "UPDATE meta SET value = '4' WHERE key = 'schema_version'",
            [],
        )
        .expect("downgrade schema_version");
        conn.execute_batch("PRAGMA user_version = 4;")
            .expect("downgrade user_version");
    }
    let err = GameDb::open(&old_db_path).expect_err("v4 db must be rejected");
    assert!(
        matches!(
            err,
            DbError::SchemaVersionMismatch {
                expected: 5,
                actual: 4,
                ..
            }
        ),
        "unexpected error opening v4 db: {err:?}"
    );
}
