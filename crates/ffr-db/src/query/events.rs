//! Events area (`12_events`) `impl GameDb` read queries.
//!
//! Provides indexed lookups for:
//! - Battle events (`battle_event`, `battle_event_trigger`, `battle_event_play`) and global common
//!   battle events (`battle_common_event`, `battle_common_event_trigger`, `battle_common_event_play`).
//! - Chat events (ATC, `chat_event`) with ordered dialogue lines (`chat_line`) and untranslated
//!   companion queries (`chat_event_untranslated`, `chat_line_untranslated`).
//! - Quest board condition and event subtables (`quest_board_condition`, `quest_board_event`).
//! - Reverse lookup from `talk_event_id` to all battle events, common battle events, and quest
//!   board entries that play it.
//!
//! Every query uses `Connection::prepare_cached` and index-backed predicates verified via
//! `assert_db_uses_index`.

use std::collections::BTreeMap;

use ffr_data::events::{
    BattleCommonEvent, BattleEvent, ChatEvent, ChatLine, QuestBoardDestination,
};
use rusqlite::{Connection, OptionalExtension, params};
use serde::{Deserialize, Serialize};

use crate::db::GameDb;
use crate::error::{DbError, Result};
use crate::query::text::{
    UntranslatedField, query_untranslated_pair_key, query_untranslated_single_key,
};
use crate::record::decode_doc;

/// One playable talk event entry under a battle event trigger (`battle_event_play` /
/// `battle_common_event_play`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleEventPlayItem {
    pub trigger_ord: usize,
    pub play_ord: usize,
    pub talk_event_id: String,
    pub weight: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub move_type: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub move_target_point: Option<String>,
}

/// One trigger rule (`battle_event_trigger` / `battle_common_event_trigger`) together with its
/// ordered candidate playback entries.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleEventTriggerDetail {
    pub trigger_ord: usize,
    pub condition_kind: String,
    #[serde(default)]
    pub parameters: Vec<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub play_condition: Option<String>,
    #[serde(default)]
    pub plays: Vec<BattleEventPlayItem>,
}

/// Full battle event record returned by [`GameDb::battle_event`], including all triggers and
/// playback entries.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleEventDetail {
    pub id: i64,
    pub row_key: String,
    pub source_table_path: String,
    #[serde(default)]
    pub triggers: Vec<BattleEventTriggerDetail>,
    pub event: BattleEvent,
}

/// Full global common battle event record returned by [`GameDb::battle_common_event`] or
/// [`GameDb::battle_common_events_by_condition`].
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleCommonEventDetail {
    pub row_key: String,
    pub condition_kind: String,
    pub source_table_path: String,
    #[serde(default)]
    pub triggers: Vec<BattleEventTriggerDetail>,
    pub event: BattleCommonEvent,
}

/// One chat dialogue line row (`chat_line`) with resolved multilingual text columns.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolvedChatLine {
    pub table_path: String,
    pub row_key: String,
    pub ord: usize,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub speaker: Option<String>,
    pub emotion: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub text_ns: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub text_key: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub text_ja: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub text_en: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub text_zh: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub voice: Option<String>,
    pub line: ChatLine,
}

/// Full chat event (ATC) record returned by [`GameDb::chat_event`], including its ordered lines.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ChatEventDetail {
    pub id: String,
    pub source_table_path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub title_ns: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub title_key: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub title_ja: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub title_en: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub title_zh: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub talk_table_path: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub talk_table_path_raw: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cue_sheet: Option<String>,
    pub is_register_list: bool,
    pub is_header_visible: bool,
    pub is_header_key_guide_hide: bool,
    pub is_header_anim_skip: bool,
    pub is_typewriter_effect_skip: bool,
    pub is_mysidia_ladar: bool,
    #[serde(default)]
    pub required_units: Vec<i64>,
    #[serde(default)]
    pub on_flags: Vec<i64>,
    #[serde(default)]
    pub lines: Vec<ResolvedChatLine>,
    pub event: ChatEvent,
}

/// Reverse reference from a `talk_event_id` to a `battle_event` trigger playback entry.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleEventPlayRef {
    pub battle_event_id: i64,
    pub row_key: String,
    pub source_table_path: String,
    pub trigger_ord: usize,
    pub condition_kind: String,
    #[serde(default)]
    pub parameters: Vec<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub play_condition: Option<String>,
    pub play_ord: usize,
    pub weight: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub move_type: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub move_target_point: Option<String>,
}

/// Reverse reference from a `talk_event_id` to a `battle_common_event` trigger playback entry.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BattleCommonEventPlayRef {
    pub row_key: String,
    pub source_table_path: String,
    pub trigger_ord: usize,
    pub condition_kind: String,
    #[serde(default)]
    pub parameters: Vec<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub play_condition: Option<String>,
    pub play_ord: usize,
    pub weight: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub move_type: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub move_target_point: Option<String>,
}

/// One event reference from `quest_board_event`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QuestBoardEventRef {
    pub quest_board_row_key: String,
    pub ord: usize,
    pub talk_event_id: String,
}

