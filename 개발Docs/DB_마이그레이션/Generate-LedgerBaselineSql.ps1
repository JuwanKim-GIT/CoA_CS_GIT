param(
    [string]$ExcelPath = 'C:\QHS\QHS-개발\개발Docs\참고자료\제품유해물질목록-Rev11(~2026.08).xlsx',
    [string]$SheetEntry = 'xl/worksheets/sheet4.xml',
    [string]$MaterialType = 'FG',
    [int]$RevNo = 1000,
    [string]$RevDate = '2026-08-31',
    [string]$OutSqlPath = 'C:\QHS\QHS-개발\개발Docs\DB_마이그레이션\03_대장초기이관_qhs_msds\qhs_msds_01_1000_제품대장_초기이관.sql'
)

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Esc([string]$s) {
    if ($null -eq $s) { return "''" }
    return "'" + ($s.Trim() -replace "'", "''") + "'"
}

function NormCas([string]$s) {
    if ($null -eq $s) { return '' }
    $s = $s.Trim()
    if ($s -match '^0+(\d+-\d+-\d+)$') { return $Matches[1] }
    return $s
}

function NormDate([string]$s) {
    if ($null -eq $s) { return '' }
    $s = $s.Trim()
    if ($s -match '^\d{5}(\.\d+)?$') {
        try { return ([datetime]'1899-12-30').AddDays([double]$s).ToString('yyyy-MM-dd') } catch {}
    }
    return $s
}

$zip = [System.IO.Compression.ZipFile]::OpenRead($ExcelPath)
try {
    $ssXml = [xml](New-Object IO.StreamReader($zip.GetEntry('xl/sharedStrings.xml').Open(), [Text.Encoding]::UTF8)).ReadToEnd()
    $ns = New-Object Xml.XmlNamespaceManager($ssXml.NameTable)
    $ns.AddNamespace('s', 'http://schemas.openxmlformats.org/spreadsheetml/2006/main')
    $strings = @($ssXml.SelectNodes('//s:si', $ns) | ForEach-Object { $_.InnerText })

    $sh = [xml](New-Object IO.StreamReader($zip.GetEntry($SheetEntry).Open(), [Text.Encoding]::UTF8)).ReadToEnd()
    $rows = $sh.SelectNodes('//s:sheetData/s:row', $ns)
} finally {
    $zip.Dispose()
}

$sb = New-Object Text.StringBuilder
[void]$sb.AppendLine("-- ============================================================================")
[void]$sb.AppendLine("-- 대상 DB: qhs_msds.db (초기 확정 대장 이관: $MaterialType / REV $RevNo)")
[void]$sb.AppendLine("-- 원본 파일: $(Split-Path $ExcelPath -Leaf)")
[void]$sb.AppendLine("-- ============================================================================")
[void]$sb.AppendLine("BEGIN TRANSACTION;")
[void]$sb.AppendLine("INSERT OR IGNORE INTO rev_mstr (rev_no, rev_date) VALUES ($RevNo, $(Esc $RevDate));")

$msdsId = 0
$compCount = 0
$curCode = ''

foreach ($row in $rows) {
    $rNum = [int]$row.r
    if ($rNum -lt 7) { continue }

    $cols = @{}
    foreach ($c in $row.c) {
        $colRef = ($c.r -replace '\d+', '')
        $v = $c.v
        if ($c.t -eq 's' -and $null -ne $v) { $v = $strings[[int]$v] }
        $cols[$colRef] = if ($null -eq $v) { '' } else { ($v -replace "[\r\n]+", ' ').Trim() }
    }

    $b = $cols['B']
    $cName = $cols['C']
    $cas = NormCas $cols['D']
    if ([string]::IsNullOrWhiteSpace($b) -and [string]::IsNullOrWhiteSpace($cName) -and [string]::IsNullOrWhiteSpace($cas)) { continue }

    if (-not [string]::IsNullOrWhiteSpace($b)) {
        $curCode = $b
        $msdsId++
        $revDateVal = NormDate $cols['F']
        $mol = $cols['G']
        $lel = $cols['H']
        $uel = $cols['I']
        $flash = $cols['P']
        $autoIgn = $cols['Q']
        $vapor = $cols['R']
        $corr = $cols['S']
        $react = $cols['T']
        $now = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')

        $compSort = 0
        [void]$sb.AppendLine(
            "INSERT INTO msds_mstr (msds_file_name, msds_file_path, msds_file_hash, msds_material_type, msds_graco_code, msds_product_name_ai, msds_revision_date_ai, msds_molecular_formula_ai, msds_lel_ai, msds_uel_ai, msds_flash_point_ai, msds_autoignition_temp_ai, msds_vapor_pressure_ai, msds_corrosive_flag_ai, msds_reactivity_ai, msds_is_latest, msds_registered_at, msds_updated_at, msds_is_deleted) " +
            "VALUES ('', '', '', $(Esc $MaterialType), $(Esc $curCode), $(Esc $curCode), $(Esc $revDateVal), $(Esc $mol), $(Esc $lel), $(Esc $uel), $(Esc $flash), $(Esc $autoIgn), $(Esc $vapor), $(Esc $corr), $(Esc $react), 'Y', $(Esc $now), $(Esc $now), 0);"
        )
        [void]$sb.AppendLine(
            "INSERT INTO audit_log_hist (audit_log_msds_id, audit_log_graco_code, audit_log_product_name, audit_log_action, audit_log_rev_no, audit_log_datetime, audit_log_user_id, audit_log_content) " +
            "VALUES ((SELECT MAX(msds_msds_id) FROM msds_mstr), $(Esc $curCode), $(Esc $curCode), 'INSERT', $RevNo, $(Esc $now), 'MIGRATION', '{`"type`":`"NEW`",`"fields`":[]}');"
        )
    }

    if ($msdsId -gt 0 -and (-not [string]::IsNullOrWhiteSpace($cName) -or -not [string]::IsNullOrWhiteSpace($cas))) {
        $compCount++
        $compSort++
        $content = $cols['E']
        $stel = $cols['J']
        $twa = $cols['K']
        $oral = $cols['L']
        $dermal = $cols['M']
        $inhalParts = @($cols['N'], $cols['O']) | Where-Object { $_ -and $_ -ne '해당없음' -and $_ -ne 'NA' }
        $inhal = if ($inhalParts.Count -gt 0) { $inhalParts -join ' / ' } else { $cols['N'] }

        [void]$sb.AppendLine(
            "INSERT INTO msds_comp_dtl (msds_comp_parent_msds_id, msds_comp_name, msds_comp_cas_no, msds_comp_sort_order, msds_comp_content_raw_ai, msds_comp_stel_ai, msds_comp_twa_ai, msds_comp_oral_ld50_ai, msds_comp_dermal_ld50_ai, msds_comp_inhalation_lc50_ai) " +
            "VALUES ((SELECT MAX(msds_msds_id) FROM msds_mstr), $(Esc $cName), $(Esc $cas), $compSort, $(Esc $content), $(Esc $stel), $(Esc $twa), $(Esc $oral), $(Esc $dermal), $(Esc $inhal));"
        )
    }
}

[void]$sb.AppendLine("COMMIT;")
[IO.File]::WriteAllText($OutSqlPath, $sb.ToString(), (New-Object Text.UTF8Encoding($false)))
Write-Output "Generated $OutSqlPath : Products(msds_mstr)=$msdsId, Components(msds_comp_dtl)=$compCount"
