// Claude Code PreToolUse hook for the Bash and PowerShell tools and T3's issue and pull request tools (registered in
// .claude/settings.json). It turns three AGENTS.md rules into refusals, because a slip in any reaches real people, a
// personal phone or the public:
//   1. a repo build of Message Link started without MESSAGELINK_DATA_ROOT opens the real data (and can mark chats read);
//   2. an adb command that names no device goes to whichever one is attached, often a personal phone;
//   3. a gh command that can write, or an issue tool, publishes any word it carries from the maintainer's private list
//      (the repository is public; .githooks/private-words covers commits).
// It checks the call's own text and gh body and notes files. It cannot see a command assembled at runtime.
// Exit 2 refuses the call and shows stderr to the agent; anything else allows it.
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync } = require('node:child_process');

const sep = String.raw`[\\/]`;
// The app project's own build output (any worktree) and the installer's publish folder. Naming the exe is not enough
// (ls, Get-Item and hash checks name it too): something must also start a program.
const repoExe = new RegExp(String.raw`MessageLink\.App${sep}bin${sep}\S*?(?:MessageLink|Messages)\.exe` +
    String.raw`|artifacts${sep}publish${sep}(?:MessageLink|Messages)\.exe` +
    // mlink, the terminal console: with no data folder named it reaches the real server.
    String.raw`|MessageLink\.Terminal${sep}bin${sep}\S*?mlink(?:\.exe)?\b`, 'i');