/// One unpacked clear condition row from `quest_board_condition`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QuestBoardConditionRow {
    pub quest_board_row_key: String,
    pub ord: usize,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub condition_id: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub delivery_quantity: Option<i64>,
    #[serde(default)]
    pub destinations: Vec<QuestBoardDestination>,
}

/// Aggregated reverse-lookup result returned by [`GameDb::talk_event_play_sources`]: every battle
/// event, common battle event, and quest board entry that plays a given `talk_event_id`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TalkEventPlaySources {
    pub talk_event_id: String,
    #[serde(default)]
    pub battle_events: Vec<BattleEventPlayRef>,
    #[serde(default)]
    pub battle_common_events: Vec<BattleCommonEventPlayRef>,
    #[serde(default)]
    pub quest_board_events: Vec<QuestBoardEventRef>,
}

/// Exposed SQL statements executed by `12_events` queries so integration tests can verify every
/// query plan with `assert_db_uses_index`.
pub mod sql {
    pub const BATTLE_EVENT_BY_ID: &str = "\
        SELECT id, row_key, source_table_path, doc \
        FROM battle_event \
        WHERE id = ?1";

    pub const BATTLE_EVENT_TRIGGERS_BY_EVENT: &str = "\
        SELECT trigger_ord, condition_kind, parameters, play_condition \
        FROM battle_event_trigger \
        WHERE battle_event_id = ?1 \
        ORDER BY trigger_ord";

    pub const BATTLE_EVENT_PLAYS_BY_EVENT: &str = "\
        SELECT trigger_ord, play_ord, talk_event_id, weight, move_type, move_target_point \
        FROM battle_event_play \
        WHERE battle_event_id = ?1 \
        ORDER BY trigger_ord, play_ord";

    pub const BATTLE_COMMON_EVENT_BY_ROW_KEY: &str = "\
        SELECT row_key, condition_kind, source_table_path, doc \
        FROM battle_common_event \
        WHERE row_key = ?1";

    pub const BATTLE_COMMON_EVENTS_BY_CONDITION: &str = "\
        SELECT row_key, condition_kind, source_table_path, doc \
        FROM battle_common_event \
        WHERE condition_kind = ?1 \
        ORDER BY row_key";

    pub const BATTLE_COMMON_EVENT_TRIGGERS_BY_KEY: &str = "\
        SELECT trigger_ord, condition_kind, parameters, play_condition \
        FROM battle_common_event_trigger \
        WHERE common_event_row_key = ?1 \
        ORDER BY trigger_ord";

    pub const BATTLE_COMMON_EVENT_PLAYS_BY_KEY: &str = "\
        SELECT trigger_ord, play_ord, talk_event_id, weight, move_type, move_target_point \
        FROM battle_common_event_play \
        WHERE common_event_row_key = ?1 \
        ORDER BY trigger_ord, play_ord";

    pub const CHAT_EVENT_BY_ID: &str = "\
        SELECT \
            id, source_table_path, \
            title_ns, title_key, title_ja, title_en, title_zh, \
            talk_table_path, talk_table_path_raw, cue_sheet, \
            is_register_list, is_header_visible, is_header_key_guide_hide, \
            is_header_anim_skip, is_typewriter_effect_skip, is_mysidia_ladar, \
            required_units, on_flags, doc \
        FROM chat_event \
        WHERE id = ?1";

    pub const CHAT_LINES_BY_TABLE: &str = "\
        SELECT \
            table_path, row, ord, speaker, emotion, \
            text_ns, text_key, text_ja, text_en, text_zh, voice, doc \
        FROM chat_line \
        WHERE table_path = ?1 \
        ORDER BY ord";

    pub const TALK_EVENT_BATTLE_SOURCES: &str = "\
        SELECT \
            p.battle_event_id, e.row_key, e.source_table_path, \
            p.trigger_ord, t.condition_kind, t.parameters, t.play_condition, \
            p.play_ord, p.weight, p.move_type, p.move_target_point \
        FROM battle_event_play p \
        CROSS JOIN battle_event_trigger t \
            ON t.battle_event_id = p.battle_event_id AND t.trigger_ord = p.trigger_ord \
        CROSS JOIN battle_event e \
            ON e.id = p.battle_event_id \
        WHERE p.talk_event_id = ?1 \
        ORDER BY p.battle_event_id, p.trigger_ord, p.play_ord";

    pub const TALK_EVENT_COMMON_BATTLE_SOURCES: &str = "\
        SELECT \
            p.common_event_row_key, e.source_table_path, \
            p.trigger_ord, t.condition_kind, t.parameters, t.play_condition, \
            p.play_ord, p.weight, p.move_type, p.move_target_point \
        FROM battle_common_event_play p \
        CROSS JOIN battle_common_event_trigger t \
            ON t.common_event_row_key = p.common_event_row_key AND t.trigger_ord = p.trigger_ord \
        CROSS JOIN battle_common_event e \
            ON e.row_key = p.common_event_row_key \
        WHERE p.talk_event_id = ?1 \
        ORDER BY p.common_event_row_key, p.trigger_ord, p.play_ord";

