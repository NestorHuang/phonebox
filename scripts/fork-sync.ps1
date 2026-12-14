<#
.SYNOPSIS
  Fork only (NestorHuang/phonebox): bring upstream into the fork and publish a release built from tw-stocks.

.DESCRIPTION
  1. Fetches ersinkoc/phonebox, fast-forwards main to upstream/main (or to the release tag given with -Upstream) and
     pushes it (main never carries fork changes).
  2. Rebases tw-stocks onto main and pushes it with --force-with-lease. A conflict stops the script with the rebase
     still in progress: resolve it, run "git rebase --continue", then run the script again.
  3. Picks the release:
     - base release v<X.Y.Z> (the version in PhoneBox.Agent.csproj) when the fork does not have it yet. It needs the
       upstream release of that version: its phone app (upstream-signed, checked against upstream's SHA256SUMS) is
       published beside the agent, so the phone updates without a reinstall.
     - otherwise a fork-only release v<X.Y.Z.N> (the next N) with the agent alone. It has no phone app on purpose: the
       updater compares the release version with the phone's, and would reinstall the same X.Y.Z app at every check.
       Nothing is published when tw-stocks has not changed since the fork's last release.
  4. Runs the agent tests (three symlink tests that also fail on upstream main on this Windows machine are left out).
  5. Builds the self-contained Windows agent from tw-stocks with that version, and its installer
     (PhoneBox-<version>-win-x64-setup.exe, Inno Setup 6: winget install JRSoftware.InnoSetup). The zip stays: it is
     what the agent's updater installs.
  6. Creates the release on the fork with --latest. The agent's updater (updates.repo = NestorHuang/phonebox) then
     installs it on the computer and, for a base release, on the phone.

.PARAMETER Upstream
  What to sync to: 'main' (default, upstream's main branch) or one of upstream's release tags such as v0.11.0. A tag
  keeps the agent in step with the phone app of that release when upstream's main has moved on past it.

.PARAMETER DryRun
  Does everything locally (fast-forward, rebase, tests, build, package) but pushes nothing and creates no release.
  The files are left in the folder it prints.

.PARAMETER SkipTests
  Skips the agent tests.

.EXAMPLE
  .\scripts\fork-sync.ps1 -DryRun
.EXAMPLE
  .\scripts\fork-sync.ps1
.EXAMPLE
  .\scripts\fork-sync.ps1 -Upstream v0.11.0
#>
param([string]$Upstream = 'main', [switch]$DryRun, [switch]$SkipTests)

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

function Write-Step([string]$text) { Write-Host "`n==> $text" -ForegroundColor Cyan }

# Runs a native program and stops on a non-zero exit code. A plain function (not an advanced one), so arguments such as
# -C and --ff-only pass through untouched. Never give a helper a program's name: PowerShell would call the helper again.
# Quote -p:Name=value arguments: unquoted, PowerShell splits them at the colon when they go through a function.
function Invoke-Native {
    $exe, $rest = $args
    & (Get-Command $exe -CommandType Application | Select-Object -First 1) @rest
    if ($LASTEXITCODE) { throw "$exe $($rest -join ' ') failed (exit $LASTEXITCODE)" }
}

function Get-Sha256([string]$path) { (Get-FileHash $path -Algorithm SHA256).Hash.ToLowerInvariant() }

Push-Location $root
try {
    Write-Step 'Checking the working tree'
    if (git status --porcelain) { throw 'The working tree has uncommitted changes: commit or stash them first.' }
    if ((Test-Path '.git/rebase-merge') -or (Test-Path '.git/rebase-apply')) {
        throw 'A rebase is in progress: finish it (git rebase --continue) or abort it first.'
    }
    gh auth status *> $null
    if ($LASTEXITCODE) { throw 'gh is not signed in: run "gh auth login" first.' }
    if (-not ((git remote) -contains 'upstream')) { Invoke-Native git remote add upstream "https://github.com/$upstreamRepo.git" }

    Write-Step "Fetching $upstreamRepo and $forkRepo"
    Invoke-Native git fetch upstream --no-tags
    Invoke-Native git fetch origin --no-tags

    if ($Upstream -eq 'main') { $target = 'upstream/main' }
    elseif ($Upstream -match '^v\d+\.\d+\.\d+$') {
        Invoke-Native git fetch upstream --no-tags "+refs/tags/${Upstream}:refs/tags/$Upstream"
        $target = "refs/tags/$Upstream"
    }
    else { throw "-Upstream takes 'main' or a release tag such as v0.11.0, not '$Upstream'" }

    Write-Step "Fast-forwarding main to $Upstream"
    Invoke-Native git checkout main
    Invoke-Native git merge --ff-only "$target^{commit}"
    if (-not $DryRun) { Invoke-Native git push origin main }

    Write-Step "Rebasing $branch onto main"
    Invoke-Native git checkout $branch
    git rebase main
    if ($LASTEXITCODE) { throw "The rebase stopped on a conflict. Resolve it, run 'git rebase --continue', then run this script again." }
    $head = git rev-parse HEAD
    $remoteHead = ((git ls-remote origin "refs/heads/$branch") -split '\s+')[0]
    if (-not $DryRun -and $remoteHead -ne $head) { Invoke-Native git push --force-with-lease origin $branch }

    $csproj = [xml](Get-Content 'agent/PhoneBox.Agent/PhoneBox.Agent.csproj' -Raw)
    $base = $csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1
    if ($base -notmatch '^\d+\.\d+\.\d+$') { throw "Unexpected <Version> in PhoneBox.Agent.csproj: '$base'" }

    Write-Step 'Choosing the release'
    $forkTags = @(gh release list --repo $forkRepo --limit 200 --json tagName --jq '.[].tagName')
    if ($LASTEXITCODE) { throw "Could not list the releases of $forkRepo" }
    if ($forkTags -notcontains "v$base") {
        gh release view "v$base" --repo $upstreamRepo --json tagName *> $null
        if ($LASTEXITCODE) { throw "$upstreamRepo has no release v$base yet (main is ahead of its last release). Run this again once it is published." }
        $version = $base
        $withApp = $true
    }
    else {
        $patches = $forkTags | Where-Object { $_ -match "^v$([regex]::Escape($base))\.(\d+)$" } | ForEach-Object { [int]$Matches[1] }
        $last = ($patches | Measure-Object -Maximum).Maximum
        $lastTag = if ($last) { "v$base.$last" } else { "v$base" }
        $lastSha = gh api "repos/$forkRepo/commits/$lastTag" --jq '.sha'
        if ($LASTEXITCODE) { throw "Could not resolve $lastTag on $forkRepo" }
        if ($lastSha -eq $head -and -not $DryRun) { throw "$branch has not changed since $lastTag. Nothing to publish." }
        $version = "$base.$([int]$last + 1)"
        $withApp = $false
    }
    $tag = "v$version"
    Write-Host "$tag from $branch at $($head.Substring(0, 8)) ($(if ($withApp) { 'agent and phone app' } else { 'agent only; the phone keeps its app' }))"

    if (-not $SkipTests) {
        Write-Step 'Running the agent tests'
        $filter = ($knownFailures | ForEach-Object { "FullyQualifiedName!=$_" }) -join '&'
        Invoke-Native dotnet test 'agent/PhoneBox.Agent.Tests' --filter $filter --nologo
    }

    $work = Join-Path ([IO.Path]::GetTempPath()) "phonebox-release-$version"
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
    $out = Join-Path $work 'agent'
    $dist = Join-Path $work 'dist'
    New-Item -ItemType Directory -Force $out, $dist | Out-Null

    Write-Step "Building the $rid agent $version"
    Invoke-Native dotnet publish 'agent/PhoneBox.Agent' -c Release -f net10.0-windows10.0.19041.0 -r $rid `
        --self-contained true '-p:PublishSingleFile=true' "-p:Version=$version" -o $out --nologo
    $built = (Get-Item (Join-Path $out 'PhoneBoxAgent.exe')).VersionInfo.ProductVersion
    if (-not $built.StartsWith("$version+")) { throw "The agent reports $built, not $version" }
    Write-Host "Built $built"

    $assets = @()
    if ($withApp) {
        Write-Step "Downloading the upstream phone app $version"
        $upstreamDir = Join-Path $work 'upstream'
        New-Item -ItemType Directory -Force $upstreamDir | Out-Null
        $apk = "PhoneBox-$version.apk"
        $upstreamSums = "SHA256SUMS-$version.txt"
        Invoke-Native gh release download $tag --repo $upstreamRepo --dir $upstreamDir --pattern $apk --pattern $upstreamSums
        $expected = Get-Content (Join-Path $upstreamDir $upstreamSums) |
            Where-Object { $_ -match "^([0-9a-fA-F]{64}) [ *]?$([regex]::Escape($apk))$" } |
            ForEach-Object { $Matches[1].ToLowerInvariant() } | Select-Object -First 1
        if (-not $expected) { throw "$apk is not listed in upstream's $upstreamSums" }
        if ((Get-Sha256 (Join-Path $upstreamDir $apk)) -ne $expected) { throw "$apk does not match upstream's checksum" }
        Write-Host "$apk matches upstream's SHA256SUMS"
        Copy-Item (Join-Path $upstreamDir $apk) $dist
        $assets += $apk
    }

    Write-Step 'Packaging'
    $zip = "PhoneBoxAgent-$version-$rid.zip"
    Compress-Archive -Path (Join-Path $out '*') -DestinationPath (Join-Path $dist $zip) -Force
    $assets += $zip
    $setup = "PhoneBox-$version-$rid-setup.exe"
    Invoke-Native pwsh -NoProfile -File (Join-Path $root 'tools/make-windows-installer.ps1') -Exe (Join-Path $out 'PhoneBoxAgent.exe') `
        -Version $version -OutDir $dist
    if (-not (Test-Path (Join-Path $dist $setup))) { throw "$setup was not built" }
    $assets += $setup
    $sums = "SHA256SUMS-$version.txt"
    $lines = foreach ($name in $assets) { '{0}  {1}' -f (Get-Sha256 (Join-Path $dist $name)), $name }
    [IO.File]::WriteAllText((Join-Path $dist $sums), ($lines -join "`n") + "`n")
    $assets += $sums
    Get-Content (Join-Path $dist $sums)

    $appLine = if ($withApp) {
        "- ``PhoneBox-$version.apk``: the unchanged, upstream-signed phone app from $upstreamRepo v$version (SHA-256 matches upstream's SHA256SUMS)."
    } else {
        "- No phone app: keep PhoneBox $base from [v$base](https://github.com/$forkRepo/releases/tag/v$base) (fork-only release)."
    }
    $notes = Join-Path $work 'notes.md'
    @"
PhoneBox $version with Taiwan stocks (fork of [$upstreamRepo](https://github.com/$upstreamRepo) $base, branch ``$branch`` at $($head.Substring(0, 8))).

- Stocks widget: Taiwan codes, ``tw2330`` for listed (TWSE) and ``two6488`` for OTC (TPEx) stocks, ``twt00`` for the TAIEX (price list only). US quotes and charts from cnyes (鉅亨網) with Traditional Chinese names.
- Updates come from this fork, and the pairing QR opens this fork's GitHub Pages.

Assets:
- ``$setup``: Windows installer for a new install (per user, no admin rights; not Authenticode-signed, so SmartScreen may warn).
- ``$zip``: the Windows agent built from ``$branch`` (not Authenticode-signed), which the agent's updater installs.
$appLine
- ``$sums``: checksums the agent's updater checks.

Closing quotes: 臺灣證券交易所 / 證券櫃檯買賣中心, Open Government Data License, version 1.0.
"@ | Set-Content $notes -Encoding utf8

    if ($DryRun) {
        Write-Step 'Dry run: nothing was pushed and no release was created'
        Write-Host "The release files are in $dist"
        return
    }

    Write-Step "Creating $tag on $forkRepo"
    Invoke-Native gh release create $tag --repo $forkRepo --target $head --title "PhoneBox $version (Taiwan stocks)" `
        --notes-file $notes --latest @($assets | ForEach-Object { Join-Path $dist $_ })

    Write-Step 'Checking the published files'
    $check = Join-Path $work 'check'
    New-Item -ItemType Directory -Force $check | Out-Null
    Invoke-Native gh release download $tag --repo $forkRepo --dir $check
    foreach ($name in $assets) {
        if ((Get-Sha256 (Join-Path $check $name)) -ne (Get-Sha256 (Join-Path $dist $name))) { throw "$name on GitHub does not match the local copy" }
    }
    Write-Host "Published https://github.com/$forkRepo/releases/tag/$tag"
    Write-Host 'The agent installs it at its next update check.'
}
finally {
    Pop-Location
}
