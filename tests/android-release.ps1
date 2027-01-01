# Offline rehearsals of tools\Publish-AndroidRelease.ps1 against a fake Google Play on this PC. The key is made for the run and kept in
# memory, and the repository is a scratch one. Nothing reaches Google.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$script = Join-Path $PSScriptRoot '..\tools\Publish-AndroidRelease.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) "android-release-$([Guid]::NewGuid().ToString('N'))"
$account = 'play-publisher@example-project.iam.gserviceaccount.com'
$rsa = [Security.Cryptography.RSA]::Create(2048)
$request = New-Object Security.Cryptography.X509Certificates.CertificateRequest "CN=$account", $rsa, 'SHA256', ([Security.Cryptography.RSASignaturePadding]::Pkcs1)
$certificate = $request.CreateSelfSigned([DateTimeOffset]::Now.AddDays(-1), [DateTimeOffset]::Now.AddDays(1))

# The fake: just enough of the API to hold tracks, edits and one review, with the faults each scenario asks for.
$play = [hashtable]::Synchronized(@{ Rsa = $rsa; Account = $account; Calls = [Collections.ArrayList]::Synchronized((New-Object Collections.ArrayList)) })
$listener = $null
foreach ($port in 18950..18999) {
    $candidate = New-Object Net.HttpListener
    $candidate.Prefixes.Add("http://127.0.0.1:$port/")
    try { $candidate.Start(); $listener = $candidate; break } catch { $candidate.Close() }
}
if (-not $listener) { throw 'No free port for the fake Play.' }
$server = [PowerShell]::Create().AddScript({
    param($listener, $play, $address)
    function Read-Base64([string]$Text) { $t = $Text.Replace('-', '+').Replace('_', '/'); [Convert]::FromBase64String($t.PadRight([Math]::Ceiling($t.Length / 4) * 4, '=')) }
    while ($listener.IsListening) {
        try { $context = $listener.GetContext() } catch { break }
        $in = $context.Request; $out = $context.Response
        $status = 200; $answer = @{}
        try {
            $memory = New-Object IO.MemoryStream; $in.InputStream.CopyTo($memory)
            $bytes = $memory.ToArray(); $body = [Text.Encoding]::UTF8.GetString($bytes)
            $path = $in.Url.PathAndQuery -replace '^/androidpublisher/v3/applications/com\.natvlabs\.messagelink/', ''
            [void]$play.Calls.Add("$($in.HttpMethod) $path")
            $fail = { param($code, $message, $reason) $status = $code; $answer = @{ error = @{ code = $code; message = $message; details = @(@{ reason = $reason }) } } }
            if ($path -ne '/token' -and $path -ne '/session' -and $in.Headers['Authorization'] -ne 'Bearer fake-token') { throw 'No token.' }
            switch -Regex ("$($in.HttpMethod) $path") {
                '^POST /token$' {
                    $jwt = ([Uri]::UnescapeDataString(($body -split 'assertion=')[1])).Split('.')
                    $claims = [Text.Encoding]::UTF8.GetString((Read-Base64 $jwt[1])) | ConvertFrom-Json
                    $signed = $play.Rsa.VerifyData([Text.Encoding]::ASCII.GetBytes("$($jwt[0]).$($jwt[1])"), (Read-Base64 $jwt[2]), 'SHA256', [Security.Cryptography.RSASignaturePadding]::Pkcs1)
                    if ($play.Fault -eq 'sign-in' -or -not $signed -or $claims.iss -ne $play.Account -or $claims.aud -ne 'https://oauth2.googleapis.com/token' -or
                        $claims.scope -ne 'https://www.googleapis.com/auth/androidpublisher') { $status = 400; $answer = @{ error = 'invalid_grant' } }
                    else { $answer = @{ access_token = 'fake-token' } }
                    break
                }
                '^GET tracks/(.+)/releases$' {
                    $name = $Matches[1]
                    if (-not $play.Tracks.ContainsKey($name)) { . $fail 404 'No such track.'; break }
                    $list = @($play.Tracks[$name] | ForEach-Object { @{ releaseName = "0.1.$($_.code)"; track = $name; releaseLifecycleState = "RELEASE_LIFECYCLE_STATE_$($_.state)"; activeArtifacts = @(@{ versionCode = $_.code }) } })
                    $answer = @{ releases = $list }
                    break
                }
                '^POST edits$' { $play.Edit = @{}; $answer = @{ id = 'e1' }; break }
                '^DELETE edits/e1$' { $play.Edit = $null; $status = 204; break }
                '^POST /upload/androidpublisher/v3/applications/com\.natvlabs\.messagelink/edits/e1/bundles\?uploadType=resumable$' { $out.Headers['Location'] = "$address/session"; break }
                '^PUT /session$' {
                    if ($play.Fault -eq 'upload') { . $fail 503 'Try later.'; break }
                    $hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)).Replace('-', '').ToLower()
                    $answer = @{ versionCode = $play.UploadCode; sha256 = $hash }
                    break
                }
                '^GET edits/e1/bundles$' { $answer = @{ bundles = @(@{ versionCode = 4299; sha256 = '0' * 64 }, @{ versionCode = 4300; sha256 = $play.Hash }) }; break }
                '^GET edits/e1/tracks$' {
                    $answer = @{ tracks = @($play.Tracks.Keys | ForEach-Object { $name = $_
                        @{ track = $name; releases = @($play.Tracks[$name] | ForEach-Object { @{ versionCodes = @("$($_.code)"); status = $(if ($play.Fault -eq 'draft' -and $name -eq 'alpha') { 'draft' } else { 'completed' }); releaseNotes = @(@{ language = 'en-US'; text = 'Notes from internal' }) } }) } }) }
                    break
                }
                '^PUT edits/e1/tracks/(.+)$' { $play.Edit = @{ Track = $Matches[1]; Body = ($body | ConvertFrom-Json) }; $answer = $play.Edit.Body; break }
                '^GET edits/e1/tracks/(.+)$' { $answer = $play.Edit.Body; break }
                '^POST edits/e1:validate$' { if ($play.Fault -eq 'validate') { . $fail 400 'The app needs a declaration.' }; break }
                '^POST edits/e1:commit\?changesInReviewBehavior=ERROR_IF_IN_REVIEW$' {
                    if ($play.Fault -eq 'in review') { . $fail 400 'You already have changes in review.' 'CHANGES_ALREADY_IN_REVIEW'; break }
                    if ($play.Fault -eq 'redirect') { $play.Committed = $play.Edit; $status = 307; $out.Headers['Location'] = "$address/androidpublisher/v3/applications/com.natvlabs.messagelink/$path"; break }
                    if ($play.Fault -eq 'refused') { . $fail 400 'Changes cannot be sent for review automatically.'; break }
                    if ($play.Fault -ne 'lost before') {
                        $play.Tracks[$play.Edit.Track] = @(@{ code = [int]$play.Edit.Body.releases[0].versionCodes[0]; state = $(if ($play.Edit.Track -eq 'alpha') { 'IN_REVIEW' } else { 'PUBLISHED' }) })
                    }
                    $play.Committed = $play.Edit
                    if ($play.Fault -like 'lost*') { . $fail 503 'Backend error.' }
                    break
                }
                default { throw "Unexpected request: $_" }
            }
        }
        catch { $status = 500; $answer = @{ error = @{ message = "FAKE: $($_.Exception.Message)" } } }
        $out.StatusCode = $status
        if ($status -ne 204) { $data = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $answer -Depth 12)); $out.OutputStream.Write($data, 0, $data.Length) }
        $out.Close()
    }
}).AddArgument($listener).AddArgument($play).AddArgument("http://127.0.0.1:$port")

