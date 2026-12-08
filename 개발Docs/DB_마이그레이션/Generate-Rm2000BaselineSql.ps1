param(
    [string]$ExcelPath = 'C:\QHS\QHS-개발\개발Docs\참고자료\원료 유해물질목록 (RM Inventory) Rev.135.xlsx',
    [string]$SheetEntry = 'xl/worksheets/sheet5.xml',
    [string]$MaterialType = 'RM',
    [int]$RevNo = 2000,
    [string]$RevDate = '2026-08-31',
    [string]$OutSqlPath = 'C:\QHS\QHS-개발\개발Docs\DB_마이그레이션\03_대장초기이관_qhs_msds\qhs_msds_02_2000_원료대장_초기이관.sql'
)

Add-Type -AssemblyName System.IO.Compression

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

function ParseToxicity([string]$raw) {
    $res = @{ oral = ''; dermal = ''; inhal = '' }
    if ([string]::IsNullOrWhiteSpace($raw)) { return $res }
    if ($raw -match '경구\s*[:：]\s*([^○\-]+)') { $res.oral = $Matches[1].Trim() }
    if ($raw -match '경피\s*[:：]\s*([^○\-]+)') { $res.dermal = $Matches[1].Trim() }
    if ($raw -match '흡입\s*[:：]\s*([^○\-]+)') { $res.inhal = $Matches[1].Trim() }
    if ($res.oral -eq '' -and $res.dermal -eq '' -and $res.inhal -eq '') {
        $res.oral = $raw.Trim()
    }
    return $res
}

$fs = New-Object System.IO.FileStream($ExcelPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
$zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Read)
try {
    $ssXml = [xml](New-Object IO.StreamReader($zip.GetEntry('xl/sharedStrings.xml').Open(), [Text.Encoding]::UTF8)).ReadToEnd()
    $ns = New-Object Xml.XmlNamespaceManager($ssXml.NameTable)
    $ns.AddNamespace('s', 'http://schemas.openxmlformats.org/spreadsheetml/2006/main')
    $strings = @($ssXml.SelectNodes('//s:si', $ns) | ForEach-Object { $_.InnerText })

    $sh = [xml](New-Object IO.StreamReader($zip.GetEntry($SheetEntry).Open(), [Text.Encoding]::UTF8)).ReadToEnd()
    $rows = $sh.SelectNodes('//s:sheetData/s:row', $ns)
} finally {
    $zip.Dispose()
    $fs.Dispose()
}

$sb = New-Object Text.StringBuilder
[void]$sb.AppendLine("-- ============================================================================")
[void]$sb.AppendLine("-- 대상 DB: qhs_msds.db (초기 확정 대장 이관: $MaterialType / REV $RevNo)")
[void]$sb.AppendLine("-- 원본 파일: $(Split-Path $ExcelPath -Leaf)")
[void]$sb.AppendLine("-- 대상 시트: RM Inventory 원재료유해물질목록 ($SheetEntry)")
[void]$sb.AppendLine("-- ============================================================================")
[void]$sb.AppendLine("BEGIN TRANSACTION;")
[void]$sb.AppendLine("INSERT OR IGNORE INTO rev_mstr (rev_no, rev_date) VALUES ($RevNo, $(Esc $RevDate));")

$msdsCount = 0
$compCount = 0
$curCode = ''
$compSort = 0
$now = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')

