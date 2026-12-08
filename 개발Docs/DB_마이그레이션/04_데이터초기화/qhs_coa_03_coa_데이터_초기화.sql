-- ============================================================================
-- 대상 DB: qhs_coa.db
-- 목적: CoA 발행 마스터(coa_mstr) 및 상세(coad_det) 전체 초기화
-- 주의: 실행 전 반드시 백업 확인
-- ============================================================================

BEGIN TRANSACTION;
DELETE FROM coad_det;
DELETE FROM coa_mstr;
DELETE FROM sqlite_sequence WHERE name IN ('coa_mstr', 'coad_det');
COMMIT;