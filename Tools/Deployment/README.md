# HBOX LAN deployment

Build in Unity as usual to `C:\Users\akriv\Desktop\HBOx_build`. One command from the development PC stages the release, tells production to drain generation and quit, switches builds, restarts HBOX in the broadcast desktop session, and waits for a health check. An unhealthy release is rolled back safely.

## Deploy from this PC

```powershell
& 'C:\Users\akriv\Desktop\HBOx\Tools\Deployment\Deploy-Hbox.ps1'
```

No commands need to be run on the production PC for normal deployments. `polbot` must already be logged in there, as it is for broadcasting. A temporary Task Scheduler task runs the deployment helper in that user's existing interactive session, with ordinary user privileges and no saved task password. Its PowerShell window is hidden; the restarted HBOX player opens normally. This follows Microsoft's [interactive-token task behavior](https://learn.microsoft.com/en-us/windows/win32/taskschd/principal-logontype).

The initiating command waits for success or failure and prints the remote log location. Each release contains `deployment.log` and `deployment-result.json`. Disconnecting this PC does not cancel the remote worker. On timeout, inspect those files and the printed task name before starting another deployment. Completed task registrations are deleted; timed-out tasks are retained for inspection. Task execution limits are disabled so Scheduler will not later terminate the broadcast child.

## Windows access prerequisites

This PC needs access to the existing `Users` share **and** permission to manage tasks remotely on `DESKTOP-RB232N0`. These are separate Windows permissions. The production firewall must allow Remote Scheduled Tasks Management on the trusted LAN, and the connecting account must be authorized to register/run a task for `polbot`. The scripts do not change firewall, UAC, or account settings.

The default uses your current Windows credentials. If needed, supply an authorized account interactively from this PC:

```powershell
& 'C:\Users\akriv\Desktop\HBOx\Tools\Deployment\Deploy-Hbox.ps1' -PromptCredential
```

`-PromptCredential` asks each time, prefilling the broadcast account; change it to an account authorized to manage remote tasks if needed. It overrides saved credentials for this attempt and stores nothing unless you also pass `-SaveCredential`. Cancelling stops before staging or activation. `Deploy-WithPrompt.cmd` opens this interactive flow from the development PC and accepts the same arguments, including `-BuildPath`. The hidden Unity auto-deployment hook remains unattended; use a saved credential for that hook, or run the interactive launcher after building. A password may resolve access denied; it cannot by itself fix hostname resolution or blocked remote-task services.

`-Credential` authenticates Task Scheduler only; authenticate the SMB share separately using Explorer or Windows Credential Manager if needed. No password is placed in a task or command-line argument. Remote Task Scheduler authentication follows [TaskService.Connect](https://learn.microsoft.com/en-us/windows/win32/taskschd/taskservice-connect). If remote administration is not enabled yet, an administrator must provision it once before unattended deployments can work. A Unity build hook cannot bypass Windows permissions.

For unattended Unity deployment with a separate authorized account, add `-SaveCredential` to that command. This explicitly saves a Windows-encrypted credential under the ignored `UserSettings/HboxDeployment.credential.xml` file. Later commands and the Unity hook load it automatically. PowerShell's [Windows DPAPI encryption](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.utility/export-clixml?view=powershell-5.1#example-3-encrypt-an-exported-credential-object) binds decryption to your current Windows user on this PC. Delete that file to return to current-account authentication. Nothing is saved unless you request `-SaveCredential`.

## Unity release hook

Enable **HBOX > Deployment > Deploy release builds after build** once in Unity. The setting is local to this checkout. Thereafter, a successful Windows 64-bit **release** build named `HBOX.exe` launches the same remote command automatically, using the actual build output directory. Development builds and other platforms are skipped. Deployment runs in the background; Unity remains responsive and reports the final result in its Console. The local log is `Logs/hbox-deployment.log`.

The hook uses Unity's [IPostprocessBuildWithReport](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityeditor/build/ipostprocessbuildwithreport), then waits until the build pipeline has returned and the report says it succeeded. Automatic deployment uses your saved Windows-encrypted credential when present, otherwise your current account. Verify the command works without an interactive prompt before enabling the toggle. The hook does not select a bootstrap mode automatically.

For headless builds, use Unity's `-batchmode -nographics -quit` arguments with `-executeMethod HboxCommandLineBuild.BuildWindowsRelease -hboxBuildPath <output-directory>`. The method builds the enabled scenes from Build Settings as a Windows 64-bit release named `HBOX.exe`. Batch mode skips the automatic deployment hook; run `Deploy-Hbox.ps1` after a successful build to activate it explicitly.

## Incremental transfers and staging only

Deployments are incremental by default, including those launched by the Unity hook. The client hashes the local build and reads the small installed `.hbox-build-manifest.json` over SMB. Only new or hash-changed files are uploaded. File timestamps are ignored for change detection, so a changed file with the same size/date is transferred, while an unchanged file with a new timestamp is reused.

The production helper copies reused files from the installed build into the new staging folder using local disk I/O, then verifies **every** staged file against the new manifest before generation is drained. It uses ordinary copies, so the new and previous releases have independent files. Removed build files are absent from the new release; empty build directories are recorded in the manifest. Vault, configs, and other runtime data are excluded from reuse and remain protected by the activation collision checks.

An unchanged build uploads **zero build payload bytes**; small manifests and helper scripts still cross the network. `transfer-summary.json` records uploaded/reused file counts and byte totals. `-PassThru` returns this summary with the release ID and package path. Changed files transfer in full; a large asset file rewritten by Unity still needs to be uploaded. Local hashing, local copies, and a full staging folder are still required.

To test staging and full verification without stopping or restarting HBOX:

```powershell
& 'C:\Users\akriv\Desktop\HBOx\Tools\Deployment\Deploy-Hbox.ps1' -StageOnly
```

`Stage-Hbox.ps1` uploads the delta without scheduling the production helper; its package is assembled and verified when the completion script runs. Use `Deploy-Hbox.ps1 -StageOnly` when you want a remotely prepared complete release without activation.

If no installed manifest exists, the first upload is full. If an installed file has drifted or is missing, preparation fails before shutdown. Use `-FullTransfer` to upload a clean complete build without depending on the installed base. Use this flag for a self-contained flash-drive package too.

Defaults:

- Source: `C:\Users\akriv\Desktop\HBOx_build` (build files only)
- Destination: `\\DESKTOP-RB232N0\Users\polbot\Desktop\HBOX_deploy\incoming\<release>\build`
- Production remains at `C:\Users\polbot\Desktop\HBOX`.

Robocopy transfers only the selected changed files, retries interrupted copies, and uses a 10 ms inter-packet gap to reduce LAN pressure. Increase `-InterPacketGapMs` if broadcasting suffers, or use `0` on a quiet network. This is not a fixed bandwidth cap. Source SHA-256 hashes are written into the package; the production script verifies them locally before it requests shutdown, avoiding reading the whole build back over the network. Do not rebuild into the source folder while staging.

If staging is interrupted before `manifest.json` has been completed, reuse the same unchanged build with `Deploy-Hbox.ps1 -ResumeRelease <release-id>` (or the same option on `Stage-Hbox.ps1`). Its source manifest is checked so a different build cannot be mixed into the partial release. A completed or already activated release cannot be resumed this way. For an initial install while HBOX is off, combine it with `-Bootstrap`; `-InterPacketGapMs 0` removes the transfer throttle.

Staging prints the exact destination to open. The same package can be copied by flash drive into `HBOX_deploy\incoming\<release>` if necessary.

## First deployment only

Build the updated Unity project first. The currently installed older build cannot acknowledge the new drain handshake. The one-time remote upgrade can use:

```powershell
& 'C:\Users\akriv\Desktop\HBOx\Tools\Deployment\Deploy-Hbox.ps1' -LegacyBootstrap
```

Legacy mode checks `/api/channels` locally on production until all reported generators are idle for two samples, then requests a normal window close. It never force-kills HBOX. This reproduces the existing manual idle-check/close process remotely, but the old player cannot atomically prevent a new generation between the last status check and window closure. Pause external idea sources before using this mode. If generator status cannot be verified, it refuses to close the application. Subsequent deployments use the new generation gate instead.

If HBOX is already stopped, use `Deploy-Hbox.ps1 -Bootstrap`; that mode refuses to run if the production executable is still running. Both modes work from this PC through the same remote worker. Bootstrap switches are explicit and are never selected by the Unity hook.

## Activation behavior

The production-side completion script:

1. Assembles reused files locally and verifies the full release before touching production.
2. Blocks new chat generation and waits up to 30 minutes for active chat generation to finish, including saving and generation callbacks. Playback continues during this wait.
3. Asks HBOX itself to quit. It never force-kills the application.
4. Renames the old build to `HBOX_deploy\previous-<timestamp>-<id>`, places the new build at `Desktop\HBOX`, and moves persistent data into it locally.
5. Launches `HBOX.exe` with the production folder as its working directory and checks `/api/health` using the production `hbox.json` port (default 6789).
6. If startup fails, safely drains/stops the new process if necessary, restores the previous build and data, and checks its health. If the new process cannot stop safely, it preserves the folders and reports the previous build path for manual recovery.

The taskbar shortcut can keep targeting `C:\Users\polbot\Desktop\HBOX\HBOX.exe`; its **Start in** field should be `C:\Users\polbot\Desktop\HBOX`. The script starts HBOX automatically, so do not use the shortcut during deployment. The existing maintenance screen covers the switch/start interval.

`Deploy.cmd` remains available inside staged packages as a manual fallback. It is not needed for the remote command or Unity hook.

## Persistent data and recovery

Unity build entries (`HBOX.exe`, `HBOX_Data`, `MonoBleedingEdge`, `D3D12`, Unity DLLs/handler, and entries recorded in the previous deployment manifest) belong to the release. All other top-level production entries move to the new production folder after shutdown, including configs, credentials, `Vault`, `Memories`, recordings, and history files. A collision with a staged build entry aborts before any folder switch. Keep runtime data out of the build source. Review nonstandard Unity plugin directories before the first deployment; extend `$oldBuildNames` in the completion script if needed.

Persistent data moves rather than being copied; the retained previous build is **not a data backup**. Existing Unity persistent data outside the build folder is unaffected. Completed saved generations remain on disk; queued ideas and queued playback held only in memory are not preserved by a restart. Recap history retrieval and summarization also participate in the generation drain. Other background integrations are not explicitly drained.

After a successful activation health check, cleanup keeps the immediately previous build for rollback and removes older `previous-<timestamp>-<id>` builds. It runs under the deployment lock and only deletes folders whose files and directories are accounted for by their installed build manifest. Links, missing/invalid manifests, and unlisted files or directories cause that folder to be retained with a warning, protecting recovery data from interrupted switches. This also cleans eligible backups from deployments made before automatic cleanup was added. Cleanup failures are warnings and never trigger rollback of a healthy release.

Staging-only runs and failed deployments do not perform cleanup. Incoming packages (including pending, failed, or interrupted builds) and their logs/results are preserved for inspection and manual removal once confirmed abandoned. Successful activation moves the incoming `build` folder into production, leaving only package metadata/scripts/logs. Normal disk use is the live build plus one rollback build; allow space for another full build during staging, even with incremental transfers.

To roll back manually, stop HBOX safely, move persistent entries back to the retained previous build, and swap the folders so the selected build is again named `HBOX`. Never copy an old release over a running process.

If a deployment script is forcibly closed during the drain, remove `.hbox-deploy-request.json` from the production folder to resume generation. If a script is interrupted during the folder switch, inspect `HBOX`, the staged `build` folder, and the printed `previous-*` folder before launching anything; persistent entries may be split between them. The folder switch is recoverable but is not a transaction across a power loss.

To target a different machine or layout, the remote command accepts `-ComputerName`, `-RemoteDesktop` (UNC desktop path), `-ProductionPath` (production-local path), and `-RunAsUser`. The UNC and local paths must refer to the same desktop; the staged worker validates its location before making any folder changes.

## Validation

For an explicit real busy-generation test, run `Deploy-Hbox.ps1 -TestGenerationDrain`. After preparing and verifying the release, it uses an already active generation or queues one brief normal test scene on an active channel. This uses the channel's usual generation and publication behavior. It requires observing active generation followed by readiness before requesting quit; otherwise it leaves the application running and reports an incomplete test. This option is never enabled by the Unity hook or ordinary deployments.

`deployment-events.jsonl` in each activated release records verification, drain states, quit, clean exit, new process ID, and health-check timestamps with elapsed milliseconds. The explicit generation test also captures completion/failure event metadata before the old process exits.

Run `pwsh -NoProfile -File Tests/Deployment/IncrementalTests.ps1` for focused transfer checks: initial/full upload, zero-byte unchanged release, same-size/same-date changes, timestamp-only changes, Unicode paths, deleted files, empty directories, corrupt base data, traversal rejection, independent copies, and safe resume.

Run `pwsh -NoProfile -File Tests/Deployment/CleanupTests.ps1` for focused cleanup safety checks, including rollback retention, existing backups, runtime data, incoming packages, invalid manifests, and junction rejection. The junction fixture requires permission to create a junction inside `Temp/DeploymentTests`.

Run `pwsh -NoProfile -File Tests/Deployment/Run.ps1` for the complete lifecycle. It tests the drain and editor-hook filters with Unity stubs and uses an isolated fake HBOX executable for incremental staging, bootstrap, drain timeout, data preservation, checksum rejection, collision handling, and rollback. Remote-client tests mock only the Task Scheduler COM transport; they run the real staged worker/completion scripts through Windows PowerShell 5.1 and verify StageOnly leaves the process running, success/failure propagation, task flags, and cleanup. They do not prove remote Windows authentication, firewall rules, or interactive desktop launch on the real host. Fixtures are retained under ignored `Temp/DeploymentTests`; real production is never contacted by the regression suite.
