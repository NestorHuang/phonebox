<#
.SYNOPSIS
  Fork only (NestorHuang/phonebox): bring an upstream release into the fork and publish it with Taiwan stocks.

.DESCRIPTION
  1. Fetches ersinkoc/phonebox, fast-forwards main to upstream/main and pushes it (main never carries fork changes).
  2. Rebases tw-stocks onto main and pushes it with --force-with-lease. A conflict stops the script with the rebase
     still in progress: resolve it, run "git rebase --continue", then run the script again.
  3. Runs the agent tests (three symlink tests that also fail on upstream main on this Windows machine are left out).
  4. Builds the self-contained Windows agent from tw-stocks.
  5. Downloads the upstream-signed phone app of the same version and checks it against upstream's SHA256SUMS
     (the phone keeps upstream's signature, so it updates without a reinstall).
  6. Creates release v<version> on the fork with the APK, PhoneBoxAgent-<version>-win-x64.zip and SHA256SUMS.
     The agent's updater (updates.repo = NestorHuang/phonebox) then installs it on the computer and the phone.

  The version is the one in agent/PhoneBox.Agent/PhoneBox.Agent.csproj after the rebase. The script stops when upstream
  has not published that version yet, or when the fork already has it.

.PARAMETER DryRun
  Does everything locally (fast-forward, rebase, tests, build, package) but pushes nothing and creates no release.
  The files are left in the folder it prints.

.PARAMETER SkipTests
  Skips step 3.

.EXAMPLE
  .\scripts\fork-sync.ps1 -DryRun
.EXAMPLE
  .\scripts\fork-sync.ps1
#>
param([switch]$DryRun, [switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$upstreamRepo = 'ersinkoc/phonebox'
$forkRepo = 'NestorHuang/phonebox'
$branch = 'tw-stocks'
$rid = 'win-x64'
$knownFailures = @(
    'ClaudeHookWslTests.ALinkWindowsCannotFollowIsNotReplaced',
    'ClaudeHookWslTests.ARecordedFileThatBecameALinkIsNotMadeOwnerOnlyThroughIt',
    'PhoneBox.Agent.Tests.CursorHookTests.ALinkWindowsCannotFollowIsNotReplaced'
)

function Step([string]$text) { Write-Host "`n==> $text" -ForegroundColor Cyan }
function Run {
    # runs a native command and stops on a non-zero exit code; a plain function, so -C and --ff-only pass through
    $exe, $rest = $args
    & $exe @rest
    if ($LASTEXITCODE) { throw "$exe $($rest -join ' ') failed (exit $LASTEXITCODE)" }
}
function Git { Run git -C $root @args }

Push-Location $root
try {
    Step 'Checking the working tree'
    if (git status --porcelain) { throw 'The working tree has uncommitted changes: commit or stash them first.' }
    if (Test-Path (Join-Path $root '.git/rebase-merge')) { throw 'A rebase is in progress: finish it (git rebase --continue) or abort it first.' }
    gh auth status *> $null
    if ($LASTEXITCODE) { throw 'gh is not signed in: run "gh auth login" first.' }
    if (-not (git remote | Select-String -SimpleMatch -Quiet 'upstream')) {
        Git remote add upstream "https://github.com/$upstreamRepo.git"
    }

    Step "Fetching $upstreamRepo"
    Git fetch upstream --no-tags
    Git fetch origin --no-tags

    Step 'Fast-forwarding main to upstream/main'
    Git checkout main
    Git merge --ff-only upstream/main
    if (-not $DryRun) { Git push origin main }

    Step "Rebasing $branch onto main"
    Git checkout $branch
    $before = git rev-parse HEAD
    git rebase main
    if ($LASTEXITCODE) {
        throw "The rebase stopped on a conflict. Resolve it, run 'git rebase --continue', then run this script again."
    }
    $head = git rev-parse HEAD
    if (-not $DryRun -and $head -ne $before) { Git push --force-with-lease origin $branch }
    elseif (-not $DryRun) {
        $remote = ((git ls-remote origin "refs/heads/$branch") -split '\s+')[0]
        if ($remote -ne $head) { Git push --force-with-lease origin $branch }
    }

    $csproj = [xml](Get-Content (Join-Path $root 'agent/PhoneBox.Agent/PhoneBox.Agent.csproj') -Raw)
    $version = ($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
    if (-not $version) { throw 'Could not read <Version> from PhoneBox.Agent.csproj' }
    $tag = "v$version"
    Write-Host "Version $version ($branch at $($head.Substring(0, 8)))"

    Step "Checking the releases of $tag"
    gh release view $tag --repo $upstreamRepo --json tagName *> $null
    if ($LASTEXITCODE) { throw "$upstreamRepo has no release $tag yet (main is ahead of its last release). Run this again once it is published." }
    gh release view $tag --repo $forkRepo --json tagName *> $null
    $forkHasIt = -not $LASTEXITCODE
    if ($forkHasIt -and -not $DryRun) { throw "$forkRepo already has $tag. Nothing to publish." }
    if ($forkHasIt) { Write-Warning "$forkRepo already has $tag (dry run: packaging anyway)" }

    if (-not $SkipTests) {
        Step 'Running the agent tests'
        $filter = ($knownFailures | ForEach-Object { "FullyQualifiedName!=$_" }) -join '&'
        Run dotnet test (Join-Path $root 'agent/PhoneBox.Agent.Tests') --filter $filter --nologo
    }

    $work = Join-Path ([IO.Path]::GetTempPath()) "phonebox-release-$version"
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
    $out = Join-Path $work 'agent'
    $upstreamDir = Join-Path $work 'upstream'
    $dist = Join-Path $work 'dist'
    New-Item -ItemType Directory -Force $out, $upstreamDir, $dist | Out-Null

    Step "Building the $rid agent"
    Run dotnet publish (Join-Path $root 'agent/PhoneBox.Agent') -c Release -f net10.0-windows10.0.19041.0 -r $rid `
        --self-contained true -p:PublishSingleFile=true -o $out --nologo
    $built = (Get-Item (Join-Path $out 'PhoneBoxAgent.exe')).VersionInfo.ProductVersion
    if (-not $built.StartsWith("$version+")) { throw "The agent reports $built, not $version" }
    Write-Host "Built $built"

    Step "Downloading the upstream phone app $version"
    $apk = "PhoneBox-$version.apk"
    $upstreamSums = "SHA256SUMS-$version.txt"
    Run gh release download $tag --repo $upstreamRepo --dir $upstreamDir --pattern $apk --pattern $upstreamSums
    $expected = (Get-Content (Join-Path $upstreamDir $upstreamSums) |
        Where-Object { $_ -match "^([0-9a-fA-F]{64}) [ *]?$([regex]::Escape($apk))$" } |
        ForEach-Object { $Matches[1].ToLowerInvariant() } | Select-Object -First 1)
    if (-not $expected) { throw "$apk is not listed in upstream's $upstreamSums" }
    $actual = (Get-FileHash (Join-Path $upstreamDir $apk) -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected) { throw "$apk does not match upstream's checksum" }
    Write-Host "$apk matches upstream's SHA256SUMS"

    Step 'Packaging'
    Copy-Item (Join-Path $upstreamDir $apk) $dist
    $zip = "PhoneBoxAgent-$version-$rid.zip"
    Compress-Archive -Path (Join-Path $out '*') -DestinationPath (Join-Path $dist $zip) -Force
    $sums = "SHA256SUMS-$version.txt"
    $lines = foreach ($name in @($apk, $zip)) {
        '{0}  {1}' -f (Get-FileHash (Join-Path $dist $name) -Algorithm SHA256).Hash.ToLowerInvariant(), $name
    }
    [IO.File]::WriteAllText((Join-Path $dist $sums), ($lines -join "`n") + "`n")
    Get-Content (Join-Path $dist $sums)

    $notes = Join-Path $work 'notes.md'
    @"
PhoneBox $version with Taiwan stocks (fork of [$upstreamRepo](https://github.com/$upstreamRepo/releases/tag/$tag), branch ``$branch``).

- Stocks widget: Taiwan codes, ``tw2330`` for listed (TWSE) and ``two6488`` for OTC (TPEx) stocks, ``twt00`` for the TAIEX. Price list only (no intraday chart).
- Updates come from this fork, and the pairing QR opens this fork's GitHub Pages.

Assets:
- ``$zip``: the Windows agent built from ``$branch`` (not Authenticode-signed).
- ``$apk``: the unchanged, upstream-signed phone app from $upstreamRepo $tag (SHA-256 matches upstream's SHA256SUMS).
- ``$sums``: checksums the agent's updater checks.

Closing quotes: 臺灣證券交易所 / 證券櫃檯買賣中心, Open Government Data License, version 1.0.
"@ | Set-Content $notes -Encoding utf8

    if ($DryRun) {
        Step 'Dry run: nothing was pushed and no release was created'
        Write-Host "The release files are in $dist"
        return
    }

    Step "Creating $tag on $forkRepo"
    Run gh release create $tag --repo $forkRepo --target $head --title "PhoneBox $version (Taiwan stocks)" `
        --notes-file $notes --latest (Join-Path $dist $apk) (Join-Path $dist $zip) (Join-Path $dist $sums)

    Step 'Checking the published files'
    $check = Join-Path $work 'check'
    New-Item -ItemType Directory -Force $check | Out-Null
    Run gh release download $tag --repo $forkRepo --dir $check
    foreach ($name in @($apk, $zip)) {
        $published = (Get-FileHash (Join-Path $check $name) -Algorithm SHA256).Hash.ToLowerInvariant()
        $local = (Get-FileHash (Join-Path $dist $name) -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($published -ne $local) { throw "$name on GitHub does not match the local copy" }
    }
    Write-Host "Published https://github.com/$forkRepo/releases/tag/$tag"
    Write-Host 'The agent installs it on its next update check (computer, then the phone over USB).'
}
finally {
    Pop-Location
}
