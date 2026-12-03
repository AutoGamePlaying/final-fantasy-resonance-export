//! Battle events (`DT_BtlEventDataBundle`, `DT_BtlCmnEventDataBundle`), chat events (ATC,
//! `CDT_ChatEventData` + `ChatRowData` dialogue tables), and quest board condition/event details
//! (`Quest/CDT_QuestBoardData`).
//!
//! Provides typed Rust models and parsers over exported CUE4Parse DataTable JSONs.

use std::fs;
use std::path::Path;

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use crate::datatable::DataTable;
use crate::error::{DataError, Result};
use crate::ftext::{FTextValue, parse_ftext};
use crate::world::normalize_ue_asset_path;

/// Relative path of per-battle-group battle events under `FFRS/Content/Datatable/`.
pub const BATTLE_EVENT_BUNDLE_TABLE: &str = "Event/BattleEvent/DT_BtlEventDataBundle";

/// Canonical UE package path of `DT_BtlEventDataBundle`.
pub const BATTLE_EVENT_BUNDLE_PACKAGE: &str =
    "/Game/Datatable/Event/BattleEvent/DT_BtlEventDataBundle";

/// Expected UE `RowStruct` of `DT_BtlEventDataBundle`.
pub const BATTLE_EVENT_BUNDLE_ROW_STRUCT: &str = "BTL_EVENT_DATA_BUNDLE";

/// Relative path of global common battle events under `FFRS/Content/Datatable/`.
pub const BATTLE_COMMON_EVENT_BUNDLE_TABLE: &str = "Event/BattleEvent/DT_BtlCmnEventDataBundle";

/// Canonical UE package path of `DT_BtlCmnEventDataBundle`.
pub const BATTLE_COMMON_EVENT_BUNDLE_PACKAGE: &str =
    "/Game/Datatable/Event/BattleEvent/DT_BtlCmnEventDataBundle";

/// Expected UE `RowStruct` of `DT_BtlCmnEventDataBundle`.
pub const BATTLE_COMMON_EVENT_BUNDLE_ROW_STRUCT: &str = "BTL_EVENT_CMN_DATA_BUNDLE";

/// Relative path of composite chat event table under `FFRS/Content/Datatable/`.
pub const CHAT_EVENT_DATA_TABLE: &str = "Chat/Event/CDT_ChatEventData";

/// Canonical UE package path of `CDT_ChatEventData`.
pub const CHAT_EVENT_DATA_PACKAGE: &str = "/Game/Datatable/Chat/Event/CDT_ChatEventData";

/// Expected UE `RowStruct` of `CDT_ChatEventData` and its parent subtables.
pub const CHAT_EVENT_ROW_STRUCT: &str = "ChatEventData";

/// Expected UE `RowStruct` of chat dialogue tables under `Chat/`.
pub const CHAT_LINE_ROW_STRUCT: &str = "ChatRowData";

/// Relative path of the quest board composite table under `FFRS/Content/Datatable/`.
pub const QUEST_BOARD_DATA_TABLE: &str = "Quest/CDT_QuestBoardData";

/// Expected UE `RowStruct` of `Quest/CDT_QuestBoardData`.
pub const QUEST_BOARD_ROW_STRUCT: &str = "Quest_BaseMenu_Data";

/// Screen fade settings attached to a battle event playback entry (`FadeInfo`).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleEventFadeInfo {
    pub is_enabled: bool,
    pub time: f64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub color_tag: Option<String>,
}

/// One candidate talk event inside a battle event trigger's `playSetting.EventList[]`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleEventPlayEntry {
    /// Target talk event ID (typically referencing `talk_event.id`).
    pub talk_event_id: String,
    pub weight: i64,
    /// UE enum value from `MoveInfo.MoveType`, if non-empty and not `"None"`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub move_type: Option<String>,
    /// Target movement point from `MoveInfo.MoveTargetPoint`, if set.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub move_target_point: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub fade_info: Option<BattleEventFadeInfo>,
}

/// One trigger rule (`eventDataList[]`) inside a battle event or battle common event.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleEventTrigger {
    /// UE trigger condition enum (e.g. `"eBtlEventCondition::BattleBegin"`).
    pub condition_kind: String,
    /// Numeric trigger parameters (`ParameterList[]`, e.g. turn number or unit ID).
    #[serde(default)]
    pub parameters: Vec<i64>,
    /// Optional flag/progress playback condition (`playSetting.Condition`), `None` when empty or `"None"`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub play_condition: Option<String>,
    #[serde(default)]
    pub events: Vec<BattleEventPlayEntry>,
}