    pub const TALK_EVENT_QUEST_BOARD_SOURCES: &str = "\
        SELECT quest_board_row_key, ord, talk_event_id \
        FROM quest_board_event \
        WHERE talk_event_id = ?1 \
        ORDER BY quest_board_row_key, ord";

    pub const QUEST_BOARD_CONDITIONS_BY_KEY: &str = "\
        SELECT quest_board_row_key, ord, condition_id, delivery_quantity, destinations \
        FROM quest_board_condition \
        WHERE quest_board_row_key = ?1 \
        ORDER BY ord";

    pub const QUEST_BOARD_EVENTS_BY_KEY: &str = "\
        SELECT quest_board_row_key, ord, talk_event_id \
        FROM quest_board_event \
        WHERE quest_board_row_key = ?1 \
        ORDER BY ord";

    pub const UNTRANSLATED_CHAT_EVENTS_BY_LANG: &str = "\
        SELECT chat_event_id, field, lang, text_ns, text_key, value \
        FROM chat_event_untranslated \
        WHERE lang = ?1 \
        ORDER BY chat_event_id, field";

    pub const CHAT_EVENT_UNTRANSLATED_BY_ID: &str = "\
        SELECT chat_event_id, field, lang, text_ns, text_key, value \
        FROM chat_event_untranslated \
        WHERE chat_event_id = ?1 \
        ORDER BY field, lang";

    pub const UNTRANSLATED_CHAT_LINES_BY_LANG: &str = "\
        SELECT table_path, row, field, lang, text_ns, text_key, value \
        FROM chat_line_untranslated \
        WHERE lang = ?1 \
        ORDER BY table_path, row, field";

    pub const CHAT_LINE_UNTRANSLATED_BY_KEY: &str = "\
        SELECT table_path, row, field, lang, text_ns, text_key, value \
        FROM chat_line_untranslated \
        WHERE table_path = ?1 AND row = ?2 \
        ORDER BY field, lang";
}

