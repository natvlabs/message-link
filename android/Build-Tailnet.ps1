# Builds app\libs\tailnet.aar, the app's own Tailscale node (tailnet\ and the local door it shares, helpers\Tailnet\localdoor), with gomobile, when its Go
# source changed since the last build, or the library kept from it holds a local path: a content hash of the source and of this
# script's bind settings is kept beside the .aar. Build.ps1 and Test-Protocol.ps1 run it first. Go, gomobile and the JDK come
# from the main checkout's .local, also in a worktree (by full path, never a junction: the repository guide), and the NDK from %LOCALAPPDATA%\MessagesBuild.
param([switch]$Force)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$common = & git -C $here rev-parse --path-format=absolute --git-common-dir
if ($LASTEXITCODE -ne 0) { throw 'Not inside the repository.' }
$local = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($common))) '.local'
$tools = Join-Path $local 'toolchains'
$source = Join-Path $here 'tailnet'
$localDoor = Join-Path $here '..\helpers\Tailnet\localdoor'
$libs = Join-Path $here 'app\libs'
$aar = Join-Path $libs 'tailnet.aar'
$stamp = "$aar.source-sha256"
$checkPaths = Join-Path $here '..\tools\Test-AndroidPaths.ps1'

# The phone (arm64) and the emulator on this PC (amd64). Android 12, the app's minimum. The Java classes go under the app's
# own package rather than a bare "tailnet".
$bind = @('-target=android/arm64,android/amd64', '-androidapi', '31', '-javapkg', 'com.natvlabs.messagelink.gobind', '-trimpath', '-ldflags=-s -w')

$sha = [Security.Cryptography.SHA256]::Create()
function Hex([byte[]]$bytes) { [BitConverter]::ToString($bytes).Replace('-', '') }
$listing = New-Object Text.StringBuilder
[void]$listing.Append(($bind -join ' ') + "`n")
function Get-ModuleFiles([string]$folder) {
    [string[]]$files = @([IO.Directory]::GetFiles($folder) | Where-Object { [IO.Path]::GetExtension($_) -eq '.go' -or [IO.Path]::GetFileName($_) -in 'go.mod', 'go.sum' } |
        ForEach-Object { [IO.Path]::GetFileName($_) })
    [Array]::Sort($files, [StringComparer]::Ordinal)
    $files
}
foreach ($folder in $source, $localDoor) {
    foreach ($file in Get-ModuleFiles $folder) { [void]$listing.Append("$file`n$(Hex $sha.ComputeHash([IO.File]::ReadAllBytes((Join-Path $folder $file))))`n") }
}
# The compiler counts: a security release of Go changes nothing listed above, so without it the old build reads as up to date and stays.
[void]$listing.Append("go`n$((& (Join-Path $tools 'go\bin\go.exe') version) -join ' ')`n")
$current = Hex $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($listing.ToString()))
if (-not $Force -and (Test-Path -LiteralPath $aar) -and (Test-Path -LiteralPath $stamp) -and ([IO.File]::ReadAllText($stamp)).Trim() -eq $current) {
    # The hash names the source, not how the library was made, so one kept from before is held to the same check as a new one.
    try { & $checkPaths -Archive $aar; 'tailnet.aar is up to date'; return }
    catch { "Building tailnet.aar again: $($_.Exception.Message)" }
}

