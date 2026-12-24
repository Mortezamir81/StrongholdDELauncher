param(
    [string]$ApiRoot = "",
    [string]$GameId = "strongholdlegends",
    [int]$MaxObjectKB = 1024,
    [int]$PackSizeMB = 48,
    [string]$OutDir = "",
    [switch]$ScanObjectsDir
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

function Resolve-ApiRoot {
    param([string]$Hint, [string]$Id)
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($Hint)) {
        $candidates += (Resolve-Path -LiteralPath $Hint).Path
    } else {
        if ($PSScriptRoot) { $candidates += $PSScriptRoot }
        $candidates += (Get-Location).Path
        # Also allow placing this script directly inside GameRepo\<gameId>\
        foreach ($base in @($PSScriptRoot, (Get-Location).Path)) {
            if ($base -and (Test-Path -LiteralPath (Join-Path $base "objects"))) {
                $up2 = [System.IO.Path]::GetFullPath((Join-Path $base "..\.."))
                $candidates += $up2
            }
        }
    }
    foreach ($c in ($candidates | Select-Object -Unique)) {
        $repoCheck = Join-Path $c "GameRepo\$Id\objects"
        if (Test-Path -LiteralPath $repoCheck) { return $c }
    }
    throw "Could not locate AppUpdaterApi root containing 'GameRepo\$Id\objects'. Run with -ApiRoot <path-to-AppUpdaterApi>."
}

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$resolvedApiRoot = Resolve-ApiRoot -Hint $ApiRoot -Id $GameId
$safeGameId = $GameId.ToLowerInvariant()
$gameRepoDir = Join-Path $resolvedApiRoot "GameRepo\$safeGameId"
$objectsDir = Join-Path $gameRepoDir "objects"
$manifestPath = Join-Path $gameRepoDir "manifests\latest.json"

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $resolvedApiRoot "wwwroot\game-packs\$safeGameId"
}
$OutDir = [System.IO.Path]::GetFullPath($OutDir)
[System.IO.Directory]::CreateDirectory($OutDir) | Out-Null

$maxObjectBytes = [long]$MaxObjectKB * 1024L
$targetPackBytes = [long]$PackSizeMB * 1024L * 1024L
if ($maxObjectBytes -le 0) { throw "-MaxObjectKB must be positive." }
if ($targetPackBytes -lt $maxObjectBytes) { $targetPackBytes = $maxObjectBytes * 2 }

Write-Host "==============================================================" -ForegroundColor Cyan
Write-Host "  Stronghold Legends — Static Small-File Pack Builder" -ForegroundColor Cyan
Write-Host "==============================================================" -ForegroundColor Cyan
Write-Host "  API Root     : $resolvedApiRoot"
Write-Host "  Game Repo    : $gameRepoDir"
Write-Host "  Output Dir   : $OutDir"
Write-Host "  Max Object   : $MaxObjectKB KB ($maxObjectBytes bytes)"
Write-Host "  Target Pack  : $PackSizeMB MB ($targetPackBytes bytes)"
Write-Host ""

$manifestVersion = ""
$seenShas = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$smallItems = New-Object 'System.Collections.Generic.List[object]'
$largeCount = 0
$missingOnDisk = 0
$sizeMismatch = 0

