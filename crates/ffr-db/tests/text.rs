use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::Instant;

use ffr_data::world::WorldData;
use ffr_data::{
    DataStore, FTextValue, ResolveOptions, TextResolver, TextSource, UNTRANSLATED_REASON,
    UNTRANSLATED_REASON_CJK, UNTRANSLATED_REASON_KANA, UNTRANSLATED_REASON_MISSING_IN_LOCRES,
    UNTRANSLATED_REASON_NON_SIMPLIFIED_HANZI, untranslated_reason_code,
};
use ffr_db::query::text::sql as text_sql;
use ffr_db::testing::{
    assert_db_uses_index, build_fixture_db, build_fixture_db_stages, build_temp_db,
    fixture_area_dir,
};
use ffr_db::{BuildInputs, BuildOptions, Stage, UntranslatedField, UntranslatedTextEntry, build};
use rusqlite::params;

const TABLE_ID: &str = "/Game/Datatable/Strings/Fake/ST_Fake.ST_Fake";

#[test]
fn localized_lookup_and_search_use_indexes() {
    let test_db =
        build_fixture_db_stages("text", Some(vec![Stage::Text])).expect("build text fixture");
    let db = test_db.db();

    let text_stage = test_db
        .report()
        .stages
        .iter()
        .find(|s| s.stage == "text")
        .expect("text stage report");
    assert!(
        text_stage
            .note
            .contains("text=8(locres=7, string_table=1, inline=0)")
            && text_stage
                .note
                .contains("text_untranslated=7(en=4, zh-Hans=3)"),
        "stage_report.note missing text / text_untranslated counts: {}",
        text_stage.note
    );

    // `text` has one row per (ns, key) with `ja`, `en`, `zh`, `origin` columns;
    // `text_language` maps BCP-47 tags to column names.
    let text_cols: Vec<String> = db
        .query_readonly_json("SELECT name FROM pragma_table_info('text') ORDER BY cid")
        .expect("pragma_table_info(text)")
        .into_iter()
        .map(|row| row["name"].as_str().expect("col name").to_owned())
        .collect();
    assert_eq!(
        text_cols,
        vec!["id", "ns", "key", "ja", "en", "zh", "origin"]
    );

    let lang_map: Vec<(String, String)> = db
        .query_readonly_json("SELECT lang, column_name FROM text_language ORDER BY lang")
        .expect("query text_language")
        .into_iter()
        .map(|row| {
            (
                row["lang"].as_str().expect("lang").to_owned(),
                row["column_name"].as_str().expect("column_name").to_owned(),
            )
        })
        .collect();
    assert_eq!(
        lang_map,
        vec![
            ("en".to_owned(), "en".to_owned()),
            ("ja".to_owned(), "ja".to_owned()),
            ("zh-Hans".to_owned(), "zh".to_owned()),
        ]
    );

    assert_eq!(
        db.text("FakeTextNamespace", "Greeting", "zh-Hans")
            .expect("zh text"),
        Some("钢蝠".to_owned())
    );
    assert_eq!(
        db.text("FakeTextNamespace", "Greeting", "en")
            .expect("en text"),
        Some("Steel bat".to_owned())
    );
    assert_eq!(
        db.text("FakeTextNamespace", "Missing", "zh-Hans")
            .expect("missing text"),
        None
    );

    // Untranslated entries are excluded from `text` and placed in `text_untranslated`.
    assert_eq!(
        db.text("FakeTextNamespace", "UntranslatedKana", "zh-Hans")
            .expect("untranslated zh text"),
        None
    );
    assert_eq!(
        db.text("FakeTextNamespace", "UntranslatedKana", "en")
            .expect("untranslated en text"),
        None
    );
    assert_eq!(
        db.text("FakeTextNamespace", "UntranslatedKana", "ja")
            .expect("ja text"),
        Some("テスト未翻訳の技".to_owned())
    );
    // Pure Hanzi identical to ja is kept in `text` for zh-Hans, moved to `text_untranslated` for en.
    assert_eq!(
        db.text("FakeTextNamespace", "SameKanjiName", "zh-Hans")
            .expect("same kanji zh text"),
        Some("白虎".to_owned())
    );
    assert_eq!(
        db.text("FakeTextNamespace", "SameKanjiName", "en")
            .expect("same kanji en text"),
        None
    );
    assert_eq!(
        db.text("FakeTextNamespace", "SameKanjiName", "ja")
            .expect("same kanji ja text"),
        Some("白虎".to_owned())
    );

    assert_eq!(
        db.text_untranslated("FakeTextNamespace", "Greeting", "zh-Hans")
            .expect("translated greeting not in text_untranslated"),
        None
    );
    assert_eq!(
        db.text_untranslated("FakeTextNamespace", "UntranslatedKana", "zh-Hans")
            .expect("untranslated kana zh"),
        Some(UntranslatedTextEntry {
            ns: "FakeTextNamespace".to_owned(),
            key: "UntranslatedKana".to_owned(),
            lang: "zh-Hans".to_owned(),
            value: "テスト未翻訳の技".to_owned(),
            reason: UNTRANSLATED_REASON_KANA.to_owned(),
        })
    );
    assert_eq!(
        db.text_untranslated("FakeTextNamespace", "UntranslatedKana", "en")
            .expect("untranslated kana en"),
        Some(UntranslatedTextEntry {
            ns: "FakeTextNamespace".to_owned(),
            key: "UntranslatedKana".to_owned(),
            lang: "en".to_owned(),
            value: "テスト未翻訳の技".to_owned(),
            reason: UNTRANSLATED_REASON_KANA.to_owned(),
        })
    );
    assert_eq!(
        db.text_untranslated("FakeTextNamespace", "SameKanjiName", "zh-Hans")
            .expect("pure hanzi zh not untranslated"),
        None
    );
    assert_eq!(
        db.text_untranslated("FakeTextNamespace", "SameKanjiName", "en")
            .expect("pure hanzi en untranslated"),
        Some(UntranslatedTextEntry {
            ns: "FakeTextNamespace".to_owned(),
            key: "SameKanjiName".to_owned(),
            lang: "en".to_owned(),
            value: "白虎".to_owned(),
            reason: UNTRANSLATED_REASON_CJK.to_owned(),
        })
    );
    assert_eq!(
        db.untranslated_texts("zh-Hans")
            .expect("all untranslated zh-Hans"),
        vec![
            UntranslatedTextEntry {
                ns: "FakeTextNamespace".to_owned(),
                key: "SourceOnly".to_owned(),
                lang: "zh-Hans".to_owned(),
                value: "源だけの文章".to_owned(),
                reason: UNTRANSLATED_REASON_MISSING_IN_LOCRES.to_owned(),
            },
            UntranslatedTextEntry {
                ns: "FakeTextNamespace".to_owned(),
                key: "UntranslatedKana".to_owned(),
                lang: "zh-Hans".to_owned(),
                value: "テスト未翻訳の技".to_owned(),
                reason: UNTRANSLATED_REASON_KANA.to_owned(),
            },
            UntranslatedTextEntry {
                ns: "InlineNs".to_owned(),
                key: "UntranslatedInline".to_owned(),
                lang: "zh-Hans".to_owned(),
                value: "仮の未翻訳メッセージ".to_owned(),
                reason: UNTRANSLATED_REASON_KANA.to_owned(),
            },
        ]
    );
    assert_eq!(
        db.untranslated_texts("en").expect("all untranslated en"),
        vec![
            UntranslatedTextEntry {
                ns: "FakeTextNamespace".to_owned(),
                key: "SameKanjiName".to_owned(),
                lang: "en".to_owned(),
                value: "白虎".to_owned(),
                reason: UNTRANSLATED_REASON_CJK.to_owned(),
            },
            UntranslatedTextEntry {
                ns: "FakeTextNamespace".to_owned(),
                key: "SourceOnly".to_owned(),
                lang: "en".to_owned(),
                value: "源だけの文章".to_owned(),
                reason: UNTRANSLATED_REASON_MISSING_IN_LOCRES.to_owned(),
            },
            UntranslatedTextEntry {
                ns: "FakeTextNamespace".to_owned(),
                key: "UntranslatedKana".to_owned(),
                lang: "en".to_owned(),
                value: "テスト未翻訳の技".to_owned(),
                reason: UNTRANSLATED_REASON_KANA.to_owned(),
            },
            UntranslatedTextEntry {
                ns: "InlineNs".to_owned(),
                key: "UntranslatedInline".to_owned(),
                lang: "en".to_owned(),
                value: "仮の未翻訳メッセージ".to_owned(),
                reason: UNTRANSLATED_REASON_KANA.to_owned(),
            },
        ]
    );
    assert!(
        db.untranslated_texts("ja")
            .expect("ja never untranslated")
            .is_empty()
    );

    let all = db
        .text_all_langs("FakeTextNamespace", "Greeting")
        .expect("all languages");
    assert_eq!(
        all,
        vec![
            ("en".to_owned(), "Steel bat".to_owned()),
            ("ja".to_owned(), "鋼の蝙蝠".to_owned()),
            ("zh-Hans".to_owned(), "钢蝠".to_owned()),
        ]
    );
    assert_eq!(
        db.text_all_langs("FakeTextNamespace", "UntranslatedKana")
            .expect("untranslated all langs"),
        vec![("ja".to_owned(), "テスト未翻訳の技".to_owned())]
    );
    assert_eq!(
        db.text_all_langs("FakeTextNamespace", "SameKanjiName")
            .expect("same kanji all langs"),
        vec![
            ("ja".to_owned(), "白虎".to_owned()),
            ("zh-Hans".to_owned(), "白虎".to_owned()),
        ]
    );

    let short = db
        .search_text("钢蝠", Some("zh-Hans"), 20)
        .expect("two-character LIKE search");
    assert_eq!(short.len(), 1);
    assert_eq!(short[0].key, "Greeting");
    let long = db
        .search_text("钢铁蝙", Some("zh-Hans"), 20)
        .expect("three-character FTS search");
    assert_eq!(long.len(), 2);
    assert!(long.iter().any(|hit| hit.key == "LongText"));
    assert!(long.iter().any(|hit| hit.key == "InlineKey"));
    assert_eq!(
        db.search_text("deep", Some("en"), 20)
            .expect("English FTS search")
            .len(),
        1
    );
    let literal = db
        .search_text("%_", Some("zh-Hans"), 20)
        .expect("LIKE metacharacters are literal");
    assert_eq!(literal.len(), 1);
    assert_eq!(literal[0].key, "Literal");

    // `text_fts` and `search_text` only index `text` (translated entries + native `ja`).
    let fts_untrans = db
        .search_text("未翻訳の", None, 20)
        .expect("FTS search for untranslated text");
    assert_eq!(fts_untrans.len(), 1);
    assert_eq!(fts_untrans[0].key, "UntranslatedKana");
    assert_eq!(fts_untrans[0].lang, "ja");
    assert!(
        db.search_text("未翻訳の", Some("zh-Hans"), 20)
            .expect("zh-Hans search excludes untranslated")
            .is_empty()
    );
    let like_kanji = db
        .search_text("白虎", None, 20)
        .expect("LIKE search for same-kanji name");
    assert_eq!(like_kanji.len(), 2);
    assert_eq!(
        like_kanji
            .iter()
            .map(|h| h.lang.as_str())
            .collect::<Vec<_>>(),
        vec!["ja", "zh-Hans"]
    );

    assert!(
        db.search_text("", None, 20)
            .expect("empty query")
            .is_empty()
    );
    assert!(
        db.search_text("钢蝠", None, 0)
            .expect("zero limit")
            .is_empty()
    );

    assert_db_uses_index(
        db,
        text_sql::TEXT_BY_KEY_JA,
        params!["FakeTextNamespace", "Greeting"],
        &["text"],
    );
    assert_db_uses_index(
        db,
        text_sql::TEXT_BY_KEY_EN,
        params!["FakeTextNamespace", "Greeting"],
        &["text"],
    );
    assert_db_uses_index(
        db,
        text_sql::TEXT_BY_KEY_ZH,
        params!["FakeTextNamespace", "Greeting"],
        &["text"],
    );
    assert_db_uses_index(
        db,
        text_sql::TEXT_LOCRES_BY_KEY_JA,
        params!["FakeTextNamespace", "Greeting"],
        &["text"],
    );
    assert_db_uses_index(
        db,
        text_sql::TEXT_LOCRES_BY_KEY_EN,
        params!["FakeTextNamespace", "Greeting"],
        &["text"],
    );
    assert_db_uses_index(
        db,
        text_sql::TEXT_LOCRES_BY_KEY_ZH,
        params!["FakeTextNamespace", "Greeting"],
        &["text"],
    );
    assert_db_uses_index(
        db,
        "SELECT ns, key FROM text WHERE origin = ?1",
        ["string_table"],
        &["text"],
    );
    assert_db_uses_index(
        db,
        text_sql::TEXT_ALL_LANGS,
        params!["FakeTextNamespace", "Greeting"],
        &["text"],
    );
    assert_db_uses_index(
        db,
        "SELECT ns, key, lang, value, reason FROM text_untranslated \
         WHERE ns = ?1 AND key = ?2 AND lang = ?3",
        params!["FakeTextNamespace", "UntranslatedKana", "zh-Hans"],
        &["text_untranslated"],
    );
    assert_db_uses_index(
        db,
        "SELECT ns, key, lang, value, reason FROM text_untranslated \
         WHERE lang = ?1 ORDER BY ns, key",
        ["zh-Hans"],
        &["text_untranslated"],
    );
    assert_db_uses_index(
        db,
        "SELECT value, reason FROM text_untranslated WHERE ns = ?1 AND key = ?2 AND lang = ?3",
        params!["FakeTextNamespace", "UntranslatedKana", "zh-Hans"],
        &["text_untranslated"],
    );
    assert_db_uses_index(
        db,
        text_sql::SEARCH_TEXT_FTS_JA,
        params!["ja : \"未翻訳\"", 20_i64],
        &["text_fts", "text"],
    );
    assert_db_uses_index(
        db,
        text_sql::SEARCH_TEXT_FTS_EN,
        params!["en : \"deep\"", 20_i64],
        &["text_fts", "text"],
    );
    assert_db_uses_index(
        db,
        text_sql::SEARCH_TEXT_FTS_ZH,
        params!["zh : \"钢铁蝙\"", 20_i64],
        &["text_fts", "text"],
    );
    assert_db_uses_index(
        db,
        text_sql::SEARCH_TEXT_FTS_ALL,
        params!["\"钢铁蝙\"", 20_i64],
        &["text_fts", "text"],
    );
    assert_db_uses_index(
        db,
        text_sql::SEARCH_TEXT_LIKE_JA,
        params!["%白虎%", 20_i64],
        &["text"],
    );
    assert_db_uses_index(
        db,
        text_sql::SEARCH_TEXT_LIKE_EN,
        params!["%ba%", 20_i64],
        &["text"],
    );
    assert_db_uses_index(
        db,
        text_sql::SEARCH_TEXT_LIKE_ZH,
        params!["%钢蝠%", 20_i64],
        &["text"],
    );
    assert_db_uses_index(
        db,
        text_sql::SEARCH_TEXT_LIKE_ALL,
        params!["%钢蝠%", 20_i64],
        &["text"],
    );
}

