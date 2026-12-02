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

## Full repository scan

When a project is added (and on request: project page **Scan the whole repository**, or **Scan repository again** on the
scan entry), the default branch is scanned for potential issues without a pull request.

- Results live on the repository's scan entry (`kind = repo_scan`, number 0, shown as "Full repository scan" in the PR
  list). Findings are numbered `S-01`…; findings, solutions, discussion and Runbox work as for a pull request.
- Tokens stay bounded: the repository summary is the cached prefix, the prompt lists file paths only (200 largest source
  files), and the model reads code with at most `RepoScan:ToolCalls` (default 12) tool calls. At most 15 findings.
- The AI proposes solutions for the most severe findings (`RepoScan:MaxProposals`, default 5; info findings are skipped).
- A scan solution never commits straight to the default branch: only **new branch and PR** is offered.
- The scan entry follows pushes to the default branch, so drafts made on an older commit ask to be checked again.
- `RepoScan:OnConnect` (default true) turns the scan on connect off.

## Pull requests: Git state and tracking

- Each pull request shows its Git state (open, closed, merged). **Sync PRs** also refreshes pull requests closed or
  merged while no webhook arrived.
- **Run review again** re-runs the review of the current commit (and tracks the pull request again).
- **Stop tracking** removes a pull request from the tracked list: new commits are no longer reviewed automatically and it
  is hidden from the list (filter "Untracked" shows it). Data is kept; **Track again** undoes it.

## Repository access (roles)

Each repository's Git admins manage access on the project page, tab **Access** (`/v1/repos/{id}/access-control`).

- **Actions**: read, comment, ask AI (`ai_chat`), run review (`trigger`), Runbox, AI edits code (`ai_edit`: request other
  options, Runbox chat), edit code by hand, accept solutions, write to Git (`publish`), configure, manage access.
- **Roles**: four built-in roles (Viewer, Developer, Approver, Admin) whose actions can be changed but which cannot be
  deleted, plus custom roles.
- **Groups**: named sets of organization members per repository; a role can be given to a person or a group.
- **No role given** (directly or through a group): the defaults of the person's Git permission apply, as before.
- **Ceiling**: a role never exceeds the Git permission. Git read: read, comment and ask AI only; configure and manage
  access need Git admin. Git admins can always manage access, so nobody is locked out.
- Every change is audited (`repo_role.*`, `repo_group.*`, `repo_roles.assigned`).

## Scheduled scans and the PR list (update)

- The project's **Scan** tab (`GET /v1/repos/{id}/scan`) shows the latest findings, past scans and the next automatic scan.
  Repository admins press **Scan now** or set a schedule (`PUT /v1/repos/{id}/scan-settings`): manual (default), daily or
  weekly, at an hour in a time zone (default Asia/Ho_Chi_Minh). A scan queued for an old schedule is skipped.
- The scan entry is no longer in the PR list. Not tracked only stops automatic reviews: the PR stays listed, with a
  tracking filter (all / tracked / not tracked).
- Severity and verification from the AI are normalised before saving (unknown verification becomes `hypothesis`).

## Agent-written tests during review

When the repository has an environment profile, the verification planner may write its own tests for criteria no
configured scenario covers (`Review:GenerateTests`, default on), after reading the changed code with the repository tools:

- `playwright` (screens): route, viewport, steps; a screenshot (and trace) is always kept.
- `http` (APIs): method, path, body, expected status; the request and response are kept.
- `command` (terminal programs, libraries): command, optional input on stdin, expected output; the log keeps input, stdout,
  stderr, exit code and duration.

Each test may pick mock scenarios (`mocks: {mockId: scenario}`), switched while it runs. Tests run with the configured
ones on the runner, booted with the environment the AI set up. They are named `[AI] …`; a failing one becomes a finding.
Before running, tests are checked: at most 6, known kinds and steps only, paths inside the app (no other host), one-line
commands of at most 500 characters.
