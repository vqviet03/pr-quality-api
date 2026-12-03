# Runbox VM runner

Cloud Run remains the default runner. Enable VM provisioning only in the single API/worker process that owns the workspace queue and live Runbox sessions. VM reservations are process-local. Keep the mode disabled if the API and worker are deployed as separate processes or replicas.

## Google Cloud configuration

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