#[test]
fn resolve_ftext_matches_text_resolver_for_every_shape_and_branch() {
    let test_db =
        build_fixture_db_stages("text", Some(vec![Stage::Text])).expect("build text fixture");
    let db = test_db.db();
    let export = fixture_area_dir("text").join("export");
    let resolver = TextResolver::new(export);
    let values = vec![
        FTextValue::StringTable {
            table_id: TABLE_ID.to_owned(),
            key: "Greeting".to_owned(),
            source_string: None,
            localized_string: None,
        },
        FTextValue::StringTable {
            table_id: TABLE_ID.to_owned(),
            key: "UntranslatedKana".to_owned(),
            source_string: None,
            localized_string: None,
        },
        FTextValue::StringTable {
            table_id: TABLE_ID.to_owned(),
            key: "SameKanjiName".to_owned(),
            source_string: None,
            localized_string: None,
        },
        FTextValue::StringTable {
            table_id: TABLE_ID.to_owned(),
            key: "SourceOnly".to_owned(),
            source_string: Some("不应优先使用".to_owned()),
            localized_string: None,
        },
        FTextValue::StringTable {
            table_id: TABLE_ID.to_owned(),
            key: "MissingKey".to_owned(),
            source_string: Some("也不能使用".to_owned()),
            localized_string: None,
        },
        FTextValue::StringTable {
            table_id: "/Game/Datatable/Strings/Fake/ST_Missing.ST_Missing".to_owned(),
            key: "Key".to_owned(),
            source_string: None,
            localized_string: None,
        },
        FTextValue::StringTable {
            table_id: "/Engine/ST_Bad.ST_Bad".to_owned(),
            key: "Key".to_owned(),
            source_string: None,
            localized_string: None,
        },
        FTextValue::Inline {
            namespace: "InlineNs".to_owned(),
            key: "InlineKey".to_owned(),
            source_string: Some("内联ソース".to_owned()),
            localized_string: None,
        },
        FTextValue::Inline {
            namespace: "InlineNs".to_owned(),
            key: "UntranslatedInline".to_owned(),
            source_string: None,
            localized_string: None,
        },
        FTextValue::Inline {
            namespace: "InlineNs".to_owned(),
            key: "UntranslatedInline".to_owned(),
            source_string: Some("仮の未翻訳メッセージ".to_owned()),
            localized_string: None,
        },
        FTextValue::Inline {
            namespace: "InlineNs".to_owned(),
            key: "MissingInline".to_owned(),
            source_string: Some("缺失翻译的源文".to_owned()),
            localized_string: None,
        },
        FTextValue::Inline {
            namespace: String::new(),
            key: "MissingWithoutSource".to_owned(),
            source_string: None,
            localized_string: None,
        },
        FTextValue::CultureInvariant {
            value: Some("LV 99".to_owned()),
        },
        FTextValue::CultureInvariant { value: None },
    ];

    for value in &values {
        for language in ["zh-Hans", "en", "ja", "ko", "bad/lang"] {
            for options in [ResolveOptions::default(), ResolveOptions::with_fallback()] {
                let expected = resolver.resolve_with(value, Some(language), options);
                let actual = db
                    .resolve_ftext(value, language, options)
                    .expect("database resolution");
                assert_eq!(
                    actual, expected,
                    "value={value:?}, language={language}, options={options:?}"
                );
            }
        }
    }

    // Explicit checks for untranslated strict-missing and ja-fallback semantics.
    let untrans_st = &values[1];
    let strict_zh = db
        .resolve_ftext(untrans_st, "zh-Hans", ResolveOptions::default())
        .expect("strict untranslated zh");
    assert_eq!(strict_zh.text, None);
    assert_eq!(strict_zh.lang, None);
    assert_eq!(strict_zh.source, TextSource::Missing);
    assert_eq!(strict_zh.reason.as_deref(), Some(UNTRANSLATED_REASON));

    let fb_zh = db
        .resolve_ftext(untrans_st, "zh-Hans", ResolveOptions::with_fallback())
        .expect("fallback untranslated zh");
    assert_eq!(fb_zh.text.as_deref(), Some("テスト未翻訳の技"));
    assert_eq!(fb_zh.lang.as_deref(), Some("ja"));
    assert_eq!(fb_zh.source, TextSource::Localization);
    assert!(fb_zh.is_fallback());

    let kanji_st = &values[2];
    let kanji_zh = db
        .resolve_ftext(kanji_st, "zh-Hans", ResolveOptions::default())
        .expect("same kanji zh");
    assert_eq!(kanji_zh.text.as_deref(), Some("白虎"));
    assert_eq!(kanji_zh.lang.as_deref(), Some("zh-Hans"));
    let kanji_en = db
        .resolve_ftext(kanji_st, "en", ResolveOptions::default())
        .expect("same kanji en strict");
    assert_eq!(kanji_en.text, None);
    assert_eq!(kanji_en.reason.as_deref(), Some(UNTRANSLATED_REASON));
    let kanji_en_fb = db
        .resolve_ftext(kanji_st, "en", ResolveOptions::with_fallback())
        .expect("same kanji en fallback");
    assert_eq!(kanji_en_fb.text.as_deref(), Some("白虎"));
    assert_eq!(kanji_en_fb.lang.as_deref(), Some("ja"));

    assert_db_uses_index(
        db,
        text_sql::TEXT_LANGUAGE_COLUMN,
        ["zh-Hans"],
        &["text_language"],
    );
    assert_db_uses_index(
        db,
        "SELECT ns FROM string_table WHERE table_id = ?1",
        [TABLE_ID],
        &["string_table"],
    );
    assert_db_uses_index(
        db,
        "SELECT source FROM string_table_entry WHERE table_id = ?1 AND key = ?2",
        params![TABLE_ID, "SourceOnly"],
        &["string_table_entry"],
    );
}

