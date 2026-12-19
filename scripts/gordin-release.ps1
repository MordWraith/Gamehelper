# Hilfsfunktionen fuer Gordin/GameHelper2 (per Dot-Source einbinden: . scripts\gordin-release.ps1)
# Gordin veroeffentlicht Releases als Tags (v3.0.9, ...). Diese liegen nicht zwingend auf main.
# Darum wird immer das neueste Versions-Tag verwendet, nicht HEAD.

$script:GordinRepoUrl = "https://github.com/Gordin/GameHelper2.git"

function Get-GordinLatestRelease {
    # Liefert @{ Tag = "v3.0.9"; Commit = "<sha>" } oder $null (offline / keine Tags).
    $raw = & git ls-remote --tags $script:GordinRepoUrl "v*" 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $raw) { return $null }

    $found = @{}
    foreach ($line in $raw) {
        if ($line -notmatch '^([0-9a-f]{40})\s+refs/tags/(v(\d{1,2})\.(\d+)\.(\d+))(\^\{\})?$') { continue }
        # Nur echte Versionen (Major < 100). Tags wie "v2026.05.30" werden ignoriert.
        $tag = $Matches[2]
        if (-not $found.ContainsKey($tag)) {
            $found[$tag] = [pscustomobject]@{
                Tag     = $tag
                Version = [version]"$($Matches[3]).$($Matches[4]).$($Matches[5])"
                Commit  = $Matches[1]
            }
        }
        # Bei annotierten Tags zaehlt der "peeled" Eintrag (^{}) = Commit.
        if ($Matches[6]) { $found[$tag].Commit = $Matches[1] }
    }
    if ($found.Count -eq 0) { return $null }
    $best = @($found.Values | Sort-Object -Property Version -Descending)[0]
    return @{ Tag = $best.Tag; Commit = $best.Commit }
}

function Get-GordinLastSync {
    param([string]$Root)
    $f = Join-Path $Root ".gordin-last-sync"
    $t = Join-Path $Root ".gordin-last-sync-tag"
    return @{
        Commit = $(if (Test-Path $f) { (Get-Content $f -Raw).Trim() } else { "" })
        Tag    = $(if (Test-Path $t) { (Get-Content $t -Raw).Trim() } else { "" })
    }
}
