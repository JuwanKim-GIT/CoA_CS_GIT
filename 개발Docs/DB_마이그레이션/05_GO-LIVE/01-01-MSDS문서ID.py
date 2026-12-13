"""01-01. Offline MSDS ID migration. Preserve all rows and never lower an issued ID here."""
import re
import shutil
import sqlite3
from collections import Counter
from contextlib import closing
from datetime import datetime
from pathlib import Path

HERE = Path(__file__).resolve().parent
DATABASE = HERE.parents[2] / "QHS_DB" / "qhs_msds.db"
ID_KEY = re.compile(r"\bmsds_msds_id\s+INTEGER\s+PRIMARY\s+KEY\b", re.I)


def check(ok, reason):
    if not ok:
        raise ValueError(reason)


def migrate():
    path = DATABASE.resolve(strict=True)
    with closing(sqlite3.connect(path.as_uri() + "?mode=rw", uri=True, isolation_level=None)) as db:
        check(db.execute("PRAGMA journal_mode").fetchone()[0] == "delete", "QHS 종료 및 DELETE 저널 모드 확인 필요")
        # Keep the old table name in other tables' foreign keys throughout the rebuild.
        db.execute("PRAGMA foreign_keys=OFF")
        with db:
            db.execute("BEGIN EXCLUSIVE")
            ddl = db.execute("SELECT sql FROM sqlite_master WHERE type='table' AND name='msds_mstr'").fetchone()
            check(ddl and ID_KEY.search(ddl[0]), "msds_mstr 문서 ID 기본키 확인 필요")
            last = db.execute("""SELECT max(id) FROM (
                SELECT max(msds_msds_id) id FROM msds_mstr
                UNION ALL SELECT max(audit_log_msds_id) FROM audit_log_hist
                UNION ALL SELECT max(ai_applyh_msds_id) FROM ai_applyh_hist
                UNION ALL SELECT max(ai_correctionh_msds_id) FROM ai_correctionh_hist
                UNION ALL SELECT max(ai_apply_msds_id) FROM ai_apply_mstr
            )""").fetchone()[0] or 0
            if re.search(ID_KEY.pattern + r"\s+AUTOINCREMENT\b", ddl[0], re.I):
                seq = db.execute("SELECT seq FROM sqlite_sequence WHERE name='msds_mstr'").fetchall()
                check((not seq and last == 0) or (len(seq) == 1 and seq[0][0] >= last),
                      "기존 MSDS 발급 기준과 문서·이력 ID 확인 필요")
                print("MSDS 문서 ID AUTOINCREMENT 적용 확인. 기존 발급 기준 유지")
                return

            # No writes before verifying an independent, recoverable copy.
            folder = HERE / "Backup_MSDS_ID"
            folder.mkdir(exist_ok=True)
            backup = folder / f"qhs_msds_{datetime.now():%Y%m%d_%H%M%S_%f}.db"
            with path.open("rb") as original, backup.open("xb") as copy:
                shutil.copyfileobj(original, copy)
            check(path.read_bytes() == backup.read_bytes(), "MSDS 전환 전 백업 불일치")
            with closing(sqlite3.connect(backup.as_uri() + "?mode=ro", uri=True)) as saved:
                check(saved.execute("PRAGMA integrity_check").fetchall() == [("ok",)], "백업 무결성 확인 실패")
            print("전환 전 백업", backup)

            old_keys = Counter(db.execute("PRAGMA foreign_key_check"))
            objects = db.execute("""SELECT sql FROM sqlite_master
                WHERE tbl_name='msds_mstr' AND type IN ('index','trigger') AND sql IS NOT NULL
                ORDER BY rowid""").fetchall()
            definition = ID_KEY.sub(r"\g<0> AUTOINCREMENT", ddl[0], count=1)
            db.execute("CREATE TABLE msds_mstr_new " + definition[definition.index("("):])
            db.execute("INSERT INTO msds_mstr_new SELECT * FROM msds_mstr")
            for a, b in (("msds_mstr", "msds_mstr_new"), ("msds_mstr_new", "msds_mstr")):
                check(not db.execute(f"SELECT * FROM {a} EXCEPT SELECT * FROM {b} LIMIT 1").fetchone(),
                      "기존 MSDS 필드 또는 문서 ID 불일치")
            db.execute("DROP TABLE msds_mstr")
            db.execute("ALTER TABLE msds_mstr_new RENAME TO msds_mstr")
            for (sql,) in objects:
                db.execute(sql)
            # Deleted records may still have revision or correction history.
            db.execute("UPDATE sqlite_sequence SET seq=? WHERE name='msds_mstr'", (last,))
            check(db.execute("SELECT seq FROM sqlite_sequence WHERE name='msds_mstr'").fetchall() == [(last,)],
                  "MSDS 발급 기준 불일치")
            check(Counter(db.execute("PRAGMA foreign_key_check")) == old_keys, "외래키 검사 결과 변경")
            check(db.execute("PRAGMA integrity_check").fetchall() == [("ok",)], "MSDS 전환 후 무결성 검사 실패")
        print(f"MSDS 문서 ID 전환 완료. 발급 기준 {last}, 다음 ID {last + 1}")


if __name__ == "__main__":
    migrate()
