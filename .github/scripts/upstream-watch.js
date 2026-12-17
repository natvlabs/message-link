// Compares each helper's pinned upstream with upstream main and keeps one issue per upstream open while commits that
// touch the code the helper uses are ahead of the pin. The pin is the go.mod require line: for the copies in third_party it is
// the version they were copied from (their NATIVE_MESSAGES_PATCH.md), so moving a pin means updating that line too.
//
// What the server's image builds from a release archive has no module to compare, so its releases are watched instead
// (RELEASES): one issue stays open while a newer version than the pinned one exists.
//
// Notifications: the issue is assigned to the repository owner, so GitHub notifies them (email, if their settings
// allow) when it opens, and again on each comment. A comment is made only when new commits touch the code the helper uses or
// upstream tags a new release; commits elsewhere (the Matrix bridge layer, which the helper does not run) update the body quietly.
const fs = require('fs');

const WATCHED = [
  {
    repo: 'mautrix/gmessages', module: 'go.mau.fi/mautrix-gmessages', name: 'Google Messages',
    goMods: ['helpers/GoogleMessages/helper/go.mod'], paths: ['pkg/libgm'],
    patch: 'third_party/mautrix-gmessages/NATIVE_MESSAGES_PATCH.md',
  },
  {
    repo: 'mautrix/meta', module: 'go.mau.fi/mautrix-meta', name: 'Messenger and Instagram',
    goMods: ['helpers/Messenger/helper/go.mod', 'helpers/Instagram/helper/go.mod'],
    paths: ['pkg/messagix', 'pkg/instameow'],
    patch: 'third_party/mautrix-meta/NATIVE_MESSAGES_PATCH.md',
  },
  {
    repo: 'mautrix/gvoice', module: 'go.mau.fi/mautrix-gvoice', name: 'Google Voice',
    goMods: ['helpers/GoogleVoice/helper/go.mod'], paths: ['pkg/libgv'],
  },
];
const RELEASES = [
  {
    repo: 'FFmpeg/FFmpeg', name: 'FFmpeg', tags: 'tags/n', tag: /^refs\/tags\/n(\d+(?:\.\d+)+)$/,
    file: 'docker/messages-server/Dockerfile', pin: /^ARG FFMPEG_VERSION=(\d+(?:\.\d+)+)\r?$/m,
    use: 'It decodes videos strangers send, for the Linux server\'s video stills, so a release with security fixes is taken promptly: ' +
      '[security fixes by version](https://ffmpeg.org/security.html).',
    move: 'change `FFMPEG_VERSION` and `FFMPEG_SHA256` together, after checking the archive\'s signature ' +
      '([downloads](https://ffmpeg.org/download.html)). The image\'s build attacks the isolation and decodes the samples again.',
  },
];
// The upstream module's own dependency files. A commit that only bumps a library the watched code calls (whatsmeow, req)
// changes what the helper runs as surely as one in the watched directories; watching the directories alone would miss it
// and could even close an open issue.
const DEPENDENCIES = ['go.mod', 'go.sum'];
const LABEL = 'upstream';
const MAX_LISTED = 40;
const ZWSP = String.fromCharCode(0x200b);

function pinnedVersion(goMod, module) {
  const text = fs.readFileSync(goMod, 'utf8');
  const escaped = module.replace(/[.\-]/g, '\\$&');
  const match = text.match(new RegExp(`^\\s*(?:require\\s+)?${escaped}\\s+(v\\S+)`, 'm'));
  if (!match) throw new Error(`${goMod} has no require line for ${module}`);
  return match[1];
}

// A pseudo-version ends in the commit's 12-character prefix; anything else is a tag.
function refOf(version) {
  const pseudo = version.match(/(?:^|[-.])\d{14}-([0-9a-f]{12})$/);
  return pseudo ? pseudo[1] : version.replace(/\+incompatible$/, '');
}

// Upstream commit messages must not mention people or link issues from this repository.
function inert(text) {
  return text.replace(/@/g, `@${ZWSP}`).replace(/#(?=\w)/g, `#${ZWSP}`);
}

// A subject is rendered as Markdown in the issue, so it must not carry markup either: an HTML comment could pose as this
// watch's own marker, and a link would put an upstream author's address in this repository's issue.
function inertSubject(text) {
  return inert(text).replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/[[\]]/g, m => `\\${m}`);
}

