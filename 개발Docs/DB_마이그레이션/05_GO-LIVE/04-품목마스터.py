import argparse
import csv
import math
import sqlite3
import sys
from collections import defaultdict
from contextlib import closing
from pathlib import Path


TABLE = "pt2_mstr"
KEYS = ("pt2_domain", "pt2_part")
FILL = ("pt2_part_type", "pt2_pr", "pt2_sta")
COA_DUPLICATES = {"5551020", "5565523", "5941348", "6394303"}
CSV_DUPLICATES = {"5565523", "6394303"}


def open_db(path, write=False):
    connection = sqlite3.connect(path.resolve().as_uri() + ("?mode=rw" if write else "?mode=ro"), uri=True)
    connection.row_factory = sqlite3.Row
    connection.execute("PRAGMA foreign_keys=ON")
    return closing(connection)


def normalized(code):
    return (code.lstrip("0") or "0") if code.isascii() and code.isdecimal() else code


def blank(value):
    return value is None or not str(value).strip()


def key(row):
    domain, code = (row[name] for name in KEYS)
    if blank(domain) or blank(code):
        raise ValueError(f"품목 키 공란: {domain!r}, {code!r}")
    return domain, normalized(code)


def grouped(rows):
    groups = defaultdict(list)
    for row in rows:
        groups[key(row)].append(row)
    return groups


def table_rows(db):
    return list(db.execute("SELECT * FROM pt2_mstr ORDER BY pt2_domain, pt2_part"))


def columns(db):
    return {row["name"].lower(): row["name"] for row in db.execute("PRAGMA table_info(pt2_mstr)")}


def values(row, fields):
    return tuple(row[field] for field in fields)


def insert(db, fields, rows):
    names = ", ".join(f'"{field}"' for field in fields)
    marks = ", ".join("?" for _ in fields)
    db.executemany(f"INSERT INTO pt2_mstr ({names}) VALUES ({marks})", rows)


def phase(db, expected):
    actual = db.execute("PRAGMA user_version").fetchone()[0]
    if actual != expected:
        raise ValueError(f"작업 DB 단계 불일치: 필요 {expected}, 현재 {actual}")


def report(path, headers, rows):
    with path.open("w", encoding="utf-8-sig", newline="") as stream:
        writer = csv.writer(stream)
        writer.writerow(headers)
        writer.writerows(rows)
    print(path)


def read_csv(path, out):
    if path is None:
        raise ValueError("CSV 경로를 지정하세요.")
    with path.open("r", encoding="utf-8-sig", newline="") as stream:
        try:
            stream.read()
        except UnicodeDecodeError:
            encoding = "cp949"
        else:
            encoding = "utf-8-sig"
    with path.open("r", encoding=encoding, newline="") as stream:
        reader = csv.reader(stream)
        headers = [header.strip().replace("#", "").lower() for header in next(reader)]
        if len(headers) != len(set(headers)) or not set((*KEYS, *FILL, "pt2_char2", "pt2_desc1")) <= set(headers):
            raise ValueError("CSV 필수 열 또는 중복 헤더를 확인하세요.")
        rows = []
        for line, fields in enumerate(reader, 2):
            if not fields or not any(fields):
                continue
            if len(fields) != len(headers):
                raise ValueError(f"CSV {line}행 열 개수 불일치")
            rows.append(dict(zip(headers, fields)))
    if not rows:
        raise ValueError("CSV 데이터가 비어 있습니다.")
    selected = {}
    review = []
    for item, group in grouped(rows).items():
        populated = [row for row in group if not blank(row["pt2_desc1"])]
        approved = item[0] == "KOR" and item[1] in CSV_DUPLICATES and len(group) == 2 and len(populated) == 1
        if len(group) > 1:
            review.extend((*item, row["pt2_part"], row["pt2_desc1"], "선택" if approved and row is populated[0] else
                           "제외" if approved else "확인 필요") for row in group)
        if len(group) == 1 or approved:
            selected[item] = populated[0] if approved else group[0]
    report(out / "04-CSV중복확인.csv", (*KEYS, "원본 pt2_part", "pt2_desc1", "처리"), review)
    if any(row[-1] == "확인 필요" for row in review):
        raise ValueError("처리 기준이 없는 CSV 중복이 있습니다.")
    return selected