#[test]
fn battle_stage_sets_untranslated_name_zh_to_null_and_keeps_pure_hanzi() {
    let temp = tempfile::tempdir().expect("create temp workspace");
    let export_copy = temp.path().join("export");
    copy_dir_recursive(&fixture_area_dir("battle").join("export"), &export_copy);

    let loc_dir = export_copy.join("Localization");
    let mut ja: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(loc_dir.join("ja.json")).expect("read ja.json"))
            .expect("parse ja.json");
    let mut zh: serde_json::Value = serde_json::from_str(
        &fs::read_to_string(loc_dir.join("zh-Hans.json")).expect("read zh-Hans.json"),
    )
    .expect("parse zh-Hans.json");
    let mut en: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(loc_dir.join("en.json")).expect("read en.json"))
            .expect("parse en.json");

    // Unit 9101: zh-Hans left as Japanese kana (same as ja) -> name_zh must become NULL and
    // unit_untranslated must record it.
    let ja_9101 = ja["ST_UnitName"]["UnitName9101"]
        .as_str()
        .expect("ja 9101")
        .to_owned();
    zh["ST_UnitName"]["UnitName9101"] = serde_json::Value::String(ja_9101.clone());
    // Unit 9201: pure Hanzi identical across ja/zh-Hans/en -> kept for zh-Hans, dropped for en.
    for doc in [&mut ja, &mut zh, &mut en] {
        doc["ST_UnitName"]["UnitName9201"] = serde_json::Value::String("青龙".to_owned());
    }
    // Skill 95001 name (zh-Hans) & Skill 95002 description (en) left as Japanese kana.
    let ja_skill_name = ja["ST_SkillName"]["SkillName95001"]
        .as_str()
        .expect("ja skill 95001")
        .to_owned();
    zh["ST_SkillName"]["SkillName95001"] = serde_json::Value::String(ja_skill_name.clone());
    let ja_skill_desc = ja["ST_SkillDescription"]["SkillDescription95002"]
        .as_str()
        .expect("ja skill desc 95002")
        .to_owned();
    en["ST_SkillDescription"]["SkillDescription95002"] =
        serde_json::Value::String(ja_skill_desc.clone());
    // CommandSkill 1 name (zh-Hans) left as Japanese kana.
    let ja_cmd_name = ja["ST_CommandSkillName"]["CmdName1"]
        .as_str()
        .expect("ja cmd 1")
        .to_owned();
    zh["ST_CommandSkillName"]["CmdName1"] = serde_json::Value::String(ja_cmd_name.clone());

    fs::write(
        loc_dir.join("ja.json"),
        serde_json::to_string_pretty(&ja).expect("serialize ja"),
    )
    .expect("write ja.json");
    fs::write(
        loc_dir.join("zh-Hans.json"),
        serde_json::to_string_pretty(&zh).expect("serialize zh"),
    )
    .expect("write zh-Hans.json");
    fs::write(
        loc_dir.join("en.json"),
        serde_json::to_string_pretty(&en).expect("serialize en"),
    )
    .expect("write en.json");

    let test_db = build_temp_db(
        "battle-untranslated-name-zh",
        BuildInputs {
            export: Some(export_copy),
            ..BuildInputs::default()
        },
        Some(vec![Stage::Text, Stage::Battle]),
    )
    .expect("build temp battle db");
    let db = test_db.db();

    let rows = db
        .query_readonly_json(
            "SELECT id, name_ja, name_en, name_zh FROM unit WHERE id IN (9101, 9201) ORDER BY id",
        )
        .expect("query unit names");
    assert_eq!(rows.len(), 2);
    assert_eq!(rows[0]["id"], 9101);
    assert_eq!(rows[0]["name_ja"].as_str(), Some(ja_9101.as_str()));
    assert!(!rows[0]["name_en"].is_null());
    assert!(
        rows[0]["name_zh"].is_null(),
        "untranslated Japanese kana must become NULL name_zh: {:?}",
        rows[0]
    );
    assert_eq!(rows[1]["id"], 9201);
    assert_eq!(rows[1]["name_ja"].as_str(), Some("青龙"));
    assert!(
        rows[1]["name_en"].is_null(),
        "untranslated CJK in en must become NULL name_en: {:?}",
        rows[1]
    );
    assert_eq!(rows[1]["name_zh"].as_str(), Some("青龙"));

    let fts_9101 = db
        .query_readonly_json(
            "SELECT u.id FROM unit_fts JOIN unit u ON u.id = unit_fts.rowid \
             WHERE unit_fts MATCH 'name_zh : \"テスト\"'",
        )
        .expect("unit_fts untranslated zh lookup");
    assert!(
        fts_9101.is_empty(),
        "untranslated Japanese in zh must not be indexed in unit_fts.name_zh"
    );
    let fts_9201 = db
        .query_readonly_json(
            "SELECT u.id FROM unit_fts JOIN unit u ON u.id = unit_fts.rowid \
             WHERE unit_fts MATCH 'name_en : \"青龙\"'",
        )
        .expect("unit_fts untranslated en lookup");
    assert!(
        fts_9201.is_empty(),
        "untranslated CJK in en must not be indexed in unit_fts.name_en"
    );

    // Companion tables record every untranslated entity field cleanly (including unit 9204,
    // which is absent from `zh-Hans.json` in the battle fixture).
    assert_eq!(
        db.untranslated_units("zh-Hans")
            .expect("untranslated units zh"),
        vec![
            UntranslatedField {
                key: 9101,
                field: "name".to_owned(),
                lang: "zh-Hans".to_owned(),
                text_ns: "ST_UnitName".to_owned(),
                text_key: "UnitName9101".to_owned(),
                value: ja_9101.clone(),
            },
            UntranslatedField {
                key: 9204,
                field: "description".to_owned(),
                lang: "zh-Hans".to_owned(),
                text_ns: "ST_UnitDescription".to_owned(),
                text_key: "UnitDescription9204".to_owned(),
                value: "テスト用未訳".to_owned(),
            },
            UntranslatedField {
                key: 9204,
                field: "name".to_owned(),
                lang: "zh-Hans".to_owned(),
                text_ns: "ST_UnitName".to_owned(),
                text_key: "UnitName9204".to_owned(),
                value: "テスト未訳敵".to_owned(),
            },
        ]
    );
    assert_eq!(
        db.unit_untranslated_fields(9101).expect("unit 9101 fields"),
        vec![UntranslatedField {
            key: 9101,
            field: "name".to_owned(),
            lang: "zh-Hans".to_owned(),
            text_ns: "ST_UnitName".to_owned(),
            text_key: "UnitName9101".to_owned(),
            value: ja_9101,
        }]
    );
    assert_eq!(
        db.unit_untranslated_fields(9201).expect("unit 9201 fields"),
        vec![UntranslatedField {
            key: 9201,
            field: "name".to_owned(),
            lang: "en".to_owned(),
            text_ns: "ST_UnitName".to_owned(),
            text_key: "UnitName9201".to_owned(),
            value: "青龙".to_owned(),
        }]
    );

    assert_eq!(
        db.untranslated_skills("zh-Hans")
            .expect("untranslated skills zh"),
        vec![UntranslatedField {
            key: 95001,
            field: "name".to_owned(),
            lang: "zh-Hans".to_owned(),
            text_ns: "ST_SkillName".to_owned(),
            text_key: "SkillName95001".to_owned(),
            value: ja_skill_name.clone(),
        }]
    );
    assert_eq!(
        db.skill_untranslated_fields(95002)
            .expect("skill 95002 fields"),
        vec![UntranslatedField {
            key: 95002,
            field: "description".to_owned(),
            lang: "en".to_owned(),
            text_ns: "ST_SkillDescription".to_owned(),
            text_key: "SkillDescription95002".to_owned(),
            value: ja_skill_desc,
        }]
    );
    assert_eq!(
        db.untranslated_command_skills("zh-Hans")
            .expect("untranslated command skills zh"),
        vec![UntranslatedField {
            key: 1,
            field: "name".to_owned(),
            lang: "zh-Hans".to_owned(),
            text_ns: "ST_CommandSkillName".to_owned(),
            text_key: "CmdName1".to_owned(),
            value: ja_cmd_name.clone(),
        }]
    );
    assert_eq!(
        db.command_skill_untranslated_fields(1)
            .expect("cmd 1 fields"),
        vec![UntranslatedField {
            key: 1,
            field: "name".to_owned(),
            lang: "zh-Hans".to_owned(),
            text_ns: "ST_CommandSkillName".to_owned(),
            text_key: "CmdName1".to_owned(),
            value: ja_cmd_name,
        }]
    );

    let battle_stage = test_db
        .report()
        .stages
        .iter()
        .find(|s| s.stage == "battle")
        .expect("battle stage report");
    assert!(
        battle_stage
            .note
            .contains("unit_untranslated(en=1, zh-Hans=3)")
            && battle_stage
                .note
                .contains("skill_untranslated(en=1, zh-Hans=1)")
            && battle_stage
                .note
                .contains("command_skill_untranslated(en=0, zh-Hans=1)"),
        "battle stage_report.note missing companion counts: {}",
        battle_stage.note
    );
}

