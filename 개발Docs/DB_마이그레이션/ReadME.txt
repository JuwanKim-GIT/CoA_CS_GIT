================================================================================
QHS DB 마이그레이션 및 초기화 SQL 안내
파일명 규칙: <db명>_<순번>_<작업내용>.sql
================================================================================

[폴더 구조 및 파일 설명]

1. 01_공통코드_qhs_common/  (대상 DB: qhs_common.db)
   - qhs_common_01_대장개정번호_FG_RM분리.sql
     : zx_code_mstr의 MSDS_REV_NEXT_NUMBER를 제품(FG=1001) / 원료(RM=2001)로 분리 등록 (9-5)
   - qhs_common_02_독성치_대표동물.sql
     : zx_code_mstr에 구성성분 독성치 대표동물 우선순위(TOXICITY_SPECIES) 등록 (8-9)
   - qhs_common_03_개인보호구_매핑.sql
     : zx_code_mstr에 개인보호구 코드마스타 매핑(MSDS_PPE_MAP) 6종 등록 (8-7)

2. 02_대장개정기준_qhs_msds/  (대상 DB: qhs_msds.db)
   - qhs_msds_01_rev_mstr_기준번호_1000_2000.sql
     : rev_mstr에 현행 기준 대장번호 1000(제품), 2000(원료) 등록 (9-5)

3. 03_대장초기이관_qhs_msds/  (대상 DB: qhs_msds.db)
   - qhs_msds_01_1000_제품대장_초기이관.sql
     : 제품(FG) 현행 대장(REV 1000) 초기 데이터 이관 (msds_mstr, msds_comp_dtl, audit_log_hist)
   - qhs_msds_02_2000_원료대장_초기이관.sql
     : 원료(RM) 현행 대장(REV 2000) 초기 데이터 이관 (msds_mstr, msds_comp_dtl, audit_log_hist)

4. 04_데이터초기화/  (주의: 실행 전 반드시 DB 백업 필수)
   - qhs_msds_01_msds_데이터_초기화.sql        (대상 DB: qhs_msds.db)
     : msds_mstr, msds_comp_dtl, ai_apply_mstr, ai_applyd_det, ai_applyh_hist 전체 초기화
   - qhs_msds_02_audit_log_및_rev_초기화.sql   (대상 DB: qhs_msds.db)
     : audit_log_hist, rev_mstr, revh_hist 전체 초기화
   - qhs_common_02-2_대장개정번호_초기화.sql   (대상 DB: qhs_common.db)
     : zx_code_mstr의 MSDS_REV_NEXT_NUMBER를 초기값(FG=1001, RM=2001)으로 리셋
   - qhs_coa_03_coa_데이터_초기화.sql          (대상 DB: qhs_coa.db)
     : coa_mstr, coad_det 전체 초기화

5. SQL 생성 보조 스크립트 (필요 시 재실행용)
   - Generate-LedgerBaselineSql.ps1  : 제품 1000 초기이관 SQL 생성기
   - Generate-Rm2000BaselineSql.ps1  : 원료 2000 초기이관 SQL 생성기

--------------------------------------------------------------------------------
[권장 실행 순서]
- 신규 배포 / 세팅 시: 01 -> 02 -> 03 순서로 파일명 앞의 대상 DB에 맞게 실행
- 테스트 초기화 후 재세팅 시: 04(필요 항목) -> 02 -> 03 순서로 실행
================================================================================
