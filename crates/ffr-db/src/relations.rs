//! Database relation registry (`db_relation`), build-time coverage statistics, and cross-build
//! relation comparison.
//!
//! Every declared foreign key and implicit cross-table reference in the schema is listed in
//! [`RELATIONS`]. During database build, after all import stages, post-stage finalizers, and
//! secondary indexes are created, [`populate_db_relations`] counts `ref_count` (non-NULL rows
//! matching `condition`) and `hit_count` (rows finding a match in the target table) and writes
//! them deterministically into `db_relation`.

use std::collections::BTreeMap;
use std::path::Path;

use rusqlite::{Connection, OpenFlags, OptionalExtension, params};
use serde::{Deserialize, Serialize};

use crate::error::{DbError, Result};
use crate::schema::META_KEY_SCHEMA_VERSION;

/// Classification of a registered table relation stored in `db_relation.kind`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum RelationKind {
    /// Foreign key explicitly declared in the SQLite table DDL (`FOREIGN KEY` / `REFERENCES`).
    DeclaredFk,
    /// Implicit logical relation joined by matching IDs or canonical UE paths.
    Implicit,
}

impl RelationKind {
    /// Canonical SQLite string stored in `db_relation.kind`.
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::DeclaredFk => "declared_fk",
            Self::Implicit => "implicit",
        }
    }

    /// Parse a stored `db_relation.kind` value.
    pub fn parse(raw: &str) -> Option<Self> {
        match raw {
            "declared_fk" => Some(Self::DeclaredFk),
            "implicit" => Some(Self::Implicit),
            _ => None,
        }
    }
}

/// Static definition of one relation registered in `db_relation`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RelationDef {
    pub from_table: &'static str,
    pub from_columns: &'static str,
    pub to_table: &'static str,
    pub to_columns: &'static str,
    pub kind: RelationKind,
    pub condition: Option<&'static str>,
    pub note: &'static str,
}

/// Alignment key uniquely identifying a relation across builds:
/// `(from_table, from_columns, to_table, to_columns, condition)`.
pub type RelationKey = (String, String, String, String, Option<String>);

/// Persisted row read from `db_relation`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct DbRelationRow {
    pub id: i64,
    pub from_table: String,
    pub from_columns: String,
    pub to_table: String,
    pub to_columns: String,
    pub kind: RelationKind,
    pub condition: Option<String>,
    pub ref_count: u64,
    pub hit_count: u64,
    pub note: String,
}

impl DbRelationRow {
    /// Alignment key `(from_table, from_columns, to_table, to_columns, condition)`.
    pub fn key(&self) -> RelationKey {
        (
            self.from_table.clone(),
            self.from_columns.clone(),
            self.to_table.clone(),
            self.to_columns.clone(),
            self.condition.clone(),
        )
    }

    /// Hit rate in `[0.0, 1.0]`, or `None` when `ref_count == 0`.
    pub fn hit_rate(&self) -> Option<f64> {
        if self.ref_count == 0 {
            None
        } else {
            Some(self.hit_count as f64 / self.ref_count as f64)
        }
    }

    /// Human-readable target display string such as
    /// `level_object.(treasure_data_map_id,treasure_id) -> treasure_box.(map_id,id) [kind = 'treasure_box' AND treasure_match IN ('direct', 'same_map')]`.
    pub fn display_signature(&self) -> String {
        format_relation_signature(
            &self.from_table,
            &self.from_columns,
            &self.to_table,
            &self.to_columns,
            self.condition.as_deref(),
        )
    }
}

/// Coverage change for a relation present in both compared databases whose hit rate changed.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RelationChange {
    pub from_table: String,
    pub from_columns: String,
    pub to_table: String,
    pub to_columns: String,
    pub condition: Option<String>,
    pub old_ref_count: u64,
    pub old_hit_count: u64,
    pub new_ref_count: u64,
    pub new_hit_count: u64,
}

impl RelationChange {
    /// Old hit rate in `[0.0, 1.0]`, or `None` when `old_ref_count == 0`.
    pub fn old_hit_rate(&self) -> Option<f64> {
        if self.old_ref_count == 0 {
            None
        } else {
            Some(self.old_hit_count as f64 / self.old_ref_count as f64)
        }
    }

    /// New hit rate in `[0.0, 1.0]`, or `None` when `new_ref_count == 0`.
    pub fn new_hit_rate(&self) -> Option<f64> {
        if self.new_ref_count == 0 {
            None
        } else {
            Some(self.new_hit_count as f64 / self.new_ref_count as f64)
        }
    }

    /// Human-readable relation signature.
    pub fn display_signature(&self) -> String {
        format_relation_signature(
            &self.from_table,
            &self.from_columns,
            &self.to_table,
            &self.to_columns,
            self.condition.as_deref(),
        )
    }
}

/// Comparison result between an older and a newer database's `db_relation` tables.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RelationComparison {
    pub old_total: usize,
    pub new_total: usize,
    pub unchanged: usize,
    pub regressed: Vec<RelationChange>,
    pub improved: Vec<RelationChange>,
    pub removed: Vec<DbRelationRow>,
    pub added: Vec<DbRelationRow>,
}

impl RelationComparison {
    /// Returns `true` if any relation's hit rate regressed or any old relation is missing in the
    /// newer database.
    pub fn has_failures(&self) -> bool {
        !self.regressed.is_empty() || !self.removed.is_empty()
    }
}

/// Format a relation signature consistently for CLI tables and diff reports.
pub fn format_relation_signature(
    from_table: &str,
    from_columns: &str,
    to_table: &str,
    to_columns: &str,
    condition: Option<&str>,
) -> String {
    let from_part = if from_columns.contains(',') {
        format!("{from_table}.({from_columns})")
    } else {
        format!("{from_table}.{from_columns}")
    };
    let to_part = if to_columns.contains(',') {
        format!("{to_table}.({to_columns})")
    } else {
        format!("{to_table}.{to_columns}")
    };
    match condition {
        Some(cond) => format!("{from_part} -> {to_part} [{cond}]"),
        None => format!("{from_part} -> {to_part}"),
    }
}

const fn fk(
    from_table: &'static str,
    from_columns: &'static str,
    to_table: &'static str,
    to_columns: &'static str,
    note: &'static str,
) -> RelationDef {
    RelationDef {
        from_table,
        from_columns,
        to_table,
        to_columns,
        kind: RelationKind::DeclaredFk,
        condition: None,
        note,
    }
}

const fn imp(
    from_table: &'static str,
    from_columns: &'static str,
    to_table: &'static str,
    to_columns: &'static str,
    note: &'static str,
) -> RelationDef {
    RelationDef {
        from_table,
        from_columns,
        to_table,
        to_columns,
        kind: RelationKind::Implicit,
        condition: None,
        note,
    }
}

const fn imp_cond(
    from_table: &'static str,
    from_columns: &'static str,
    to_table: &'static str,
    to_columns: &'static str,
    condition: &'static str,
    note: &'static str,
) -> RelationDef {
    RelationDef {
        from_table,
        from_columns,
        to_table,
        to_columns,
        kind: RelationKind::Implicit,
        condition: Some(condition),
        note,
    }
}

