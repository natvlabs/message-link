// Choose how to check GitHub's proposed merge. The diff includes both sides of a rename.
const { execFileSync } = require('node:child_process')
const { appendFileSync } = require('node:fs')

// The contract suite reads docs/protocol.md and SECURITY.md. Other Markdown can ship in a build.
function ordinaryDoc(path) {
  return ['AGENTS.md', 'ARCHITECTURE.md', 'CONTRIBUTING.md', 'README.md'].includes(path) ||
    (path.startsWith('docs/') && path.endsWith('.md') && path !== 'docs/protocol.md')
}

function previousRun({ ref, repository, base, get }, tree) {
  const match = /^refs\/heads\/gh-readonly-queue\/main\/pr-(\d+)-([0-9a-f]{40})$/.exec(ref)
  if (!match || match[2] !== base) return
  const pr = get('pulls/' + match[1])
  const head = pr.head.sha
  if (pr.state !== 'open' || pr.base.ref !== 'main' || pr.base.sha !== base ||
      pr.head.repo.full_name !== repository || !/^[0-9a-f]{40}$/.test(head)) return

  const [run] = get(`actions/workflows/checks.yml/runs?event=pull_request&head_sha=${head}&per_page=1`).workflow_runs
  if (!run || run.event !== 'pull_request' || run.path !== '.github/workflows/checks.yml' ||
      run.repository.full_name !== repository || run.head_repository.full_name !== repository ||
      run.head_sha !== head || run.head_commit.tree_id !== tree || !passed(run)) return
  const age = Date.now() - Date.parse(run.created_at)
  if (!(age >= 0 && age < 24 * 60 * 60 * 1000)) return

  // The run's head is the branch. The plan step names the proposed merge tree actually checked out.
  // Ask for one attempt so partial retries cannot splice together a pass.
  const { jobs, total_count } = get(`actions/runs/${run.id}/attempts/${run.run_attempt}/jobs`)
  if (total_count !== 5 || jobs.length !== total_count) return
  function ran(name, runner, ...steps) {
    const job = jobs.find(j => j.name === name)
    return job && job.head_sha === head && passed(job) && job.labels.includes(runner) &&
      steps.every(step => job.steps.some(s => s.name === step && s.conclusion === 'success'))
  }
  if (!ran('plan', 'ubuntu-24.04', `Full PR ${match[1]} base ${base} tree ${tree}`) ||
      !ran('windows-contract', 'windows-2025', 'Build the helpers and solution',
        'Check the Hermes installer toolchain', 'Verify the complete Windows contract suite') ||
      !ran('locked-restore', 'windows-2025', 'Restore every project in locked mode') ||
      !ran('go-modules', 'ubuntu-24.04', 'Build every module read-only') ||
      !ran('sdk-pin', 'ubuntu-24.04', 'SDK image matches global.json')) return
  return run.id
}

function passed(item) {
  return item.status === 'completed' && item.conclusion === 'success'
}

function plan(change) {
  const { cwd, sha, base } = change
  const git = (...args) => execFileSync('git', args, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] })
  if (git('rev-parse', 'HEAD').trim() !== sha) throw new Error('Unexpected checkout')
  const tree = git('rev-parse', 'HEAD^{tree}').trim()
  if (git('rev-parse', 'HEAD^1').trim() !== base) return { mode: 'full', tree }
  const paths = git('diff', '--name-only', '-z', '--no-renames', base, sha, '--').split('\0').slice(0, -1)
  if (paths.length && paths.every(ordinaryDoc)) {
    try {
      git('-c', 'core.whitespace=cr-at-eol', 'diff', '--check', base, sha, '--')
    } catch (error) {
      throw new Error('Check Markdown whitespace:\n' + error.stdout)
    }
    return { mode: 'docs', tree }
  }
  if (change.queue) {
    try {
      const run = previousRun(change, tree)
      if (run) return { mode: 'reuse', tree, run }
    } catch {
      console.log('Could not verify the PR run. Running all checks.')
    }
  }
  return { mode: 'full', tree }
}

module.exports = { plan }

if (require.main === module) {
  const { GITHUB_REPOSITORY: repository, GITHUB_REF: ref, GITHUB_SHA: sha, BASE_SHA: base } = process.env
  const result = plan({
    repository, ref, sha, base, queue: process.env.GITHUB_EVENT_NAME === 'merge_group',
    get: path => JSON.parse(execFileSync('gh', ['api', `repos/${repository}/${path}`],
      { encoding: 'utf8', timeout: 15000, stdio: ['ignore', 'pipe', 'pipe'] }))
  })
  const evidence = result.run ? ` from https://github.com/${repository}/actions/runs/${result.run}` : ''
  console.log(`Commit ${sha} tree ${result.tree} checks ${result.mode}${evidence}`)
  appendFileSync(process.env.GITHUB_OUTPUT, `mode=${result.mode}\ntree=${result.tree}\n`)
}
