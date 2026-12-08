<#
.SYNOPSIS
  Fork only (NestorHuang/phonebox): tells the phone when upstream (ersinkoc/phonebox) has something new to sync.

.DESCRIPTION
  Asks GitHub how far upstream's main is ahead of the fork's main and which release upstream published last. When
  upstream has commits the fork does not, it posts a notification to the local agent (POST /api/notify), which shows
  on the phone. Each upstream commit is announced once: the last one announced is kept in
  %LOCALAPPDATA%\PhoneBox\upstream-check.txt. Then run .\scripts\fork-sync.ps1 to bring it in and release.

  Needs gh signed in. Reads only; it changes nothing on GitHub or in the repository.

.PARAMETER Register
  Registers a Windows scheduled task that runs this script every Monday at 09:00 (and at the next logon when that
  time was missed), as the current user. Run once.

.PARAMETER Unregister
  Removes that scheduled task.

.PARAMETER Force
  Notifies even when this upstream commit was already announced (for a test).

.EXAMPLE
  .\scripts\upstream-check.ps1 -Register
.EXAMPLE
  .\scripts\upstream-check.ps1 -Force
#>
param([switch]$Register, [switch]$Unregister, [switch]$Force)

$ErrorActionPreference = 'Stop'
$taskName = 'PhoneBox upstream check'
$upstreamRepo = 'ersinkoc/phonebox'
$forkRepo = 'NestorHuang/phonebox'
$agent = 'http://127.0.0.1:8765'
$stateFile = Join-Path $env:LOCALAPPDATA 'PhoneBox\upstream-check.txt'

if ($Unregister) {
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    Write-Host "Removed the scheduled task '$taskName'."
    return
}

if ($Register) {
    $shell = (Get-Command pwsh -ErrorAction SilentlyContinue)?.Source ?? (Get-Command powershell).Source
    $action = New-ScheduledTaskAction -Execute $shell `
        -Argument "-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    $trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek Monday -At 9am
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 5)
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings `
        -Description "Notifies the PhoneBox phone when $upstreamRepo has changes the fork $forkRepo does not." -Force | Out-Null
    Write-Host "Registered '$taskName': every Monday 09:00 (or at the next chance when missed)."
    return
}

function Invoke-Gh {
    $out = & (Get-Command gh -CommandType Application | Select-Object -First 1) @args
    if ($LASTEXITCODE) { throw "gh $($args -join ' ') failed (exit $LASTEXITCODE)" }
    $out
}

$compare = Invoke-Gh api "repos/$forkRepo/compare/main...$($upstreamRepo.Split('/')[0]):phonebox:main" | ConvertFrom-Json
$ahead = [int]$compare.ahead_by
$head = if ($compare.commits) { $compare.commits[-1].sha } else { '' }
$release = (Invoke-Gh api "repos/$upstreamRepo/releases/latest" --jq .tag_name).Trim()
$forkHas = [bool](Invoke-Gh api "repos/$forkRepo/releases?per_page=100" --jq "[.[] | select(.tag_name == `"$release`")] | length" | Where-Object { $_ -ne '0' })

Write-Host "upstream main is $ahead commit(s) ahead of the fork; upstream's latest release is $release (fork has it: $forkHas)"
if ($ahead -eq 0) { return }

$last = if (Test-Path $stateFile) { (Get-Content $stateFile -Raw).Trim() } else { '' }
if ($head -eq $last -and -not $Force) { Write-Host 'Already announced.'; return }

$text = if (-not $forkHas) { "上游發布了 $release（領先 $ahead 個 commit）。執行 scripts\fork-sync.ps1 同步並發版。" }
        else { "上游 main 有 $ahead 個新 commit（最新版仍是 $release）。可執行 scripts\fork-sync.ps1 同步。" }
$body = @{ title = 'PhoneBox 上游有更新'; text = $text; level = 'info'; seconds = 15 } | ConvertTo-Json -Compress
Invoke-RestMethod -Method Post -Uri "$agent/api/notify" -ContentType 'application/json; charset=utf-8' `
    -Body ([Text.Encoding]::UTF8.GetBytes($body)) | Out-Null
New-Item -ItemType Directory -Force (Split-Path $stateFile) | Out-Null
Set-Content -Path $stateFile -Value $head -Encoding utf8NoBOM
Write-Host "Notified the phone: $text"
