param(
    [string]$BackupZip,
    [string]$WorkDb,
    [string]$PythonPath
)

$ErrorActionPreference = 'Stop'
if (!$BackupZip) {
    Add-Type -AssemblyName System.Windows.Forms
    $dialog = New-Object System.Windows.Forms.OpenFileDialog
    try {
        $dialog.Title = '08-01 | 이번 01단계에서 만든 QHS_DB 작업 전 백업을 선택하세요.'
        $dialog.InitialDirectory = 'C:\QHS\백업'
        $dialog.Filter = '01단계 작업 전 백업|QHS_DB_GO-LIVE_작업전_*.zip|ZIP 파일|*.zip'
        $dialog.CheckFileExists = $true
        $dialog.RestoreDirectory = $true
        if ($dialog.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) {
            Write-Host '백업 선택을 취소했습니다. 검증을 진행하지 않았습니다.'
            return
        }
        $BackupZip = $dialog.FileName
    } finally {
        $dialog.Dispose()
    }
}
$zip = Get-Item -LiteralPath $BackupZip
if ($zip.PSIsContainer -or $zip.Extension -ine '.zip') { throw '01단계 작업 전 ZIP 파일을 선택하세요.' }
Write-Host "작업 전 백업  $($zip.FullName)"

if (!$PythonPath) {
    foreach ($candidate in (Get-Command python -CommandType Application -All -ErrorAction SilentlyContinue)) {
        if ($candidate.Source -like '*\Microsoft\WindowsApps\python.exe') { continue }
        try {
            & $candidate.Source -I -B -c 'import sqlite3, sys; sys.exit(sys.version_info < (3, 8))' 2>$null
            if ($LASTEXITCODE -eq 0) {
                $PythonPath = $candidate.Source
                break
            }
        } catch { continue }
    }
}
if (!$PythonPath) { throw 'SQLite를 지원하는 Python 3.8 이상이 필요합니다. -PythonPath에 python.exe 경로를 지정하세요.' }
$python = (Resolve-Path -LiteralPath $PythonPath).ProviderPath
if (Get-Process -Name 'QHS' -ErrorAction SilentlyContinue) {
    throw 'QHS를 완전히 종료한 후 다시 실행하세요.'
}
$arguments = @('-I', '-B', (Join-Path $PSScriptRoot '08-01-최종검증.py'), $zip.FullName)
if ($WorkDb) { $arguments += @('--work', (Resolve-Path -LiteralPath $WorkDb).ProviderPath) }
& $python @arguments
if ($LASTEXITCODE -ne 0) { throw '08-01 검증을 통과하지 못했습니다. 표시된 내용을 확인하고 회사 복사는 보류하세요.' }
