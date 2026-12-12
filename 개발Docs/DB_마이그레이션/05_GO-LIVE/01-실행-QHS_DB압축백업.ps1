param(
    [string]$BackupDirectory = 'C:\QHS\백업'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../QHS_DB')).Path
$backup = [IO.Path]::GetFullPath($BackupDirectory)
$sourcePrefix = $source.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
if ($backup.TrimEnd('\', '/').Equals($source, [StringComparison]::OrdinalIgnoreCase) -or
    $backup.StartsWith($sourcePrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw '백업 저장 위치는 QHS_DB 폴더 밖으로 지정하세요.'
}
if (Get-Process -Name 'QHS' -ErrorAction SilentlyContinue) {
    throw 'QHS를 완전히 종료한 뒤 다시 실행하세요.'
}

[void][IO.Directory]::CreateDirectory($backup)
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss_fff'
$archivePath = Join-Path $backup "QHS_DB_GO-LIVE_작업전_$stamp.zip"
$partial = "$archivePath.partial"
try {
    [IO.Compression.ZipFile]::CreateFromDirectory(
        $source, $partial, [IO.Compression.CompressionLevel]::Optimal, $true
    )
    $archive = [IO.Compression.ZipFile]::OpenRead($partial)
    try {
        $required = @(
            'qhs_coa.db', 'qhs_common.db', 'qhs_message.db',
            'qhs_msds.db', 'qhs_quality.db', 'qhs_reference.db',
            'CoA_CS/coa_cs.db'
        )
        $entries = @($archive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
        $missing = @($required | Where-Object { "QHS_DB/$_" -notin $entries })
        if ($missing.Count -gt 0) {
            throw "압축 파일에 필요한 DB가 빠져 있습니다: $($missing -join ', ')"
        }
    } finally {
        $archive.Dispose()
    }
    [IO.File]::Move($partial, $archivePath)
    Write-Output "백업 완료: $archivePath"
    Write-Output 'ZIP을 열어 필수 DB 7개가 포함된 것을 확인했습니다.'
} finally {
    if (Test-Path -LiteralPath $partial) {
        Remove-Item -LiteralPath $partial
    }
}