/// Complete canonical registry of all declared foreign keys and implicit relations in schema v5.
///
/// Ordered by schema area (`01_text` through `12_events`) for deterministic `db_relation.id`
/// assignment.
pub const RELATIONS: &[RelationDef] = &[
    // ---- 01_text ----
    fk(
        "string_table_entry",
        "table_id",
        "string_table",
        "table_id",
        "字符串表条目所属字符串表",
    ),
    imp(
        "text_untranslated",
        "ns,key",
        "text",
        "ns,key",
        "未翻译条目对应的主文本行",
    ),
    imp(
        "text_untranslated",
        "lang",
        "text_language",
        "lang",
        "未翻译条目的语言标签",
    ),
    // ---- 02_datatable ----
    fk("dt_row", "table_id", "dt_table", "id", "数据表行所属数据表"),
    imp(
        "dt_table",
        "path",
        "asset",
        "package_name",
        "数据表对应的资源包（规范路径对齐 asset.package_name）",
    ),
    // ---- 03_battle ----
    imp("unit", "name_ns,name_key", "text", "ns,key", "单位名称文本"),
    imp(
        "unit_resistance",
        "unit_id",
        "unit",
        "id",
        "单位属性抗性所属单位",
    ),
    imp(
        "skill",
        "name_ns,name_key",
        "text",
        "ns,key",
        "技能名称文本",
    ),
    imp(
        "unit_skill",
        "unit_id",
        "unit",
        "id",
        "单位持有/习得技能所属单位",
    ),
    imp(
        "unit_skill",
        "skill_id",
        "skill",
        "id",
        "单位技能引用（缺失为仅存于命中特效表的普攻编号）",
    ),
    imp(
        "command_skill",
        "name_ns,name_key",
        "text",
        "ns,key",
        "指令技能名称文本",
    ),
    imp(
        "command_skill",
        "unit_id",
        "unit",
        "id",
        "指令技能专属角色（缺失为未上线角色）",
    ),
    imp(
        "battle_group",
        "battle_event_id",
        "battle_event",
        "id",
        "战斗组绑定的战斗事件（-1 与 0 已转 NULL）",
    ),
    imp(
        "battle_group_member",
        "group_id",
        "battle_group",
        "id",
        "战斗组成员所属战斗组",
    ),
    imp(
        "battle_group_member",
        "unit_id",
        "unit",
        "id",
        "战斗组成员单位（少量指向未实装/已删单位）",
    ),
    imp(
        "encounter",
        "pool_path",
        "dt_table",
        "path",
        "遭遇池来源数据表",
    ),
    imp(
        "encounter",
        "battle_group_id",
        "battle_group",
        "id",
        "遭遇条目对应的战斗组（极少量悬空引用）",
    ),
    imp("unit_ai", "unit_id", "unit", "id", "单位 AI 配置所属单位"),
    imp(
        "unit_ai",
        "fight_skill_id",
        "skill",
        "id",
        "单位普攻技能（少量为仅存于命中特效表的普攻编号）",
    ),
    imp(
        "enemy_chapter",
        "unit_id",
        "unit",
        "id",
        "敌人章节索引所属单位",
    ),
    imp(
        "enemy_chapter",
        "battle_group_id",
        "battle_group",
        "id",
        "敌人章节索引关联的战斗组",
    ),
    imp(
        "enemy_chapter",
        "chapter_no",
        "chapter",
        "chapter_no",
        "敌人出现章节",
    ),
    imp_cond(
        "enemy_chapter",
        "source_ref",
        "dt_table",
        "path",
        "source != 'trap-treasure-box'",
        "非宝箱来源的敌人章节数据表",
    ),
    imp(
        "unit_untranslated",
        "unit_id",
        "unit",
        "id",
        "单位未翻译伴随表",
    ),
    imp(
        "skill_untranslated",
        "skill_id",
        "skill",
        "id",
        "技能未翻译伴随表",
    ),
    imp(
        "command_skill_untranslated",
        "command_skill_id",
        "command_skill",
        "id",
        "指令技能未翻译伴随表",
    ),
    // ---- 04_world ----
    imp(
        "map",
        "name_ns,name_key",
        "text",
        "ns,key",
        "地图名称文本（极少量为语言包缺失的内联文本）",
    ),
    imp("map", "region_id", "region", "id", "地图所属地区"),
    imp(
        "map",
        "same_map_id",
        "map",
        "id",
        "同地图关联（缺失为开发版地图编号）",
    ),
    imp(
        "map",
        "group_id",
        "map",
        "id",
        "地图分组代表地图（缺失为开发版地图编号）",
    ),
    imp(
        "map",
        "level_name",
        "level",
        "raw_name",
        "地图对应的持久关卡短名",
    ),
    imp_cond(
        "map",
        "island",
        "island",
        "island_type",
        "island != 'eMapIslandType::None'",
        "地图所属岛屿（过滤无所属岛屿的 eMapIslandType::None）",
    ),
    imp(
        "island",
        "name_ns,name_key",
        "text",
        "ns,key",
        "岛屿名称文本",
    ),
    imp_cond(
        "region",
        "island_type",
        "island",
        "island_type",
        "island_type != 'eMapIslandType::None'",
        "地区所属岛屿（过滤 id=-1 占位行的 eMapIslandType::None）",
    ),
    imp(
        "map_release_condition",
        "island_type",
        "island",
        "island_type",
        "大地图解锁条件对应的岛屿",
    ),
    imp(
        "save_point_command",
        "label_ns,label_key",
        "text",
        "ns,key",
        "存档点菜单项标签文本（少量为语言包缺失的内联文本）",
    ),
    imp(
        "save_point_command",
        "item_id",
        "item",
        "id",
        "存档点菜单项消耗道具",
    ),
    imp(
        "teleport_point_target",
        "teleport_id",
        "teleport_point",
        "id",
        "传送目标所属传送点",
    ),
    imp(
        "teleport_point_target",
        "map_id",
        "map",
        "id",
        "传送目标地图（缺失为开发版地图编号）",
    ),
    imp(
        "map_link",
        "from_map",
        "map",
        "id",
        "数据表地图连线起点（缺失为开发版地图编号）",
    ),
    imp(
        "map_link",
        "to_map",
        "map",
        "id",
        "数据表地图连线终点（缺失为开发版地图编号）",
    ),
    imp(
        "treasure_box",
        "map_id",
        "map",
        "id",
        "宝箱所属地图（缺失为开发版地图编号）",
    ),
    imp(
        "treasure_box",
        "item_id",
        "item",
        "id",
        "宝箱内道具（极少量指向不存在的道具编号）",
    ),
    imp(
        "treasure_box",
        "battle_group_id",
        "battle_group",
        "id",
        "陷阱宝箱触发的战斗组（原版存在 1 条悬空引用）",
    ),
    imp(
        "item",
        "name_ns,name_key",
        "text",
        "ns,key",
        "道具名称文本（极少量为语言包缺失的内联文本）",
    ),
    imp(
        "shop",
        "name_ns,name_key",
        "text",
        "ns,key",
        "商店名称文本（DT_ShopList 内联文本不在语言包中）",
    ),
    imp("shop_item", "shop_id", "shop", "id", "商品所属商店"),
    imp(
        "shop_item",
        "item_id",
        "item",
        "id",
        "商店售卖道具（少量指向测试/已删道具）",
    ),
    imp(
        "various_shop_member",
        "various_shop_id",
        "various_shop",
        "id",
        "综合商店成员所属综合商店",
    ),
    imp(
        "various_shop_member",
        "shop_id",
        "shop",
        "id",
        "综合商店包含的单店",
    ),
    imp(
        "quest",
        "title_ns,title_key",
        "text",
        "ns,key",
        "支线任务标题文本",
    ),
    imp("quest", "requester_map_id", "map", "id", "支线任务接取地图"),
    imp("quest", "report_map_id", "map", "id", "支线任务回报地图"),
    imp(
        "quest",
        "chapter_no",
        "chapter",
        "chapter_no",
        "支线任务所属章节",
    ),
    imp(
        "quest_prize",
        "quest_id",
        "quest",
        "id",
        "支线任务奖励所属任务",
    ),
    imp("quest_prize", "item_id", "item", "id", "支线任务奖励道具"),
    imp(
        "quest_prize",
        "text_ns,text_key",
        "text",
        "ns,key",
        "支线任务奖励说明文本",
    ),
    imp(
        "quest_board",
        "title_ns,title_key",
        "text",
        "ns,key",
        "委托板任务标题文本（部分测试条目为语言包缺失的内联文本）",
    ),
    imp(
        "quest_board_reward",
        "quest_board_row_key",
        "quest_board",
        "row_key",
        "委托板奖励所属委托任务",
    ),
    imp(
        "quest_board_reward",
        "item_id",
        "item",
        "id",
        "委托板奖励道具",
    ),
    imp(
        "chapter",
        "name_ns,name_key",
        "text",
        "ns,key",
        "章节名称文本",
    ),
    imp(
        "main_scenario",
        "chapter_no",
        "chapter",
        "chapter_no",
        "主线剧情进度所属章节",
    ),
    imp(
        "main_scenario",
        "text_ns,text_key",
        "text",
        "ns,key",
        "主线剧情目标文本",
    ),
    imp(
        "main_quest",
        "chapter_no",
        "chapter",
        "chapter_no",
        "主线章节任务所属章节",
    ),
    imp(
        "main_quest",
        "name_ns,name_key",
        "text",
        "ns,key",
        "主线章节任务名称文本",
    ),
    imp(
        "flag_condition_term",
        "condition_key",
        "flag_condition",
        "row_key",
        "旗标条件拆解项所属条件",
    ),
    imp(
        "playable_unit",
        "map_unit_id",
        "map_unit",
        "id",
        "可操控角色对应的地图单位",
    ),
    imp(
        "playable_unit",
        "unit_id",
        "unit",
        "id",
        "可操控角色对应的战斗单位",
    ),
    imp(
        "playable_unit",
        "name_ns,name_key",
        "text",
        "ns,key",
        "可操控角色名称文本",
    ),
    imp(
        "item_drop",
        "unit_id",
        "unit",
        "id",
        "道具掉落/偷窃来源单位",
    ),
    imp("item_drop", "item_id", "item", "id", "掉落/偷窃道具"),
    imp(
        "item_drop",
        "unit_name_ns,unit_name_key",
        "text",
        "ns,key",
        "掉落记录缓存的单位名称文本",
    ),
    imp(
        "map_untranslated",
        "map_id",
        "map",
        "id",
        "地图未翻译伴随表",
    ),
    imp(
        "island_untranslated",
        "island_type",
        "island",
        "island_type",
        "岛屿未翻译伴随表",
    ),
    imp(
        "save_point_command_untranslated",
        "command_type",
        "save_point_command",
        "command_type",
        "存档点菜单项未翻译伴随表",
    ),
    imp(
        "item_untranslated",
        "item_id",
        "item",
        "id",
        "道具未翻译伴随表",
    ),
    imp(
        "shop_untranslated",
        "shop_id",
        "shop",
        "id",
        "商店未翻译伴随表",
    ),
    imp(
        "quest_untranslated",
        "quest_id",
        "quest",
        "id",
        "支线任务未翻译伴随表",
    ),
    imp(
        "quest_prize_untranslated",
        "quest_id,prize_index",
        "quest_prize",
        "quest_id,prize_index",
        "支线任务奖励未翻译伴随表",
    ),
    imp(
        "quest_board_untranslated",
        "row_key",
        "quest_board",
        "row_key",
        "委托板任务未翻译伴随表",
    ),
    imp(
        "chapter_untranslated",
        "chapter_no",
        "chapter",
        "chapter_no",
        "章节未翻译伴随表",
    ),
    imp(
        "main_scenario_untranslated",
        "row_key",
        "main_scenario",
        "row_key",
        "主线剧情进度未翻译伴随表",
    ),
    imp(
        "main_quest_untranslated",
        "quest_id",
        "main_quest",
        "quest_id",
        "主线章节任务未翻译伴随表",
    ),
    imp(
        "playable_unit_untranslated",
        "map_unit_id",
        "playable_unit",
        "map_unit_id",
        "可操控角色未翻译伴随表",
    ),
    imp(
        "item_drop_untranslated",
        "unit_id,drop_kind",
        "item_drop",
        "unit_id,drop_kind",
        "道具掉落未翻译伴随表",
    ),
    // ---- 05_assets ----
    fk("asset_tag", "asset_id", "asset", "id", "资源标签所属资源"),
    fk(
        "asset_ref",
        "from_asset_id",
        "asset",
        "id",
        "资源引用来源资源",
    ),
    fk(
        "asset_ref",
        "to_asset_id",
        "asset",
        "id",
        "资源引用已解析目标资源（悬空引用为 NULL）",
    ),
    imp_cond(
        "asset_ref",
        "to_package",
        "asset",
        "package_name",
        "kind != 'script'",
        "非脚本资源引用的目标包路径（缺失为悬空软/硬引用）",
    ),
    imp_cond(
        "asset_ref",
        "to_package",
        "class_ref",
        "raw_name",
        "kind = 'script' AND to_package LIKE '%.%'",
        "脚本类级引用在 class_ref 中的归并记录",
    ),
    // ---- 06_reflection ----
    imp(
        "ue_class",
        "super_class",
        "ue_class",
        "path",
        "UE 反射类继承父类（未提供 --jmap 时为空）",
    ),
    imp(
        "ue_property",
        "owner",
        "ue_class",
        "path",
        "UE 反射属性所属类/结构体",
    ),
    imp(
        "ue_function",
        "owner",
        "ue_class",
        "path",
        "UE 反射函数所属类",
    ),
    imp(
        "ue_enum_value",
        "enum",
        "ue_class",
        "path",
        "UE 反射枚举值所属枚举类型",
    ),
    // ---- 07_input_ui ----
    imp(
        "input_action",
        "path",
        "asset",
        "package_name",
        "输入动作对应的资源包",
    ),
    imp(
        "input_context",
        "path",
        "asset",
        "package_name",
        "输入映射上下文对应的资源包",
    ),
    imp(
        "input_mapping",
        "context_id",
        "input_context",
        "id",
        "按键映射所属输入上下文",
    ),
    imp(
        "input_mapping",
        "action_id",
        "input_action",
        "id",
        "按键映射绑定的输入动作",
    ),
    imp(
        "input_set",
        "context_id",
        "input_context",
        "id",
        "输入配置集引用的输入上下文",
    ),
    imp(
        "input_set_action",
        "action_id",
        "input_action",
        "id",
        "输入配置集语义映射的输入动作",
    ),
    imp(
        "data_asset",
        "path",
        "asset",
        "package_name",
        "DataAsset 对应的资源包",
    ),
    imp(
        "blueprint",
        "path",
        "asset",
        "package_name",
        "蓝图对应的资源包",
    ),
    imp(
        "blueprint",
        "parent_class",
        "class_ref",
        "raw_name",
        "蓝图父类在 class_ref 中的归并记录",
    ),
    imp(
        "blueprint",
        "class_name",
        "class_ref",
        "raw_name",
        "蓝图生成类名在 class_ref 中的归并记录",
    ),
    imp(
        "blueprint_component",
        "blueprint_path",
        "blueprint",
        "path",
        "蓝图组件所属蓝图",
    ),
    imp(
        "widget_node",
        "blueprint_path",
        "blueprint",
        "path",
        "界面控件树节点所属蓝图",
    ),
    // ---- 08_levels ----
    imp("level", "map_id", "map", "id", "关卡主关联地图"),
    imp(
        "level",
        "persistent_level",
        "level",
        "raw_name",
        "子关卡所属持久关卡",
    ),
    imp(
        "level",
        "package_path",
        "asset",
        "package_name",
        "关卡包路径对应的资源包",
    ),
    imp(
        "level_map",
        "level_id",
        "level",
        "id",
        "多地图共享关卡映射的关卡",
    ),
    imp(
        "level_map",
        "map_id",
        "map",
        "id",
        "多地图共享关卡映射的地图",
    ),
    imp("actor", "level_id", "level", "id", "Actor 所在关卡"),
    imp(
        "actor",
        "class",
        "class_ref",
        "raw_name",
        "Actor 类名在 class_ref 中的归并记录",
    ),
    imp("level_object", "map_id", "map", "id", "关卡对象所属地图"),
    imp(
        "level_object",
        "level_id",
        "level",
        "id",
        "关卡对象所在关卡",
    ),
    imp(
        "level_object",
        "actor_id",
        "actor",
        "id",
        "关卡对象对应的原始 Actor",
    ),
    imp_cond(
        "level_object",
        "ref_id",
        "map_unit",
        "id",
        "kind = 'map_unit'",
        "地图单位摆放对应的 map_unit",
    ),
    imp_cond(
        "level_object",
        "treasure_data_map_id,treasure_id",
        "treasure_box",
        "map_id,id",
        "kind = 'treasure_box' AND treasure_match IN ('direct', 'same_map')",
        "关卡宝箱对应的宝箱数据（直连与 same_map_id 共用编号回退，不含 actor_only 与 missing）",
    ),
    imp_cond(
        "level_object",
        "actor_item_id",
        "item",
        "id",
        "kind = 'treasure_box'",
        "关卡宝箱 Actor 自带道具编号（含 actor_only 后备道具）",
    ),
    imp_cond(
        "level_object",
        "ref_id",
        "talk_event",
        "id",
        "kind = 'event_trigger' AND ref_id NOT LIKE 'ATC%'",
        "非 ATC 事件触发器对应的对话事件",
    ),
    imp_cond(
        "level_object",
        "ref_id",
        "chat_event",
        "id",
        "kind = 'event_trigger' AND ref_id LIKE 'ATC%'",
        "ATC 聊天触发器对应的聊天事件",
    ),
    imp_cond(
        "level_object",
        "ref_id",
        "talk_event",
        "id",
        "kind = 'gimmick'",
        "机关首事件对应的对话事件（少量悬空引用）",
    ),
    imp_cond(
        "level_object",
        "ref_id",
        "dt_table",
        "path",
        "kind = 'encounter_zone'",
        "遭遇区域对应的遭遇池数据表",
    ),
    imp_cond(
        "level_object",
        "ref_id",
        "map",
        "id",
        "kind = 'save_point'",
        "存档点传送目标地图",
    ),
    imp_cond(
        "level_object",
        "map_id,ref_id",
        "transition_point",
        "map_id,point_id",
        "kind = 'transition_point'",
        "关卡对象落点对应的去重 transition_point",
    ),
    imp("map_edge", "from_map", "map", "id", "地图切换边起点地图"),
    imp(
        "map_edge",
        "to_map",
        "map",
        "id",
        "地图切换边终点地图（极少量指向开发版地图）",
    ),
    imp(
        "map_edge",
        "to_map,to_point",
        "transition_point",
        "map_id,point_id",
        "地图切换边目标落点（少量目标图缺少对应落点）",
    ),
    imp("map_edge", "level_id", "level", "id", "地图切换边所在关卡"),
    imp(
        "map_edge",
        "actor_id",
        "actor",
        "id",
        "地图切换边来源触发器 Actor",
    ),
    imp("transition_point", "map_id", "map", "id", "落点所属地图"),
    imp(
        "transition_point",
        "level_id",
        "level",
        "id",
        "落点所在关卡",
    ),
    imp(
        "transition_point",
        "actor_id",
        "actor",
        "id",
        "落点对应的原始 Actor",
    ),
    imp("map_shop", "map_id", "map", "id", "地图商店所在地图"),
    imp("map_shop", "shop_id", "shop", "id", "展开后的单店编号"),
    imp_cond(
        "map_shop",
        "source_shop_id",
        "shop",
        "id",
        "is_various_shop = 0",
        "非综合商店的原始商店编号",
    ),
    imp_cond(
        "map_shop",
        "source_shop_id",
        "various_shop",
        "id",
        "is_various_shop = 1",
        "综合商店的原始综合商店编号",
    ),
    imp(
        "map_shop",
        "level_object_id",
        "level_object",
        "id",
        "地图商店对应的关卡摆放对象",
    ),
    // ---- 09_sequences ----
    imp(
        "sequence",
        "path",
        "asset",
        "package_name",
        "过场序列对应的资源包",
    ),
    fk(
        "sequence_binding",
        "sequence_id",
        "sequence",
        "id",
        "过场绑定所属过场序列",
    ),
    imp(
        "sequence_binding",
        "map_unit_id",
        "map_unit",
        "id",
        "过场绑定关联的地图单位",
    ),
    fk(
        "sequence_track",
        "sequence_id",
        "sequence",
        "id",
        "过场轨道所属过场序列",
    ),
    fk(
        "sequence_event",
        "sequence_id",
        "sequence",
        "id",
        "过场事件所属过场序列",
    ),
    imp(
        "sequence_event",
        "talk_event_id",
        "talk_event",
        "id",
        "过场事件触发的对话事件",
    ),
    imp(
        "sequence_event",
        "map_unit_id",
        "map_unit",
        "id",
        "过场事件关联的地图单位",
    ),
    // ---- 10_snapshots ----
    imp(
        "snapshot_object",
        "snapshot_id",
        "snapshot",
        "id",
        "真机快照对象所属快照（未提供 --snapshots 时为空）",
    ),
    imp(
        "snapshot_object",
        "class",
        "class_ref",
        "raw_name",
        "真机快照对象类名在 class_ref 中的归并记录",
    ),
    imp(
        "snapshot_widget",
        "snapshot_id",
        "snapshot",
        "id",
        "真机快照控件所属快照",
    ),
    imp(
        "snapshot_text",
        "snapshot_id",
        "snapshot",
        "id",
        "真机快照文本所属快照",
    ),
    // ---- 11_links ----
    imp(
        "talk_event",
        "sequence_id",
        "sequence",
        "id",
        "对话事件已解析的过场序列",
    ),
    imp(
        "talk_event",
        "sequence_path",
        "sequence",
        "path",
        "对话事件过场路径（缺失为未导出的开发者测试过场）",
    ),
    imp(
        "talk_event",
        "talk_table_path",
        "talk_line",
        "table_path",
        "对话事件对应的对话台词表（缺失为开发者测试对话表）",
    ),
    imp(
        "talk_event",
        "talk_table_path",
        "dt_table",
        "path",
        "对话事件对话台词表对应的原始数据表（缺失为开发者测试表）",
    ),
    imp(
        "talk_event",
        "encount_group_id",
        "battle_group",
        "id",
        "对话事件触发的战斗组（少量悬空引用）",
    ),
    imp(
        "talk_event_next",
        "event",
        "talk_event",
        "id",
        "对话后继边的来源事件",
    ),
    imp(
        "talk_event_next",
        "next_event",
        "talk_event",
        "id",
        "对话后继边的目标事件（少量悬空引用）",
    ),
    imp(
        "talk_line",
        "table_path",
        "dt_table",
        "path",
        "对话台词所属原始数据表",
    ),
    imp(
        "talk_line",
        "text_ns,text_key",
        "text",
        "ns,key",
        "对话台词文本（缺失为语言包缺失的内联文本）",
    ),
    imp(
        "level_object_talk",
        "level_object_id",
        "level_object",
        "id",
        "关卡对象对话映射所属关卡对象",
    ),
    imp_cond(
        "level_object_talk",
        "talk_event_id",
        "talk_event",
        "id",
        "talk_event_id NOT LIKE 'ATC%'",
        "非 ATC 关卡对象事件对应的对话事件（少量悬空引用）",
    ),
    imp_cond(
        "level_object_talk",
        "talk_event_id",
        "chat_event",
        "id",
        "talk_event_id LIKE 'ATC%'",
        "ATC 关卡对象事件对应的聊天事件",
    ),
    imp(
        "map_unit",
        "name_ns,name_key",
        "text",
        "ns,key",
        "地图单位名称文本",
    ),
    imp(
        "map_unit",
        "primary_asset_path",
        "asset",
        "package_name",
        "地图单位主动画资源包（1 条开发测试单位缺失）",
    ),
    imp(
        "class_ref",
        "ue_class_path",
        "ue_class",
        "path",
        "类引用解析到的 UE 反射类（未提供 --jmap 时为空）",
    ),
    imp(
        "class_ref",
        "blueprint_path",
        "blueprint",
        "path",
        "类引用解析到的蓝图",
    ),
    imp(
        "talk_line_untranslated",
        "table_path,row",
        "talk_line",
        "table_path,row",
        "对话台词未翻译伴随表",
    ),
    imp(
        "map_unit_untranslated",
        "map_unit_id",
        "map_unit",
        "id",
        "地图单位未翻译伴随表",
    ),
    // ---- 12_events ----
    imp(
        "battle_event",
        "source_table_path",
        "dt_table",
        "path",
        "战斗事件来源数据表",
    ),
    imp(
        "battle_event_trigger",
        "battle_event_id",
        "battle_event",
        "id",
        "战斗事件触发器所属战斗事件",
    ),
    imp(
        "battle_event_play",
        "battle_event_id,trigger_ord",
        "battle_event_trigger",
        "battle_event_id,trigger_ord",
        "战斗事件播放项所属触发器",
    ),
    imp(
        "battle_event_play",
        "talk_event_id",
        "talk_event",
        "id",
        "战斗事件播放的对话事件（4 条悬空引用）",
    ),
    imp(
        "battle_common_event",
        "source_table_path",
        "dt_table",
        "path",
        "共用战斗事件来源数据表",
    ),
    imp(
        "battle_common_event_trigger",
        "common_event_row_key",
        "battle_common_event",
        "row_key",
        "共用战斗事件触发器所属共用事件",
    ),
    imp(
        "battle_common_event_play",
        "common_event_row_key,trigger_ord",
        "battle_common_event_trigger",
        "common_event_row_key,trigger_ord",
        "共用战斗事件播放项所属触发器",
    ),
    imp(
        "battle_common_event_play",
        "talk_event_id",
        "talk_event",
        "id",
        "共用战斗事件播放的对话事件",
    ),
    imp(
        "chat_event",
        "source_table_path",
        "dt_table",
        "path",
        "聊天事件实际来源子数据表",
    ),
    imp(
        "chat_event",
        "title_ns,title_key",
        "text",
        "ns,key",
        "聊天事件标题文本（跳绳/测试探查条目为语言包缺失的内联文本）",
    ),
    imp(
        "chat_event",
        "talk_table_path",
        "chat_line",
        "table_path",
        "聊天事件对应的聊天台词表",
    ),
    imp(
        "chat_event",
        "talk_table_path",
        "dt_table",
        "path",
        "聊天事件台词表对应的原始数据表",
    ),
    imp(
        "chat_line",
        "table_path",
        "dt_table",
        "path",
        "聊天台词所属原始数据表",
    ),
    imp(
        "chat_line",
        "text_ns,text_key",
        "text",
        "ns,key",
        "聊天台词正文文本（少量测试探查条目为语言包缺失的内联文本）",
    ),
    imp(
        "chat_event_untranslated",
        "chat_event_id",
        "chat_event",
        "id",
        "聊天事件未翻译伴随表",
    ),
    imp(
        "chat_line_untranslated",
        "table_path,row",
        "chat_line",
        "table_path,row",
        "聊天台词未翻译伴随表",
    ),
    imp(
        "quest_board_condition",
        "quest_board_row_key",
        "quest_board",
        "row_key",
        "委托任务达成条件所属委托任务",
    ),
    imp(
        "quest_board_event",
        "quest_board_row_key",
        "quest_board",
        "row_key",
        "委托任务关联事件所属委托任务",
    ),
    imp(
        "quest_board_event",
        "talk_event_id",
        "talk_event",
        "id",
        "委托任务关联的对话事件",
    ),
];

