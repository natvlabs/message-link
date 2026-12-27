// node tools/hooks/guard-command.test.js — the commands the guard must refuse, and everyday ones it must let through.
'use strict';
const assert = require('node:assert');
const { refusals, privateWordRefusals, publishedText } = require('./guard-command.js');

const exe = String.raw`src\MessageLink.App\bin\Debug\net10.0-windows10.0.22621.0\win-x64\MessageLink.exe`;
const mlink = String.raw`src\MessageLink.Terminal\bin\Debug\net10.0\mlink.exe`;
const blocked = [
  `& '${mlink}'`,
  `./src/MessageLink.Terminal/bin/Debug/net10.0/mlink.exe join 127.0.0.1:8790`,
  `dotnet run --project src/MessageLink.Terminal`,
  `Start-Process '${exe}'`,
  `& '${exe}' --preview`,
  `& "C:\\src\\Message Link\\.claude\\worktrees\\lane\\${exe}"`,
  `"/c/src/Message Link/src/MessageLink.App/bin/Debug/net10.0-windows10.0.22621.0/win-x64/MessageLink.exe" &`,
  `cd x && ./src/MessageLink.App/bin/Debug/net10.0-windows10.0.22621.0/win-x64/MessageLink.exe --preview`,
  `$exe = '${exe}'; Start-Process $exe -PassThru`,
  `dotnet run --project src/MessageLink.App -p:Platform=x64`,
  String.raw`Start-Process artifacts\publish\MessageLink.exe`,
  // A variable other than the data root is no data root.
  `$env:MESSAGELINK_PROTOCOL = 'local'; Start-Process '${exe}'`,
  `adb shell am start -n com.natvlabs.messagelink.dev/.MainActivity`,
  `adb install -r app-debug.apk`,
  `"/c/src/Message Link/.local/toolchains/android-sdk/platform-tools/adb.exe" logcat -d`,
  `& 'C:\\src\\Message Link\\.local\\toolchains\\android-sdk\\platform-tools\\adb.exe' shell input tap 1 2`,
  `echo start; adb shell pm list packages`,
  `x=$(adb shell getprop ro.build.version.sdk)`,
  `adb logcat -d -s MessageLink`,
  `adb shell dumpsys -t 10 battery`,
];
const allowed = [
  `$env:MESSAGELINK_DATA_ROOT = 'C:\\scratch'; $env:MLINK_HOME = 'C:\\scratch\\t'; & '${mlink}'`,
  `Get-Item '${mlink}'`,
  `dotnet build src/MessageLink.Terminal -p:Platform=x64`,
  `$env:MESSAGELINK_DATA_ROOT = 'C:\\scratch'; Start-Process '${exe}'`,
  `MESSAGELINK_DATA_ROOT=/tmp/x "${exe}"`,
  `Get-Item '${exe}' | Select-Object LastWriteTime`,
  `ls -la ${exe.replaceAll('\\', '/')}`,
  `powershell -NoProfile -File tools\\Run-DevBuild.ps1 -Preview`,
  `powershell -NoProfile -File tools\\Run-Probes.ps1 history -From quote`,
  `dotnet build MessageLink.slnx -p:Platform=x64`,
  `dotnet run --project tests/MessageLink.ContractTests --no-build -- --only Receipt`,
  `powershell -NoProfile -File tools\\Stop-MessageLink.ps1`,
  `adb -s emulator-5554 shell am start -n com.natvlabs.messagelink.dev/.MainActivity`,
  `adb -e install -r app-debug.apk`,
  `adb devices`,
  `adb -s emulator-5554 logcat -d -s MessageLink`,
  `adb -d logcat -d`,
  `adb kill-server && adb start-server`,
  `ANDROID_SERIAL=emulator-5554 adb shell pm list packages`,
  `grep -n "adb shell" AGENTS.md`,
  `git log --oneline -5 -- android/adb-notes.md`,
  `adb() { "/d/sdk/adb.exe" "$@"; }; adb -s emulator-5554 logcat -d`,
  `powershell -NoProfile -File android\\Build.ps1 -Install`,
  `dotnet run --project tests/MessageLink.ContractTests --no-build | tail -5; ls ${exe.replaceAll('\\', '/')}`,
  `$root = Join-Path $env:TEMP 'x'; & "C:\\src\\Message Link\\tools\\Run-DevBuild.ps1" -DataRoot $root; Get-Process | Where-Object Path -like '*${exe}'`,
  `$exe = '${exe}'; Start-Process $exe -ArgumentList '--history-layout-probe' -PassThru -Wait`,
  `& '${exe}' --chat-console-probe`,
  `grep -nE "Start-Process|env:" tools/Probe-Shell.ps1; ls -la ${exe.replaceAll('\\', '/')}`,
];

