//! Integration, index-plan, and reproducibility tests for the `12_events` stage.
//!
//! Covers with 100% synthetic data:
//! - Battle events (`battle_event`, `battle_event_trigger`, `battle_event_play`) including
//!   parameters, nullable `play_condition`, empty `EventList`, duplicate `EventId`, and dangling
//!   `talk_event_id` issues.
//! - Global common battle events (`battle_common_event`, `battle_common_event_trigger`,
//!   `battle_common_event_play`) including multiple rows sharing one `condition_kind`.
//! - Composite chat events (`CDT_ChatEventData` + parent subtables) and `ChatRowData` tables:
//!   subtable provenance (`source_table_path`), case-insensitive canonicalization + `_raw`,
//!   dangling chat table & unit issues, unreferenced `ChatRowData` import, JSON row-order
//!   preservation (`ord`), multilingual resolution, and untranslated companion tables
//!   (`chat_event_untranslated`, `chat_line_untranslated`).
//! - Quest board subtables (`quest_board_condition`, `quest_board_event`) with `-1` placeholder
//!   filtering for conditions and destinations plus dangling `talk_event_id` reporting.
//! - Reverse lookup via `talk_event_play_sources`.
//! - `assert_db_uses_index` verification on every SQL constant in `query::events::sql`.
//! - Byte-for-byte build reproducibility across directories and thread counts.

use std::fs;
use std::path::Path;

use ffr_db::query::events::sql;
use ffr_db::testing::{assert_db_uses_index, build_temp_db};
use ffr_db::{BuildInputs, BuildOptions, Stage, StageStatus, build};
use rusqlite::params;

const EVENT_TABLES: &[&str] = &[
    "battle_event",
    "battle_event_trigger",
    "battle_event_play",
    "battle_common_event",
    "battle_common_event_trigger",
    "battle_common_event_play",
    "chat_event",
    "chat_line",
    "chat_event_untranslated",
    "chat_line_untranslated",
    "quest_board_condition",
    "quest_board_event",
];

fn write_file(root: &Path, rel: &str, content: &str) {
    let path = root.join(rel);
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).expect("create fixture parent dir");
    }
    fs::write(&path, content).expect("write fixture file");
}