/// Build the `(ref_count_sql, hit_count_sql)` pair for a single [`RelationDef`].
pub fn relation_coverage_sql(def: &RelationDef) -> (String, String) {
    let from_cols: Vec<&str> = def.from_columns.split(',').map(str::trim).collect();
    let to_cols: Vec<&str> = def.to_columns.split(',').map(str::trim).collect();
    debug_assert_eq!(
        from_cols.len(),
        to_cols.len(),
        "column count mismatch for {}.({}) -> {}.({})",
        def.from_table,
        def.from_columns,
        def.to_table,
        def.to_columns
    );

    let non_null = from_cols
        .iter()
        .map(|col| format!("f.{} IS NOT NULL", quote_ident(col)))
        .collect::<Vec<_>>()
        .join(" AND ");
    let where_base = match def.condition {
        Some(cond) => format!("{non_null} AND ({cond})"),
        None => non_null,
    };
    let join_eq = from_cols
        .iter()
        .zip(&to_cols)
        .map(|(fc, tc)| format!("t.{} = f.{}", quote_ident(tc), quote_ident(fc)))
        .collect::<Vec<_>>()
        .join(" AND ");

    let from_tbl = quote_ident(def.from_table);
    let to_tbl = quote_ident(def.to_table);

    let ref_sql = format!("SELECT COUNT(*) FROM {from_tbl} AS f WHERE {where_base}");
    let hit_sql = format!(
        "SELECT COUNT(*) FROM {from_tbl} AS f WHERE {where_base} \
         AND EXISTS (SELECT 1 FROM {to_tbl} AS t WHERE {join_eq})"
    );
    (ref_sql, hit_sql)
}

