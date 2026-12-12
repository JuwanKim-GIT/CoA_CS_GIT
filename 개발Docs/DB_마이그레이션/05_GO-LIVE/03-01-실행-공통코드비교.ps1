param(
    [string]$NodePath,
    [switch]$Apply
)
$ErrorActionPreference = 'Stop'
if ($Apply -and (Get-Process -Name 'QHS' -ErrorAction SilentlyContinue)) {
    throw 'QHS를 완전히 종료한 뒤 다시 실행하세요.'
}
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../QHS_DB')).Path
$nodeOnPath = Get-Command node -CommandType Application -ErrorAction SilentlyContinue
$codexNode = Join-Path $env:ProgramFiles 'WindowsApps\OpenAI.CodexPrimaryRuntime.v26-1209-1414-0_26.1209.1414.0_x64__3k8sg7r9htsxt\dependencies\node\bin\node.exe'
if ($NodePath) {
    $node = (Resolve-Path -LiteralPath $NodePath).Path
} else {
    $node = @($nodeOnPath.Source, (Join-Path $env:ProgramFiles 'nodejs\node.exe'), $codexNode) |
        Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } |
        Select-Object -First 1
}
if (!$node) {
    throw 'Node.js를 찾을 수 없습니다. SQLite를 지원하는 node.exe의 전체 경로를 -NodePath에 지정하세요.'
}

$outputDir = Join-Path $PSScriptRoot 'output'
$null = New-Item -ItemType Directory -Path $outputDir -Force

$runner = @'
const { DatabaseSync } = require('node:sqlite');
const { pathToFileURL } = require('node:url');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const [root, outputDir, mode] = process.argv.slice(2);
const apply = mode === 'Apply';
const target = path.join(root, 'qhs_common.db');
const source = path.join(root, 'CoA_CS', 'coa_cs.db');
const comparisonFile = path.join(outputDir, '03-확인-공통코드비교.json');
const readableFile = path.join(outputDir, '03-확인-공통코드비교.html');
const resultFile = path.join(outputDir, '03-확인-공통코드병합.txt');
const compareTitle = '03. CoA_CS → QHS 공통코드 비교';
const encode = data => JSON.stringify(data, (_, v) => typeof v === 'bigint' ? { integer: String(v) } : v);
const quote = name => '"' + name.replaceAll('"', '""') + '"';
const readOnly = file => pathToFileURL(file).href + '?mode=ro';
const hash = data => crypto.createHash('sha256').update(encode(data)).digest('hex');
const sensitive = name => /password|passwd|secret|token|api[_ -]?key|sql[_ -]?connection/i.test(name);
const key = row => encode([row.zx_code_fldname, row.zx_code_value]);
const validKey = alias => `typeof(${alias}.zx_code_fldname) = 'text'
    AND trim(${alias}.zx_code_fldname) <> ''
    AND (${alias}.zx_code_value IS NULL OR typeof(${alias}.zx_code_value) = 'text')`;
const summary = (before, sourceCount, additions, differences) => ({
    기존QHS: before,
    CoA_CS: sourceCount,
    추가예정: additions,
    동일키값불일치: differences
});
let db;
let committed = false;
let stage = '파일 및 스키마 확인';

function orderedRows(scope) {
    const query = db.prepare(`SELECT p.rowid AS original_rowid, p.*, (${validKey('p')}) AS valid_key
        FROM ${scope}.zx_code_mstr p
        ORDER BY p.zx_code_fldname COLLATE BINARY, p.zx_code_value COLLATE BINARY, p.rowid`);
    query.setReadBigInts(true);
    return query.all();
}

function index(rows, label) {
    const result = new Map();
    for (const row of rows) {
        if (!row.valid_key) continue;
        const id = key(row);
        if (result.has(id)) throw new Error(label + '에 동일 구분·코드값이 중복돼 있습니다.');
        result.set(id, row);
    }
    return result;
}

function invalidKeys(rows) {
    return rows.filter(row => !row.valid_key).map(row => ({
        행ID: String(row.original_rowid),
        zx_code_fldname: row.zx_code_fldname,
        zx_code_value: row.zx_code_value
    }));
}

function shown(value, name, field) {
    if (value !== null && (sensitive(name) || sensitive(field) ||
        (typeof value === 'string' && /^(sk-|Bearer\s)/i.test(value)))) return '[가림]';
    return value;
}