#[test]
fn world_and_links_stages_populate_companion_untranslated_tables() {
    // 1. World stage: mark one key per text-bearing world table as untranslated Japanese.
    let temp_world = tempfile::tempdir().expect("temp world dir");
    let world_export = temp_world.path().join("export");
    copy_dir_recursive(&fixture_area_dir("world").join("export"), &world_export);
    let loc_dir = world_export.join("Localization");
    let ja: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(loc_dir.join("ja.json")).expect("read ja"))
            .expect("parse ja");
    let mut zh: serde_json::Value = serde_json::from_str(
        &fs::read_to_string(loc_dir.join("zh-Hans.json")).expect("read zh-Hans"),
    )
    .expect("parse zh-Hans");
    let mut en: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(loc_dir.join("en.json")).expect("read en"))
            .expect("parse en");

    for key in [
        "Map_Harbor",
        "Island_North",
        "SP_Save",
        "Item_Herb",
        "Shop_Item",
        "Quest_Lantern",
        "Quest_Bonus_Text",
        "QB_Deliver",
        "Chapter_1",
        "Main_1020_Goal",
    ] {
        zh["ST_FakeWorld"][key] = ja["ST_FakeWorld"][key].clone();
    }
    en["ST_FakeWorld"]["Item_Herb_Desc"] = ja["ST_FakeWorld"]["Item_Herb_Desc"].clone();
    zh["ST_UnitName"]["UnitName9001"] = ja["ST_UnitName"]["UnitName9001"].clone();
    zh["ST_UnitName"]["UnitName9101"] = ja["ST_UnitName"]["UnitName9101"].clone();

    fs::write(
        loc_dir.join("zh-Hans.json"),
        serde_json::to_string_pretty(&zh).expect("serialize zh"),
    )
    .expect("write zh-Hans");
    fs::write(
        loc_dir.join("en.json"),
        serde_json::to_string_pretty(&en).expect("serialize en"),
    )
    .expect("write en");

    let world_db = build_temp_db(
        "world-untranslated-companions",
        BuildInputs {
            export: Some(world_export),
            ..BuildInputs::default()
        },
        Some(vec![Stage::Text, Stage::World]),
    )
    .expect("build world temp db");
    let wdb = world_db.db();

    assert!(!wdb.untranslated_maps("zh-Hans").unwrap().is_empty());
    assert!(!wdb.untranslated_islands("zh-Hans").unwrap().is_empty());
    assert!(
        !wdb.untranslated_save_point_commands("zh-Hans")
            .unwrap()
            .is_empty()
    );
    // Item 1 (herb name in zh-Hans, description in en) plus fixture item 9500 (inline seed name
    // `FAKE_SEED_NAME` missing from both `en` and `zh-Hans`).
    let zh_items = wdb.untranslated_items("zh-Hans").unwrap();
    let en_items = wdb.untranslated_items("en").unwrap();
    assert_eq!(zh_items.len(), 2);
    assert_eq!(zh_items[0].field, "name");
    assert_eq!(zh_items[1].key, 9500);
    assert_eq!(zh_items[1].value, "未翻訳の種");
    assert_eq!(en_items.len(), 2);
    assert_eq!(en_items[0].field, "description");
    assert_eq!(en_items[1].key, 9500);
    assert_eq!(
        wdb.item_untranslated_fields(zh_items[0].key).unwrap().len(),
        2
    );
    assert!(!wdb.untranslated_shops("zh-Hans").unwrap().is_empty());
    assert!(!wdb.untranslated_quests("zh-Hans").unwrap().is_empty());
    assert!(!wdb.untranslated_quest_prizes("zh-Hans").unwrap().is_empty());
    assert!(!wdb.untranslated_quest_boards("zh-Hans").unwrap().is_empty());
    assert!(!wdb.untranslated_chapters("zh-Hans").unwrap().is_empty());
    assert!(
        !wdb.untranslated_main_scenarios("zh-Hans")
            .unwrap()
            .is_empty()
    );
    assert!(!wdb.untranslated_main_quests("zh-Hans").unwrap().is_empty());
    assert!(
        !wdb.untranslated_playable_units("zh-Hans")
            .unwrap()
            .is_empty()
    );
    assert!(!wdb.untranslated_item_drops("zh-Hans").unwrap().is_empty());

    let world_stage = world_db
        .report()
        .stages
        .iter()
        .find(|s| s.stage == "world")
        .expect("world stage report");
    assert!(
        world_stage
            .note
            .contains("item_untranslated(en=2, zh-Hans=2)")
            && world_stage
                .note
                .contains("map_untranslated(en=0, zh-Hans=1)")
            && world_stage
                .note
                .contains("item_drop_untranslated(en=0, zh-Hans=2)"),
        "world stage_report.note missing companion counts: {}",
        world_stage.note
    );

    // 2. Links stage: mark one talk line (zh-Hans & en) and one playable map_unit (zh-Hans)
    // as untranslated Japanese.
    let temp_links = tempfile::tempdir().expect("temp links dir");
    let links_root = temp_links.path().join("links");
    copy_dir_recursive(&fixture_area_dir("links"), &links_root);
    let lloc = links_root.join("export/Localization");
    let lja: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(lloc.join("ja.json")).expect("read links ja"))
            .expect("parse links ja");
    let mut lzh: serde_json::Value = serde_json::from_str(
        &fs::read_to_string(lloc.join("zh-Hans.json")).expect("read links zh-Hans"),
    )
    .expect("parse links zh-Hans");
    let mut len: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(lloc.join("en.json")).expect("read links en"))
            .expect("parse links en");

    lzh["ST_MockStory"]["L1"] = lja["ST_MockStory"]["L1"].clone();
    len["ST_MockStory"]["L1"] = lja["ST_MockStory"]["L1"].clone();
    lzh["ST_MockWorld"]["UNIT_1001"] = lja["ST_MockWorld"]["UNIT_1001"].clone();

    fs::write(
        lloc.join("zh-Hans.json"),
        serde_json::to_string_pretty(&lzh).expect("serialize links zh"),
    )
    .expect("write links zh");
    fs::write(
        lloc.join("en.json"),
        serde_json::to_string_pretty(&len).expect("serialize links en"),
    )
    .expect("write links en");

    let links_db = build_temp_db(
        "links-untranslated-companions",
        BuildInputs {
            export: Some(links_root.join("export")),
            ..BuildInputs::default()
        },
        Some(vec![
            Stage::Text,
            Stage::Datatable,
            Stage::World,
            Stage::Links,
        ]),
    )
    .expect("build links temp db");
    let ldb = links_db.db();

    // Both `L1` (mutated `same_as_ja_with_kana`) and `L3_UNTRANS` (`missing_in_locres`) appear.
    let zh_lines = ldb.untranslated_talk_lines("zh-Hans").unwrap();
    assert_eq!(zh_lines.len(), 2);
    let l1_line = zh_lines
        .iter()
        .find(|l| l.text_key == "L1")
        .expect("L1 untranslated talk line");
    assert_eq!(l1_line.field, "text");
    assert_eq!(l1_line.text_ns, "ST_MockStory");
    let (tp, row_k) = &l1_line.key;
    assert_eq!(
        ldb.talk_line_untranslated_fields(tp, row_k).unwrap().len(),
        2
    );
    assert!(zh_lines.iter().any(|l| l.text_key == "L3_UNTRANS"));
    let resolved_lines = ldb.talk_lines("EV_STORY_01", "zh-Hans").unwrap();
    let first_line = resolved_lines
        .iter()
        .find(|l| l.text_key.as_deref() == Some("L1"))
        .expect("L1 talk line exists");
    assert_eq!(
        first_line.text, None,
        "untranslated talk line must resolve to None"
    );

    let zh_mu = ldb.untranslated_map_units("zh-Hans").unwrap();
    assert_eq!(zh_mu.len(), 1);
    assert_eq!(zh_mu[0].field, "name");
    assert_eq!(
        ldb.map_unit_untranslated_fields(zh_mu[0].key).unwrap(),
        zh_mu
    );
    let mu = ldb
        .map_unit(zh_mu[0].key)
        .unwrap()
        .expect("map_unit exists");
    assert_eq!(
        mu.name_zh, None,
        "untranslated map_unit name_zh must be None"
    );

    let links_stage = links_db
        .report()
        .stages
        .iter()
        .find(|s| s.stage == "links")
        .expect("links stage report");
    assert!(
        links_stage
            .note
            .contains("talk_line_untranslated(en=2, zh-Hans=2)")
            && links_stage
                .note
                .contains("map_unit_untranslated(en=0, zh-Hans=1)"),
        "links stage_report.note missing companion counts: {}",
        links_stage.note
    );
}