/// Compute `ref_count` and `hit_count` for every entry in [`RELATIONS`] and populate `db_relation`.
///
/// Must run after all import stages, post-stage finalizers, and secondary index creation so all
/// coverage queries observe final data and hit target indexes.
pub fn populate_db_relations(conn: &mut Connection) -> Result<usize> {
    let tx = conn
        .transaction()
        .map_err(|err| DbError::sqlite("开启写入 db_relation 事务", err))?;

    tx.execute("DELETE FROM db_relation", [])
        .map_err(|err| DbError::sqlite("清空 db_relation", err))?;

    {
        let mut insert_stmt = tx
            .prepare_cached(
                "INSERT INTO db_relation \
                 (id, from_table, from_columns, to_table, to_columns, kind, condition, \
                  ref_count, hit_count, note) \
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
            )
            .map_err(|err| DbError::sqlite("准备写入 db_relation", err))?;

        for (idx, def) in RELATIONS.iter().enumerate() {
            let id = i64::try_from(idx + 1).unwrap_or(i64::MAX);
            let (ref_sql, hit_sql) = relation_coverage_sql(def);
            let ref_count: i64 = tx
                .query_row(&ref_sql, [], |row| row.get(0))
                .map_err(|err| {
                    DbError::sqlite(
                        format!(
                            "统计关联引用数 {}.({}) -> {}.({})",
                            def.from_table, def.from_columns, def.to_table, def.to_columns
                        ),
                        err,
                    )
                })?;
            let hit_count: i64 = if ref_count == 0 {
                0
            } else {
                tx.query_row(&hit_sql, [], |row| row.get(0))
                    .map_err(|err| {
                        DbError::sqlite(
                            format!(
                                "统计关联命中数 {}.({}) -> {}.({})",
                                def.from_table, def.from_columns, def.to_table, def.to_columns
                            ),
                            err,
                        )
                    })?
            };

            insert_stmt
                .execute(params![
                    id,
                    def.from_table,
                    def.from_columns,
                    def.to_table,
                    def.to_columns,
                    def.kind.as_str(),
                    def.condition,
                    ref_count,
                    hit_count,
                    def.note,
                ])
                .map_err(|err| DbError::sqlite(format!("写入 db_relation #{id}"), err))?;
        }
    }

    tx.commit()
        .map_err(|err| DbError::sqlite("提交 db_relation 事务", err))?;
    Ok(RELATIONS.len())
}