/// Create a self-contained synthetic export + inventory tree covering all `12_events` features.
fn create_synthetic_events_fixture(root: &Path) -> BuildInputs {
    let export = root.join("export");
    let inventory = root.join("inventory");

    // Minimal localization catalogs (`ja`, `en`, `zh-Hans`) including untranslated kana entries.
    write_file(
        &export,
        "Localization/ja.json",
        r#"{
  "ST_MockChatTitle": {
    "T_MAIN": "星降る夜の会話",
    "T_UNTRANS": "カタカナ未翻訳タイトル"
  },
  "ST_MockChatLine": {
    "L_FIRST": "最初の台詞です。",
    "L_SECOND": "二番目の台詞です。",
    "L_UNTRANS": "未翻訳のカタカナ台詞"
  }
}"#,
    );
    write_file(
        &export,
        "Localization/en.json",
        r#"{
  "ST_MockChatTitle": {
    "T_MAIN": "Starry Night Chat",
    "T_UNTRANS": "カタカナ未翻訳タイトル"
  },
  "ST_MockChatLine": {
    "L_FIRST": "First synthetic line.",
    "L_SECOND": "Second synthetic line.",
    "L_UNTRANS": "未翻訳のカタカナ台詞"
  }
}"#,
    );
    write_file(
        &export,
        "Localization/zh-Hans.json",
        r#"{
  "ST_MockChatTitle": {
    "T_MAIN": "星夜闲谈",
    "T_UNTRANS": "カタカナ未翻訳タイトル"
  },
  "ST_MockChatLine": {
    "L_FIRST": "第一句合成台词。",
    "L_SECOND": "第二句合成台词。",
    "L_UNTRANS": "未翻訳のカタカナ台詞"
  }
}"#,
    );

    // StringTables for titles and lines.
    write_file(
        &export,
        "FFRS/Content/Datatable/Strings/ST_MockChatTitle.json",
        r#"[{
  "Type": "StringTable",
  "Name": "ST_MockChatTitle",
  "Package": "/Game/Datatable/Strings/ST_MockChatTitle",
  "StringTable": {
    "TableNamespace": "ST_MockChatTitle",
    "KeysToMetaData": {},
    "KeysToEntries": {
      "T_MAIN": "星降る夜の会話",
      "T_UNTRANS": "カタカナ未翻訳タイトル"
    }
  }
}]"#,
    );
    write_file(
        &export,
        "FFRS/Content/Datatable/Strings/ST_MockChatLine.json",
        r#"[{
  "Type": "StringTable",
  "Name": "ST_MockChatLine",
  "Package": "/Game/Datatable/Strings/ST_MockChatLine",
  "StringTable": {
    "TableNamespace": "ST_MockChatLine",
    "KeysToMetaData": {},
    "KeysToEntries": {
      "L_FIRST": "最初の台詞です。",
      "L_SECOND": "二番目の台詞です。",
      "L_UNTRANS": "未翻訳のカタカナ台詞"
    }
  }
}]"#,
    );

    // Minimal `CDT_TalkEventData_Prod` so `talk_event` is populated for dangling-ref checks.
    write_file(
        &export,
        "FFRS/Content/Datatable/Event/TalkEvent/CDT_TalkEventData_Prod.json",
        r#"[{
  "Type": "CompositeDataTable",
  "Name": "CDT_TalkEventData_Prod",
  "Package": "/Game/Datatable/Event/TalkEvent/CDT_TalkEventData_Prod",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'TalkEventData'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "EV_SHARED": {
      "EventType": "ETalkEventType::Sequence",
      "IsSkipConfirm": false,
      "encountGroupId": -1
    },
    "EV_BTL_ONLY": {
      "EventType": "ETalkEventType::Sequence",
      "IsSkipConfirm": false,
      "encountGroupId": -1
    },
    "EV_CMN_EXTRA": {
      "EventType": "ETalkEventType::Blueprint",
      "IsSkipConfirm": false,
      "encountGroupId": -1
    },
    "EV_QB_ONLY": {
      "EventType": "ETalkEventType::Sequence",
      "IsSkipConfirm": false,
      "encountGroupId": -1
    }
  }
}]"#,
    );

    // Minimal `AssetRegistry` inventory so canonical casing comes from `asset.package_name`.
    write_file(
        &inventory,
        "registry.jsonl",
        concat!(
            r#"{"path":"FFRS/Content/Datatable/Chat/Text/DT_MockChat_Sub.uasset","packageName":"/Game/Datatable/Chat/Text/DT_MockChat_Sub","primaryClass":"DataTable","assetClasses":["DataTable"],"assetName":"DT_MockChat_Sub","size":128,"packageSize":128,"bulkSize":0,"tags":{},"dependencyCount":null,"matchedInVfs":true,"decision":"export","category":"datatable"}"#,
            "\n",
            r#"{"path":"FFRS/Content/Datatable/Chat/Text/DT_MockChat_Main.uasset","packageName":"/Game/Datatable/Chat/Text/DT_MockChat_Main","primaryClass":"DataTable","assetClasses":["DataTable"],"assetName":"DT_MockChat_Main","size":128,"packageSize":128,"bulkSize":0,"tags":{},"dependencyCount":null,"matchedInVfs":true,"decision":"export","category":"datatable"}"#,
            "\n"
        ),
    );

    // 1. Per-battle-group events (`DT_BtlEventDataBundle`).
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
    "Row_Boss01": {
      "EventId": 1001,
      "eventDataList": [
        {
          "eventCondition": "eBtlEventCondition::BattleBegin",
          "ParameterList": [],
          "playSetting": {
            "Condition": "None",
            "EventList": [
              {
                "EventId": "EV_SHARED",
                "Weight": 2,
                "MoveInfo": { "MoveType": "eMapMoveType::Walk", "MoveTargetPoint": null },
                "FadeInfo": { "IsEnabled": false, "Time": 0.0, "Color": { "TagName": "None" } }
              },
              {
                "EventId": "EV_BTL_ONLY",
                "Weight": 1,
                "MoveInfo": { "MoveType": "eMapMoveType::Walk", "MoveTargetPoint": "Point_A" },
                "FadeInfo": { "IsEnabled": true, "Time": 0.5, "Color": { "TagName": "Fade.Black" } }
              },
              {
                "EventId": "None",
                "Weight": 1,
                "MoveInfo": { "MoveType": "eMapMoveType::Walk", "MoveTargetPoint": null }
              }
            ]
          }
        },
        {
          "eventCondition": "eBtlEventCondition::TurnNum",
          "ParameterList": [3, 99],
          "playSetting": {
            "Condition": "!{flag:42}",
            "EventList": [
              {
                "EventId": "EV_BTL_MISSING",
                "Weight": 1,
                "MoveInfo": { "MoveType": "eMapMoveType::Walk", "MoveTargetPoint": null }
              }
            ]
          }
        }
      ]
    },
    "Row_EmptyTrigger": {
      "EventId": 2002,
      "eventDataList": [
        {
          "eventCondition": "eBtlEventCondition::None",
          "ParameterList": [],
          "playSetting": {
            "Condition": "",
            "EventList": []
          }
        }
      ]
    },
    "Row_DupSecond": {
      "EventId": 1001,
      "eventDataList": []
    }
  }
}]"#,
    );

    // 2. Global common battle events (`DT_BtlCmnEventDataBundle`), including two rows sharing
    //    `eBtlEventCondition::AllBreak`.
    write_file(
        &export,
        "FFRS/Content/Datatable/Event/BattleEvent/DT_BtlCmnEventDataBundle.json",
        r#"[{
  "Type": "DataTable",
  "Name": "DT_BtlCmnEventDataBundle",
  "Package": "/Game/Datatable/Event/BattleEvent/DT_BtlCmnEventDataBundle",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'BTL_EVENT_CMN_DATA_BUNDLE'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "Common_Break_A": {
      "eventCondition": "eBtlEventCondition::AllBreak",
      "eventDataList": [
        {
          "ParameterList": [],
          "playSetting": {
            "Condition": "!{flag:10}",
            "EventList": [
              {
                "EventId": "EV_SHARED",
                "Weight": 1,
                "MoveInfo": { "MoveType": "eMapMoveType::Walk", "MoveTargetPoint": null }
              }
            ]
          }
        },
        {
          "ParameterList": [2],
          "playSetting": {
            "Condition": "!{flag:11}",
            "EventList": [
              {
                "EventId": "EV_CMN_MISSING",
                "Weight": 1,
                "MoveInfo": { "MoveType": "eMapMoveType::Walk", "MoveTargetPoint": null }
              }
            ]
          }
        }
      ]
    },
    "Common_Break_B": {
      "eventCondition": "eBtlEventCondition::AllBreak",
      "eventDataList": [
        {
          "ParameterList": [],
          "playSetting": {
            "Condition": "!{flag:12}",
            "EventList": [
              {
                "EventId": "EV_CMN_EXTRA",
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

    // 3. Composite chat events (`CDT_ChatEventData`) + two parent subtables + `ChatRowData` tables.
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
    "CHAT_MAIN": {
      "Title": {
        "TableId": "/Game/Datatable/Strings/ST_MockChatTitle.ST_MockChatTitle",
        "Key": "T_MAIN",
        "SourceString": "星降る夜の会話",
        "LocalizedString": "星降る夜の会話"
      },
      "TalkDataTable": {
        "AssetPathName": "/Game/Datatable/Chat/Text/DT_MockChat_Main.DT_MockChat_Main",
        "SubPathString": ""
      },
      "CueSheetName": "VO_MOCK_01",
      "IsRegisterList": true,
      "IsHeaderVisible": true,
      "IsHeaderKeyGuideHide": false,
      "IsHeaderAnimSkip": false,
      "IsTypewriterEffectSkip": false,
      "IsMysidiaLadar": false,
      "RequiredUnitList": [1001],
      "OnFlagList": [31]
    }
  }
}]"#,
    );
    write_file(
        &export,
        "FFRS/Content/Datatable/Chat/Event/DT_ChatEventData_Sub.json",
        r#"[{
  "Type": "DataTable",
  "Name": "DT_ChatEventData_Sub",
  "Package": "/Game/Datatable/Chat/Event/DT_ChatEventData_Sub",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'ChatEventData'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "CHAT_SUB_CASE": {
      "Title": {
        "TableId": "/Game/Datatable/Strings/ST_MockChatTitle.ST_MockChatTitle",
        "Key": "T_UNTRANS",
        "SourceString": "カタカナ未翻訳タイトル",
        "LocalizedString": "カタカナ未翻訳タイトル"
      },
      "TalkDataTable": {
        "AssetPathName": "/Game/Datatable/Chat/Text/dt_mockchat_sub.dt_mockchat_sub",
        "SubPathString": ""
      },
      "CueSheetName": "",
      "IsRegisterList": false,
      "IsHeaderVisible": false,
      "IsHeaderKeyGuideHide": true,
      "IsHeaderAnimSkip": true,
      "IsTypewriterEffectSkip": true,
      "IsMysidiaLadar": true,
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
      },
      {
        "ObjectName": "DataTable'DT_ChatEventData_Sub'",
        "ObjectPath": "/Game/Datatable/Chat/Event/DT_ChatEventData_Sub.0"
      }
    ],
    "RowStruct": { "ObjectName": "Class'ChatEventData'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "CHAT_MAIN": {
      "Title": {
        "TableId": "/Game/Datatable/Strings/ST_MockChatTitle.ST_MockChatTitle",
        "Key": "T_MAIN",
        "SourceString": "星降る夜の会話",
        "LocalizedString": "星降る夜の会話"
      },
      "TalkDataTable": {
        "AssetPathName": "/Game/Datatable/Chat/Text/DT_MockChat_Main.DT_MockChat_Main",
        "SubPathString": ""
      },
      "CueSheetName": "VO_MOCK_01",
      "IsRegisterList": true,
      "IsHeaderVisible": true,
      "IsHeaderKeyGuideHide": false,
      "IsHeaderAnimSkip": false,
      "IsTypewriterEffectSkip": false,
      "IsMysidiaLadar": false,
      "RequiredUnitList": [1001],
      "OnFlagList": [31]
    },
    "CHAT_SUB_CASE": {
      "Title": {
        "TableId": "/Game/Datatable/Strings/ST_MockChatTitle.ST_MockChatTitle",
        "Key": "T_UNTRANS",
        "SourceString": "カタカナ未翻訳タイトル",
        "LocalizedString": "カタカナ未翻訳タイトル"
      },
      "TalkDataTable": {
        "AssetPathName": "/Game/Datatable/Chat/Text/dt_mockchat_sub.dt_mockchat_sub",
        "SubPathString": ""
      },
      "CueSheetName": "",
      "IsRegisterList": false,
      "IsHeaderVisible": false,
      "IsHeaderKeyGuideHide": true,
      "IsHeaderAnimSkip": true,
      "IsTypewriterEffectSkip": true,
      "IsMysidiaLadar": true,
      "RequiredUnitList": [],
      "OnFlagList": []
    },
    "CHAT_MISSING_TBL": {
      "Title": {
        "Namespace": "",
        "Key": "INLINE_ONLY_KEY",
        "SourceString": "インライン専用タイトル",
        "LocalizedString": "インライン専用タイトル"
      },
      "TalkDataTable": {
        "AssetPathName": "/Game/Datatable/Chat/Text/DT_DoesNotExist.DT_DoesNotExist",
        "SubPathString": ""
      },
      "CueSheetName": "None",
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

    // Main chat dialogue table with deliberately non-alphabetical JSON key order (`Row_Z`, `Row_A`, `Row_M`).
    write_file(
        &export,
        "FFRS/Content/Datatable/Chat/Text/DT_MockChat_Main.json",
        r#"[{
  "Type": "DataTable",
  "Name": "DT_MockChat_Main",
  "Package": "/Game/Datatable/Chat/Text/DT_MockChat_Main",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'ChatRowData'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "Row_Z": {
      "Speaker": "勇者",
      "Emotion": "ETalkSpeakerEmotion::Normal",
      "ContentText": {
        "TableId": "/Game/Datatable/Strings/ST_MockChatLine.ST_MockChatLine",
        "Key": "L_FIRST",
        "SourceString": "最初の台詞です。",
        "LocalizedString": "最初の台詞です。"
      },
      "Voice": "VO_LINE_01"
    },
    "Row_A": {
      "Speaker": "None",
      "Emotion": "ETalkSpeakerEmotion::Smile",
      "ContentText": {
        "TableId": "/Game/Datatable/Strings/ST_MockChatLine.ST_MockChatLine",
        "Key": "L_SECOND",
        "SourceString": "二番目の台詞です。",
        "LocalizedString": "二番目の台詞です。"
      },
      "Voice": ""
    },
    "Row_M": {
      "Speaker": "仲間",
      "Emotion": "ETalkSpeakerEmotion::Surprise",
      "ContentText": {
        "TableId": "/Game/Datatable/Strings/ST_MockChatLine.ST_MockChatLine",
        "Key": "L_UNTRANS",
        "SourceString": "未翻訳のカタカナ台詞",
        "LocalizedString": "未翻訳のカタカナ台詞"
      },
      "Voice": "None"
    }
  }
}]"#,
    );

    // Sub chat table (canonical casing `DT_MockChat_Sub`, referenced with lowercase `dt_mockchat_sub`).
    write_file(
        &export,
        "FFRS/Content/Datatable/Chat/Text/DT_MockChat_Sub.json",
        r#"[{
  "Type": "DataTable",
  "Name": "DT_MockChat_Sub",
  "Package": "/Game/Datatable/Chat/Text/DT_MockChat_Sub",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'ChatRowData'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "Sub_01": {
      "Speaker": "案内人",
      "Emotion": "ETalkSpeakerEmotion::Normal",
      "ContentText": {
        "Namespace": "",
        "Key": "INLINE_LINE_ONLY",
        "SourceString": "内联测试台词テスト",
        "LocalizedString": "内联测试台词テスト"
      },
      "Voice": ""
    }
  }
}]"#,
    );

    // Unreferenced `ChatRowData` table with an empty `CultureInvariantString: null` line.
    write_file(
        &export,
        "FFRS/Content/Datatable/Chat/Text/DT_MockChat_Unref.json",
        r#"[{
  "Type": "DataTable",
  "Name": "DT_MockChat_Unref",
  "Package": "/Game/Datatable/Chat/Text/DT_MockChat_Unref",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'ChatRowData'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "Unref_01": {
      "Speaker": "旅人",
      "Emotion": "ETalkSpeakerEmotion::Normal",
      "ContentText": { "CultureInvariantString": null },
      "Voice": ""
    }
  }
}]"#,
    );

    // 4. Quest board (`Quest/CDT_QuestBoardData`) with real entries, `-1` placeholders, valid and
    //    `-1` destinations, valid and dangling talk events.
    write_file(
        &export,
        "FFRS/Content/Datatable/Quest/CDT_QuestBoardData.json",
        r#"[{
  "Type": "CompositeDataTable",
  "Name": "CDT_QuestBoardData",
  "Package": "/Game/Datatable/Quest/CDT_QuestBoardData",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'Quest_BaseMenu_Data'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "Quest_Real": {
      "QuestType": "EQuest_EntryType::Request",
      "QuestBoardID": 1000,
      "QuestId": 1001,
      "QuestName": { "Namespace": "", "Key": "Q1", "SourceString": "合成委托1", "LocalizedString": "合成委托1" },
      "Description": { "Namespace": "", "Key": "D1", "SourceString": "测试说明", "LocalizedString": "测试说明" },
      "MapName": { "CultureInvariantString": null },
      "Condition": "{progress:1}==10",
      "ClearConditionList": [
        {
          "ID": 55,
          "DeliveryQuantity": 3,
          "DestinationList": {
            "IsManualSet": true,
            "DestinationKeyList": [
              { "Type": "EWldMapDestination::Map", "DestinationId": -1 },
              { "Type": "EWldMapDestination::Map", "DestinationId": 3001 }
            ]
          }
        },
        {
          "ID": -1,
          "DeliveryQuantity": -1,
          "DestinationList": { "IsManualSet": false, "DestinationKeyList": [] }
        },
        {
          "ID": 88,
          "DeliveryQuantity": -1,
          "DestinationList": { "IsManualSet": false, "DestinationKeyList": [] }
        }
      ],
      "RewardList": [
        { "Money": -1, "ItemId": -1, "ItemNum": -1 }
      ],
      "RequestData": {
        "EventList": ["EV_SHARED", "None", "", "EV_QB_ONLY", "EV_QB_MISSING"]
      },
      "BountyData": {
        "BountyOccurrenceConditions": [],
        "Condition": { "CultureInvariantString": null },
        "RecommendedLevel": -1
      }
    },
    "Quest_Placeholder": {
      "QuestType": "EQuest_EntryType::Request",
      "QuestBoardID": -1,
      "QuestId": -1,
      "QuestName": { "Namespace": "", "Key": "Q_PH", "SourceString": "test", "LocalizedString": "test" },
      "Description": { "Namespace": "", "Key": "D_PH", "SourceString": "test", "LocalizedString": "test" },
      "MapName": { "CultureInvariantString": null },
      "Condition": "",
      "ClearConditionList": [
        {
          "ID": -1,
          "DeliveryQuantity": -1,
          "DestinationList": {
            "IsManualSet": false,
            "DestinationKeyList": [
              { "Type": "EWldMapDestination::Map", "DestinationId": -1 }
            ]
          }
        }
      ],
      "RewardList": [
        { "Money": -1, "ItemId": -1, "ItemNum": -1 }
      ],
      "RequestData": { "EventList": [] },
      "BountyData": {
        "BountyOccurrenceConditions": [],
        "Condition": { "CultureInvariantString": null },
        "RecommendedLevel": -1
      }
    }
  }
}]"#,
    );

    BuildInputs {
        export: Some(export),
        inventory: Some(inventory),
        ..BuildInputs::default()
    }
}

