# Offline release rehearsals. Shadow both executables and hide PATH so a missing fake cannot dispatch a workflow.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$head = 'a' * 40
$older = 'b' * 40

function git {
    $global:LASTEXITCODE = 0
    switch ($args[2]) {
        'fetch' { }
        'rev-parse' { if ($args[-1].StartsWith($older)) { $older } else { $head } }
        'merge-base' { }
        default { throw "Unexpected git command: $args" }
    }
}

function gh.exe {
    $global:LASTEXITCODE = 0
    $command = $args -join ' '
    $calls.Add($command)
    if ($command.Contains('/dispatches') -and !$command.Contains('X-GitHub-Api-Version: 2026-03-10')) {
        throw 'Unexpected dispatch API version. The script needs the run ID in the response.'
    }
    switch -Wildcard ($command) {
        '*messages-server.yml/dispatches*' {
            if ($scenario -eq 'missing ID') { return '{}' }
            '{"workflow_run_id":123}'
        }
        '*messages-server-promote.yml/dispatches*' {
            if (!$command.Contains('-f inputs[dry_run]=')) { throw 'Unexpected dry_run field type.' }
            '{"workflow_run_id":456}'
        }
        '*run watch*' {
            if ($scenario -eq 'build failed' -and $command.Contains('watch 123')) { $global:LASTEXITCODE = 1 }
            if ($scenario -eq 'promotion failed' -and $command.Contains('watch 456')) { $global:LASTEXITCODE = 1 }
        }
        '*run view 123*' {
            $run = @{ databaseId = 123; headSha = $head; headBranch = 'main'; event = 'workflow_dispatch'
                      attempt = 1; status = 'completed'; conclusion = 'success' }
            switch ($scenario) {
                'main advanced' { $run.headSha = $older }
                'wrong ID' { $run.databaseId = 999 }
                'cancelled' { $run.conclusion = 'cancelled' }
                'wrong event' { $run.event = 'pull_request' }
                'rerun' { $run.attempt = 2 }
            }
            $run | ConvertTo-Json
        }
        '*run list*' {
            if ($scenario -in 'no image', 'unbuilt commit') { return '[]' }
            $run = @{ databaseId = 789; headSha = $older; headBranch = 'main'; event = 'push'
                      attempt = 2; status = 'completed'; conclusion = 'success' }
            ConvertTo-Json -InputObject @($run)
        }
        '*release view*' { '{"url":"example","name":"release"}' }
        default { throw "Unexpected gh command: $command" }
    }
}

$path = $env:PATH
try {
    $env:PATH = ''
    $scenario = 'release'
    $calls = [Collections.Generic.List[string]]::new()
    & "$PSScriptRoot/../tools/Publish-ServerRelease.ps1"
    if ($calls.Count -ne 6 -or $calls[0] -notlike "*messages-server.yml/dispatches*ref=main*commit*$head*" -or
        $calls[1] -notlike '*run watch 123*--exit-status*' -or
        $calls[3] -notlike "*messages-server-promote.yml/dispatches*sha-$head-run-123-1*dry_run*false*" -or
        $calls[4] -notlike '*run watch 456*--exit-status*') { throw "Unexpected release calls: $calls" }

    foreach ($scenario in 'missing ID', 'build failed', 'main advanced', 'wrong ID', 'cancelled', 'wrong event', 'rerun',
                          'no image', 'earlier image', 'unbuilt commit', 'promotion failed') {
        $calls.Clear()
        $dry = $scenario -in 'no image', 'earlier image'
        $failed = $false
        $requested = if ($scenario -eq 'unbuilt commit') { $older } else { $head }
        try { & "$PSScriptRoot/../tools/Publish-ServerRelease.ps1" -Commit $requested -DryRun:$dry }
        catch {
            if ($_.Exception.Message -like 'Unexpected*') { throw }
            $failed = $true
        }
        if (!$failed -or (($dry -or $requested -eq $older) -and ($calls -like '*/dispatches*')) -or ($calls -like '*release view*')) {
            throw "Failed to stop for $scenario. Calls: $calls"
        }
        if ($scenario -eq 'promotion failed') {
            if (!($calls -like '*run watch 456*')) { throw 'Did not wait for promotion.' }
        } elseif ($calls -like '*messages-server-promote.yml*') { throw "Promoted after $scenario." }
    }

    $scenario = 'retained build'
    foreach ($dry in $true, $false) {
        $calls.Clear()
        & "$PSScriptRoot/../tools/Publish-ServerRelease.ps1" -Commit $older -DryRun:$dry
        $flag = $dry.ToString().ToLowerInvariant()
        if ($calls[0] -notlike "*run list*--commit $older*" -or ($calls -like '*messages-server.yml/dispatches*') -or
            $calls[1] -notlike "*messages-server-promote.yml/dispatches*sha-$older-run-789-2*dry_run*$flag*" -or
            ($dry -and ($calls -like '*release view*'))) { throw "Wrong retained build or dry-run flag: $calls" }
    }
} finally {
    $env:PATH = $path
}
Write-Host 'PASS Server release dispatches and watches the exact build and promotion.'