const dotnetRunApp = /dotnet(?:\.exe)?\s+run\b[^\n;|]*MessageLink\.(?:App|Terminal)(?![.\w]*Tests)/i;
const dataRootNamed = /MESSAGELINK_DATA_ROOT/i;
// Start-Process and friends, cmd's start, PowerShell's call operator on the exe or on a variable, or the exe itself at
// the start of a command. `& "...\Run-DevBuild.ps1"` is a script, not the exe.
// The words are matched outside quoted strings, so `grep "Start-Process" x.ps1` is not a launch.
const launchWords = /\bStart-Process\b|\bsaps\b|\bInvoke-Item\b|\bii\s|\bcmd(?:\.exe)?\s+\/c\b|(?:^|[\s;(])&\s+\$/im;
const exeInCommandPosition = new RegExp(String.raw`(?:^|[;\n|(]|&&|(?:^|[\s;(])&)\s*(?:start\s+)?(?:(['"])[^'"\n]*|[^\s'";|]*)` +
    String.raw`(?:(?:MessageLink|Messages)\.exe|mlink(?:\.exe)?)\b`, 'im');
const launches = { test: command => launchWords.test(command.replace(/'[^'\n]*'|"[^"\n]*"/g, "''")) || exeInCommandPosition.test(command) };
// A DEBUG probe (`--history-layout-probe`, `--chat-console-probe`...) picks a scratch data root by itself.
const probeRun = /(?:^|[\s'"])--[a-z][\w-]*-probe\b/i;

// adb in command position: start of a line or after ; | && || ( $( ` or PowerShell's & call operator, optionally
// quoted (a quoted path may hold spaces, as a checkout folder's name can) and with a path in front.
const adbCall = /(?:^|[;\n|(`]|&&|\$\(|(?:^|[\s;(])&)\s*(?:(['"])(?:[^'"\n]*[\\/])?adb(?:\.exe)?\1|(?:[^\s'";|&]*[\\/])?adb(?:\.exe)?)(?=\s|$)(?<rest>[^\n;|&]*)/gim;
const adbTargetFree = new Set(['devices', 'version', 'start-server', 'kill-server', 'help', 'keygen']);

// adb's own options come before the subcommand; a later `-d` (logcat's dump flag) or `-s` is the subcommand's.
function adbNamesDevice(rest) {
  const words = rest.trim().split(/\s+/).filter(Boolean);
  for (let index = 0; index < words.length; index++) {
    const word = words[index].replace(/^['"]|['"]$/g, '');
    if (!word.startsWith('-')) return adbTargetFree.has(word.toLowerCase());
    if (word === '-e' || word === '-d' || /^--serial=./.test(word)) return true;
    if (word === '-s' || word === '-t' || word === '--serial') return index + 1 < words.length;
    if (word === '--version' || word === '--help' || word === '-h') return true;
    if (['-H', '-P', '-L'].includes(word)) index++; // server host, port and socket take a value
  }
  return false; // a bare `adb` prints help
}

function refusals(command) {
  const found = [];
  const startsRepoBuild = dotnetRunApp.test(command) || (repoExe.test(command) && launches.test(command) && !probeRun.test(command));
  if (startsRepoBuild && !dataRootNamed.test(command)) {
    found.push('This starts a repo build of Message Link or mlink without MESSAGELINK_DATA_ROOT, so it would open the real data ' +
      '(AGENTS.md, Live-account safety). Use tools\\Run-DevBuild.ps1, tools\\Run-Probes.ps1 or a Probe-*.ps1 script, ' +
      'or set MESSAGELINK_DATA_ROOT to a scratch folder in the same command.');
  }
  if (!/ANDROID_SERIAL\s*=/i.test(command)) {
    for (const match of command.matchAll(adbCall)) {
      if (adbNamesDevice(match.groups.rest)) continue;
      found.push('This adb command names no device, so it goes to whatever is attached, possibly a personal phone ' +
        '(AGENTS.md, Layout: android). Name the emulator: adb -s emulator-5554 ... (or -e).');
      break;
    }
  }
  return found;
}

// gh commands that can write to GitHub; their text is public once sent.
// In command position as adbCall's is, a quoted path allowing spaces.
const ghCall = /(?:^|[;\n|(`&]|\s=|\b(?:then|do|if)\b|\b\w+=\S*)\s*(?<exe>(['"])(?:[^'"\n]*[\\/])?gh(?:\.exe)?\2|(?:[^\s'";|&]*[\\/])?gh(?:\.exe)?)(?=(?:\s|[\\`]\n)+(?:-R|--repo\b|(?:issue|pr|api|release|gist|repo)\b))/dgim;
// The gh calls that only read. A line whose every `gh` is one publishes nothing, so a folder named beside them is no
// leak. Each `gh` counts wherever it stands, and a form not known here is taken for a write.
const ghWord = /(?<![\w-])gh(?:\.exe)?(?![\w./\\-])['"]?/gi;
const ghRead = /^\s+(?:(?:-R\s*|--repo[=\s]\s*)\S+\s+)?(?:issue|pr|release|repo|gist)\s+(?:view|list|status|diff|checks)\b/;
// gh api reads until told otherwise. A pipeline in a substitution is part of the argument,
// but a following command such as grep -F must not turn a read into a write.
function commandArguments(rest, escape) {
  let depth = 0;
  for (const [index, token] of shellTokens(rest, escape)) {
    if (token === '(') depth++;
    else if (token === ')' && depth) depth--;
    else if (!depth && /^[;|&\n)]$/.test(token)) return rest.slice(0, index);
  }
  return rest;
}
const apiGet = /\s(?:-X\s*|--method[=\s]\s*)GET\b/g;
const apiMayWrite = /[\s"'](?:-[A-Za-z]*[fFX]|--(?:method|field|raw-field|input)\b)|(?<!>)\s[$@]\w|\\["']/;
function onlyReads(command, escape) {
  for (const word of command.matchAll(ghWord)) {
    const rest = command.slice(word.index + word[0].length);
    if (ghRead.test(rest)) continue;
    if (!/^\s+api\s/.test(rest)) return false;
    const args = commandArguments(rest, escape);
    if (apiMayWrite.test(args.replace(apiGet, ''))) return false;
  }
  return true;
}

// Join only an active continuation in this shell. A comment always ends at the newline,
// and a Bash backtick before a newline can close a substitution on the preceding line.
function joinContinuations(command, escape) {
  if (!command.includes(escape + '\n')) return command;
  let start = 0, result = '', quote = '';
  for (let i = 0; i < command.length; i++) {
    const c = command[i];
    if (c === escape && quote !== "'") {
      if (command[i + 1] === '\n') {
        result += command.slice(start, i);
        start = i + 2;
      }
      i++;
    } else if (c === quote) {
      quote = '';
    } else if (!quote && (c === '"' || c === "'")) {
      quote = c;
    } else if (!quote && c === '#' && (!i || /[\s;|&()]/.test(command[i - 1]))) {
      while (i < command.length && command[i] !== '\n') i++;
    } else if (!quote && escape === '\\' && command.startsWith('<<', i)) {
      // An apostrophe in heredoc text must not quote the commands after the delimiter.
      const delimiter = command.slice(i).match(/^<<[ \t]*(['"]?)(\w+)\1[ \t]*\n/);
      if (delimiter) {
        const end = command.indexOf('\n' + delimiter[2] + '\n', i + delimiter[0].length - 1);
        if (end >= 0) i = end + delimiter[2].length;
      }
    }
  }
  return result + command.slice(start);
}

// Consume every character. Skipping a stray quote can fold a later file option into the title.
// Inside a double-quoted $(...) the nested command has its own quotes and separators.
function* shellTokens(command, escape) {
  let start = 0, quote = '';
  const substitutions = [];
  for (let i = 0; i < command.length; i++) {
    const c = command[i];
    if (c === escape && quote !== "'") {
      if (i === start && command[i + 1] === '\n') start = i + 2;
      i++;
      continue;
    }
    if (c === quote) { quote = ''; continue; }
    if (quote === '"' && c === '$' && command[i + 1] === '(') {
      substitutions.push(quote);
      quote = '';
      i++;
      continue;
    }
    if (quote !== "'" && c === '`' && escape === '\\') {
      // File scanning stops on ambiguity. Read detection still needs the flags after the substitution.
      yield [i, null];
      while (++i < command.length && command[i] !== '`') {
        if (command[i] === escape) i++;
      }
      continue;
    }
    if (quote) continue;
    if (c === '"' || c === "'") { quote = c; continue; }
    if (substitutions.length) {
      if (c === '(') substitutions.push('');
      if (c === ')') quote = substitutions.pop();
      continue;
    }
    if (c === '#' && i === start) {
      while (i < command.length && command[i] !== '\n') i++;
      start = i + 1;
      yield [i, '\n'];
      continue;
    }
    if (c === '&' && command[i - 1] === '>' && /\d/.test(command[i + 1])) continue;
    if (!/[\s;|&()]/.test(c)) continue;
    if (i > start) yield [start, command.slice(start, i)];
    if (/[;|&\n()]/.test(c)) yield [i, c];
    start = i + 1;
  }
  if (quote || substitutions.length) yield [start, null];
}

const possibleFile = /--(?:body-file|notes-file|input|field)\b|-[a-zA-Z]*F/;
function* bodyFiles(command, cwd, calls, escape, offset = 0) {
  const parents = [];
  let args = [];
  let call;
  for (const [index, token] of shellTokens(command + '\n', escape)) {
    const start = offset + index;
    if (token === null) {
      if (possibleFile.test(command)) yield null;
      return;
    }
    // A command can start after an assignment or a shell keyword.
    if (calls.has(start)) { call = start; args = []; }
    if (token === '(') {
      parents.push({ cwd, args, call });
      args = [];
      call = undefined;
      continue;
    }
    if (!/^[;|&\n)]$/.test(token)) {
      if (token.startsWith('"') && token.includes('$(')) {
        yield* bodyFiles(token.slice(1, -1), cwd, calls, escape, start + 1);
      }
      args.push(token);
      continue;
    }
    const exe = unquote(args.shift());
    if (/^(cd|chdir|Set-Location)$/i.test(exe)) {
      if (/^(--|-Path|-LiteralPath)$/i.test(args[0])) args.shift();
      cwd = args.length === 1 ? resolvePath(cwd, unquote(args[0])) : null;
    } else if (/(?:^|[\\/])gh(?:\.exe)?$/i.test(exe)) {
      yield* ghFiles(args, cwd);
      calls.delete(call);
    }
    args = [];
    call = undefined;
    if (token === ')' && parents.length) {
      ({ cwd, args, call } = parents.pop());
      args.push('$()'); // The result of a subcommand is not a literal file path.
    }
  }
}

function unquote(arg) {
  return arg?.replace(/^(['"])(.*)\1$/s, '$2').replace(/[\\`] /g, ' ');
}

// Only boolean flags can precede F in a bundle. In pr merge -rF is rebase with a file,
// while in pr create -rFred names a reviewer.
function fileFlag(group, verb) {
  if (group === 'api') return /^(?:--(?:input|field)(?==|$)|-i*F)/;
  if (group === 'release') return /^(?:--notes-file(?==|$)|-[dp]*F)/;
  if (verb === 'merge') return /^(?:--body-file(?==|$)|-[dmrs]*F)/;
  if (verb === 'review') return /^(?:--body-file(?==|$)|-[acr]*F)/;
  return /^(?:--body-file(?==|$)|-[defw]*F)/;
}

function* ghFiles(args, cwd) {
  if (ghRead.test(' ' + args.join(' '))) return;
  if (args[0] === '-R' || args[0] === '--repo') args.splice(0, 2);
  else if (/^(-R|--repo=)/.test(args[0])) args.shift();
  const group = args.shift();
  if (!/^(issue|pr|release|api)$/.test(group)) return;
  if (group === 'api' && args.some((arg, i) => /^(?:-X=?|--method=)GET$/.test(arg) ||
    ((arg === '-X' || arg === '--method') && args[i + 1] === 'GET'))) return;
  const flag = fileFlag(group, args[0]);
  for (let i = 0; i < args.length && args[i] !== '--'; i++) {
    const arg = unquote(args[i]);
    if (/^(--body|--title|--notes|--subject|-[btn])$/.test(arg)) {
      i++;
      continue;
    }
    const match = arg.match(flag);
    if (!match) continue;
    const value = unquote(arg === match[0] ? args[++i] : arg.slice(match[0].length).replace(/^=/, ''));
    // gh api sends --input as the body. Only typed fields with an @ value read a file.
    if (group === 'api' && match[0] !== '--input') {
      const field = unquote(value?.match(/^[^=]+=(.*)$/s)?.[1]);
      if (field?.startsWith('@')) yield resolvePath(cwd, unquote(field.slice(1)));
    } else {
      yield resolvePath(cwd, value);
    }
  }
}

// The words of <main checkout>/private/blocked-words.txt (format in .githooks/private-words); none when there is none.
function loadPrivateWords(cwd) {
  try {
    const common = execFileSync('git', ['rev-parse', '--path-format=absolute', '--git-common-dir'],
      { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], timeout: 5000 }).trim();
    return fs.readFileSync(path.join(path.dirname(common), 'private', 'blocked-words.txt'), 'utf8')
      .split(/\r?\n/).map(line => line.trim()).filter(line => line && !line.startsWith('#'));
  } catch {
    return [];
  }
}

// The words are not repeated in the refusal: it lands in the transcript.
function privateWordRefusals(text, words) {
  if (!words.length) return [];
  if (text === null) return ['Cannot check a gh body or notes file for private words. Use a readable UTF-8 file with a literal path.'];
  const lower = text.toLowerCase();
  const count = words.filter(word => lower.includes(word.toLowerCase())).length;
  return count === 0 ? [] : [`This publishes ${count} word(s) from private/blocked-words.txt to the public repository ` +
    '(AGENTS.md, Privacy). Reword it without the maintainer\'s own setup.'];
}

function resolvePath(cwd, file) {
  if (!file || file === '-' || /[$`*?]|^~/.test(file)) return null;
  // Git Bash passes /c/... to the hook before converting it for a Windows executable.
  if (process.platform === 'win32') file = file.replace(/^\/([a-z])\//i, '$1:/');
  return path.isAbsolute(file) ? file : cwd && path.resolve(cwd, file);
}

// Null means a file could not be checked. Never include its path or the read error in the refusal.
function publishedText(event) {
  const tool = String(event?.tool_name ?? '');
  if (tool.startsWith('mcp__')) return JSON.stringify(event?.tool_input ?? {});
  const escape = tool === 'PowerShell' ? '`' : '\\';
  const command = joinContinuations(String(event?.tool_input?.command ?? '').replace(/\r\n/g, '\n'), escape);
  const calls = new Set(Array.from(command.matchAll(ghCall), call => call.indices.groups.exe[0]));
  if (!calls.size || onlyReads(command, escape)) return '';
  let text = command;
  for (const target of bodyFiles(command, event?.cwd ?? '.', calls, escape)) {
    try {
      if (!target || !fs.statSync(target).isFile()) return null;
      const body = new TextDecoder('utf-8', { fatal: true }).decode(fs.readFileSync(target));
      if (body.includes('\0')) return null;
      text += '\n' + body;
    } catch {
      return null;
    }
  }
  // A quote in a heredoc or a shell construct we don't understand can hide a whole invocation from the tokenizer.
  for (const start of calls) {
    const args = commandArguments(command.slice(start), escape);
    if (possibleFile.test(args)) return null;
  }
  return text;
}

function main(input) {
  let event;
  try {
    event = JSON.parse(input);
  } catch {
    return 0; // Unreadable input is not a reason to block work.
  }
  const found = String(event?.tool_name ?? '').startsWith('mcp__') ? [] : refusals(String(event?.tool_input?.command ?? ''));
  const text = publishedText(event);
  if (text !== '') found.push(...privateWordRefusals(text, loadPrivateWords(event?.cwd || process.cwd())));
  if (found.length === 0) return 0;
  process.stderr.write('Blocked by tools/hooks/guard-command.js: ' + found.join(' ') + '\n');
  return 2;
}

if (require.main === module) {
  let input = '';
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', chunk => { input += chunk; });
  process.stdin.on('end', () => { process.exitCode = main(input); });
} else {
  module.exports = { refusals, privateWordRefusals, publishedText };
}