#[test]
fn events_stage_end_to_end_covers_battle_common_chat_quest_untranslated_and_issues() {
    let dir = tempfile::tempdir().expect("create temp fixture dir");
    let inputs = create_synthetic_events_fixture(dir.path());
    let test_db = build_temp_db(
        "events-e2e",
        inputs,
        Some(vec![
            Stage::Text,
            Stage::Datatable,
            Stage::Assets,
            Stage::Links,
            Stage::Events,
        ]),
    )
    .expect("build synthetic events db");

    let db = test_db.db();
    let report = test_db.report();
    let stage_rep = report
        .stages
        .iter()
        .find(|s| s.stage == "events")
        .expect("events stage report");
    assert_eq!(stage_rep.status, StageStatus::Ok);
    assert!(stage_rep.rows > 0);

    // 1. Battle event: triggers, plays, parameters, nullable play_condition, move_target_point.
    let ev1001 = db
        .battle_event(1001)
        .expect("query battle_event 1001")
        .expect("battle_event 1001 exists");
    assert_eq!(ev1001.row_key, "Row_Boss01");
    assert_eq!(
        ev1001.source_table_path,
        "/Game/Datatable/Event/BattleEvent/DT_BtlEventDataBundle"
    );
    assert_eq!(ev1001.triggers.len(), 2);
    assert_eq!(
        ev1001.triggers[0].condition_kind,
        "eBtlEventCondition::BattleBegin"
    );
    assert!(ev1001.triggers[0].parameters.is_empty());
    assert_eq!(
        ev1001.triggers[0].play_condition, None,
        "\"None\" play_condition must normalize to NULL"
    );
    assert_eq!(
        ev1001.triggers[0].plays.len(),
        2,
        "\"None\" EventId must be skipped"
    );
    assert_eq!(ev1001.triggers[0].plays[0].talk_event_id, "EV_SHARED");
    assert_eq!(ev1001.triggers[0].plays[0].weight, 2);
    assert_eq!(ev1001.triggers[0].plays[0].move_target_point, None);
    assert_eq!(ev1001.triggers[0].plays[1].talk_event_id, "EV_BTL_ONLY");
    assert_eq!(
        ev1001.triggers[0].plays[1].move_target_point.as_deref(),
        Some("Point_A")
    );
    assert_eq!(
        ev1001.triggers[1].condition_kind,
        "eBtlEventCondition::TurnNum"
    );
    assert_eq!(ev1001.triggers[1].parameters, vec![3, 99]);
    assert_eq!(
        ev1001.triggers[1].play_condition.as_deref(),
        Some("!{flag:42}")
    );
    assert_eq!(ev1001.triggers[1].plays.len(), 1);
    assert_eq!(ev1001.triggers[1].plays[0].talk_event_id, "EV_BTL_MISSING");

    let ev2002 = db
        .battle_event(2002)
        .expect("query battle_event 2002")
        .expect("battle_event 2002 exists");
    assert_eq!(ev2002.triggers.len(), 1);
    assert_eq!(ev2002.triggers[0].play_condition, None);
    assert!(ev2002.triggers[0].plays.is_empty());
    assert!(
        db.battle_event(99999)
            .expect("missing battle_event")
            .is_none()
    );

    // 2. Common battle events: multiple rows sharing the same `condition_kind`.
    let all_break = db
        .battle_common_events_by_condition("eBtlEventCondition::AllBreak")
        .expect("query common events by AllBreak");
    assert_eq!(all_break.len(), 2);
    assert_eq!(all_break[0].row_key, "Common_Break_A");
    assert_eq!(all_break[0].triggers.len(), 2);
    assert_eq!(all_break[0].triggers[0].plays[0].talk_event_id, "EV_SHARED");
    assert_eq!(all_break[0].triggers[1].parameters, vec![2]);
    assert_eq!(all_break[1].row_key, "Common_Break_B");
    assert_eq!(all_break[1].triggers.len(), 1);

    let cmn_a = db
        .battle_common_event("Common_Break_A")
        .expect("query Common_Break_A")
        .expect("Common_Break_A exists");
    assert_eq!(cmn_a.condition_kind, "eBtlEventCondition::AllBreak");

    // 3. Chat events: composite parent table provenance, canonical path + `_raw`, order & text.
    let chat_main = db
        .chat_event("CHAT_MAIN")
        .expect("query CHAT_MAIN")
        .expect("CHAT_MAIN exists");
    assert_eq!(
        chat_main.source_table_path,
        "/Game/Datatable/Chat/Event/DT_ChatEventData"
    );
    assert_eq!(chat_main.title_ns.as_deref(), Some("ST_MockChatTitle"));
    assert_eq!(chat_main.title_key.as_deref(), Some("T_MAIN"));
    assert_eq!(chat_main.title_ja.as_deref(), Some("星降る夜の会話"));
    assert_eq!(chat_main.title_en.as_deref(), Some("Starry Night Chat"));
    assert_eq!(chat_main.title_zh.as_deref(), Some("星夜闲谈"));
    assert_eq!(
        chat_main.talk_table_path.as_deref(),
        Some("/Game/Datatable/Chat/Text/DT_MockChat_Main")
    );
    assert_eq!(chat_main.talk_table_path_raw, None);
    assert_eq!(chat_main.cue_sheet.as_deref(), Some("VO_MOCK_01"));
    assert!(chat_main.is_register_list);
    assert!(chat_main.is_header_visible);
    assert!(!chat_main.is_mysidia_ladar);
    assert_eq!(chat_main.required_units, vec![1001]);
    assert_eq!(chat_main.on_flags, vec![31]);

    // Lines preserve JSON key order (`Row_Z` -> `Row_A` -> `Row_M`), normalize `Speaker="None"` /
    // empty `Voice` to NULL, and keep untranslated en/zh as NULL.
    assert_eq!(chat_main.lines.len(), 3);
    assert_eq!(chat_main.lines[0].row_key, "Row_Z");
    assert_eq!(chat_main.lines[0].ord, 0);
    assert_eq!(chat_main.lines[0].speaker.as_deref(), Some("勇者"));
    assert_eq!(chat_main.lines[0].voice.as_deref(), Some("VO_LINE_01"));
    assert_eq!(
        chat_main.lines[0].text_zh.as_deref(),
        Some("第一句合成台词。")
    );

    assert_eq!(chat_main.lines[1].row_key, "Row_A");
    assert_eq!(chat_main.lines[1].ord, 1);
    assert_eq!(chat_main.lines[1].speaker, None);
    assert_eq!(chat_main.lines[1].voice, None);
    assert_eq!(
        chat_main.lines[1].text_en.as_deref(),
        Some("Second synthetic line.")
    );

    assert_eq!(chat_main.lines[2].row_key, "Row_M");
    assert_eq!(chat_main.lines[2].ord, 2);
    assert_eq!(chat_main.lines[2].voice, None);
    assert_eq!(
        chat_main.lines[2].text_ja.as_deref(),
        Some("未翻訳のカタカナ台詞")
    );
    assert_eq!(
        chat_main.lines[2].text_en, None,
        "untranslated en must be NULL"
    );
    assert_eq!(
        chat_main.lines[2].text_zh, None,
        "untranslated zh must be NULL"
    );

    // Case-mismatched subtable reference canonicalizes via `asset.package_name` and preserves `_raw`.
    let chat_sub = db
        .chat_event("CHAT_SUB_CASE")
        .expect("query CHAT_SUB_CASE")
        .expect("CHAT_SUB_CASE exists");
    assert_eq!(
        chat_sub.source_table_path,
        "/Game/Datatable/Chat/Event/DT_ChatEventData_Sub"
    );
    assert_eq!(chat_sub.title_ja.as_deref(), Some("カタカナ未翻訳タイトル"));
    assert_eq!(chat_sub.title_en, None);
    assert_eq!(chat_sub.title_zh, None);
    assert_eq!(
        chat_sub.talk_table_path.as_deref(),
        Some("/Game/Datatable/Chat/Text/DT_MockChat_Sub")
    );
    assert_eq!(
        chat_sub.talk_table_path_raw.as_deref(),
        Some("/Game/Datatable/Chat/Text/dt_mockchat_sub")
    );
    assert_eq!(chat_sub.cue_sheet, None);
    assert!(chat_sub.is_mysidia_ladar);
    assert_eq!(chat_sub.lines.len(), 1);
    assert_eq!(
        chat_sub.lines[0].text_ja.as_deref(),
        Some("内联测试台词テスト")
    );
    assert_eq!(chat_sub.lines[0].text_en, None);
    assert_eq!(chat_sub.lines[0].text_zh, None);

    // Direct CDT row (not in any parent table) with missing dialogue table.
    let chat_missing = db
        .chat_event("CHAT_MISSING_TBL")
        .expect("query CHAT_MISSING_TBL")
        .expect("CHAT_MISSING_TBL exists");
    assert_eq!(
        chat_missing.source_table_path,
        "/Game/Datatable/Chat/Event/CDT_ChatEventData"
    );
    assert_eq!(
        chat_missing.title_ja.as_deref(),
        Some("インライン専用タイトル")
    );
    assert_eq!(chat_missing.title_en, None);
    assert_eq!(chat_missing.title_zh, None);
    assert_eq!(
        chat_missing.talk_table_path.as_deref(),
        Some("/Game/Datatable/Chat/Text/DT_DoesNotExist")
    );
    assert_eq!(chat_missing.talk_table_path_raw, None);
    assert_eq!(chat_missing.cue_sheet, None);
    assert!(chat_missing.lines.is_empty());

    // Unreferenced ChatRowData table is still imported.
    let unref_lines = db
        .chat_lines("/Game/Datatable/Chat/Text/DT_MockChat_Unref")
        .expect("query unreferenced chat_line table");
    assert_eq!(unref_lines.len(), 1);
    assert_eq!(unref_lines[0].text_ns, None);
    assert_eq!(unref_lines[0].text_ja, None);

    // Untranslated companion tables record both `same_as_ja_*` (`CHAT_SUB_CASE`) and
    // `missing_in_locres` (`CHAT_MISSING_TBL` inline title) entries.
    let untrans_ev_zh = db
        .untranslated_chat_events("zh-Hans")
        .expect("untranslated_chat_events zh-Hans");
    assert_eq!(untrans_ev_zh.len(), 2);
    assert_eq!(untrans_ev_zh[0].key, "CHAT_MISSING_TBL");
    assert_eq!(untrans_ev_zh[0].field, "title");
    assert_eq!(untrans_ev_zh[0].value, "インライン専用タイトル");
    assert_eq!(untrans_ev_zh[1].key, "CHAT_SUB_CASE");
    assert_eq!(untrans_ev_zh[1].field, "title");
    assert_eq!(untrans_ev_zh[1].value, "カタカナ未翻訳タイトル");

    let ev_untrans_all = db
        .chat_event_untranslated_fields("CHAT_SUB_CASE")
        .expect("chat_event_untranslated_fields");
    assert_eq!(ev_untrans_all.len(), 2);
    let inline_ev_untrans = db
        .chat_event_untranslated_fields("CHAT_MISSING_TBL")
        .expect("chat_event_untranslated_fields inline");
    assert_eq!(inline_ev_untrans.len(), 2);

    let untrans_line_en = db
        .untranslated_chat_lines("en")
        .expect("untranslated_chat_lines en");
    assert_eq!(untrans_line_en.len(), 2);
    assert_eq!(
        untrans_line_en[0].key,
        (
            "/Game/Datatable/Chat/Text/DT_MockChat_Main".to_owned(),
            "Row_M".to_owned()
        )
    );
    assert_eq!(
        untrans_line_en[1].key,
        (
            "/Game/Datatable/Chat/Text/DT_MockChat_Sub".to_owned(),
            "Sub_01".to_owned()
        )
    );
    assert_eq!(untrans_line_en[1].value, "内联测试台词テスト");
    let line_untrans_all = db
        .chat_line_untranslated_fields("/Game/Datatable/Chat/Text/DT_MockChat_Main", "Row_M")
        .expect("chat_line_untranslated_fields");
    assert_eq!(line_untrans_all.len(), 2);
    let inline_line_untrans = db
        .chat_line_untranslated_fields("/Game/Datatable/Chat/Text/DT_MockChat_Sub", "Sub_01")
        .expect("chat_line_untranslated_fields inline");
    assert_eq!(inline_line_untrans.len(), 2);

    // 4. Quest board subtables: `-1` placeholders filtered out cleanly.
    let conds = db
        .quest_board_conditions("Quest_Real")
        .expect("quest_board_conditions Quest_Real");
    assert_eq!(conds.len(), 2);
    assert_eq!(conds[0].ord, 0);
    assert_eq!(conds[0].condition_id, Some(55));
    assert_eq!(conds[0].delivery_quantity, Some(3));
    assert_eq!(conds[0].destinations.len(), 1);
    assert_eq!(conds[0].destinations[0].destination_id, 3001);
    assert_eq!(conds[1].ord, 1);
    assert_eq!(conds[1].condition_id, Some(88));
    assert_eq!(conds[1].delivery_quantity, None);
    assert!(conds[1].destinations.is_empty());

    assert!(
        db.quest_board_conditions("Quest_Placeholder")
            .expect("placeholder quest has no conditions")
            .is_empty()
    );

    let qb_events = db
        .quest_board_events("Quest_Real")
        .expect("quest_board_events Quest_Real");
    let qb_event_ids: Vec<&str> = qb_events.iter().map(|e| e.talk_event_id.as_str()).collect();
    assert_eq!(
        qb_event_ids,
        vec!["EV_SHARED", "EV_QB_ONLY", "EV_QB_MISSING"]
    );

    // 5. Reverse lookup by `talk_event_id`.
    let sources = db
        .talk_event_play_sources("EV_SHARED")
        .expect("talk_event_play_sources EV_SHARED");
    assert_eq!(sources.battle_events.len(), 1);
    assert_eq!(sources.battle_events[0].battle_event_id, 1001);
    assert_eq!(sources.battle_events[0].row_key, "Row_Boss01");
    assert_eq!(sources.battle_common_events.len(), 1);
    assert_eq!(sources.battle_common_events[0].row_key, "Common_Break_A");
    assert_eq!(sources.quest_board_events.len(), 1);
    assert_eq!(
        sources.quest_board_events[0].quest_board_row_key,
        "Quest_Real"
    );

    let empty_sources = db
        .talk_event_play_sources("EV_NOBODY_PLAYS_THIS")
        .expect("talk_event_play_sources unused");
    assert!(empty_sources.battle_events.is_empty());
    assert!(empty_sources.battle_common_events.is_empty());
    assert!(empty_sources.quest_board_events.is_empty());

    // 6. Build issues recorded in Simplified Chinese with consistent `dangling_*` / `duplicate_*` kinds.
    let event_issues: Vec<_> = db
        .build_issues()
        .expect("read build_issues")
        .into_iter()
        .filter(|i| i.stage == "events")
        .collect();
    assert!(
        event_issues.iter().any(|i| {
            i.kind == "dangling_talk_event"
                && i.subject == "battle_event:1001"
                && i.detail.contains("EV_BTL_MISSING")
                && i.detail.contains("不存在于 talk_event 表")
        }),
        "missing battle_event dangling_talk_event issue: {event_issues:?}"
    );
    assert!(
        event_issues.iter().any(|i| {
            i.kind == "duplicate_battle_event_id"
                && i.subject == "battle_event:1001"
                && i.detail.contains("重复的战斗事件编号")
        }),
        "missing duplicate_battle_event_id issue: {event_issues:?}"
    );
    assert!(
        event_issues.iter().any(|i| {
            i.kind == "dangling_talk_event"
                && i.subject == "battle_common_event:Common_Break_A"
                && i.detail.contains("EV_CMN_MISSING")
                && i.detail.contains("不存在于 talk_event 表")
        }),
        "missing battle_common_event dangling_talk_event issue: {event_issues:?}"
    );
    assert!(
        event_issues.iter().any(|i| {
            i.kind == "dangling_chat_table"
                && i.subject == "chat_event:CHAT_MISSING_TBL"
                && i.detail.contains("DT_DoesNotExist")
                && i.detail.contains("台词表")
        }),
        "missing dangling_chat_table issue: {event_issues:?}"
    );
    assert!(
        event_issues.iter().any(|i| {
            i.kind == "dangling_talk_event"
                && i.subject == "quest_board:Quest_Real"
                && i.detail.contains("EV_QB_MISSING")
                && i.detail.contains("不存在于 talk_event 表")
        }),
        "missing quest_board dangling_talk_event issue: {event_issues:?}"
    );
}

