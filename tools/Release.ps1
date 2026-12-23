# Package locally verified code. See docs/release.md for review, installation and publication.
# Use -Bump for the next patch or -Version to rebuild a chosen version.
[CmdletBinding()]
param(
    [string]$Version,
    [switch]$Bump,
    [Alias('NoInstall')][switch]$NoPackage,
    [string[]]$Suites = @()
)
$ErrorActionPreference = 'Stop'
if ($Suites -and -not $NoPackage) { throw '-Suites requires -NoPackage. Run focused checks before packaging.' }
# powershell -File passes "a,b" as one string.
$Suites = @($Suites | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$repo = Split-Path -Parent $PSScriptRoot
$started = Get-Date
$notes = New-Object System.Collections.Generic.List[string]
function Step([string]$name, [scriptblock]$body) {
    $t = Get-Date
    Write-Host ""
    Write-Host "=== $name" -ForegroundColor Cyan
    try { & $body } catch { Write-Host "FAILED at: $name" -ForegroundColor Red; throw }
    Write-Host ("--- {0} done in {1:n0} s" -f $name, ((Get-Date) - $t).TotalSeconds)
}
function Native([string]$what) { if ($LASTEXITCODE -ne 0) { throw "$what exited with code $LASTEXITCODE." } }

# What a release speaks is held, so a nightly server can't break it unnoticed: the fixture is made from this commit (ProtocolSupportWindowChecks.cs). InstalledRelease goes up with it.
$speaks = [regex]::Match([IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\src\MessageLink.Core\Protocol\ProtocolVersion.cs')), 'const int Current = (\d+);').Groups[1].Value
if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot "..\tests\MessageLink.ContractTests\Fixtures\protocol-wire-$speaks.json"))) {
    throw "This release speaks protocol $speaks, and nothing holds its wire. With MESSAGELINK_WRITE_WIRE=1 run the harness's ProtocolSupportWindow checks, keep the fixture and raise InstalledRelease."
}

Step 'Stop Message Link and helpers' {
    # Closing the window only hides it in the tray. The repository guide's standing permission covers this stop. Message Link is asked
    # to quit first, so the next launch does not show the crash notice; what is left is stopped (tools\Stop-MessageLink.ps1).
    & powershell -NoProfile -File (Join-Path $PSScriptRoot 'Stop-MessageLink.ps1')
    # Non-zero: something is still running after the force stop, and the build and the package would go on over its files.
    Native 'Stop-MessageLink.ps1'
}

$csproj = Join-Path $repo 'src\MessageLink.App\MessageLink.App.csproj'
$text = [IO.File]::ReadAllText($csproj)
$current = [regex]::Match($text, '<Version>([^<]+)</Version>').Groups[1].Value
if ($Bump -and $Version) { throw 'Pass -Bump or -Version, not both.' }
if ($Bump) { $parts = $current.Split('.'); $parts[-1] = [string]([int]$parts[-1] + 1); $Version = $parts -join '.' }
if ($Version -and $Version -ne $current) {
    Step "Set version $current -> $Version" {
        $updated = $text -replace '<Version>[^<]+</Version>', "<Version>$Version</Version>"
        [IO.File]::WriteAllText($csproj, $updated, (New-Object Text.UTF8Encoding $false))
    }
} else { $Version = $current }