#[test]
fn wide_multilingual_tables_match_long_per_language_expansion() {
    // 1. `text`: synthetic localization files covering normal 3-lang entries, empty-string values,
    //    missing languages, untranslated kana, pure GB2312 Hanzi, and non-GB2312 Japanese kanji.
    let temp = tempfile::tempdir().expect("create temp export");
    let export_dir = temp.path().join("export");
    let loc_dir = export_dir.join("Localization");
    fs::create_dir_all(&loc_dir).expect("create Localization dir");

    let ja_doc = serde_json::json!({
        "NS_Equiv": {
            "Normal": "鉄の剣",
            "EmptyTrans": "空欄テスト",
            "JaOnly": "日本語のみ",
            "UntransKana": "ポーション",
            "SameGb2312": "白虎",
            "NonGb2312": "剣技",
        }
    });
    let en_doc = serde_json::json!({
        "NS_Equiv": {
            "Normal": "Iron Sword",
            "EmptyTrans": "",
            "NoJa": "English Only Key",
            "UntransKana": "ポーション",
            "SameGb2312": "白虎",
            "NonGb2312": "剣技",
        }
    });
    let zh_doc = serde_json::json!({
        "NS_Equiv": {
            "Normal": "铁剑",
            "EmptyTrans": "",
            "NoJa": "仅中英文键",
            "UntransKana": "ポーション",
            "SameGb2312": "白虎",
            "NonGb2312": "剣技",
        }
    });

    for (file, doc) in [
        ("ja.json", &ja_doc),
        ("en.json", &en_doc),
        ("zh-Hans.json", &zh_doc),
    ] {
        fs::write(
            loc_dir.join(file),
            serde_json::to_string_pretty(doc).expect("serialize loc"),
        )
        .expect("write loc");
    }

    // Compute the expected v3-style "one row per language" expansion directly from JSON.
    let mut expected_long_text: BTreeSet<(String, String, String, String)> = BTreeSet::new();
    let mut expected_untranslated: BTreeSet<(String, String, String, String, String)> =
        BTreeSet::new();
    for (lang, doc) in [("ja", &ja_doc), ("en", &en_doc), ("zh-Hans", &zh_doc)] {
        for (ns, entries) in doc.as_object().expect("root object") {
            for (key, val) in entries.as_object().expect("ns object") {
                let value = val.as_str().expect("string value");
                if lang != "ja"
                    && let Some(ja_val) = ja_doc
                        .get(ns)
                        .and_then(|m| m.get(key))
                        .and_then(|v| v.as_str())
                    && let Some(reason) = untranslated_reason_code(lang, value, Some(ja_val))
                {
                    expected_untranslated.insert((
                        ns.clone(),
                        key.clone(),
                        lang.to_owned(),
                        value.to_owned(),
                        reason.to_owned(),
                    ));
                    continue;
                }
                expected_long_text.insert((
                    ns.clone(),
                    key.clone(),
                    lang.to_owned(),
                    value.to_owned(),
                ));
            }
        }
    }
    // Keys present in `ja` with non-empty source but absent from a loaded non-native locres are
    // recorded in `text_untranslated` with reason `missing_in_locres`.
    for (ns, entries) in ja_doc.as_object().expect("ja root object") {
        for (key, val) in entries.as_object().expect("ja ns object") {
            let ja_val = val.as_str().expect("ja string");
            if ja_val.is_empty() {
                continue;
            }
            for (lang, doc) in [("en", &en_doc), ("zh-Hans", &zh_doc)] {
                if doc.get(ns).and_then(|m| m.get(key)).is_none() {
                    expected_untranslated.insert((
                        ns.clone(),
                        key.clone(),
                        lang.to_owned(),
                        ja_val.to_owned(),
                        UNTRANSLATED_REASON_MISSING_IN_LOCRES.to_owned(),
                    ));
                }
            }
        }
    }

    let text_db = build_temp_db(
        "wide-vs-long-text",
        BuildInputs {
            export: Some(export_dir),
            ..BuildInputs::default()
        },
        Some(vec![Stage::Text]),
    )
    .expect("build wide-vs-long text db");
    let tdb = text_db.db();

    // Unpivot v4 wide `text(ns, key, ja, en, zh)` back to `(ns, key, lang, value)`.
    let actual_long_text: BTreeSet<(String, String, String, String)> = tdb
        .query_readonly_json(
            "SELECT ns, key, 'ja' AS lang, ja AS value FROM text WHERE ja IS NOT NULL \
             UNION ALL \
             SELECT ns, key, 'en' AS lang, en AS value FROM text WHERE en IS NOT NULL \
             UNION ALL \
             SELECT ns, key, 'zh-Hans' AS lang, zh AS value FROM text WHERE zh IS NOT NULL",
        )
        .expect("unpivot wide text")
        .into_iter()
        .map(|row| {
            (
                row["ns"].as_str().expect("ns").to_owned(),
                row["key"].as_str().expect("key").to_owned(),
                row["lang"].as_str().expect("lang").to_owned(),
                row["value"].as_str().expect("value").to_owned(),
            )
        })
        .collect();
    assert_eq!(actual_long_text, expected_long_text);

    // Empty strings stay "" (not NULL), and non-GB2312 Hanzi is recorded in `text_untranslated`.
    assert_eq!(
        tdb.text("NS_Equiv", "EmptyTrans", "en").expect("empty en"),
        Some(String::new())
    );
    assert_eq!(
        tdb.text("NS_Equiv", "EmptyTrans", "zh-Hans")
            .expect("empty zh"),
        Some(String::new())
    );
    assert_eq!(
        tdb.text_untranslated("NS_Equiv", "NonGb2312", "zh-Hans")
            .expect("non-gb2312 zh")
            .map(|e| e.reason),
        Some(UNTRANSLATED_REASON_NON_SIMPLIFIED_HANZI.to_owned())
    );
    let actual_untranslated: BTreeSet<(String, String, String, String, String)> = tdb
        .query_readonly_json("SELECT ns, key, lang, value, reason FROM text_untranslated")
        .expect("read text_untranslated")
        .into_iter()
        .map(|row| {
            (
                row["ns"].as_str().expect("ns").to_owned(),
                row["key"].as_str().expect("key").to_owned(),
                row["lang"].as_str().expect("lang").to_owned(),
                row["value"].as_str().expect("value").to_owned(),
                row["reason"].as_str().expect("reason").to_owned(),
            )
        })
        .collect();
    assert_eq!(actual_untranslated, expected_untranslated);

    // 2. `unit` and `skill`: wide unpivot equals long per-language expansion directly on object tables.
    let battle_export = fixture_area_dir("battle").join("export");
    let battle_db = build_fixture_db_stages("battle", Some(vec![Stage::Text, Stage::Battle]))
        .expect("build battle fixture");
    let bdb = battle_db.db();
    let battle_store = DataStore::new(&battle_export);
    let battle = battle_store.battle().expect("load battle fixture");
    let battle_resolver = battle_store.text_resolver();

    let mut expected_unit_names: BTreeSet<(i64, String, String)> = BTreeSet::new();
    for unit in &battle.units {
        for lang in ["en", "ja", "zh-Hans"] {
            if let Some(name) = battle_resolver
                .resolve_with(&unit.name, Some(lang), ResolveOptions::default())
                .text
                .filter(|s| !s.is_empty())
            {
                expected_unit_names.insert((unit.id, lang.to_owned(), name));
            }
        }
    }
    let actual_unit_names: BTreeSet<(i64, String, String)> = bdb
        .query_readonly_json(
            "SELECT id, 'ja' AS lang, name_ja AS name FROM unit WHERE name_ja IS NOT NULL \
             UNION ALL \
             SELECT id, 'en' AS lang, name_en AS name FROM unit WHERE name_en IS NOT NULL \
             UNION ALL \
             SELECT id, 'zh-Hans' AS lang, name_zh AS name FROM unit WHERE name_zh IS NOT NULL",
        )
        .expect("unpivot unit names")
        .into_iter()
        .map(|row| {
            (
                row["id"].as_i64().expect("id"),
                row["lang"].as_str().expect("lang").to_owned(),
                row["name"].as_str().expect("name").to_owned(),
            )
        })
        .collect();
    assert_eq!(actual_unit_names, expected_unit_names);

    let mut expected_skill_names: BTreeSet<(i64, String, String)> = BTreeSet::new();
    for skill in &battle.skills {
        for lang in ["en", "ja", "zh-Hans"] {
            if let Some(name) = battle_resolver
                .resolve_with(&skill.name, Some(lang), ResolveOptions::default())
                .text
                .filter(|s| !s.is_empty())
            {
                expected_skill_names.insert((skill.id, lang.to_owned(), name));
            }
        }
    }
    let actual_skill_names: BTreeSet<(i64, String, String)> = bdb
        .query_readonly_json(
            "SELECT id, 'ja' AS lang, name_ja AS name FROM skill WHERE name_ja IS NOT NULL \
             UNION ALL \
             SELECT id, 'en' AS lang, name_en AS name FROM skill WHERE name_en IS NOT NULL \
             UNION ALL \
             SELECT id, 'zh-Hans' AS lang, name_zh AS name FROM skill WHERE name_zh IS NOT NULL",
        )
        .expect("unpivot skill names")
        .into_iter()
        .map(|row| {
            (
                row["id"].as_i64().expect("id"),
                row["lang"].as_str().expect("lang").to_owned(),
                row["name"].as_str().expect("name").to_owned(),
            )
        })
        .collect();
    assert_eq!(actual_skill_names, expected_skill_names);

    // 3. `map` and `item`: wide unpivot equals long per-language expansion directly on object tables.
    let world_export = fixture_area_dir("world").join("export");
    let world_db = build_fixture_db_stages("world", Some(vec![Stage::Text, Stage::World]))
        .expect("build world fixture");
    let wdb = world_db.db();
    let world_store = DataStore::new(&world_export);
    let world = WorldData::from_store(&world_store).expect("load world fixture");
    let world_resolver = world_store.text_resolver();

    let mut expected_world_names: BTreeSet<(String, i64, String, String)> = BTreeSet::new();
    for map in world.maps() {
        for lang in ["en", "ja", "zh-Hans"] {
            if let Some(name) = world_resolver
                .resolve_with(&map.name, Some(lang), ResolveOptions::default())
                .text
                .filter(|s| !s.is_empty())
            {
                expected_world_names.insert(("map".to_owned(), map.id, lang.to_owned(), name));
            }
        }
    }
    for item in world.items() {
        for lang in ["en", "ja", "zh-Hans"] {
            if let Some(name) = world_resolver
                .resolve_with(&item.name, Some(lang), ResolveOptions::default())
                .text
                .filter(|s| !s.is_empty())
            {
                expected_world_names.insert(("item".to_owned(), item.id, lang.to_owned(), name));
            }
        }
    }
    let actual_world_names: BTreeSet<(String, i64, String, String)> = wdb
        .query_readonly_json(
            "SELECT 'map' AS entity_kind, id AS entity_id, 'ja' AS lang, name_ja AS name FROM map WHERE name_ja IS NOT NULL \
             UNION ALL \
             SELECT 'map' AS entity_kind, id AS entity_id, 'en' AS lang, name_en AS name FROM map WHERE name_en IS NOT NULL \
             UNION ALL \
             SELECT 'map' AS entity_kind, id AS entity_id, 'zh-Hans' AS lang, name_zh AS name FROM map WHERE name_zh IS NOT NULL \
             UNION ALL \
             SELECT 'item' AS entity_kind, id AS entity_id, 'ja' AS lang, name_ja AS name FROM item WHERE name_ja IS NOT NULL \
             UNION ALL \
             SELECT 'item' AS entity_kind, id AS entity_id, 'en' AS lang, name_en AS name FROM item WHERE name_en IS NOT NULL \
             UNION ALL \
             SELECT 'item' AS entity_kind, id AS entity_id, 'zh-Hans' AS lang, name_zh AS name FROM item WHERE name_zh IS NOT NULL",
        )
        .expect("unpivot map and item names")
        .into_iter()
        .map(|row| {
            (
                row["entity_kind"].as_str().expect("entity_kind").to_owned(),
                row["entity_id"].as_i64().expect("entity_id"),
                row["lang"].as_str().expect("lang").to_owned(),
                row["name"].as_str().expect("name").to_owned(),
            )
        })
        .collect();
    assert_eq!(actual_world_names, expected_world_names);

    // 4. Verify deleted derived name tables are gone, all 5 FTS5 tables have expected columns
    //    and pass FTS5 integrity-check, and all 17 object tables have consecutive (_ja, _en, _zh)
    //    sibling columns in that exact order.
    let full_db = build_fixture_db("links").expect("build full links fixture");
    let fdb = full_db.db();
    for dropped in [
        "unit_name",
        "unit_name_fts",
        "skill_name",
        "skill_name_fts",
        "world_name",
        "world_name_fts",
    ] {
        let found = fdb
            .query_readonly_json(&format!(
                "SELECT name FROM sqlite_master WHERE name = '{dropped}'"
            ))
            .expect("check dropped table");
        assert!(
            found.is_empty(),
            "deprecated table '{dropped}' must not exist in schema v5"
        );
    }

    for (fts, expected_cols) in [
        ("text_fts", vec!["ja", "en", "zh"]),
        ("unit_fts", vec!["name_ja", "name_en", "name_zh"]),
        ("skill_fts", vec!["name_ja", "name_en", "name_zh"]),
        ("map_fts", vec!["name_ja", "name_en", "name_zh"]),
        ("item_fts", vec!["name_ja", "name_en", "name_zh"]),
    ] {
        let cols: Vec<String> = fdb
            .query_readonly_json(&format!(
                "SELECT name FROM pragma_table_info('{fts}') ORDER BY cid"
            ))
            .expect("pragma_table_info fts")
            .into_iter()
            .map(|r| r["name"].as_str().expect("col").to_owned())
            .collect();
        assert_eq!(cols, expected_cols, "FTS5 columns for {fts}");
    }
    {
        let rw_conn = rusqlite::Connection::open(full_db.path()).expect("open rw for fts check");
        for fts in ["text_fts", "unit_fts", "skill_fts", "map_fts", "item_fts"] {
            rw_conn
                .execute(
                    &format!("INSERT INTO {fts}({fts}) VALUES('integrity-check')"),
                    [],
                )
                .unwrap_or_else(|err| panic!("{fts} integrity-check failed: {err}"));
        }
    }

    let sibling_checks = [
        ("unit", "name"),
        ("skill", "name"),
        ("command_skill", "name"),
        ("map", "name"),
        ("island", "name"),
        ("save_point_command", "label"),
        ("item", "name"),
        ("shop", "name"),
        ("quest", "name"),
        ("quest_prize", "text"),
        ("quest_board", "name"),
        ("chapter", "name"),
        ("main_scenario", "text"),
        ("main_quest", "name"),
        ("playable_unit", "name"),
        ("item_drop", "unit_name"),
        ("map_unit", "name"),
    ];
    for (table, prefix) in sibling_checks {
        let cols: Vec<String> = fdb
            .query_readonly_json(&format!(
                "SELECT name FROM pragma_table_info('{table}') ORDER BY cid"
            ))
            .expect("pragma_table_info object table")
            .into_iter()
            .map(|r| r["name"].as_str().expect("col").to_owned())
            .collect();
        let ja_col = format!("{prefix}_ja");
        let en_col = format!("{prefix}_en");
        let zh_col = format!("{prefix}_zh");
        let pos = cols
            .iter()
            .position(|c| c == &ja_col)
            .unwrap_or_else(|| panic!("{table} missing {ja_col}: {cols:?}"));
        assert_eq!(
            &cols[pos..pos + 3],
            &[ja_col, en_col, zh_col],
            "{table} sibling columns must be ordered (_ja, _en, _zh): {cols:?}"
        );
    }
}