impl GameDb {
    /// Fetch a battle event by `EventId`, together with all ordered triggers and playable events.
    pub fn battle_event(&self, event_id: i64) -> Result<Option<BattleEventDetail>> {
        self.with_conn(|conn| {
            let mut stmt = conn
                .prepare_cached(sql::BATTLE_EVENT_BY_ID)
                .map_err(|err| DbError::sqlite("准备按编号查询 battle_event", err))?;
            let header: Option<(i64, String, String, String)> = stmt
                .query_row([event_id], |row| {
                    Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?))
                })
                .optional()
                .map_err(|err| DbError::sqlite(format!("查询 battle_event {event_id}"), err))?;

            let Some((id, row_key, source_table_path, raw_doc)) = header else {
                return Ok(None);
            };
            let event: BattleEvent = decode_doc("battle_event", id, &raw_doc)?;
            let triggers = load_battle_event_triggers(conn, id)?;
            Ok(Some(BattleEventDetail {
                id,
                row_key,
                source_table_path,
                triggers,
                event,
            }))
        })
    }

    /// Fetch a global common battle event by `row_key`, including all triggers and playable events.
    pub fn battle_common_event(&self, row_key: &str) -> Result<Option<BattleCommonEventDetail>> {
        self.with_conn(|conn| {
            let mut stmt = conn
                .prepare_cached(sql::BATTLE_COMMON_EVENT_BY_ROW_KEY)
                .map_err(|err| DbError::sqlite("准备按行名查询 battle_common_event", err))?;
            let header: Option<(String, String, String, String)> = stmt
                .query_row([row_key], |row| {
                    Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?))
                })
                .optional()
                .map_err(|err| {
                    DbError::sqlite(format!("查询 battle_common_event {row_key}"), err)
                })?;

            let Some((rk, condition_kind, source_table_path, raw_doc)) = header else {
                return Ok(None);
            };
            let event: BattleCommonEvent = decode_doc("battle_common_event", &rk, &raw_doc)?;
            let triggers = load_battle_common_event_triggers(conn, &rk)?;
            Ok(Some(BattleCommonEventDetail {
                row_key: rk,
                condition_kind,
                source_table_path,
                triggers,
                event,
            }))
        })
    }

    /// Fetch all global common battle events matching a trigger `condition_kind` (e.g.
    /// `"eBtlEventCondition::AllBreak"`), ordered by `row_key`.
    pub fn battle_common_events_by_condition(
        &self,
        condition_kind: &str,
    ) -> Result<Vec<BattleCommonEventDetail>> {
        self.with_conn(|conn| {
            let mut headers = Vec::new();
            {
                let mut stmt = conn
                    .prepare_cached(sql::BATTLE_COMMON_EVENTS_BY_CONDITION)
                    .map_err(|err| DbError::sqlite("准备按条件查询 battle_common_event", err))?;
                let mut rows = stmt.query([condition_kind]).map_err(|err| {
                    DbError::sqlite(
                        format!("按条件查询 battle_common_event {condition_kind}"),
                        err,
                    )
                })?;
                while let Some(row) = rows
                    .next()
                    .map_err(|err| DbError::sqlite("迭代 battle_common_event", err))?
                {
                    headers.push((
                        row.get::<_, String>(0)
                            .map_err(|err| DbError::sqlite("读取 row_key", err))?,
                        row.get::<_, String>(1)
                            .map_err(|err| DbError::sqlite("读取 condition_kind", err))?,
                        row.get::<_, String>(2)
                            .map_err(|err| DbError::sqlite("读取 source_table_path", err))?,
                        row.get::<_, String>(3)
                            .map_err(|err| DbError::sqlite("读取 doc", err))?,
                    ));
                }
            }

            let mut out = Vec::with_capacity(headers.len());
            for (rk, cond, source_table_path, raw_doc) in headers {
                let event: BattleCommonEvent = decode_doc("battle_common_event", &rk, &raw_doc)?;
                let triggers = load_battle_common_event_triggers(conn, &rk)?;
                out.push(BattleCommonEventDetail {
                    row_key: rk,
                    condition_kind: cond,
                    source_table_path,
                    triggers,
                    event,
                });
            }
            Ok(out)
        })
    }

    /// Fetch a chat event (ATC) by its row key `id`, together with its ordered dialogue lines.
    pub fn chat_event(&self, id: &str) -> Result<Option<ChatEventDetail>> {
        self.with_conn(|conn| {
            let mut stmt = conn
                .prepare_cached(sql::CHAT_EVENT_BY_ID)
                .map_err(|err| DbError::sqlite("准备按行名查询 chat_event", err))?;
            let found = stmt
                .query_row([id], |row| {
                    Ok(ChatEventRowRaw {
                        id: row.get(0)?,
                        source_table_path: row.get(1)?,
                        title_ns: row.get(2)?,
                        title_key: row.get(3)?,
                        title_ja: row.get(4)?,
                        title_en: row.get(5)?,
                        title_zh: row.get(6)?,
                        talk_table_path: row.get(7)?,
                        talk_table_path_raw: row.get(8)?,
                        cue_sheet: row.get(9)?,
                        is_register_list: row.get::<_, i64>(10)? != 0,
                        is_header_visible: row.get::<_, i64>(11)? != 0,
                        is_header_key_guide_hide: row.get::<_, i64>(12)? != 0,
                        is_header_anim_skip: row.get::<_, i64>(13)? != 0,
                        is_typewriter_effect_skip: row.get::<_, i64>(14)? != 0,
                        is_mysidia_ladar: row.get::<_, i64>(15)? != 0,
                        required_units_json: row.get(16)?,
                        on_flags_json: row.get(17)?,
                        doc: row.get(18)?,
                    })
                })
                .optional()
                .map_err(|err| DbError::sqlite(format!("查询 chat_event {id}"), err))?;

            let Some(raw) = found else {
                return Ok(None);
            };
            let required_units: Vec<i64> = decode_doc(
                "chat_event.required_units",
                &raw.id,
                &raw.required_units_json,
            )?;
            let on_flags: Vec<i64> =
                decode_doc("chat_event.on_flags", &raw.id, &raw.on_flags_json)?;
            let event: ChatEvent = decode_doc("chat_event", &raw.id, &raw.doc)?;
            let lines = match raw.talk_table_path.as_deref() {
                Some(path) => load_chat_lines_by_table(conn, path)?,
                None => Vec::new(),
            };

            Ok(Some(ChatEventDetail {
                id: raw.id,
                source_table_path: raw.source_table_path,
                title_ns: raw.title_ns,
                title_key: raw.title_key,
                title_ja: raw.title_ja,
                title_en: raw.title_en,
                title_zh: raw.title_zh,
                talk_table_path: raw.talk_table_path,
                talk_table_path_raw: raw.talk_table_path_raw,
                cue_sheet: raw.cue_sheet,
                is_register_list: raw.is_register_list,
                is_header_visible: raw.is_header_visible,
                is_header_key_guide_hide: raw.is_header_key_guide_hide,
                is_header_anim_skip: raw.is_header_anim_skip,
                is_typewriter_effect_skip: raw.is_typewriter_effect_skip,
                is_mysidia_ladar: raw.is_mysidia_ladar,
                required_units,
                on_flags,
                lines,
                event,
            }))
        })
    }

    /// Fetch ordered chat dialogue lines (`chat_line`) for a canonical UE `table_path`.
    pub fn chat_lines(&self, table_path: &str) -> Result<Vec<ResolvedChatLine>> {
        self.with_conn(|conn| load_chat_lines_by_table(conn, table_path))
    }

    /// Reverse-lookup which battle events, common battle events, and quest board entries play
    /// `talk_event_id`.
    pub fn talk_event_play_sources(&self, talk_event_id: &str) -> Result<TalkEventPlaySources> {
        self.with_conn(|conn| {
            let battle_events = load_talk_event_battle_sources(conn, talk_event_id)?;
            let battle_common_events = load_talk_event_common_battle_sources(conn, talk_event_id)?;
            let quest_board_events = load_talk_event_quest_board_sources(conn, talk_event_id)?;
            Ok(TalkEventPlaySources {
                talk_event_id: talk_event_id.to_owned(),
                battle_events,
                battle_common_events,
                quest_board_events,
            })
        })
    }

    /// Fetch unpacked clear conditions (`quest_board_condition`) for a `quest_board` row key.
    pub fn quest_board_conditions(
        &self,
        quest_board_row_key: &str,
    ) -> Result<Vec<QuestBoardConditionRow>> {
        self.with_conn(|conn| {
            let mut stmt = conn
                .prepare_cached(sql::QUEST_BOARD_CONDITIONS_BY_KEY)
                .map_err(|err| DbError::sqlite("准备查询 quest_board_condition", err))?;
            let mut rows = stmt.query([quest_board_row_key]).map_err(|err| {
                DbError::sqlite(
                    format!("查询 quest_board_condition {quest_board_row_key}"),
                    err,
                )
            })?;
            let mut out = Vec::new();
            while let Some(row) = rows
                .next()
                .map_err(|err| DbError::sqlite("迭代 quest_board_condition", err))?
            {
                let row_key: String = row
                    .get(0)
                    .map_err(|err| DbError::sqlite("读取 quest_board_row_key", err))?;
                let ord_i64: i64 = row.get(1).map_err(|err| DbError::sqlite("读取 ord", err))?;
                let condition_id: Option<i64> = row
                    .get(2)
                    .map_err(|err| DbError::sqlite("读取 condition_id", err))?;
                let delivery_quantity: Option<i64> = row
                    .get(3)
                    .map_err(|err| DbError::sqlite("读取 delivery_quantity", err))?;
                let dest_json: String = row
                    .get(4)
                    .map_err(|err| DbError::sqlite("读取 destinations", err))?;
                let destinations: Vec<QuestBoardDestination> =
                    decode_doc("quest_board_condition.destinations", &row_key, &dest_json)?;
                out.push(QuestBoardConditionRow {
                    quest_board_row_key: row_key,
                    ord: usize::try_from(ord_i64).unwrap_or(0),
                    condition_id,
                    delivery_quantity,
                    destinations,
                });
            }
            Ok(out)
        })
    }

    /// Fetch linked talk event references (`quest_board_event`) for a `quest_board` row key.
    pub fn quest_board_events(&self, quest_board_row_key: &str) -> Result<Vec<QuestBoardEventRef>> {
        self.with_conn(|conn| {
            let mut stmt = conn
                .prepare_cached(sql::QUEST_BOARD_EVENTS_BY_KEY)
                .map_err(|err| DbError::sqlite("准备查询 quest_board_event", err))?;
            let mut rows = stmt.query([quest_board_row_key]).map_err(|err| {
                DbError::sqlite(format!("查询 quest_board_event {quest_board_row_key}"), err)
            })?;
            let mut out = Vec::new();
            while let Some(row) = rows
                .next()
                .map_err(|err| DbError::sqlite("迭代 quest_board_event", err))?
            {
                let ord_i64: i64 = row.get(1).map_err(|err| DbError::sqlite("读取 ord", err))?;
                out.push(QuestBoardEventRef {
                    quest_board_row_key: row
                        .get(0)
                        .map_err(|err| DbError::sqlite("读取 quest_board_row_key", err))?,
                    ord: usize::try_from(ord_i64).unwrap_or(0),
                    talk_event_id: row
                        .get(2)
                        .map_err(|err| DbError::sqlite("读取 talk_event_id", err))?,
                });
            }
            Ok(out)
        })
    }

    /// Return all untranslated `chat_event` fields for `lang`, ordered by `(chat_event_id, field)`.
    pub fn untranslated_chat_events(&self, lang: &str) -> Result<Vec<UntranslatedField<String>>> {
        self.with_conn(|conn| {
            query_untranslated_single_key(
                conn,
                "chat_event_untranslated",
                sql::UNTRANSLATED_CHAT_EVENTS_BY_LANG,
                [lang],
            )
        })
    }

    /// Return all untranslated fields for one `chat_event` ID, ordered by `(field, lang)`.
    pub fn chat_event_untranslated_fields(
        &self,
        chat_event_id: &str,
    ) -> Result<Vec<UntranslatedField<String>>> {
        self.with_conn(|conn| {
            query_untranslated_single_key(
                conn,
                "chat_event_untranslated",
                sql::CHAT_EVENT_UNTRANSLATED_BY_ID,
                [chat_event_id],
            )
        })
    }

    /// Return all untranslated `chat_line` fields for `lang`, ordered by `(table_path, row, field)`.
    pub fn untranslated_chat_lines(
        &self,
        lang: &str,
    ) -> Result<Vec<UntranslatedField<(String, String)>>> {
        self.with_conn(|conn| {
            query_untranslated_pair_key(
                conn,
                "chat_line_untranslated",
                sql::UNTRANSLATED_CHAT_LINES_BY_LANG,
                [lang],
            )
        })
    }

    /// Return all untranslated fields for one `chat_line` `(table_path, row)`, ordered by
    /// `(field, lang)`.
    pub fn chat_line_untranslated_fields(
        &self,
        table_path: &str,
        row: &str,
    ) -> Result<Vec<UntranslatedField<(String, String)>>> {
        self.with_conn(|conn| {
            query_untranslated_pair_key(
                conn,
                "chat_line_untranslated",
                sql::CHAT_LINE_UNTRANSLATED_BY_KEY,
                params![table_path, row],
            )
        })
    }
}