Step 'Rebuild stale helpers' {
    $rebuilt = @()
    foreach ($provider in 'GoogleMessages', 'Messenger', 'GoogleVoice', 'Instagram') {
        $stale = $false
        try { & (Join-Path $repo 'tools\HelperStamp.ps1') -Provider $provider } catch { $stale = $true }
        if ($stale) {
            Write-Host "$provider helper is stale; building."
            powershell -NoProfile -File (Join-Path $repo "helpers\$provider\Build.ps1"); Native "$provider Build.ps1"
            $rebuilt += $provider
        }
    }
    # The tailnet door and the app's tailnet helper have no source stamp; one Build.ps1 builds both, when either is missing or older
    # than any file of its source (its own, the local door both share, and the Android app's tailnet package the helper runs).
    function Test-TailnetStale([string]$Exe, [string[]]$Folders) {
        if (-not (Test-Path -LiteralPath $Exe)) { return $true }
        $newest = $Folders | ForEach-Object { $folder = $_; Get-ChildItem -LiteralPath $folder -Recurse -File |
            Where-Object { $_.FullName -notlike (Join-Path $folder 'bin\*') } } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        (Get-Item -LiteralPath $Exe).LastWriteTimeUtc -lt $newest.LastWriteTimeUtc
    }
    $door = Join-Path $repo 'helpers\Tailnet\door'
    $pc = Join-Path $repo 'helpers\Tailnet\pc'
    $localDoor = Join-Path $repo 'helpers\Tailnet\localdoor'
    if ((Test-TailnetStale (Join-Path $door 'bin\windows-amd64\messages-tailnet.exe') @($door, $localDoor)) -or
        (Test-TailnetStale (Join-Path $pc 'bin\windows-amd64\tailnet-helper.exe') @($pc, $localDoor, (Join-Path $repo 'android\tailnet')))) {
        Write-Host 'Tailnet door or helper is missing or stale; building.'
        powershell -NoProfile -File (Join-Path $repo 'helpers\Tailnet\Build.ps1'); Native 'Tailnet Build.ps1'
        $rebuilt += 'Tailnet'
    }
    if ($rebuilt) { $notes.Add("Helpers rebuilt: $($rebuilt -join ', ')") } else { Write-Host 'All four helpers, the tailnet door and the tailnet helper match their source.' }
}

Step 'Build the solution' {
    dotnet build (Join-Path $repo 'MessageLink.slnx') -p:Platform=x64 -nologo -v:minimal; Native 'dotnet build'
}

if ($Suites) {
    Step "Selected contract suites: $($Suites -join ', ')" {
        $only = @('--', '--only', ($Suites -join ','))
        $env:MESSAGELINK_REQUIRE_PYTHON = '1'
        $out = dotnet run --project (Join-Path $repo 'tests\MessageLink.ContractTests') --no-build @only 2>&1
        $code = $LASTEXITCODE
        # A failure's own line can sit far above the last lines of the run, and without it a failed release doesn't say why.
        if ($code -ne 0) { $out | Where-Object { "$_" -cmatch '^(FAIL|SLOW) ' } | ForEach-Object { Write-Host $_ } }
        $out | Select-Object -Last 15 | ForEach-Object { Write-Host $_ }
        if ($code -ne 0) { throw "Contract harness failed (exit $code)." }
        $ran = $out | Select-String -Pattern '^ONLY (\d+) checks passed' | Select-Object -Last 1
        if (-not $ran -or [int]$ran.Matches[0].Groups[1].Value -eq 0) { throw "No harness suite matched $($Suites -join ', ')." }
        $notes.Add($ran.Line)
        & powershell -NoProfile -File (Join-Path $PSScriptRoot 'Write-HarnessPass.ps1') -Line "$($ran.Line) (tools\Release.ps1 -Suites $($Suites -join ','))"
        if ($LASTEXITCODE -ne 0) { $notes.Add('Harness pass NOT recorded for the pre-push hook (tools\Write-HarnessPass.ps1 failed)') }
    }
}

if (-not $NoPackage) {
    Step 'Build the Store packages' {
        powershell -NoProfile -File (Join-Path $repo 'installer\Build-StorePackage.ps1') -StoreIdentityTest; Native 'Build-StorePackage.ps1'
    }
    $notes.Add("Store packages built for $Version (artifacts\store); install the StoreSigned one by hand")
}

Write-Host ""
Write-Host ("=== Release {0} finished in {1:n1} min" -f $Version, ((Get-Date) - $started).TotalMinutes) -ForegroundColor Green
$notes | ForEach-Object { Write-Host "  $_" }
Write-Host ""
Write-Host 'Confirm local results cover the proposed merge against current main. Rebuild if package inputs change.'
Write-Host 'Squash-merge the reviewed pull request. Never push main directly.'
# Settings > About's "View source" opens this tag (SourceCode.cs), the AGPL offer for the release.
Write-Host "With separate release approval, run git tag v$Version <merged-commit> on the merged revision, then git push origin v$Version"
Write-Host 'With server release approval, run tools\Publish-ServerRelease.ps1 -Commit <merged-commit>'
