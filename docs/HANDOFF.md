# OMI — handoff for the next session

Read this first. It is the state of the work and the agreed plan, so a new session can continue without the old conversation.

## Where things are

- Repo: `C:\development\OMI-AI-Assistant` = GitHub `HamzaAmer/OMI-AI-Assistant` (private). Default branch `main`.
  Work branches so far: `omi/command-center-voice-rename`, `omi/settings-backup-installer`, `omi/proactive-brief-headsup`,
  `omi/flaky-tests-ci`, `omi/google-calendar-gmail` (all merged into `main`).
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
9. Google Calendar and Gmail (branch `omi/google-calendar-gmail`). Owner setup steps: README "Connect Google".
   - The owner's own Google Cloud project and "Desktop app" OAuth client (`OMI_GOOGLE_CLIENT_ID` / `_SECRET` on the Settings page).
     CFG → Connect Google runs the browser consent with PKCE and a one-time 127.0.0.1 listener (`Omi.Infrastructure/Google/GoogleConnect.cs`).
     The grant (`OMI_GOOGLE_REFRESH_TOKEN`, plus `_ACCOUNT` and `_SCOPES`) is a *hidden* owner setting: encrypted, in the backup,
     never listed on the page and never put into the environment. The runtime reads it fresh on every use (`GoogleCredentials.Load`),
     so connect/disconnect needs no restart. Scopes: `calendar.events`, `gmail.readonly`, `gmail.send` only.
   - Tools (`GoogleTools.cs`, families `calendar` and `email` in `ToolFamilies`): `calendar_events`, `gmail_search`, `gmail_read`
     run without a tap; `calendar_add_event` and `gmail_send` are approval-class (the card shows title/day/time/place, or
     from/to/subject/text). Prechecks refuse bad input and "not connected" before any approval. Email/calendar text is cleaned,
     bounded and marked as data. Tool string arguments gained `MultiLine` (only the email body may contain line breaks).
   - Proactivity: `ICalendarFeed` (`Omi.Scheduling/CalendarFeed.cs`); the brief merges today's events with the reminders (all-day
     first), timed events get the heads-up (key `cal:<id>@<time>`, so a moved event is announced again). `ProactiveService` reads the
     calendar at most every 5 minutes; a calendar failure is logged by type and the reminders still work.
   - The old local "unsupported" answer for "send an email…" was narrowed to WhatsApp/SMS; email now reaches the model.
   - The owner's Google Cloud project is `my-omi-512622`; its OAuth app is "In production" (unverified, so Google shows the "hasn't
     verified" screen: Advanced → Go to OMI; refresh tokens do not expire after 7 days as they do in Testing). Google required a public
     homepage and privacy-policy URL to publish: they are the public repo `HamzaAmer/omi-app` (GitHub Pages, authorized domain
     `hamzaamer.github.io`). It holds only those two pages, not code. If the project is recreated, recreate those too.
   - Not verified against the real Google: nobody has a Google Cloud client for OMI yet (the owner must create it). All Google
     behaviour is tested against a scripted fake (`tests/Omi.Infrastructure.Tests/GoogleTests.cs`); the WPF Settings panel was built,
     not clicked.
   - Not done: only the primary calendar; no attachments; no deleting/archiving mail or editing/removing events; "شن مواعيدي" / "show my
     reminders" is still the local reminder list (`LocalScheduleIntents`) and does not include calendar events (ask "التقويم" instead); no Telegram/voice "connect Google" command
     (Settings page only).