struct ChatEventRowRaw {
    id: String,
    source_table_path: String,
    title_ns: Option<String>,
    title_key: Option<String>,
    title_ja: Option<String>,
    title_en: Option<String>,
    title_zh: Option<String>,
    talk_table_path: Option<String>,
    talk_table_path_raw: Option<String>,
    cue_sheet: Option<String>,
    is_register_list: bool,
    is_header_visible: bool,
    is_header_key_guide_hide: bool,
    is_header_anim_skip: bool,
    is_typewriter_effect_skip: bool,
    is_mysidia_ladar: bool,
    required_units_json: String,
    on_flags_json: String,
    doc: String,
}

fn load_battle_event_triggers(
    conn: &Connection,
    battle_event_id: i64,
) -> Result<Vec<BattleEventTriggerDetail>> {
    let mut plays_by_trig: BTreeMap<usize, Vec<BattleEventPlayItem>> = BTreeMap::new();
    {
        let mut play_stmt = conn
            .prepare_cached(sql::BATTLE_EVENT_PLAYS_BY_EVENT)
            .map_err(|err| DbError::sqlite("准备查询 battle_event_play", err))?;
        let mut rows = play_stmt
            .query([battle_event_id])
            .map_err(|err| DbError::sqlite("查询 battle_event_play", err))?;
        while let Some(row) = rows
            .next()
            .map_err(|err| DbError::sqlite("迭代 battle_event_play", err))?
        {
            let trig_ord = usize::try_from(
                row.get::<_, i64>(0)
                    .map_err(|err| DbError::sqlite("读取 trigger_ord", err))?,
            )
            .unwrap_or(0);
            let play_ord = usize::try_from(
                row.get::<_, i64>(1)
                    .map_err(|err| DbError::sqlite("读取 play_ord", err))?,
            )
            .unwrap_or(0);
            plays_by_trig
                .entry(trig_ord)
                .or_default()
                .push(BattleEventPlayItem {
                    trigger_ord: trig_ord,
                    play_ord,
                    talk_event_id: row
                        .get(2)
                        .map_err(|err| DbError::sqlite("读取 talk_event_id", err))?,
                    weight: row
                        .get(3)
                        .map_err(|err| DbError::sqlite("读取 weight", err))?,
                    move_type: row
                        .get(4)
                        .map_err(|err| DbError::sqlite("读取 move_type", err))?,
                    move_target_point: row
                        .get(5)
                        .map_err(|err| DbError::sqlite("读取 move_target_point", err))?,
                });
        }
    }

    let mut trig_stmt = conn
        .prepare_cached(sql::BATTLE_EVENT_TRIGGERS_BY_EVENT)
        .map_err(|err| DbError::sqlite("准备查询 battle_event_trigger", err))?;
    let mut rows = trig_stmt
        .query([battle_event_id])
        .map_err(|err| DbError::sqlite("查询 battle_event_trigger", err))?;
    let mut triggers = Vec::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代 battle_event_trigger", err))?
    {
        let trig_ord = usize::try_from(
            row.get::<_, i64>(0)
                .map_err(|err| DbError::sqlite("读取 trigger_ord", err))?,
        )
        .unwrap_or(0);
        let condition_kind: String = row
            .get(1)
            .map_err(|err| DbError::sqlite("读取 condition_kind", err))?;
        let params_json: String = row
            .get(2)
            .map_err(|err| DbError::sqlite("读取 parameters", err))?;
        let play_condition: Option<String> = row
            .get(3)
            .map_err(|err| DbError::sqlite("读取 play_condition", err))?;
        let parameters: Vec<i64> = decode_doc(
            "battle_event_trigger.parameters",
            format!("{battle_event_id}:{trig_ord}"),
            &params_json,
        )?;
        let plays = plays_by_trig.remove(&trig_ord).unwrap_or_default();
        triggers.push(BattleEventTriggerDetail {
            trigger_ord: trig_ord,
            condition_kind,
            parameters,
            play_condition,
            plays,
        });
    }
    Ok(triggers)
}