/// Read all `db_relation` rows from an open SQLite connection ordered by `id`.
pub fn read_relations_on_conn(conn: &Connection) -> Result<Vec<DbRelationRow>> {
    let mut stmt = conn
        .prepare_cached(
            "SELECT id, from_table, from_columns, to_table, to_columns, kind, condition, \
                    ref_count, hit_count, note \
             FROM db_relation \
             ORDER BY id",
        )
        .map_err(|err| DbError::sqlite("准备查询 db_relation 表", err))?;
    let mut rows = stmt
        .query([])
        .map_err(|err| DbError::sqlite("查询 db_relation 表", err))?;
    let mut out = Vec::new();
    while let Some(row) = rows
        .next()
        .map_err(|err| DbError::sqlite("读取 db_relation 行", err))?
    {
        let id: i64 = row
            .get(0)
            .map_err(|err| DbError::sqlite("读取 db_relation.id", err))?;
        let kind_str: String = row
            .get(5)
            .map_err(|err| DbError::sqlite("读取 db_relation.kind", err))?;
        let kind = RelationKind::parse(&kind_str).ok_or_else(|| {
            DbError::sqlite(
                format!("解析 db_relation.kind（id={id}，值={kind_str}）"),
                rusqlite::Error::InvalidQuery,
            )
        })?;
        let ref_raw: i64 = row
            .get(7)
            .map_err(|err| DbError::sqlite("读取 db_relation.ref_count", err))?;
        let hit_raw: i64 = row
            .get(8)
            .map_err(|err| DbError::sqlite("读取 db_relation.hit_count", err))?;
        out.push(DbRelationRow {
            id,
            from_table: row
                .get(1)
                .map_err(|err| DbError::sqlite("读取 db_relation.from_table", err))?,
            from_columns: row
                .get(2)
                .map_err(|err| DbError::sqlite("读取 db_relation.from_columns", err))?,
            to_table: row
                .get(3)
                .map_err(|err| DbError::sqlite("读取 db_relation.to_table", err))?,
            to_columns: row
                .get(4)
                .map_err(|err| DbError::sqlite("读取 db_relation.to_columns", err))?,
            kind,
            condition: row
                .get(6)
                .map_err(|err| DbError::sqlite("读取 db_relation.condition", err))?,
            ref_count: u64::try_from(ref_raw).unwrap_or(0),
            hit_count: u64::try_from(hit_raw).unwrap_or(0),
            note: row
                .get(9)
                .map_err(|err| DbError::sqlite("读取 db_relation.note", err))?,
        });
    }
    Ok(out)
}

