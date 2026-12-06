# Runbox VM runner

Runbox, verification runs and solution checks run repository apps on a **standard VM** (`e2-standard-4`: 4 vCPU, 16 GB RAM plus 2 GB swap, 10 GB initial disk). It is a separate machine from the API VM, whose size does not change. It is the only runner: Cloud Run is no longer deployed unless the repository variable `RUNNER_CLOUD_RUN` is `true`, and the deploy removes the `prq-runner` service otherwise. The API turns the VM on for a run and stops it after 15 idle minutes, keeping the disk. A stopped VM is billed only for its disk. Cloud Run (1 vCPU, 2 GiB, one instance) was too small for `npm install` and a dev server, and returned `429 Rate exceeded` under load.

The VM mode is process-local. Keep it on only while one API process owns the workspace queue, which is how `deploy/vm` runs.

## Setup (once per Google Cloud project)

Every setting is a script in `deploy/runner-vm/`, so a new project or environment is set up the same way.

1. A project owner runs this in Cloud Shell, after `deploy/vm/gcp-create.sh`:

   ```bash
   bash deploy/runner-vm/setup-gcp.sh <project-id> [region]
   ```

   It is idempotent. It creates:
   - the `prq-runner-vm` service account, which may only pull images from the `prq` repository;
   - a firewall rule that opens port 8080 to the API VM (tag `prq-vm`) only;
   - a fixed private address;
   - a custom role that lets the API VM get, start and stop the runner VM, and nothing else;
   - deploy-account rights to create and update that one VM.

   It also sets the GitHub variable `RUNNER_VM_ENABLED=true`.
2. The next deploy (`.github/workflows/deploy.yml`, step **Runner VM**) runs `deploy/runner-vm/provision.sh`. That script creates the VM on the first deploy and, on later deploys, only points the VM's metadata at the new runner image. The script writes the `Runner__Vm__*` settings into the API's `.env`, including a generated runner token that is never committed. If the step fails, the deploy stops and the API keeps its previous release (with `RUNNER_CLOUD_RUN=true` it continues on Cloud Run instead).
3. On every boot, `deploy/runner-vm/startup.sh` does the following:
   - installs Docker once and adds the 2 GB swap;
   - blocks the metadata server for containers;
   - prunes old images, and clears the dependency caches when the disk is over 85% full;
   - pulls the runner image named in metadata when it changed and starts it on the private address. If extraction runs out of space, it discards unused runner images and dependency caches, then retries the pull. If it still fails, provisioning expands the retained disk by 20 GB at a time, up to `PRQ_RUNNER_MAX_DISK_GB` (80).
   - starts the runner container with `SYS_ADMIN` and `NET_ADMIN` and `Runner__Sandbox=linux`, so each workspace gets its own network namespace. Repository code still runs as an unprivileged per-workspace uid without those capabilities. When the container options change (`RUN_CONFIG` in the script), the container is recreated; `provision.sh` stops a running VM when the script changed, so the next boot uses the new options. When the bootstrap changes, deployment boots the VM and verifies the release-specific serial readiness marker before installing the API. The probe verifies that a fresh network namespace can bring up loopback. The API waits briefly if the old container answers during boot and requires Linux isolation before preparing a workspace.

Overrides for `provision.sh` (environment variables): `ZONE`, `PRQ_RUNNER_MACHINE` (default `e2-standard-4`), `PRQ_RUNNER_DISK_GB` (default `40`), `PRQ_RUNNER_MAX_DISK_GB` (default `80`, at most 100), `PRQ_RUNNER_SPOT` (default `false`; `true` for a cheaper Spot VM Google may stop). Each deploy brings the kept VM to these values: it stops the VM once, changes the machine type and provisioning model, and grows (never shrinks) the disk. To turn the VM off, set `RUNNER_VM_ENABLED=false` together with `RUNNER_CLOUD_RUN=true` and deploy; with neither the deploy refuses to run, so the API is never left without a runner.

## Behaviour

