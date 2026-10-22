# OMI — handoff for the next session

Read this first. It is the state of the work and the agreed plan, so a new session can continue without the old conversation.

## Where things are

- Repo: `C:\development\OMI-AI-Assistant` = GitHub `HamzaAmer/OMI-AI-Assistant` (private). Default branch `main`.
  Work branches so far: `omi/command-center-voice-rename`, `omi/settings-backup-installer`, `omi/proactive-brief-headsup`,
  `omi/flaky-tests-ci` (all merged into `main`).
- CI: GitHub Actions `.github/workflows/ci.yml` on every push and pull request to `main` (see Done 8).
- The GitHub repo `HamzaAmer/jarvis` is NOT this project (a gold-trading Pine Script indicator). Leave it alone.
- The old local folder `C:\development\Jarvis` is an obsolete copy (only build output differs); the owner deletes it.
- This laptop belongs to the owner's brother. The owner will move to a new PC (see README "Install OMI on a new PC").
- Owner's data backup (2026-10-22, encrypted `.omibackup`; the password is kept by the owner, never in any repo or file):
  private repo `HamzaAmer/OMI-Backups` and the local copy `G:\OMI-Backups\`. The 8 keys were copied into OMI first, so they are in it.
- Run OMI: `src\Omi.Desktop\bin\Release\net10.0-windows10.0.19041.0\Omi.Desktop.exe` (it starts `Omi.RuntimeHost.exe` beside it).
  Data: `%LOCALAPPDATA%\OMI` (database `omi.db`, logs `runtime.log`, `desktop-errors.log`).

## Done (all committed and pushed)

1. Product renamed JARVIS → OMI everywhere, with a one-time carry-over (`Omi.Infrastructure/Runtime/LegacyMigration.cs`):
   `JARVIS_*` env vars mirrored to `OMI_*`, data dir and database moved, startup entries and saved wake words follow.
   Memory values protected under the old DPAPI entropy are still readable (`DpapiValueProtector`).
2. Native WPF command center (Core-first Home, Core = voice control, Standby chip, state strip), OMI icon (`src/Omi.Desktop/Assets`).
3. Voice: wake phrases "Omi", "Hey Omi", "Wake up", "Wake up friend" (configurable `WakeAliases`), wake standby, barge-in = audio only.
4. Settings page (CFG): keys saved encrypted (`OwnerSettings`, `settings.protected`), "Copy keys from Windows", applied at runtime start.
5. Encrypted backup/restore (`OmiBackup`, `.omibackup`, password-based; restore is staged and applied at the next runtime start).
6. Installer scripts: `scripts\publish.ps1` (stand-alone win-x64), `scripts\install.ps1`, `scripts\uninstall.ps1`.
7. Simple proactivity (branch `omi/proactive-brief-headsup`): a once-a-day morning brief and a heads-up before appointments.
   - Logic: `Omi.Scheduling/Proactivity.cs` (settings and "already said" markers in the schedule store settings, so a restart never
     repeats). Loop: `Omi.Runtime/RuntimeProactivity.cs` (`ProactiveService`, ticks every minute; desktop activity + Telegram).
   - Defaults: brief at 08:00 (schedule time zone; a missed brief is sent until 11:00, then the day is skipped; nothing is sent when
     the day is empty and nothing is pending), heads-up 15 minutes before one-time and weekly reminders. Daily/interval reminders
     (habits) and scheduled commands get no heads-up; a reminder set inside its own window gets none either.
   - Notify only: it never runs a command, asks an approval or changes a schedule.
   - Owner commands (local router, before scheduling; `Omi.Brain/LocalProactiveIntents.cs`, tool `proactive_settings`):
     "وقف/شغل ملخص الصباح", "خلي ملخص الصباح الساعة 7", "ملخص الصباح" (show it now), "نبهني قبل المواعيد بـ 30 دقيقة",
     "وقف التنبيه قبل المواعيد", "شن إعدادات المبادرة" (and English equivalents). The language of the last change is the notices' language.
   - Not done: no Settings-page controls yet (commands only); the Desktop hides a notice whose text it already showed in the same run
     (`RemoteRuntime._seenNotices`), so an identical weekly heads-up shows once per Desktop run (Telegram always gets it).
8. Flaky tests fixed and CI added (branch `omi/flaky-tests-ci`).
   - Cause (measured, not guessed): thread-pool starvation in the test process. A probe saw work wait up to 17-30 s for a pool
     thread; thread stacks showed most blocked pool threads inside the app-catalog scan (Shell COM over the Start menu and the Apps
     folder): every `RuntimeComposition.Build` started another full scan, so several ran at once. Then any `Until(..., 10)` or a 5 s
     IPC request could time out, whichever test happened to be waiting.
   - Fixes: `ApplicationCatalog.Refresh` never overlaps (a caller that arrives during a scan takes its result) and `WarmUp()`
     scans once per process; `IpcClient.ConnectAsync` no longer uses `NamedPipeClientStream.ConnectAsync` (a synchronous connect
     loop that holds and spins a pool thread for the whole timeout while no runtime listens): short probes with thread-free pauses;
     `IpcClient.DisposeAsync` is idempotent (a real race: the run loop and `RemoteRuntime.DisposeAsync` both closed one client);
     the 30-way memory concurrency test uses its own threads instead of the shared pool.
   - Wall-clock budget tests (connect/ping/local command, provider deadlines, memory and import speed) are in the
     `LatencySensitive` collection, which now has a real `CollectionDefinition(DisableParallelization = true)` (before, the tag
     had no definition and ran in parallel like everything else). Budgets are unchanged.
   - Proof: `tests/Omi.Shell.Tests` passed 407/407 in 3 full runs in a row, and `tests/Omi.Voice.Tests` 3 in a row (one project at a
     time). The 2 Voice failures the previous session saw did not reproduce (that project already runs its tests serially); they were
     most likely the same load from other projects running beside it, which CI avoids by running one project at a time.
   - CI (`.github/workflows/ci.yml`): `windows-latest`, .NET SDK 10.0.x, `dotnet build Omi.sln -c Release -warnaserror`, then each
     test project one at a time, TRX results uploaded. No secrets. The only live tests (`[LiveFact]`, `ControlLiveTests.cs`) skip
     unless `OMI_LIVE=1`, which CI never sets.

## Agreed priorities (owner said: do them in this order)

1. ~~Stabilize: commit, fix the two failing tests~~ (done). Still open: the owner's own week of real voice use.
2. ~~Settings screen for keys + backup + installer~~ (done; `install.ps1` was syntax-checked, not run on this borrowed PC).
3. ~~Simple proactivity — morning brief and heads-up before appointments~~ (done; see Done 7). Still open: the owner's real use of it.
   ~~Fix the flaky tests and add CI~~ (done; see Done 8).
4. **Next: calendar and email = Google** (owner decided: Gmail + Google Calendar; not Microsoft). Calendar events should feed
   `Proactivity.Today` and `HeadsUpsDue` the same way reminders do.
5. Direct web search / live information (weather, news, prices).
6. Local model provider — **postponed until the owner's new PC**: Ollama as the last fallback in the provider chain, localhost only,
   model from `OMI_OLLAMA_MODEL`, through the existing `OpenAiCompatibleLlmClient`.
7. Automatic periodic encrypted backup (the `.omibackup` format that exists today, on a schedule).
8. Vision: screenshot to a vision model, under the same approval system.
Later: semantic search in the owner's documents, auto-update, crash reports, mobile access, permission "modes", an always-on neural
wake word, same-breath "Hey Omi, <command>".

## Known issues

- Fixed: the Shell runtime timing tests that failed under full-suite load (see Done 8). If one ever flakes again, first look for
  something blocking thread-pool threads (sync COM, `.GetResult()`, a lock held across I/O) before raising a timeout.
- Still sync-over-async by design: `RemoteRuntime.Decide`, `IAppSource.Read`, `Prepare` and `Fire` block their caller on an IPC
  request (bounded by 2-15 s timeouts). Fine from the UI today; make them async if they ever run on pool threads in bulk.
- Same-breath wake + command is not implemented on purpose (would send room speech to cloud STT).

## How to work with the owner

- The owner writes in Arabic (Libyan/Gulf dialect): answer in Arabic; code, commits and tool prompts in English.
- Long English task prompts are common; follow their required report format exactly.
- Commit on a branch, then fast-forward `main` and push when a priority is finished (the owner approved this flow).
- Never put keys or personal data in the repo. Never reintroduce the old name except in the legacy carry-over code.
- Build: `dotnet build Omi.sln -c Release` must stay at 0 warnings, 0 errors (CI enforces it). Run test projects one at a time.
- A running OMI (Desktop + RuntimeHost from `src\Omi.Desktopin\Release`) locks that folder: close it before a Release build.