fn load_battle_common_event_triggers(
    conn: &Connection,
    row_key: &str,
) -> Result<Vec<BattleEventTriggerDetail>> {
    let mut plays_by_trig: BTreeMap<usize, Vec<BattleEventPlayItem>> = BTreeMap::new();
    {
        let mut play_stmt = conn
            .prepare_cached(sql::BATTLE_COMMON_EVENT_PLAYS_BY_KEY)
            .map_err(|err| DbError::sqlite("准备查询 battle_common_event_play", err))?;
        let mut rows = play_stmt
            .query([row_key])
            .map_err(|err| DbError::sqlite("查询 battle_common_event_play", err))?;
        while let Some(row) = rows
            .next()
            .map_err(|err| DbError::sqlite("迭代 battle_common_event_play", err))?
        {
            let trig_ord = usize::try_from(
                row.get::<_, i64>(0)
                    .map_err(|err| DbError::sqlite("读取 trigger_ord", err))?,
            )
            .unwrap_or(0);
            let play_ord = usize::try_from(
                row.get::<_, i64>(1)
                    .map_err(|err| DbError::sqlite("读取 play_ord", err))?,
            )
            .unwrap_or(0);
            plays_by_trig
                .entry(trig_ord)
                .or_default()
                .push(BattleEventPlayItem {
                    trigger_ord: trig_ord,
                    play_ord,
                    talk_event_id: row
                        .get(2)
                        .map_err(|err| DbError::sqlite("读取 talk_event_id", err))?,
                    weight: row
                        .get(3)
                        .map_err(|err| DbError::sqlite("读取 weight", err))?,
                    move_type: row
                        .get(4)
                        .map_err(|err| DbError::sqlite("读取 move_type", err))?,
                    move_target_point: row
                        .get(5)
                        .map_err(|err| DbError::sqlite("读取 move_target_point", err))?,
                });
        }
    }

    let mut trig_stmt = conn
        .prepare_cached(sql::BATTLE_COMMON_EVENT_TRIGGERS_BY_KEY)
        .map_err(|err| DbError::sqlite("准备查询 battle_common_event_trigger", err))?;
    let mut rows = trig_stmt
        .query([row_key])
        .map_err(|err| DbError::sqlite("查询 battle_common_event_trigger", err))?;
    let mut triggers = Vec::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代 battle_common_event_trigger", err))?
    {
        let trig_ord = usize::try_from(
            row.get::<_, i64>(0)
                .map_err(|err| DbError::sqlite("读取 trigger_ord", err))?,
        )
        .unwrap_or(0);
        let condition_kind: String = row
            .get(1)
            .map_err(|err| DbError::sqlite("读取 condition_kind", err))?;
        let params_json: String = row
            .get(2)
            .map_err(|err| DbError::sqlite("读取 parameters", err))?;
        let play_condition: Option<String> = row
            .get(3)
            .map_err(|err| DbError::sqlite("读取 play_condition", err))?;
        let parameters: Vec<i64> = decode_doc(
            "battle_common_event_trigger.parameters",
            format!("{row_key}:{trig_ord}"),
            &params_json,
        )?;
        let plays = plays_by_trig.remove(&trig_ord).unwrap_or_default();
        triggers.push(BattleEventTriggerDetail {
            trigger_ord: trig_ord,
            condition_kind,
            parameters,
            play_condition,
            plays,
        });
    }
    Ok(triggers)
}

