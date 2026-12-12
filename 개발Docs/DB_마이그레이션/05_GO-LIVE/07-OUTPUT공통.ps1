param(
    [Parameter(Mandatory = $true)][ValidateSet(1,2,3)][int]$Step,
    [string]$OutputRoot,
    [string]$BaselineRoot
)

$ErrorActionPreference = 'Stop'
$localOutput = Join-Path $PSScriptRoot '../../../OUTPUT'
if (!$OutputRoot) { $OutputRoot = $localOutput }
if (!$BaselineRoot) { $BaselineRoot = Join-Path $localOutput 'MSDS_INVENTORY' }
$root = (Resolve-Path -LiteralPath $OutputRoot).ProviderPath
$resultDir = Join-Path $PSScriptRoot 'output'
$resultFullPath = [IO.Path]::GetFullPath($resultDir)
if ($root.TrimEnd('\') -ieq $resultFullPath.TrimEnd('\')) {
    throw 'QHS 산출물 OUTPUT 경로를 지정하세요.'
}
$planPath = Join-Path $resultDir '07-01-OUTPUT정리계획.json'
$reviewPath = Join-Path $resultDir '07-01-OUTPUT정리대상.csv'
$resultPath = Join-Path $resultDir '07-03-OUTPUT보관확인.csv'

function Get-HashValue([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Get-TestFiles {
    foreach ($folder in @('COA_DOCS', 'MSDS_INVENTORY')) {
        $path = Join-Path $root $folder
        if (!(Test-Path -LiteralPath $path -PathType Container)) { continue }
        foreach ($item in (Get-ChildItem -LiteralPath $path -File)) {
            $isTest = if ($folder -eq 'COA_DOCS') {
                $item.Name -match '^CoA-.*\.xlsx$'
            } else {
                $item.Name -match '^MSDS_Inventory_(FG|RM)_REV\d+_.*\.xlsx$' -and
                $item.Name -notmatch '^MSDS_Inventory_(FG_REV1000|RM_REV2000)_'
            }
            if ($isTest) {
                [pscustomobject]@{ Folder = $folder; Name = $item.Name; Hash = (Get-HashValue $item.FullName) }
            }
        }
    }
}

if ($Step -eq 1) {
    $sourceDir = (Resolve-Path -LiteralPath $BaselineRoot).ProviderPath
    $baselines = foreach ($pattern in @('MSDS_Inventory_FG_REV1000_*.xlsx', 'MSDS_Inventory_RM_REV2000_*.xlsx')) {
        $matches = @(Get-ChildItem -LiteralPath $sourceDir -File -Filter $pattern)
        if ($matches.Count -ne 1) { throw "$pattern 확정대장이 정확히 한 개 있어야 합니다. 현재 $($matches.Count)개" }
        [pscustomobject]@{ Source = $matches[0].FullName; Name = $matches[0].Name; Hash = (Get-HashValue $matches[0].FullName) }
    }
    $archive = Join-Path $resultDir ('07-OUTPUT정리보관-' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
    $plan = [pscustomobject]@{ Root = $root; Archive = $archive; Baselines = @($baselines); Tests = @(Get-TestFiles) }
    $null = New-Item -ItemType Directory -Path $resultDir -Force
    $plan | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $planPath -Encoding UTF8
    @(
        foreach ($file in $plan.Baselines) {
            [pscustomobject]@{ 처리 = '확정대장 보관'; 파일 = $file.Source; SHA256 = $file.Hash }
        }
        foreach ($file in $plan.Tests) {
            [pscustomobject]@{ 처리 = '테스트 산출물 이동'; 파일 = (Join-Path (Join-Path $root $file.Folder) $file.Name); SHA256 = $file.Hash }
        }
    ) | Export-Csv -LiteralPath $reviewPath -NoTypeInformation -Encoding UTF8
    Write-Output $reviewPath
    return
}

$plan = Get-Content -LiteralPath $planPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($plan.Root -ine $root) { throw '07-01에서 확인한 OUTPUT 경로와 다릅니다.' }
$inventory = Join-Path $root 'MSDS_INVENTORY'
if ($Step -eq 2) {
    if (Get-Process -Name 'QHS' -ErrorAction SilentlyContinue) { throw 'QHS를 완전히 종료한 뒤 다시 실행하세요.' }
    foreach ($file in $plan.Baselines) {
        if ((Get-HashValue $file.Source) -ne $file.Hash) { throw "확정대장이 확인 후 바뀌었습니다: $($file.Source)" }
        $dest = Join-Path $inventory $file.Name
        if ((Test-Path -LiteralPath $dest) -and (Get-HashValue $dest) -ne $file.Hash) {
            throw "같은 이름의 확정대장 내용이 다릅니다: $dest"
        }
    }
    $seen = @{}
    foreach ($file in $plan.Tests) {
        if ($file.Folder -notin 'COA_DOCS','MSDS_INVENTORY' -or $file.Name -ne [IO.Path]::GetFileName($file.Name)) {
            throw '정리 대상 경로가 잘못되었습니다.'
        }
        $key = Join-Path $file.Folder $file.Name
        $seen[$key] = $file.Hash
        $from = Join-Path $root $key
        $to = Join-Path $plan.Archive $key
        if (Test-Path -LiteralPath $from -PathType Leaf) {
            if ((Test-Path -LiteralPath $to) -or (Get-HashValue $from) -ne $file.Hash) {
                throw "정리 대상이 확인 후 바뀌었습니다: $from"
            }
        } elseif (!(Test-Path -LiteralPath $to -PathType Leaf) -or (Get-HashValue $to) -ne $file.Hash) {
            throw "정리 대상 파일을 확인할 수 없습니다: $from"
        }
    }
    foreach ($file in (Get-TestFiles)) {
        $key = Join-Path $file.Folder $file.Name
        if (!$seen.ContainsKey($key)) { throw "07-01 이후 테스트 산출물이 추가됐습니다: $key" }
    }
    $null = New-Item -ItemType Directory -Path $inventory -Force
    foreach ($file in $plan.Baselines) {
        $dest = Join-Path $inventory $file.Name
        if (!(Test-Path -LiteralPath $dest -PathType Leaf)) {
            Copy-Item -LiteralPath $file.Source -Destination $dest
        }
    }
    foreach ($file in $plan.Tests) {
        $from = Join-Path (Join-Path $root $file.Folder) $file.Name
        if (Test-Path -LiteralPath $from -PathType Leaf) {
            $targetFolder = Join-Path $plan.Archive $file.Folder
            $null = New-Item -ItemType Directory -Path $targetFolder -Force
            Move-Item -LiteralPath $from -Destination (Join-Path $targetFolder $file.Name)
        }
    }
    Write-Output "OUTPUT 정리 완료: $root"
    if (@($plan.Tests).Count -gt 0) { Write-Output "테스트 산출물 보관: $($plan.Archive)" }
    return
}

$results = @(
    foreach ($file in $plan.Baselines) {
        $dest = Join-Path $inventory $file.Name
        $ok = (Test-Path -LiteralPath $dest -PathType Leaf) -and (Get-HashValue $dest) -eq $file.Hash
        [pscustomobject]@{ 구분 = '확정대장'; 파일 = $dest; 일치 = $ok }
    }
    foreach ($file in $plan.Tests) {
        $key = Join-Path $file.Folder $file.Name
        $dest = Join-Path $plan.Archive $key
        $ok = !(Test-Path -LiteralPath (Join-Path $root $key)) -and
            (Test-Path -LiteralPath $dest -PathType Leaf) -and (Get-HashValue $dest) -eq $file.Hash
        [pscustomobject]@{ 구분 = '테스트 산출물'; 파일 = $dest; 일치 = $ok }
    }
)
$results | Export-Csv -LiteralPath $resultPath -NoTypeInformation -Encoding UTF8
Write-Output $resultPath
if ($results | Where-Object { !$_.일치 }) { throw 'OUTPUT 보관 확인 결과에 차이가 있습니다.' }
