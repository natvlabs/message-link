const { test } = require('node:test')
const assert = require('node:assert/strict')
const { execFileSync } = require('node:child_process')
const { mkdtempSync, writeFileSync, mkdirSync, rmSync, renameSync } = require('node:fs')
const { tmpdir } = require('node:os')
const { join, dirname } = require('node:path')
const { plan } = require('./checks')

function checkout(t, files) {
  const cwd = mkdtempSync(join(tmpdir(), 'checks-'))
  t.after(() => rmSync(cwd, { recursive: true, force: true }))
  const git = (...args) => execFileSync('git', args, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim()
  git('init', '-q')
  function commit() {
    git('add', '.')
    git('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', '-c', 'commit.gpgSign=false',
      '-c', 'core.hooksPath=disabled', 'commit', '-qm', 'fixture')
    return git('rev-parse', 'HEAD')
  }
  function write(path, data) {
    mkdirSync(dirname(join(cwd, path)), { recursive: true })
    writeFileSync(join(cwd, path), data)
  }
  write('src/code.cs', 'before\n')
  const base = commit()
  for (const path of files) write(path, 'after\n')
  const sha = commit()
  return { cwd, sha, base, tree: git('rev-parse', 'HEAD^{tree}'), write, commit }
}

test('ordinary guides get a whitespace check for both the PR and the queue', t => {
  const change = checkout(t, ['AGENTS.md', 'docs/development.md'])
  assert.equal(plan(change).mode, 'docs')
  assert.equal(plan({ ...change, queue: true }).mode, 'docs')
  change.write('README.md', 'trailing space \n')
  assert.throws(() => plan({ ...change, base: change.sha, sha: change.commit() }), /whitespace/)
})

test('shipped, tested and unrecognized Markdown still needs all jobs', t => {
  for (const path of ['docs/protocol.md', 'SECURITY.md', 'THIRD_PARTY_NOTICES.md',
    'src/Help/guide.md', 'docker/messages-server/README.md', 'integrations/plugin/README.md']) {
    assert.equal(plan(checkout(t, [path])).mode, 'full', path)
  }
})

test('moving code into docs cannot hide the deletion', t => {
  const change = checkout(t, ['docs/readme.md'])
  renameSync(join(change.cwd, 'src/code.cs'), join(change.cwd, 'docs/moved.md'))
  assert.equal(plan({ ...change, base: change.sha, sha: change.commit() }).mode, 'full')
})

const repo = { full_name: 'example/repo' }
const head = 'a'.repeat(40)

function evidence({ base, tree }) {
  const job = (name, label, ...steps) => ({
    name, labels: [label], status: 'completed', conclusion: 'success', head_sha: head,
    steps: steps.map(name => ({ name, conclusion: 'success' }))
  })
  return {
    'pulls/34': { state: 'open', base: { ref: 'main', sha: base }, head: { sha: head, repo } },
    [`actions/workflows/checks.yml/runs?event=pull_request&head_sha=${head}&per_page=1`]: {
      workflow_runs: [{
        id: 123, run_attempt: 1, event: 'pull_request', path: '.github/workflows/checks.yml',
        head_sha: head, head_commit: { tree_id: tree }, head_repository: repo, repository: repo,
        created_at: new Date().toISOString(), status: 'completed', conclusion: 'success'
      }]
    },
    'actions/runs/123/attempts/1/jobs': { total_count: 5, jobs: [
      job('plan', 'ubuntu-24.04', `Full PR 34 base ${base} tree ${tree}`),
      job('windows-contract', 'windows-2025', 'Build the helpers and solution',
        'Check the Hermes installer toolchain', 'Verify the complete Windows contract suite'),
      job('locked-restore', 'windows-2025', 'Restore every project in locked mode'),
      job('go-modules', 'ubuntu-24.04', 'Build every module read-only'),
      job('sdk-pin', 'ubuntu-24.04', 'SDK image matches global.json')
    ] }
  }
}

function queued(change, responses) {
  return plan({ ...change, repository: repo.full_name, ref: 'refs/heads/gh-readonly-queue/main/pr-34-' + change.base,
    queue: true, get: path => responses[path] })
}

test('only the queue can reuse a complete run on the same tree', t => {
  const change = checkout(t, ['src/code.cs', 'docs/testing.md'])
  assert.equal(plan(change).mode, 'full')
  const result = queued(change, evidence(change))
  assert.equal(result.mode, 'reuse')
  assert.equal(result.run, 123)
})

test('missing or different evidence always falls back to the full run', t => {
  const change = checkout(t, ['src/code.cs'])
  for (const [reason, alter] of Object.entries({
    'different base': (pr) => { pr.base.sha = head },
    'different head': (pr) => { pr.head.sha = change.base },
    'fork': (pr) => { pr.head.repo = { full_name: 'fork/repo' } },
    'different tree': (_, run) => { run.head_commit.tree_id = head },
    'old run': (_, run) => { run.created_at = '2020-01-01T00:00:00Z' },
    'queue run': (_, run) => { run.event = 'merge_group' },
    'other workflow': (_, run) => { run.path = 'other.yml' },
    'not finished': (_, run) => { run.status = 'in_progress' },
    'failed': (_, run) => { run.conclusion = 'failure' },
    'wrong tested tree': (_, __, jobs) => { jobs[0].steps[0].name = 'Full PR 34 base ' + change.base + ' tree ' + head },
    'docs only': (_, __, jobs) => { jobs[0].steps = [] },
    'skipped contract': (_, __, jobs) => { jobs[1].steps[2].conclusion = 'skipped' },
    'partial': (_, __, jobs) => { jobs[1].steps.pop() },
    'missing helper build': (_, __, jobs) => { jobs[1].steps.shift() },
    'wrong runner': (_, __, jobs) => { jobs[1].labels = ['self-hosted'] },
    'cancelled': (_, __, jobs) => { jobs[2].conclusion = 'cancelled' },
    'missing job': (_, __, jobs) => { jobs.pop() }
  })) {
    const responses = evidence(change)
    const [pr, runs, attempt] = Object.values(responses)
    alter(pr, runs.workflow_runs[0], attempt.jobs)
    assert.equal(queued(change, responses).mode, 'full', reason)
  }
  assert.equal(queued(change, {}).mode, 'full')
})

test('a stale diff base cannot hide an intervening code change', t => {
  const change = checkout(t, ['AGENTS.md'])
  assert.equal(plan({ ...change, base: change.sha }).mode, 'full')
  assert.throws(() => plan({ ...change, sha: head }), /checkout/)
})
