param([string]$PythonPath)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot '06-Revision공통.ps1') -Step 1 -PythonPath $PythonPath