function commitLine(c) {
  const subject = inertSubject(c.commit.message.split('\n')[0]);
  const date = (c.commit.committer?.date ?? c.commit.author?.date ?? '').slice(0, 10);
  return `- [\`${c.sha.slice(0, 7)}\`](${c.html_url}) ${date} ${subject}`;
}

function commitList(commits) {
  const shown = commits.slice(-MAX_LISTED).reverse().map(commitLine);
  const hidden = commits.length - shown.length;
  return shown.join('\n') + (hidden > 0 ? `\n- ...and ${hidden} older` : '');
}

// What a commit counts as relevant for: the code the helper uses and the module's dependency files.
function watchedPaths(w) {
  return [...w.paths, ...DEPENDENCIES];
}

// The require lines (and go/toolchain lines) the comparison changes in the upstream go.mod, as "+ module version" and
// "- module version"; empty when go.mod did not change or GitHub gave no patch for it.
function moduleChanges(files) {
  const goMod = (files ?? []).find(f => f.filename === 'go.mod');
  if (!goMod?.patch) return [];
  return goMod.patch.split('\n')
    .filter(l => /^[+-](?![+-]{2})/.test(l))
    .map(l => `${l[0]} ${l.slice(1).trim().replace(/^require\s+/, '')}`)
    .filter(l => /^[+-] (?:\S+\s+v\S+|go\s+\S+|toolchain\s+\S+)/.test(l))
    .map(inert);
}

function marker(repo, state) {
  return `<!-- upstream-watch repo=${repo} head=${state.head} release=${state.release} ` +
    `relevant=${state.relevant.join(',')} -->`;
}

// The marker is the body's last line; anchoring there means a look-alike earlier in the body is never read.
function readMarker(body, repo) {
  const match = (body ?? '').match(new RegExp(
    `<!-- upstream-watch repo=${repo.replace('/', '\\/')} head=(\\S*) release=(\\S*) relevant=(\\S*) -->\\s*$`));
  if (!match) return null;
  return { head: match[1], release: match[2], relevant: new Set(match[3].split(',').filter(Boolean)) };
}

async function ensureLabel(github, owner, repo) {
  try {
    await github.rest.issues.getLabel({ owner, repo, name: LABEL });
  } catch (e) {
    if (e.status !== 404) throw e;
    await github.rest.issues.createLabel({
      owner, repo, name: LABEL, color: '5319e7',
      description: 'A pinned helper library has moved on upstream',
    });
  }
}

async function latestRelease(github, owner, repo) {
  try {
    const { data } = await github.rest.repos.getLatestRelease({ owner, repo });
    return { tag: data.tag_name, url: data.html_url, date: (data.published_at ?? '').slice(0, 10) };
  } catch (e) {
    if (e.status === 404) return null;
    throw e;
  }
}