function Invoke-Git { $answer = & git -C $repository -c user.name=Test -c user.email=test@example.com @args; if ($LASTEXITCODE -ne 0) { throw "git $args failed." }; $answer }
function Write-Record([hashtable]$Change = @{}) {
    $record = @{ versionCode = 4300; commit = $commit; clean = $true; sha256 = $hash }
    foreach ($name in $Change.Keys) { $record[$name] = $Change[$name] }
    [IO.File]::WriteAllText("$bundle.json", ($record | ConvertTo-Json))
}

# A bundle with the given text in both Tailscale node libraries. Returns its checksum.
function Write-Bundle([string]$Path, [string]$Text) {
    $zip = [IO.Compression.ZipFile]::Open($Path, 'Create')
    try {
        foreach ($abi in 'arm64-v8a', 'x86_64') {
            $writer = New-Object IO.StreamWriter $zip.CreateEntry("base/lib/$abi/libgojni.so").Open()
            try { $writer.Write($Text) } finally { $writer.Dispose() }
        }
    } finally { $zip.Dispose() }
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLower()
}

# Runs the script once from a fresh fake, and checks its exit code, what it said and whether it published.
$script:failures = 0
function Test-Run([string]$Name, [hashtable]$Arguments, [int]$Exit, [string]$Says, [bool]$Commits = $false, [hashtable]$Tracks = @{}, [string]$Fault = '', [int]$UploadCode = 4300, [string]$HeldHash = $hash) {
    $play.Tracks = @{ internal = @(@{ code = 4261; state = 'PUBLISHED' }); alpha = @(@{ code = 4224; state = 'PUBLISHED' }) }
    foreach ($track in $Tracks.Keys) { if ($null -eq $Tracks[$track]) { $play.Tracks.Remove($track) } else { $play.Tracks[$track] = $Tracks[$track] } }
    $play.Fault = $Fault; $play.UploadCode = $UploadCode; $play.Hash = $HeldHash; $play.Edit = $null; $play.Committed = $null; $play.Calls.Clear()
    $said = (& $script @Arguments -TestServer "http://127.0.0.1:$port" -TestCertificate $certificate -Repository $repository 3>&1 | Out-String).Trim()
    $code = $LASTEXITCODE
    $commits = @($play.Calls | Where-Object { $_ -like '*:commit*' }).Count
    $wrong = @()
    if ($code -ne $Exit) { $wrong += "exit $code, not $Exit" }
    if ($said -notlike "*$Says*") { $wrong += "did not say '$Says'" }
    if ($commits -ne [int]$Commits) { $wrong += "$commits commits, not $([int]$Commits)" }
    if ($said -match 'FAKE:|fake-token') { $wrong += 'unexpected request, or a token shown' }
    # An edit is always thrown away, unless a commit used it up or may have.
    if ($play.Edit -and -not $play.Committed) { $wrong += 'left an edit open' }
    if ($wrong) { $script:failures++; Write-Host "FAIL $Name`: $($wrong -join '; ')`n$said`n$($play.Calls -join "`n")" } else { Write-Host "ok   $Name" }
}

try {
    [void]$server.BeginInvoke()
    $repository = Join-Path $root 'work'
    & git init --quiet --bare -b main (Join-Path $root 'origin.git')
    & git init --quiet -b main $repository
    [void](Invoke-Git remote add origin (Join-Path $root 'origin.git'))
    [void](Invoke-Git commit --quiet --allow-empty -m one)
    [void](Invoke-Git push --quiet origin main)
    $commit = Invoke-Git rev-parse HEAD
    [void](Invoke-Git commit --quiet --allow-empty -m two)
    $unmerged = Invoke-Git rev-parse HEAD

    $bundle = Join-Path $root 'app-release.aab'
    $hash = Write-Bundle $bundle 'built from relative modules'
    $notes = Join-Path $root 'notes.txt'
    [IO.File]::WriteAllText($notes, "Faster search.`r`nFixes.`r`n")
    Write-Record
    $upload = @{ Bundle = $bundle; Sha256 = $hash; Notes = $notes }
    $send = $upload + @{ Submit = $true }
    $promote = @{ Promote = 4300; Sha256 = $hash }
    $sendAlpha = $promote + @{ Submit = $true }
    $internal = @{ internal = @(@{ code = 4300; state = 'PUBLISHED' }) }

    Test-Run 'status reads and opens no edit' @{} 0 'Closed testing (Alpha): 0.1.4224 (version code 4224), published'
    if ($play.Calls -match ' edits') { $script:failures++; Write-Host 'FAIL status opened an edit' }
    Test-Run 'no access is not shown as an empty app' @{} 1 'lists no releases' -Tracks @{ internal = $null; alpha = $null }
    Test-Run 'refused sign-in' @{} 1 'refused the sign-in' -Fault 'sign-in'

    Test-Run 'upload rehearsal publishes nothing' $upload 0 'This was a rehearsal'
    Test-Run 'upload goes to internal testing' $send 0 '0.1.4300 is available on Internal testing' $true
    $sent = $play.Committed
    if ($sent.Track -ne 'internal' -or $sent.Body.releases[0].releaseNotes[0].text -cne "Faster search.`nFixes." -or $sent.Body.releases[0].releaseNotes[0].language -ne 'en-US') { $script:failures++; Write-Host 'FAIL upload sent the wrong release' }
    Test-Run 'internal track named qa' $send 0 'is available on Internal testing' $true -Tracks @{ internal = $null; qa = @(@{ code = 4261; state = 'PUBLISHED' }) }
    if ($play.Committed.Track -ne 'qa') { $script:failures++; Write-Host 'FAIL wrong internal track' }
    Test-Run 'upload again changes nothing' $send 0 'already has 4300' -Tracks $internal
    Test-Run 'upload of another build of the same version' $send 1 'is not the bundle with this checksum' -Tracks $internal -HeldHash ('d' * 64)
    Test-Run 'older than internal' $send 1 'already has 4400' -Tracks @{ internal = @(@{ code = 4400; state = 'PUBLISHED' }) }
    Test-Run 'Google reads another version' $send 1 'is not the bundle with this checksum' -UploadCode 4301
    Test-Run 'failed upload' $send 1 'Try later' -Fault 'upload'
    Test-Run 'failed validation' $send 1 'needs a declaration' -Fault 'validate'
    Test-Run 'unsent changes in Play Console' $send 3 'has to be settled first' -Tracks @{ production = @(@{ code = 4200; state = 'NOT_SENT_FOR_REVIEW' }) }
    Test-Run 'internal while Alpha is in review, Google allows' $send 0 'is available on Internal testing' $true -Tracks @{ alpha = @(@{ code = 4224; state = 'IN_REVIEW' }) }
    Test-Run 'internal while Alpha is in review, Google refuses' $send 3 'Another change is in review' $true -Tracks @{ alpha = @(@{ code = 4224; state = 'IN_REVIEW' }) } -Fault 'in review'
    Test-Run 'commit refused' $send 3 'cannot be sent for review automatically' $true -Fault 'refused'
    Test-Run 'commit redirected' $send 2 "Don't send it again" $true -Fault 'redirect'
    Test-Run 'answer lost after publishing' $send 0 'is available on Internal testing' $true -Fault 'lost after'
    Test-Run 'answer lost, nothing shown' $send 2 "Don't send it again" $true -Fault 'lost before'

    Test-Run 'wrong checksum' @{ Bundle = $bundle; Sha256 = 'f' * 64; Notes = $notes; Submit = $true } 1 'does not match -Sha256'
    Write-Record @{ clean = $false }; Test-Run 'uncommitted build' $send 1 'uncommitted changes'
    Write-Record @{ commit = $unmerged }; Test-Run 'commit not on main' $send 1 'is not on main'
    Write-Record @{ sha256 = 'e' * 64 }; Test-Run 'record of another build' $send 1 'does not match its build record'
    Remove-Item -LiteralPath "$bundle.json"; Test-Run 'no build record' $send 1 'No build record'
    $leaky = Join-Path $root 'leaky.aab'
    $leakyHash = Write-Bundle $leaky "`n=>`tC:\sample\checkout\door`t(devel)`t`n"
    Write-Record @{ sha256 = $leakyHash }; Move-Item -LiteralPath "$bundle.json" -Destination "$leaky.json"
    Test-Run 'bundle that holds a local path' @{ Bundle = $leaky; Sha256 = $leakyHash; Notes = $notes; Submit = $true } 1 'holds 1 local path'
    if ($play.Calls.Count) { $script:failures++; Write-Host 'FAIL a bundle with a local path reached Google' }
    Write-Record
    [IO.File]::WriteAllText($notes, 'x' * 501); Test-Run 'notes too long' $send 1 'These have 501'

    Test-Run 'promotion rehearsal publishes nothing' $promote 0 'This was a rehearsal' -Tracks $internal
    Test-Run 'promotion goes to Alpha for review' $sendAlpha 0 'is in review' $true -Tracks $internal
    $sent = $play.Committed
    if ($sent.Track -ne 'alpha' -or $sent.Body.releases[0].releaseNotes[0].text -ne 'Notes from internal' -or $play.Calls -match 'upload') { $script:failures++; Write-Host 'FAIL promotion sent the wrong release' }
    Test-Run 'promotion of a build not on internal' $sendAlpha 1 'is not published on internal testing'
    Test-Run 'promotion while Alpha is in review' $sendAlpha 3 'has to be settled first' -Tracks ($internal + @{ alpha = @(@{ code = 4224; state = 'IN_REVIEW' }) })
    Test-Run 'promotion of another bundle' (@{ Promote = 4300; Sha256 = 'f' * 64; Submit = $true }) 1 'is not the bundle with this checksum' -Tracks $internal
    Test-Run 'Alpha holds a draft' $sendAlpha 1 'has a release that is draft' -Tracks $internal -Fault 'draft'
    $both = $internal + @{ alpha = @(@{ code = 4300; state = 'IN_REVIEW' }) }
    Test-Run 'promoted again' $sendAlpha 0 'already has 4300' -Tracks $both
    Test-Run 'promoted again with another checksum' (@{ Promote = 4300; Sha256 = 'f' * 64; Submit = $true }) 1 'is not the bundle with this checksum' -Tracks $both
}
finally {
    $listener.Close()
    $server.Dispose(); $certificate.Dispose(); $rsa.Dispose()
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
if ($script:failures) { throw "$script:failures checks failed." }
Write-Host 'PASS Android releases go only where they were approved to, once.'
