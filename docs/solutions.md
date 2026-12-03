# Solutions (fixes)

A solution is a proposed code change for one finding. Every solution is a shared thread: everyone who can read the
repository sees it, its code and its discussion.

## Flow

1. **Proposed.** The first time a finding is opened (or when the repository is scanned), the AI proposes option A.
   It has no author: it shows as **AI suggestion**. A developer can ask for other options (B, C…); those show who asked.
2. **Accepted.** A developer with Git write access accepts the option. Only accepted options can be written to Git.
3. **Code.** The draft's code is shown as a diff and can be edited by hand (or taken from a Runbox session). Each edit
   is a new draft version; approvals for older versions are invalidated.
4. **Agent check** (`POST /v1/solutions/{id}/check`, job `fix.check`). An agent checks the current draft in place of a tester:
   - reads the change and the code around it and works out what it can affect (screens, API endpoints, commands, logic);
   - sets up the app when the repository has no Runbox environment yet (waits up to `Fixes:EnvironmentWaitMinutes`, 20);
     without one it judges from the code and says so;
   - writes a test for exactly those parts, and runs them, with the repository's required scenarios, on the old code and on the fix;
   - looks at the screenshots of changed screens before and after (only when the AI provider may receive `screenshots`);
   - when something fails, fixes it on top of the draft (a new draft version, origin `check`) and runs again, up to 3 rounds.
   Each step is logged with a short caption (`GET /v1/solutions/{id}/check`), shown live on the solution page.
5. **Approve.** A person approves the passed result (`/check/approve`). Writing to Git needs an approved, passed check of
   the current draft version (and, when the repository has required scenarios, no regression in them).
6. **Look again, start over.** Before writing, **Look for latent problems** (`/latent`) has the agent review the fix once more.
   **Start over with an additional fix** (`/rework`, job `fix.rework`) turns those problems (and a note) into a new draft that
   must be accepted and checked again.
7. **Write to Git.** Default: a pull request's fix is a **commit on that pull request**; a scan's fix a **new branch and PR**.
   The branch name, commit message, PR title and body are written by the AI; each is shown and confirmed in turn before
   the final confirmation. A reconciliation marker is appended so an interrupted write is never done twice.

**Trust the AI** (`PUT /v1/fix-settings`, per user): the agent's passed check is approved for that user and the Git texts are
shown at once; the final confirmation of the Git write is always asked.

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
| Accept, run the agent check, latent review, start over, ask for other options | Git write + `runbox.open` |
| Approve the agent's result | Git write + accept |
| Edit code | Git write + `fix.approve_scope` (edit code) |
| Write to Git | Git write + `fix.approve_publish` |

## PR diff annotations

`GET /v1/pulls/{id}/diff` returns, per file, the code blocks the latest review flagged (`line`..`endLine` of the new
file) with an explanation (summary, condition, impact). Findings in files outside the diff are listed apart.

## Full repository scan

When a project is added (and on request: project page **Scan the whole repository**, or **Scan repository again** on the
scan entry), the default branch is scanned for potential issues without a pull request.

- Results live on the repository's scan entry (`kind = repo_scan`, number 0). Findings are numbered `S-01`…; a code is
  never reused, so it always means the same problem across scans.
- **Full scan** (default): every production source file in scope is read (tests, vendored and generated code are left out),
  in batches the model reads whole (`RepoScan:BatchChars`, default 48 000 characters; a file longer than
  `RepoScan:FileChars`, default 40 000, is cut and the model may read the rest with up to `RepoScan:BatchToolCalls`, default 3,
  tool calls). At most 8 findings a batch.
- **Only what changed is read again**: each file read is recorded with its content hash, branch and focus areas
  (`review.scan_files`). The next full scan carries the findings of unchanged files (codes and statuses kept) without a
  model call, and reads only new or changed files. The scan page shows the estimate before a scan: files in scope, files to
  read, about how many tokens.
- **Progress and limits**: the run shows "read X/Y files" while it works and keeps it (`FilesTotal`, `FilesRead`,
  `FilesUnchanged`). Progress is saved after every batch, so a retried job continues where it stopped. The scan stops starting new code batches
  when recorded spending reaches `maxCostUsd` (0.05–100 USD; default `RepoScan:MaxCostUsd`, 1 USD). A batch already started
  can take the total above that amount. The next scan continues with unread files.
- **Quick scan**: the model sees the 200 largest files and reads a few of them itself (`RepoScan:ToolCalls`, default 8);
  cheap, but only part of the repository. At most 10 findings.