def prepare(source, work, out, execute):
    with open_db(source) as src:
        schema = list(src.execute(
            "SELECT sql FROM sqlite_master WHERE tbl_name='pt2_mstr' AND sql IS NOT NULL "
            "ORDER BY CASE type WHEN 'table' THEN 0 ELSE 1 END"
        ))
        fields = tuple(columns(src).values())
        selected = []
        review = []
        for item, group in grouped(table_rows(src)).items():
            if len(group) == 1:
                selected.append(group[0])
                continue
            long_rows = [row for row in group if row["pt2_part"] == item[1].zfill(18)]
            approved = (item[0] == "KOR" and item[1] in COA_DUPLICATES and len(group) == 2 and
                        len(long_rows) == 1 and any(row["pt2_part"] == item[1] for row in group))
            review.extend((*item, row["pt2_part"], row["pt2_desc1"], row["pt2_mfg_part"],
                           "유지" if approved and row is long_rows[0] else "제외" if approved else "확인 필요")
                          for row in group)
            if approved:
                selected.append(long_rows[0])
    report(out / "04-01-중복확인.csv", (*KEYS, "원본 pt2_part", "pt2_desc1", "pt2_mfg_part", "처리"), review)
    if any(row[-1] == "확인 필요" for row in review):
        raise ValueError("처리 기준이 없는 CoA_CS 중복이 있습니다.")
    print(f"작업본 예정 품목: {len(selected)}")
    if not execute:
        return
    if work.exists():
        raise FileExistsError("작업 DB가 이미 있습니다. 새 이관은 다른 -WorkDb 경로로 시작하세요.")
    temp = work.with_suffix(".building.db")
    temp.touch(exist_ok=False)
    try:
        with closing(sqlite3.connect(temp)) as db, db:
            db.execute(schema[0][0])
            insert(db, fields, (values(row, fields) for row in selected))
            for entry in schema[1:]:
                db.execute(entry[0])
            db.execute("PRAGMA user_version=1")
        temp.rename(work)
    finally:
        temp.unlink(missing_ok=True)


def normalize_work(db, out, execute):
    phase(db, 1)
    rows = table_rows(db)
    if len(grouped(rows)) != len(rows):
        raise ValueError("코드 통일 후 중복이 발생합니다.")
    changes = [(row["pt2_domain"], row["pt2_part"], key(row)[1]) for row in rows
               if row["pt2_part"] != key(row)[1]]
    report(out / "04-02-품목코드확인.csv", ("pt2_domain", "기존 pt2_part", "반영 pt2_part"), changes)
    if execute:
        db.executemany("UPDATE pt2_mstr SET pt2_part=? WHERE pt2_domain=? AND pt2_part=?",
                       ((new, domain, old) for domain, old, new in changes))
        db.execute("PRAGMA user_version=2")
    print(f"코드 변환: {len(changes)}")


def merge(db, source, out, execute):
    phase(db, 2)
    current = {key(row): row for row in table_rows(db)}
    fields = columns(db)
    headers = next(iter(source.values()))
    csv_fields = {name: field for name, field in fields.items() if name in headers}
    csv_fields.pop("pt2_deci1", None)
    additions = []
    fills = []
    lot = []
    for item, row in sorted(source.items()):
        existing = current.get(item)
        if existing is None:
            additions.append((item, row))
            continue
        for field in FILL:
            if blank(existing[field]) and not blank(row[field]):
                fills.append((*item, field, existing[field], row[field]))
        if str(existing["pt2_lot_size"]) in ("0", "0.0") and not blank(row.get("pt2_lot_size")):
            try:
                positive = float(row["pt2_lot_size"]) > 0
            except ValueError:
                positive = False
            if positive:
                lot.append((*item, existing["pt2_lot_size"], row["pt2_lot_size"]))
    report(out / "04-03-신규품목확인.csv", (*KEYS, "pt2_desc1"),
           ((*item, row["pt2_desc1"]) for item, row in additions))
    report(out / "04-03-공란보완확인.csv", (*KEYS, "필드명", "기존값", "CSV"), fills)
    report(out / "04-03-pt2_lot_size확인.csv", (*KEYS, "기존값", "CSV"), lot)
    if execute:
        insert(db, tuple(csv_fields.values()), (
            tuple(item[1] if field == "pt2_part" else row[field] for field in csv_fields)
            for item, row in additions
        ))
        for domain, code, field, _, new in fills:
            db.execute(f"UPDATE pt2_mstr SET {field}=? WHERE pt2_domain=? AND pt2_part=?", (new, domain, code))
        db.execute("PRAGMA user_version=3")
    print(f"신규 품목: {len(additions)}, 공란 보완: {len(fills)}, pt2_lot_size 확인: {len(lot)}")