fn copy_dir_recursive(src: &Path, dst: &Path) {
    fs::create_dir_all(dst).expect("create dir");
    for entry in fs::read_dir(src).expect("read dir") {
        let entry = entry.expect("dir entry");
        let src_path = entry.path();
        let dst_path = dst.join(entry.file_name());
        if entry.file_type().expect("file type").is_dir() {
            copy_dir_recursive(&src_path, &dst_path);
        } else {
            fs::copy(&src_path, &dst_path).expect("copy file");
        }
    }
}

#[test]
fn real_data_short_and_trigram_search_timings() {
    let export = real_export();
    let Some(export) = export else {
        eprintln!("跳过真实文本搜索计时：.deps/ffr/export 不存在");
        return;
    };
    let test_db = build_temp_db(
        "real-text-search",
        BuildInputs {
            export: Some(export),
            ..BuildInputs::default()
        },
        Some(vec![Stage::Text]),
    )
    .expect("build real text database");
    for query in ["钢蝠", "钢铁蝙"] {
        let start = Instant::now();
        let hits = test_db
            .db()
            .search_text(query, Some("zh-Hans"), 20)
            .expect("search real text");
        let millis = start.elapsed().as_secs_f64() * 1000.0;
        println!("真实搜索 {query:?}：{} 条，{millis:.3} ms", hits.len());
    }
}

fn real_export() -> Option<PathBuf> {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../.deps/ffr/export");
    path.join("Localization/zh-Hans.json")
        .is_file()
        .then_some(path)
}