fn load_chat_lines_by_table(conn: &Connection, table_path: &str) -> Result<Vec<ResolvedChatLine>> {
    let mut stmt = conn
        .prepare_cached(sql::CHAT_LINES_BY_TABLE)
        .map_err(|err| DbError::sqlite("准备查询 chat_line", err))?;
    let mut rows = stmt
        .query([table_path])
        .map_err(|err| DbError::sqlite(format!("查询 chat_line {table_path}"), err))?;
    let mut out = Vec::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代 chat_line", err))?
    {
        let tp: String = row
            .get(0)
            .map_err(|err| DbError::sqlite("读取 table_path", err))?;
        let row_key: String = row.get(1).map_err(|err| DbError::sqlite("读取 row", err))?;
        let ord_i64: i64 = row.get(2).map_err(|err| DbError::sqlite("读取 ord", err))?;
        let raw_doc: String = row
            .get(11)
            .map_err(|err| DbError::sqlite("读取 doc", err))?;
        let line: ChatLine = decode_doc("chat_line", format!("{tp}:{row_key}"), &raw_doc)?;
        out.push(ResolvedChatLine {
            table_path: tp,
            row_key,
            ord: usize::try_from(ord_i64).unwrap_or(0),
            speaker: row
                .get(3)
                .map_err(|err| DbError::sqlite("读取 speaker", err))?,
            emotion: row
                .get(4)
                .map_err(|err| DbError::sqlite("读取 emotion", err))?,
            text_ns: row
                .get(5)
                .map_err(|err| DbError::sqlite("读取 text_ns", err))?,
            text_key: row
                .get(6)
                .map_err(|err| DbError::sqlite("读取 text_key", err))?,
            text_ja: row
                .get(7)
                .map_err(|err| DbError::sqlite("读取 text_ja", err))?,
            text_en: row
                .get(8)
                .map_err(|err| DbError::sqlite("读取 text_en", err))?,
            text_zh: row
                .get(9)
                .map_err(|err| DbError::sqlite("读取 text_zh", err))?,
            voice: row
                .get(10)
                .map_err(|err| DbError::sqlite("读取 voice", err))?,
            line,
        });
    }
    Ok(out)
}

