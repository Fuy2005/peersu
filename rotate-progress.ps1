$ErrorActionPreference = "Stop"

$agentsPath = Join-Path $PSScriptRoot "AGENTS.md"
$progressPath = Join-Path $PSScriptRoot "PROGRESS.md"

if (-not (Test-Path $agentsPath)) { exit 0 }

$lines = Get-Content -Path $agentsPath -Encoding UTF8
$headerIdx = -1
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '^###\s+Recent Log Entries\s*$') {
        $headerIdx = $i
        break
    }
}

if ($headerIdx -eq -1) { exit 0 }

# Collect bullet lines under ### Recent Log Entries up to the next heading (if any)
$entryIndices = @()
for ($i = $headerIdx + 1; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '^#{1,6}\s+') { break }
    if ($lines[$i] -match '^\s*-\s+') {
        $entryIndices += $i
    }
}

if ($entryIndices.Count -lt 10) { exit 0 }

# Archive the oldest 8 entries (last 8 bullets - this file is newest-first) to PROGRESS.md and keep the newest 2 in AGENTS.md
$toArchive = $entryIndices[-8..-1] | ForEach-Object { $lines[$_] }
$toRemoveSet = [System.Collections.Generic.HashSet[int]]::new([int[]]$entryIndices[-8..-1])

if (-not (Test-Path $progressPath)) {
    Set-Content -Path $progressPath -Value "# PROGRESS.md - Archived Log Entries`n" -Encoding UTF8
}
Add-Content -Path $progressPath -Value $toArchive -Encoding UTF8

$updatedLines = for ($i = 0; $i -lt $lines.Count; $i++) {
    if (-not $toRemoveSet.Contains($i)) { $lines[$i] }
}

Set-Content -Path $agentsPath -Value $updatedLines -Encoding UTF8