#[test]
fn missing_in_locres_backfills_string_table_inline_partial_empty_and_conflicts() {
    let temp = tempfile::tempdir().expect("create temp workspace");
    let export_dir = temp.path().join("export");
    copy_dir_recursive(&fixture_area_dir("links").join("export"), &export_dir);

    let loc_dir = export_dir.join("Localization");
    let dt_dir = export_dir.join("FFRS/Content/Datatable");

    // 1. Add StringTable entries:
    //    - `ST_ONLY_NONEMPTY`: absent from all locres, non-empty source -> `origin='string_table'`
    //      + `text_untranslated` for `en` & `zh-Hans` with `missing_in_locres`.
    //    - `ST_ONLY_EMPTY`: absent from all locres, empty source `""` -> placeholder slot,
    //      skipped from both `text` and `text_untranslated`.
    //    - `ST_PARTIAL_EN`: translated in `en.json`, absent from `ja.json` & `zh-Hans.json` ->
    //      `origin='locres'`, `text_untranslated` ONLY for `zh-Hans`.
    let st_world_path = dt_dir.join("Strings/ST_MockWorld.json");
    let mut st_world: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(&st_world_path).expect("read ST_MockWorld"))
            .expect("parse ST_MockWorld");
    let st_entries = st_world[0]["StringTable"]["KeysToEntries"]
        .as_object_mut()
        .expect("ST_MockWorld KeysToEntries");
    st_entries.insert(
        "ST_ONLY_NONEMPTY".to_owned(),
        serde_json::Value::String("文字列テーブル原文".to_owned()),
    );
    st_entries.insert(
        "ST_ONLY_EMPTY".to_owned(),
        serde_json::Value::String(String::new()),
    );
    st_entries.insert(
        "ST_PARTIAL_EN".to_owned(),
        serde_json::Value::String("片言語テーブル原文".to_owned()),
    );
    fs::write(
        &st_world_path,
        serde_json::to_string_pretty(&st_world).expect("serialize ST_MockWorld"),
    )
    .expect("write ST_MockWorld");

    // 2. Mutate locres files to include:
    //    - `ST_MockWorld/ST_PARTIAL_EN` ONLY in `en.json`
    //    - `InlinePartial/CHAT_PARTIAL` ONLY in `en.json`
    //    - `ST_MockWorld/SAME_KANA` (`same_as_ja_with_kana`) and `ST_MockWorld/SAME_HANZI`
    //      (`same_as_ja_with_cjk` in en, valid in zh-Hans) to confirm existing rules stay intact.
    let mut ja: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(loc_dir.join("ja.json")).expect("read ja"))
            .expect("parse ja");
    let mut en: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(loc_dir.join("en.json")).expect("read en"))
            .expect("parse en");
    let mut zh: serde_json::Value = serde_json::from_str(
        &fs::read_to_string(loc_dir.join("zh-Hans.json")).expect("read zh-Hans"),
    )
    .expect("parse zh-Hans");

    en["ST_MockWorld"]["ST_PARTIAL_EN"] = serde_json::json!("Partial Table English");
    en["InlinePartial"] = serde_json::json!({ "CHAT_PARTIAL": "Partial Chat Title" });
    ja["ST_MockWorld"]["SAME_KANA"] = serde_json::json!("テスト仮名");
    en["ST_MockWorld"]["SAME_KANA"] = serde_json::json!("テスト仮名");
    zh["ST_MockWorld"]["SAME_KANA"] = serde_json::json!("テスト仮名");
    ja["ST_MockWorld"]["SAME_HANZI"] = serde_json::json!("白虎");
    en["ST_MockWorld"]["SAME_HANZI"] = serde_json::json!("白虎");
    zh["ST_MockWorld"]["SAME_HANZI"] = serde_json::json!("白虎");

    for (file, doc) in [("ja.json", &ja), ("en.json", &en), ("zh-Hans.json", &zh)] {
        fs::write(
            loc_dir.join(file),
            serde_json::to_string_pretty(doc).expect("serialize locres"),
        )
        .expect("write locres");
    }

    // 3. Add an inline shop (`DT_ShopList`, `道具ショップ`) plus an empty-source inline shop.
    let shop_path = dt_dir.join("Shop/DT_ShopList.json");
    let mut shops: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(&shop_path).expect("read DT_ShopList"))
            .expect("parse DT_ShopList");
    let shop_rows = shops[0]["Rows"].as_object_mut().expect("shop rows");
    shop_rows.insert(
        "ShopInline".to_owned(),
        serde_json::json!({
            "ShopID": 901,
            "ShopName": {
                "Namespace": "DT_ShopList",
                "Key": "ShopInline_Name",
                "SourceString": "道具ショップ",
                "LocalizedString": "道具ショップ"
            },
            "ItemList": [],
            "SellItemList": []
        }),
    );
    shop_rows.insert(
        "ShopEmptyInline".to_owned(),
        serde_json::json!({
            "ShopID": 902,
            "ShopName": {
                "Namespace": "DT_ShopList",
                "Key": "ShopEmptyInline_Name",
                "SourceString": "",
                "LocalizedString": ""
            },
            "ItemList": [],
            "SellItemList": []
        }),
    );
    fs::write(
        &shop_path,
        serde_json::to_string_pretty(&shops).expect("serialize DT_ShopList"),
    )
    .expect("write DT_ShopList");

    // 4. Add an inline talk_line (`DT_MockStory_01`) missing from locres.
    let story_path = dt_dir.join("Event/Text/DT_MockStory_01.json");
    let mut story: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(&story_path).expect("read DT_MockStory_01"))
            .expect("parse DT_MockStory_01");
    story[0]["Rows"]
        .as_object_mut()
        .expect("story rows")
        .insert(
            "Line_Inline".to_owned(),
            serde_json::json!({
                "TalkId": -1,
                "WindowType": "ETalkEventWindowType::Normal",
                "Speaker": "テスト勇者",
                "Emotion": "ETalkSpeakerEmotion::Normal",
                "WindowPosition": "ETalkEventWindowPosition::Lower",
                "ContentText": {
                    "Namespace": "",
                    "Key": "HASH_INLINE_TALK_01",
                    "SourceString": "内联对话原文テスト",
                    "LocalizedString": "内联对话原文テスト"
                },
                "Voice": "",
                "IsVoiceValid": false
            }),
        );
    fs::write(
        &story_path,
        serde_json::to_string_pretty(&story).expect("serialize DT_MockStory_01"),
    )
    .expect("write DT_MockStory_01");

    // 5. Add `CDT_ChatEventData` with:
    //    - Two events sharing `("", "CONFLICT_KEY")` with different source strings (B before A)
    //    - One event with inline text missing ONLY in `zh-Hans` (`InlinePartial|CHAT_PARTIAL`)
    //    - One event with `CultureInvariant` title (must never enter untranslated/text)
    let chat_dir = dt_dir.join("Chat/Event");
    fs::create_dir_all(&chat_dir).expect("create Chat/Event dir");
    fs::write(
        chat_dir.join("CDT_ChatEventData.json"),
        serde_json::to_string_pretty(&serde_json::json!([{
            "Type": "CompositeDataTable",
            "Name": "CDT_ChatEventData",
            "Package": "/Game/Datatable/Chat/Event/CDT_ChatEventData",
            "Properties": {
                "ParentTables": [],
                "RowStruct": { "ObjectName": "Class'ChatEventData'", "ObjectPath": "/Script/mucha" }
            },
            "Rows": {
                "CHAT_CONFLICT_B": {
                    "Title": {
                        "Namespace": "",
                        "Key": "CONFLICT_KEY",
                        "SourceString": "テスト案B",
                        "LocalizedString": "テスト案B"
                    },
                    "TalkDataTable": { "AssetPathName": "None", "SubPathString": "" },
                    "CueSheetName": "",
                    "IsRegisterList": false,
                    "IsHeaderVisible": false,
                    "IsHeaderKeyGuideHide": false,
                    "IsHeaderAnimSkip": false,
                    "IsTypewriterEffectSkip": false,
                    "IsMysidiaLadar": false,
                    "RequiredUnitList": [],
                    "OnFlagList": []
                },
                "CHAT_CONFLICT_A": {
                    "Title": {
                        "Namespace": "",
                        "Key": "CONFLICT_KEY",
                        "SourceString": "テスト案A",
                        "LocalizedString": "テスト案A"
                    },
                    "TalkDataTable": { "AssetPathName": "None", "SubPathString": "" },
                    "CueSheetName": "",
                    "IsRegisterList": false,
                    "IsHeaderVisible": false,
                    "IsHeaderKeyGuideHide": false,
                    "IsHeaderAnimSkip": false,
                    "IsTypewriterEffectSkip": false,
                    "IsMysidiaLadar": false,
                    "RequiredUnitList": [],
                    "OnFlagList": []
                },
                "CHAT_PARTIAL_LANG": {
                    "Title": {
                        "Namespace": "InlinePartial",
                        "Key": "CHAT_PARTIAL",
                        "SourceString": "部分チャット原文",
                        "LocalizedString": "部分チャット原文"
                    },
                    "TalkDataTable": { "AssetPathName": "None", "SubPathString": "" },
                    "CueSheetName": "",
                    "IsRegisterList": false,
                    "IsHeaderVisible": false,
                    "IsHeaderKeyGuideHide": false,
                    "IsHeaderAnimSkip": false,
                    "IsTypewriterEffectSkip": false,
                    "IsMysidiaLadar": false,
                    "RequiredUnitList": [],
                    "OnFlagList": []
                },
                "CHAT_INVARIANT": {
                    "Title": { "CultureInvariantString": "INVARIANT_99" },
                    "TalkDataTable": { "AssetPathName": "None", "SubPathString": "" },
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
        }]))
        .expect("serialize CDT_ChatEventData"),
    )
    .expect("write CDT_ChatEventData");

    let stages = Some(vec![
        Stage::Text,
        Stage::Datatable,
        Stage::World,
        Stage::Links,
        Stage::Events,
    ]);
    let db_a = temp.path().join("run_a.sqlite");
    let db_b = temp.path().join("run_b.sqlite");
    let rep_a = build(&BuildOptions {
        inputs: BuildInputs {
            export: Some(export_dir.clone()),
            ..BuildInputs::default()
        },
        output: db_a.clone(),
        stages: stages.clone(),
        game_build_id: Some("v5c-test".to_owned()),
        threads: Some(1),
    })
    .expect("build db A");
    let rep_b = build(&BuildOptions {
        inputs: BuildInputs {
            export: Some(export_dir.clone()),
            ..BuildInputs::default()
        },
        output: db_b.clone(),
        stages,
        game_build_id: Some("v5c-test".to_owned()),
        threads: Some(4),
    })
    .expect("build db B");

    // Reproducibility: identical file and content hashes across thread counts.
    assert_eq!(rep_a.file_sha256, rep_b.file_sha256);
    assert_eq!(rep_a.content_sha256, rep_b.content_sha256);

    let db = ffr_db::GameDb::open(&db_a).expect("open db A");

    // Helper to query `(ja, en, zh, origin)` from `text`.
    type TextRowWithOrigin = (Option<String>, Option<String>, Option<String>, String);
    let text_row = |ns: &str, key: &str| -> Option<TextRowWithOrigin> {
        db.with_conn(|conn| {
            let mut stmt = conn
                .prepare("SELECT ja, en, zh, origin FROM text WHERE ns = ?1 AND key = ?2")
                .expect("prepare");
            let mut rows = stmt.query(params![ns, key]).expect("query");
            if let Some(row) = rows.next().expect("next") {
                Ok(Some((
                    row.get(0).unwrap(),
                    row.get(1).unwrap(),
                    row.get(2).unwrap(),
                    row.get(3).unwrap(),
                )))
            } else {
                Ok(None)
            }
        })
        .expect("query text row")
    };

    // A. StringTable non-empty missing locres.
    assert_eq!(
        text_row("ST_MockWorld", "ST_ONLY_NONEMPTY"),
        Some((
            Some("文字列テーブル原文".to_owned()),
            None,
            None,
            "string_table".to_owned(),
        ))
    );
    for lang in ["en", "zh-Hans"] {
        assert_eq!(
            db.text_untranslated("ST_MockWorld", "ST_ONLY_NONEMPTY", lang)
                .expect("st untranslated"),
            Some(UntranslatedTextEntry {
                ns: "ST_MockWorld".to_owned(),
                key: "ST_ONLY_NONEMPTY".to_owned(),
                lang: lang.to_owned(),
                value: "文字列テーブル原文".to_owned(),
                reason: UNTRANSLATED_REASON_MISSING_IN_LOCRES.to_owned(),
            })
        );
    }

    // B. StringTable empty source -> placeholder slot, skipped from both `text` and `text_untranslated`.
    assert_eq!(text_row("ST_MockWorld", "ST_ONLY_EMPTY"), None);
    assert_eq!(
        db.text_untranslated("ST_MockWorld", "ST_ONLY_EMPTY", "en")
            .unwrap(),
        None
    );
    assert_eq!(
        db.text_untranslated("ST_MockWorld", "ST_ONLY_EMPTY", "zh-Hans")
            .unwrap(),
        None
    );

    // C. StringTable missing ONLY `zh-Hans`.
    assert_eq!(
        text_row("ST_MockWorld", "ST_PARTIAL_EN"),
        Some((
            None,
            Some("Partial Table English".to_owned()),
            None,
            "locres".to_owned(),
        ))
    );
    assert_eq!(
        db.text_untranslated("ST_MockWorld", "ST_PARTIAL_EN", "en")
            .unwrap(),
        None
    );
    assert_eq!(
        db.text_untranslated("ST_MockWorld", "ST_PARTIAL_EN", "zh-Hans")
            .unwrap(),
        Some(UntranslatedTextEntry {
            ns: "ST_MockWorld".to_owned(),
            key: "ST_PARTIAL_EN".to_owned(),
            lang: "zh-Hans".to_owned(),
            value: "片言語テーブル原文".to_owned(),
            reason: UNTRANSLATED_REASON_MISSING_IN_LOCRES.to_owned(),
        })
    );

    // D. Inline shop (`道具ショップ`): shop_untranslated + text (`origin='inline'`) + text_fts + text_untranslated.
    let shop_901 = db
        .query_readonly_json("SELECT name_ja, name_en, name_zh FROM shop WHERE id = 901")
        .expect("query shop 901");
    assert_eq!(shop_901[0]["name_ja"].as_str(), Some("道具ショップ"));
    assert!(shop_901[0]["name_en"].is_null());
    assert!(shop_901[0]["name_zh"].is_null());
    assert_eq!(db.shop_untranslated_fields(901).unwrap().len(), 2);
    assert_eq!(
        text_row("DT_ShopList", "ShopInline_Name"),
        Some((
            Some("道具ショップ".to_owned()),
            None,
            None,
            "inline".to_owned(),
        ))
    );
    for lang in ["en", "zh-Hans"] {
        assert_eq!(
            db.text_untranslated("DT_ShopList", "ShopInline_Name", lang)
                .unwrap(),
            Some(UntranslatedTextEntry {
                ns: "DT_ShopList".to_owned(),
                key: "ShopInline_Name".to_owned(),
                lang: lang.to_owned(),
                value: "道具ショップ".to_owned(),
                reason: UNTRANSLATED_REASON_MISSING_IN_LOCRES.to_owned(),
            })
        );
    }
    let fts_shop = db.search_text("道具ショップ", Some("ja"), 10).unwrap();
    assert_eq!(fts_shop.len(), 1);
    assert_eq!(fts_shop[0].ns, "DT_ShopList");
    assert_eq!(fts_shop[0].key, "ShopInline_Name");
    assert!(
        db.search_text("道具ショップ", Some("zh-Hans"), 10)
            .unwrap()
            .is_empty()
    );

    // E. Empty-source inline shop -> absent from shop_untranslated, text, text_untranslated.
    assert!(db.shop_untranslated_fields(902).unwrap().is_empty());
    assert_eq!(text_row("DT_ShopList", "ShopEmptyInline_Name"), None);

    // F. Inline talk_line -> talk_line_untranslated + text (`origin='inline'`) + talk_lines("ja").
    assert_eq!(
        db.talk_line_untranslated_fields(
            "/Game/Datatable/Event/Text/DT_MockStory_01",
            "Line_Inline"
        )
        .unwrap()
        .len(),
        2
    );
    assert_eq!(
        text_row("", "HASH_INLINE_TALK_01"),
        Some((
            Some("内联对话原文テスト".to_owned()),
            None,
            None,
            "inline".to_owned(),
        ))
    );
    let ja_talk = db.talk_lines("EV_STORY_01", "ja").unwrap();
    assert_eq!(
        ja_talk
            .iter()
            .find(|l| l.row_key == "Line_Inline")
            .and_then(|l| l.text.as_deref()),
        Some("内联对话原文テスト")
    );
    let zh_talk = db.talk_lines("EV_STORY_01", "zh-Hans").unwrap();
    assert_eq!(
        zh_talk
            .iter()
            .find(|l| l.row_key == "Line_Inline")
            .and_then(|l| l.text.as_deref()),
        None
    );

    // G. Inline chat_event missing ONLY `zh-Hans` -> stays `origin='locres'`, `text_untranslated` only `zh-Hans`.
    let partial_ev = db
        .chat_event("CHAT_PARTIAL_LANG")
        .unwrap()
        .expect("CHAT_PARTIAL_LANG exists");
    assert_eq!(partial_ev.title_en.as_deref(), Some("Partial Chat Title"));
    assert_eq!(partial_ev.title_zh, None);
    let partial_fields = db
        .chat_event_untranslated_fields("CHAT_PARTIAL_LANG")
        .unwrap();
    assert_eq!(partial_fields.len(), 1);
    assert_eq!(partial_fields[0].lang, "zh-Hans");
    assert_eq!(partial_fields[0].value, "部分チャット原文");
    assert_eq!(
        text_row("InlinePartial", "CHAT_PARTIAL"),
        Some((
            None,
            Some("Partial Chat Title".to_owned()),
            None,
            "locres".to_owned(),
        ))
    );
    assert_eq!(
        db.text_untranslated("InlinePartial", "CHAT_PARTIAL", "en")
            .unwrap(),
        None
    );
    assert_eq!(
        db.text_untranslated("InlinePartial", "CHAT_PARTIAL", "zh-Hans")
            .unwrap(),
        Some(UntranslatedTextEntry {
            ns: "InlinePartial".to_owned(),
            key: "CHAT_PARTIAL".to_owned(),
            lang: "zh-Hans".to_owned(),
            value: "部分チャット原文".to_owned(),
            reason: UNTRANSLATED_REASON_MISSING_IN_LOCRES.to_owned(),
        })
    );

    // H. CultureInvariant chat_event -> not untranslated.
    assert!(
        db.chat_event_untranslated_fields("CHAT_INVARIANT")
            .unwrap()
            .is_empty()
    );

    // I. Inline conflict on `("", "CONFLICT_KEY")` -> sorted first (`テスト案A`) wins + build_issue recorded.
    assert_eq!(
        text_row("", "CONFLICT_KEY"),
        Some((
            Some("テスト案A".to_owned()),
            None,
            None,
            "inline".to_owned()
        ))
    );
    for lang in ["en", "zh-Hans"] {
        assert_eq!(
            db.text_untranslated("", "CONFLICT_KEY", lang).unwrap(),
            Some(UntranslatedTextEntry {
                ns: String::new(),
                key: "CONFLICT_KEY".to_owned(),
                lang: lang.to_owned(),
                value: "テスト案A".to_owned(),
                reason: UNTRANSLATED_REASON_MISSING_IN_LOCRES.to_owned(),
            })
        );
    }
    let conflicts: Vec<_> = db
        .build_issues()
        .unwrap()
        .into_iter()
        .filter(|i| i.kind == "inline_text_conflict")
        .collect();
    assert_eq!(conflicts.len(), 1);
    assert_eq!(conflicts[0].stage, "text");
    assert_eq!(conflicts[0].subject, "|CONFLICT_KEY");
    assert!(
        conflicts[0].detail.contains("テスト案A") && conflicts[0].detail.contains("テスト案B"),
        "conflict detail should list both originals in Chinese: {}",
        conflicts[0].detail
    );

    // J. Existing `same_as_ja_*` rules stay intact.
    assert_eq!(
        db.text_untranslated("ST_MockWorld", "SAME_KANA", "zh-Hans")
            .unwrap()
            .map(|e| e.reason),
        Some(UNTRANSLATED_REASON_KANA.to_owned())
    );
    assert_eq!(
        db.text_untranslated("ST_MockWorld", "SAME_HANZI", "en")
            .unwrap()
            .map(|e| e.reason),
        Some(UNTRANSLATED_REASON_CJK.to_owned())
    );
    assert_eq!(
        db.text_untranslated("ST_MockWorld", "SAME_HANZI", "zh-Hans")
            .unwrap(),
        None
    );

    // K. `resolve_ftext` stays 100% aligned with `TextResolver` on backfilled rows.
    let resolver = TextResolver::new(&export_dir);
    for ftext in [
        FTextValue::StringTable {
            table_id: "/Game/Datatable/Strings/ST_MockWorld.ST_MockWorld".to_owned(),
            key: "ST_ONLY_NONEMPTY".to_owned(),
            source_string: None,
            localized_string: None,
        },
        FTextValue::StringTable {
            table_id: "/Game/Datatable/Strings/ST_MockWorld.ST_MockWorld".to_owned(),
            key: "ST_ONLY_EMPTY".to_owned(),
            source_string: None,
            localized_string: None,
        },
        FTextValue::Inline {
            namespace: "DT_ShopList".to_owned(),
            key: "ShopInline_Name".to_owned(),
            source_string: Some("道具ショップ".to_owned()),
            localized_string: None,
        },
    ] {
        for lang in ["ja", "en", "zh-Hans"] {
            for opts in [ResolveOptions::default(), ResolveOptions::with_fallback()] {
                assert_eq!(
                    db.resolve_ftext(&ftext, lang, opts).unwrap(),
                    resolver.resolve_with(&ftext, Some(lang), opts),
                    "mismatch for {ftext:?} lang={lang} opts={opts:?}"
                );
            }
        }
    }

    // L. `stage_report` note for `text` includes inline backfill summary and `text_fts` passes integrity check.
    let text_stage = rep_a
        .stages
        .iter()
        .find(|s| s.stage == "text")
        .expect("text stage report");
    assert!(
        text_stage.note.contains("inline=3")
            && text_stage.note.contains("内联收尾补入 text=3")
            && text_stage.note.contains("conflict=1"),
        "unexpected text stage note: {}",
        text_stage.note
    );

    let rw_conn = rusqlite::Connection::open(&db_a).expect("open rw for fts integrity check");
    rw_conn
        .execute(
            "INSERT INTO text_fts(text_fts) VALUES('integrity-check')",
            [],
        )
        .expect("text_fts integrity-check must succeed");
}