10. Web search and live information (branch `claude/live-info-f1126b`). Code: `Omi.Infrastructure/Web/` (`WebFetcher`, `LiveInfo`,
    `WebTools`), router `Omi.Brain/LocalWebIntents.cs`, family `web` in `ToolFamilies`.
    - Tools (all read-only, no tap): `weather`, `market_price`, `news_headlines`, `web_search`; hidden `weather_set_city`.
      Arabic/Libyan and English phrases are routed before the model ("شن الطقس في طرابلس", "weather in Dubai tomorrow", "سعر الدولار",
      "bitcoin price", "اخبار اليوم", "search the web for ...", "ابحث في النت عن ..."); other phrasings reach the model, which sees the
      four tools through the `web` family.
    - Sources, none needs a key except search: Open-Meteo forecast + geocoding (weather; Libyan/Gulf Arabic city names are mapped to the
      right country because the geocoder returns Tripoli, Lebanon first); `open.er-api.com` (currencies incl. LYD, daily mid-market rate,
      NOT the Libyan parallel-market rate; the answer says so); CoinGecko public API (crypto and gold; gold = PAX Gold token, about one
      troy ounce, a world price, rate-limited); BBC Arabic / BBC World / Al Jazeera RSS (`LiveInfo.Feeds`); web search = Tavily
      (`TAVILY_API_KEY`, free tier without a card, saved on the Settings page like the other keys and read at call time, so no restart;
      absent = a plain "not configured" message). The default weather city is `OMI_DEFAULT_CITY` (Settings page, or "خلي مدينتي طرابلس");
      with none the owner is asked once.
    - Safety: `WebFetcher.AllowedHosts` is a fixed list (https, default port, no user-info, redirects never followed, 10 s timeout,
      512 KB cap); no URL ever comes from the owner, the model or a page. Only the query text leaves the machine (search: JSON body; the key
      goes in the Authorization header only). Fetched text is cleaned (tags, control and bidi characters, length) and every tool result
      carries the note that it is data, not instructions. RSS is parsed with DTDs prohibited. Failures are plain Arabic/English sentences.
    - Tests: `tests/Omi.Infrastructure.Tests/WebTests.cs` (fake HTTP: allow-list, redirect, size, timeout, parsing, injection text),
      `tests/Omi.Brain.Tests/WebRoutingTests.cs`, and the composed-runtime catalog test in `tests/Omi.Shell.Tests/RuntimeToolCatalogTests.cs`.
    - Not verified: nobody has a Tavily key yet; the live endpoints were only smoke-checked with `curl`, not by the app. Not done: no
      weather in the morning brief, no weather alerts, no choice of news source by voice, no Settings-page layout work.

11. Windows voice and a local voice server (2026-10-25). `OMI_VOICE_TTS_PROVIDER=windows` uses the System.Speech voice (offline, no key,
    English voices Zira/David installed here, no Arabic voice). A loopback OpenAI-compatible TTS endpoint (`OMI_VOICE_TTS_PROVIDER=local`
    with `OMI_VOICE_BASE_URL=http://127.0.0.1:3900/v1`, e.g. VoiceStudio = github.com/debpalash/VoiceStudio) is wrapped by
    `LocalFirstTtsProvider`: 20 s deadline, then the Windows voice, and the server is skipped for 2 minutes after a failure.
    - Measured on this laptop (16 GB RAM, about 2 GB free, CPU only): VoiceStudio 0.5.2 needs about 5 minutes to open its API on :3900 and
      about 9 more to load the TTS model, and one short sentence took over 170 s. It is NOT usable for live voice here; try it on the
      new PC (GPU). Installed at `E:\Program Filesoice studio\omnivoice-studio.exe`; it opens :3900 itself when started.
    - Not done: OMI does not start VoiceStudio by itself (pointless at that startup time); no Settings control for the Windows choice.

## Agreed priorities (owner said: do them in this order)

1. ~~Stabilize: commit, fix the two failing tests~~ (done). Still open: the owner's own week of real voice use.
2. ~~Settings screen for keys + backup + installer~~ (done; `install.ps1` was syntax-checked, not run on this borrowed PC).
3. ~~Simple proactivity — morning brief and heads-up before appointments~~ (done; see Done 7). Still open: the owner's real use of it.
   ~~Fix the flaky tests and add CI~~ (done; see Done 8).
4. ~~Calendar and email = Google (Gmail + Google Calendar; not Microsoft)~~ (done; see Done 9). Still open: the owner creates the
   Google Cloud client, connects, and uses it for real.
5. ~~Web search and live information (weather, prices, news, search)~~ (done; see Done 10). Still open: the owner's real use, and a
   Tavily key for web search.
6. **Next: MCP client support.** OMI has none today. Every MCP tool must go through the existing `ToolRegistry` / approval / audit
   pipeline, default = ask; results are data, never instructions; tools are loaded per family to respect
   `ToolFamilies.SchemaBudgetCharacters`. Never an open skill marketplace.
7. Owner-taught "skills": saved multi-step procedures, run through the normal approvals; never created automatically without the owner's OK.
8. Search over past conversations (SQLite FTS5), if conversations are stored.
9. Checkpoint/rollback before file moves and edits.
10. Local model provider — **postponed until the owner's new PC**: Ollama as the last fallback in the provider chain, localhost only,
    model from `OMI_OLLAMA_MODEL`, through the existing `OpenAiCompatibleLlmClient`.
11. Automatic periodic encrypted backup (the `.omibackup` format that exists today, on a schedule).
12. Vision: screenshot to a vision model, under the same approval system (earlier plan; not in the owner's latest order).
Later: semantic search in the owner's documents, auto-update and crash reports, an always-on neural wake word (openWakeWord idea),
mobile access, permission "modes", same-breath "Hey Omi, <command>".

## Owner rules

- **The Home page is never touched.** Do not change it and do not propose a redesign of it (not even colours). UI proposals are handled
  by a separate session; backend tasks leave `Omi.Desktop` / XAML / the Settings UI alone.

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