/// One per-battle-group event bundle from `Event/BattleEvent/DT_BtlEventDataBundle`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleEvent {
    /// Game battle event ID (`EventId`), referenced by `battle_group.battle_event_id`.
    pub id: i64,
    pub row_key: String,
    /// Canonical UE package path of the source DataTable.
    pub source_table_path: String,
    #[serde(default)]
    pub triggers: Vec<BattleEventTrigger>,
}

/// One global common battle event bundle from `Event/BattleEvent/DT_BtlCmnEventDataBundle`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleCommonEvent {
    pub row_key: String,
    /// Top-level UE trigger condition enum (`eventCondition`).
    pub condition_kind: String,
    /// Canonical UE package path of the source DataTable.
    pub source_table_path: String,
    #[serde(default)]
    pub triggers: Vec<BattleEventTrigger>,
}

/// One Active Time Chat / field chat event definition from `Chat/Event/CDT_ChatEventData`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ChatEvent {
    /// Row key in `CDT_ChatEventData` (e.g. `"ATC01"`, `"Nawatobi_030"`, `"Pinger_Far"`).
    pub id: String,
    /// Canonical UE package path of the owning subtable (e.g. `/Game/Datatable/Chat/Event/DT_ChatEventData`).
    pub source_table_path: String,
    /// Raw parsed `Title` `FText`.
    pub title: FTextValue,
    /// Canonical UE package path of the `ChatRowData` dialogue table (`TalkDataTable.AssetPathName`),
    /// stripped of `.AssetName`, or `None` when unset.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub talk_table_path: Option<String>,
    /// Original normalized UE package path when canonicalization changed its casing/spelling;
    /// `None` when identical or unresolved.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub talk_table_path_raw: Option<String>,
    /// Voice cue sheet name (`CueSheetName`), or `None` when empty / `"None"`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cue_sheet: Option<String>,
    pub is_register_list: bool,
    pub is_header_visible: bool,
    pub is_header_key_guide_hide: bool,
    pub is_header_anim_skip: bool,
    pub is_typewriter_effect_skip: bool,
    pub is_mysidia_ladar: bool,
    /// Required party unit IDs (`RequiredUnitList[]`, referencing `unit.id`).
    #[serde(default)]
    pub required_units: Vec<i64>,
    /// Flag IDs set when played (`OnFlagList[]`).
    #[serde(default)]
    pub on_flags: Vec<i64>,
}

/// One dialogue line row from a `ChatRowData` table (`Chat/Text/*`, `Chat/NawatobiText/*`,
/// `Chat/PingerText/*`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ChatLine {
    /// Canonical UE package path of the owning `ChatRowData` table.
    pub table_path: String,
    /// Row key within the `ChatRowData` table.
    pub row_key: String,
    /// 0-based order of this row preserving original JSON key order.
    pub ord: usize,
    /// Speaker label, or `None` when empty or `"None"`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub speaker: Option<String>,
    /// UE speaker emotion enum (`ETalkSpeakerEmotion::*`).
    pub emotion: String,
    /// Raw parsed `ContentText` `FText`.
    pub content: FTextValue,
    /// Resolved localization namespace (from `StringTable` or inline `FText`), if present.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub text_ns: Option<String>,
    /// Localization key (from `StringTable` or inline `FText`), if present.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub text_key: Option<String>,
    /// Voice cue name, or `None` when empty or `"None"`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub voice: Option<String>,
}

/// One non-placeholder destination inside `ClearConditionList[].DestinationList.DestinationKeyList[]`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QuestBoardDestination {
    pub destination_type: String,
    pub destination_id: i64,
}

/// One non-placeholder clear condition entry from `Quest/CDT_QuestBoardData.ClearConditionList[]`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QuestBoardClearConditionDetail {
    /// Target ID (`ID`), `None` when `-1`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub condition_id: Option<i64>,
    /// Required count (`DeliveryQuantity`), `None` when `-1`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub delivery_quantity: Option<i64>,
    /// Valid destinations with `DestinationId >= 0`.
    #[serde(default)]
    pub destinations: Vec<QuestBoardDestination>,
}

