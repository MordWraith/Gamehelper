# Pull upstream Gordin/GameHelper2 into this fork (maintainer workflow).
# Standard: neuestes Release-Tag (vX.Y.Z). Mit -Ref main wird stattdessen der Branch-Stand geholt.
param(
    [string]$TargetRoot = (Split-Path $PSScriptRoot -Parent),
    [string]$Ref = "",
    [ValidateSet("CoreOnly", "Plugins", "AllGordinPlugins")]
    [string]$Mode = "CoreOnly",
    [string[]]$PluginNames = @("AutoHotKeyTrigger", "Radar", "HealthBars", "PreloadAlert", "LootValue", "PickupHelper")  # nur fuer Mode=Plugins relevant
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "gordin-release.ps1")

# Diese Plugins in Gordins Repo NICHT uebernehmen:
#  RunecraftHelper: Yokkens Version (kommt ueber sync-plugin-repos)
#  SamplePluginTemplate: nur Vorlage;  WorldDrawing: wuerde fuer alle automatisch aktiv
# Gordins Standard-Plugins (u.a. PlayerBuffBar) haben Vorrang vor gleichnamigen eigenen Plugins.
$ExcludedGordinPlugins = @("RunecraftHelper", "SamplePluginTemplate", "WorldDrawing")

function Invoke-RobocopyMirror {
    param([string]$Source, [string]$Destination)
    # Nur die Program.cs direkt im Stammordner ausnehmen (unsere GameHelper\Program.cs).
    # Unterprojekte wie PoBCompare\Worker brauchen ihre eigene Program.cs.
    $keepSource = Join-Path $Source "Program.cs"
    $keepDestination = Join-Path $Destination "Program.cs"
    & robocopy $Source $Destination /MIR /XD bin obj .git .vs publish configs /XF $keepSource $keepDestination StashValueByZx0.csproj /NFL /NDL /NJH /NJS /nc /ns /np | Out-Null
    $rc = $LASTEXITCODE
    $global:LASTEXITCODE = 0
    if ($rc -ge 8) { throw "robocopy failed ($rc): $Source -> $Destination" }
}

