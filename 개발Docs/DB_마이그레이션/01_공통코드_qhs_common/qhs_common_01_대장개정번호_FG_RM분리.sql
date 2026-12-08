-- ============================================================================
-- 대상 DB: qhs_common.db
-- 목적: 대장 개정 진행중 번호 제품(FG: 1001) / 원료(RM: 2001) 분리 (9-5)
-- ============================================================================

DELETE FROM zx_code_mstr
WHERE zx_code_fldname = 'MSDS_REV_NEXT_NUMBER'
  AND (zx_code_value = '' OR zx_code_value IS NULL);

INSERT OR REPLACE INTO zx_code_mstr (zx_code_fldname, zx_code_value, zx_code_cmmt, zx_code_desc1, zx_code_desc2)
VALUES
    ('MSDS_REV_NEXT_NUMBER', 'FG', '1001', '제품 대장 진행중 개정번호', '현행 1000 이후 1001부터 시작'),
    ('MSDS_REV_NEXT_NUMBER', 'RM', '2001', '원료 대장 진행중 개정번호', '현행 2000 이후 2001부터 시작');