-- 00_meta indexes (created after bulk data import).

CREATE INDEX idx_build_issue_stage_kind ON build_issue(stage, kind);
CREATE INDEX idx_build_issue_kind ON build_issue(kind);
CREATE INDEX idx_build_issue_subject ON build_issue(subject);

CREATE INDEX idx_db_relation_from_table ON db_relation(from_table, id);
CREATE INDEX idx_db_relation_to_table ON db_relation(to_table, id);
