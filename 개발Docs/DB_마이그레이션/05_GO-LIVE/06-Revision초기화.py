import argparse
import csv
import sqlite3
import sys
from contextlib import closing
from pathlib import Path


FIELD = "MSDS_REV_NEXT_NUMBER"
TARGETS = {"FG": (1000, 1001), "RM": (2000, 2001)}
KEY = "zx_code_fldname = ? AND UPPER(TRIM(COALESCE(zx_code_value, ''))) = ?"


def connect(path, write=False):
    return closing(sqlite3.connect(path.resolve().as_uri() + ("?mode=rw" if write else "?mode=ro"), uri=True))


def inspect(common, msds):
    rows = []
    for material, (confirmed, planned) in TARGETS.items():
        found = msds.execute(
            "SELECT rev_no, rev_date FROM rev_mstr WHERE CAST(rev_no AS INTEGER) IN (?, ?)",
            (confirmed, planned),
        ).fetchall()
        baseline = [rev_date for rev, rev_date in found if int(rev) == confirmed]
        if len(baseline) != 1 or not str(baseline[0] or "").strip():
            raise ValueError(f"{material}: 확정 REV {confirmed}의 개정일을 확인할 수 없습니다.")
        if any(int(rev) == planned for rev, _ in found):
            raise ValueError(f"{material}: 다음 REV {planned}이 이미 확정돼 있습니다.")
        values = common.execute(f"SELECT zx_code_cmmt FROM zx_code_mstr WHERE {KEY}", (FIELD, material)).fetchall()
        if len(values) != 1:
            raise ValueError(f"{material}: {FIELD} 설정이 정확히 한 행이어야 합니다. 현재 {len(values)}행")
        current = values[0][0]
        status = "일치" if str(current or "").strip() == str(planned) else "변경 필요"
        rows.append((FIELD, material, confirmed, baseline[0], current, planned, status))
    return rows


def report(output, step, rows):
    output.mkdir(parents=True, exist_ok=True)
    path = output / f"06-0{step}-Revision확인.csv"
    with path.open("w", encoding="utf-8-sig", newline="") as stream:
        writer = csv.writer(stream)
        writer.writerow(("zx_code_fldname", "zx_code_value", "rev_no", "rev_date",
                         "현재 zx_code_cmmt", "목표 zx_code_cmmt", "결과"))
        writer.writerows(rows)
    print(path)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("step", type=int, choices=(1, 2, 3))
    parser.add_argument("--db-root", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    apply = args.step == 2
    with connect(args.db_root / "qhs_msds.db") as msds, connect(args.db_root / "qhs_common.db", apply) as common:
        msds.execute("BEGIN")
        if apply:
            with common:
                common.execute("BEGIN IMMEDIATE")
                before = inspect(common, msds)
                for _, material, _, _, current, planned, status in before:
                    if status == "변경 필요":
                        updated = common.execute(
                            f"UPDATE zx_code_mstr SET zx_code_cmmt = ? WHERE {KEY} AND zx_code_cmmt IS ?",
                            (str(planned), FIELD, material, current),
                        )
                        if updated.rowcount != 1:
                            raise ValueError(f"{material}: 변경 행수 불일치")
                rows = inspect(common, msds)
                if any(row[-1] != "일치" for row in rows):
                    raise ValueError("Revision 설정 변경 결과가 목표값과 다릅니다.")
        else:
            common.execute("BEGIN")
            rows = inspect(common, msds)
    report(args.output, args.step, rows)
    if args.step == 3 and any(row[-1] != "일치" for row in rows):
        raise ValueError("Revision 설정값이 목표값과 다릅니다.")
    if apply:
        print("다음 REV 설정 완료: FG 1001, RM 2001")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, sqlite3.Error) as error:
        print(f"실패: {error}", file=sys.stderr)
        sys.exit(1)
