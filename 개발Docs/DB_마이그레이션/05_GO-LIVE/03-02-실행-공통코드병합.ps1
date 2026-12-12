param([string]$NodePath)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot '03-01-실행-공통코드비교.ps1') -NodePath $NodePath -Apply