fn load_talk_event_battle_sources(
    conn: &Connection,
    talk_event_id: &str,
) -> Result<Vec<BattleEventPlayRef>> {
    let mut stmt = conn
        .prepare_cached(sql::TALK_EVENT_BATTLE_SOURCES)
        .map_err(|err| DbError::sqlite("准备反查 battle_event_play", err))?;
    let mut rows = stmt
        .query([talk_event_id])
        .map_err(|err| DbError::sqlite(format!("反查 battle_event_play {talk_event_id}"), err))?;
    let mut out = Vec::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代 battle_event_play 反查结果", err))?
    {
        let battle_event_id: i64 = row
            .get(0)
            .map_err(|err| DbError::sqlite("读取 battle_event_id", err))?;
        let trig_ord = usize::try_from(
            row.get::<_, i64>(3)
                .map_err(|err| DbError::sqlite("读取 trigger_ord", err))?,
        )
        .unwrap_or(0);
        let params_json: String = row
            .get(5)
            .map_err(|err| DbError::sqlite("读取 parameters", err))?;
        let parameters: Vec<i64> = decode_doc(
            "battle_event_trigger.parameters",
            format!("{battle_event_id}:{trig_ord}"),
            &params_json,
        )?;
        let play_ord = usize::try_from(
            row.get::<_, i64>(7)
                .map_err(|err| DbError::sqlite("读取 play_ord", err))?,
        )
        .unwrap_or(0);
        out.push(BattleEventPlayRef {
            battle_event_id,
            row_key: row
                .get(1)
                .map_err(|err| DbError::sqlite("读取 row_key", err))?,
            source_table_path: row
                .get(2)
                .map_err(|err| DbError::sqlite("读取 source_table_path", err))?,
            trigger_ord: trig_ord,
            condition_kind: row
                .get(4)
                .map_err(|err| DbError::sqlite("读取 condition_kind", err))?,
            parameters,
            play_condition: row
                .get(6)
                .map_err(|err| DbError::sqlite("读取 play_condition", err))?,
            play_ord,
            weight: row
                .get(8)
                .map_err(|err| DbError::sqlite("读取 weight", err))?,
            move_type: row
                .get(9)
                .map_err(|err| DbError::sqlite("读取 move_type", err))?,
            move_target_point: row
                .get(10)
                .map_err(|err| DbError::sqlite("读取 move_target_point", err))?,
        });
    }
    Ok(out)
}

fn load_talk_event_common_battle_sources(
    conn: &Connection,
    talk_event_id: &str,
) -> Result<Vec<BattleCommonEventPlayRef>> {
    let mut stmt = conn
        .prepare_cached(sql::TALK_EVENT_COMMON_BATTLE_SOURCES)
        .map_err(|err| DbError::sqlite("准备反查 battle_common_event_play", err))?;
    let mut rows = stmt.query([talk_event_id]).map_err(|err| {
        DbError::sqlite(
            format!("反查 battle_common_event_play {talk_event_id}"),
            err,
        )
    })?;
    let mut out = Vec::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代 battle_common_event_play 反查结果", err))?
    {
        let row_key: String = row
            .get(0)
            .map_err(|err| DbError::sqlite("读取 common_event_row_key", err))?;
        let trig_ord = usize::try_from(
            row.get::<_, i64>(2)
                .map_err(|err| DbError::sqlite("读取 trigger_ord", err))?,
        )
        .unwrap_or(0);
        let params_json: String = row
            .get(4)
            .map_err(|err| DbError::sqlite("读取 parameters", err))?;
        let parameters: Vec<i64> = decode_doc(
            "battle_common_event_trigger.parameters",
            format!("{row_key}:{trig_ord}"),
            &params_json,
        )?;
        let play_ord = usize::try_from(
            row.get::<_, i64>(6)
                .map_err(|err| DbError::sqlite("读取 play_ord", err))?,
        )
        .unwrap_or(0);
        out.push(BattleCommonEventPlayRef {
            row_key,
            source_table_path: row
                .get(1)
                .map_err(|err| DbError::sqlite("读取 source_table_path", err))?,
            trigger_ord: trig_ord,
            condition_kind: row
                .get(3)
                .map_err(|err| DbError::sqlite("读取 condition_kind", err))?,
            parameters,
            play_condition: row
                .get(5)
                .map_err(|err| DbError::sqlite("读取 play_condition", err))?,
            play_ord,
            weight: row
                .get(7)
                .map_err(|err| DbError::sqlite("读取 weight", err))?,
            move_type: row
                .get(8)
                .map_err(|err| DbError::sqlite("读取 move_type", err))?,
            move_target_point: row
                .get(9)
                .map_err(|err| DbError::sqlite("读取 move_target_point", err))?,
        });
    }
    Ok(out)
}

fn load_talk_event_quest_board_sources(
    conn: &Connection,
    talk_event_id: &str,
) -> Result<Vec<QuestBoardEventRef>> {
    let mut stmt = conn
        .prepare_cached(sql::TALK_EVENT_QUEST_BOARD_SOURCES)
        .map_err(|err| DbError::sqlite("准备反查 quest_board_event", err))?;
    let mut rows = stmt
        .query([talk_event_id])
        .map_err(|err| DbError::sqlite(format!("反查 quest_board_event {talk_event_id}"), err))?;
    let mut out = Vec::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("迭代 quest_board_event 反查结果", err))?
    {
        let ord_i64: i64 = row.get(1).map_err(|err| DbError::sqlite("读取 ord", err))?;
        out.push(QuestBoardEventRef {
            quest_board_row_key: row
                .get(0)
                .map_err(|err| DbError::sqlite("读取 quest_board_row_key", err))?,
            ord: usize::try_from(ord_i64).unwrap_or(0),
            talk_event_id: row
                .get(2)
                .map_err(|err| DbError::sqlite("读取 talk_event_id", err))?,
        });
    }
    Ok(out)
}