function write(file, content) {
    const temp = file + '.writing-' + process.pid;
    fs.writeFileSync(temp, content, { flag: 'wx' });
    try {
        fs.renameSync(temp, file);
    } catch (error) {
        fs.unlinkSync(temp);
        throw error;
    }
}

function renderReview(report) {
    const html = value => String(value).replace(/[&<>"']/g, c => ({
        '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
    }[c]));
    const value = v => html(v === null ? 'NULL' : v === '' ? '(빈 문자열)' :
        typeof v === 'object' ? JSON.stringify(v) : String(v));
    function reason(a, b) {
        if (a === '[가림]' || b === '[가림]') return '가려진 값의 차이';
        if ((a === null && b === '') || (b === null && a === '')) return 'NULL과 빈 문자열';
        if (a === null || b === null) return '한쪽만 값이 있음';
        if (typeof a === 'string' && typeof b === 'string') {
            if (a.replace(/\s+/g, ' ').trim() === b.replace(/\s+/g, ' ').trim()) return '공백·탭 차이';
            if (a.toUpperCase() === b.toUpperCase()) return '대소문자 차이';
        }
        return '값 차이';
    }
    function table(headers, rows) {
        return '<table><thead><tr>' + headers.map(h => '<th scope="col">' + html(h) + '</th>').join('') +
            '</tr></thead><tbody>' + rows.map(row => '<tr>' + row.map(v => '<td>' + v + '</td>').join('') + '</tr>').join('') +
            '</tbody></table>';
    }
    const diff = report.동일키값불일치목록.map((r, i) => [
        String(i + 1), value(r.zx_code_fldname === undefined ? r.코드구분 : r.zx_code_fldname),
        value(r.zx_code_value === undefined ? r.코드값 : r.zx_code_value),
        r.다른필드.map(f => '<div><strong>' + html(f.필드) +
            '</strong> · QHS ' + value(f.QHS) + ' → CoA_CS ' + value(f.CoA_CS) +
            ' <span class="reason">(' + html(reason(f.QHS, f.CoA_CS)) + ')</span></div>').join('')
    ]);
    const add = report.추가예정목록.map(r => [
        value(r.zx_code_fldname), value(r.zx_code_value), value(r.zx_code_cmmt), value(r.zx_code_desc1), value(r.zx_code_desc2)
    ]);
    const abnormal = [
        ...report.QHS키이상보존목록.map(r => ['QHS · 보존', r]),
        ...report.CoA_CS키이상제외목록.map(r => ['CoA_CS · 제외', r])
    ].map(([action, r]) => [html(action), value(r.행ID),
        value(r.zx_code_fldname === undefined ? r.코드구분 : r.zx_code_fldname),
        value(r.zx_code_value === undefined ? r.코드값 : r.zx_code_value)]);
    return '<!doctype html><html lang="ko"><meta charset="utf-8"><title>03 공통코드 비교</title>' +
        '<style>body{margin:30px auto;padding:0 22px;max-width:1400px;font:15px/1.55 "Malgun Gothic",sans-serif;color:#172d42}table{border-collapse:collapse;width:100%;margin-bottom:28px}th,td{border:1px solid #ccd7e2;padding:7px 9px;text-align:left;vertical-align:top}th{background:#e8f1f7}td{white-space:pre-wrap;overflow-wrap:anywhere}tbody tr:nth-child(even){background:#f7f9fb}a{margin-right:1em}</style>' +
        '<h1>03 공통코드 비교</h1><p>추가 예정 ' + report.요약.추가예정 + '건 · 동일 키 값 불일치 ' +
        report.요약.동일키값불일치 + '건. 병합하면 CoA_CS에만 있는 유효한 키를 추가하고 기존 QHS 값은 유지합니다.</p>' +
        '<p>NULL과 빈 문자열은 구분해 표시합니다. 비밀번호·API 키 등 민감한 설정 필드의 값은 [가림]으로 표시합니다.</p>' +
        '<nav><a href="#diff">같은 키의 값 차이</a><a href="#add">추가 예정</a><a href="#invalid">키 이상</a></nav>' +
        '<h2 id="diff">같은 키의 값 차이</h2>' + (diff.length ? table(['번호','zx_code_fldname','zx_code_value','필드별 차이'], diff) : '<p>없음</p>') +
        '<h2 id="add">추가 예정</h2>' + (add.length ? table(['zx_code_fldname','zx_code_value','zx_code_cmmt','zx_code_desc1','zx_code_desc2'], add) : '<p>없음</p>') +
        '<h2 id="invalid">키 이상</h2>' + (abnormal.length ? table(['처리','rowid','zx_code_fldname','zx_code_value'], abnormal) : '<p>없음</p>') + '</html>';
}