async function check(github, context, core, w, openIssues) {
  const [owner, repo] = w.repo.split('/');
  const pins = w.goMods.map(f => ({ file: f, version: pinnedVersion(f, w.module) }));
  const version = pins[0].version;
  const mismatch = pins.filter(p => p.version !== version);
  const ref = refOf(version);

  const { data: info } = await github.rest.repos.get({ owner, repo });
  const branch = info.default_branch;
  const { data: cmp } = await github.rest.repos.compareCommitsWithBasehead({
    owner, repo, basehead: `${ref}...${branch}`, per_page: 100,
  });
  const ahead = cmp.ahead_by > 0
    ? await github.paginate(github.rest.repos.compareCommitsWithBasehead,
      { owner, repo, basehead: `${ref}...${branch}`, per_page: 100 }, r => r.data.commits)
    : [];
  const aheadShas = new Set(ahead.map(c => c.sha));
  const head = ahead.at(-1)?.sha ?? cmp.merge_base_commit.sha;

  // Path-filtered history since a month before the merge base, intersected with what is ahead of the pin. The margin
  // covers commits whose dates predate their landing on main; the intersection drops anything older.
  const since = new Date(Date.parse(cmp.merge_base_commit.commit.committer.date) - 30 * 86400000).toISOString();
  const watched = watchedPaths(w);
  const relevantShas = new Set();
  for (const path of watched) {
    const touched = await github.paginate(github.rest.repos.listCommits,
      { owner, repo, sha: branch, path, since, per_page: 100 });
    for (const c of touched) if (aheadShas.has(c.sha)) relevantShas.add(c.sha);
  }
  const relevant = ahead.filter(c => relevantShas.has(c.sha));
  const release = await latestRelease(github, owner, repo);

  const existing = openIssues.find(i => readMarker(i.body, w.repo));
  core.info(`${w.repo}: pin ${version}, ${ahead.length} ahead, ${relevant.length} touch ${watched.join(', ')}`);

  if (relevant.length === 0) {
    if (existing) {
      await github.rest.issues.createComment({
        ...context.repo, issue_number: existing.number,
        body: `Nothing ahead of the pin (\`${version}\`) touches ${watched.map(p => `\`${p}\``).join(' or ')} any more. Closing.`,
      });
      await github.rest.issues.update({ ...context.repo, issue_number: existing.number, state: 'closed' });
    }
    return;
  }

  const state = { head, release: release?.tag ?? '', relevant: relevant.map(c => c.sha.slice(0, 12)) };
  const compareUrl = `https://github.com/${w.repo}/compare/${ref}...${branch}`;
  const changes = moduleChanges(cmp.files);
  const lines = [
    `Upstream [${w.repo}](https://github.com/${w.repo}) (${w.name}) has moved on from the pin.`,
    '',
    `- **Pin:** \`${version}\` in ${pins.map(p => `\`${p.file}\``).join(', ')}`,
    ...mismatch.map(p => `- **Pins disagree:** \`${p.file}\` has \`${p.version}\``),
    `- **Ahead on \`${branch}\`:** [${ahead.length} commits](${compareUrl}), ` +
      `**${relevant.length}** touching ${watched.map(p => `\`${p}\``).join(' or ')} (the code the helper uses, or its dependencies). ` +
      'The rest are the Matrix bridge layer, which the helper does not run.',
    release ? `- **Latest release:** [${release.tag}](${release.url}) (${release.date})` : '- **Latest release:** none',
    w.patch ? `- **Local changes to carry over when moving the pin:** \`${w.patch}\`` : null,
    '',
    `### Commits touching the code the helper uses (newest first)`,
    '',
    commitList(relevant),
    '',
    ...(changes.length > 0 ? ['### Module lines changed in upstream `go.mod`', '', '```diff', ...changes, '```', ''] : []),
    'This issue closes by itself once nothing ahead of the pin touches that code. Updated daily by ' +
      '`.github/workflows/upstream-watch.yml`.',
    '',
    marker(w.repo, state),
  ].filter(l => l !== null);
  const body = lines.join('\n');
  const title = `Upstream ${w.repo}: ${relevant.length} commit${relevant.length === 1 ? '' : 's'} ahead of the pin in the code the helper uses`;

  if (!existing) {
    const { data: created } = await github.rest.issues.create({
      ...context.repo, title, body, labels: [LABEL], assignees: [context.repo.owner],
    });
    core.info(`${w.repo}: opened #${created.number}`);
    return;
  }

  const previous = readMarker(existing.body, w.repo);
  const fresh = relevant.filter(c => !previous.relevant.has(c.sha.slice(0, 12)));
  const newRelease = release && release.tag !== previous.release && release.tag !== version;
  await github.rest.issues.update({ ...context.repo, issue_number: existing.number, title, body });
  if (fresh.length > 0 || newRelease) {
    const parts = [];
    if (fresh.length > 0) parts.push(`${fresh.length} new commit${fresh.length === 1 ? '' : 's'} touching the code the helper uses:\n\n${commitList(fresh)}`);
    if (newRelease) parts.push(`Upstream released [${release.tag}](${release.url}) (${release.date}).`);
    await github.rest.issues.createComment({ ...context.repo, issue_number: existing.number, body: parts.join('\n\n') });
    core.info(`${w.repo}: commented on #${existing.number}`);
  }
}

