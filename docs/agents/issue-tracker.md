# Issues and labels

## What an issue is for

Track confirmed bugs, agreed features, refactors and follow-up work in GitHub issues. A tiny fix you can
finish immediately, such as correcting a broken link, needs no new issue. Describe the problem, fix and
verification in the pull request. Link any existing issue. The same review and merge requirements apply.

Fix missed requirements and new regressions in the same pull request. For an independent finding,
trace the caller and compare with the base before opening a separate issue. Explain how it can happen in real
use and why it matters. Even rare failures count if they can lose or duplicate messages, affect the wrong
account or conversation, break a service limit, crash the app or lose saved data. Keep
[security reports](../../SECURITY.md) private.

When an idea is turned down, close its issue as not planned and explain why.

```powershell
gh issue close <n> --reason "not planned" --comment "<reason>"
```

Before proposing work, search open and closed issues.

```powershell
gh issue list --state all --search "<words>"
```

Issues are public, so their text follows the Privacy section of `AGENTS.md`. An issue never carries message bodies,
contact names, phone numbers, credentials or the names of test conversations. Use counts, states and allowlisted
names instead.

## Labels

An issue gets its labels when it is filed: a category and a state. Nothing is filed unlabeled and sorted later, so the
repository has no triage labels. An issue that is turned down is closed as not planned rather than labeled `wontfix`.

| Label             | Meaning                                                                                       |
| ----------------- | --------------------------------------------------------------------------------------------- |
| `bug`             | Something doesn't work as it should.                                                          |
| `enhancement`     | A new feature or a change to one.                                                             |
| `architecture`    | A refactor, or a proposal to move a rule into the module that should own it.                  |
| `tooling`         | The project's own tools.                                                                      |
| `ready-for-agent` | Agreed, with a brief, and built once the maintainer approves.                                 |
| `deferred`        | Waiting on a named event, such as a build reaching a server or a release. The body names it.  |
| `upstream`        | A pinned helper library has new upstream commits, or FFmpeg a newer release than the server image's. `upstream-watch.yml` files and closes these. |
| `go-watch`        | A new Go release or a govulncheck finding the helpers reach. `go-watch.yml` files and closes it. |

A `ready-for-agent` issue's brief states the current and the desired behavior, the acceptance criteria and what is out
of scope. An issue that needs a maintainer decision first carries the question in its body. Dependabot's pull
requests carry the labels Dependabot adds itself: `dependencies` and one for each package ecosystem.

Pick up an `architecture` issue when the maintainer names it. Use the agreed plan in the issue as the brief.

Pull requests from outside the project are not treated as feature requests and don't get these labels.

## Commands

`gh issue create` has timed out without output in a command sandbox. Check whether the issue exists
before retrying to avoid filing it twice.

```powershell
gh issue create --title "<title>" --label bug --label ready-for-agent --body-file <file>
gh issue view <n> --json number,title,body,labels,comments
gh issue list --state open --label <label> --json number,title,labels
gh issue comment <n> --body "<text>"
gh issue edit <n> --add-label <label> --remove-label <label>
gh issue close <n> --comment "<text>"
```

Work that takes more than about a day is split into sub-issues, each of which can ship alone. Create one with
`gh issue create --parent <parent>`, or attach an existing one with `gh issue edit <parent> --add-sub-issue <child>`
(`gh` 2.94 and later). Without sub-issues, put `Part of #<parent>` at the top of the child's body.

Issues and pull requests share one number sequence, so `#42` may be either. Try `gh pr view 42`, then
`gh issue view 42`.