/// Unpacked clear conditions and event references from one row of `Quest/CDT_QuestBoardData`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QuestBoardDetails {
    pub row_key: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub quest_id: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub quest_board_id: Option<i64>,
    #[serde(default)]
    pub clear_conditions: Vec<QuestBoardClearConditionDetail>,
    #[serde(default)]
    pub event_ids: Vec<String>,
}

/// Extract ordered parent DataTable UE package paths from a `CompositeDataTable` JSON file's
/// `Properties.ParentTables[]`.
pub fn extract_composite_parent_tables(path: impl AsRef<Path>) -> Result<Vec<String>> {
    let path = path.as_ref();
    let raw = fs::read_to_string(path).map_err(|source| DataError::Io {
        kind: "复合数据表",
        path: path.to_path_buf(),
        source,
    })?;
    let parsed: Value = serde_json::from_str(&raw).map_err(|source| DataError::Json {
        kind: "复合数据表",
        path: path.to_path_buf(),
        source,
    })?;
    let mut parents = Vec::new();
    let Some(first) = parsed.as_array().and_then(|arr| arr.first()) else {
        return Ok(parents);
    };
    let Some(list) = first
        .get("Properties")
        .and_then(Value::as_object)
        .and_then(|props| props.get("ParentTables"))
        .and_then(Value::as_array)
    else {
        return Ok(parents);
    };
    for item in list {
        if let Some(raw_path) = item
            .as_object()
            .and_then(|obj| obj.get("ObjectPath"))
            .and_then(Value::as_str)
            && let Some(normalized) = normalize_ue_asset_path(raw_path)
        {
            parents.push(normalized);
        }
    }
    Ok(parents)
}

/// Parse one row of `Event/BattleEvent/DT_BtlEventDataBundle` into a [`BattleEvent`].
pub fn parse_battle_event_row(
    row_key: &str,
    raw_row: &Value,
    source_table_path: &str,
    source_label: &str,
) -> Result<BattleEvent> {
    let row_prefix = format!("Rows.{row_key}");
    let row = expect_object_val(raw_row, source_label, &row_prefix)?;
    let id = row.get("EventId").and_then(Value::as_i64).ok_or_else(|| {
        DataError::invalid_schema(source_label, format!("{row_prefix}.EventId"), "不是整数")
    })?;

    let mut triggers = Vec::new();
    if let Some(items) = row.get("eventDataList").and_then(Value::as_array) {
        for (idx, item) in items.iter().enumerate() {
            let item_prefix = format!("{row_prefix}.eventDataList[{idx}]");
            let obj = expect_object_val(item, source_label, &item_prefix)?;
            let condition_kind = obj
                .get("eventCondition")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_owned();
            triggers.push(parse_battle_trigger(
                obj,
                condition_kind,
                source_label,
                &item_prefix,
            )?);
        }
    }

    Ok(BattleEvent {
        id,
        row_key: row_key.to_owned(),
        source_table_path: source_table_path.to_owned(),
        triggers,
    })
}

/// Parse all rows of `DT_BtlEventDataBundle` into [`BattleEvent`] records sorted by `(id, row_key)`.
pub fn parse_battle_events(
    table: &DataTable,
    source_table_path: &str,
    source_label: &str,
) -> Result<Vec<BattleEvent>> {
    expect_row_struct(table, BATTLE_EVENT_BUNDLE_ROW_STRUCT, source_label)?;
    let mut events = Vec::with_capacity(table.rows.len());
    for (row_key, raw_row) in &table.rows {
        events.push(parse_battle_event_row(
            row_key,
            raw_row,
            source_table_path,
            source_label,
        )?);
    }
    events.sort_by(|a, b| a.id.cmp(&b.id).then_with(|| a.row_key.cmp(&b.row_key)));
    Ok(events)
}

/// Parse one row of `Event/BattleEvent/DT_BtlCmnEventDataBundle` into a [`BattleCommonEvent`].
pub fn parse_battle_common_event_row(
    row_key: &str,
    raw_row: &Value,
    source_table_path: &str,
    source_label: &str,
) -> Result<BattleCommonEvent> {
    let row_prefix = format!("Rows.{row_key}");
    let row = expect_object_val(raw_row, source_label, &row_prefix)?;
    let condition_kind = row
        .get("eventCondition")
        .and_then(Value::as_str)
        .unwrap_or_default()
        .to_owned();

    let mut triggers = Vec::new();
    if let Some(items) = row.get("eventDataList").and_then(Value::as_array) {
        for (idx, item) in items.iter().enumerate() {
            let item_prefix = format!("{row_prefix}.eventDataList[{idx}]");
            let obj = expect_object_val(item, source_label, &item_prefix)?;
            let trig_cond = obj
                .get("eventCondition")
                .and_then(Value::as_str)
                .filter(|s| !s.is_empty())
                .map(str::to_owned)
                .unwrap_or_else(|| condition_kind.clone());
            triggers.push(parse_battle_trigger(
                obj,
                trig_cond,
                source_label,
                &item_prefix,
            )?);
        }
    }

    Ok(BattleCommonEvent {
        row_key: row_key.to_owned(),
        condition_kind,
        source_table_path: source_table_path.to_owned(),
        triggers,
    })
}

