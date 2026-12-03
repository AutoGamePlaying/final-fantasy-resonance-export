-- 12_events: Battle events, battle common events, chat events (ATC), chat dialogue lines,
-- untranslated companion tables, and quest board condition/event subtables.

CREATE TABLE battle_event (
    id INTEGER PRIMARY KEY,
    row_key TEXT NOT NULL,
    source_table_path TEXT NOT NULL,
    doc TEXT NOT NULL
);

CREATE TABLE battle_event_trigger (
    battle_event_id INTEGER NOT NULL,
    trigger_ord INTEGER NOT NULL,
    condition_kind TEXT NOT NULL,
    parameters TEXT NOT NULL,
    play_condition TEXT,
    PRIMARY KEY (battle_event_id, trigger_ord)
);

CREATE TABLE battle_event_play (
    battle_event_id INTEGER NOT NULL,
    trigger_ord INTEGER NOT NULL,
    play_ord INTEGER NOT NULL,
    talk_event_id TEXT NOT NULL,
    weight INTEGER NOT NULL,
    move_type TEXT,
    move_target_point TEXT,
    PRIMARY KEY (battle_event_id, trigger_ord, play_ord)
);

CREATE TABLE battle_common_event (
    row_key TEXT PRIMARY KEY,
    condition_kind TEXT NOT NULL,
    source_table_path TEXT NOT NULL,
    doc TEXT NOT NULL
);

CREATE TABLE battle_common_event_trigger (
    common_event_row_key TEXT NOT NULL,
    trigger_ord INTEGER NOT NULL,
    condition_kind TEXT NOT NULL,
    parameters TEXT NOT NULL,
    play_condition TEXT,
    PRIMARY KEY (common_event_row_key, trigger_ord)
);

CREATE TABLE battle_common_event_play (
    common_event_row_key TEXT NOT NULL,
    trigger_ord INTEGER NOT NULL,
    play_ord INTEGER NOT NULL,
    talk_event_id TEXT NOT NULL,
    weight INTEGER NOT NULL,
    move_type TEXT,
    move_target_point TEXT,
    PRIMARY KEY (common_event_row_key, trigger_ord, play_ord)
);

CREATE TABLE chat_event (
    id TEXT PRIMARY KEY,
    source_table_path TEXT NOT NULL,
    title_ns TEXT,
    title_key TEXT,
    title_ja TEXT,
    title_en TEXT,
    title_zh TEXT,
    talk_table_path TEXT,
    talk_table_path_raw TEXT,
    cue_sheet TEXT,
    is_register_list INTEGER NOT NULL CHECK (is_register_list IN (0, 1)),
    is_header_visible INTEGER NOT NULL CHECK (is_header_visible IN (0, 1)),
    is_header_key_guide_hide INTEGER NOT NULL CHECK (is_header_key_guide_hide IN (0, 1)),
    is_header_anim_skip INTEGER NOT NULL CHECK (is_header_anim_skip IN (0, 1)),
    is_typewriter_effect_skip INTEGER NOT NULL CHECK (is_typewriter_effect_skip IN (0, 1)),
    is_mysidia_ladar INTEGER NOT NULL CHECK (is_mysidia_ladar IN (0, 1)),
    required_units TEXT NOT NULL,
    on_flags TEXT NOT NULL,
    doc TEXT NOT NULL
);

CREATE TABLE chat_line (
    table_path TEXT NOT NULL,
    row TEXT NOT NULL,
    ord INTEGER NOT NULL,
    speaker TEXT,
    emotion TEXT NOT NULL,
    text_ns TEXT,
    text_key TEXT,
    text_ja TEXT,
    text_en TEXT,
    text_zh TEXT,
    voice TEXT,
    doc TEXT NOT NULL,
    PRIMARY KEY (table_path, row)
);

CREATE TABLE chat_event_untranslated (
    chat_event_id TEXT NOT NULL,
    field TEXT NOT NULL,
    lang TEXT NOT NULL,
    text_ns TEXT NOT NULL,
    text_key TEXT NOT NULL,
    value TEXT NOT NULL,
    PRIMARY KEY (chat_event_id, field, lang)
);

CREATE TABLE chat_line_untranslated (
    table_path TEXT NOT NULL,
    row TEXT NOT NULL,
    field TEXT NOT NULL,
    lang TEXT NOT NULL,
    text_ns TEXT NOT NULL,
    text_key TEXT NOT NULL,
    value TEXT NOT NULL,
    PRIMARY KEY (table_path, row, field, lang)
);

CREATE TABLE quest_board_condition (
    quest_board_row_key TEXT NOT NULL,
    ord INTEGER NOT NULL,
    condition_id INTEGER,
    delivery_quantity INTEGER,
    destinations TEXT NOT NULL,
    PRIMARY KEY (quest_board_row_key, ord)
);

CREATE TABLE quest_board_event (
    quest_board_row_key TEXT NOT NULL,
    ord INTEGER NOT NULL,
    talk_event_id TEXT NOT NULL,
    PRIMARY KEY (quest_board_row_key, ord)
);
