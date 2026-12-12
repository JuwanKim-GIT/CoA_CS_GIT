param(
    [string]$CoaPath,
    [string]$PythonPath
)

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot '05-TestResult공통.ps1') -Step load -CoaPath $CoaPath -PythonPath $PythonPath