#[test]
fn all_events_queries_use_indexes_without_full_table_scans() {
    let dir = tempfile::tempdir().expect("create temp fixture dir");
    let inputs = create_synthetic_events_fixture(dir.path());
    let test_db = build_temp_db(
        "events-idx",
        inputs,
        Some(vec![
            Stage::Text,
            Stage::Datatable,
            Stage::Assets,
            Stage::Links,
            Stage::Events,
        ]),
    )
    .expect("build synthetic events db");
    let db = test_db.db();

    assert_db_uses_index(db, sql::BATTLE_EVENT_BY_ID, params![1001_i64], EVENT_TABLES);
    assert_db_uses_index(
        db,
        sql::BATTLE_EVENT_TRIGGERS_BY_EVENT,
        params![1001_i64],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::BATTLE_EVENT_PLAYS_BY_EVENT,
        params![1001_i64],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::BATTLE_COMMON_EVENT_BY_ROW_KEY,
        params!["Common_Break_A"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::BATTLE_COMMON_EVENTS_BY_CONDITION,
        params!["eBtlEventCondition::AllBreak"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::BATTLE_COMMON_EVENT_TRIGGERS_BY_KEY,
        params!["Common_Break_A"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::BATTLE_COMMON_EVENT_PLAYS_BY_KEY,
        params!["Common_Break_A"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::CHAT_EVENT_BY_ID,
        params!["CHAT_MAIN"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::CHAT_LINES_BY_TABLE,
        params!["/Game/Datatable/Chat/Text/DT_MockChat_Main"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::TALK_EVENT_BATTLE_SOURCES,
        params!["EV_SHARED"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::TALK_EVENT_COMMON_BATTLE_SOURCES,
        params!["EV_SHARED"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::TALK_EVENT_QUEST_BOARD_SOURCES,
        params!["EV_SHARED"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::QUEST_BOARD_CONDITIONS_BY_KEY,
        params!["Quest_Real"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::QUEST_BOARD_EVENTS_BY_KEY,
        params!["Quest_Real"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::UNTRANSLATED_CHAT_EVENTS_BY_LANG,
        params!["zh-Hans"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::CHAT_EVENT_UNTRANSLATED_BY_ID,
        params!["CHAT_SUB_CASE"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::UNTRANSLATED_CHAT_LINES_BY_LANG,
        params!["en"],
        EVENT_TABLES,
    );
    assert_db_uses_index(
        db,
        sql::CHAT_LINE_UNTRANSLATED_BY_KEY,
        params!["/Game/Datatable/Chat/Text/DT_MockChat_Main", "Row_M"],
        EVENT_TABLES,
    );
}

#[test]
fn events_stage_builds_byte_for_byte_reproducibly() {
    let work = tempfile::tempdir().expect("create work dir");
    let root_a = work.path().join("alpha_dir");
    let root_b = work.path().join("beta_different_dir_name");
    let inputs_a = create_synthetic_events_fixture(&root_a);
    let inputs_b = create_synthetic_events_fixture(&root_b);

    let db_a = work.path().join("out_a/ffr.sqlite");
    let db_b = work.path().join("out_b/other.sqlite");

    let rep_a = build(&BuildOptions {
        inputs: inputs_a,
        output: db_a.clone(),
        stages: Some(vec![
            Stage::Text,
            Stage::Datatable,
            Stage::Assets,
            Stage::Links,
            Stage::Events,
        ]),
        game_build_id: Some("synthetic-events".to_owned()),
        threads: Some(1),
    })
    .expect("build A");
    let rep_b = build(&BuildOptions {
        inputs: inputs_b,
        output: db_b.clone(),
        stages: Some(vec![
            Stage::Text,
            Stage::Datatable,
            Stage::Assets,
            Stage::Links,
            Stage::Events,
        ]),
        game_build_id: Some("synthetic-events".to_owned()),
        threads: Some(4),
    })
    .expect("build B");

    assert_eq!(rep_a.file_sha256, rep_b.file_sha256);
    assert_eq!(rep_a.content_sha256, rep_b.content_sha256);
    assert_eq!(
        fs::read(&db_a).expect("read db A"),
        fs::read(&db_b).expect("read db B")
    );
}

#[test]
fn events_stage_skips_missing_subpasses_gracefully() {
    let dir = tempfile::tempdir().expect("create temp fixture dir");
    let export = dir.path().join("export");
    write_file(
        &export,
        "FFRS/Content/Datatable/Event/BattleEvent/DT_BtlCmnEventDataBundle.json",
        r#"[{
  "Type": "DataTable",
  "Name": "DT_BtlCmnEventDataBundle",
  "Package": "/Game/Datatable/Event/BattleEvent/DT_BtlCmnEventDataBundle",
  "Properties": {
    "RowStruct": { "ObjectName": "Class'BTL_EVENT_CMN_DATA_BUNDLE'", "ObjectPath": "/Script/mucha" }
  },
  "Rows": {
    "OnlyCommon": {
      "eventCondition": "eBtlEventCondition::Break",
      "eventDataList": [
        {
          "ParameterList": [],
          "playSetting": {
            "Condition": "!{flag:1}",
            "EventList": [
              {
                "EventId": "EV_ONLY",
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

    let test_db = build_temp_db(
        "events-partial",
        BuildInputs {
            export: Some(export),
            ..BuildInputs::default()
        },
        Some(vec![Stage::Events]),
    )
    .expect("build partial events db");

    let stage_rep = test_db
        .report()
        .stages
        .iter()
        .find(|s| s.stage == "events")
        .expect("events stage report");
    assert_eq!(stage_rep.status, StageStatus::Ok);
    assert_eq!(stage_rep.rows, 3);
    assert!(
        test_db
            .db()
            .battle_common_event("OnlyCommon")
            .expect("query OnlyCommon")
            .is_some()
    );
    assert!(
        test_db.db().build_issues().expect("issues").is_empty(),
        "when talk_event is empty, standalone events stage must not emit false dangling_talk_event issues"
    );
}

#[test]
fn corrupt_chat_json_records_parse_error_and_links_recognizes_chat_events() {
    let dir = tempfile::tempdir().expect("create temp fixture dir");
    let inputs = create_synthetic_events_fixture(dir.path());

    // 1. Add a synthetic level with three event triggers:
    //    - `EV_SHARED` (exists in talk_event)
    //    - `CHAT_MAIN` (exists in CDT_ChatEventData / chat_event -> NOT a dangling_talk_event!)
    //    - `EV_TRULY_MISSING` (in neither -> dangling_talk_event mentioning both tables)
    let maps_dir = dir.path().join("maps");
    write_file(
        &maps_dir,
        "MockChatTown_EV.json",
        r#"{
  "schemaVersion": 1,
  "level": {
    "name": "MockChatTown_EV",
    "outputFile": "MockChatTown_EV.json",
    "path": "FFRS/Content/Map/MockChatTown_EV.umap",
    "packagePath": "/Game/Map/MockChatTown_EV",
    "sublevelType": "EV",
    "persistentLevel": "MockChatTown_PL",
    "persistentLevels": ["MockChatTown_PL"],
    "mapId": 3001,
    "mapIds": [3001],
    "mapRowKey": "MockChatTown",
    "mapType": "eMapType::Town",
    "streamingLevels": [],
    "actorCount": 0,
    "gameActorCount": 0,
    "engineActorCount": 0
  },
  "actors": [],
  "summary": {
    "mapUnits": [],
    "treasureBoxes": [],
    "eventTriggers": [
      {
        "actorName": "BP_TalkTrig",
        "label": null,
        "class": "/Game/BP/Map/BP_EventTrigger.BP_EventTrigger_C",
        "uniqueId": 1,
        "interactType": null,
        "visibleCondition": null,
        "flagCondition": null,
        "interactEventId": "EV_SHARED",
        "events": [],
        "boxExtent": null,
        "location": { "x": 0.0, "y": 0.0, "z": 0.0 }
      },
      {
        "actorName": "BP_ChatTrig",
        "label": null,
        "class": "/Game/BP/Map/BP_ChatTrigger.BP_ChatTrigger_C",
        "uniqueId": 2,
        "interactType": null,
        "visibleCondition": null,
        "flagCondition": null,
        "interactEventId": "CHAT_MAIN",
        "events": [],
        "boxExtent": null,
        "location": { "x": 10.0, "y": 0.0, "z": 0.0 }
      },
      {
        "actorName": "BP_MissingTrig",
        "label": null,
        "class": "/Game/BP/Map/BP_EventTrigger.BP_EventTrigger_C",
        "uniqueId": 3,
        "interactType": null,
        "visibleCondition": null,
        "flagCondition": null,
        "interactEventId": "EV_TRULY_MISSING",
        "events": [],
        "boxExtent": null,
        "location": { "x": 20.0, "y": 0.0, "z": 0.0 }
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
}"#,
    );
    write_file(
        &maps_dir,
        "_graph.json",
        r#"{"schemaVersion":1,"maps":{},"shopsByMap":{},"shopToMaps":{},"unmappedLevels":[]}"#,
    );

    let full_inputs = BuildInputs {
        export: inputs.export,
        inventory: inputs.inventory,
        maps: Some(maps_dir),
        ..BuildInputs::default()
    };
    let test_db = build_temp_db(
        "events-corrupt-and-chat-links",
        full_inputs,
        Some(vec![
            Stage::Text,
            Stage::Datatable,
            Stage::Assets,
            Stage::Levels,
            Stage::Links,
            Stage::Events,
        ]),
    )
    .expect("build db with chat level triggers");
    let db = test_db.db();
    let issues = db.build_issues().expect("read build_issues");

    // Verify `links` did NOT flag `CHAT_MAIN` as `dangling_talk_event`, and DID flag
    // `EV_TRULY_MISSING` mentioning both `talk_event` and `chat_event`.
    let links_dangling: Vec<_> = issues
        .iter()
        .filter(|i| i.stage == "links" && i.kind == "dangling_talk_event")
        .collect();
    assert_eq!(links_dangling.len(), 1, "links_dangling={links_dangling:?}");
    assert!(links_dangling[0].detail.contains("EV_TRULY_MISSING"));
    assert!(
        links_dangling[0]
            .detail
            .contains("不存在于 talk_event 和 chat_event 表"),
        "unexpected detail: {}",
        links_dangling[0].detail
    );

    // 2. Verify both syntactically broken JSON and invalid DataTable schema inside `Chat/` record
    //    `events:parse_error` without leaking host paths and still import valid chat events.
    let raw_dir = tempfile::tempdir().expect("create raw corrupt json tempdir");
    let raw_inputs = create_synthetic_events_fixture(raw_dir.path());
    write_file(
        raw_inputs.export.as_ref().expect("export dir"),
        "FFRS/Content/Datatable/Chat/Text/DT_Broken_Syntax.json",
        "{ not valid json !!!",
    );
    write_file(
        raw_inputs.export.as_ref().expect("export dir"),
        "FFRS/Content/Datatable/Chat/Text/DT_Broken_Schema.json",
        r#"[{"Type":"DataTable","Name":"DT_Broken_Schema","Rows":"not-an-object"}]"#,
    );
    let raw_db = build_temp_db(
        "events-raw-corrupt-json",
        raw_inputs,
        Some(vec![Stage::Events]),
    )
    .expect("events stage continues past broken chat json files");
    let raw_host = raw_dir.path().to_string_lossy().into_owned();
    let raw_parse_issues: Vec<_> = raw_db
        .db()
        .build_issues()
        .expect("read raw build_issues")
        .into_iter()
        .filter(|i| i.stage == "events" && i.kind == "parse_error")
        .collect();
    assert_eq!(
        raw_parse_issues.len(),
        2,
        "raw_parse_issues={raw_parse_issues:?}"
    );
    let subjects: Vec<&str> = raw_parse_issues
        .iter()
        .map(|i| i.subject.as_str())
        .collect();
    assert!(subjects.contains(&"export/FFRS/Content/Datatable/Chat/Text/DT_Broken_Schema.json"));
    assert!(subjects.contains(&"export/FFRS/Content/Datatable/Chat/Text/DT_Broken_Syntax.json"));
    for issue in &raw_parse_issues {
        assert!(
            !issue.detail.contains(&raw_host),
            "parse_error detail leaked host path: {}",
            issue.detail
        );
    }
    assert!(
        raw_db
            .db()
            .chat_event("CHAT_MAIN")
            .expect("query CHAT_MAIN")
            .is_some()
    );
}
