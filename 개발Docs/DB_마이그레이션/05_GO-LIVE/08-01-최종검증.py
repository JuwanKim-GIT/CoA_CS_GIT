"""08-01. Only the report in 05_GO-LIVE/output is published. No migration commands are run."""

import argparse
import csv
import hashlib
import importlib.util
import json
import os
import re
import shutil
import sqlite3
import sys
import tempfile
import zipfile
from collections import Counter
from contextlib import ExitStack, closing
from datetime import datetime
from pathlib import Path

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parents[2]
OUT = HERE / "output"
MODULES = ("coa", "common", "message", "msds", "quality", "reference")
REFERENCE_TYPES = ("인체", "사고", "제한", "중점", "잔류", "배출량")


def rule_file(filename):
    # 05.scan (destination=None), 05.stats, 06.inspect are read-only. Never call their main().
    spec = importlib.util.spec_from_file_location("rules_" + filename[:2], HERE / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def read_rows(filename):
    with (OUT / filename).open("r", encoding="utf-8-sig", newline="") as stream:
        return list(csv.DictReader(stream, strict=True))


def read_json(filename):
    return json.loads((OUT / filename).read_text(encoding="utf-8-sig"))


def require(ok, message):
    if not ok:
        raise ValueError(message)


class Report:
    def __init__(self):
        self.rows = []
        self.failed = 0

    def record(self, label, expected, actual, note="", ok=None):
        if ok is None:
            ok = expected == actual
        self.rows.append((label, expected, actual, "일치" if ok else "불일치", note))
        if not ok:
            self.failed += 1
            print(f"  불일치  {label}  기준 {expected} / 실제 {actual}  {note}", flush=True)

    def run(self, label, check, *args):
        print(f"확인 중  {label}", flush=True)
        try:
            check(self, *args)
        except Exception as exc:
            self.failed += 1
            reason = " ".join(str(exc).splitlines()) or type(exc).__name__
            self.rows.append((label, "", "", "오류", reason))
            print(f"  오류  {label}  {reason}", flush=True)

    def save(self, backup):
        result = "확인 필요" if self.failed else "통과"
        summary = f"08-01 최종 검증 {result}  |  전체 {len(self.rows)}건  |  불일치·오류 {self.failed}건"
        path = OUT / "08-01-최종검증.csv"
        with tempfile.NamedTemporaryFile("w", encoding="utf-8-sig", newline="", delete=False,
                                         dir=OUT, prefix="08-01-", suffix=".tmp") as file:
            tmp = Path(file.name)
            try:
                writer = csv.writer(file)
                writer.writerow(("검증 항목", "기준", "확인값", "결과", "상세"))
                writer.writerow(("08-01 최종 검증", "불일치·오류 0건", f"{self.failed}건", result,
                                 f"{datetime.now():%Y-%m-%d %H:%M:%S}  |  {backup}"))
                writer.writerows(self.rows)
            except Exception:
                file.close()
                tmp.unlink(missing_ok=True)
                raise
        try:
            os.replace(tmp, path)
        finally:
            tmp.unlink(missing_ok=True)
        print(summary)
        print(path)


def unpack(backup, folder):
    # Restrict extraction to the seven known files. Never use a ZIP member as an output path.
    names = [f"qhs_{mod}.db" for mod in MODULES] + ["CoA_CS/coa_cs.db"]
    with zipfile.ZipFile(backup) as archive:
        for name in names:
            key = ("QHS_DB/" + name).lower()
            hits = []
            for entry in archive.infolist():
                path = entry.filename.replace("\\", "/").lower()
                if path == key:
                    hits.append(entry)
                if path in (key + "-wal", key + "-journal") and entry.file_size:
                    raise ValueError(f"작업 전 ZIP에 저널 파일이 있습니다. {name}")
            require(len(hits) == 1 and hits[0].file_size, f"작업 전 ZIP의 {key} 누락·중복 또는 빈 파일")
            with archive.open(hits[0]) as source, (folder / Path(name).name).open("xb") as dest:
                shutil.copyfileobj(source, dest, length=1024 * 1024)


def db_read(stack, path):
    path = path.resolve(strict=True)
    with path.open("rb") as f:
        header = f.read(20)
    require(header.startswith(b"SQLite format 3\x00"), f"{path.name} SQLite 파일 형식 확인 필요")
    # QHS uses rollback journals. Do not let SQLite open a WAL database or recover a hot journal.
    require(header[18:20] == b"\x01\x01", f"{path.name} 저널 모드를 확인하세요.")
    for suffix in ("-journal", "-wal"):
        sidecar = path.with_name(path.name + suffix)
        require(not sidecar.exists() or not sidecar.stat().st_size, f"QHS 종료 및 {sidecar.name} 확인 필요")
    db = stack.enter_context(closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True)))
    db.row_factory = sqlite3.Row
    db.execute("PRAGMA query_only=ON")
    db.execute("BEGIN")
    db.execute("SELECT count(*) FROM sqlite_master").fetchone()
    return db