let failures = 0;
for (const command of blocked) {
  if (refusals(command).length === 0) { failures++; console.log('NOT BLOCKED: ' + command); }
}
for (const command of allowed) {
  const found = refusals(command);
  if (found.length) { failures++; console.log('WRONGLY BLOCKED: ' + command + '\n  ' + found.join(' ')); }
}
// Private words: the text a call would publish, checked against a made-up list.
const words = ['Hostname-Kestrel', 'Jane Example'];
const os = require('node:os');
const fsTest = require('node:fs');
const pathTest = require('node:path');
const scratch = fsTest.mkdtempSync(pathTest.join(os.tmpdir(), 'guard-'));
fsTest.writeFileSync(pathTest.join(scratch, 'body.md'), 'Seen on HOSTNAME-KESTREL at night.');
fsTest.writeFileSync(pathTest.join(scratch, 'clean.md'), 'Seen on the server.');
const bash = command => ({ tool_name: 'Bash', cwd: scratch, tool_input: { command } });
const powershell = command => ({ ...bash(command), tool_name: 'PowerShell' });
const publishing = [
  bash('gh issue create --title "Sync stalls" --body "Seen on hostname-kestrel"'),
  bash('gh issue comment 12 --body-file body.md'),
  // A pipeline inside a Bash substitution must not hide the file that follows it.
  bash('gh pr create --head `git branch --show-current | tr -d " "` --title x --body-file body.md'),
  bash('gh pr comment `gh pr list --json number --jq ".[].number" | head -1` -F body.md'),
  bash('gh release create `git tag | tail -1` --notes-file body.md'),
  bash('gh release create `git tag | tail -1` --notes-file missing.md'),
  bash('gh pr create --title "`git log -1 --format="%h | %s"`" --body-file body.md'),
  bash('gh release create $(git tag | tail -1) --notes-file body.md'),
  // A closing Bash backtick or a comment cannot continue a command onto the next line.
  bash('title=`git log -1 --format=%s`\ngh pr create --title "$title" --body-file body.md'),
  bash('title=`git log -1 --format=%s`\r\ngh pr create --title "$title" --body "Jane Example"'),
  bash('cd `git rev-parse --show-toplevel`\ngh issue create -F body.md'),
  bash('# note `\ngh release create v1 --notes-file missing.md'),
  bash('# note \\\ngh pr create --body-file body.md'),
  bash('echo ok # note \\\r\ngh issue create --body "Jane Example"'),
  powershell('# note `\r\ngh issue create -F body.md'),
  powershell('Write-Output C:\\drafts\\\ngh issue create --body "Jane Example"'),
  bash('gh pr create --title "Fix #12" \\\n -F body.md'),
  bash('gh pr create --bo\\\r\ndy-file body.md'),
  bash('echo \\\\\ngh pr create -F body.md'),
  bash("git commit -F - <<'EOF'\nDon't retry\nEOF\ngh \\\n pr create --body-file body.md"),
  bash("gh pr create --title 'Two\nlines' \\\n --body-file body.md"),
  powershell('gh issue create `\r\n --body-file body.md'),
  bash('gh pr create --title "$(git log -1 --format="%h # %s")" \\\n--body-file body.md'),
  bash('gh pr create --title "$(git log -1 --format="it\'s %s")" \\\n--body-file body.md'),
  powershell('gh pr create --title "$(git log -1 --format="it\'s %s")" `\n--body-file body.md'),
  bash("cat <<'EOF' > x.md\nDon't retry\nEOF\ngh \\\n issue create --body-file body.md"),
  bash("cat <<-'EOF'\n\tDon't retry\n\tEOF\ngh \\\n issue create --body-file body.md"),
  bash('"C:/Program Files/GitHub CLI/gh.exe" pr create --body \'from jane example\''),
  bash('cd x && gh api repos/o/r/issues -f body="Jane Example said"'),
  // A read excuses nothing else on its line, and an unknown form is not a read.
  bash('gh issue view 12 && gh issue comment 12 --body "jane example"'),
  bash('gh pr view 5; gh api repos/o/r/issues/5/comments --field body="jane example"'),
  bash('gh api -X PATCH repos/o/r/issues/5 --input "/c/hostname-kestrel/body.json"'),
  bash('gh api --method=DELETE repos/o/r/issues/comments/5 # jane example'),
  bash('gh api graphql -f query="jane example"'),
  bash('gh api repos/o/r/issues/5/comments -fbody="jane example"'),
  // The path can contain its own pipeline before the arguments that turn an API read into a write.
  bash('gh api repos/o/r/issues/`cat n | head -1`/comments -F body=@body.md'),
  bash('gh api repos/o/r/issues/`cat n | head -1`/comments --input body.md'),
  bash('gh api repos/o/r/issues/`cat n | head -1`/comments -f body="Jane Example"'),
  bash('gh api repos/o/r/issues/$(cat n | head -1)/comments -F body=@body.md'),
  bash('gh api repos/o/r/issues/$(cat n | head -1)/comments --input missing.md'),
  bash('gh api repos/o/r/issues/$(cat n | head -1)/comments -f body="Jane Example"'),
  bash('gh api repos/o/r/issues/$(cat n | head -1)/comments --field body=@body.md'),
  powershell('gh api repos/o/r/issues/$(Get-Content n | Select-Object -First 1)/comments `\r\n --input body.md'),
  bash('gh api -XPOST repos/o/r/issues/5/comments # jane example'),
  bash('gh issue edit 12 --title "jane example"'),
  bash('gh repo edit --description "jane example"'),
  bash('gh issue $verb 12 --body "jane example"'),
  bash('gh api repos/o/r/issues/5/comments \\\n  -f body="jane example"'),
  bash('gh api repos/o/r/issues/5/comments 2>&1 -f body="jane example"'),
  bash('gh api repos/o/r/issues/5/comments -H "a \\" -f body=jane example'),
  bash(`$post = '-f body="jane example"'; gh api repos/o/r/issues/5/comments $post`),
  bash('gh pr view 5 --json body $(gh pr comment 5 --body "jane example")'),
  { tool_name: 'mcp__t3-code__create_issue', tool_input: { title: 't', body: 'jane example' } },
];
const quiet = [
  bash('gh issue create --title "Sync stalls" --body "Seen on the server"'),
  bash('gh release create $(git tag | tail -1) --notes-file clean.md'),
  bash('gh pr create --title \'Use `sync`\' -F clean.md'),
  bash('gh pr create --title "Use \\`sync\\`" -F clean.md'),
  bash('gh pr create --title x -F clean.md # `example`'),
  bash('gh pr create --head `git branch --show-current` --body "Ready"'),
  bash('gh pr view `gh pr list --json number --jq ".[].number" | head -1`'),
  powershell('gh pr create --title "First`nSecond" -F clean.md'),
  bash('gh pr create --title "Fix #12" \\\r\n --body-file clean.md'),
  powershell('gh issue create `\n --body-file clean.md'),
  bash('# note \\\ngh pr create -F clean.md'),
  bash("gh pr create --title 'Two\nlines' \\\n --body-file clean.md"),
  bash('title=`git log -1 --format=%s`\ngh pr view 5 > "/c/hostname-kestrel/pr.txt"'),
  bash('grep -n "Jane Example" private/notes.md'), // not a gh call: nothing published
  bash('gh issue view 12'),
  // Reads publish nothing, whatever folder is on the line.
  bash('cd "/c/hostname-kestrel/repo" && gh pr list --repo o/r --json number,title'),
  bash('gh issue view 12 --comments > "/c/hostname-kestrel/issue.txt"'),
  bash('gh pr checks 5 | tee /c/hostname-kestrel/checks.txt'),
  bash('gh pr diff 5 --name-only; gh release list; gh repo view o/r > /c/hostname-kestrel/r.txt'),
  bash('gh api repos/o/r/actions/runs --jq ".workflow_runs[].name" > /c/hostname-kestrel/runs.txt'),
  bash('gh api -X GET repos/o/r/pulls/5 --paginate > /c/hostname-kestrel/p.json'),
  bash('gh api repos/o/r/issues/`cat n | head -1`/comments > /c/hostname-kestrel/comments.json'),
  bash('gh api repos/o/r/issues/`cat n | head -1`/comments | grep -F "Jane Example"'),
  bash('gh api repos/o/r/issues/$(cat n | head -1)/comments | grep -F "Jane Example"'),
  bash('gh api repos/o/r/issues/$(cat n | head -1)/comments --input clean.md'),
  bash('gh api repos/o/r/issues/$(cat n | head -1)/comments -F body=@clean.md'),
  bash('gh api repos/o/r/issues/$(cat n | head -1)/comments -f body=@body.md'),
  { tool_name: 'mcp__t3-code__create_issue', tool_input: { title: 't', body: 'counts only' } },
];
for (const event of publishing) {
  if (privateWordRefusals(publishedText(event), words).length === 0) { failures++; console.log('NOT BLOCKED: ' + JSON.stringify(event.tool_input)); }
}
for (const event of quiet) {
  if (privateWordRefusals(publishedText(event), words).length) { failures++; console.log('WRONGLY BLOCKED: ' + JSON.stringify(event.tool_input)); }
}
assert.ok(!privateWordRefusals('jane example', words).join('').toLowerCase().includes('jane'), 'a refusal repeats the word');
fsTest.rmSync(scratch, { recursive: true });

assert.strictEqual(failures, 0, failures + ' guard case(s) wrong');
console.log(`guard: ${blocked.length + publishing.length} blocked, ${allowed.length + quiet.length} allowed, all as expected`);