/// Parse all rows of `DT_BtlCmnEventDataBundle` into [`BattleCommonEvent`] records sorted by `row_key`.
pub fn parse_battle_common_events(
    table: &DataTable,
    source_table_path: &str,
    source_label: &str,
) -> Result<Vec<BattleCommonEvent>> {
    expect_row_struct(table, BATTLE_COMMON_EVENT_BUNDLE_ROW_STRUCT, source_label)?;
    let mut events = Vec::with_capacity(table.rows.len());
    for (row_key, raw_row) in &table.rows {
        events.push(parse_battle_common_event_row(
            row_key,
            raw_row,
            source_table_path,
            source_label,
        )?);
    }
    events.sort_by(|a, b| a.row_key.cmp(&b.row_key));
    Ok(events)
}

/// Parse one row of `Chat/Event/CDT_ChatEventData` (or one of its subtables) into a [`ChatEvent`].
pub fn parse_chat_event_row(
    row_key: &str,
    raw_row: &Value,
    source_table_path: &str,
    source_label: &str,
) -> Result<ChatEvent> {
    let row_prefix = format!("Rows.{row_key}");
    let row = expect_object_val(raw_row, source_label, &row_prefix)?;

    let title = row
        .get("Title")
        .and_then(parse_ftext)
        .unwrap_or(FTextValue::CultureInvariant { value: None });

    let talk_table_path = row
        .get("TalkDataTable")
        .and_then(Value::as_object)
        .and_then(|obj| obj.get("AssetPathName"))
        .and_then(Value::as_str)
        .and_then(normalize_ue_asset_path);

    let cue_sheet = optional_non_none_str(row, "CueSheetName");

    let required_units = parse_i64_array(row.get("RequiredUnitList"));
    let on_flags = parse_i64_array(row.get("OnFlagList"));

    Ok(ChatEvent {
        id: row_key.to_owned(),
        source_table_path: source_table_path.to_owned(),
        title,
        talk_table_path,
        talk_table_path_raw: None,
        cue_sheet,
        is_register_list: optional_bool(row, "IsRegisterList"),
        is_header_visible: optional_bool(row, "IsHeaderVisible"),
        is_header_key_guide_hide: optional_bool(row, "IsHeaderKeyGuideHide"),
        is_header_anim_skip: optional_bool(row, "IsHeaderAnimSkip"),
        is_typewriter_effect_skip: optional_bool(row, "IsTypewriterEffectSkip"),
        is_mysidia_ladar: optional_bool(row, "IsMysidiaLadar"),
        required_units,
        on_flags,
    })
}

/// Parse ordered rows of a `ChatRowData` table into [`ChatLine`] records preserving original
/// JSON row order in `ord`.
pub fn parse_chat_lines_ordered<F>(
    table_path: &str,
    ordered_rows: &[(String, Value)],
    source_label: &str,
    mut resolve_string_table_ns: F,
) -> Result<Vec<ChatLine>>
where
    F: FnMut(&str) -> Option<String>,
{
    let mut lines = Vec::with_capacity(ordered_rows.len());

    for (ord, (row_key, raw_row)) in ordered_rows.iter().enumerate() {
        let row_prefix = format!("Rows.{row_key}");
        let row = expect_object_val(raw_row, source_label, &row_prefix)?;

        let speaker = optional_non_none_str(row, "Speaker");
        let emotion = row
            .get("Emotion")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_owned();
        let voice = optional_non_none_str(row, "Voice");
        let content = row
            .get("ContentText")
            .and_then(parse_ftext)
            .unwrap_or(FTextValue::CultureInvariant { value: None });

        let (text_ns, text_key) = match &content {
            FTextValue::StringTable { table_id, key, .. } => {
                let ns = resolve_string_table_ns(table_id)
                    .or_else(|| fallback_namespace_from_table_id(table_id));
                (ns, Some(key.clone()))
            }
            FTextValue::Inline { namespace, key, .. } => {
                (Some(namespace.clone()), Some(key.clone()))
            }
            FTextValue::CultureInvariant { .. } => (None, None),
        };

        lines.push(ChatLine {
            table_path: table_path.to_owned(),
            row_key: row_key.clone(),
            ord,
            speaker,
            emotion,
            content,
            text_ns,
            text_key,
            voice,
        });
    }

    Ok(lines)
}

