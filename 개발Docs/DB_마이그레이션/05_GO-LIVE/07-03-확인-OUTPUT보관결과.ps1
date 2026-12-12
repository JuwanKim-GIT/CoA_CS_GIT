param(
    [string]$OutputRoot,
    [string]$BaselineRoot
)

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot '07-OUTPUT공통.ps1') -Step 3 -OutputRoot $OutputRoot -BaselineRoot $BaselineRoot