/// Open a SQLite file read-only (without requiring the current [`crate::SCHEMA_VERSION`]) and
/// read its `db_relation` rows.
///
/// Returns [`DbError::MissingRelationTable`] with a clear diagnostic when the file does not
/// contain a `db_relation` table (such as a schema v4 or older database).
pub fn read_relations_from_path(path: impl AsRef<Path>) -> Result<Vec<DbRelationRow>> {
    let path = path.as_ref();
    if !path.is_file() {
        return Err(DbError::OpenFailed {
            path: path.to_path_buf(),
            detail: "文件不存在或不是普通文件".to_owned(),
        });
    }

    let flags = OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NO_MUTEX;
    let conn = Connection::open_with_flags(path, flags).map_err(|err| DbError::OpenFailed {
        path: path.to_path_buf(),
        detail: err.to_string(),
    })?;
    conn.execute_batch(
        "PRAGMA query_only = ON; PRAGMA temp_store = MEMORY; PRAGMA busy_timeout = 5000;",
    )
    .map_err(|err| DbError::OpenFailed {
        path: path.to_path_buf(),
        detail: format!("设置只读 PRAGMA 失败：{err}"),
    })?;

    let has_relation_table: bool = conn
        .query_row(
            "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'db_relation')",
            [],
            |row| row.get(0),
        )
        .map_err(|err| DbError::sqlite("检查 db_relation 表是否存在", err))?;

    if !has_relation_table {
        let schema_version = detect_schema_version_best_effort(&conn);
        return Err(DbError::MissingRelationTable {
            path: path.to_path_buf(),
            schema_version,
        });
    }

    read_relations_on_conn(&conn)
}

