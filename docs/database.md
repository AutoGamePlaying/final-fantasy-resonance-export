# 本地游戏数据库（`ffr-db`）

把从游戏包里导出的静态数据（数据表、多语言文本、资源索引、关卡、输入、蓝图、界面、过场、反射数据）和可选的真机快照，统一装进一个本地 SQLite 文件。代码里每类数据都有一个 Rust 对象表示，对象之间的关系用关系表连起来，读取函数都走索引。

数据库文件和导出数据一样**不进仓库**；测试只用自编的假数据。

## 1. 分层

| 层 | 位置 | 职责 |
| --- | --- | --- |
| 对象 | `crates/ffr-data` | 每类数据的 Rust 结构体（`Serialize` + `Deserialize`），以及从导出 JSON 解析出对象的函数。已有：战斗（`Unit`、`Skill`、`BattleGroup`……）、世界（`MapInfo`、`Item`、`Shop`、`Quest`……）、剧情、旗标。新增的资源类对象放在 `ffr_data::assets::*` |
| 数据库 | `crates/ffr-db` | 表结构（`schema/*.sql`）、构建（导出 → 数据库）、读取 API（`GameDb`）、命令行 `ffr-db` |
| 使用者 | `crates/ffr-module` 等 | 只通过 `GameDb` 读数据；给模型看什么、藏什么（公平规则，见 `docs/fairness.md`）仍由工具层决定，数据库里什么都有 |

## 2. 存储方式：索引列 + 对象文档 + 关系表

每类对象一张表：

- **索引列**：编号、名字的文本键、解析好的三语名（`_ja`、`_en`、`_zh`）、分类等常用于查找和筛选的字段，各自建索引；
- **`doc` 列**：整个 Rust 对象的 JSON（serde 序列化）。读出来直接反序列化成对象，不用把每个嵌套列表都拆成表；
- **关系表**：对象之间的引用（单位 → 招式、商店 → 道具、地图 → 宝箱、关卡 → Actor……）单独成表，两端都建索引，正查、反查都快。

另有一层**原始数据表**：全部 2618 个数据表的每一行原样存进 `dt_row`，没有专门对象的表也能按表名 + 行名直接取，或者用 SQLite 的 JSON 函数临时查询。

## 3. 区域和表

