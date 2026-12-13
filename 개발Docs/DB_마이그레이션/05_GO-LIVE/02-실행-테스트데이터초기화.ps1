param(
    [string]$NodePath
)

$ErrorActionPreference = 'Stop'
if (Get-Process -Name 'QHS' -ErrorAction SilentlyContinue) {
    throw 'QHS를 완전히 종료한 뒤 다시 실행하세요.'
}
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../QHS_DB')).Path
$codexNode = Join-Path $env:ProgramFiles 'WindowsApps\OpenAI.CodexPrimaryRuntime.v26-1209-1414-0_26.1209.1414.0_x64__3k8sg7r9htsxt\dependencies\node\bin\node.exe'
if ($NodePath) {
    $node = (Resolve-Path -LiteralPath $NodePath -ErrorAction Stop).Path
} else {
    $nodeOnPath = Get-Command node -CommandType Application -ErrorAction SilentlyContinue
    $candidates = @($nodeOnPath.Source, (Join-Path $env:ProgramFiles 'nodejs\node.exe'), $codexNode)
    $node = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
}
if (!$node) {
    throw 'Node.js를 찾을 수 없습니다. SQLite를 지원하는 node.exe의 전체 경로를 -NodePath에 지정하세요.'
}
$outputDir = Join-Path $PSScriptRoot 'output'
$null = New-Item -ItemType Directory -Path $outputDir -Force
$report = Join-Path $outputDir '02-확인-테스트데이터초기화.txt'

$runner = @'
const { DatabaseSync } = require('node:sqlite');
const fs = require('node:fs');
const path = require('node:path');
const [root, report] = process.argv.slice(2);
const modules = ['quality', 'coa', 'message', 'common', 'reference', 'msds'];
const files = Object.fromEntries(modules.map(name => [name, path.join(root, 'qhs_' + name + '.db')]));
const quote = name => '"' + name.replaceAll('"', '""') + '"';
const same = (left, right) => JSON.stringify(left) === JSON.stringify(right);
const now = new Intl.DateTimeFormat('sv-SE', {
    timeZone: 'Asia/Seoul', dateStyle: 'short', timeStyle: 'medium'
}).format(new Date());
const lines = ['02. 테스트 데이터 초기화', '실행 시각 (KST) ' + now, '대상 ' + root];
let db;
let committed = false;
let phase = 'DB 연결';

function count(sql) {
    return db.prepare(sql).get().n;
}

function recordDelete(table, where = '') {
    phase = '삭제 및 잔여 확인 · ' + table;
    const result = db.prepare('DELETE FROM ' + table + where).run();
    const remaining = count('SELECT COUNT(*) AS n FROM ' + table + where);
    if (remaining !== 0) throw new Error('삭제 대상이 남아 있습니다. ' + table);
    const total = count('SELECT COUNT(*) AS n FROM ' + table);
    lines.push(table + ' | 삭제 ' + result.changes + '건 | 잔여 ' + total + '건');
}

function confirmed() {
    return db.prepare(`
        SELECT r.rev_no AS rev, r.rev_date AS date, m.msds_material_type AS type,
               COUNT(DISTINCT m.msds_msds_id) AS count
        FROM msds.rev_mstr r
        JOIN msds.audit_log_hist h ON h.audit_log_rev_no = r.rev_no
        JOIN msds.msds_mstr m ON m.msds_msds_id = h.audit_log_msds_id
        WHERE r.rev_no IN (1000, 2000)
        GROUP BY r.rev_no, r.rev_date, m.msds_material_type ORDER BY r.rev_no, m.msds_material_type
    `).all();
}

function documentSequence() {
    const rows = db.prepare("SELECT seq, typeof(seq) AS kind FROM msds.sqlite_sequence WHERE name='msds_mstr'").all();
    if (rows.length !== 1 || rows[0].kind !== 'integer' || !Number.isSafeInteger(rows[0].seq)) throw new Error('MSDS 문서 ID 발급 기준 확인 실패');
    return rows[0].seq;
}

