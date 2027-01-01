# Uploads a finished Android bundle to Google Play's internal testing, or promotes one from there to closed testing (Alpha).
# docs/release.md, "Google Play", has the setup, the order of the steps and what each needs approval for.
#
#   What each track holds, read only:
#     powershell -NoProfile -File tools\Publish-AndroidRelease.ps1
#   Rehearse an upload. Google checks it in an edit that is then thrown away, so nothing is published:
#     powershell -NoProfile -File tools\Publish-AndroidRelease.ps1 -Bundle <aab> -Sha256 <hash> -Notes <text file>
#   Rehearse a promotion the same way:
#     powershell -NoProfile -File tools\Publish-AndroidRelease.ps1 -Promote <version code> -Sha256 <hash>
#   Do it: the same command with -Submit.
#
# Exit codes: 0 read, rehearsed, published or in review; 1 stopped, nothing published; 2 sent but not confirmed; 3 needs a person.
# It cannot reach open testing or production, never cancels a review and never sends a commit twice.
[CmdletBinding(DefaultParameterSetName = 'Status')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Upload')][string]$Bundle,
    # What's new, as UTF-8 text of at most 500 characters. A promotion keeps the notes of the internal release.
    [Parameter(Mandatory, ParameterSetName = 'Upload')][string]$Notes,
    [Parameter(Mandatory, ParameterSetName = 'Promote')][ValidateRange(1, 2100000000)][int]$Promote,
    # The checksum that was approved: ties the command to one exact bundle.
    [Parameter(Mandatory, ParameterSetName = 'Upload')][Parameter(Mandatory, ParameterSetName = 'Promote')]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$Sha256,
    [Parameter(ParameterSetName = 'Upload')][Parameter(ParameterSetName = 'Promote')][switch]$Submit,
    # For tests/android-release.ps1: a fake Play on this PC, a key made for the run, and a scratch repository.
    [string]$TestServer,
    [Security.Cryptography.X509Certificates.X509Certificate2]$TestCertificate,
    [string]$Repository
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
if (-not $Repository) { $Repository = Split-Path $PSScriptRoot }
$package = 'com.natvlabs.messagelink'
$keyName = 'Message Link Play publishing'
$api = 'https://androidpublisher.googleapis.com'
$tokens = 'https://oauth2.googleapis.com/token'
if ($TestServer) {
    if ($TestServer -notmatch '^http://127\.0\.0\.1:\d+$' -or -not $TestCertificate) { throw '-TestServer takes http://127.0.0.1:<port> and a -TestCertificate.' }
    $api = $TestServer
    $tokens = "$TestServer/token"
}
elseif ($TestCertificate) { throw '-TestCertificate is only for -TestServer.' }

# An answer from Google that refuses the request, as opposed to one that never arrived.
class PlayRefusal : Exception {
    [int]$Status
    [string]$Reason
    PlayRefusal([int]$status, [string]$reason, [string]$message) : base($message) { $this.Status = $status; $this.Reason = $reason }
}

# Redirects are never followed: that would send a request, even a commit, a second time.
$handler = New-Object Net.Http.HttpClientHandler
$handler.AllowAutoRedirect = $false
$client = New-Object Net.Http.HttpClient $handler
$client.Timeout = [TimeSpan]::FromMinutes(10)

function Send-Play([string]$Method, [string]$Address, $Content = $null, [hashtable]$Headers = @{}) {
    $request = New-Object Net.Http.HttpRequestMessage (New-Object Net.Http.HttpMethod $Method), $Address
    foreach ($name in $Headers.Keys) { $request.Headers.Add($name, [string]$Headers[$name]) }
    # Google wants a length even on an empty POST.
    if ($null -eq $Content -and $Method -ne 'GET') { $Content = New-Object Net.Http.ByteArrayContent (, [byte[]]@()) }
    $request.Content = $Content
    $reply = $client.SendAsync($request).GetAwaiter().GetResult()
    $text = $reply.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if (-not $reply.IsSuccessStatusCode) {
        # Google's own words only: the rest of an unreadable answer is never shown.
        $why = try { ($text | ConvertFrom-Json).error } catch { $null }
        $message = if ($why -is [string]) { $why } else { ("$($why.message)" -replace '\s+', ' ').Trim() }
        if ($message.Length -gt 400) { $message = $message.Substring(0, 400) + '...' }
        $reason = [string]@($why.details | Where-Object { $_.reason })[0].reason
        throw [PlayRefusal]::new([int]$reply.StatusCode, $reason, "HTTP $([int]$reply.StatusCode) $message".Trim())
    }
    [pscustomobject]@{
        Location = $reply.Headers.Location
        Body     = if ($text) { try { $text | ConvertFrom-Json } catch { throw "Google's answer could not be read." } }
    }
}

function Invoke-Play([string]$Method, [string]$Path, $Body = $null) {
    $content = if ($null -ne $Body) {
        New-Object Net.Http.StringContent (ConvertTo-Json -InputObject $Body -Depth 10 -Compress), ([Text.Encoding]::UTF8), 'application/json'
    }
    (Send-Play $Method "$api/androidpublisher/v3/applications/$package/$Path" $content).Body
}

# Signs in as the service account with the key kept in this PC's certificate store. The key cannot be exported, so there is no secret
# file: Google holds only its public half. The certificate's subject names the account.
function Connect-Play {
    $keys = if ($TestCertificate) { @($TestCertificate) } else {
        @(Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.FriendlyName -eq $keyName -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) })
    }
    if ($keys.Count -ne 1) { throw "Found $($keys.Count) current '$keyName' certificates; exactly one is needed (docs/release.md, `"Google Play`")." }
    $account = $keys[0].GetNameInfo('SimpleName', $false)
    if ($account -notmatch '^[a-z0-9-]+@[a-z0-9-]+\.iam\.gserviceaccount\.com$') { throw "The '$keyName' certificate does not name a service account." }
    $encode = { param([byte[]]$Bytes) [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') }
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $claims = @{ iss = $account; scope = 'https://www.googleapis.com/auth/androidpublisher'; aud = 'https://oauth2.googleapis.com/token'; iat = $now; exp = $now + 3600 }
    $unsigned = (& $encode ([Text.Encoding]::UTF8.GetBytes('{"alg":"RS256","typ":"JWT"}'))) + '.' + (& $encode ([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json $claims -Compress))))
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($keys[0])
    try { $signature = $key.SignData([Text.Encoding]::ASCII.GetBytes($unsigned), 'SHA256', [Security.Cryptography.RSASignaturePadding]::Pkcs1) }
    finally { $key.Dispose() }
    $form = New-Object 'Collections.Generic.Dictionary[string,string]'
    $form['grant_type'] = 'urn:ietf:params:oauth:grant-type:jwt-bearer'
    $form['assertion'] = "$unsigned.$(& $encode $signature)"
    try { $token = (Send-Play POST $tokens (New-Object Net.Http.FormUrlEncodedContent $form)).Body.access_token }
    catch [PlayRefusal] { throw "Google refused the sign-in ($($_.Exception.Message)). The key may be missing from the service account, or expired." }
    if (-not $token) { throw 'Google gave no sign-in token.' }
    $client.DefaultRequestHeaders.Authorization = New-Object Net.Http.Headers.AuthenticationHeaderValue 'Bearer', $token
}

# Google's guide calls the internal track "qa" and its tools "internal". Whichever one answers is used.
$tracks = [ordered]@{ 'Internal testing' = 'internal', 'qa'; 'Closed testing (Alpha)' = , 'alpha'; 'Open testing' = , 'beta'; 'Production' = , 'production' }

# An edit is a private draft of the app. Nothing in it exists for anyone until it is committed.
function Open-Edit {
    $id = (Invoke-Play POST edits @{}).id
    if (-not $id) { throw 'Google did not say which edit it opened.' }
    $id
}

function Confirm-Held($Held) {
    if ([int]$Held.versionCode -ne $code -or $Held.sha256 -ne $Sha256) { throw "Google's copy of $code is not the bundle with this checksum." }
}

function Get-Held { (Invoke-Play GET "edits/$edit/bundles").bundles | Where-Object { [int]$_.versionCode -eq $code } }

# Every release Google lists, on every track, with where each stands: published, in review, not sent and so on.
function Get-Releases {
    foreach ($title in $tracks.Keys) {
        foreach ($name in $tracks[$title]) {
            # A track that was never used may not exist.
            $found = try { @((Invoke-Play GET "tracks/$name/releases").releases | Where-Object { $_ }) } catch [PlayRefusal] { if ($_.Exception.Status -ne 404) { throw }; @() }
            if (-not $found) { continue }
            foreach ($release in $found) {
                [pscustomobject]@{
                    Title = $title; Name = $release.releaseName
                    Codes = @($release.activeArtifacts | ForEach-Object { [int]$_.versionCode })
                    State = "$($release.releaseLifecycleState)" -replace '^RELEASE_LIFECYCLE_STATE_'
                }
            }
            break
        }
    }
}

function Show-Releases($Releases) {
    foreach ($title in $tracks.Keys) {
        $here = @($Releases | Where-Object { $_.Title -eq $title })
        if (-not $here) { "${title}: nothing" }
        foreach ($release in $here) { "${title}: $($release.Name) (version code $($release.Codes -join ', ')), $($release.State.ToLower().Replace('_', ' '))" }
    }
}

function Get-GitLine { $answer = & git -C $Repository @args; if ($LASTEXITCODE -ne 0) { throw "git $($args[0]) failed." }; $answer }

# The bundle's version code, once the record Build.ps1 -Play wrote beside it shows a clean build of a commit on main.
function Confirm-Bundle($File) {
    $record = "$Bundle.json"
    if (-not (Test-Path -LiteralPath $record)) { throw "No build record ($(Split-Path $record -Leaf)) beside the bundle. Build it with android\Build.ps1 -Play." }
    $built = Get-Content -LiteralPath $record -Raw | ConvertFrom-Json
    $hasher = [Security.Cryptography.SHA256]::Create()
    $hash = [BitConverter]::ToString($hasher.ComputeHash($File)).Replace('-', '')
    $File.Position = 0
    if ($hash -ne $Sha256) { throw 'The bundle does not match -Sha256.' }
    if ($hash -ne $built.sha256) { throw 'The bundle does not match its build record.' }
    if ($built.clean -isnot [bool] -or -not $built.clean) { throw 'The bundle was built with uncommitted changes, or the source moved during the build.' }
    if ($built.commit -notmatch '^[0-9a-f]{40}$' -or [int]$built.versionCode -lt 1) { throw 'The build record has no commit or version code.' }
    & (Join-Path $PSScriptRoot 'Test-AndroidPaths.ps1') -Archive $Bundle
    Get-GitLine fetch --quiet --no-write-fetch-head origin '+refs/heads/main:refs/remotes/origin/main'
    & git -C $Repository merge-base --is-ancestor $built.commit refs/remotes/origin/main
    if ($LASTEXITCODE -ne 0) { throw "The bundle's commit $($built.commit) is not on main." }
    [int]$built.versionCode
}

$file = $null
$edit = $null
try {
    if ($Bundle) {
        # Held open until the end: nothing can replace the file between the check and the upload.
        $Bundle = (Resolve-Path -LiteralPath $Bundle).ProviderPath
        $file = [IO.File]::Open($Bundle, 'Open', 'Read', 'Read')
        $code = Confirm-Bundle $file
        $text = ([IO.File]::ReadAllText((Resolve-Path -LiteralPath $Notes).ProviderPath, (New-Object Text.UTF8Encoding $false, $true)) -replace "`r`n", "`n").Trim()
        if (-not $text -or $text.Length -gt 500) { throw "The notes must have 1 to 500 characters. These have $($text.Length)." }
        $target = 'Internal testing'
    }
    else { $code = $Promote; $target = 'Closed testing (Alpha)' }

    Connect-Play
    $releases = @(Get-Releases)
    if (-not $releases) { throw "Google lists no releases of $package. The service account may have no access to the app in Play Console." }
    Show-Releases $releases
    if ($PSCmdlet.ParameterSetName -eq 'Status') { exit 0 }

    $there = $releases | Where-Object { $_.Title -eq $target -and $code -in $_.Codes } | Select-Object -First 1
    if ($there -and $there.State -in 'PUBLISHED', 'IN_REVIEW') {
        $edit = Open-Edit
        Confirm-Held (Get-Held)
        "$target already has $code, $($there.State.ToLower().Replace('_', ' ')). Nothing was changed."
        exit 0
    }
    # A commit also sends whatever waits unsent in Play Console, and only a person can decide about these.
    $waiting = @($releases | Where-Object { $_.State -in 'NOT_SENT_FOR_REVIEW', 'APPROVED_NOT_PUBLISHED', 'NOT_APPROVED' })
    # Internal testing needs no review of its own, so there Google decides whether another track's review is in the way.
    if ($Promote) { $waiting += @($releases | Where-Object { $_.State -in 'IN_REVIEW', 'QUEUED' }) }
    if ($waiting) { "Another release has to be settled first ($(($waiting | ForEach-Object { "$($_.Title) $($_.Name)" }) -join '; ')). Nothing was changed."; exit 3 }
    $newest = ($releases | Where-Object { $_.Title -eq $target } | ForEach-Object Codes | Measure-Object -Maximum).Maximum
    if ($code -le $newest) { throw "$target already has $newest, which is not older than $code." }
    if ($Promote -and -not ($releases | Where-Object { $_.Title -eq 'Internal testing' -and $_.State -eq 'PUBLISHED' -and $code -in $_.Codes })) {
        throw "$code is not published on internal testing, so it can't be promoted."
    }

    $edit = Open-Edit
    if ($Bundle) {
        "Uploading $([Math]::Round($file.Length / 1MB, 1)) MB."
        $start = Send-Play POST "$api/upload/androidpublisher/v3/applications/$package/edits/$edit/bundles?uploadType=resumable" -Headers @{
            'X-Upload-Content-Type' = 'application/octet-stream'; 'X-Upload-Content-Length' = $file.Length }
        $session = [Uri]$start.Location
        if (-not $session -or (-not $TestServer -and ($session.Scheme -ne 'https' -or -not $session.Host.EndsWith('.googleapis.com')))) { throw 'Google gave no usable upload address.' }
        $content = New-Object Net.Http.StreamContent $file
        $content.Headers.ContentType = 'application/octet-stream'
        Confirm-Held (Send-Play PUT $session.AbsoluteUri $content).Body
    }
    else { Confirm-Held (Get-Held) }

    $all = @((Invoke-Play GET "edits/$edit/tracks").tracks)
    $find = { param([string]$Title) $all | Where-Object { $_.track -cin $tracks[$Title] } | Select-Object -First 1 }
    $track = & $find $target
    if (-not $track) { throw "The app has no track for $target." }
    $unfinished = @($track.releases | Where-Object { $_ -and $_.status -ne 'completed' })
    if ($unfinished) { throw "$target has a release that is $($unfinished[0].status). Finish or discard it in Play Console first." }
    if ($Promote) {
        $source = (& $find 'Internal testing').releases | Where-Object { "$code" -in $_.versionCodes } | Select-Object -First 1
        $releaseNotes = @($source.releaseNotes | Where-Object { $_ })
    }
    else { $releaseNotes = @(@{ language = 'en-US'; text = $text }) }
    $release = @{ name = "0.1.$code"; versionCodes = @("$code"); status = 'completed'; releaseNotes = $releaseNotes }
    [void](Invoke-Play PUT "edits/$edit/tracks/$($track.track)" @{ track = $track.track; releases = @($release) })
    $kept = @((Invoke-Play GET "edits/$edit/tracks/$($track.track)").releases)
    if ($kept.Count -ne 1 -or $kept[0].status -ne 'completed' -or (@($kept[0].versionCodes) -join ',') -ne "$code" -or
        ((@($kept[0].releaseNotes | ForEach-Object text) -join "`n") -cne (@($releaseNotes | ForEach-Object { $_.text }) -join "`n"))) { throw 'Google kept something different from what was sent.' }
    [void](Invoke-Play POST "edits/${edit}:validate")
    "Google accepted 0.1.$code for $target, sha256 $($Sha256.ToLower())."
    if (-not $Submit) { 'This was a rehearsal: nothing was published. Add -Submit to publish it.'; exit 0 }

    # Sent once. ERROR_IF_IN_REVIEW matters: without it Google cancels a review that is under way.
    $lost = $null
    try { [void](Invoke-Play POST "edits/${edit}:commit?changesInReviewBehavior=ERROR_IF_IN_REVIEW") }
    catch {
        $problem = $_.Exception.GetBaseException()
        # Only a clear refusal proves that nothing happened. Anything else leaves it open.
        if ($problem -is [PlayRefusal] -and $problem.Status -in 400..499 -and $problem.Status -ne 408) {
            if ($problem.Reason -eq 'CHANGES_ALREADY_IN_REVIEW') { 'Another change is in review, and Google takes no new one until that finishes. Nothing was published.'; exit 3 }
            "Google refused to publish it: $($problem.Message) Nothing was published."
            exit 3
        }
        $lost = $problem.Message
    }
    # From here the edit is either gone or its fate is unknown, so it is left alone.
    $edit = $null
    for ($try = 1; $try -le 10; $try++) {
        Start-Sleep -Milliseconds $(if ($TestServer) { 50 } else { 15000 })
        try { $there = Get-Releases | Where-Object { $_.Title -eq $target -and $code -in $_.Codes } | Select-Object -First 1 } catch { continue }
        if ($there.State -eq 'PUBLISHED') { "0.1.$code is available on $target."; exit 0 }
        if ($there.State -in 'IN_REVIEW', 'QUEUED') { "0.1.$code was sent to $target and is in review. Google publishes it once approved, unless managed publishing is on."; exit 0 }
        if ($there.State -in 'NOT_SENT_FOR_REVIEW', 'APPROVED_NOT_PUBLISHED', 'NOT_APPROVED') { "0.1.$code reached $target but waits in Play Console: $($there.State.ToLower().Replace('_', ' '))."; exit 3 }
    }
    "0.1.$code was sent to $target, but Google hasn't shown it yet$(if ($lost) { " ($lost)" }). Don't send it again. Run this without arguments to check."
    exit 2
}
catch {
    "Stopped: $($_.Exception.GetBaseException().Message) Nothing was published."
    exit 1
}
finally {
    if ($edit) { try { [void](Invoke-Play DELETE "edits/$edit") } catch { Write-Warning 'The unused edit could not be deleted. It publishes nothing and expires by itself.' } }
    $client.Dispose()
    if ($file) { $file.Dispose() }
}
