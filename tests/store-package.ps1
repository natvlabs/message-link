# Offline check of the crash report in tools\StorePackage\Inside-Sandbox.ps1, on invented Windows events. Only that one
# function is loaded, never the script around it, which installs and starts the package. Get-WinEvent is shadowed, so
# this PC's own event log is never read.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$errors = $null
$script = [Management.Automation.Language.Parser]::ParseFile("$PSScriptRoot/../tools/StorePackage/Inside-Sandbox.ps1", [ref]$null, [ref]$errors)
if ($errors) { throw "Inside-Sandbox.ps1 does not parse: $errors" }
$function = $script.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Save-Crashes' }, $true)
if (!$function) { throw 'Inside-Sandbox.ps1 has no Save-Crashes.' }
. ([scriptblock]::Create($function.Extent.Text))

$began = Get-Date
function New-InventedEvent([string]$provider, [int]$id, [string]$message, [int]$seconds = 5) {
    [pscustomobject]@{ TimeCreated = $began.AddSeconds($seconds); ProviderName = $provider; Id = $id; Message = $message }
}
function Get-WinEvent($FilterHashtable, $ErrorAction) {
    if ($FilterHashtable.LogName -ne 'Application') { throw "Unexpected log: $($FilterHashtable.LogName)" }
    $events | Where-Object { $_.TimeCreated -ge $FilterHashtable.StartTime }
}
function Step([string]$text) { $steps.Add($text) }
function Fail([string]$text) { $failures.Add($text) }

$app = New-InventedEvent 'Application Error' 1000 "Faulting application name: MessageLink.exe, version: 0.0.0.0`r`nFaulting module name: invented-app.dll"
$server = New-InventedEvent '.NET Runtime' 1026 "Application: MessageLinkServer.exe`r`nDescription: The process was terminated due to an unhandled exception. invented-server-stack"
$report = New-InventedEvent 'Windows Error Reporting' 1001 "Event Name: APPCRASH`r`nP1: MessageLink.exe`r`nP4: invented-report.dll"
$scenarios = @(
    @{ Name = 'app crash'; Events = @($app); Saved = @('invented-app.dll') }
    @{ Name = 'server crash'; Events = @($server); Saved = @('invented-server-stack') }
    @{ Name = 'error report'; Events = @($report); Saved = @('invented-report.dll') }
    @{ Name = 'app and server crash'; Events = @($app, $server); Saved = @('invented-app.dll', 'invented-server-stack') }
    @{ Name = 'no events'; Events = @(); Saved = @() }
    @{ Name = 'another program'; Events = @(New-InventedEvent 'Application Error' 1000 'Faulting application name: Invented.exe'); Saved = @() }
    @{ Name = 'not a crash'; Events = @(New-InventedEvent 'Invented Installer' 1 'Installed MessageLink.exe'); Saved = @() }
    @{ Name = 'before the run'; Events = @(New-InventedEvent 'Application Error' 1000 'Faulting application name: MessageLink.exe' -5); Saved = @() }
)

$results = Join-Path ([IO.Path]::GetTempPath()) ('store-package-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $results | Out-Null
try {
    $wrong = foreach ($scenario in $scenarios) {
        $name = $scenario.Name
        $events = $scenario.Events
        $steps = [Collections.Generic.List[string]]::new()
        $failures = [Collections.Generic.List[string]]::new()
        $file = Join-Path $results "$name.txt"
        Save-Crashes $began "$name.txt" $name
        $count = $scenario.Saved.Count
        $said = ($failures + $steps) -join '; '
        $expected = if ($count) { "${name}: Windows recorded $count crash event(s) ($name.txt)" } else { "${name}: no crash events" }
        if ($said -ne $expected -or $failures.Count -ne [Math]::Min($count, 1)) { "expected '$expected', got '$said'"; continue }
        if ((Test-Path -LiteralPath $file) -ne ($count -gt 0)) { "${name}: wrong saved file"; continue }
        foreach ($detail in $scenario.Saved) {
            if (!(Get-Content -LiteralPath $file -Raw).Contains($detail)) { "${name}: $detail was not saved" }
        }
    }
} finally {
    Remove-Item -LiteralPath $results -Recurse -Force
}
if ($wrong) { throw "The crash report is wrong:`n$($wrong -join "`n")" }
Write-Host 'PASS The Store package test reports each crash of Message Link or its server since a run began, with its details, and no other event.'
