param(
    [string]$CsvPath,
    [string]$WorkDb,
    [string]$PythonPath
)

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot '04-품목마스터공통.ps1') -Step 1 -Execute -CsvPath $CsvPath -WorkDb $WorkDb -PythonPath $PythonPath
