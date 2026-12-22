# AikySpace Sync - PC agent (aikyspace-sync)

The small agent a customer installs on a **desktop or laptop** so AikyDoc / AikySpace can sync folders from that
computer (AikyDoc guide SA-01 "Desktop AikySpace authorised device"). On CloudOrc **servers** the same sync
engine runs inside the CloudOrc Server Agent (Server-Agent repo, `src/CloudOrc.ControlAgent/Sync`). The two do
not mix.

| | Server (CloudOrc VPS) | PC (desktop / laptop) |
|---|---|---|
| Program | CloudOrc Server Agent (Control Agent) | `aikyspace-sync.exe` (this project) |
| Installed by | CloudOrc provisioning | Customer, `AikySpaceSyncSetup.exe` + connect code |
| Other features | Many (Tally, provisioning, workspace...) | **None** - sync only |
| Battery | n/a | Pauses on battery, continues on charger |
| Budgets | hash 40 MB/s, upload 20 Mbit/s | hash 20 MB/s, upload 10 Mbit/s (policy can change upload) |

## What the user does

1. In AikySpace: *Sync > Add this computer*. AikySpace shows a connect code (`CLB1....`) and the setup download.
2. Runs `AikySpaceSyncSetup.exe` and pastes the code. Setup installs one service, `AikySpaceSync`, and connects it.
3. In AikySpace: picks folders on that computer (the folder picker uses `discovery.browse`), sees the estimate
   (files, size, duplicates, too large, already synced), and starts the sync.
4. Afterwards everything is seen in AikySpace: progress, files that failed and why, *Retry failed*, pause/resume.

On the PC: `aikyspace-sync status` shows one line, for example "Up to date (2 folders)" or
"Paused - on battery, continues when plugged in".

## What it does / never does

- One way only: PC to AikySpace. It **never deletes, moves or changes a file on the PC**.
- Resumes after restarts and network breaks (own `sync.db`, content hash per file).
- Locked, changed-while-reading, unreadable and too-large files are recorded per file with a reason, and can be retried.
- Slows down while Tally runs (budgets quartered) and does not start work on battery.
- Not allowed: whole drives, Windows, Program Files, ProgramData, AppData, its own data folder, linked folders.

## How it is built

`src/CloudOrc.AikySpace.Sync` compiles in the Backup Agent core (`src/CloudOrc.Backup.Agent/**`: connection,
activation, signed typed commands, durable inbox/outbox, local status pipe) and replaces only:

- `Platform/AgentPlatform.cs`: service `AikySpaceSync`, data `C:\ProgramData\AikySpace\Sync`, pipes `AikySpace.Sync.Agent.*`
- `Platform/AgentIdentityInfo.cs`: `agentKind = "aikyspace-sync"`
- `Backup/AgentCapabilitiesProvider.cs`: advertises `sync.v1`, `sync.estimate.v1`, `sync.file_status.v1`, `discovery.v1`
  plus the connection basics. **No backup, restore, database, quarantine or update capability.**
- `Program.cs`: registers only the sync engine and handlers. No backup worker, scheduler, watchdog or updater.
- `Cli/CommandLine.cs`: same commands as `cloudorc-backup`, with its own names.

`Sync/*` and `Commands/SyncCommandHandlers.cs` are copies of the Server Agent's sync engine with the namespace
changed. **Change one, change the other.** The contracts (`CloudOrc.Agent.Contracts/Sync/SyncContracts.cs`) are
identical in both repos.

Changes made to the shared Backup Agent core for this (behaviour of the Backup Agent unchanged):
- `TypedCommandDispatcher` routes `sync.*` (the Backup Agent answers `CAPABILITY_NOT_AVAILABLE`, it has no handler)
  and supports `IInboxResultCompactor` (as in the Server Agent).
- `AgentStatusPipeServer` uses `AgentPlatform.StatusPipeName` (same value for the Backup Agent) and an optional
  `ILocalStatusSummaryProvider` for the status line.

Build and package: `scripts/package-sync-windows.ps1 -Version 0.1.0` (Inno Setup 6 needed for the setup exe).
Tests: `tests/CloudOrc.AikySpace.Sync.Tests` (sync engine tests ported from the Server Agent + PC agent tests).

## Needed in CloudOrc / AikySpace backend (Phase 5)

1. **Connect code for a PC sync device**: issue a `CLB1` token whose activation registers a device with
   `agentKind = "aikyspace-sync"` (HELLO and activation both send it). Not a backup device: no backup licence/plan.
2. **Route only `sync.*` and `discovery.browse`** to such a device; gate by the advertised capabilities.
3. `api/v1/sync/*` (manifest, upload sessions, checkpoint, policy) must accept this device's credential, the same
   way it accepts the Server Agent's, and relay to AikySpace `/v1/space/sync/*`.
4. AikySpace UI: *Add this computer* (code + download), folder picker, estimate, per-file status, retry failed.
5. Show the `PAUSED_BATTERY` state ("waiting for charger").

## Not done yet

- Not tested against a real backend (needs Phase 5) and not tested on a real laptop on battery.
- No setup exe compiled (Inno Setup not installed on the dev PC) and not code-signed.
- No tray icon and no self-update in v1 (updates = run the newer setup).
- Windows first; the Linux/macOS code paths exist (shared core) but no packages.