def scalar(db, sql):
    return db.execute(sql).fetchone()[0]


def schema(db):
    return {(kind, name): (table, sql) for kind, name, table, sql in db.execute(
        "SELECT type, name, tbl_name, sql FROM sqlite_master WHERE name NOT GLOB 'sqlite_stat*'")}


def health(r, module, before, after):
    label = f"qhs_{module}.db"
    a, b = schema(before), schema(after)
    changes = [f"{kind} {name}" for kind, name in sorted(a.keys() | b.keys())
               if a.get((kind, name)) != b.get((kind, name))]
    r.record(f"{label} 스키마", len(a), len(b), ", ".join(changes) or "테이블·인덱스·뷰·트리거 일치", not changes)
    for setting in ("user_version", "journal_mode"):
        r.record(f"{label} {setting}", scalar(before, "PRAGMA " + setting), scalar(after, "PRAGMA " + setting))
    for when, db in (("작업 전", before), ("현재", after)):
        results = [row[0] for row in db.execute("PRAGMA integrity_check")]
        r.record(f"{label} {when} integrity_check", "ok", " / ".join(results[:3]))
    old, now = (Counter(map(tuple, db.execute("PRAGMA foreign_key_check"))) for db in (before, after))
    known = all(module == "msds" and row[0] == "ai_instruction_vectord_det" for row in old)
    diff = f"추가 {sum((now-old).values())}건 / 해소 {sum((old-now).values())}건"
    if old and old == now and known:
        diff = "기존 ai_instruction_vectord_det 불일치 유지. 행·참조 대상 동일"
    elif not known:
        diff += " / 교정벡터 외 불일치 확인 필요"
    r.record(f"{label} foreign_key_check", sum(old.values()), sum(now.values()), diff, old == now and known)


def preserved(r, before, after, table, where=""):
    sql = 'SELECT * FROM "' + table.replace('"', '""') + '"'
    a = Counter(map(tuple, before.execute(sql + (" WHERE " + where if where else ""))))
    b = Counter(map(tuple, after.execute(sql)))
    note = f"전체 필드 비교. 누락 {sum((a-b).values())}행 / 추가 {sum((b-a).values())}행"
    r.record(table, sum(a.values()), sum(b.values()), note, a == b)


