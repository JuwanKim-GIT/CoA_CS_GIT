param(
    [string]$CoaPath,
    [string]$PythonPath,
    [string]$ArchiveThrough
)

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot '05-TestResult공통.ps1') -Step review -CoaPath $CoaPath -PythonPath $PythonPath -ArchiveThrough $ArchiveThrough
