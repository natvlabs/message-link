# Fails when a native library in an Android library, app or bundle holds a path from the PC that built it: gomobile writes
# one for each local Go module into the build information, which -trimpath leaves alone. Says which library and how many
# paths, never the paths. android\Build-Tailnet.ps1 runs it on the library it builds or keeps, android\Build.ps1 on the
# finished app, and Publish-AndroidRelease.ps1 on the bundle it uploads. tests\android-paths.ps1 checks it. By hand:
#   powershell -NoProfile -File tools\Test-AndroidPaths.ps1 -Archive <app-release.aab>
param([Parameter(Mandatory)][string]$Archive,
    # The processors whose Tailscale node must be in the archive, so an archive without one is never a pass.
    [string[]]$Abi = @('arm64-v8a', 'x86_64'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

# A replaced module in Go's build information. Only a released module or one folder reached through ../ says nothing about the PC.
$replacement = '\n=>\t(?!(?:\.\./)+[\w-]+\t|[a-z0-9-]+(?:\.[a-z0-9-]+)+/[^\t\n]+\tv\d)[\x20-\x7e][^\n]*'
# Anywhere else, a folder on a Windows drive. Two characters and a closing slash keep machine code from matching by chance.
$folder = '(?<![A-Za-z0-9])[A-Za-z]:(?:\\{1,2}|/(?!/))[A-Za-z0-9_ .()-]{2,}[\\/]'
$pattern = New-Object Text.RegularExpressions.Regex "$replacement|$folder", 'CultureInvariant'

$name = Split-Path -Leaf $Archive
$seen = @()
$problems = @()
$zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Archive).ProviderPath)
try {
    foreach ($entry in $zip.Entries) {
        if ($entry.FullName -notmatch '(?:^|/)(?:jni|lib)/([^/]+)/([^/]+\.so)$') { continue }
        $library = "$($Matches[2]) for $($Matches[1])"
        $seen += $library
        $memory = New-Object IO.MemoryStream ([int]$entry.Length)
        $stream = $entry.Open()
        try { $stream.CopyTo($memory) } finally { $stream.Dispose() }
        $count = $pattern.Matches([Text.Encoding]::GetEncoding(28591).GetString($memory.ToArray())).Count
        if ($count) { $problems += "$library holds $count local path(s)" }
    }
} finally { $zip.Dispose() }
foreach ($processor in $Abi) { if ("libgojni.so for $processor" -notin $seen) { $problems += "it has no libgojni.so for $processor" } }
if ($problems) { throw "$name can't be used: $($problems -join '; ')." }
Write-Host "No local paths in the $($seen.Count) native libraries of $name."