def common_audit(r, before, after, report):
    # 02 records KST. QcsAuditLog records UTC with an offset and seven fractional digits.
    prefix = "실행 시각 (KST) "
    stamps = [line[len(prefix):] for line in report if line.startswith(prefix)]
    require(len(stamps) == 1, "02 초기화 시각 확인 필요")
    start = datetime.strptime(stamps[0], "%Y-%m-%d %H:%M:%S").isoformat() + "+09:00"
    log = [line for line in report if line.startswith("common.qhs_audith_hist | ")]
    cleared = len(log) == 1 and log[0].endswith(" | 잔여 0건")
    old_ids = {row[0] for row in before.execute("SELECT qhs_audith_id FROM qhs_audith_hist")}
    # Only a new screen-open event in common can result from the required QHS screen checks.
    sql = """SELECT qhs_audith_id, qhs_audith_event_type,
                    qhs_audith_event_type = 'SCREEN_OPENED' AND qhs_audith_action = 'SCREEN_OPENED'
                    AND qhs_audith_target IS NULL AND qhs_audith_count IS NULL
                    AND qhs_audith_detail_json = '{}'
                    AND substr(qhs_audith_datetime, -6) = '+00:00'
                    AND julianday(qhs_audith_datetime) BETWEEN julianday(?) AND julianday('now')
             FROM qhs_audith_hist"""
    total = opened = changes = 0
    for audit_id, event, screen in after.execute(sql, (start,)):
        total += 1
        if screen and audit_id not in old_ids:
            opened += 1
        elif event == "CHANGE_COMPLETED":
            changes += 1
    note = ("02 잔여 0건" if cleared else "02 잔여 0건 확인 실패")
    note += (f" / 초기화 후 SCREEN_OPENED {opened}건 / CHANGE_COMPLETED {changes}건"
             f" / 기존 또는 기타 {total - opened - changes}건")
    r.record("qhs_common.db qhs_audith_hist", "02 초기화 후 SCREEN_OPENED만 허용",
             total, note, cleared and total == opened)


def reset(r, current, old_common):
    report = (OUT / "02-확인-테스트데이터초기화.txt").read_text(encoding="utf-8-sig").splitlines()
    r.record("02 초기화 완료 기록", "결과: 초기화 완료", report[-1])
    for name in MODULES:
        if name == "common":
            r.run("qhs_common.db qhs_audith_hist", common_audit, old_common, current[name], report)
        else:
            r.record(f"qhs_{name}.db qhs_audith_hist", 0, scalar(current[name], "SELECT count(*) FROM qhs_audith_hist"))
    for name, tables in (("coa", ("coa_mstr", "coad_det")), ("message", ("msg_mstr",)), ("msds", ("revh_hist",))):
        for table in tables:
            r.record(f"qhs_{name}.db {table}", 0, scalar(current[name], "SELECT count(*) FROM " + table))


def learning(r, before, after):
    apply = {"ai_apply_mstr", "ai_applyd_det", "ai_applyh_hist"}
    tables = {name for kind, name in schema(before) if kind == "table" and name.startswith("ai_")} - apply
    require("ai_learning_mstr" in tables, "ai_learning_mstr 누락")
    for table in sorted(tables):
        preserved(r, before, after, table)
    # Repeat the 02 selection against the original data, retaining only the confirmed FG/RM records.
    keep = """SELECT m.msds_msds_id FROM msds_mstr m JOIN audit_log_hist h
              ON h.audit_log_msds_id = m.msds_msds_id
              WHERE (m.msds_material_type='FG' AND h.audit_log_rev_no=1000)
                 OR (m.msds_material_type='RM' AND h.audit_log_rev_no=2000)"""
    removed = f"SELECT msds_msds_id FROM msds_mstr WHERE msds_msds_id NOT IN ({keep})"
    component = f"SELECT msds_comp_msds_id FROM msds_comp_dtl WHERE msds_comp_parent_msds_id IN ({removed})"
    application = f"SELECT ai_apply_id FROM ai_apply_mstr WHERE ai_apply_msds_id IN ({removed})"
    filters = {
        "rev_mstr": "rev_no IN (1000,2000)",
        "audit_log_hist": f"audit_log_rev_no IN (1000,2000) AND audit_log_msds_id IN ({keep})",
        "msds_mstr": f"msds_msds_id IN ({keep})",
        "msds_comp_dtl": f"msds_comp_parent_msds_id IN ({keep})",
        "msds_oper_dtl": f"msds_oper_parent_msds_id IN ({keep})",
        "ai_apply_mstr": f"(ai_apply_msds_id IN ({removed})) IS NOT TRUE",
        "ai_applyd_det": f"(ai_applyd_apply_id IN ({application})) IS NOT TRUE",
        "ai_applyh_hist": f"(ai_applyh_msds_id IN ({removed})) IS NOT TRUE",
    }
    for prefix in ("reg_result", "extract_result"):
        filters[prefix + "_dtl"] = (f"({prefix}_msds_id IN ({removed}) OR "
                                    f"{prefix}_comp_id IN ({component})) IS NOT TRUE")
    for table, where in filters.items():
        preserved(r, before, after, table, where)


