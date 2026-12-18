// node tools/hooks/local-guide.test.js: runs the session-start hook against made-up checkouts in a temp folder and
// checks what each agent is told. The guide comes along; private notes stay where the guide points to them.
'use strict';
const assert = require('node:assert');
const { execFileSync, spawnSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const hook = path.join(__dirname, 'local-guide.js');
const scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'local guide '));
const main = path.join(scratch, 'main checkout');
const worktree = path.join(scratch, 'a worktree');
const publicClone = path.join(scratch, 'public clone');
const NOTE = 'invented private note body';
const GUIDE = '# Invented local guide\n\nInvented rule one.';

// Hooks run git; a parent git process's variables would point these calls at the wrong repository.
const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => !k.startsWith('GIT_')));
delete env.CLAUDE_PROJECT_DIR;
const git = (cwd, ...args) => execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.invalid', ...args],
  { cwd, env, stdio: 'ignore' });

function run(dir, { antigravity = false } = {}) {
  const result = spawnSync(process.execPath, [hook, ...(antigravity ? ['--antigravity'] : [])], {
    cwd: antigravity ? scratch : dir,
    env: antigravity ? env : { ...env, CLAUDE_PROJECT_DIR: dir },
    input: antigravity ? JSON.stringify({ cwd: dir }) : '',
    encoding: 'utf8',
  });
  assert.strictEqual(result.status, 0, result.stderr);
  return result.stdout;
}

function assertNoPrivateNotes(out) {
  assert.ok(!out.includes(NOTE), 'a private note was injected');
  assert.ok(!out.includes(path.join(main, 'private')), 'the session was sent to the private folder');
}

const checks = [];
const check = (name, fn) => checks.push([name, fn]);

check('normal guide loads whole, without a private reading order', () => {
  const out = run(main);
  assert.ok(out.includes(GUIDE), out);
  assert.ok(out.includes(path.join(main, 'AGENTS.local.md')), out);
  assertNoPrivateNotes(out);
});

check('a worktree gets the main checkout guide', () => {
  const out = run(worktree);
  assert.ok(out.includes(GUIDE), out);
  assert.ok(out.includes(path.join(main, 'AGENTS.local.md')), out);
  assertNoPrivateNotes(out);
});

check('a public clone gets nothing', () => {
  assert.strictEqual(run(publicClone), '');
  assert.strictEqual(run(publicClone, { antigravity: true }), '');
});

check('Antigravity gets the guide alone as injectSteps JSON', () => {
  const out = run(worktree, { antigravity: true });
  const message = JSON.parse(out).injectSteps[0].systemMessage.systemMessage;
  assert.ok(message.includes(GUIDE), message);
  assert.ok(message.includes(path.join(main, 'AGENTS.local.md')), message);
  assertNoPrivateNotes(message);
});

check('an oversized guide names only the guide to read', () => {
  const big = '# Invented local guide\n\n' + 'Invented filler line.\n'.repeat(600);
  fs.writeFileSync(path.join(main, 'AGENTS.local.md'), big);
  try {
    const out = run(worktree);
    assert.ok(out.length < 9500, `${out.length} characters`);
    assert.ok(!out.includes('Invented filler line.'), 'the oversized guide was printed');
    assert.ok(out.includes(path.join(main, 'AGENTS.local.md')), out);
    assertNoPrivateNotes(out);
  } finally {
    fs.writeFileSync(path.join(main, 'AGENTS.local.md'), GUIDE);
  }
});

let failed = 0;
try {
  fs.mkdirSync(main);
  fs.mkdirSync(publicClone);
  git(main, 'init', '-q');
  git(main, 'commit', '-q', '--allow-empty', '-m', 'empty');
  git(main, 'worktree', 'add', '-q', '--detach', worktree);
  fs.writeFileSync(path.join(main, 'AGENTS.local.md'), GUIDE);
  fs.mkdirSync(path.join(main, 'private'));
  for (const name of ['PROJECT_STATE.md', 'working-style.md', 'workflows.md']) {
    fs.writeFileSync(path.join(main, 'private', name), NOTE);
  }
  for (const [name, fn] of checks) {
    try { fn(); console.log(`ok   ${name}`); } catch (e) { failed++; console.log(`FAIL ${name}\n     ${e.message}`); }
  }
} finally {
  fs.rmSync(scratch, { recursive: true, force: true });
}
console.log(failed ? `${failed} of ${checks.length} failed` : `all ${checks.length} passed`);
process.exitCode = failed ? 1 : 0;