$env:JAVA_HOME = Join-Path $tools 'jdk-21.0.12.1+1'
$env:ANDROID_HOME = Join-Path $tools 'android-sdk'
# gomobile hands cgo the NDK's clang path unquoted, so the NDK cannot sit under a path with a space, as a checkout's folder can.
$env:ANDROID_NDK_HOME = Join-Path $env:LOCALAPPDATA 'MessagesBuild\android-ndk-28.2.13676358'
$env:GOPATH = Join-Path $local 'go-work'
$env:GOCACHE = Join-Path $local 'go-cache'
$env:GOTOOLCHAIN = 'local'
# Every module is pinned in go.sum and already in the module cache; nothing is fetched while building.
$env:GOPROXY = 'off'
$env:GOFLAGS = '-mod=readonly'
$env:PATH = @((Join-Path $tools 'go\bin'), (Join-Path $tools 'gomobile\bin'), (Join-Path $env:JAVA_HOME 'bin'), $env:PATH) -join ';'
foreach ($path in $env:JAVA_HOME, $env:ANDROID_HOME, $env:ANDROID_NDK_HOME, (Join-Path $tools 'gomobile\bin')) {
    if (-not (Test-Path -LiteralPath $path)) { throw "Missing $path; docs/android.md lists the tools." }
}
if ($env:ANDROID_NDK_HOME.Contains(' ')) { throw "The NDK path has a space, which gomobile cannot use: $env:ANDROID_NDK_HOME" }

Push-Location $source
try {
    & go mod verify
    if ($LASTEXITCODE -ne 0) { throw 'Dependency verification failed.' }
} finally { Pop-Location }

# gomobile builds from a module it generates under TEMP, whose go.mod replaces each local module with its full path, and Go writes
# replacements into the library even with -trimpath. -modfile has every go command read bind.mod in place of that go.mod. Go resolves
# its ../../ from the module in use, and both the folder gomobile starts in (bind\module) and the ones it generates
# (gomobile-work-*\src-android-*) sit two levels below the stage.
$module = 'messagelink.local/messages-android-tailnet'
$stage = Join-Path ([IO.Path]::GetTempPath()) "messagelink-tailnet-$([Guid]::NewGuid().ToString('N'))"
$start = Join-Path $stage 'bind\module'
$before = @{ TEMP = $env:TEMP; TMP = $env:TMP; GOFLAGS = $env:GOFLAGS }
$started = Get-Date
New-Item -ItemType Directory -Force -Path $libs, $start | Out-Null
try {
    foreach ($copy in @{ From = $source; To = 'tailnet' }, @{ From = $localDoor; To = 'localdoor' }) {
        $to = (New-Item -ItemType Directory -Path (Join-Path $stage $copy.To)).FullName
        foreach ($file in Get-ModuleFiles $copy.From) { Copy-Item -LiteralPath (Join-Path $copy.From $file) -Destination $to }
    }
    [IO.File]::WriteAllText((Join-Path $start 'go.mod'), "module gobind`n")
    Copy-Item -LiteralPath (Join-Path $stage 'tailnet\go.sum') -Destination (Join-Path $stage 'bind.sum')
    $modfile = Join-Path $stage 'bind.mod'
    Copy-Item -LiteralPath (Join-Path $stage 'tailnet\go.mod') -Destination $modfile
    & go mod edit -module=gobind "-require=$module@v0.0.0" "-replace=$module=../../tailnet" '-replace=messagelink.local/localdoor=../../localdoor' $modfile
    if ($LASTEXITCODE -ne 0) { throw 'The module file for gomobile was not made.' }
    $env:TEMP = $stage
    $env:TMP = $stage
    $env:GOFLAGS = "$env:GOFLAGS -modfile=../../bind.mod"
    Push-Location $start
    try {
        & gomobile bind @bind -o (Join-Path $stage 'tailnet.aar') $module
        if ($LASTEXITCODE -ne 0) { throw 'gomobile bind failed.' }
    } finally { Pop-Location }
    & $checkPaths -Archive (Join-Path $stage 'tailnet.aar')
    foreach ($file in 'tailnet.aar', 'tailnet-sources.jar') { Move-Item -LiteralPath (Join-Path $stage $file) -Destination (Join-Path $libs $file) -Force }
} finally {
    foreach ($name in $before.Keys) { Set-Item "env:$name" $before[$name] }
    Remove-Item -LiteralPath $stage -Recurse -Force
}
[IO.File]::WriteAllText($stamp, $current, (New-Object Text.UTF8Encoding $false))
"tailnet.aar {0:N1} MB in {1:N0} s" -f ((Get-Item $aar).Length / 1MB), ((Get-Date) - $started).TotalSeconds