def document_ids(r, before, after):
    """Check the ID baseline without inserting any test documents."""
    seq_sql = "SELECT seq FROM sqlite_sequence WHERE name='msds_mstr'"
    sequences = []
    for db in (before, after):
        ddl = scalar(db, "SELECT sql FROM sqlite_master WHERE type='table' AND name='msds_mstr'")
        require(re.search(r"\bmsds_msds_id\s+INTEGER\s+PRIMARY\s+KEY\s+AUTOINCREMENT\b", ddl, re.I),
                "01-01 MSDS 문서 ID 전환 확인 필요")
        rows = db.execute(seq_sql).fetchall()
        require(len(rows) == 1 and isinstance(rows[0][0], int), "MSDS 문서 ID 발급 기준 누락 또는 중복")
        sequences.append(rows[0][0])
    expected = scalar(before, """SELECT MAX(m.msds_msds_id) FROM msds_mstr m
        JOIN audit_log_hist h ON h.audit_log_msds_id=m.msds_msds_id
        WHERE (m.msds_material_type='FG' AND h.audit_log_rev_no=1000)
           OR (m.msds_material_type='RM' AND h.audit_log_rev_no=2000)""")
    last = scalar(after, "SELECT MAX(msds_msds_id) FROM msds_mstr")
    require(expected and last and sequences[0] >= expected, "초기 확정본 문서 ID 확인 필요")
    r.record("02 MSDS 최대 문서 ID", expected, last, "제품 REV 1000 및 원료 REV 2000")
    r.record("02 MSDS 문서 ID 발급 기준", expected, sequences[1], "msds_mstr AUTOINCREMENT")
    log = (OUT / "02-확인-테스트데이터초기화.txt").read_text(encoding="utf-8-sig").splitlines()
    entry = f"MSDS ID | 조정 전 {sequences[0]} | 조정 후 {expected} | 다음 ID {expected + 1}"
    r.record("02 MSDS 다음 ID 및 조정 기록", expected + 1, max(last, sequences[1]) + 1, entry,
             max(last, sequences[1]) == expected and [s for s in log if s.startswith("MSDS ID |")] == [entry])


def references(r, before, after):
    for table in ("casref_mstr", "cas_ref_mstr"):
        preserved(r, before, after, table)
    sql = "SELECT casref_type, COUNT(*), MAX(casref_upload_dt) FROM casref_mstr GROUP BY casref_type"
    a, b = ({kind: (n, dt) for kind, n, dt in db.execute(sql)} for db in (before, after))
    for kind in REFERENCE_TYPES:
        old, stamp = a.get(kind, (0, None))
        now, dt = b.get(kind, (0, None))
        r.record(f"casref_mstr {kind}", old, now, f"casref_upload_dt {dt}" if old else "작업 전 자료 없음",
                 old > 0 and old == now and stamp == dt)


