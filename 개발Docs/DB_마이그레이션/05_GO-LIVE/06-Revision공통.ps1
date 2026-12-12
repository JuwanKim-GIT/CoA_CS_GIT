param(
    [Parameter(Mandatory = $true)][ValidateSet(1,2,3)][int]$Step,
    [string]$PythonPath
)

$ErrorActionPreference = 'Stop'
if ($Step -eq 2 -and (Get-Process -Name 'QHS' -ErrorAction SilentlyContinue)) {
    throw 'QHS를 완전히 종료한 뒤 다시 실행하세요.'
}
if (!$PythonPath) {
    foreach ($command in (Get-Command python -CommandType Application -All -ErrorAction SilentlyContinue)) {
        if ($command.Source -like '*\Microsoft\WindowsApps\python.exe') { continue }
        $probe = & $command.Source -c 'import sqlite3, sys; sys.exit(sys.version_info.major != 3)' 2>$null
        if ($LASTEXITCODE -eq 0) {
            $PythonPath = $command.Source
            break
        }
    }
    if (!$PythonPath) { throw 'SQLite를 사용할 수 있는 Python 3를 찾을 수 없습니다. -PythonPath를 지정하세요.' }
}
$arguments = @(
    (Join-Path $PSScriptRoot '06-Revision초기화.py'), $Step,
    '--db-root', (Join-Path $PSScriptRoot '../../../QHS_DB'),
    '--output', (Join-Path $PSScriptRoot 'output')
)
& $PythonPath @arguments
if ($LASTEXITCODE -ne 0) { throw '06단계 실행 결과를 확인하세요.' }