if (-not $ScanObjectsDir -and (Test-Path -LiteralPath $manifestPath)) {
    Write-Host "[1/3] Reading manifest: $manifestPath" -ForegroundColor Yellow
    $rawJson = [System.IO.File]::ReadAllText($manifestPath, [System.Text.Encoding]::UTF8)
    $manifest = $rawJson | ConvertFrom-Json
    $manifestVersion = [string]$manifest.version

    foreach ($mf in $manifest.files) {
        $sha = ([string]$mf.sha256).ToLowerInvariant()
        if ($sha.Length -ne 64 -or -not $seenShas.Add($sha)) { continue }

        $objRel = if (-not [string]::IsNullOrWhiteSpace($mf.objectPath)) { [string]$mf.objectPath } else { "$($sha.Substring(0,2))/$sha.zst" }
        $objFull = Join-Path $objectsDir ($objRel -replace '/', '\')
        if (-not [System.IO.File]::Exists($objFull)) {
            $missingOnDisk++
            continue
        }

        $fi = New-Object System.IO.FileInfo($objFull)
        if ($mf.compressedSize -gt 0 -and $fi.Length -ne [long]$mf.compressedSize) {
            $sizeMismatch++
        }

        if ($fi.Length -le $maxObjectBytes) {
            $smallItems.Add([PSCustomObject]@{
                Sha = $sha
                FullPath = $objFull
                Length = [long]$fi.Length
            })
        } else {
            $largeCount++
        }
    }
    Write-Host "      Manifest v$manifestVersion | Unique objects: $($seenShas.Count) | Small (to pack): $($smallItems.Count) | Large (loose): $largeCount" -ForegroundColor Green
    if ($missingOnDisk -gt 0) { Write-Host "      [WARN] Missing on disk: $missingOnDisk" -ForegroundColor DarkYellow }
    if ($sizeMismatch -gt 0) { Write-Host "      [WARN] Disk/manifest size mismatch (used actual disk size): $sizeMismatch" -ForegroundColor DarkYellow }
} else {
    Write-Host "[1/3] Scanning objects directory: $objectsDir" -ForegroundColor Yellow
    foreach ($fi in [System.IO.Directory]::EnumerateFiles($objectsDir, "*.zst", [System.IO.SearchOption]::AllDirectories)) {
        $fileInfo = New-Object System.IO.FileInfo($fi)
        $name = $fileInfo.Name
        if ($name.Length -ne 68) { continue } # 64 hex + ".zst"
        $sha = $name.Substring(0, 64).ToLowerInvariant()
        if ($sha -notmatch '^[0-9a-f]{64}$' -or -not $seenShas.Add($sha)) { continue }

        if ($fileInfo.Length -le $maxObjectBytes) {
            $smallItems.Add([PSCustomObject]@{
                Sha = $sha
                FullPath = $fileInfo.FullName
                Length = [long]$fileInfo.Length
            })
        } else {
            $largeCount++
        }
    }
    Write-Host "      Found $($seenShas.Count) objects | Small (to pack): $($smallItems.Count) | Large (loose): $largeCount" -ForegroundColor Green
}

if ($smallItems.Count -eq 0) {
    Write-Host "[INFO] No small objects found to pack. Nothing written." -ForegroundColor Yellow
    exit 0
}

# Deterministic ordering by SHA-256 so repeated runs produce identical pack hashes
$sortedItems = $smallItems | Sort-Object Sha
$totalSmallBytes = [long]0
foreach ($it in $sortedItems) { $totalSmallBytes += $it.Length }
Write-Host ("[2/3] Packing {0} small objects ({1:N2} MB) into ~{2} MB .bin packs..." -f $sortedItems.Count, ($totalSmallBytes / 1MB), $PackSizeMB) -ForegroundColor Yellow

$copyBuf = New-Object byte[] (256 * 1024)
$packsMeta = New-Object 'System.Collections.Generic.List[object]'
$keepPackFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

$packIdx = 0
$curEntries = New-Object 'System.Collections.Generic.List[object]'
$curOffset = [long]0
$tmpPackPath = ""
$packStream = $null

function Finalize-CurrentPack {
    param()
    if ($null -eq $script:packStream) { return }
    $script:packStream.Flush()
    $script:packStream.Dispose()
    $script:packStream = $null

    if ($script:curEntries.Count -eq 0) {
        if ([System.IO.File]::Exists($script:tmpPackPath)) { [System.IO.File]::Delete($script:tmpPackPath) }
        return
    }

    # Compute SHA-256 of pack for immutable content-addressed filename (safe for CDN caching & resume!)
    $shaAlg = [System.Security.Cryptography.SHA256]::Create()
    $fsHash = New-Object System.IO.FileStream($script:tmpPackPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read, 262144)
    try {
        $hashBytes = $shaAlg.ComputeHash($fsHash)
    } finally {
        $fsHash.Dispose()
        $shaAlg.Dispose()
    }
    $hashHex = ([System.BitConverter]::ToString($hashBytes)).Replace("-", "").ToLowerInvariant()
    $hash8 = $hashHex.Substring(0, 8)
    $finalName = ("pack-{0:D3}-{1}.bin" -f $script:packIdx, $hash8)
    $finalPath = Join-Path $OutDir $finalName

    if ([System.IO.File]::Exists($finalPath)) {
        [System.IO.File]::Delete($script:tmpPackPath)
    } else {
        [System.IO.File]::Move($script:tmpPackPath, $finalPath)
    }

    [void]$script:keepPackFiles.Add($finalName)
    $script:packsMeta.Add([PSCustomObject]@{
        File = $finalName
        Size = $script:curOffset
        Entries = $script:curEntries
    })

    Write-Host ("      -> {0}  ({1,5} objs, {2,6:N2} MB)" -f $finalName, $script:curEntries.Count, ($script:curOffset / 1MB)) -ForegroundColor DarkCyan
    $script:packIdx++
    $script:curEntries = New-Object 'System.Collections.Generic.List[object]'
    $script:curOffset = [long]0
}

try {
    foreach ($it in $sortedItems) {
        if ($null -ne $packStream -and ($curOffset + $it.Length) -gt $targetPackBytes -and $curEntries.Count -gt 0) {
            Finalize-CurrentPack
        }
        if ($null -eq $packStream) {
            $tmpPackPath = Join-Path $OutDir ("_tmp_pack_{0:D3}.bin.tmp" -f $packIdx)
            if ([System.IO.File]::Exists($tmpPackPath)) { [System.IO.File]::Delete($tmpPackPath) }
            $packStream = New-Object System.IO.FileStream($tmpPackPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None, 262144)
        }

        $entryOffset = $curOffset
        $entryLen = [long]0
        $src = New-Object System.IO.FileStream($it.FullPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read, 65536)
        try {
            while (($read = $src.Read($copyBuf, 0, $copyBuf.Length)) -gt 0) {
                $packStream.Write($copyBuf, 0, $read)
                $entryLen += $read
            }
        } finally {
            $src.Dispose()
        }

        $curEntries.Add(@($it.Sha, $entryOffset, $entryLen))
        $curOffset += $entryLen
    }
    Finalize-CurrentPack
} finally {
    if ($null -ne $packStream) {
        $packStream.Dispose()
        $packStream = $null
    }
    if ($tmpPackPath -and [System.IO.File]::Exists($tmpPackPath)) {
        try { [System.IO.File]::Delete($tmpPackPath) } catch { }
    }
}

Write-Host "[3/3] Writing index.json atomically..." -ForegroundColor Yellow
$sb = New-Object System.Text.StringBuilder (1024 * 1024)
[void]$sb.Append('{"format":1,"gameId":"')
[void]$sb.Append($safeGameId)
[void]$sb.Append('","manifestVersion":"')
[void]$sb.Append(($manifestVersion -replace '["\\]', ''))
[void]$sb.Append('","maxObjectBytes":')
[void]$sb.Append($maxObjectBytes)
[void]$sb.Append(',"createdUtc":"')
[void]$sb.Append([System.DateTime]::UtcNow.ToString("O"))
[void]$sb.Append('","packs":[')

for ($pi = 0; $pi -lt $packsMeta.Count; $pi++) {
    if ($pi -gt 0) { [void]$sb.Append(',') }
    $pm = $packsMeta[$pi]
    [void]$sb.Append('{"file":"')
    [void]$sb.Append($pm.File)
    [void]$sb.Append('","size":')
    [void]$sb.Append($pm.Size)
    [void]$sb.Append(',"entries":[')
    $ents = $pm.Entries
    for ($ei = 0; $ei -lt $ents.Count; $ei++) {
        if ($ei -gt 0) { [void]$sb.Append(',') }
        $e = $ents[$ei]
        [void]$sb.Append('["')
        [void]$sb.Append($e[0])
        [void]$sb.Append('",')
        [void]$sb.Append($e[1])
        [void]$sb.Append(',')
        [void]$sb.Append($e[2])
        [void]$sb.Append(']')
    }
    [void]$sb.Append(']}')
}
[void]$sb.Append(']}')

$indexPath = Join-Path $OutDir "index.json"
$indexTmp = Join-Path $OutDir "index.json.tmp"
[System.IO.File]::WriteAllText($indexTmp, $sb.ToString(), [System.Text.UTF8Encoding]::new($false))
if ([System.IO.File]::Exists($indexPath)) {
    [System.IO.File]::Replace($indexTmp, $indexPath, $null)
} else {
    [System.IO.File]::Move($indexTmp, $indexPath)
}

# Remove obsolete pack files only AFTER index.json has been atomically updated
$removedOld = 0
foreach ($existing in [System.IO.Directory]::EnumerateFiles($OutDir, "pack-*.bin")) {
    $name = [System.IO.Path]::GetFileName($existing)
    if (-not $keepPackFiles.Contains($name)) {
        try {
            [System.IO.File]::Delete($existing)
            $removedOld++
        } catch { }
    }
}

$sw.Stop()
$indexKB = [math]::Round((New-Object System.IO.FileInfo($indexPath)).Length / 1KB, 1)
Write-Host ""
Write-Host ("[OK] Done in {0:N1}s!" -f $sw.Elapsed.TotalSeconds) -ForegroundColor Green
Write-Host ("     Packs created  : {0} file(s) ({1:N2} MB total)" -f $packsMeta.Count, ($totalSmallBytes / 1MB))
Write-Host ("     Objects packed : {0} (remaining loose > {1} KB: {2})" -f $sortedItems.Count, $MaxObjectKB, $largeCount)
Write-Host ("     Index file     : {0} ({1} KB)" -f $indexPath, $indexKB)
if ($removedOld -gt 0) {
    Write-Host ("     Old packs pruned: {0}" -f $removedOld) -ForegroundColor DarkGray
}
Write-Host ""
Write-Host "No AppUpdaterApi restart or game file re-upload is needed!" -ForegroundColor Cyan
Write-Host "Served automatically via static files at: /game-packs/$safeGameId/index.json" -ForegroundColor Cyan