// Only the initial GO-LIVE cleanup may lower the counter, inside its existing transaction.
function alignDocumentIds(previous) {
    const last = count('SELECT MAX(msds_msds_id) AS n FROM msds.msds_mstr');
    if (!Number.isSafeInteger(last) || last <= 0 || previous < last ||
        last !== count('SELECT MAX(id) AS n FROM keep_msds') ||
        count('SELECT COUNT(*) AS n FROM msds.msds_mstr') !== count('SELECT COUNT(*) AS n FROM keep_msds')) {
        throw new Error('보존할 MSDS 문서와 발급 기준 확인 필요');
    }
    const links = [
        ['audit_log_hist', 'audit_log_msds_id'], ['ai_apply_mstr', 'ai_apply_msds_id'],
        ['ai_applyh_hist', 'ai_applyh_msds_id'], ['ai_correctionh_hist', 'ai_correctionh_msds_id'],
        ['msds_comp_dtl', 'msds_comp_parent_msds_id'], ['msds_oper_dtl', 'msds_oper_parent_msds_id'],
        ['extract_result_dtl', 'extract_result_msds_id'], ['reg_result_dtl', 'reg_result_msds_id']
    ];
    for (const [table, field] of links) {
        if (db.prepare('SELECT 1 FROM msds.' + quote(table) + ' WHERE ' + quote(field) + ' > ? LIMIT 1').get(last)) {
            throw new Error('초기 확정본의 최대 ID보다 큰 문서 참조가 남았습니다. ' + table + '.' + field);
        }
    }
    db.prepare("UPDATE msds.sqlite_sequence SET seq=CAST(? AS INTEGER) WHERE name='msds_mstr'").run(last);
    if (documentSequence() !== last) throw new Error('MSDS 문서 ID 조정 실패');
    lines.push('MSDS ID | 조정 전 ' + previous + ' | 조정 후 ' + last + ' | 다음 ID ' + (last + 1));
}