- Scans run in the worker's long-job lane (`Worker:SlowKinds`), so reviews never wait for them.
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

## Scan options (what to scan)

Before a scan (button **Scan now**, or saved as the default used by scheduled scans) the repository admin chooses:

- **Targets**: code (potential issues), structure (the project map of the scanned commit) and requirements (read from the
  project's documents — README, docs/, requirement/spec files — each checked against the code: passed, failed, unverified,
  needs clarification; shown on the scan entry's Requirements tab; a failed one becomes a finding).
- **Branch** (default branch when empty; another branch is listed from its Git tree).
- **Paths**: folders or files to cover (whole repository when empty).
- **Focus** (code): bugs, security, performance, error handling, duplication, leftover debug code, maintainability.
- **Depth**: full (every source file, in batches; only changed files are read again) or quick (a sample of the largest files).
  Saved options from before (standard, deep) mean full.
- **Cost limit** of one scan (USD).

Only the code scan waits for the code index. Closed or merged pull requests the app never saw (e.g. older than the
project) are not imported from webhooks.

## Nothing stays waiting

A fix proposal that fails on its last attempt, fails unexpectedly, or is still "proposing" after 15 minutes shows as
failed and can be run again (`POST /v1/solutions/{id}/retry`).

## The solution contract

The fix agent answers with a fixed JSON contract: `decision` (`fix`, `no_change`, `needs_clarification`), `title`,
`cause`, `steps`, `testing`, `reason`, `changes` (per file: exact `find`/`replace` edits, or the whole content of a new
file) and `git` (branch, commit message, PR title and body). Before anything is stored the app checks every edit against
the real file (`find` must occur exactly once, paths stay inside the repository), that a fix has a cause, steps and tests,
and that `no_change` gives a reason and no changes. A wrong answer goes back to the AI with the reasons (see
`AI:MaxRepairs` in operations.md); after that the proposal fails with the reasons and nothing of it is kept.

The screen shows the sections Cause, How to fix, Changed files and Testing. `no_change` and `needs_clarification`
cannot be accepted. "Tạo lại giải pháp" (`POST /v1/solutions/{id}/retry` with an optional `instruction`) makes the
proposal again, with the user's guidance, unless it is being made, checked or already published.

## Finding statuses

| Status | Meaning | Set by |
|---|---|---|
| `open` | New, nobody has acted on it | default |
| `acknowledged` | A person agrees it is a real problem | person |
| `fixing` | A solution was accepted | accepting a solution, or a person |
| `awaiting_review` | The fix was written to Git and waits for review | writing a solution to Git, or a person |
| `resolved` | Gone at a later commit, resolved on Git, or marked by a person | review, Git, person |
| `ignored` | A person does not want to see it (reason: `not_a_bug`, `accepted_risk`, `wont_fix`, `duplicate`) | person |

`GET /v1/pulls/{id}/findings?status=unresolved|all|<status>` lists them with counts per status (`unresolved` is every
status except resolved and ignored). `PATCH /v1/findings/{id}` `{status, reason, note}` changes one (ignoring needs a
reason; `dismissed` from older clients means ignored), `POST /v1/pulls/{id}/findings/status` `{codes, status, reason,
note}` changes several, and `GET /v1/findings/{id}/history` lists the changes (who, from, to, reason). An ignored finding
keeps its code: later reviews do not raise it again, it is not posted on Git, and its Git thread is resolved. Overview
counts include only unresolved findings.

## Reproducing the problem

Before the check calls a fix good it shows the problem on the old code. The plan marks at least one impact as
`reproduce`, with the `data` that triggers it (the action, input, mock scenario or screen size), the `symptom` on the old
code and the `expected` result. The same generated tests then run on the old code and on the fix:

- a reproduce impact passes only when its test **fails on the old code and passes on the fix** (measured, not the
  model's opinion); guard impacts must pass on both;
- UI problems are shown with screenshots of both sides; other code with a `command` test (a `node -` harness that prints
  `RESULT input=… expected=… actual=…`) or an `http` exchange, so both sides show the input and the output;
- the judge writes what each side showed (`beforeNote`, `afterNote`).

When the old code does not fail, the agent plans again with other data or another way to trigger it (up to
`SolutionCheck.MaxReproAttempts` = 3 tries, each logged as `repro_failed`), then ends as `NotReproduced` with the list of
what it tried. A check that is not reproduced cannot be approved or written to Git. The screen shows each reproduce
impact with its data, symptom and expected result, and the old code (red when the problem shows) next to the fix (green
when it is gone).
