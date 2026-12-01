# Solutions (fixes)

A solution is a proposed code change for one finding. Every solution is a shared thread: everyone who can read the
repository sees it, its code and its discussion.

## Flow

1. **Proposed.** The first time a finding is opened (or when the repository is scanned), the AI proposes option A.
   It has no author: it shows as **AI suggestion**. A developer can ask for other options (B, C…); those show who asked.
2. **Accepted.** A developer with Git write access accepts the option. Only accepted options can be written to Git.
3. **Code.** The draft's code is shown as a diff and can be edited by hand (or taken from a Runbox session). Each edit
   is a new draft version; approvals for older versions are invalidated.
4. **Required checks.** When the repository has required scenarios, the draft must pass them (before/after comparison).
5. **Write to Git.** Choose **new branch and PR** (a PR into the pull request's branch) or **commit to the current branch**.
   The branch name, commit message, PR title and body are written by the AI and editable before writing. A
   reconciliation marker is appended so an interrupted write is never done twice.

## Scope and safety

- There is no scope step: a solution is always limited to its repository. Paths with `..`, absolute paths, `.git/`
  and `.runbox/` are refused when a draft is created, edited, verified or written.
- `Before` of every file always comes from Git, never from the model or the browser.
- Branch names are checked (`fix/x`, no `..`, no leading `-` or `/`, no `.lock`, no `@{`) and must differ from the PR's branches.
- The Git write is bound to the patch hash, base commit, action, Git texts and approver, and expires after 30 minutes.

## Permissions

| Action | Needs |
|---|---|
| Read, comment | Git read access |
| Accept, run checks, ask for other options | Git write + `runbox.open` |
| Edit code | Git write + `fix.approve_scope` (edit code) |
| Write to Git | Git write + `fix.approve_publish` |

## PR diff annotations

`GET /v1/pulls/{id}/diff` returns, per file, the code blocks the latest review flagged (`line`..`endLine` of the new
file) with an explanation (summary, condition, impact). Findings in files outside the diff are listed apart.