# Traegt ein Plugin-Projekt in die SLN ein (Ordner "Plugins"), falls es dort noch fehlt.
function Add-SlnProject {
    param([string]$SlnPath, [string]$RelativePath)
    if (-not (Test-Path $SlnPath)) { return }
    $slnContent = [System.IO.File]::ReadAllText($SlnPath)
    if ($slnContent -match [regex]::Escape($RelativePath)) { return }

    $pluginsVF  = "{9FA3D6BD-1EC1-3BA5-80CB-CE02773A58D5}"
    $projType   = "{9A19103F-16F7-4668-BE54-9A1E7A4F7556}"
    $projName   = [System.IO.Path]::GetFileNameWithoutExtension($RelativePath)
    $guid       = [System.Guid]::NewGuid().ToString("B").ToUpper()
    $block      = "Project(`"$projType`") = `"$projName`", `"$RelativePath`", `"$guid`"`r`nEndProject`r`n"
    $cfgBlock   = "`t`t$guid.Debug|Any CPU.ActiveCfg = Debug|Any CPU`r`n`t`t$guid.Debug|Any CPU.Build.0 = Debug|Any CPU`r`n`t`t$guid.Release|Any CPU.ActiveCfg = Release|Any CPU`r`n`t`t$guid.Release|Any CPU.Build.0 = Release|Any CPU`r`n"
    $nested     = "`t`t$guid = $pluginsVF`r`n"
    $insertPos  = $slnContent.IndexOf("`nProject(`"")
    $slnContent = $slnContent.Insert($insertPos + 1, $block)
    $slnContent = $slnContent.Replace("GlobalSection(ProjectConfigurationPlatforms) = postSolution`r`n", "GlobalSection(ProjectConfigurationPlatforms) = postSolution`r`n$cfgBlock")
    $slnContent = $slnContent.Replace("GlobalSection(NestedProjects) = preSolution`r`n", "GlobalSection(NestedProjects) = preSolution`r`n$nested")
    [System.IO.File]::WriteAllText($SlnPath, $slnContent)
    Write-Host "  -> SLN: $projName eingetragen" -ForegroundColor Cyan
}

$upstream = Join-Path $env:TEMP "gordin-gh2-sync"
if (Test-Path $upstream) { Remove-Item $upstream -Recurse -Force }
if ([string]::IsNullOrWhiteSpace($Ref)) {
    $release = Get-GordinLatestRelease
    if (-not $release) { throw "Kein Gordin-Release gefunden (offline?)." }
    $Ref = $release.Tag
    Write-Host "Neuestes Gordin-Release: $Ref" -ForegroundColor Cyan
}
if ($Ref -eq "main") {
    git clone --depth 1 --progress $script:GordinRepoUrl $upstream
} else {
    git clone --depth 1 --branch $Ref --progress $script:GordinRepoUrl $upstream
}
if ($LASTEXITCODE -ne 0) { throw "git clone fehlgeschlagen (Ref $Ref)." }

# Eigene Version vor dem Sync merken
$csprojPath   = Join-Path $TargetRoot "GameHelper\GameHelper.csproj"
$overridePath = Join-Path $TargetRoot ".version-override"
$savedVersion = $null
if (Test-Path $overridePath) {
    $savedVersion = (Get-Content $overridePath -Raw).Trim()
} elseif (Test-Path $csprojPath) {
    try {
        $xml = [xml](Get-Content $csprojPath -Raw)
        $pg  = $xml.Project.PropertyGroup
        if ($pg -is [array]) { $pg = $pg[0] }
        if ($pg.Version) { $savedVersion = $pg.Version }
    } catch {}
}

$coreDirs = @("GameHelper", "GameOffsets", "ThirdParty")
if ($Mode -eq "CoreOnly" -or $Mode -eq "Plugins" -or $Mode -eq "AllGordinPlugins") {
    foreach ($dir in $coreDirs) {
        Invoke-RobocopyMirror -Source (Join-Path $upstream $dir) -Destination (Join-Path $TargetRoot $dir)
        Write-Host "Synced $dir from Gordin"
    }

    # Gemeinsame Plugin-Build-Regeln (Plugin-Updater-Paket fuer Plugins mit PluginRepository)
    $upTargets = Join-Path $upstream "Plugins\Directory.Build.targets"
    if (Test-Path $upTargets) {
        Copy-Item $upTargets (Join-Path $TargetRoot "Plugins\Directory.Build.targets") -Force
        Write-Host "Synced Plugins\Directory.Build.targets from Gordin"
    }
}

# Version nach dem Sync wiederherstellen
if ($savedVersion -and (Test-Path $csprojPath)) {
    try {
        $xml  = [xml](Get-Content $csprojPath -Raw)
        $pgs  = $xml.Project.PropertyGroup
        if ($pgs -isnot [array]) { $pgs = @($pgs) }
        $vNode = $pgs | Where-Object { $_.Version } | Select-Object -First 1
        if ($vNode) {
            $gordinVer     = $vNode.Version
            $vNode.Version = $savedVersion
            $xml.Save($csprojPath)
        }
        # FileVersion = eigene Zaehlung (der Launcher vergleicht sie fuer Updates).
        # AssemblyVersion bleibt bei Gordins Core-Version: sein Plugin-Updater prueft plugin.json "min" dagegen.
        foreach ($pg in $pgs) {
            if ($pg.FileVersion) { $pg.FileVersion = "$savedVersion.0" }
        }
        $xml.Save($csprojPath)
        Write-Host "Version: Datei/Produkt $savedVersion (eigene Zaehlung), Assembly $gordinVer (Gordin-Core)" -ForegroundColor Cyan
    } catch {
        Write-Warning "Version konnte nicht wiederhergestellt werden: $_"
    }
}

if ($Mode -eq "AllGordinPlugins") {
    # Automatisch alle Plugins aus Gordins Repo erkennen
    $PluginNames = @(Get-ChildItem (Join-Path $upstream "Plugins") -Directory -ErrorAction SilentlyContinue |
        Where-Object { Get-ChildItem $_.FullName -Filter "*.csproj" -ErrorAction SilentlyContinue } |
        Where-Object { $ExcludedGordinPlugins -notcontains $_.Name } |
        Select-Object -ExpandProperty Name)
    Write-Host "Gordin Plugins erkannt: $($PluginNames -join ', ')" -ForegroundColor DarkGray
}

if ($Mode -eq "Plugins" -or $Mode -eq "AllGordinPlugins") {
    $slnPath = Join-Path $TargetRoot "GameOverlay.sln"

    foreach ($name in $PluginNames) {
        $src = Join-Path $upstream "Plugins\$name"
        $dst = Join-Path $TargetRoot "Plugins\$name"
        if (-not (Test-Path $src)) {
            Write-Warning "Gordin plugin not found: $name"
            continue
        }
        Invoke-RobocopyMirror -Source $src -Destination $dst
        Write-Host "Synced plugin $name from Gordin"

        # Automatisch in SLN eintragen: das Plugin selbst und seine Unterprojekte (z.B. PoBCompare\Worker).
        # Ohne Eintrag wuerde ein Unterprojekt beim Release-Build nur als Debug gebaut und nicht mitkopiert.
        $srcRoot = (Get-Item $src).FullName
        $main = Get-ChildItem $srcRoot -Filter "*.csproj" -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -ne "StashValueByZx0.csproj" } | Select-Object -First 1
        $nestedProjects = @(Get-ChildItem $srcRoot -Recurse -Filter "*.csproj" -ErrorAction SilentlyContinue |
            ForEach-Object { $_.FullName.Substring($srcRoot.Length + 1) } |
            Where-Object { $_ -match '\\' -and $_ -notmatch '(^|\\)(bin|obj)\\' })
        if ($main) { Add-SlnProject -SlnPath $slnPath -RelativePath "Plugins\$name\$($main.Name)" }
        foreach ($relative in $nestedProjects) { Add-SlnProject -SlnPath $slnPath -RelativePath "Plugins\$name\$relative" }
    }
}

# Eigene Anpassungen an Gordins Code (scripts\gordin-patches\*.patch) erneut einspielen.
$patchDir = Join-Path $PSScriptRoot "gordin-patches"
$patchProblems = @()
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"   # git schreibt bei --check nach stderr; das ist hier kein Fehler
if (Test-Path $patchDir) {
    foreach ($patch in (Get-ChildItem $patchDir -Filter "*.patch" | Sort-Object Name)) {
        & git -C $TargetRoot apply --check --reverse $patch.FullName 2>$null
        if ($LASTEXITCODE -eq 0) { Write-Host "Patch bereits enthalten: $($patch.Name)" -ForegroundColor DarkGray; continue }
        # Zweiter Versuch mit nur einer Zeile Umgebung: reicht, wenn Gordin nur daneben etwas geaendert hat.
        $applied = $false
        foreach ($options in @(@(), @("-C1"))) {
            & git -C $TargetRoot apply --check @options $patch.FullName 2>$null
            if ($LASTEXITCODE -ne 0) { continue }
            & git -C $TargetRoot apply @options $patch.FullName 2>$null
            if ($LASTEXITCODE -eq 0) { $applied = $true; break }
        }
        if ($applied) {
            Write-Host "Patch angewendet: $($patch.Name)" -ForegroundColor Cyan
        } else {
            $patchProblems += $patch.Name
            Write-Warning "Patch passt nicht mehr: $($patch.Name) - bitte von Hand anpassen und neu erzeugen."
        }
    }
}
$ErrorActionPreference = $prevEap
$global:LASTEXITCODE = 0

$syncFile = Join-Path $TargetRoot ".gordin-last-sync"
try { (git -C $upstream rev-parse HEAD 2>$null).Trim() | Set-Content $syncFile -Encoding ASCII } catch {}
try { $Ref | Set-Content (Join-Path $TargetRoot ".gordin-last-sync-tag") -Encoding ASCII } catch {}

Write-Host ""
Write-Host "sync-gordin complete ($Mode, $Ref)." -ForegroundColor Green

# Gordins GameHelper\Program.cs wird nie uebernommen. Aendert er sie, muss jemand schauen, ob bei uns etwas fehlt.
# gordin-Program.cs.txt ist der zuletzt gepruefte Stand.
$knownProgram = Join-Path $PSScriptRoot "gordin-Program.cs.txt"
$upProgram = Join-Path $upstream "GameHelper\Program.cs"
if ((Test-Path $knownProgram) -and (Test-Path $upProgram) -and
    (((Get-Content $knownProgram -Raw) -replace "`r", "") -cne ((Get-Content $upProgram -Raw) -replace "`r", ""))) {
    Write-Host ""
    Write-Host "ACHTUNG: Gordin hat seine GameHelper\Program.cs geaendert. Unsere bleibt unveraendert." -ForegroundColor Red
    Write-Host "Bitte pruefen (lassen), ob etwas davon in unsere muss. Seine Aenderungen:" -ForegroundColor Red
    $ErrorActionPreference = "Continue"
    & git --no-pager diff --no-index --ignore-space-at-eol -- $knownProgram $upProgram 2>$null | Write-Host
    $ErrorActionPreference = "Stop"
    $global:LASTEXITCODE = 0
    Write-Host "Nach der Pruefung bestaetigen mit:" -ForegroundColor Red
    Write-Host "Copy-Item `"$upProgram`" `"$knownProgram`""
}

# Solange ein Patch fehlt, verweigert publish.ps1 das Veroeffentlichen.
$failedMarker = Join-Path $TargetRoot ".gordin-patch-failed"
if ($patchProblems.Count -gt 0) {
    $patchProblems -join ', ' | Set-Content $failedMarker -Encoding ASCII
    throw "Gordin-Patches nicht angewendet: $($patchProblems -join ', '). Veroeffentlichen ist gesperrt, bis der Sync damit durchlaeuft."
}
if (Test-Path $failedMarker) { Remove-Item $failedMarker -Force }
