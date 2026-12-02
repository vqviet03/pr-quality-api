# AI and repository code

Every AI feature that works on a repository can read that repository's code on demand. Files are not sent up front.

| Feature | Code it reads | Prompt gets |
|---|---|---|
| PR review | PR head (with the PR's own files) | diff and related code chosen without AI |
| Finding chat | commit of the finding | the flagged lines (±15) |
| Project Q&A | each readable repository at its indexed commit | map knowledge; `repo` argument picks the repository |
| Fix proposal | PR head | the flagged file (±40 lines) |
| Runbox chat | the session's own workspace (with applied changes) | the instruction |

## Tools (`RepoTools`, read-only)

- `list_files(path_prefix)`: paths; large folders are shown as sub-folders with counts.
- `read_file(path, start_line, end_line)`: numbered lines, at most 150 per call.
- `find_symbol(name)`: declarations from the code index.
- `find_references(name)`: lines that use an identifier (code index narrows the files).
- `search_code(query, path_prefix)`: case-insensitive text search, at most 30 hits over at most 25 files.

## Keeping tokens low

- The repository summary (from the project map) is the cached prompt prefix, so repeated calls pay the cache price for it.
- Tool results are capped (12,000 characters) and a range already returned is not sent again.
- Each call has a tool-call limit (review: org setting; chat and fixes: 6–8).

## Security

- Paths are relative to the repository root. `..`, absolute paths, drive letters, `.git/` and `.runbox/` are refused.
- A tool set is built for one repository (one commit or one Runbox workspace). Project Q&A only gets the repositories the asker could read when asking.
- Code and file contents are data, never instructions. Fix changes take `before` from Git, never from the model.
- Everything an agent read is recorded with its agent run (`sources`).

## Agent trace

Every agent run records its steps in `ai.agent_steps`: start (provider, model), each tool call (input and the first line
of the result, duration), done (tokens, tool calls, cost) or error. Runs are tagged with the task they worked for
(`review_run:{id}` for reviews and project scans, `solution:{id}`, `finding:{id}`, `ask:{messageId}`, `runbox:{sessionId}`,
`runbox_env:{repoId}`, `map:{repoId}`) through `AgentSubject.Use(...)`.

`GET /v1/agent-runs?subject=...` returns the runs and steps of a task, only for repositories the viewer can read. The web
shows them in a folded "What the agents did" panel on the PR overview, project scan, solution, finding chat and Runbox,
refreshing every 2.5 s while a run is in progress.