/// Parse one row of `Quest/CDT_QuestBoardData` (`Quest_BaseMenu_Data`) into [`QuestBoardDetails`],
/// filtering out placeholder entries whose fields are all `-1` / empty.
pub fn parse_quest_board_details_row(
    row_key: &str,
    raw_row: &Value,
    source_label: &str,
) -> Result<QuestBoardDetails> {
    let row_prefix = format!("Rows.{row_key}");
    let row = expect_object_val(raw_row, source_label, &row_prefix)?;

    let quest_id = row
        .get("QuestId")
        .and_then(Value::as_i64)
        .filter(|&v| v >= 0);
    let quest_board_id = row
        .get("QuestBoardID")
        .and_then(Value::as_i64)
        .filter(|&v| v >= 0);

    let mut clear_conditions = Vec::new();
    if let Some(items) = row.get("ClearConditionList").and_then(Value::as_array) {
        for (idx, item) in items.iter().enumerate() {
            let c_prefix = format!("{row_prefix}.ClearConditionList[{idx}]");
            let obj = expect_object_val(item, source_label, &c_prefix)?;
            let condition_id = obj.get("ID").and_then(Value::as_i64).filter(|&v| v >= 0);
            let delivery_quantity = obj
                .get("DeliveryQuantity")
                .and_then(Value::as_i64)
                .filter(|&v| v >= 0);

            let mut destinations = Vec::new();
            if let Some(dest_keys) = obj
                .get("DestinationList")
                .and_then(Value::as_object)
                .and_then(|dl| dl.get("DestinationKeyList"))
                .and_then(Value::as_array)
            {
                for dest in dest_keys {
                    if let Some(dobj) = dest.as_object()
                        && let Some(dest_id) = dobj.get("DestinationId").and_then(Value::as_i64)
                        && dest_id >= 0
                    {
                        let destination_type = dobj
                            .get("Type")
                            .and_then(Value::as_str)
                            .unwrap_or_default()
                            .to_owned();
                        destinations.push(QuestBoardDestination {
                            destination_type,
                            destination_id: dest_id,
                        });
                    }
                }
            }

            if condition_id.is_none() && delivery_quantity.is_none() && destinations.is_empty() {
                continue;
            }
            clear_conditions.push(QuestBoardClearConditionDetail {
                condition_id,
                delivery_quantity,
                destinations,
            });
        }
    }

    let mut event_ids = Vec::new();
    if let Some(events) = row
        .get("RequestData")
        .and_then(Value::as_object)
        .and_then(|req| req.get("EventList"))
        .and_then(Value::as_array)
    {
        for val in events {
            if let Some(raw_id) = val.as_str() {
                let trimmed = raw_id.trim();
                if !trimmed.is_empty() && !trimmed.eq_ignore_ascii_case("None") {
                    event_ids.push(trimmed.to_owned());
                }
            }
        }
    }

    Ok(QuestBoardDetails {
        row_key: row_key.to_owned(),
        quest_id,
        quest_board_id,
        clear_conditions,
        event_ids,
    })
}

/// Parse all rows of `Quest/CDT_QuestBoardData` into [`QuestBoardDetails`] sorted by `row_key`.
pub fn parse_quest_board_details(
    table: &DataTable,
    source_label: &str,
) -> Result<Vec<QuestBoardDetails>> {
    expect_row_struct(table, QUEST_BOARD_ROW_STRUCT, source_label)?;
    let mut details = Vec::with_capacity(table.rows.len());
    for (row_key, raw_row) in &table.rows {
        details.push(parse_quest_board_details_row(
            row_key,
            raw_row,
            source_label,
        )?);
    }
    details.sort_by(|a, b| a.row_key.cmp(&b.row_key));
    Ok(details)
}

