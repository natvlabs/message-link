# Checks tools\Test-AndroidPaths.ps1 on made-up archives. Every path in them is invented, and nothing is built.
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot '..\tools\Test-AndroidPaths.ps1'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$root = Join-Path ([IO.Path]::GetTempPath()) "android-paths-$([Guid]::NewGuid().ToString('N'))"
$latin1 = [Text.Encoding]::GetEncoding(28591)
$clean = "dep`tmessagelink.local/door`tv0.0.0`n=>`t../../door`t(devel)`t`ndep`texample.com/a`tv1.2.0`n=>`texample.com/fork/a`tv1.2.1`th1:abc=`n"

# Writes an archive of the given entries: a name and the text its bytes hold.
function New-Archive([string]$Name, [Collections.IDictionary]$Entries) {
    $path = Join-Path $root $Name
    $zip = [IO.Compression.ZipFile]::Open($path, 'Create')
    try {
        foreach ($entry in $Entries.Keys) {
            $stream = $zip.CreateEntry($entry).Open()
            try { $bytes = $latin1.GetBytes("$([char]0)ELF$($Entries[$entry])$([char]0)"); $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
    $path
}

$script:failures = 0
# An empty $Says expects a pass. Whatever the script says must never repeat the path it found.
function Test-Archive([string]$Name, [string]$Archive, [string]$Says = '', [hashtable]$More = @{}) {
    $said = ''
    try { & $script -Archive $Archive @More 6>$null } catch { $said = $_.Exception.Message }
    $wrong = @()
    if (-not $Says -and $said) { $wrong += "refused: $said" }
    if ($Says -and $said -notlike "*$Says*") { $wrong += "did not say '$Says' but '$said'" }
    if ($said -match 'sample|checkout|[\\]') { $wrong += 'repeated the path' }
    if ($wrong) { $script:failures++; Write-Host "FAIL $Name`: $($wrong -join '; ')" } else { Write-Host "ok   $Name" }
}
# A bundle whose x86_64 library holds the text, beside a clean arm64 one.
$script:made = 0
function Test-Text([string]$Name, [string]$Text, [string]$Says = '') {
    $script:made++
    Test-Archive $Name (New-Archive "$script:made.aab" ([ordered]@{ 'base/lib/arm64-v8a/libgojni.so' = $clean; 'base/lib/x86_64/libgojni.so' = $clean + $Text })) $Says
}

try {
    New-Item -ItemType Directory -Force $root | Out-Null
    $leak = "dep`tmessagelink.local/door`tv0.0.0`n=>`tC:\Users\sample\checkout\door`t(devel)`t`n"
    $found = 'libgojni.so for x86_64 holds 1 local path'
    Test-Text 'relative and versioned replacements pass' ''
    Test-Text 'Windows replacement' $leak $found
    Test-Text 'replacement with forward slashes' $leak.Replace('\', '/') $found
    Test-Text 'replacement at the root of a drive' "`n=>`tE:\door`t(devel)`t`n" $found
    Test-Text 'replacement on a network share' "`n=>`t\\sample\checkout\door`t(devel)`t`n" $found
    Test-Text 'replacement on Linux' "`n=>`t/home/sample/checkout/door`t(devel)`t`n" $found
    Test-Text 'relative replacement that names outer folders' "`n=>`t../../sample/checkout/door`t(devel)`t`n" $found
    Test-Text 'each path is counted once' ($leak + $leak) 'libgojni.so for x86_64 holds 2 local path'
    Test-Text 'source path outside the build information' "$([char]0)D:\sample checkout\android\door.go" $found
    Test-Text 'source path with forward slashes' "$([char]0)d:/sample/android/door.go" $found
    Test-Text 'source path with doubled backslashes' "$([char]0)D:\\sample\\android\\door.go" $found
    Test-Text 'web addresses, formats and trimmed source paths pass' 'see https://example.com/a/b %s://example.com/a/b example.com/a@v1.2.0/a.go C: D:\ =>'
    Test-Text 'machine code that looks like a replacement passes' "=>`t$([char]200)$([char]3)"

    $both = [ordered]@{ 'jni/arm64-v8a/libgojni.so' = $clean; 'jni/x86_64/libgojni.so' = $clean }
    Test-Archive 'Android library' (New-Archive 'clean.aar' $both)
    Test-Archive 'another library in the app' (New-Archive 'other.apk' ([ordered]@{ 'lib/arm64-v8a/libgojni.so' = $clean; 'lib/x86_64/libgojni.so' = $clean; 'lib/x86_64/libother.so' = $leak })) 'libother.so for x86_64 holds 1 local path'
    $phone = New-Archive 'phone.apk' ([ordered]@{ 'lib/arm64-v8a/libgojni.so' = $clean })
    Test-Archive 'a missing processor is not a pass' $phone 'no libgojni.so for x86_64'
    Test-Archive 'phone build' $phone '' @{ Abi = 'arm64-v8a' }
    Test-Archive 'no library is not a pass' (New-Archive 'empty.aab' ([ordered]@{ 'base/manifest.xml' = '' })) 'no libgojni.so for arm64-v8a'
}
finally { if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force } }
if ($script:failures) { throw "$script:failures checks failed." }
Write-Host 'PASS Android libraries with local paths are refused, without repeating the paths.'