/// Compare relation coverage between an older database and a newer database aligned by
/// `(from_table, from_columns, to_table, to_columns, condition)`.
///
/// Hit rates are compared with exact `u128` cross-multiplication (`new.hit * old.ref` vs
/// `old.hit * new.ref`) when both sides have `ref_count > 0`.
pub fn compare_relations(old: &[DbRelationRow], new: &[DbRelationRow]) -> RelationComparison {
    let old_map: BTreeMap<RelationKey, &DbRelationRow> =
        old.iter().map(|row| (row.key(), row)).collect();
    let new_map: BTreeMap<RelationKey, &DbRelationRow> =
        new.iter().map(|row| (row.key(), row)).collect();

    let mut unchanged = 0usize;
    let mut regressed = Vec::new();
    let mut improved = Vec::new();
    let mut removed = Vec::new();
    let mut added = Vec::new();

    for old_row in old {
        let key = old_row.key();
        let Some(&new_row) = new_map.get(&key) else {
            removed.push(old_row.clone());
            continue;
        };

        if old_row.ref_count > 0 && new_row.ref_count > 0 {
            let new_scaled = u128::from(new_row.hit_count) * u128::from(old_row.ref_count);
            let old_scaled = u128::from(old_row.hit_count) * u128::from(new_row.ref_count);
            if new_scaled < old_scaled {
                regressed.push(RelationChange {
                    from_table: old_row.from_table.clone(),
                    from_columns: old_row.from_columns.clone(),
                    to_table: old_row.to_table.clone(),
                    to_columns: old_row.to_columns.clone(),
                    condition: old_row.condition.clone(),
                    old_ref_count: old_row.ref_count,
                    old_hit_count: old_row.hit_count,
                    new_ref_count: new_row.ref_count,
                    new_hit_count: new_row.hit_count,
                });
            } else if new_scaled > old_scaled {
                improved.push(RelationChange {
                    from_table: old_row.from_table.clone(),
                    from_columns: old_row.from_columns.clone(),
                    to_table: old_row.to_table.clone(),
                    to_columns: old_row.to_columns.clone(),
                    condition: old_row.condition.clone(),
                    old_ref_count: old_row.ref_count,
                    old_hit_count: old_row.hit_count,
                    new_ref_count: new_row.ref_count,
                    new_hit_count: new_row.hit_count,
                });
            } else {
                unchanged += 1;
            }
        } else {
            unchanged += 1;
        }
    }

    for new_row in new {
        if !old_map.contains_key(&new_row.key()) {
            added.push(new_row.clone());
        }
    }

    RelationComparison {
        old_total: old.len(),
        new_total: new.len(),
        unchanged,
        regressed,
        improved,
        removed,
        added,
    }
}

fn detect_schema_version_best_effort(conn: &Connection) -> Option<u32> {
    let has_meta: bool = conn
        .query_row(
            "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'meta')",
            [],
            |row| row.get(0),
        )
        .ok()?;
    if has_meta {
        let raw: Option<String> = conn
            .query_row(
                "SELECT value FROM meta WHERE key = ?1",
                [META_KEY_SCHEMA_VERSION],
                |row| row.get(0),
            )
            .optional()
            .ok()
            .flatten();
        if let Some(s) = raw
            && let Ok(v) = s.trim().parse::<u32>()
        {
            return Some(v);
        }
    }
    let user_ver: i64 = conn
        .query_row("PRAGMA user_version", [], |row| row.get(0))
        .ok()?;
    (user_ver > 0)
        .then(|| u32::try_from(user_ver).ok())
        .flatten()
}

fn quote_ident(name: &str) -> String {
    format!("\"{}\"", name.replace('"', "\"\""))
}

#[cfg(test)]
mod tests {
    use std::collections::{BTreeMap, BTreeSet};

    use rusqlite::Connection;

    use super::*;
    use crate::schema::{apply_index_schemas, apply_table_schemas};

    fn table_columns_map(conn: &Connection) -> BTreeMap<String, BTreeSet<String>> {
        let mut tables_stmt = conn
            .prepare(
                "SELECT name FROM sqlite_master \
                 WHERE type = 'table' AND name NOT LIKE 'sqlite_%' \
                 ORDER BY name",
            )
            .expect("prepare sqlite_master");
        let table_names: Vec<String> = tables_stmt
            .query_map([], |row| row.get(0))
            .expect("query tables")
            .collect::<std::result::Result<Vec<_>, _>>()
            .expect("collect tables");

        let mut map = BTreeMap::new();
        for table in table_names {
            let pragma = format!("PRAGMA table_info({})", quote_ident(&table));
            let mut col_stmt = conn.prepare(&pragma).expect("prepare pragma table_info");
            let cols: BTreeSet<String> = col_stmt
                .query_map([], |row| row.get::<_, String>(1))
                .expect("query pragma table_info")
                .collect::<std::result::Result<BTreeSet<_>, _>>()
                .expect("collect cols");
            map.insert(table, cols);
        }
        map
    }