- **First run after idle:** the VM boots in about one minute. The run log says "Đang bật máy chạy thử…".
- **Several runs at once:** the VM runs up to 2 workspaces at a time by default. An organization admin sets 1 to 4 under **Quản trị → Máy chạy thử** (`execution.runner_settings.MaxSessions`, default `Runner__Vm__MaxSessions`). A run beyond that waits, and its log says "Đang chờ máy chạy thử…". After 20 minutes of waiting (10 for a verification run, which the job retries later) it stops with the reason.
- **Capacity:** Google may refuse to start the VM (stockout), and with `PRQ_RUNNER_SPOT=true` may also stop it during a run (preemption). Nothing is retried blindly: the agent reads the failure and the person chooses to wait and retry, retry now or stop (an agent's own run waits and retries once by itself first). See "Lỗi do máy chạy thử hoặc mạng" in `docs/runbox-environments.md`.
- **Retries:** an organization admin sets how many times a failed step is tried again (0–10, default 4) under **Quản trị → Máy chạy thử** (`execution.runner_settings.MaxRetries`, default `Runner:MaxRetries`). A failure waits 10 minutes for a choice (`Runner:DecisionMinutes`), then the run stops.
- **Idle stop:** an organization admin sets how long the VM stays on after the last workspace on it ended, under **Quản trị → Máy chạy thử**. The range is 0 (stop at once) to 60 minutes. The setting is stored in `execution.runner_settings` and applies within seconds, without a deploy. Without a setting, `Runner__Vm__IdleMinutes` applies (15 from `provision.sh`). The VM is never stopped while a workspace is on it or waiting for it.
- **Disk:** setup that reports `ENOSPC`, while it is the only workspace on the VM (growing restarts the VM), can grow the disk by 10 GB, up to 20 GB. Existing larger disks are retained and cannot grow further. The API VM's account needs `compute.disks.resize` for this (re-run `setup-gcp.sh`); otherwise only the deploy grows the disk.
- **Cost:** Persistent disk cost depends on the retained disk size and region. Running time is billed at the standard price for 4 vCPU and 16 GB plus an ephemeral IP, roughly $0.15–0.20 an hour depending on the region. The VM stops after 15 idle minutes; a stopped VM incurs no compute charge.
- **Transient runner errors (429/502/503/504):** retried with backoff. Environment restarts wait 5, 15, 30 and 45 seconds, and the log says why.

## Template mode (alternative)

Instead of `provision.sh`, the API can create the VM itself from an instance template (`Runner__Vm__Template`) with no service account and no public IP, described below.

### Template configuration

1. Build a Compute Engine runner image with the RunnerHost from this release, Node and Playwright Chromium. Run it at boot with `Runner__Sandbox=linux` and a persistent workspace/cache root. Configure the guest to grow the boot filesystem when the disk is enlarged.
2. Create a global instance template using that image and a **10 GB** boot disk. Disable boot disk auto-delete. Give the template one private network interface, no public IP and no attached service account. Permit VPC ingress to the guest's HTTPS runner endpoint only from the controller. Deny guest access to metadata and internal services from workspace users. Limit dependency downloads to your package proxy or approved registries. Do not expose a privileged Docker socket to repository processes. Configure a Compute Engine maximum run duration with stop as the termination action if you need a limit independent of the controller.
3. Configure a runner-side HTTPS endpoint with a trusted certificate and set `Runner__Service__Token` via protected image/guest configuration. Keep the token off of workspace files and out of instance metadata. Configure the following values on the **controller**, keeping the token in its secret store.

| Controller variable | Value |
| --- | --- |
| `Runner__Mode` | `remote` |
| `Runner__Remote__Url` | Existing Cloud Run endpoint |
| `Runner__Vm__Enabled` | `true` |
| `Runner__Vm__Project` | Google Cloud project ID |
| `Runner__Vm__Zone` | Zone for the managed VM and boot disk |
| `Runner__Vm__Instance` | Dedicated name, distinct from the API VM |
| `Runner__Vm__Template` | Name of the global instance template |
| `Runner__Vm__Url` | Private HTTPS URL for that dedicated VM |
| `Runner__Vm__Token` | Same token as the VM runner service |
| `Runner__Vm__IdleMinutes` | Optional, defaults to 5 |

The controller uses the Google access token from its metadata service. Give its service account permission to read/use the template, create/read/start/stop the dedicated instance, read/resize its boot disk and read zonal operations. Template deployment and compute credentials are prerequisites; the application does not grant itself IAM permissions.

A VM profile reserves the dedicated instance. An existing stopped VM is started, and a missing VM is created from the template. Setup reporting `ENOSPC` retries with the next disk size, up to 20 GB. When the reservation ends, the workspace is removed and the idle controller stops the instance while retaining the disk.

## Browser role fixtures

A repository administrator can put `runnerKind: "vm"` into the existing Runbox profile editor. With VM mode enabled, the setup agent may also select it for a repository requiring the VM image's preinstalled tooling. Add named entry objects to the profile's `browserRoles` map for test-only accounts. Each entry needs `loginRoute`, a bounded array of `fill` and `click` steps, and `verifySelector` with `verifyText` to confirm which account the app signed in. Use fake credentials. Project users with configuration access can edit these fixtures.

A saved Playwright scenario can set `config.role` to a configured name. The review planner receives the configured names and can reference one in a generated test. Each scenario opens a fresh browser context, signs in and verifies the role before enabling trace capture. The browser only navigates the app under test. Tests can interact with forms, assert visibility and check that a downloadable file arrives. Seed and reset application data through repository mocks or a test-only database owned by the workspace.

The solution-check agent can reuse these roles for its before/after runs. On a single managed VM, the second job waits in the queue. Replay frames start after role verification, and an incomplete runner execution stops the check without turning the setup issue into a code-fix instruction.

Deploy verifies Linux network isolation and a real npm tarball download on the VM before promoting a new runner image or bootstrap. The runner uses public DNS for dependency downloads because GCE's default resolver shares the blocked metadata IP. Runtime workspaces continue to use a loopback-only network namespace. To inspect a failed boot, dispatch **deploy** with `inspect_runner_boot`. To restore only the runner VM with an already-built image, dispatch it with `recover_runner_release` set to the existing release tag.

## Staging acceptance

- Run a job requiring the VM with no instance present and confirm creation, readiness, a browser result, workspace cleanup and idle stop.
- Run another job and confirm it uses the same VM and retained disk.
- Simulate insufficient workspace disk during setup and verify the guest sees 15 GB, then 20 GB on subsequent growth. Verify another shortage surfaces a blocked setup rather than exceeding 20 GB.
- Execute a role-based check against the staged application. Confirm a bad login reports an execution error, and check the screenshot and trace for a successful role.

## Project trials

**Chạy thử** opens a workspace from the current default-branch commit. Mock mode asks Runbox Environment for simulated data. Configured mode requires project configuration permission and confirmation. It asks for variable names identified in example files and the setup plan, and pauses again if a startup error identifies another missing variable.

Use staging-only values. Inputs are encrypted with the application's data-protection key ring and kept under the organization, repository and account. A new configured run reuses only that account's requested values. An optional expiration or a detected authentication rejection causes the affected values to be requested again. Values other than explicitly browser-public variables are passed only to the application process. The model receives repository setup files and variable names. Configured previews are owner-only and use a fresh workspace.

Shared verification uses mock data. If the saved profile has no mocks, Runbox Environment derives mocks from the commit under test. A project reader can inspect the mock definitions on the run. If the project needs real services, a user with runner and configuration permission can start a private retry of the same commit and scenarios. Private verification results stay with the requesting account and omit application output, screenshots and traces. Supplied values are reused only after that account explicitly selects configured mode. Use configured mode for commits you trust. Calls to a real service depend on runner networking and the service's controls.

Startup tries a bounded number of repairs and can retry on a managed VM when configured and a resource failure is detected. A successful readiness probe shows that the app responds. Scenario results are recorded separately.

## Visual evidence

For a Playwright scenario, `readySelector` may point to visible loaded content once the scenario reaches its intended screen. The browser waits for stable content, relevant requests and loading indicators. `navigationTimeoutMs` and `dataTimeoutMs` default to 60 and 45 seconds, respectively. Either may be set between 5 and 120 seconds within the browser run budget.

Each public screenshot is inspected by a provider authorized to receive screenshots. The inspector can choose a later capture from the same page without replaying the test actions. Only a usable image is stored as screenshot evidence, alongside the observed state, viewport, verification purpose and any visible issues. An incomplete or unverified capture is recorded as a result without an image. Private configured verification continues to return step results separately.