def common_codes(r, before, source, after):
    # Match the exact keys of 03, including distinct NULL and empty zx_code_value values.
    fields = tuple(col[1] for col in before.execute("PRAGMA table_info(zx_code_mstr)"))
    required = ("zx_code_fldname", "zx_code_value", "zx_code_cmmt")
    require(set(required) <= set(fields), "zx_code_mstr 필수 열 확인 필요")
    cmmt = fields.index("zx_code_cmmt")

    def rows(db):
        valid, invalid = {}, Counter()
        cursor = db.execute("SELECT * FROM zx_code_mstr")
        require(set(fields) == {desc[0] for desc in cursor.description}, "zx_code_mstr 열 불일치")
        for row in cursor:
            name, value = row["zx_code_fldname"], row["zx_code_value"]
            item = tuple(row[field] for field in fields)
            if not (isinstance(name, str) and name.strip(" ") and (value is None or isinstance(value, str))):
                invalid[item] += 1
                continue
            key = (name, value)
            require(key not in valid, "zx_code_fldname, zx_code_value 중복")
            valid[key] = item
        return valid, invalid

    old, invalid = rows(before)
    legacy, _ = rows(source)
    current, remaining = rows(after)
    additions = {k: v for k, v in legacy.items() if k not in old}
    r.record("zx_code_mstr 기존 키 이상 행 보존", sum(invalid.values()), sum(remaining.values()),
             "전체 필드 확인", invalid == remaining)
    r.record("zx_code_mstr 예상 외 추가 키", 0, len(current.keys() - old.keys() - additions.keys()))
    for label, expected in (("기존 QHS", old), ("CoA_CS 신규", additions)):
        missing = expected.keys() - current.keys()
        differences = Counter()
        for key in expected.keys() & current.keys():
            rev = key[0] == "MSDS_REV_NEXT_NUMBER" and (key[1] or "").strip(" ").upper() in ("FG", "RM")
            for i, field in enumerate(fields):
                if rev and i == cmmt:  # The two actual values are independently checked in 06.
                    continue
                if expected[key][i] != current[key][i]:
                    differences[field] += 1
        detail = ", ".join(f"{k} {n}건" for k, n in sorted(differences.items()))
        r.record(f"zx_code_mstr {label}", len(expected), len(expected) - len(missing),
                 f"키 누락 {len(missing)}건 / " + (detail or "필드 일치. FG·RM 채번은 06에서 확인"),
                 not missing and not differences)


def items(r, work, ref):
    r.record("04 작업본 user_version", 5, scalar(work, "PRAGMA user_version"))
    fields = tuple(col[1] for col in work.execute("PRAGMA table_info(pt2_mstr)"))
    require(set(fields) == {col[1] for col in ref.execute("PRAGMA table_info(pt2_mstr)")}, "pt2_mstr 열 불일치")
    require({"pt2_domain", "pt2_part", "pt2_deci1"} <= set(fields), "pt2_mstr 필수 열 누락")

    def records(db):
        for row in db.execute("SELECT * FROM pt2_mstr ORDER BY pt2_domain COLLATE BINARY, pt2_part COLLATE BINARY"):
            yield tuple(row[field] for field in fields)

    from itertools import zip_longest
    diff = sum(x != y for x, y in zip_longest(records(work), records(ref)))
    count = scalar(work, "SELECT COUNT(*) FROM pt2_mstr")
    stock = {}
    for domain, part, value in ref.execute("SELECT pt2_domain, pt2_part, pt2_deci1 FROM pt2_mstr"):
        require(domain and part and (domain, part) not in stock, "pt2_domain, pt2_part 공란 또는 중복")
        stock[domain, part] = value
    r.record("pt2_mstr 작업본과 전체 필드 비교", count, len(stock),
             f"정렬 후 차이 {diff}행", count > 0 and not diff)
    verification = {row["항목"]: row["결과"] for row in read_rows("04-06-QHS반영확인.csv")}
    r.record("04-06 QHS 반영 기록", str(count), verification["QHS 행수"],
             "전체 필드 일치 " + verification["전체 필드 일치"],
             verification["작업본 행수"] == verification["QHS 행수"] == str(count)
             and verification["전체 필드 일치"] == "True")
    pending = read_rows("04-05-미매칭확인.csv")
    r.record("04-05 pt2_char2 미매칭", 0, len(pending))
    seen, errors = set(), []
    for row in read_rows("04-05-deci1확인.csv"):
        key = row["pt2_domain"], row["pt2_part"]
        require(key not in seen, "04-05-deci1확인.csv 품목 중복")
        seen.add(key)
        if stock.get(key) is None or float(stock[key]) != float(row["반영 pt2_deci1"]):
            errors.append("/".join(key))
    r.record("pt2_deci1 저장량 일치", len(seen), len(seen) - len(errors),
             "차이 " + ", ".join(errors[:10]) if errors else "04-05 반영값과 대조. 0 포함")