// By number, part by part: 9.10 is after 9.9, and 9.1.1 after 9.1.
function compareVersions(a, b) {
  const [x, y] = [a, b].map(v => v.split('.').map(Number));
  for (let at = 0; at < Math.max(x.length, y.length); at++) {
    const difference = (x[at] ?? 0) - (y[at] ?? 0);
    if (difference !== 0) return difference;
  }
  return 0;
}

// Every release newer than the pin is named, not only the newest: a fix for the pinned line can come after a newer line began.
async function checkRelease(github, context, core, w, openIssues) {
  const [owner, repo] = w.repo.split('/');
  const pinned = fs.readFileSync(w.file, 'utf8').match(w.pin)?.[1];
  if (!pinned) throw new Error(`${w.file} names no version of ${w.name}`);
  const refs = await github.paginate(github.rest.git.listMatchingRefs, { owner, repo, ref: w.tags, per_page: 100 });
  const versions = refs.map(r => r.ref.match(w.tag)?.[1]).filter(Boolean);
  // A renamed tag would otherwise read as "nothing newer", for good.
  if (!versions.includes(pinned)) throw new Error(`${w.repo} has no tag for the pinned ${pinned}`);
  const newer = versions.filter(v => compareVersions(v, pinned) > 0).sort(compareVersions).reverse();
  const existing = openIssues.find(i => readMarker(i.body, w.repo));
  core.info(`${w.repo}: pin ${pinned}, ${newer.length} newer`);

  if (newer.length === 0) {
    if (!existing) return;
    await github.rest.issues.createComment({ ...context.repo, issue_number: existing.number, body: `${w.name} ${pinned} is the newest release. Closing.` });
    await github.rest.issues.update({ ...context.repo, issue_number: existing.number, state: 'closed' });
    return;
  }

  const title = `Upstream ${w.repo}: ${newer[0]} is out, the server's image has ${pinned}`;
  const body = [
    `- **Pin:** ${w.name} ${pinned} in \`${w.file}\``,
    `- **Newer:** ${newer.join(', ')}`,
    '',
    w.use,
    '',
    `To move: ${w.move}`,
    '',
    'This issue closes by itself once the pin is the newest release. Updated daily by `.github/workflows/upstream-watch.yml`.',
    '',
    marker(w.repo, { head: '', release: newer[0], relevant: newer }),
  ].join('\n');
  if (!existing) {
    const { data: created } = await github.rest.issues.create({ ...context.repo, title, body, labels: [LABEL], assignees: [context.repo.owner] });
    core.info(`${w.repo}: opened #${created.number}`);
    return;
  }
  const told = readMarker(existing.body, w.repo).relevant;
  const fresh = newer.filter(v => !told.has(v));
  await github.rest.issues.update({ ...context.repo, issue_number: existing.number, title, body });
  if (fresh.length > 0) await github.rest.issues.createComment({ ...context.repo, issue_number: existing.number, body: `${w.name} released ${fresh.join(', ')}.` });
}

module.exports = async ({ github, context, core }) => {
  await ensureLabel(github, context.repo.owner, context.repo.repo);
  const openIssues = await github.paginate(github.rest.issues.listForRepo,
    { ...context.repo, state: 'open', labels: LABEL, per_page: 100 });
  let failed = 0;
  for (const [w, look] of [...WATCHED.map(w => [w, check]), ...RELEASES.map(w => [w, checkRelease])]) {
    try {
      await look(github, context, core, w, openIssues);
    } catch (e) {
      failed++;
      core.error(`${w.repo}: ${e.message}`);
    }
  }
  // A failed run is itself a notification: GitHub emails whoever last changed the schedule.
  if (failed > 0) core.setFailed(`${failed} upstream check(s) failed`);
};
// For upstream-watch.test.js, which runs them against a stand-in for GitHub.
Object.assign(module.exports, { WATCHED, RELEASES, check, checkRelease, moduleChanges, watchedPaths, commitLine, readMarker });
