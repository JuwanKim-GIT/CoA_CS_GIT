import argparse
import csv
import hashlib
import json
import sqlite3
import sys
from contextlib import closing, nullcontext
from datetime import date, datetime
from functools import lru_cache
from itertools import groupby
from pathlib import Path


TABLES = {"qmir_det": "qmir_", "qmirh_hist": "qmirh_"}
CUTOFF = date(2024, 12, 31)
INPUT = ("batch", "no", "charac", "first_value", "last_value", "ltol", "utol", "uom", "part", "mf_date")
HEADERS = ("batch no", "no", "Characteristic", "First Value", "Last Value", "Lower Limit", "Upper Limit", "UoM", "part", "mfdate")


def connect(path, write=False):
    db = sqlite3.connect(path.resolve().as_uri() + ("?mode=rw" if write else "?mode=ro"), uri=True)
    db.row_factory = sqlite3.Row
    db.execute("PRAGMA foreign_keys=ON")
    return closing(db)


def columns(db, table):
    return tuple(row["name"] for row in db.execute(f"PRAGMA table_info({table})"))


@lru_cache(maxsize=None)
def parse_date(raw):
    text = str(raw or "").strip()
    for fmt, length in (("%Y-%m-%d", 10), ("%Y/%m/%d", 10), ("%Y.%m.%d", 10),
                        ("%y-%m-%d", 8), ("%y/%m/%d", 8), ("%y.%m.%d", 8),
                        ("%Y%m%d", 8), ("%y%m%d", 6)):
        if len(text) == length:
            try:
                return datetime.strptime(text, fmt).date()
            except ValueError:
                pass
    return None


def normalized_date(value):
    parsed = parse_date(value)
    return parsed.strftime("%y/%m/%d") if parsed else str(value or "").strip()


def normalized_part(value):
    text = str(value or "").strip()
    return (text.lstrip("0") or "0") if text.isascii() and text.isdecimal() else text