function run() {
    for (const file of [target, source]) {
        if (!fs.existsSync(file) || !fs.lstatSync(file).isFile()) throw new Error('DB 파일 확인 실패. ' + file);
    }
    db = new DatabaseSync(target, { readOnly: !apply, enableForeignKeyConstraints: true, timeout: 5000 });
    db.prepare('ATTACH DATABASE ? AS legacy').run(readOnly(source));
    if (!apply) db.exec('PRAGMA query_only=ON');
    db.exec(apply ? 'BEGIN IMMEDIATE' : 'BEGIN');
    const columns = scope => db.prepare('SELECT name, type, pk, hidden FROM pragma_table_xinfo(?, ?) ORDER BY cid')
        .all('zx_code_mstr', scope);
    const targetSchema = columns('main');
    if (!targetSchema.length || encode(targetSchema) !== encode(columns('legacy')) ||
        targetSchema.some(col => col.hidden)) throw new Error('공통코드 컬럼 구성이 다릅니다.');
    if (apply && db.prepare("SELECT 1 FROM main.sqlite_schema WHERE type='trigger' AND tbl_name='zx_code_mstr'").get()) {
        throw new Error('공통코드 테이블의 트리거를 먼저 확인해야 합니다.');
    }

    stage = '공통코드 비교';
    const current = orderedRows('main');
    const legacy = orderedRows('legacy');
    const existing = index(current, 'QHS');
    index(legacy, 'CoA_CS');
    const fields = targetSchema.map(col => col.name);
    const qhsInvalidKeys = invalidKeys(current);
    const legacyInvalidKeys = invalidKeys(legacy);
    const additions = [];
    const differences = [];
    for (const row of legacy) {
        if (!row.valid_key) continue;
        const old = existing.get(key(row));
        const group = row.zx_code_fldname;
        if (!old) {
            additions.push(Object.fromEntries(fields.map(field => [field,
                field === 'zx_code_fldname' || field === 'zx_code_value' ? row[field] : shown(row[field], group, field)])));
        } else {
            const changed = fields.filter(field => encode(old[field]) !== encode(row[field]));
            if (changed.length) {
                differences.push({
                    zx_code_fldname: group,
                    zx_code_value: row.zx_code_value,
                    다른필드: changed.map(field => ({
                        필드: field, QHS: shown(old[field], group, field), CoA_CS: shown(row[field], group, field)
                    }))
                });
            }
        }
    }
    const counts = {
        ...summary(current.length, legacy.length, additions.length, differences.length),
        QHS키이상보존: qhsInvalidKeys.length,
        CoA_CS키이상제외: legacyInvalidKeys.length
    };
    const signature = hash({ targetSchema, current, legacy });
    if (!apply) {
        db.exec('ROLLBACK');
        const report = {
            작업: compareTitle, QHS_DB: target, CoA_CS_DB: source,
            요약: counts, 추가예정목록: additions, 동일키값불일치목록: differences,
            QHS키이상보존목록: qhsInvalidKeys, CoA_CS키이상제외목록: legacyInvalidKeys,
            비교기준해시: signature
        };
        write(comparisonFile, JSON.stringify(report, (_, v) => typeof v === 'bigint' ? String(v) : v, 2) + '\r\n');
        write(readableFile, renderReview(report));
        console.log(JSON.stringify(counts) + '\n확인용 표: ' + readableFile);
        return;
    }

    stage = '확인한 비교 결과 재대조';
    if (!fs.existsSync(comparisonFile)) throw new Error('먼저 03-01-실행-공통코드비교.ps1을 실행해 비교 목록을 확인하세요.');
    const reviewed = JSON.parse(fs.readFileSync(comparisonFile, 'utf8'));
    if (reviewed.비교기준해시 !== signature || reviewed.QHS_DB !== target || reviewed.CoA_CS_DB !== source) {
        throw new Error('비교 이후 공통코드 또는 DB 경로가 달라졌습니다. 비교 파일을 다시 생성해 확인하세요.');
    }
    stage = '신규 코드만 추가';
    const foreignKeys = () => encode(db.prepare('PRAGMA main.foreign_key_check').all());
    const beforeForeignKeys = foreignKeys();
    const names = fields.map(quote).join(', ');
    const values = fields.map(field => 's.' + quote(field)).join(', ');
    const missing = `FROM legacy.zx_code_mstr s WHERE (${validKey('s')}) AND NOT EXISTS (
        SELECT 1 FROM main.zx_code_mstr t
        WHERE t.zx_code_fldname IS s.zx_code_fldname AND t.zx_code_value IS s.zx_code_value
    )`;
    const inserted = db.prepare('INSERT INTO main.zx_code_mstr (' + names + ') SELECT ' + values + ' ' + missing).run().changes;

    stage = '기존 데이터 및 삽입 결과 검증';
    const finalRows = orderedRows('main');
    const after = index(finalRows, '병합 후 QHS');
    const afterByRowId = new Map(finalRows.map(row => [row.original_rowid, row]));
    const existingChanged = current.filter(row => encode(afterByRowId.get(row.original_rowid)) !== encode(row)).length;
    const missingAfter = db.prepare('SELECT COUNT(*) AS n ' + missing).get().n;
    const payload = row => row && fields.map(field => row[field]);
    const newRowsMatch = legacy.every(row => !row.valid_key || existing.has(key(row)) ||
        encode(payload(after.get(key(row)))) === encode(payload(row)));
    const integrity = db.prepare('PRAGMA main.integrity_check').all();
    if (inserted !== additions.length || finalRows.length !== current.length + inserted ||
        existingChanged || missingAfter || !newRowsMatch || beforeForeignKeys !== foreignKeys() ||
        integrity.length !== 1 || integrity[0].integrity_check !== 'ok') {
        throw new Error('병합 후 검증 실패');
    }
    const result = [
        '03. 공통코드 병합', '대상: ' + target, '원본: ' + source,
        '기존 QHS: ' + current.length + '건', '추가: ' + inserted + '건',
        '최종 QHS: ' + finalRows.length + '건', '동일 키·값 불일치: ' + differences.length + '건',
        '기존 QHS 변경: ' + existingChanged + '건', '미반영 코드: ' + missingAfter + '건',
        '기존 QHS 키 이상 보존: ' + qhsInvalidKeys.length + '건',
        'CoA_CS 키 이상 이관 제외: ' + legacyInvalidKeys.length + '건',
        'SQLite 무결성 검사: 통과'
    ];
    stage = '커밋 및 결과 기록';
    db.exec('COMMIT');
    committed = true;
    write(resultFile, [...result, '결과: 병합 완료'].join('\r\n') + '\r\n');
    console.log('병합 완료. 추가 ' + inserted + '건. 결과 파일: ' + resultFile);
}

try {
    run();
} catch (error) {
    if (db?.isTransaction) db.exec('ROLLBACK');
    const status = committed ? 'DB 저장 완료. 결과 파일 저장 실패' : '실패. DB에 변경을 적용하지 않았습니다.';
    if (apply) {
        try { write(resultFile, ['결과: ' + status, '발생 위치: ' + stage, '원인: ' + error.message].join('\r\n') + '\r\n'); }
        catch (reportError) { console.error('결과 기록 실패. ' + reportError.message); }
    }
    console.error(status + ' [' + stage + '] ' + error.message);
    process.exitCode = 1;
} finally {
    if (db) db.close();
}
'@

$previousOutput = $OutputEncoding
$previousConsole = [Console]::OutputEncoding
try {
    $OutputEncoding = [Text.UTF8Encoding]::new($false)
    [Console]::OutputEncoding = $OutputEncoding
    $mode = if ($Apply) { 'Apply' } else { 'Compare' }
    $runner | & $node - $root $outputDir $mode
    if ($LASTEXITCODE -ne 0) {
        throw '03단계 실행 결과를 확인하세요.'
    }
} finally {
    $OutputEncoding = $previousOutput
    [Console]::OutputEncoding = $previousConsole
}
