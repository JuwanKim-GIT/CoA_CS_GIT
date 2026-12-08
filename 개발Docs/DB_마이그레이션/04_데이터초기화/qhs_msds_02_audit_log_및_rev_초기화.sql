-- ============================================================================
-- 대상 DB: qhs_msds.db
-- 목적: 대장 개정 감사로그(audit_log_hist), 확정 이력(rev_mstr), 취소 이력(revh_hist) 초기화
-- 참고: 실행 후 02-2_대장개정번호_초기화_qhs_common.sql 도 함께 실행 권장
-- ============================================================================

BEGIN TRANSACTION;
DELETE FROM audit_log_hist;
DELETE FROM rev_mstr;
DELETE FROM revh_hist;
DELETE FROM sqlite_sequence WHERE name IN ('audit_log_hist', 'revh_hist');
COMMIT;