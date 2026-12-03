-- 12_events indexes: executed after bulk import.

CREATE INDEX idx_battle_event_row_key ON battle_event(row_key);
CREATE INDEX idx_battle_event_source_table_path ON battle_event(source_table_path);

CREATE INDEX idx_battle_event_trigger_condition ON battle_event_trigger(condition_kind, battle_event_id, trigger_ord);

CREATE INDEX idx_battle_event_play_talk_event ON battle_event_play(talk_event_id, battle_event_id, trigger_ord, play_ord);

CREATE INDEX idx_battle_common_event_condition ON battle_common_event(condition_kind, row_key);

CREATE INDEX idx_battle_common_event_trigger_condition ON battle_common_event_trigger(condition_kind, common_event_row_key, trigger_ord);

CREATE INDEX idx_battle_common_event_play_talk_event ON battle_common_event_play(talk_event_id, common_event_row_key, trigger_ord, play_ord);

CREATE INDEX idx_chat_event_source_table_path ON chat_event(source_table_path, id);
CREATE INDEX idx_chat_event_talk_table_path ON chat_event(talk_table_path, id);
CREATE INDEX idx_chat_event_title_ja ON chat_event(title_ja);
CREATE INDEX idx_chat_event_title_en ON chat_event(title_en);
CREATE INDEX idx_chat_event_title_zh ON chat_event(title_zh);
CREATE INDEX idx_chat_event_title_key ON chat_event(title_ns, title_key);

CREATE INDEX idx_chat_line_table_ord ON chat_line(table_path, ord);
CREATE INDEX idx_chat_line_speaker ON chat_line(speaker, table_path, ord);
CREATE INDEX idx_chat_line_text_key ON chat_line(text_ns, text_key);

CREATE INDEX idx_chat_event_untranslated_lang ON chat_event_untranslated(lang, chat_event_id, field);
CREATE INDEX idx_chat_line_untranslated_lang ON chat_line_untranslated(lang, table_path, row, field);

CREATE INDEX idx_quest_board_condition_id ON quest_board_condition(condition_id, quest_board_row_key, ord);

CREATE INDEX idx_quest_board_event_talk_event ON quest_board_event(talk_event_id, quest_board_row_key, ord);
