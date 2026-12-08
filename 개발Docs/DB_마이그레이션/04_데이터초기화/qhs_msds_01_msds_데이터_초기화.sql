-- ============================================================================
-- 대상 DB: qhs_msds.db
-- 목적: MSDS 마스터, 구성성분 및 AI 적용 이력 전체 초기화
-- 주의: 실행 전 반드시 백업 확인
-- ============================================================================

DELETE FROM ai_applyd_det;
DELETE FROM ai_apply_mstr;
DELETE FROM ai_applyh_hist;
DELETE FROM msds_comp_dtl;
DELETE FROM msds_mstr;
DELETE FROM sqlite_sequence WHERE name IN ('msds_mstr', 'msds_comp_dtl', 'ai_apply_mstr', 'ai_applyd_det', 'ai_applyh_hist');