function run() {
    for (const file of Object.values(files)) {
        if (!fs.existsSync(file) || !fs.lstatSync(file).isFile()) throw new Error('DB 파일 확인 실패. ' + file);
    }
    db = new DatabaseSync(files.quality, { enableForeignKeyConstraints: true, timeout: 5000 });
    for (const name of modules.slice(1)) {
        db.prepare('ATTACH DATABASE ? AS ' + name).run(files[name]);
    }
    const scopes = ['main', ...modules.slice(1)];
    for (const name of scopes) {
        if (db.prepare('PRAGMA ' + name + '.journal_mode').get().journal_mode !== 'delete') {
            throw new Error('기존 DELETE 저널 모드를 확인하세요. ' + name);
        }
    }

    db.exec('BEGIN IMMEDIATE');
    phase = 'MSDS 문서 ID 구조 확인';
    const schema = db.prepare("SELECT sql FROM msds.sqlite_schema WHERE type='table' AND name='msds_mstr'").get();
    if (!/\bmsds_msds_id\s+INTEGER\s+PRIMARY\s+KEY\s+AUTOINCREMENT\b/i.test(schema?.sql ?? '')) {
        throw new Error('01-01 MSDS 문서 ID 전환을 먼저 실행하세요.');
    }
    const previousSequence = documentSequence();
    phase = '초기 확정본 확인';
    const foreignKeys = () => scopes.map(name => db.prepare('PRAGMA ' + name + '.foreign_key_check').all());
    const beforeForeignKeys = foreignKeys();
    const beforeConfirmed = confirmed();
    const cancelledBaseline = count('SELECT COUNT(*) AS n FROM msds.revh_hist WHERE revh_no IN (1000, 2000)');
    if (beforeConfirmed.length !== 2 || beforeConfirmed[0].rev !== 1000 || beforeConfirmed[0].type !== 'FG' ||
        beforeConfirmed[1].rev !== 2000 || beforeConfirmed[1].type !== 'RM' || cancelledBaseline > 0) {
        throw new Error('제품 REV 1000과 원료 REV 2000의 확정 상태를 확인하세요.');
    }

    phase = '보존·삭제 대상 ID 선정';
    db.exec(`
        CREATE TEMP TABLE keep_msds AS
        SELECT DISTINCT m.msds_msds_id AS id FROM msds.msds_mstr m
        JOIN msds.audit_log_hist h ON h.audit_log_msds_id = m.msds_msds_id
        WHERE (m.msds_material_type = 'FG' AND h.audit_log_rev_no = 1000)
           OR (m.msds_material_type = 'RM' AND h.audit_log_rev_no = 2000);
        CREATE UNIQUE INDEX temp.keep_msds_id ON keep_msds(id);
        CREATE TEMP TABLE remove_msds AS SELECT msds_msds_id AS id FROM msds.msds_mstr
        WHERE msds_msds_id NOT IN (SELECT id FROM keep_msds);
        CREATE UNIQUE INDEX temp.remove_msds_id ON remove_msds(id);
        CREATE TEMP TABLE remove_apply AS SELECT ai_apply_id AS id FROM msds.ai_apply_mstr
        WHERE ai_apply_msds_id IN (SELECT id FROM remove_msds);
        CREATE UNIQUE INDEX temp.remove_apply_id ON remove_apply(id);
    `);

    const learning = db.prepare("SELECT name FROM msds.sqlite_schema WHERE type = 'table' AND name GLOB 'ai_*' ORDER BY name")
        .all().map(({ name }) => name).filter(name => !['ai_apply_mstr', 'ai_applyd_det', 'ai_applyh_hist'].includes(name));
    const preserved = [
        ['common.zx_code_mstr', ''],
        ['reference.pt2_mstr', ''],
        ['reference.cas_ref_mstr', ''],
        ['reference.casref_mstr', ''],
        ...learning.map(name => ['msds.' + quote(name), '']),
        ['msds.rev_mstr', ' WHERE rev_no IN (1000, 2000)'],
        ['msds.audit_log_hist', ' WHERE audit_log_rev_no IN (1000, 2000) AND audit_log_msds_id IN (SELECT id FROM keep_msds)'],
        ['msds.msds_mstr', ' WHERE msds_msds_id IN (SELECT id FROM keep_msds)'],
        ['msds.msds_comp_dtl', ' WHERE msds_comp_parent_msds_id IN (SELECT id FROM keep_msds)'],
        ['msds.msds_oper_dtl', ' WHERE msds_oper_parent_msds_id IN (SELECT id FROM keep_msds)'],
        ['msds.reg_result_dtl', ' WHERE reg_result_msds_id IN (SELECT id FROM keep_msds)'],
        ['msds.extract_result_dtl', ' WHERE extract_result_msds_id IN (SELECT id FROM keep_msds)'],
        ['msds.ai_apply_mstr', ' WHERE ai_apply_msds_id IN (SELECT id FROM keep_msds)'],
        ['msds.ai_applyd_det', ' WHERE ai_applyd_apply_id IN (SELECT ai_apply_id FROM msds.ai_apply_mstr WHERE ai_apply_msds_id IN (SELECT id FROM keep_msds))'],
        ['msds.ai_applyh_hist', ' WHERE ai_applyh_msds_id IN (SELECT id FROM keep_msds)']
    ];
    for (const [i, [table, filter]] of preserved.entries()) {
        phase = '보존 기준 저장 · ' + table;
        db.exec('CREATE TEMP TABLE preserved_' + i + ' AS SELECT * FROM ' + table + filter);
    }

    lines.push('삭제 결과');
    const removeMsds = ' IN (SELECT id FROM remove_msds)';
    const removeComponents = ' IN (SELECT msds_comp_msds_id FROM msds.msds_comp_dtl WHERE msds_comp_parent_msds_id' + removeMsds + ')';
    recordDelete('msds.ai_applyd_det', ' WHERE ai_applyd_apply_id IN (SELECT id FROM remove_apply)');
    recordDelete('msds.ai_applyh_hist', ' WHERE ai_applyh_msds_id' + removeMsds);
    recordDelete('msds.ai_apply_mstr', ' WHERE ai_apply_id IN (SELECT id FROM remove_apply)');
    recordDelete('msds.reg_result_dtl', ' WHERE reg_result_msds_id' + removeMsds + ' OR reg_result_comp_id' + removeComponents);
    recordDelete('msds.extract_result_dtl', ' WHERE extract_result_msds_id' + removeMsds + ' OR extract_result_comp_id' + removeComponents);
    recordDelete('msds.msds_oper_dtl', ' WHERE msds_oper_parent_msds_id' + removeMsds);
    recordDelete('msds.msds_comp_dtl', ' WHERE msds_comp_parent_msds_id' + removeMsds);
    recordDelete('msds.audit_log_hist', ' WHERE audit_log_rev_no IS NULL OR audit_log_rev_no NOT IN (1000, 2000) OR audit_log_msds_id NOT IN (SELECT id FROM keep_msds)');
    recordDelete('msds.msds_mstr', ' WHERE msds_msds_id' + removeMsds);
    recordDelete('msds.rev_mstr', ' WHERE rev_no NOT IN (1000, 2000)');
    recordDelete('msds.revh_hist');
    for (const table of ['coa.coad_det', 'coa.coa_mstr', 'main.qmir_det', 'main.qmirh_hist',
        'message.msg_mstr',
        ...scopes.map(name => name + '.qhs_audith_hist')]) {
        recordDelete(table);
    }

    lines.push('보존 검증');
    for (const [i, [table, filter]] of preserved.entries()) {
        phase = '보존 데이터 검증 · ' + table;
        const previous = 'SELECT * FROM preserved_' + i;
        const current = 'SELECT * FROM ' + table + filter;
        const oldCount = count('SELECT COUNT(*) AS n FROM (' + previous + ')');
        if (oldCount !== count('SELECT COUNT(*) AS n FROM (' + current + ')') ||
            db.prepare('SELECT 1 FROM (' + previous + ' EXCEPT ' + current + ') LIMIT 1').get() ||
            db.prepare('SELECT 1 FROM (' + current + ' EXCEPT ' + previous + ') LIMIT 1').get()) {
            throw new Error('보존 데이터가 변경되었습니다. ' + table);
        }
        lines.push(table + ' | ' + oldCount + '건 일치');
    }
    phase = '초기 확정본 MSDS 문서 ID 조정';
    alignDocumentIds(previousSequence);
    phase = '확정본 및 외래키 검증';
    if (!same(beforeConfirmed, confirmed()) || !same(beforeForeignKeys, foreignKeys())) {
        throw new Error('확정본 또는 기존 외래키 상태가 변경되었습니다.');
    }
    lines.push(...beforeConfirmed.map(row => 'REV ' + row.rev + ' | ' + row.type + ' | ' + row.count + '건 보존'));
    for (const [i, name] of scopes.entries()) {
        phase = '무결성 검사 · ' + name;
        const check = db.prepare('PRAGMA ' + name + '.quick_check').all();
        if (check.length !== 1 || check[0].quick_check !== 'ok') throw new Error('무결성 검사 실패. ' + name);
        lines.push(name + ' | quick_check 통과 | 기존 외래키 불일치 ' + beforeForeignKeys[i].length + '건');
    }

    phase = '커밋 및 확인 파일 기록';
    const pending = report + '.pending';
    fs.writeFileSync(pending, [...lines, '결과 기록 중: DB 커밋 확인 전'].join('\r\n') + '\r\n');
    db.exec('COMMIT');
    committed = true;
    fs.writeFileSync(pending, [...lines, '결과: 초기화 완료'].join('\r\n') + '\r\n');
    fs.renameSync(pending, report);
    console.log('초기화 완료. 확인 파일 ' + report);
}

try {
    run();
} catch (error) {
    if (db?.isTransaction) db.exec('ROLLBACK');
    const state = committed ? 'DB 저장 완료. 결과 파일 저장 실패' : '실패. DB 변경을 적용하지 않았습니다.';
    try {
        fs.writeFileSync(report, [...lines.slice(0, 3), '결과: ' + state, '발생 위치: ' + phase, '원인: ' + error.message].join('\r\n') + '\r\n');
    } catch (reportError) {
        console.error('확인 파일 기록 실패. ' + reportError.message);
    }
    console.error(state + ' [' + phase + '] ' + error.message);
    process.exitCode = 1;
} finally {
    if (db) db.close();
}
'@

$oldOutputEncoding = $OutputEncoding
$oldConsoleEncoding = [Console]::OutputEncoding
try {
    $utf8 = [Text.UTF8Encoding]::new($false)
    $OutputEncoding = $utf8
    [Console]::OutputEncoding = $utf8
    $runner | & $node - $root $report
    if ($LASTEXITCODE -ne 0) {
        throw '02단계 실행 결과를 확인하세요.'
    }
} finally {
    $OutputEncoding = $oldOutputEncoding
    [Console]::OutputEncoding = $oldConsoleEncoding
}
