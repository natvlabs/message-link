# Build and release origin/main, or select an existing build of an older commit on main.
# -DryRun checks an existing build's package and never publishes an image.
param(
    [ValidatePattern('^[0-9a-fA-F]{7,40}$')]
    [string]$Commit,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-GitHub {
    $output = & gh.exe @args
    if ($LASTEXITCODE -ne 0) { throw "gh $($args -join ' ') failed ($LASTEXITCODE)." }
    $output
}

# Use the run ID from the dispatch response. A concurrent dispatch can have the same commit and start time.
function Invoke-Workflow($workflow) {
    $dispatch = Invoke-GitHub api "repos/$repository/actions/workflows/$workflow/dispatches" -H 'X-GitHub-Api-Version: 2026-03-10' -f ref=main @args | ConvertFrom-Json
    $id = $dispatch.workflow_run_id
    if ($id -notmatch '^[1-9][0-9]*$') { throw "No run ID for $workflow. Check Actions before retrying." }
    Write-Host "Waiting for $workflow run $id..."
    Invoke-GitHub run watch $id --repo $repository --exit-status --interval 30 | Out-Null
    $id
}

$repository = 'natvlabs/message-link'
$repo = Join-Path $PSScriptRoot '..'
git -C $repo fetch --quiet origin main
if ($LASTEXITCODE -ne 0) { throw 'git fetch origin main failed.' }
$main = git -C $repo rev-parse --verify origin/main
if ($LASTEXITCODE -ne 0 -or $main -notmatch '^[0-9a-f]{40}$') { throw 'Cannot resolve origin/main.' }
if ($Commit) {
    $sha = git -C $repo rev-parse --verify "$Commit^{commit}"
    if ($LASTEXITCODE -ne 0 -or $sha -notmatch '^[0-9a-f]{40}$') { throw "Cannot resolve commit $Commit." }
    git -C $repo merge-base --is-ancestor $sha $main
    if ($LASTEXITCODE -ne 0) { throw "$sha is not on origin/main." }
} else {
    $sha = $main
}

$fields = 'databaseId,headSha,headBranch,event,status,conclusion,attempt'
if (!$DryRun -and $sha -eq $main) {
    $id = Invoke-Workflow messages-server.yml -f "inputs[commit]=$sha"
    $run = Invoke-GitHub run view $id --repo $repository --json $fields | ConvertFrom-Json
    if ($run.databaseId -ne $id -or $run.event -ne 'workflow_dispatch' -or $run.attempt -ne 1) {
        throw "Image run $id does not match the dispatch."
    }
} else {
    # A dispatch on main cannot sign an older SHA. Retained builds include pre-dispatch pushes and schedules.
    $runs = Invoke-GitHub run list --repo $repository --workflow messages-server.yml --branch main --commit $sha --status success --json $fields | ConvertFrom-Json
    $run = $runs | Where-Object { $_.event -in 'push', 'schedule', 'workflow_dispatch' } | Select-Object -First 1
    if (!$run) { throw "No successful image build for $sha on main. Nothing was dispatched." }
}
if ($run.headSha -ne $sha -or $run.headBranch -cne 'main' -or $run.status -ne 'completed' -or
    $run.conclusion -ne 'success' -or $run.databaseId -notmatch '^[1-9][0-9]*$' -or $run.attempt -notmatch '^[1-9][0-9]*$') {
    throw "Expected a successful image build of $sha on main. Nothing was promoted."
}

$exact = "sha-$sha-run-$($run.databaseId)-$($run.attempt)"
Write-Host "Promoting $exact$(if ($DryRun) { ' (dry run)' })..."
$promotion = Invoke-Workflow messages-server-promote.yml -f "inputs[image]=$exact" -f "inputs[dry_run]=$($DryRun.IsPresent.ToString().ToLowerInvariant())"
if ($DryRun) { Write-Host "Dry run $promotion passed; its package is the run's artifact." }
else { Write-Host "Released: $((Invoke-GitHub release view --repo $repository --json 'url,name' | ConvertFrom-Json) | ForEach-Object { "$($_.name), $($_.url)" })" }