def test_results(r, source, quality, ref):
    tr = rule_file("05-TestResult이관.py")
    plan = read_json("05-01-이관계획.json")
    require(plan["archive_through"] == tr.CUTOFF.isoformat() == "2024-12-31", "05-01 MF Date 분리 기준 불일치")
    layout = {name: tr.columns(quality, name) for name in tr.TABLES}
    parts = {tr.normalized_part(row[0]) for row in ref.execute("SELECT pt2_part FROM pt2_mstr")}
    missing = {}
    original = tr.scan(source, layout, tr.CUTOFF, plan["archive_date"], missing_parts=(parts, missing))
    changes = [k for k in original if original[k] != plan[k]]
    r.record("CoA_CS 원본과 05-01 이관계획", 0, len(changes), ", ".join(changes))
    actual = tr.stats(quality, layout)
    verified = {row["테이블"]: row for row in read_rows("05-03-이관결과확인.csv")}
    for table, stats in actual.items():
        expected = original["expected"][table]
        log = verified[table]
        ok = (log["전체 필드 일치"] == "True" and int(log["예정 행수"]) == int(log["실제 행수"]) == stats[0])
        r.record(f"{table} 전체 필드", expected[0], stats[0],
                 "원본 변환값과 일치" if expected == stats else "전체 필드 비교 불일치", expected == stats)
        r.record(f"{table} 05-03 확인 기록", stats[0], log["실제 행수"], "예정·실제·전체 필드 확인", ok)
    overlap = scalar(quality, """SELECT count(*) FROM qmir_det d JOIN qmirh_hist h
                                  ON d.qmir_batch=h.qmirh_batch AND d.qmir_no=h.qmirh_no""")
    r.record("qmir_det·qmirh_hist 중복 Batch No / No", 0, overlap)
    total = sum(n or 0 for n in original["source"].values())
    current, archive = actual["qmir_det"][0], actual["qmirh_hist"][0]
    batch = original["excluded_digest"][0]
    invalid = original["invalid_digest"][0]
    dates = original["invalid_date_digest"][0]
    r.record("TestResult 원본 행수 대조", total, current + archive + batch + invalid + dates,
             f"qmir_det {current} + qmirh_hist {archive} + Batch 불일치 {batch} "
             f"({len(original['excluded'])}개 Batch) + 필수키 공란 {invalid} + MF Date 오류 {dates}")
    r.record("Batch No / No 공란 제외", invalid, len(read_rows("05-01-필수키공란확인.csv")))
    r.record("MF Date 오류 제외", dates, len(read_rows("05-01-MFDate확인.csv")))
    listed = {row["part"]: int(row["행수"]) for row in read_rows("05-01-품목코드미매칭확인.csv")}
    r.record("품목코드 미매칭", sum(missing.values()), sum(listed.values()),
             "이미 적재된 행이므로 제외 행수에 합산하지 않음", missing == listed)


def revision(r, common, msds):
    rev = rule_file("06-Revision초기화.py")
    for field, material, confirmed, stamp, current, planned, status in rev.inspect(common, msds):
        count = msds.execute("""SELECT COUNT(DISTINCT m.msds_msds_id) FROM msds_mstr m
                                JOIN audit_log_hist h ON h.audit_log_msds_id=m.msds_msds_id
                                WHERE m.msds_material_type=? AND h.audit_log_rev_no=?""",
                             (material, confirmed)).fetchone()[0]
        r.record(f"{material} REV {confirmed}", "확정", "확정" if count else "연결 자료 없음",
                 f"rev_date {stamp} / MSDS {count}건")
        r.record(f"{field} {material}", planned, current, "zx_code_cmmt", status == "일치")