def add_digest(counter, row):
    data = json.dumps(tuple(row), ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    counter[0] += 1
    counter[1] = (counter[1] + int.from_bytes(hashlib.sha256(data).digest(), "big")) % (1 << 256)


def write_csv(path, header, rows):
    with path.open("w", encoding="utf-8-sig", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(header)
        writer.writerows(rows)
    print(path)


def invalid_key(row, prefix):
    return any(not str(row[prefix + field] or "").strip() for field in ("batch", "no"))


def invalid_mf_date(row, table):
    return table == "qmir_det" and parse_date(row["qmir_mf_date"]) is None


def scan(src, layout, cutoff, archive_date, destination=None, excluded_rows=None, missing_parts=None,
         invalid_rows=None, invalid_date_rows=None):
    totals = {table: [0, 0] for table in TABLES}
    source_counts = {}
    buckets = {"2024-12-31까지": 0, "2025-01-01 이후": 0, "공란·변환 불가": 0}
    problems = {}
    excluded_digest = [0, 0]
    invalid_digest = [0, 0]
    invalid_date_digest = [0, 0]
    for table, prefix in TABLES.items():
        source_cols = columns(src, table)
        source_counts[table] = 0 if source_cols else None
        if not source_cols:
            if table == "qmir_det":
                raise ValueError("CoA_CS에 qmir_det 테이블이 없습니다.")
            continue
        required = set(layout[table]) - {prefix + "archive_date"}
        if set(source_cols) - set(layout[table]) or not required <= set(source_cols):
            raise ValueError(f"{table} 열 구성이 QHS와 다릅니다.")
        cursor = src.execute(f"SELECT * FROM {table} ORDER BY {prefix}batch, {prefix}no")
        for batch, batch_rows in groupby(cursor, lambda row: row[prefix + "batch"]):
            rows = list(batch_rows)
            source_counts[table] += len(rows)
            if table == "qmir_det":
                for row in rows:
                    parsed = parse_date(row[prefix + "mf_date"])
                    bucket = ("공란·변환 불가" if parsed is None else
                              "2024-12-31까지" if parsed <= CUTOFF else "2025-01-01 이후")
                    buckets[bucket] += 1
            valid = []
            for row in rows:
                if invalid_key(row, prefix):
                    add_digest(invalid_digest, (table, *row))
                    if invalid_rows is not None:
                        invalid_rows.append((table, *(row[prefix + field] for field in INPUT)))
                elif invalid_mf_date(row, table):
                    add_digest(invalid_date_digest, (table, *row))
                    if invalid_date_rows is not None:
                        invalid_date_rows.append((table, *(row[prefix + field] for field in INPUT)))
                else:
                    valid.append(row)
            date_keys = {normalized_date(row[prefix + "mf_date"]) for row in valid}
            part_keys = {normalized_part(row[prefix + "part"]) for row in valid}
            if len(date_keys) > 1 or len(part_keys) > 1:
                problems.setdefault(batch, []).append(table)
                if excluded_rows is not None:
                    excluded_rows.extend((table, [row[prefix + name] for name in INPUT],
                                          len(part_keys) > 1, len(date_keys) > 1) for row in valid)
    for table, prefix in TABLES.items():
        if source_counts[table] is None:
            continue
        cursor = src.execute(f"SELECT * FROM {table} ORDER BY {prefix}batch, {prefix}no")
        targets = {name: f"INSERT INTO {name} ({', '.join(fields)}) VALUES ({', '.join('?' for _ in fields)})"
                   for name, fields in layout.items()}
        for batch, batch_rows in groupby(cursor, lambda row: row[prefix + "batch"]):
            rows = [row for row in batch_rows if not invalid_key(row, prefix) and not invalid_mf_date(row, table)]
            if not rows:
                continue
            if batch in problems:
                for row in rows:
                    add_digest(excluded_digest, (table, *row))
                    if excluded_rows is not None and table not in problems[batch]:
                        excluded_rows.append((table, [row[prefix + name] for name in INPUT], False, False))
                continue
            parsed = parse_date(rows[0][prefix + "mf_date"])
            archive = table == "qmirh_hist" or (cutoff is not None and parsed is not None and parsed <= cutoff)
            target = "qmirh_hist" if archive else "qmir_det"
            target_prefix = TABLES[target]
            prepared = []
            for row in rows:
                named = {name[len(prefix):]: row[name] for name in row.keys()}
                named["part"] = normalized_part(named["part"])
                named["mf_date"] = normalized_date(named["mf_date"])
                if missing_parts is not None and named["part"] not in missing_parts[0]:
                    code = named["part"]
                    missing_parts[1][code] = missing_parts[1].get(code, 0) + 1
                if table != target:
                    named["archive_date"] = archive_date
                record = tuple(named.get(field[len(target_prefix):]) for field in layout[target])
                add_digest(totals[target], record)
                if destination is not None:
                    prepared.append(record)
            if destination is not None:
                destination.executemany(targets[target], prepared)
    return {"source": source_counts, "buckets": buckets, "expected": totals,
            "excluded": problems, "excluded_digest": excluded_digest, "invalid_digest": invalid_digest,
            "invalid_date_digest": invalid_date_digest}


def workbook(path, rows):
    from openpyxl import Workbook
    from openpyxl.styles import Font, PatternFill

    book = Workbook()
    upload = book.active
    upload.title = "Upload"
    review = book.create_sheet("Batch review")
    raw = book.create_sheet("CoA_CS")
    upload.append(HEADERS)
    review.append(("batch no", "행 수", "CoA_CS part", "CoA_CS mfdate"))
    raw.append(("table", *HEADERS))
    highlight = PatternFill("solid", fgColor="FFF1BD")
    seen = set()
    for batch, group in groupby(sorted(rows, key=lambda entry: entry[1][0]), lambda entry: entry[1][0]):
        records = [entry[1] for entry in group]
        review.append((batch, len(records), " | ".join(sorted({str(row[8] or "공란") for row in records})),
                       " | ".join(sorted({str(row[9] or "공란") for row in records}))))
    # The upload screen keys on Batch No and No.
    for table, row, part_conflict, date_conflict in sorted(rows, key=lambda entry: (entry[0] != "qmir_det", entry[1][0], entry[1][1])):
        raw.append((table, *row))
        key = tuple(row[:2])
        if key in seen:
            raise ValueError(f"제외 데이터에서 Batch No/No 중복: {key}. 원본을 확인하세요.")
        seen.add(key)
        upload.append((*row[:8], normalized_part(row[8]), normalized_date(row[9])))
        if part_conflict:
            upload.cell(upload.max_row, 9).fill = highlight
        if date_conflict:
            upload.cell(upload.max_row, 10).fill = highlight
    for sheet in (upload, review, raw):
        for cell in sheet[1]:
            cell.font = Font(bold=True, color="FFFFFF")
            cell.fill = PatternFill("solid", fgColor="233A52")
        for row in sheet.iter_rows(min_row=2):
            for cell in row:
                if isinstance(cell.value, str):
                    cell.data_type = "s"
        for cell in sheet[1]:
            sheet.column_dimensions[cell.column_letter].width = 21
        sheet.freeze_panes = "C2"
        sheet.auto_filter.ref = sheet.dimensions
    book.save(path)
    print(path)


def stats(db, layout):
    totals = {table: [0, 0] for table in TABLES}
    for table, fields in layout.items():
        for row in db.execute(f"SELECT {', '.join(fields)} FROM {table}"):
            add_digest(totals[table], row)
    return totals


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("step", choices=("review", "load", "verify"))
    for name in ("source", "target", "reference", "output"):
        parser.add_argument(f"--{name}", required=True, type=Path)
    parser.add_argument("--archive-through", type=date.fromisoformat, choices=(CUTOFF,), default=CUTOFF)
    args = parser.parse_args()
    if args.source.resolve() == args.target.resolve() or args.source.samefile(args.target):
        raise ValueError("CoA_CS 원본과 QHS 경로가 같습니다.")
    out = args.output
    out.mkdir(parents=True, exist_ok=True)
    manifest = out / "05-01-이관계획.json"
    if args.step == "review":
        cutoff = args.archive_through
        archive_date = date.today().strftime("%y/%m/%d")
    else:
        plan = json.loads(manifest.read_text(encoding="utf-8"))
        if plan.get("archive_through") != CUTOFF.isoformat() or "invalid_date_digest" not in plan:
            raise ValueError("이관 계획이 현재 기준과 다릅니다. 05-01부터 다시 확인하세요.")
        cutoff = CUTOFF
        archive_date = plan["archive_date"]
    source_context = connect(args.source) if args.step != "verify" else nullcontext(None)
    with connect(args.target, args.step == "load") as target, source_context as source:
        target.execute("BEGIN IMMEDIATE" if args.step == "load" else "BEGIN")
        layout = {table: columns(target, table) for table in TABLES}
        if any(not fields for fields in layout.values()):
            raise ValueError("QHS에 TestResult 테이블이 없습니다.")
        if args.step == "verify":
            actual = stats(target, layout)
            matches = [(table, plan["expected"][table][0], actual[table][0], plan["expected"][table] == actual[table])
                       for table in TABLES]
            write_csv(out / "05-03-이관결과확인.csv", ("테이블", "예정 행수", "실제 행수", "전체 필드 일치"), matches)
            if not all(row[-1] for row in matches):
                raise ValueError("실제 QHS 데이터가 이관 계획과 다릅니다.")
            return
        existing = {table: target.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0] for table in TABLES}
        if any(existing.values()):
            raise ValueError(f"QHS 테이블에 기존 행이 있습니다: {existing}")
        source.execute("BEGIN")
        if args.step == "review":
            excluded_rows = []
            invalid_rows = []
            invalid_date_rows = []
            with connect(args.reference) as reference:
                parts = {normalized_part(row[0]) for row in reference.execute("SELECT pt2_part FROM pt2_mstr")}
            missing_parts = {}
            result = scan(source, layout, cutoff, archive_date, excluded_rows=excluded_rows,
                          missing_parts=(parts, missing_parts), invalid_rows=invalid_rows,
                          invalid_date_rows=invalid_date_rows)
            result.update(archive_through=cutoff.isoformat() if cutoff else None, archive_date=archive_date)
            workbook(out / "05-TestResult-batch-review.xlsx", excluded_rows)
            write_csv(out / "05-01-이관대상확인.csv", ("항목", "결과"), [
                *[(f"CoA_CS {name}", count if count is not None else "테이블 없음") for name, count in result["source"].items()],
                *[(f"QHS {name} 기존 행수", count) for name, count in existing.items()],
                *[(f"MF Date {name}", count) for name, count in result["buckets"].items()],
                *[(f"{name} 이관 예정", count[0]) for name, count in result["expected"].items()],
                ("현행·이력 분리 기준", cutoff or "원본 테이블 유지"),
                ("제외 배치", len(result["excluded"])), ("제외 행", len(excluded_rows)),
                ("Batch No 또는 No 공란 제외 행", len(invalid_rows)),
                ("MF Date 공란·변환 불가 별도 확인 행", len(invalid_date_rows)),
            ])
            write_csv(out / "05-01-필수키공란확인.csv", ("테이블", *HEADERS), invalid_rows)
            write_csv(out / "05-01-MFDate확인.csv", ("테이블", *HEADERS), invalid_date_rows)
            write_csv(out / "05-01-품목코드미매칭확인.csv", ("part", "행수"), sorted(missing_parts.items()))
            manifest.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
            return
        with target:
            actual_plan = scan(source, layout, cutoff, archive_date, destination=target)
            if any(actual_plan[key] != plan[key] for key in actual_plan):
                raise ValueError("05-01 확인 후 이관 대상이 달라졌습니다. 05-01부터 다시 확인하세요.")
            overlap = target.execute(
                "SELECT 1 FROM qmir_det d JOIN qmirh_hist h "
                "ON h.qmirh_batch=d.qmir_batch AND h.qmirh_no=d.qmir_no LIMIT 1"
            ).fetchone()
            if overlap or stats(target, layout) != plan["expected"]:
                raise ValueError("현행·이력 키 중복 또는 이관 결과 불일치")
        for table, count in plan["expected"].items():
            print(f"{table} 적재 완료: {count[0]}행")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, sqlite3.Error, ImportError) as error:
        print(f"실패: {error}", file=sys.stderr)
        sys.exit(1)
