param(
    [Parameter(Mandatory = $true)][ValidateSet('review','load','verify')][string]$Step,
    [string]$ArchiveThrough,
    [string]$CoaPath,
    [string]$PythonPath
)

$ErrorActionPreference = 'Stop'
if ($Step -eq 'load' -and (Get-Process -Name 'QHS' -ErrorAction SilentlyContinue)) {
    throw 'QHS를 완전히 종료한 뒤 다시 실행하세요.'
}
if (!$PythonPath) {
    $probeCode = if ($Step -eq 'review') { 'import sqlite3, openpyxl' } else { 'import sqlite3' }
    foreach ($command in (Get-Command python -CommandType Application -All -ErrorAction SilentlyContinue)) {
        if ($command.Source -like '*\Microsoft\WindowsApps\python.exe') { continue }
        $probe = & $command.Source -c $probeCode 2>$null
        if ($LASTEXITCODE -eq 0) {
            $PythonPath = $command.Source
            break
        }
    }
    if (!$PythonPath) { throw '필요한 모듈을 사용할 수 있는 Python을 찾을 수 없습니다. 05-01에는 openpyxl도 필요합니다.' }
}
$dbRoot = Join-Path $PSScriptRoot '../../../QHS_DB'
if (!$CoaPath) { $CoaPath = Join-Path $dbRoot 'CoA_CS/coa_cs.db' }
$arguments = @(
    (Join-Path $PSScriptRoot '05-TestResult이관.py'), $Step,
    '--source', $CoaPath,
    '--target', (Join-Path $dbRoot 'qhs_quality.db'),
    '--reference', (Join-Path $dbRoot 'qhs_reference.db'),
    '--output', (Join-Path $PSScriptRoot 'output')
)
if ($ArchiveThrough) { $arguments += @('--archive-through', $ArchiveThrough) }
& $PythonPath @arguments
if ($LASTEXITCODE -ne 0) { throw '05단계 실행 결과를 확인하세요.' }