def ledgers(r):
    root = PROJECT / "OUTPUT"
    require(root.is_dir(), f"{root} 폴더 없음")
    plans = read_rows("07-01-OUTPUT정리대상.csv")
    expected = {Path(row["파일"]).name: row["SHA256"] for row in plans if row["처리"] == "확정대장 보관"}
    logs = read_rows("07-03-OUTPUT보관확인.csv")
    verified = {Path(row["파일"]).name for row in logs if row["구분"] == "확정대장" and row["일치"] == "True"}
    require(len(expected) == 2 and set(expected) == verified, "07-01과 07-03 확정대장 목록 불일치")
    r.record("07-03 보관 결과", len(plans), sum(row["일치"] == "True" for row in logs),
             "확정대장 및 이동 대상", len(logs) == len(plans) and all(row["일치"] == "True" for row in logs))

    def onerror(error):
        raise error

    files = {Path(folder) / file for folder, _, names in os.walk(root, onerror=onerror) for file in names}
    extra = files - {root / "MSDS_INVENTORY" / name for name in expected}
    r.record("OUTPUT 전체 파일", 2, len(files),
             ", ".join(str(p.relative_to(root)) for p in sorted(extra)[:10]), not extra and len(files) == 2)
    for rev in ("FG_REV1000", "RM_REV2000"):
        matches = [name for name in expected if name.startswith("MSDS_Inventory_" + rev + "_")
                   and name.lower().endswith(".xlsx")]
        require(len(matches) == 1, f"{rev} 확정대장 파일명 확인 필요")
        name = matches[0]
        digest = hashlib.sha256()
        with (root / "MSDS_INVENTORY" / name).open("rb") as stream:
            for block in iter(lambda: stream.read(1024 * 1024), b""):
                digest.update(block)
        ok = digest.hexdigest().upper() == expected[name].upper()
        r.record(f"{rev} SHA256", "07-01과 동일", "07-01과 동일" if ok else "변경됨", name)


def inspect_all(r, backup, work):
    with tempfile.TemporaryDirectory(prefix="qhs-08-01-") as temp, ExitStack() as stack:
        folder = Path(temp)
        unpack(backup, folder)
        r.record("01 작업 전 ZIP", 7, 7, "QHS 6개와 CoA_CS 1개 압축 해제 및 CRC 확인")
        old, current = {}, {}
        for mod in MODULES:
            name = f"qhs_{mod}.db"
            old[mod] = db_read(stack, folder / name)
            current[mod] = db_read(stack, PROJECT / "QHS_DB" / name)
            r.run(name, health, mod, old[mod], current[mod])
        source = db_read(stack, folder / "coa_cs.db")
        ref = current["reference"]
        r.run("02 초기화", reset, current, old["common"])
        r.run("02 교정학습 및 확정 MSDS", learning, old["msds"], current["msds"])
        r.run("02 MSDS 문서 ID", document_ids, old["msds"], current["msds"])
        r.run("02 참조자료", references, old["reference"], ref)
        r.run("03 공통코드", common_codes, old["common"], source, current["common"])
        r.run("04 품목·저장량", lambda report: items(report, db_read(stack, work), ref))
        r.run("05 TestResult 원본 및 전체 필드", test_results, source, current["quality"], ref)
        r.run("06 Revision", revision, current["common"], current["msds"])
        r.run("07 확정대장", ledgers)


def main():
    parser = argparse.ArgumentParser(description="08-01 QHS GO-LIVE 최종 검증")
    parser.add_argument("backup", type=Path)
    parser.add_argument("--work", type=Path, default=OUT / "04-pt2_mstr-migration.db")
    args = parser.parse_args()
    report = Report()
    report.run("01 작업 전 ZIP 및 DB 열기", inspect_all, args.backup, args.work)
    try:
        report.save(args.backup)
    except OSError as exc:
        print(f"결과 저장 실패. output 폴더와 CSV 열림 여부를 확인하세요. 기존 결과는 사용하지 마세요. {exc}")
        return 2
    return int(report.failed > 0)


if __name__ == "__main__":
    sys.exit(main())