    #[test]
    fn every_registered_table_and_column_exists_and_keys_are_unique() {
        let conn = Connection::open_in_memory().expect("open memory db");
        apply_table_schemas(&conn).expect("apply table schemas");
        apply_index_schemas(&conn).expect("apply index schemas");

        let columns_by_table = table_columns_map(&conn);
        let mut seen_keys: BTreeSet<RelationKey> = BTreeSet::new();

        for def in RELATIONS {
            let from_cols: Vec<&str> = def.from_columns.split(',').map(str::trim).collect();
            let to_cols: Vec<&str> = def.to_columns.split(',').map(str::trim).collect();
            assert!(
                !from_cols.is_empty() && from_cols.len() == to_cols.len(),
                "mismatched column list in {def:?}"
            );

            let actual_from = columns_by_table.get(def.from_table).unwrap_or_else(|| {
                panic!("from_table '{}' does not exist in schema", def.from_table)
            });
            for col in &from_cols {
                assert!(
                    actual_from.contains(*col),
                    "from column '{}.{}' does not exist in schema (columns: {actual_from:?})",
                    def.from_table,
                    col
                );
            }

            let actual_to = columns_by_table
                .get(def.to_table)
                .unwrap_or_else(|| panic!("to_table '{}' does not exist in schema", def.to_table));
            for col in &to_cols {
                assert!(
                    actual_to.contains(*col),
                    "to column '{}.{}' does not exist in schema (columns: {actual_to:?})",
                    def.to_table,
                    col
                );
            }

            assert!(
                !def.note.trim().is_empty(),
                "relation note must not be empty: {def:?}"
            );

            let key: RelationKey = (
                def.from_table.to_owned(),
                def.from_columns.to_owned(),
                def.to_table.to_owned(),
                def.to_columns.to_owned(),
                def.condition.map(ToOwned::to_owned),
            );
            assert!(
                seen_keys.insert(key.clone()),
                "duplicate relation key registered: {key:?}"
            );

            // Verify both coverage SQL queries compile and the target lookup uses an index.
            let (ref_sql, hit_sql) = relation_coverage_sql(def);
            let ref_cnt: i64 = conn
                .query_row(&ref_sql, [], |row| row.get(0))
                .unwrap_or_else(|err| panic!("ref SQL failed for {def:?}: {err}\nSQL: {ref_sql}"));
            let hit_cnt: i64 = conn
                .query_row(&hit_sql, [], |row| row.get(0))
                .unwrap_or_else(|err| panic!("hit SQL failed for {def:?}: {err}\nSQL: {hit_sql}"));
            assert_eq!(ref_cnt, 0);
            assert_eq!(hit_cnt, 0);

            let explain = format!("EXPLAIN QUERY PLAN {hit_sql}");
            let mut stmt = conn.prepare(&explain).expect("prepare explain");
            let plan_details: Vec<String> = stmt
                .query_map([], |row| row.get::<_, String>(3))
                .expect("run explain")
                .collect::<std::result::Result<Vec<_>, _>>()
                .expect("collect explain");
            let scans_target = plan_details.iter().any(|detail| {
                detail.starts_with("SCAN t ")
                    || detail == "SCAN t"
                    || detail.contains("SCAN t EXISTS")
            });
            assert!(
                !scans_target,
                "target table '{}' lacks an index for relation {def:?}; plan={plan_details:?}",
                def.to_table
            );
        }
    }

    #[test]
    fn declared_fk_entries_match_sqlite_foreign_key_list_exactly() {
        let conn = Connection::open_in_memory().expect("open memory db");
        apply_table_schemas(&conn).expect("apply table schemas");

        let columns_by_table = table_columns_map(&conn);
        let mut schema_fks: BTreeSet<(String, String, String, String)> = BTreeSet::new();

        for table in columns_by_table.keys() {
            let pragma = format!("PRAGMA foreign_key_list({})", quote_ident(table));
            let mut stmt = conn.prepare(&pragma).expect("prepare fk list");
            type FkGroupMap = BTreeMap<i64, (String, Vec<(i64, String, String)>)>;
            let mut grouped: FkGroupMap = BTreeMap::new();
            let rows = stmt
                .query_map([], |row| {
                    Ok((
                        row.get::<_, i64>(0)?,
                        row.get::<_, i64>(1)?,
                        row.get::<_, String>(2)?,
                        row.get::<_, String>(3)?,
                        row.get::<_, String>(4)?,
                    ))
                })
                .expect("query fk list");
            for item in rows {
                let (fk_id, seq, to_table, from_col, to_col) = item.expect("fk row");
                grouped
                    .entry(fk_id)
                    .or_insert_with(|| (to_table, Vec::new()))
                    .1
                    .push((seq, from_col, to_col));
            }
            for (_fk_id, (to_table, mut pairs)) in grouped {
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
                schema_fks.insert((table.clone(), from_cols, to_table, to_cols));
            }
        }

        let registered_fks: BTreeSet<(String, String, String, String)> = RELATIONS
            .iter()
            .filter(|def| def.kind == RelationKind::DeclaredFk)
            .map(|def| {
                (
                    def.from_table.to_owned(),
                    def.from_columns.to_owned(),
                    def.to_table.to_owned(),
                    def.to_columns.to_owned(),
                )
            })
            .collect();

        assert_eq!(schema_fks.len(), 8, "expected 8 declared FKs in schema");
        assert_eq!(
            registered_fks, schema_fks,
            "RELATIONS declared_fk set must match PRAGMA foreign_key_list exactly"
        );
    }

    #[test]
    fn compare_relations_detects_regressions_removals_improvements_and_additions() {
        let mk =
            |id: i64, from: &str, to: &str, cond: Option<&str>, r: u64, h: u64| DbRelationRow {
                id,
                from_table: from.to_owned(),
                from_columns: "id".to_owned(),
                to_table: to.to_owned(),
                to_columns: "id".to_owned(),
                kind: RelationKind::Implicit,
                condition: cond.map(ToOwned::to_owned),
                ref_count: r,
                hit_count: h,
                note: "测试".to_owned(),
            };

        let old = vec![
            mk(1, "a", "b", None, 10, 10),       // unchanged (100% -> 100%)
            mk(2, "c", "d", None, 10, 9),        // regressed (90% -> 80%)
            mk(3, "e", "f", Some("x=1"), 10, 5), // improved (50% -> 75%)
            mk(4, "g", "h", None, 5, 5),         // removed
            mk(5, "empty", "b", None, 0, 0),     // 0/0 -> 5/10 (not a regression)
        ];
        let new = vec![
            mk(1, "a", "b", None, 20, 20),
            mk(2, "c", "d", None, 10, 8),
            mk(3, "e", "f", Some("x=1"), 4, 3),
            mk(4, "empty", "b", None, 10, 5),
            mk(5, "added", "b", None, 3, 3),
        ];

        let cmp = compare_relations(&old, &new);
        assert!(cmp.has_failures());
        assert_eq!(cmp.unchanged, 2);
        assert_eq!(cmp.regressed.len(), 1);
        assert_eq!(cmp.regressed[0].from_table, "c");
        assert_eq!(cmp.improved.len(), 1);
        assert_eq!(cmp.improved[0].from_table, "e");
        assert_eq!(cmp.removed.len(), 1);
        assert_eq!(cmp.removed[0].from_table, "g");
        assert_eq!(cmp.added.len(), 1);
        assert_eq!(cmp.added[0].from_table, "added");

        // Identical inputs pass with no failures.
        let clean = compare_relations(&old, &old);
        assert!(!clean.has_failures());
        assert_eq!(clean.unchanged, old.len());
    }
}
