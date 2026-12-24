param(
    [ValidateSet("menu","build-launcher","update-launcher","update-game","update-api","update-relay")]
    [string]$Action = "menu",
    [string]$Version = "",
    [switch]$Mandatory,
    [string]$MinVersion = "",
    [string]$NotesFile = "",
    [switch]$NoBump,
    [switch]$NoPackZip,
    [switch]$FullZip,
    [string]$BaseDir = "",
    [switch]$NoOpen
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

# --- Central Paths (edit once if folders ever move) ---
$LauncherRoot = $PSScriptRoot
$LauncherCsproj = Join-Path $LauncherRoot "StrongholdLauncher\StrongholdLauncher.csproj"
$PublisherCsproj = Join-Path $LauncherRoot "StrongholdLauncher.Publisher\StrongholdLauncher.Publisher.csproj"
$PublisherExe = Join-Path $LauncherRoot "StrongholdLauncher.Publisher\bin\Release\net8.0\StrongholdLauncher.Publisher.exe"
$DistDir = Join-Path $LauncherRoot "dist"
$IssPath = Join-Path $LauncherRoot "installer.iss"
$ConfigPath = Join-Path $LauncherRoot "release.config.json"

$ReleaseConfig = $null
if (Test-Path -LiteralPath $ConfigPath) {
    $ReleaseConfig = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Get-ConfigValue([string]$name, [string]$defaultValue = "") {
    if ($ReleaseConfig -and -not [string]::IsNullOrWhiteSpace($ReleaseConfig.$name)) {
        return $ReleaseConfig.$name.Trim()
    }
    return $defaultValue
}

function Require-ConfigValue([string]$name) {
    $val = Get-ConfigValue $name
    if ([string]::IsNullOrWhiteSpace($val)) {
        throw "Missing '$name' in release.config.json. Copy release.config.example.json to release.config.json and configure your local paths."
    }
    return $val
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-CurrentCsprojVersion {
    $xml = [xml](Get-Content $LauncherCsproj -Raw -Encoding UTF8)
    $v = $xml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    if (-not $v) { return "1.0.0" }
    return $v.Trim()
}

function Set-CsprojVersion([string]$newVer) {
    $content = Get-Content $LauncherCsproj -Raw -Encoding UTF8
    $updated = [regex]::Replace($content, '<Version>[^<]+</Version>', "<Version>$newVer</Version>", 1)
    [System.IO.File]::WriteAllText($LauncherCsproj, $updated, [System.Text.UTF8Encoding]::new($false))
    Write-Host "[OK] Updated StrongholdLauncher.csproj <Version> -> $newVer" -ForegroundColor Green
}

function Ensure-PublisherBuilt {
    if (-not (Test-Path $PublisherExe)) {
        Write-Host "[..] Building StrongholdLauncher.Publisher (Release)..." -ForegroundColor Cyan
        dotnet build $PublisherCsproj -c Release --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Publisher build failed." }
    }
}

function Find-InnoSetup {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    )
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    return ($candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1)
}

function Reveal-InExplorer([string]$path) {
    if ($NoOpen -or [string]::IsNullOrWhiteSpace($path)) { return }
    if (-not (Test-Path -LiteralPath $path)) { return }
    $resolved = (Resolve-Path -LiteralPath $path).Path
    $item = Get-Item -LiteralPath $resolved
    if ($item.PSIsContainer) {
        Start-Process -FilePath "explorer.exe" -ArgumentList "`"$resolved`"" | Out-Null
    } else {
        Start-Process -FilePath "explorer.exe" -ArgumentList "/select,`"$resolved`"" | Out-Null
    }
    Write-Host "[OK] Opened in Explorer: $resolved" -ForegroundColor DarkGray
}

function Read-ReleaseNotesInteractive([string]$defaultNote) {
    Write-Host ""
    Write-Host "Enter Release Notes (one line per bullet; press ENTER on an empty line to finish):" -ForegroundColor Yellow
    $lines = @()
    while ($true) {
        $line = Read-Host "  -"
        if ([string]::IsNullOrWhiteSpace($line)) { break }
        $lines += $line.Trim()
    }
    if ($lines.Count -eq 0) { $lines = @($defaultNote) }
    $tmp = Join-Path $DistDir "_notes_tmp.txt"
    New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
    [System.IO.File]::WriteAllLines($tmp, $lines, [System.Text.UTF8Encoding]::new($false))
    return $tmp
}

function Invoke-BuildSelfContainedLauncher([string]$ver, [string]$outFolder) {
    if (Test-Path $outFolder) { Remove-Item $outFolder -Recurse -Force }
    New-Item -ItemType Directory -Path $outFolder -Force | Out-Null
    Write-Host "[..] Publishing self-contained win-x64 launcher v$ver (SatelliteResourceLanguages=en, no PDB)..." -ForegroundColor Cyan
    dotnet publish $LauncherCsproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:SatelliteResourceLanguages=en `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -p:Version=$ver `
        -p:AssemblyVersion="$ver.0" `
        -p:FileVersion="$ver.0" `
        -o $outFolder `
        --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Launcher publish failed." }

    # Remove unused loose files? Keep everything needed for .NET 8 WPF self-contained execution.
    $files = Get-ChildItem $outFolder -Recurse -File
    $mb = [Math]::Round((($files | Measure-Object Length -Sum).Sum) / 1MB, 1)
    Write-Host "[OK] Published $($files.Count) files ($mb MB raw) -> $outFolder" -ForegroundColor Green
}

function Build-LauncherPackage {
    param([string]$ver, [bool]$interactive)
    if ([string]::IsNullOrWhiteSpace($ver)) {
        $cur = Get-CurrentCsprojVersion
        if ($interactive) {
            $inp = Read-Host "Launcher package version [$cur]"
            $ver = if ([string]::IsNullOrWhiteSpace($inp)) { $cur } else { $inp.Trim() }
        } else { $ver = $cur }
    }
    if ($ver -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version '$ver' (expected X.Y.Z)." }

    New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
    $pkgFolder = Join-Path $DistDir "StrongholdLegendsLauncher_v${ver}_win-x64"
    Invoke-BuildSelfContainedLauncher $ver $pkgFolder

    $zipPath = Join-Path $DistDir "StrongholdLegendsLauncher_v${ver}_win-x64.zip"
    $revealPath = $pkgFolder
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    if (-not $NoPackZip) {
        Write-Host "[..] Creating release ZIP..." -ForegroundColor Cyan
        [System.IO.Compression.ZipFile]::CreateFromDirectory($pkgFolder, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
        $zipMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 1)
        Write-Host "[OK] ZIP ready ($zipMb MB): $zipPath" -ForegroundColor Green
        $revealPath = $zipPath
    }

    $iscc = Find-InnoSetup
    if ($iscc -and (Test-Path $IssPath)) {
        Write-Host "[..] Inno Setup detected — compiling Setup.exe..." -ForegroundColor Cyan
        & $iscc "/DAppVersion=$ver" "/DSourceDir=$pkgFolder" "/DOutputDir=$DistDir" $IssPath | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed (exit code $LASTEXITCODE)." }
        $setupExe = Join-Path $DistDir "StrongholdLegendsLauncher_Setup_v${ver}.exe"
        if (-not (Test-Path $setupExe)) { throw "Expected installer EXE not found: $setupExe" }
        $sm = [Math]::Round((Get-Item $setupExe).Length / 1MB, 1)
        Write-Host "[OK] Installer EXE ready ($sm MB): $setupExe" -ForegroundColor Green
        $revealPath = $setupExe
    } else {
        Write-Host "[INFO] Inno Setup 6 not installed — ZIP created. (Install Inno Setup 6 anytime to auto-build Setup.exe!)" -ForegroundColor DarkGray
    }

    Reveal-InExplorer $revealPath
}

function Publish-LauncherUpdate {
    param([string]$ver, [bool]$isMand, [string]$minVer, [string]$notesPath, [bool]$interactive)
    $ApiRootDir = Require-ConfigValue "apiRootDir"
    $ServerDisplayUrl = Get-ConfigValue "serverDisplayUrl" "your updater server"
    Ensure-PublisherBuilt
    $cur = Get-CurrentCsprojVersion

    if ($interactive) {
        $inp = Read-Host "New Launcher version (current: $cur, e.g. 1.0.1)"
        if ([string]::IsNullOrWhiteSpace($inp)) { throw "Version is required." }
        $ver = $inp.Trim()
        $mInp = Read-Host "Mandatory update? [y/N]"
        $isMand = $mInp -match '^(y|yes)$'
        $mvInp = Read-Host "Minimum supported version (optional, press ENTER to skip)"
        $minVer = $mvInp.Trim()
        $notesPath = Read-ReleaseNotesInteractive "به‌روزرسانی لانچر به نسخه $ver"
        $bumpInp = Read-Host "Also update <Version> in StrongholdLauncher.csproj to $ver? [Y/n]"
        $doBump = -not ($bumpInp -match '^(n|no)$')
    } else {
        $doBump = -not $NoBump
    }
    if ($ver -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version '$ver' (expected X.Y.Z)." }
    if ($doBump) { Set-CsprojVersion $ver }

    $stageDir = Join-Path $DistDir "_launcher_upd_stage_v$ver"
    Invoke-BuildSelfContainedLauncher $ver $stageDir

    $cliArgs = @("pack-launcher", "--source", $stageDir, "--out", $ApiRootDir, "--version", $ver)
    if ($notesPath -and (Test-Path $notesPath)) { $cliArgs += @("--notes", $notesPath) }
    if ($isMand) { $cliArgs += "--mandatory" }
    if (-not [string]::IsNullOrWhiteSpace($minVer)) { $cliArgs += @("--min-version", $minVer) }

    $prevHostedDir = if (-not [string]::IsNullOrWhiteSpace($BaseDir) -and (Test-Path -LiteralPath $BaseDir)) {
        $BaseDir
    } else {
        Join-Path $ApiRootDir "HostedUpdates\strongholdlauncher\Launcher Core"
    }
    $prevHashes = @{}
    if (Test-Path -LiteralPath $prevHostedDir) {
        Write-Host "[..] Snapshotting previous launcher hashes from $prevHostedDir..." -ForegroundColor DarkCyan
        foreach ($pf in (Get-ChildItem -LiteralPath $prevHostedDir -Recurse -File)) {
            $rel = $pf.FullName.Substring($prevHostedDir.Length).TrimStart('\', '/') -replace '\\', '/'
            $prevHashes[$rel] = (Get-FileHash -LiteralPath $pf.FullName -Algorithm SHA256).Hash
        }
        Write-Host "[OK] Baseline contains $($prevHashes.Count) file(s) for delta packaging." -ForegroundColor DarkGray
    }

    Write-Host "[..] Packing launcher update into AppUpdaterApi..." -ForegroundColor Cyan
    & $PublisherExe @cliArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "pack-launcher failed." }

    $newHostedDir = Join-Path $ApiRootDir "HostedUpdates\strongholdlauncher\Launcher Core"
    $uploadZip = Join-Path $DistDir "server_upload_launcher_delta_v${ver}.zip"
    if (-not $NoPackZip) {
        if ($prevHashes.Count -gt 0 -and -not $FullZip) {
            if (Test-Path $uploadZip) { Remove-Item $uploadZip -Force }
            Write-Host "[..] Creating TINY delta server upload ZIP (changed files only)..." -ForegroundColor Cyan
            $tmpPack = Join-Path $DistDir "_tmp_srv_launcher_delta"
            if (Test-Path $tmpPack) { Remove-Item $tmpPack -Recurse -Force }
            New-Item -ItemType Directory -Path "$tmpPack\HostedUpdates\strongholdlauncher\Launcher Core" -Force | Out-Null
            New-Item -ItemType Directory -Path "$tmpPack\updates\strongholdlauncher\Launcher Core" -Force | Out-Null

            $changedFiles = 0
            $deletedFiles = @()
            $newRelSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($nf in (Get-ChildItem -LiteralPath $newHostedDir -Recurse -File)) {
                $rel = $nf.FullName.Substring($newHostedDir.Length).TrimStart('\', '/') -replace '\\', '/'
                [void]$newRelSet.Add($rel)
                $hash = (Get-FileHash -LiteralPath $nf.FullName -Algorithm SHA256).Hash
                if (-not $prevHashes.ContainsKey($rel) -or $prevHashes[$rel] -ne $hash) {
                    $dst = Join-Path "$tmpPack\HostedUpdates\strongholdlauncher\Launcher Core" ($rel -replace '/', '\')
                    $dstDir = Split-Path -Parent $dst
                    if (-not (Test-Path -LiteralPath $dstDir)) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }
                    Copy-Item -LiteralPath $nf.FullName -Destination $dst -Force
                    $changedFiles++
                    Write-Host "  [~] $rel ($([Math]::Round($nf.Length / 1KB, 1)) KB)" -ForegroundColor Yellow
                }
            }
            foreach ($oldKey in $prevHashes.Keys) {
                if (-not $newRelSet.Contains($oldKey)) { $deletedFiles += $oldKey }
            }
            if ($deletedFiles.Count -gt 0) {
                Write-Host "[WARN] $($deletedFiles.Count) file(s) removed since baseline; remove manually on server if needed:" -ForegroundColor Yellow
                foreach ($dk in $deletedFiles) { Write-Host "  [-] $dk" -ForegroundColor DarkYellow }
            }

            # Copy only the new version JSON + project-config.json
            $vJson = Join-Path $ApiRootDir "updates\strongholdlauncher\Launcher Core\v${ver}.json"
            if (Test-Path -LiteralPath $vJson) {
                Copy-Item -LiteralPath $vJson -Destination "$tmpPack\updates\strongholdlauncher\Launcher Core\v${ver}.json" -Force
            }
            $pCfg = Join-Path $ApiRootDir "updates\strongholdlauncher\project-config.json"
            if (Test-Path -LiteralPath $pCfg) {
                Copy-Item -LiteralPath $pCfg -Destination "$tmpPack\updates\strongholdlauncher\project-config.json" -Force
            }

            [System.IO.Compression.ZipFile]::CreateFromDirectory($tmpPack, $uploadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
            Remove-Item $tmpPack -Recurse -Force
            $ukb = [Math]::Round((Get-Item $uploadZip).Length / 1KB, 1)
            $umb = [Math]::Round((Get-Item $uploadZip).Length / 1MB, 2)
            Write-Host "[OK] Delta server upload ZIP ready ($changedFiles changed file(s), $ukb KB / $umb MB): $uploadZip" -ForegroundColor Green
        } else {
            $uploadZip = Join-Path $DistDir "server_upload_launcher_v${ver}.zip"
            if (Test-Path $uploadZip) { Remove-Item $uploadZip -Force }
            Write-Host "[..] Creating FULL 1-file server upload ZIP..." -ForegroundColor Cyan
            $tmpPack = Join-Path $DistDir "_tmp_srv_launcher"
            if (Test-Path $tmpPack) { Remove-Item $tmpPack -Recurse -Force }
            New-Item -ItemType Directory -Path "$tmpPack\HostedUpdates\strongholdlauncher" -Force | Out-Null
            New-Item -ItemType Directory -Path "$tmpPack\updates\strongholdlauncher" -Force | Out-Null
            Copy-Item "$ApiRootDir\HostedUpdates\strongholdlauncher\*" "$tmpPack\HostedUpdates\strongholdlauncher" -Recurse -Force
            Copy-Item "$ApiRootDir\updates\strongholdlauncher\*" "$tmpPack\updates\strongholdlauncher" -Recurse -Force
            [System.IO.Compression.ZipFile]::CreateFromDirectory($tmpPack, $uploadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
            Remove-Item $tmpPack -Recurse -Force
            $umb = [Math]::Round((Get-Item $uploadZip).Length / 1MB, 1)
            Write-Host "[OK] FULL server upload ZIP ready ($umb MB): $uploadZip" -ForegroundColor Green
        }
    }

    Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    if ($interactive -and $notesPath -and (Test-Path $notesPath)) { Remove-Item $notesPath -Force -ErrorAction SilentlyContinue }

    Write-Host ""
    Write-Host "=== NEXT STEP ===" -ForegroundColor Yellow
    Write-Host "Extract $uploadZip into the AppUpdaterApi root folder on $ServerDisplayUrl !" -ForegroundColor White
    Write-Host "Remember: end-users only download ~500 KB (changed DLLs only)!" -ForegroundColor DarkCyan
    $revealPath = if (-not $NoPackZip -and (Test-Path $uploadZip)) { $uploadZip } else { Join-Path $ApiRootDir "HostedUpdates\strongholdlauncher" }
    Reveal-InExplorer $revealPath
}

function Publish-GameUpdate {
    param([string]$ver, [bool]$isMand, [string]$minVer, [string]$notesPath, [bool]$interactive)
    $GameSourceDir = Require-ConfigValue "gameSourceDir"
    $ApiRootDir = Require-ConfigValue "apiRootDir"
    $GameRepoSubPath = Get-ConfigValue "gameRepoSubPath" "GameRepo\strongholdlegends"
    $GameRepoDir = Join-Path $ApiRootDir $GameRepoSubPath
    $PrivateKeyPath = Require-ConfigValue "privateKeyPath"
    $CacheBuilderPath = Get-ConfigValue "cacheBuilderPath"
    $ServerDisplayUrl = Get-ConfigValue "serverDisplayUrl" "your updater server"
    Ensure-PublisherBuilt
    if (-not (Test-Path $GameSourceDir)) { throw "Game source not found: $GameSourceDir" }
    if (-not (Test-Path $PrivateKeyPath)) { throw "Private signing key not found: $PrivateKeyPath" }

    $prevManifest = Join-Path $GameRepoDir "manifests\latest.json"
    $prevVer = if (Test-Path $prevManifest) { ((Get-Content $prevManifest -Raw | ConvertFrom-Json).version) } else { "none" }
    $prevSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    if (Test-Path $prevManifest) {
        $pm = Get-Content $prevManifest -Raw | ConvertFrom-Json
        foreach ($f in $pm.files) { [void]$prevSet.Add($f.objectPath) }
    }

    if ($interactive) {
        $inp = Read-Host "Game version to publish (current latest: $prevVer, e.g. 1.0.1)"
        if ([string]::IsNullOrWhiteSpace($inp)) { throw "Version is required." }
        $ver = $inp.Trim()
        $mInp = Read-Host "Mandatory update? [y/N]"
        $isMand = $mInp -match '^(y|yes)$'
        $mvInp = Read-Host "Minimum supported version (optional, press ENTER to skip)"
        $minVer = $mvInp.Trim()
        $notesPath = Read-ReleaseNotesInteractive "به‌روزرسانی بازی به نسخه $ver"
    }
    if ($ver -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version '$ver' (expected X.Y.Z)." }

    $cliArgs = @(
        "publish",
        "--source", $GameSourceDir,
        "--out", $GameRepoDir,
        "--version", $ver,
        "--key", $PrivateKeyPath,
        "--level", "6"
    )
    if ($CacheBuilderPath -and (Test-Path $CacheBuilderPath)) { $cliArgs += @("--cache-builder", $CacheBuilderPath) }
    if ($notesPath -and (Test-Path $notesPath)) { $cliArgs += @("--notes", $notesPath) }
    if ($isMand) { $cliArgs += "--mandatory" }
    if (-not [string]::IsNullOrWhiteSpace($minVer)) { $cliArgs += @("--min-version", $minVer) }

    Write-Host "[..] Publishing signed game release v$ver..." -ForegroundColor Cyan
    & $PublisherExe @cliArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Game publish failed." }

    # Pack ONLY manifests + NEW objects (not already in previous manifest!) into a Store-mode single ZIP
    $newManifest = Get-Content (Join-Path $GameRepoDir "manifests\latest.json") -Raw | ConvertFrom-Json
    $newObjPaths = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($f in $newManifest.files) {
        if (-not $prevSet.Contains($f.objectPath)) { [void]$newObjPaths.Add($f.objectPath) }
    }

    if (-not $NoPackZip) {
        New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
        $uploadZip = Join-Path $DistDir "server_upload_game_v${ver}.zip"
        if (Test-Path $uploadZip) { Remove-Item $uploadZip -Force }
        Write-Host "[..] Packing manifests + $($newObjPaths.Count) new object(s) into Store-mode ZIP..." -ForegroundColor Cyan
        $za = [System.IO.Compression.ZipFile]::Open($uploadZip, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($mfName in @("latest.json","latest.sig","v${ver}.json","v${ver}.sig")) {
                $full = Join-Path "$GameRepoDir\manifests" $mfName
                if (Test-Path $full) {
                    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($za, $full, "manifests/$mfName", [System.IO.Compression.CompressionLevel]::NoCompression) | Out-Null
                }
            }
            foreach ($rel in $newObjPaths) {
                $full = Join-Path "$GameRepoDir\objects" ($rel -replace '/', '\')
                if (Test-Path $full) {
                    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($za, $full, "objects/$rel", [System.IO.Compression.CompressionLevel]::NoCompression) | Out-Null
                }
            }
        }
        finally { $za.Dispose() }
        $umb = [Math]::Round((Get-Item $uploadZip).Length / 1MB, 2)
        Write-Host "[OK] Server upload ZIP ready ($umb MB): $uploadZip" -ForegroundColor Green
    }

    if ($interactive -and $notesPath -and (Test-Path $notesPath)) { Remove-Item $notesPath -Force -ErrorAction SilentlyContinue }
    Write-Host ""
    Write-Host "=== NEXT STEP ===" -ForegroundColor Yellow
    Write-Host "Extract server_upload_game_v${ver}.zip into $GameRepoSubPath\ on $ServerDisplayUrl !" -ForegroundColor White
    Write-Host "NEVER upload release.private.key!" -ForegroundColor Red
    $revealPath = if (-not $NoPackZip -and $uploadZip -and (Test-Path $uploadZip)) { $uploadZip } else { Join-Path $GameRepoDir "manifests" }
    Reveal-InExplorer $revealPath
}

function Publish-ApiUpdate {
    param([string]$ver, [bool]$interactive)
    $ApiRootDir = Require-ConfigValue "apiRootDir"
    $ApiCsproj = Join-Path $ApiRootDir "AppUpdaterApi.csproj"
    if (-not (Test-Path -LiteralPath $ApiCsproj)) { throw "AppUpdaterApi.csproj not found: $ApiCsproj" }
    $ServerDisplayUrl = Get-ConfigValue "serverDisplayUrl" "your updater server"

    if ([string]::IsNullOrWhiteSpace($ver)) {
        $ver = Get-Date -Format "yyyyMMdd-HHmm"
    }

    New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
    $stageDir = Join-Path $DistDir "_api_publish_stage"
    if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

    Write-Host "[..] Publishing AppUpdaterApi (Release, no PDB, safe server overlay)..." -ForegroundColor Cyan
    dotnet publish $ApiCsproj `
        -c Release `
        -p:PublishProfile=FolderProfile `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $stageDir `
        --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "AppUpdaterApi publish failed." }

    # Strictly strip live server data/config folders & files so extracting NEVER overwrites production state!
    $excludeDirs = @("App_Data", "GameRepo", "HostedUpdates", "updates", "game-packs", "logs", "obj", "bin", "Properties", "Data", "Endpoints", "Services")
    foreach ($d in $excludeDirs) {
        $p = Join-Path $stageDir $d
        if (Test-Path -LiteralPath $p) {
            Remove-Item -LiteralPath $p -Recurse -Force
            Write-Host "  [skip dir]  $d" -ForegroundColor DarkGray
        }
    }
    $excludeFiles = @("appsettings.json", "appsettings.Development.json", "appsettings.Production.json", "dotnet-tools.json", "AppUpdaterApi.csproj", "AppUpdaterApi.csproj.user")
    foreach ($f in $excludeFiles) {
        $p = Join-Path $stageDir $f
        if (Test-Path -LiteralPath $p) {
            Remove-Item -LiteralPath $p -Force
            Write-Host "  [skip file] $f" -ForegroundColor DarkGray
        }
    }
    # Strip any stray PDB files
    Get-ChildItem -LiteralPath $stageDir -Recurse -Filter "*.pdb" -File | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }

    # Ensure wwwroot/admin/index.html is present
    $adminHtml = Join-Path $stageDir "wwwroot\admin\index.html"
    if (-not (Test-Path -LiteralPath $adminHtml)) {
        $srcWww = Join-Path $ApiRootDir "wwwroot"
        if (Test-Path -LiteralPath $srcWww) {
            Copy-Item -Path $srcWww -Destination $stageDir -Recurse -Force
        }
    }

    $uploadZip = Join-Path $DistDir "server_upload_api_v${ver}.zip"
    if (Test-Path -LiteralPath $uploadZip) { Remove-Item -LiteralPath $uploadZip -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $uploadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    Remove-Item -LiteralPath $stageDir -Recurse -Force

    $mb = [Math]::Round((Get-Item -LiteralPath $uploadZip).Length / 1MB, 2)
    Write-Host "[OK] Safe AppUpdaterApi ZIP ready ($mb MB): $uploadZip" -ForegroundColor Green
    Write-Host ""
    Write-Host "=== NEXT STEP ===" -ForegroundColor Yellow
    Write-Host "Stop app pool / recycle site, extract $uploadZip into AppUpdaterApi root on $ServerDisplayUrl, then restart!" -ForegroundColor White
    Write-Host "Safe: App_Data, GameRepo, HostedUpdates, updates, game-packs, logs & appsettings*.json are NOT included." -ForegroundColor DarkCyan
    Reveal-InExplorer $uploadZip
}

function Publish-RelayPackage {
    param([string]$ver)
    $relayDir = Get-ConfigValue "relayServerDir" "G:\Stronghold legends test\Stronghold Legends Steam Edition\_remaster\relay_server"
    if (-not (Test-Path -LiteralPath $relayDir)) { throw "Relay server directory not found: $relayDir" }
    $buildPy = Join-Path $relayDir "build_relay.py"
    if (Test-Path -LiteralPath $buildPy) {
        Write-Host "[..] Building static x64 LegendsRelay.exe..." -ForegroundColor Cyan
        python $buildPy | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "LegendsRelay build failed." }
    }
    if ([string]::IsNullOrWhiteSpace($ver)) { $ver = Get-Date -Format "yyyyMMdd-HHmm" }
    New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
    $tmp = Join-Path $DistDir "_relay_stage"
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
    New-Item -ItemType Directory -Path $tmp -Force | Out-Null
    foreach ($fn in @("LegendsRelay.exe", "Start_Relay.bat", "Open_Firewall_Ports.bat", "README.md")) {
        $src = Join-Path $relayDir $fn
        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $tmp $fn) -Force }
    }
    $zipPath = Join-Path $DistDir "server_upload_relay_v${ver}.zip"
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory($tmp, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    Remove-Item -LiteralPath $tmp -Recurse -Force
    $kb = [Math]::Round((Get-Item -LiteralPath $zipPath).Length / 1KB, 1)
    Write-Host "[OK] Relay Server ZIP ready ($kb KB): $zipPath" -ForegroundColor Green
    Reveal-InExplorer $zipPath
}

# --- Entrypoint ---
if ($Action -eq "menu") {
    Clear-Host
    $curVer = Get-CurrentCsprojVersion
    Write-Host "==============================================================" -ForegroundColor Blue
    Write-Host "  Stronghold Legends — Automated Release Manager (v$curVer)" -ForegroundColor Cyan
    Write-Host "==============================================================" -ForegroundColor Blue
    Write-Host ""
    Write-Host "  [1] Build Initial Launcher Package (Self-Contained win-x64 ZIP / Setup.exe)"
    Write-Host "  [2] Publish Launcher Update (Optional or Mandatory -> 1-file server ZIP)"
    Write-Host "  [3] Publish Game Release / Delta Update (Signed Ed25519 -> 1-file server ZIP)"
    Write-Host "  [4] Publish AppUpdaterApi Server Update (Safe ZIP — skips App_Data/GameRepo/configs)"
    Write-Host "  [5] Package Relay Server (LegendsRelay.exe + witness recorder ZIP)"
    Write-Host "  [6] Open Output Folder (dist)"
    Write-Host "  [0] Exit"
    Write-Host ""
    $choice = Read-Host "Choose an option"
    switch ($choice.Trim()) {
        "1" { Build-LauncherPackage -ver "" -interactive $true }
        "2" { Publish-LauncherUpdate -ver "" -isMand $false -minVer "" -notesPath "" -interactive $true }
        "3" { Publish-GameUpdate -ver "" -isMand $false -minVer "" -notesPath "" -interactive $true }
        "4" { Publish-ApiUpdate -ver "" -interactive $true }
        "5" { Publish-RelayPackage -ver "" }
        "6" { New-Item -ItemType Directory -Path $DistDir -Force | Out-Null; Start-Process explorer.exe $DistDir }
        default { Write-Host "Exited." }
    }
}
elseif ($Action -eq "build-launcher") {
    Build-LauncherPackage -ver $Version -interactive $false
}
elseif ($Action -eq "update-launcher") {
    Publish-LauncherUpdate -ver $Version -isMand $Mandatory.IsPresent -minVer $MinVersion -notesPath $NotesFile -interactive $false
}
elseif ($Action -eq "update-game") {
    Publish-GameUpdate -ver $Version -isMand $Mandatory.IsPresent -minVer $MinVersion -notesPath $NotesFile -interactive $false
}
elseif ($Action -eq "update-api") {
    Publish-ApiUpdate -ver $Version -interactive $false
}
elseif ($Action -eq "update-relay") {
    Publish-RelayPackage -ver $Version
}