def inspect_work(db, source, out):
    phase(db, 3)
    rows = table_rows(db)
    groups = grouped(rows)
    missing = sorted(source.keys() - groups.keys())
    pending = [(*item, field) for item, row in source.items() if item in groups
               for field in FILL if not blank(row[field]) and blank(groups[item][0][field])]
    invalid = [row for row in rows if row["pt2_part"] != key(row)[1]]
    integrity = db.execute("PRAGMA integrity_check").fetchone()[0]
    report(out / "04-04-작업본확인.csv", ("항목", "결과"),
           [("품목 행수", len(rows)), ("중복 키", len(rows) - len(groups)), ("CSV 미반영 품목", len(missing)),
            ("미보완 공란", len(pending)), ("미변환 코드", len(invalid)), ("integrity_check", integrity)])
    if len(rows) != len(groups) or missing or pending or invalid or integrity != "ok":
        raise ValueError("작업본 확인 결과에 차이가 있습니다.")


def stock(db, source, out, execute):
    phase(db, 3)
    current = {key(row): row for row in table_rows(db)}
    changes = []
    unmatched = []
    for item, row in sorted(source.items()):
        value = row["pt2_char2"]
        if blank(value):
            continue
        number = float(value)
        if not math.isfinite(number):
            raise ValueError(f"유효하지 않은 저장량: {item}, {value}")
        if item not in current:
            unmatched.append((*item, value))
        else:
            changes.append((*item, current[item]["pt2_deci1"], number))
    report(out / "04-05-deci1확인.csv", (*KEYS, "기존 pt2_deci1", "반영 pt2_deci1"), changes)
    report(out / "04-05-미매칭확인.csv", (*KEYS, "pt2_char2"), unmatched)
    if unmatched:
        raise ValueError("저장량을 반영할 수 없는 품목이 있습니다.")
    if execute:
        db.executemany("UPDATE pt2_mstr SET pt2_deci1=? WHERE pt2_domain=? AND pt2_part=?",
                       ((number, domain, code) for domain, code, _, number in changes))
        db.execute("PRAGMA user_version=5")
    print(f"저장량 대상: {len(changes)}, 값 변경: {sum(old != new for _, _, old, new in changes)}")


def publish(work, target, out, execute):
    with open_db(work) as db:
        phase(db, 5)
        fields = tuple(columns(db).values())
        rows = [values(row, fields) for row in table_rows(db)]
    if not rows:
        raise ValueError("작업본에 이관할 품목이 없습니다.")
    with open_db(target, execute) as db:
        if set(columns(db).values()) != set(fields):
            raise ValueError("작업본과 QHS의 pt2_mstr 열 구성이 다릅니다.")
        if execute:
            with db:
                db.execute("BEGIN IMMEDIATE")
                db.execute("DELETE FROM pt2_mstr")
                insert(db, fields, rows)
                if db.execute("SELECT COUNT(*) FROM pt2_mstr").fetchone()[0] != len(rows):
                    raise ValueError("QHS 반영 행수가 작업본과 다릅니다.")
            print(f"QHS 반영 완료: {len(rows)}행")
        else:
            actual = [values(row, fields) for row in table_rows(db)]
            equal = actual == rows
            report(out / "04-06-QHS반영확인.csv", ("항목", "결과"),
                   [("작업본 행수", len(rows)), ("QHS 행수", len(actual)), ("전체 필드 일치", equal)])
            if not equal:
                raise ValueError("QHS pt2_mstr 데이터가 작업본과 다릅니다.")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("step", type=int, choices=range(1, 7))
    for name in ("coa", "work", "qhs", "csv", "output"):
        parser.add_argument(f"--{name}", type=Path)
    parser.add_argument("--execute", action="store_true")
    args = parser.parse_args()
    out = args.output.resolve()
    for reserved in (args.coa, args.qhs):
        if args.work.resolve() == reserved.resolve() or (args.work.exists() and reserved.exists() and args.work.samefile(reserved)):
            raise ValueError("작업 DB 경로는 CoA_CS 및 QHS DB와 달라야 합니다.")
    out.mkdir(parents=True, exist_ok=True)
    if args.step == 1:
        prepare(args.coa, args.work, out, args.execute)
    elif args.step == 6:
        publish(args.work, args.qhs, out, args.execute)
    else:
        source = read_csv(args.csv, out) if args.step in (3, 4, 5) else None
        with open_db(args.work, args.execute and args.step != 4) as db, db:
            if args.execute and args.step != 4:
                db.execute("BEGIN IMMEDIATE")
            if args.step == 2:
                normalize_work(db, out, args.execute)
            elif args.step == 3:
                merge(db, source, out, args.execute)
            elif args.step == 4:
                inspect_work(db, source, out)
            elif args.step == 5:
                stock(db, source, out, args.execute)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, sqlite3.Error) as error:
        print(f"실패: {error}", file=sys.stderr)
        sys.exit(1)