| 区域 | 来源 | 主要的表 |
| --- | --- | --- |
| 构建信息 | 构建器 | `meta`（`schema_version = 5`、游戏构建号）、`source`（每个来源的路径和 manifest 哈希）、`stage_report`（每段的行数、状态）、`build_issue`（悬空引用等问题，照实记录，不静默丢弃）、`db_relation`（所有已声明外键与隐式跨表关联的登记及命中率统计） |
| 文本 | `Localization/<lang>.json`、字符串表 | `text(id, ns, key, ja, en, zh)`（按 `(ns, key)` 合并为一行，仅保留真正翻译过的条目和全部 `ja` 原文，缺失或未翻译的列为 `NULL`）、`text_language(lang, column_name)`（语言标签到列名的映射）、`text_untranslated`（稀疏例外，保持每种语言一行，含原样 `value` 和判定依据 `reason`）、`text_fts`（三列 `ja, en, zh` 的 FTS5 trigram 索引，仅索引 `text`）、`string_table`、`string_table_entry` |
| 原始数据表 | `FFRS/Content/Datatable/` | `dt_table`（`path` 存完整 UE 包路径 `/Game/Datatable/…`）、`dt_row` |
| 战斗 | 数据表 | `unit`、`unit_fts`、`unit_resistance`、`skill`、`skill_fts`、`unit_skill`、`command_skill`、`battle_group`（`battle_event_id` 无事件时为 `NULL`）、`battle_group_member`、`encounter`（`pool_path` 存完整 UE 包路径，附 `pool_path_raw`）、`unit_ai`（`ai_id` 无 AI 时为 `NULL`）、`enemy_chapter`（`source_ref` 对数据表来源存完整 UE 包路径，附 `source_ref_raw`）；未翻译伴随表 `unit_untranslated`、`skill_untranslated`、`command_skill_untranslated` |
| 世界 | 数据表 | `map`（`group_id` 无分组时为 `NULL`）、`map_fts`、`island`、`region`、`map_release_condition`、`save_point`、`save_point_command`、`teleport_point`、`map_link`、`treasure_box`、`item`、`item_fts`、`shop`、`shop_item`、`inn`、`quest`、`quest_prize`、`quest_board`（`quest_id`、`quest_board_id` 占位时为 `NULL`）、`quest_board_reward`（`quest_id` 可为 `NULL`）、`chapter`、`main_scenario`、`main_quest`、`flag_condition`、`playable_unit`、`item_drop`；未翻译伴随表 `map_untranslated`、`island_untranslated`、`save_point_command_untranslated`、`item_untranslated`、`shop_untranslated`、`quest_untranslated`、`quest_prize_untranslated`、`quest_board_untranslated`、`chapter_untranslated`、`main_scenario_untranslated`、`main_quest_untranslated`、`playable_unit_untranslated`、`item_drop_untranslated` |
| 资源索引 | `AssetRegistry.bin`（`inventory/registry.jsonl`）、全量导出、`Config/*.ini` | `asset`、`asset_tag`、`asset_ref`（资源之间的引用，从导出 JSON 里收集；非脚本引用 `to_package` 规范到 `asset.package_name`，附 `to_package_raw`）、`config_entry` |
| 反射 | `.jmap` | `ue_class`（类、结构体、枚举）、`ue_property`、`ue_function`、`ue_enum_value` |
| 输入、蓝图、界面 | 全量导出 | `input_action`、`input_context`、`input_mapping`、`input_set`；`blueprint`（类默认值里改过的属性）、`blueprint_component`（`blueprint_path`）；`widget_node`（界面控件树，`blueprint_path`） |
| 关卡 | [final-fantasy-resonance-export](https://github.com/AutoGamePlaying/final-fantasy-resonance-export) `export-maps` 的关卡文件和 `_graph.json` | `level`（`package_path` 规范到 `asset.package_name`，附 `package_path_raw`）、`actor`、`actor_rtree`（R*Tree 空间索引）、`level_object`（NPC、宝箱、事件、出入口、存档点、商店、机关、遭遇区域；遭遇区域的 `ref_id` 规范到 `dt_table.path`，附 `ref_id_raw`；宝箱行 `ref_id` 为 `NULL`，用 `treasure_data_map_id`、`treasure_id` 关联 `treasure_box`，并以 `treasure_match` 标明来源、`actor_item_id`/`actor_item_num`/`actor_money` 保留 Actor 自带奖励）、`map_edge`（`to_point` 无目标点时为 `NULL`） |
| 过场 | 全量导出里的 `LevelSequence` | `sequence`、`sequence_binding` |
| 真机快照（可选） | `.deps/r1/*` | `snapshot`、`snapshot_object`、`snapshot_widget`、`snapshot_text`、`marker` |
| 跨区域连接 | 前面各区域的表和导出 | `talk_event`（`sequence_path`/`sequence_path_raw`、`talk_table_path`/`talk_table_path_raw`）、`talk_event_next`（`choice_index` 无效/连续事件时为 `NULL`）、`talk_line`（`table_path`/`table_path_raw`、`speaker` 无说话人时为 `NULL`）、`level_object_talk`、`map_unit`（`DT_MapUnitAsset`，`primary_asset_path`/`primary_asset_path_raw`）、`class_ref`（各表出现的类名统一后连到反射 `ue_class_path` 或蓝图 `blueprint_path`）；未翻译伴随表 `talk_line_untranslated`、`map_unit_untranslated` |

跨区域的连接：

- 所有名字列都存文本键，连到 `text`；
- 关卡的 `map_id` 连到 `map`，`level_object` 里的商店、地图单位编号分别连到 `shop`、`playable_unit`/`unit`；宝箱行（`kind = 'treasure_box'`）的 `ref_id` 置为 `NULL`，建库时先按 `(treasure_map_id, treasure_id)` 查找 `treasure_box(map_id, id)`，查不到再按 `treasure_map_id` 对应地图的 `map.same_map_id` 回退查找，并在 `treasure_match` 记录匹配来源（非宝箱行及无 `chestId` 且无 Actor 奖励的预开空宝箱为 `NULL`），同时在 `actor_item_id`、`actor_item_num`、`actor_money` 原样保留 Actor 自带奖励（没有则为 `NULL`）：
  - `direct`：按 `(treasure_map_id, treasure_id)` 直接命中 `treasure_box`，`treasure_data_map_id = treasure_map_id`（同一关卡被多张地图共用时，`treasure_map_id` 可能与 `level_object.map_id` 不同）；
  - `same_map`：按 `(map.same_map_id, treasure_id)` 命中 `treasure_box`，`treasure_data_map_id` 记下实际用到的 `treasure_box.map_id`（如王都 `2010`/`2011` 共用 `2001`；**共用编号回退及共享开启状态是从静态数据推出的推测，未在游戏里核实**）；
  - `actor_only`：`treasure_box` 表里没有，但 Actor 自带道具或金钱（如剧情地图 `5030`），`treasure_data_map_id` 为 `NULL`，奖励直接看 `actor_item_id`、`actor_item_num`、`actor_money`；
  - `missing`：`treasure_box` 表里没有且 Actor 也不带道具/金钱，仅此情况记入 `build_issue(kind = 'dangling_treasure_box')`（`same_map` 与 `actor_only` 不记）。
  - 连法：连宝箱数据表时直接写 `JOIN treasure_box AS tb ON tb.map_id = lo.treasure_data_map_id AND tb.id = lo.treasure_id`（同时覆盖 `direct` 与 `same_map`）；需要把 `actor_only` 一并纳入时改用 `LEFT JOIN treasure_box` 并回退取 `actor_item_id`/`actor_item_num`/`actor_money`。
- `blueprint.parent_class`、`actor.class`、`snapshot_object.class` 连到 `ue_class`；
- 关卡、蓝图、过场、输入资产都连到 `asset`；
- 对话链：关卡事件触发的 `interactEventId` → `talk_event`（`CDT_TalkEventData_Prod`）或 `chat_event`（`CDT_ChatEventData`）→ 过场 `sequence` 与对话表 → `talk_line`/`chat_line` → `text`。

宝箱关联示例 SQL（覆盖 `direct`、`same_map` 与 `actor_only` 三种来源）：

```sql
SELECT
    lo.map_id AS level_map_id,
    l.name AS level_name,
    lo.treasure_match,
    lo.treasure_map_id,
    lo.treasure_data_map_id,
    lo.treasure_id,
    COALESCE(tb.item_id, lo.actor_item_id) AS item_id,
    COALESCE(tb.item_num, lo.actor_item_num) AS item_num,
    COALESCE(tb.money, lo.actor_money) AS money,
    i.name_zh AS item_name_zh
FROM level_object AS lo
JOIN level AS l ON l.id = lo.level_id
LEFT JOIN treasure_box AS tb
    ON tb.map_id = lo.treasure_data_map_id
   AND tb.id = lo.treasure_id
LEFT JOIN item AS i ON i.id = COALESCE(tb.item_id, lo.actor_item_id)
WHERE lo.kind = 'treasure_box'
  AND lo.treasure_match IN ('direct', 'same_map', 'actor_only')
ORDER BY lo.map_id, lo.treasure_map_id, lo.treasure_id
LIMIT 10;
```

暂不入库的数据（原始数据仍在 `.deps/` 下，需要时再导）：

- 资源注册表的 `ActorsMetaData` 标签：每个关卡对象的描述（对象路径、类、二进制描述），内容和关卡导出重复，正文约 120 MB。原始数据在 `inventory/registry.jsonl`；
- 真机快照默认不导入，只有构建时给了 `--snapshots` 才导入。部署到游戏机的库不带快照。

### 多语言宽表结构与全文索引（Schema v4 / v5）

游戏固定提供三种语言（`ja`、`en`、`zh-Hans`）。自 schema v4 起，多语言表采用“一行一个对象、每种语言一列”的宽表结构，列名统一为 `ja`、`en`、`zh`（`zh` 对应 `zh-Hans`）；自 schema v5 起，去掉冗余的派生名称表（`unit_name`、`skill_name`、`world_name`），将 FTS5 外部内容全文索引与部分覆盖索引直接建在各对象表上：

- **语言列映射表**：`text_language(lang TEXT PRIMARY KEY, column_name TEXT NOT NULL UNIQUE)`，固定记录 `('en', 'en')`、`('ja', 'ja')`、`('zh-Hans', 'zh')`，供程序和人工查询。
- **五张 FTS5 trigram 外部内容全文索引**（直接引用各自基表的 `INTEGER PRIMARY KEY` `id`）：
  - `text(id INTEGER PRIMARY KEY, ns, key, ja, en, zh, origin, UNIQUE(ns, key))`；`text_fts(ja, en, zh, content='text', content_rowid='id', tokenize='trigram')`；
  - `unit_fts(name_ja, name_en, name_zh, content='unit', content_rowid='id', tokenize='trigram')`；
  - `skill_fts(name_ja, name_en, name_zh, content='skill', content_rowid='id', tokenize='trigram')`；
  - `map_fts(name_ja, name_en, name_zh, content='map', content_rowid='id', tokenize='trigram')`；
  - `item_fts(name_ja, name_en, name_zh, content='item', content_rowid='id', tokenize='trigram')`。
  - 其中 `map` 和 `item` 的英文名建 `COLLATE NOCASE` 部分覆盖索引（`idx_map_name_en_nocase`、`idx_item_name_en_nocase`），支持 `name_en = ?1 COLLATE NOCASE` 不区分大小写的精确查找及 1–2 字符短词查找。
- **对象表三语同源列**（列顺序统一为 `_ja`、`_en`、`_zh`，缺失或未翻译时为 `NULL`）：
  - `name_ja, name_en, name_zh`：`unit`、`skill`、`command_skill`、`map`、`island`、`item`、`shop`、`quest`、`quest_board`、`chapter`、`main_quest`、`playable_unit`、`map_unit`；
  - `label_ja, label_en, label_zh`：`save_point_command`；
  - `text_ja, text_en, text_zh`：`quest_prize`、`main_scenario`；
  - `unit_name_ja, unit_name_en, unit_name_zh`：`item_drop`。

示例 SQL：

```sql
-- 1. 按 (ns, key) 一次取三种语言
SELECT ja, en, zh FROM text WHERE ns = 'ST_UnitName' AND key = 'UnitName1';

-- 2. text_fts 按语言列过滤搜索（>= 3 字符）
SELECT t.ns, t.key, t.zh
FROM text_fts
JOIN text AS t ON t.id = text_fts.rowid
WHERE text_fts MATCH 'zh : "恢复药"'
LIMIT 20;

-- 3. 对象表 FTS5 全文搜索（>= 3 字符，列名与对象表一致：name_ja / name_en / name_zh）
SELECT i.id, i.name_ja, i.name_en, i.name_zh
FROM item_fts
JOIN item AS i ON i.id = item_fts.rowid
WHERE item_fts MATCH 'name_en : "Potion"'
ORDER BY i.id
LIMIT 20;

-- 4. map / item 英文不区分大小写精确查找（走 idx_map_name_en_nocase）
SELECT id, name_en, name_zh
FROM map
WHERE name_en = 'grandshelt castle' COLLATE NOCASE
ORDER BY id;

-- 5. 未翻译记录查询（保持每种语言一行）
SELECT unit_id, field, lang, text_ns, text_key, value
FROM unit_untranslated
WHERE lang = 'zh-Hans'
ORDER BY unit_id, field;
```

### 文本与“游戏未翻译”分表

游戏官方的 `Localization/<lang>.json` 里有部分尚未翻译的条目，原文直接留着日文；另有一部分字符串表条目和内联 `FText` 整行都不在任何语言包里。为了遵守**不拿日文冒充别的语言**的原则，同时不丢失只存在于原文里的文本，构建时会把真正翻译过的文本与未翻译/缺语言包的文本分表存放：

- **判定规则**（对 `lang != 'ja'` 的条目）：
  - **语言包里留着日文原文**（与同 `(ns, key)` 的 `ja` 值比较）：
    - 与 `ja` 值**完全相同**且含有日文假名（平假名或片假名，不含中点 `・` 等标点）的，判定为未翻译，依据记为 `same_as_ja_with_kana`；
    - 英文条目（`en` / `en-*`）放宽为：与 `ja` 完全相同且含有任何日文假名或 CJK 汉字的，判定为未翻译，仅含汉字时依据记为 `same_as_ja_with_cjk`；
    - 简体中文条目（`zh-Hans` / `zh-Hans-*` / `zh-CN` / `zh-SG`）与 `ja` 完全相同、不含假名、且至少含有一个不在 GB2312（6,763 个汉字）集合里的汉字（通常是日文字形，如“剣技”“盗賊技”“説明文”）时，判定为未翻译，依据记为 `same_as_ja_with_non_simplified_hanzi`；
    - 取舍：简体中文里与 `ja` 完全相同但**全部由 GB2312 常用简体字组成**的条目（如“恋人”“青年”“兵法”及纯汉字人名、地名），在中文里本身成立，仍当作有效译文保留在 `text.zh` 中。
  - **语言包里没有该条目**（`missing_in_locres`）：
    - 非日文语言包里不存在 `(ns, key)`，但原文存在且非空（字符串表的 `source`、内联 `FText` 的 `SourceString`，或 `ja` 语言包里的非空原文）时，记为未翻译，依据记为 `missing_in_locres`，`value` 存原文；
    - 原文为空（如字符串表里的空占位项）、`CultureInvariant` 或字符串表加载失败的，不记为 `missing_in_locres`。
- **文本分表与来源列 `origin`**：
  - `text(id, ns, key, ja, en, zh, origin)` 按 `(ns, key)` 合并为一行，三列 `ja`、`en`、`zh` 只保留真正翻译过的非日文条目以及全部 `ja` 原文；某语言包里没有该键或判定为未翻译时，对应列为 `NULL`（原始空字符串 `""` 仍保留为 `""`）。新增 `origin TEXT NOT NULL` 标明该行来源，取值三选一：
    - `locres`：来自 `Localization/<lang>.json` 的原有行；
    - `string_table`：`text` 阶段补入，来自 `string_table_entry` 中 `source` 非空且没有对应 locres 行的条目（`ns` 取字符串表的 `ns`，`ja = source`，`en`/`zh` 为 `NULL`），同时写入 `text_untranslated`（`en`、`zh-Hans`，原因为 `missing_in_locres`）；`source` 为空串 `""` 的条目是空的占位项，不属于缺翻译文本，不补入 `text`，也不写入 `text_untranslated`；
    - `inline`：收尾步骤补入，来自各对象表里的内联 `FText`（`ja` 为原文，`en`/`zh` 为 `NULL`）。
  - **内联文本收尾步骤**：所有导入阶段执行完后、写 `stage_report` 与建索引前，扫描全部 `<表名>_untranslated` 伴随表，将 `(text_ns, text_key)` 尚未进入 `text` 的条目按 `(ns, key)` 排序补入 `text`（`origin = 'inline'`）与 `text_fts`，并同步补齐 `text_untranslated` 的 `missing_in_locres` 记录（含仅缺单一语言的内联文本）；若同一个 `(ns, key)` 出现多条不同原文，记录 `build_issue(stage = 'text', kind = 'inline_text_conflict')` 并按字典序取第一条入库。收尾补入的行数合并更新进 `stage_report` 的 `text` 阶段说明。
  - `text_fts` 索引 `text` 的全部三列（包含 `string_table` 与 `inline` 补入的 `ja` 原文，因此可直接全文搜索“道具ショップ”等内联原文），仍不把冒充译文的日文混进非日文列；
  - `text_untranslated(ns, key, lang, value, reason)` 属于稀疏的例外记录，**保持“每种语言一行”不变**，原样保存被判为未翻译或 `missing_in_locres` 的条目，主键 `(ns, key, lang)`，建有 `(lang, ns, key)` 索引；可通过 `GameDb::text_untranslated()` 和 `GameDb::untranslated_texts(lang)` 查询。
- **实体未翻译伴随表**：
  - 所有含按语言解析文本字段（名称、说明、目标、台词等）的 20 张实体表，各配一张 `<表名>_untranslated(<主表主键列>, field, lang, text_ns, text_key, value)`，同样**保持“每种语言一行”不变**，在 `(<主表主键列>, field, lang)` 上建主键，在 `(lang, <主表主键列>, field)` 上建索引；
  - 主表的 `*_ja` / `*_en` / `*_zh`（`name_*`、`label_*`、`text_*`、`unit_name_*`）在对应语言缺失或未翻译时保持 `NULL`；`stage_report.note` 记录 `text_untranslated` 及每张伴随表各语言的行数；
  - 每张伴随表都提供按语言和按主表主键读取的 `GameDb` 方法（例如 `untranslated_items(lang)` / `item_untranslated_fields(item_id)`、`untranslated_skills(lang)` / `skill_untranslated_fields(skill_id)`、`untranslated_talk_lines(lang)` / `talk_line_untranslated_fields(table_path, row)` 等）。
- **读取与解析**：
  - `GameDb::text()`、`GameDb::text_all_langs()`、`GameDb::search_text()`、`GameDb::talk_lines()` 只查 `text`（按语言映射到 `ja` / `en` / `zh` 列），因此不会把未翻译的日文当成其他语言返回；
  - `GameDb::resolve_ftext()` 先查 `text` 中 `origin = 'locres'` 的条目，查不到再查 `text_untranslated`：命中 `same_as_ja_*` 时默认按**缺失**处理，原因为“游戏官方未翻译（该语言文件里是日文原文）”，仅在显式开启 `fallback_to_native` 回落时返回日文原文并标明 `lang = "ja"`；命中 `missing_in_locres` 或无记录时按“本地化表中缺少”处理，回落时标明来源为 `StringTable` 或 `InlineSource`；
  - 读 JSON 的 `ffr_data::TextResolver` 使用完全一致的判定和回落规则，与数据库路径保持对齐。

示例 SQL（列出所有语言包里没有的店名）：

```sql
SELECT
    su.shop_id,
    su.text_ns,
    su.text_key,
    t.ja AS name_ja,
    t.origin,
    tu.reason
FROM shop_untranslated AS su
JOIN text AS t
    ON t.ns = su.text_ns AND t.key = su.text_key
JOIN text_untranslated AS tu
    ON tu.ns = su.text_ns AND tu.key = su.text_key AND tu.lang = su.lang
WHERE su.lang = 'zh-Hans'
  AND su.field = 'name'
  AND tu.reason = 'missing_in_locres'
ORDER BY su.shop_id;
```

### v5 约定

自 schema v5 起，数据库统一各表之间引用键与包路径的格式，使跨表关联可以直接用 SQL `=` 命中索引，不再依赖各自拼接前缀或忽略大小写比较。

1. **包路径一律写完整的 UE 包名**，例如 `/Game/Datatable/Encount/DT_EncountGroup`：
   - 原本相对 `/Game/Datatable/` 存储的列统一补全前缀：`dt_table.path`、`encounter.pool_path`、`enemy_chapter.source_ref`（非宝箱来源）；
   - 文件路径是另一类字段（例如 `asset.path`、`level.path`、`asset.export_path`、`config_entry.file` 中的 `FFRS/Content/….uasset`），保持原样；
   - 对象路径（`包名.对象名`，例如 `string_table.table_id`、`class_ref.normalized`）同样保持原样。
2. **引用列存“规范写法”**：一列引用另一张表的路径时，存入的值与目标表中的写法逐字相同，保证 `=` 可以直接连上。出现大小写分歧时，以资源表 `asset.package_name` 的写法为准（建库内部按不区分大小写的 UE 路径查找解析目标）：
   - 被引用侧（`dt_table.path`、`asset.package_name`、`sequence.path`、`blueprint.path`、`data_asset.path`、`input_action.path`、`input_context.path`）本身存规范写法，不加 `_raw` 列；
   - 引用侧原始写法和规范写法不同时，原文保留在同表的 `<列名>_raw` 列；相同时 `_raw` 为 `NULL`；
   - 找不到目标的悬空引用，规范列保留补全前缀后的原文，`_raw` 为 `NULL`，并照旧写入 `build_issue`。
3. **“没有”一律用 `NULL`**：游戏数据里用 `-1`（或空串、`None`）表示“没有”的引用列，入库时统一转为 `NULL`：
   - 经逐表核对，目标表里确实存在真实主键 `-1` 的行保持不动：`command_skill.id = -1`（`ＮＯＮＥ`，被 `command_skill_untranslated` 引用）、`region.id = -1`（`未設定の地域`）、`inn.id = -1`（`デフォルト`，默认旅店）；
   - 坐标、帧号、时间刻度（如 `sequence_event.time_ticks`）这类数值列里的负数是真实数值，不动；
   - `talk_line.speaker` 将 `""`、`None`、`"-1"` 转为 `NULL`，而 `'空白'` 因对应 `DT_EventUnitAsset` 中的真实行予以保留；
   - `battle_group.battle_event_id` 除 `-1` 外也将 `0` 转为 `NULL`（`DT_BtlEventDataBundle` 最小 `EventId` 为 2，表内唯一 `0` 值为误填，同样表示无战斗事件；该规则仅针对此列）。
4. **列名名副其实**：存路径的列统一叫 `*_path`，存编号的列叫 `*_id`（相关索引同步改名）：
   - 蓝图与类引用列改名：`blueprint_component.blueprint_path`、`widget_node.blueprint_path`、`class_ref.blueprint_path`、`class_ref.ue_class_path`、`map_unit.primary_asset_path`；
   - 游戏本身用字符串作编号的列（如 `talk_event.id = 'C01_003_02'`）仍叫 `id`；枚举字符串（如 `eMapIslandType::Ardra`）保持原样。
5. **新表沿用同一规则**：后续新增的表统一遵守上述四条（引用列存规范写法、“没有”用 `NULL`、列名名副实），多语言列沿用 v4 的 `*_ns`、`*_key` + `*_ja`、`*_en`、`*_zh` 及 `<表名>_untranslated` 结构。

v5 主要列变更对照：

| 类别 | 表与列 |
| --- | --- |
| 补全 `/Game/Datatable/` 并对齐规范大小写（被引用侧） | `dt_table.path`（与 `asset.package_name` 对齐，`Sound/Se` → `Sound/SE`、`Dialog` → `DIalog`、`menu` → `Menu`） |
| 引用路径规范化并新增 `<列>_raw`（9 列） | `encounter.pool_path(_raw)`、`enemy_chapter.source_ref(_raw)`、`asset_ref.to_package(_raw)`、`level.package_path(_raw)`、`level_object.ref_id(_raw)`、`talk_event.sequence_path(_raw)`、`talk_event.talk_table_path(_raw)`、`talk_line.table_path(_raw)`、`map_unit.primary_asset_path(_raw)` |
| 哨兵值改 `NULL`（9 列） | `battle_group.battle_event_id`、`unit_ai.ai_id`、`map.group_id`、`quest_board.quest_id`、`quest_board.quest_board_id`、`quest_board_reward.quest_id`、`map_edge.to_point`、`talk_event_next.choice_index`、`talk_line.speaker` |
| 列名与索引改名（5 列） | `blueprint_component.blueprint_path`、`widget_node.blueprint_path`、`class_ref.blueprint_path`、`class_ref.ue_class_path`、`map_unit.primary_asset_path`（同步更新索引：`idx_blueprint_component_class`、`idx_widget_node_blueprint_ord`、`idx_widget_node_class`、`idx_class_ref_ue_class_path`、`idx_class_ref_blueprint_path`） |
| 宝箱关联与 Actor 奖励列（7 列） | `level_object.treasure_map_id`、`treasure_id`、`treasure_data_map_id`、`treasure_match`（`direct`/`same_map`/`actor_only`/`missing`）、`actor_item_id`、`actor_item_num`、`actor_money`（仅 `kind = 'treasure_box'` 填入，建 `idx_level_object_treasure`、`idx_level_object_treasure_data`、`idx_level_object_treasure_match`、`idx_level_object_actor_item` 索引，宝箱行 `ref_id` 改为 `NULL`） |
| 删冗余名称表、全文索引直挂对象表 | 删 `unit_name`、`skill_name`、`world_name` 及对应 `*_name_fts`；新建 `unit_fts`、`skill_fts`、`map_fts`、`item_fts`（外部内容指向对象表 `name_ja, name_en, name_zh` 与 `id`）；`map`/`item` 英文索引改为 `idx_map_name_en_nocase`、`idx_item_name_en_nocase`（`COLLATE NOCASE`） |

v5 示例 SQL：

```sql
-- 1. 原始数据表与资源表直接用 = 关联（含 Sound/SE、DIalog 等规范大小写）
SELECT dt.path, a.path
FROM dt_table AS dt
JOIN asset AS a ON a.package_name = dt.path
WHERE dt.path LIKE '/Game/Datatable/Asset/Sound/SE/%'
ORDER BY dt.path;

-- 2. 对话台词与数据表直接用 = 关联（无需拼接前缀或忽略大小写）
SELECT l.table_path, l.row, l.speaker
FROM talk_line AS l
JOIN dt_table AS dt ON dt.path = l.table_path
WHERE l.table_path LIKE '%/DIalog/%'
ORDER BY l.table_path, l.ord
LIMIT 10;

-- 3. 查看因大小写规范化而保留原文的引用
SELECT id, sequence_path, sequence_path_raw
FROM talk_event
WHERE sequence_path_raw IS NOT NULL
ORDER BY id
LIMIT 10;

-- 4. 按 NULL 筛选无战斗事件的战斗组
SELECT COUNT(*) FROM battle_group WHERE battle_event_id IS NULL;
```

### 战斗事件、聊天事件、委托任务的子表

`12_events` 阶段（`events`）从导出数据表补充导入战斗事件、聊天事件（ATC）和委托任务子表；路径列统一存完整的规范 UE 包路径（如 `/Game/Datatable/Chat/Text/DT_ATC01_TalkEvent`），空值 / `"None"` / `-1` 占位项存 `NULL` 或过滤不入库：

- **战斗事件**（来源 `Event/BattleEvent/DT_BtlEventDataBundle`）：
  - `battle_event(id, row_key, source_table_path, doc)`：主键 `id` 为游戏内的 `EventId`；
  - `battle_event_trigger(battle_event_id, trigger_ord, condition_kind, parameters, play_condition)`：每个 `eventDataList[]` 一行，`condition_kind` 保留枚举原样（如 `eBtlEventCondition::BattleBegin`），`parameters` 为整数 JSON 数组；
  - `battle_event_play(battle_event_id, trigger_ord, play_ord, talk_event_id, weight, move_type, move_target_point)`：每个 `playSetting.EventList[]` 一行；找不到对应 `talk_event` 时记 `build_issue(kind = 'dangling_talk_event')`。
- **共用战斗事件**（来源 `Event/BattleEvent/DT_BtlCmnEventDataBundle`）：
  - 全战斗共用的教学/触发事件没有 `EventId`（且多行可共用同一 `eventCondition`，例如两行同为 `eBtlEventCondition::AllBreak`），因此单独建 `battle_common_event(row_key, condition_kind, source_table_path, doc)`、`battle_common_event_trigger(common_event_row_key, trigger_ord, condition_kind, parameters, play_condition)`、`battle_common_event_play(common_event_row_key, trigger_ord, play_ord, talk_event_id, weight, move_type, move_target_point)`，既避免 `battle_event.id` 使用代理主键带来关联歧义，又保持与 `battle_event*` 对称的结构。
- **聊天事件（ATC）与台词**（来源 `Chat/Event/CDT_ChatEventData` 及其三张父表，以及 `Chat/` 下全部 `ChatRowData` 台词表）：
  - `chat_event(id, source_table_path, title_ns, title_key, title_ja, title_en, title_zh, talk_table_path, talk_table_path_raw, cue_sheet, is_register_list, is_header_visible, is_header_key_guide_hide, is_header_anim_skip, is_typewriter_effect_skip, is_mysidia_ladar, required_units, on_flags, doc)`：`id` 为行名（如 `ATC01`、`Nawatobi_030`），`source_table_path` 标明实际来源子表；`talk_table_path` 按 `asset.package_name` / `dt_table` 规范化，原始写法不同才填入 `talk_table_path_raw`，缺失时记 `build_issue(kind = 'dangling_chat_table')`；
  - `chat_line(table_path, row, ord, speaker, emotion, text_ns, text_key, text_ja, text_en, text_zh, voice, doc)`：主键 `(table_path, row)`，`ord` 保留导出 JSON 的原始行顺序；与 `TalkEventRowData` 结构不同，不混入 `talk_line`；
  - `chat_event_untranslated`、`chat_line_untranslated`：与现有实体未翻译伴随表结构一致，复用 `TextResolver` 判定。
- **委托任务子表**（来源 `Quest/CDT_QuestBoardData`，过滤全为 `-1` 的占位项与无效目的地）：
  - `quest_board_condition(quest_board_row_key, ord, condition_id, delivery_quantity, destinations)`：`destinations` 为有效目的地的 JSON 数组；
  - `quest_board_event(quest_board_row_key, ord, talk_event_id)`：拆出 `RequestData.EventList[]`，缺失目标记 `build_issue(kind = 'dangling_talk_event')`。

与现有表的关联方式：

- `battle_group.battle_event_id = battle_event.id` → `battle_event_trigger` → `battle_event_play.talk_event_id = talk_event.id` → `talk_line` → `text`；
- `battle_common_event_play.talk_event_id = talk_event.id`；
- `level_object_talk.talk_event_id = chat_event.id` 与 `level_object(kind = 'event_trigger').ref_id = chat_event.id` → `chat_event.talk_table_path = chat_line.table_path`；
- `quest_board_condition.quest_board_row_key = quest_board.row_key`、`quest_board_event.quest_board_row_key = quest_board.row_key` → `quest_board_event.talk_event_id = talk_event.id`。

示例 SQL（查询敌人组 9021 在开战时触发播放的战斗事件对话）：

```sql
SELECT
    bg.id AS battle_group_id,
    bet.condition_kind,
    bet.play_condition,
    bep.talk_event_id,
    tl.ord,
    tl.speaker,
    t.zh AS line_zh
FROM battle_group AS bg
JOIN battle_event AS be ON be.id = bg.battle_event_id
JOIN battle_event_trigger AS bet ON bet.battle_event_id = be.id
JOIN battle_event_play AS bep
    ON bep.battle_event_id = bet.battle_event_id
   AND bep.trigger_ord = bet.trigger_ord
JOIN talk_event AS te ON te.id = bep.talk_event_id
LEFT JOIN talk_line AS tl ON tl.table_path = te.talk_table_path
LEFT JOIN text AS t ON t.ns = tl.text_ns AND t.key = tl.text_key
WHERE bg.id = 9021 AND bet.condition_kind = 'eBtlEventCondition::BattleBegin'
ORDER BY bep.play_ord, tl.ord
LIMIT 10;
```

### 关联登记表（`db_relation`）

自 schema v5 起，数据库在 `db_relation` 表中集中登记所有已声明外键与隐式跨表关联，并在每次建库完成全部导入阶段与索引构建后，逐条统计真实命中率写入库中，方便快速查清表间连法并防止后续改 schema 时把关联改断。

列说明：

| 列名 | 含义 |
| --- | --- |
| `id` | 按 schema 区域顺序稳定分配的自增主键 |
| `from_table` | 来源表名 |
| `from_columns` | 来源列名；多列复合关联用逗号分隔（如 `name_ns,name_key`、`treasure_data_map_id,treasure_id`） |
| `to_table` | 目标表名 |
| `to_columns` | 目标列名；多列时与 `from_columns` 顺序一一对应 |
| `kind` | `declared_fk` 表示 DDL 声明的 `FOREIGN KEY`，`implicit` 表示靠编号或规范路径相连的逻辑关联 |
| `condition` | 仅对来源表部分行成立时的 SQL 过滤条件（如 `kind = 'treasure_box' AND treasure_match IN ('direct', 'same_map')`、`talk_event_id LIKE 'ATC%'`），全表适用时为 `NULL` |
| `ref_count` | 来源列全部非 `NULL` 且满足 `condition` 的行数 |
| `hit_count` | 上述行中能在目标表找到对应行的数量 |
| `note` | 该条关联的中文说明（包括已知未上线内容或特殊情况） |

命令行工具 `ffr-db relations`：

```bash
# 查看库内所有登记关联的引用数、命中数和命中率（支持 --json）
ffr-db relations <db> [--json]

# 按 (from_table, from_columns, to_table, to_columns, condition) 对齐比较新旧两库；
# 只要有关联命中率下降，或旧库存在而新库缺失，就逐条打印并以非零退出码结束
ffr-db relations --compare <old.sqlite> <new.sqlite> [--json]
```

如果被查的库不含 `db_relation` 表（例如旧版 v4 库），命令会给出明确提示并以非零退出码退出。

示例 SQL（查看 `level_object` 能连到哪些表及各自命中率）：

```sql
SELECT
    from_columns,
    to_table,
    to_columns,
    condition,
    ref_count,
    hit_count,
    ROUND(100.0 * hit_count / NULLIF(ref_count, 0), 1) AS hit_pct,
    note
FROM db_relation
WHERE from_table = 'level_object'
ORDER BY id;
```

## 4. 索引

- 每张表的主键；关系表两端各建索引；对象表三语名字列（`*_ja`、`*_en`、`*_zh`）与分类列建索引；
- `text_fts`（列 `ja, en, zh`）与 `unit_fts`、`skill_fts`、`map_fts`、`item_fts`（列 `name_ja, name_en, name_zh`）：三列 FTS5 trigram 外部内容索引，直接指向各自基表（`content='<table>', content_rowid='id'`），>= 3 字符的子串搜索按语言用 FTS5 列过滤（不限语言搜全部三列）；
- 1–2 字符短词子串搜索走 `text` 及对象表（`unit`、`skill`、`map`、`item`）上的各语言部分覆盖索引（`WHERE <col> IS NOT NULL`）；`map` 与 `item` 的英文不区分大小写精确查找与短词查找走 `idx_map_name_en_nocase`、`idx_item_name_en_nocase`（`COLLATE NOCASE`）；
- `actor_rtree`：R*Tree，用来查“某关卡里某个坐标附近有什么”；
- 原始数据表在 `(table_id, row_name)` 上有主键索引；以后某个 JSON 字段查得多，再加表达式索引；
- **每个读取函数都有测试，用 `EXPLAIN QUERY PLAN` 确认走了索引**，不允许在大表上全表扫描。

## 5. 构建

```
ffr-db build [--export DIR] [--full DIR] [--inventory DIR] [--maps DIR]
             [--jmap FILE]... [--snapshots DIR] [--stages a,b,...] [--out FILE]
```

- 默认输入都在 `$FFR_DEPS/ffr/` 下，默认输出是 `$FFR_DEPS/ffr/db/ffr.sqlite`；`.jmap` 和快照目录要显式给出，`--jmap` 可以给多次（合并，冲突以后给的为准）；
- 阶段顺序：`text`、`datatable`、`battle`、`world`、`assets`、`reflection`、`input_ui`、`levels`、`sequences`、`snapshots`、`links`、`events`；每段一个事务；
- 某段的输入不存在时，这一段跳过，并在 `stage_report` 里写明原因；
- 先写临时文件，全部成功后再替换目标文件；数据装完建索引，随后统计并写入 `db_relation`，最后 `ANALYZE`、`VACUUM`；
- 悬空引用（比如单位引用了不存在的招式）写进 `build_issue`，构建结束时汇总打印；
- **来源清单的规范化哈希**：`source.manifest_sha256` 在计算导出目录 `manifest.json` 的 SHA-256 前，会先递归剔除与数据语义无关的易变键（`startedAt`、`finishedAt`、`elapsedSeconds`、`elapsedMs`、`generatedAt`、`jobs`、`usmapSha256`）并按字典序重排 JSON 对象键，原始文件哈希仅记录在旁路 `<db>.manifest.json` 中。剔除 `usmapSha256` 是因为同一份类型表在不同机器或不同转储中生成的文件字节可能不同，`.usmap` 的身份已由建库报告（`*.build.json`）与 `known-builds.json` 另行记录；若 `.usmap` 语义内容真的不同，导出数据表本身会跟着变化并反映在内容哈希中。

## 6. 读取

```rust
let db = GameDb::open(path)?;          // 只读打开，检查表结构版本（当前 v5）
let bat = db.unit(2)?;                 // Option<Unit>
let skills = db.skills_of_unit(2)?;    // Vec<UnitSkillEntry>
let src = db.item_sources(item_id)?;   // 宝箱、商店、任务奖励……
let hits = db.search_text("钢蝠", Some("zh-Hans"), 20)?;
let near = db.actors_near(level, pos, 1500.0)?;
```

- 只读连接：`query_only`、`mmap`、较大的页缓存；语句用 `prepare_cached` 复用；
- `GameDb` 可以跨线程共享（内部是小连接池）；
- 表结构版本和程序不一致时直接报错，提示重新构建，不会读旧格式。

命令行：`ffr-db stats`（各表行数和文件大小）、`ffr-db relations`（列出关联命中率或 `--compare` 比较两库）、`ffr-db sql "<SELECT …>"`（只读查询）、`ffr-db explain "<SELECT …>"`（看执行计划）、`ffr-db bench`（常用读取函数的耗时）。

## 7. 部署

数据库在开发机上构建（不带 `--snapshots`），把单个文件复制到游戏机的数据目录；`ffr-module --db <文件>` 使用它，默认 `$FFR_DEPS/ffr/db/ffr.sqlite`。只有显式给 `--data-dir` 且不给 `--db` 时，`ffr-module` 才走读导出 JSON 的老路径（留作对照）；两个都给会报错。

## 8. 实测（11-25，开发机）

- 完整构建（不含快照，两份 jmap）：约 10 秒，库文件约 610 MB，`build_issue` 约 4,400 条（大多是解析不到的软引用，原因都写在 `detail` 里）；加 `--snapshots` 会再大约 620 MB；
- `GameDb::open` 约 2 ms；单个对象的读取 p99 不到 0.3 ms；文本搜索两字约 2 ms（走 `LIKE`）、四字约 0.07 ms（走 FTS5）；按坐标查附近对象约 2 ms；
- `ffr-module` 第一次调用数据工具：数据库约 3 ms，导出 JSON 约 18–74 ms；进程内存约 12 MB，导出 JSON 约 30–97 MB。