foreach ($row in $rows) {
    $rNum = [int]$row.r
    if ($rNum -lt 9) { continue }

    $cols = @{}
    foreach ($c in $row.c) {
        $colRef = ($c.r -replace '\d+', '')
        $v = $c.v
        if ($c.t -eq 's' -and $null -ne $v) { $v = $strings[[int]$v] }
        $cols[$colRef] = if ($null -eq $v) { '' } else { ($v -replace "[\r\n]+", ' ').Trim() }
    }

    $b = $cols['B']
    $cCode = $cols['C']
    $code = if (-not [string]::IsNullOrWhiteSpace($b)) { $b } else { $cCode }
    $cName = $cols['J']
    $cas = NormCas $cols['K']
    if ([string]::IsNullOrWhiteSpace($code) -and [string]::IsNullOrWhiteSpace($cName) -and [string]::IsNullOrWhiteSpace($cas)) { continue }

    $isNewMaster = (-not [string]::IsNullOrWhiteSpace($b)) -or ($code -ne '' -and $code -ne $curCode)
    if ($isNewMaster -and -not [string]::IsNullOrWhiteSpace($code)) {
        $curCode = $code
        $msdsCount++
        $compSort = 0

        $prodName = if ($cols['D']) { $cols['D'] } else { $curCode }
        $supplier = $cols['E']
        $moelNo   = $cols['G']
        $revDateVal = NormDate $cols['H']
        $corr     = $cols['I']
        $ppe      = $cols['Q']
        $lel      = $cols['R']
        $uel      = $cols['S']
        $flash    = $cols['T']
        $autoIgn  = $cols['U']
        $vapor    = $cols['V']
        $react    = $cols['W']
        $unNo     = $cols['Y']
        $hazClass = $cols['AO']

        [void]$sb.AppendLine(
            "INSERT INTO msds_mstr (msds_file_name, msds_file_path, msds_file_hash, msds_material_type, msds_graco_code, msds_product_name_ai, msds_supplier_name_ai, msds_moel_submission_no_ai, msds_revision_date_ai, msds_corrosive_flag_ai, msds_ppe_ai, msds_lel_ai, msds_uel_ai, msds_flash_point_ai, msds_autoignition_temp_ai, msds_vapor_pressure_ai, msds_reactivity_ai, msds_un_number_ai, msds_hazardous_goods_class_ai, msds_is_latest, msds_registered_at, msds_updated_at, msds_is_deleted) " +
            "VALUES ('', '', '', $(Esc $MaterialType), $(Esc $curCode), $(Esc $prodName), $(Esc $supplier), $(Esc $moelNo), $(Esc $revDateVal), $(Esc $corr), $(Esc $ppe), $(Esc $lel), $(Esc $uel), $(Esc $flash), $(Esc $autoIgn), $(Esc $vapor), $(Esc $react), $(Esc $unNo), $(Esc $hazClass), 'Y', $(Esc $now), $(Esc $now), 0);"
        )
        [void]$sb.AppendLine(
            "INSERT INTO audit_log_hist (audit_log_msds_id, audit_log_graco_code, audit_log_product_name, audit_log_action, audit_log_rev_no, audit_log_datetime, audit_log_user_id, audit_log_content) " +
            "VALUES ((SELECT MAX(msds_msds_id) FROM msds_mstr), $(Esc $curCode), $(Esc $prodName), 'INSERT', $RevNo, $(Esc $now), 'MIGRATION', '{`"type`":`"NEW`",`"fields`":[]}');"
        )
    }

    if ($msdsCount -gt 0 -and (-not [string]::IsNullOrWhiteSpace($cName) -or -not [string]::IsNullOrWhiteSpace($cas))) {
        $compCount++
        $compSort++
        $contentRaw = $cols['L']
        $contentMax = $cols['M']
        $twa        = $cols['O']
        $stel       = $cols['P']
        $tox        = ParseToxicity $cols['X']

        [void]$sb.AppendLine(
            "INSERT INTO msds_comp_dtl (msds_comp_parent_msds_id, msds_comp_name, msds_comp_cas_no, msds_comp_sort_order, msds_comp_content_raw_ai, msds_comp_content_max_ai, msds_comp_twa_ai, msds_comp_stel_ai, msds_comp_oral_ld50_ai, msds_comp_dermal_ld50_ai, msds_comp_inhalation_lc50_ai) " +
            "VALUES ((SELECT MAX(msds_msds_id) FROM msds_mstr), $(Esc $cName), $(Esc $cas), $compSort, $(Esc $contentRaw), $(Esc $contentMax), $(Esc $twa), $(Esc $stel), $(Esc $tox.oral), $(Esc $tox.dermal), $(Esc $tox.inhal));"
        )
    }
}

[void]$sb.AppendLine("COMMIT;")
[IO.File]::WriteAllText($OutSqlPath, $sb.ToString(), (New-Object Text.UTF8Encoding($false)))
Write-Output "Generated: $OutSqlPath (RM Masters: $msdsCount, Components: $compCount)"
