param(
    [Parameter(Mandatory = $true)][int]$Step,
    [switch]$Execute,
    [string]$CsvPath,
    [string]$WorkDb,
    [string]$PythonPath
)

$ErrorActionPreference = 'Stop'
if ($Step -eq 6 -and $Execute -and (Get-Process -Name 'QHS' -ErrorAction SilentlyContinue)) {
    throw 'QHS를 완전히 종료한 뒤 다시 실행하세요.'
}
if (!$PythonPath) {
    $pythonCommands = Get-Command python -CommandType Application -All -ErrorAction SilentlyContinue
    foreach ($pythonCommand in $pythonCommands) {
        if ($pythonCommand.Source -like '*\Microsoft\WindowsApps\python.exe') { continue }
        $probe = & $pythonCommand.Source -c 'import sqlite3, sys; sys.exit(sys.version_info.major != 3)' 2>$null
        if ($LASTEXITCODE -eq 0) {
            $PythonPath = $pythonCommand.Source
            break
        }
    }
    if (!$PythonPath) { throw 'SQLite를 사용할 수 있는 Python 3를 찾을 수 없습니다. -PythonPath에 python.exe 전체 경로를 지정하세요.' }
}

$dbRoot = Join-Path $PSScriptRoot '../../../QHS_DB'
$outputDir = Join-Path $PSScriptRoot 'output'
if (!$WorkDb) { $WorkDb = Join-Path $outputDir '04-pt2_mstr-migration.db' }
if ($Step -in 3, 4, 5) {
    if (!$CsvPath) {
        $savedCsv = Get-Variable -Name QhsGoLive04CsvPath -Scope Global -ValueOnly -ErrorAction SilentlyContinue
        if ($savedCsv -and (Test-Path -LiteralPath $savedCsv -PathType Leaf)) {
            $CsvPath = $savedCsv
        }
    }
    if (!$CsvPath) {
        Add-Type -AssemblyName System.Windows.Forms
        $dialog = New-Object System.Windows.Forms.OpenFileDialog
        try {
            $dialog.Title = '품목 마스터 CSV 파일 선택'
            $dialog.Filter = 'CSV 파일 (*.csv)|*.csv'
            $dialog.InitialDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../참고자료'))
            $dialog.CheckFileExists = $true
            $dialog.Multiselect = $false
            if ($dialog.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) {
                Write-Host 'CSV 파일 선택을 취소했습니다.'
                return
            }
            $CsvPath = $dialog.FileName
        }
        finally {
            $dialog.Dispose()
        }
    }
    $csvFile = Get-Item -LiteralPath $CsvPath
    if ($csvFile.PSIsContainer -or $csvFile.Extension -ine '.csv') {
        throw 'CSV 파일을 지정하세요.'
    }
    $CsvPath = $csvFile.FullName
    $global:QhsGoLive04CsvPath = $CsvPath
    Write-Host "CSV파일: $CsvPath"
}

$arguments = @(
    (Join-Path $PSScriptRoot '04-품목마스터.py'), $Step,
    '--coa', (Join-Path $dbRoot 'CoA_CS/coa_cs.db'),
    '--qhs', (Join-Path $dbRoot 'qhs_reference.db'),
    '--work', $WorkDb, '--output', $outputDir
)
if ($Step -in 3, 4, 5) { $arguments += @('--csv', $CsvPath) }
if ($Execute) { $arguments += '--execute' }
& $PythonPath @arguments
if ($LASTEXITCODE -ne 0) { throw '04단계 실행 결과를 확인하세요.' }
