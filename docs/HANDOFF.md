# OMI — handoff for the next session

Read this first. It is the state of the work and the agreed plan, so a new session can continue without the old conversation.

## Where things are

- Repo: `C:\development\OMI-AI-Assistant` = GitHub `HamzaAmer/OMI-AI-Assistant` (private). Default branch `main`.
  Work branches so far: `omi/command-center-voice-rename`, `omi/settings-backup-installer`, `omi/proactive-brief-headsup` (all merged into `main`).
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

## Agreed priorities (owner said: do them in this order)

1. ~~Stabilize: commit, fix the two failing tests~~ (done). Still open: the owner's own week of real voice use.
2. ~~Settings screen for keys + backup + installer~~ (done; `install.ps1` was syntax-checked, not run on this borrowed PC).
3. ~~Simple proactivity — morning brief and heads-up before appointments~~ (done; see Done 7). Still open: the owner's real use of it.
4. **Next: calendar and email integrations** (ask the owner which accounts: Google / Microsoft). Calendar events should feed
   `Proactivity.Today` and `HeadsUpsDue` the same way reminders do.
5. Vision: screenshot to a vision model, under the same approval system.
Later: mobile access, permission "modes", an always-on neural wake word, same-breath "Hey Omi, <command>".

## Known issues

- `tests/Omi.Shell.Tests`: a few runtime timing tests fail under full-suite load (a different 2–3 each run) and pass alone.
  Worth fixing (make them load-independent) before trusting CI.
- Same-breath wake + command is not implemented on purpose (would send room speech to cloud STT).

## How to work with the owner

- The owner writes in Arabic (Libyan/Gulf dialect): answer in Arabic; code, commits and tool prompts in English.
- Long English task prompts are common; follow their required report format exactly.
- Commit on a branch, then fast-forward `main` and push when a priority is finished (the owner approved this flow).
- Never put keys or personal data in the repo. Never reintroduce the old name except in the legacy carry-over code.
- Build: `dotnet build Omi.sln -c Release` must stay at 0 warnings, 0 errors. Run test projects one at a time.