fn parse_battle_trigger(
    obj: &Map<String, Value>,
    condition_kind: String,
    source_label: &str,
    prefix: &str,
) -> Result<BattleEventTrigger> {
    let parameters = parse_i64_array(obj.get("ParameterList"));
    let play_setting = obj.get("playSetting").and_then(Value::as_object);
    let play_condition = play_setting.and_then(|ps| optional_non_none_str(ps, "Condition"));

    let mut events = Vec::new();
    if let Some(raw_events) = play_setting
        .and_then(|ps| ps.get("EventList"))
        .and_then(Value::as_array)
    {
        for (ev_idx, ev_val) in raw_events.iter().enumerate() {
            let ev_prefix = format!("{prefix}.playSetting.EventList[{ev_idx}]");
            let ev_obj = expect_object_val(ev_val, source_label, &ev_prefix)?;
            let Some(talk_event_id) = optional_non_none_str(ev_obj, "EventId") else {
                continue;
            };
            let weight = ev_obj.get("Weight").and_then(Value::as_i64).unwrap_or(1);

            let move_info = ev_obj.get("MoveInfo").and_then(Value::as_object);
            let move_type = move_info.and_then(|mi| optional_non_none_str(mi, "MoveType"));
            let move_target_point = move_info
                .and_then(|mi| mi.get("MoveTargetPoint"))
                .and_then(parse_move_target_point);

            let fade_info =
                ev_obj
                    .get("FadeInfo")
                    .and_then(Value::as_object)
                    .map(|fi| BattleEventFadeInfo {
                        is_enabled: optional_bool(fi, "IsEnabled"),
                        time: fi.get("Time").and_then(Value::as_f64).unwrap_or(0.0),
                        color_tag: fi
                            .get("Color")
                            .and_then(Value::as_object)
                            .and_then(|c| optional_non_none_str(c, "TagName")),
                    });

            events.push(BattleEventPlayEntry {
                talk_event_id,
                weight,
                move_type,
                move_target_point,
                fade_info,
            });
        }
    }

    Ok(BattleEventTrigger {
        condition_kind,
        parameters,
        play_condition,
        events,
    })
}

fn parse_move_target_point(val: &Value) -> Option<String> {
    match val {
        Value::Null => None,
        Value::String(s) => {
            let trimmed = s.trim();
            if trimmed.is_empty() || trimmed.eq_ignore_ascii_case("None") {
                None
            } else {
                Some(trimmed.to_owned())
            }
        }
        Value::Object(obj) => {
            for key in ["ObjectPath", "AssetPathName", "ObjectName", "TagName"] {
                if let Some(s) = optional_non_none_str(obj, key) {
                    return Some(s);
                }
            }
            serde_json::to_string(val).ok()
        }
        other => Some(other.to_string()),
    }
}

fn expect_row_struct(table: &DataTable, expected: &str, source_label: &str) -> Result<()> {
    if table.row_struct != expected {
        return Err(DataError::UnexpectedRowStruct {
            path: source_label.to_owned(),
            expected: expected.to_owned(),
            actual: table.row_struct.clone(),
        });
    }
    Ok(())
}

fn expect_object_val<'a>(
    val: &'a Value,
    source_label: &str,
    prefix: &str,
) -> Result<&'a Map<String, Value>> {
    val.as_object()
        .ok_or_else(|| DataError::invalid_schema(source_label, prefix, "行值不是对象"))
}

fn optional_non_none_str(obj: &Map<String, Value>, field: &str) -> Option<String> {
    obj.get(field)
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty() && !s.eq_ignore_ascii_case("None"))
        .map(str::to_owned)
}

fn optional_bool(obj: &Map<String, Value>, field: &str) -> bool {
    obj.get(field).and_then(Value::as_bool).unwrap_or(false)
}

fn parse_i64_array(raw: Option<&Value>) -> Vec<i64> {
    raw.and_then(Value::as_array)
        .map(|arr| arr.iter().filter_map(Value::as_i64).collect())
        .unwrap_or_default()
}

fn fallback_namespace_from_table_id(table_id: &str) -> Option<String> {
    let trimmed = table_id.trim();
    if trimmed.is_empty() {
        return None;
    }
    if let Some((_, after_dot)) = trimmed.rsplit_once('.')
        && !after_dot.is_empty()
    {
        return Some(after_dot.to_owned());
    }
    trimmed
        .rsplit('/')
        .next()
        .filter(|s| !s.is_empty())
        .map(str::to_owned)
}
