-- ============================================================================
-- 대상 DB: qhs_common.db
-- 목적: 구성성분 독성치 대표동물 우선순위 공통코드 등록 (8-9)
-- ============================================================================

INSERT OR REPLACE INTO zx_code_mstr (zx_code_fldname, zx_code_value, zx_code_cmmt, zx_code_desc1, zx_code_desc2)
VALUES
    ('TOXICITY_SPECIES', '1', '쥐,랫트,랫드,rat,mouse,생쥐,마우스', '쥐', '1순위 대표동물'),
    ('TOXICITY_SPECIES', '2', '토끼,rabbit,래빗,레빗', '토끼', '2순위 대표동물');