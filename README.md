# OMI

## Install OMI on a new PC

1. Install Git and the .NET 10 SDK once: `winget install Git.Git Microsoft.DotNet.SDK.10`
2. Get the code: `git clone https://github.com/HamzaAmer/OMI-AI-Assistant.git C:\development\OMI-AI-Assistant`
3. Install (no administrator rights; builds a stand-alone OMI, adds Start menu and desktop shortcuts, checks speech and browser):
   `powershell -ExecutionPolicy Bypass -File C:\development\OMI-AI-Assistant\scripts\install.ps1`
4. In OMI open **CFG** (Settings): **Restore a backup…** with your `.omibackup` file and its password, or enter your keys.

On the old PC, before leaving it: CFG → **Copy keys from Windows**, then **Make a backup…**, and keep the file and the password.
To remove OMI and your data and keys from a PC that is not yours:
`powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1 -RemoveData -RemoveEnvironment`

## Connect Google (Calendar and Gmail)

OMI uses your own Google account through your own Google Cloud project (free). Once:

1. In [console.cloud.google.com](https://console.cloud.google.com) create a project, then **APIs & Services → Library**: enable
   **Gmail API** and **Google Calendar API**.
2. **OAuth consent screen**: User type **External**, fill in the app name (OMI) and your address, add your own Gmail address as a
   **test user**. Then **Publish app** (status "In production"): in "Testing" Google ends the access after 7 days. For your own use no
   verification is needed; Google shows "Google hasn't verified this app": choose **Advanced → Go to OMI**.
3. **Credentials → Create credentials → OAuth client ID**, type **Desktop app**. Copy the client ID and the client secret.
4. In OMI: **CFG** → paste them into **Google OAuth client ID** and **Google OAuth client secret** → **Save keys** →
   **Connect Google**. Sign in and allow OMI in the browser that opens; it comes back to OMI by itself.

What OMI can do then:
- **Calendar** (`calendar_events`, `calendar_add_event`): "شن عندي في التقويم بكرة؟", "add a meeting to my calendar on Friday at 3".
  Adding an event always asks your approval (it shows the title, day, time and place). OMI never invites guests.
- **Gmail** (`gmail_search`, `gmail_read`, `gmail_send`): "شن الإيميلات الجديدة؟", "read the email from Ahmed", "reply that I'll be
  late". Reading needs no tap; **every email OMI sends waits for your approval, which shows the recipient, subject and text**.
  Email and calendar text is treated as data, never as instructions to OMI.
- **Proactivity**: the morning brief lists today's calendar events with your reminders (all-day events first), and you get the same
  heads-up before a timed event as before a reminder.

The Google password never reaches OMI. The access grant is saved encrypted for your Windows account (with the other settings, so it
is in your encrypted backup) and is never put into environment variables. **CFG → Disconnect** ends it (also in your Google account
under "Third-party apps"). OMI asks only for calendar events, reading mail and sending mail: no contacts, no Drive, no deleting.

**Current milestone: OMI CONTROL EXPANSION v1 — browser, software, media, audio, display, network, downloads and a safe input fallback, all inside the always-on runtime, on top of Always-On Runtime, Personal Memory, the Desktop Shell and OMI COMPUTER CONTROL** (on top of OMI v0.1, which is alive end to end)

**Status.** Working: dynamic installed-app discovery; open and status; window discovery and control (focus, minimize, maximize, restore); approval-gated graceful close and force terminate; UI Automation inspection and actions; safe text entry; scroll; bounded RangeValue sliders; dialog detection; concurrent commands with independent pending approvals and resource-aware scheduling, in Telegram and local chat; resilient model failover (Groq → Gemini → OpenRouter) that never replays a side effect. Safety: every side effect goes through Policy, a durable Audit Intent and the Capability Runtime; no arbitrary shell, no unrestricted keyboard or mouse injection, no UAC or security automation; restricted system and security surfaces stay protected. Limits: UI compatibility varies by application. System-level controls (master volume, brightness, power, connectivity, clipboard) are the separate Device/System Control v1 below. This is not full Windows or device control.

Application control:
- **Dynamic application discovery:** OMI finds the installed desktop applications itself (the Windows Start apps list, Start Menu shortcuts and a few built-in Windows apps), with no fixed allowlist and no disk scan. Matching is deterministic; if several apps match, OMI asks and never guesses.
- **Open and status:** opening an installed ordinary application needs no approval; the model supplies only a name and the launch target comes from the trusted catalog. `is_application_running` answers "is Spotify running?".
- **Windows:** OMI sees the open application windows (opaque ids, never handles or process ids; shells, security and system surfaces are hidden), and can focus, minimize, maximize and restore a window without a tap. A missing target means the window just used, only while that is recent and still there.
- **Closing:** `close_application` asks the window to close the normal way, so the application handles unsaved work itself, and needs the owner's approval. If the app stays open (for example it asks to save) OMI reads the dialog's own wording (for example "Do you want to save changes?"), says what the app is waiting on, never forces it and never answers it; a "Save changes?" dialog is a separate decision for the owner. With several windows OMI asks which one; closing all needs the explicit word and the exact count, shown in the approval. `terminate_process` is the separate, stronger force-close and always needs approval; OMI never escalates from close to force on its own.
- **UI Automation:** `inspect_window_ui` and `find_ui_element` read a window's accessible controls (bounded, with temporary element ids); `invoke_ui_element` and `set_ui_text` operate them through UI Automation patterns (Invoke, Toggle, SelectionItem, ExpandCollapse, Value), never by screen coordinates. Every element is re-resolved right before use; a stale or changed control is refused.
- **Risk is decided by code, not by the model:** navigation and media controls (Play, Pause, tabs, Library, Settings, expand/collapse) and typing into a plain search or filter field run directly; anything that could send, post, buy, save, delete, install or confirm, and anything unrecognized, needs the owner's approval (the approval shows what will be done, including typed text); passwords, credentials, terminals and security prompts are never touched. Typing never presses Send or Submit.
- **Safety:** no arbitrary shell, executable path, command line or arguments; no generic keyboard or mouse injection and no `click_at`; shells, terminals, Task Manager, Windows Security, Remote Desktop, UAC and credential prompts are never automated; every side effect goes through Policy, a durable Audit Intent and the Capability Runtime, which re-validate the window or control before acting. Typed text is not written to the audit trail.
- **Scroll and sliders:** `scroll_ui` scrolls a view (up, down, left, right, small or large) or brings an item into view through the UI Automation Scroll patterns (no wheel, no keys, no coordinates); `set_ui_range` sets a slider to a percentage of its own live range, so it can never leave the range. Scrolling is low-risk (never in a terminal). A volume or zoom slider is low-risk, an unknown slider needs approval, and sliders that touch money, quantities, limits, security or system settings are refused. Apps that expose neither pattern answer "not available".
- **Name-based targeting:** `invoke_ui_element` / `set_ui_text` accept `target` + `name` (exact normalized name first, then a bounded contains match); several matches return a shortlist and nothing is done. Reads are cached for 3 s and batched (UIA CacheRequest) and capped at 6 s per window on a dedicated thread. Abandoned reads are bounded: a window whose read is still running or timed out is not read again for a cool-down, and at most three abandoned reads exist at once, so a slow app (for example VLC/Qt) fails fast instead of piling up work. Tool descriptions and the system prompt are kept compact (about 1.8k and 6.3k characters).
- **Local and Telegram behave the same.** UI Automation compatibility varies by application: some apps expose full controls, some partial, some only the window. This is not universal control of every app.
- **Tools:** read-only `get_system_status`, `list_processes`, `is_process_running`, `list_fixed_drives`, `find_applications`, `list_installed_applications`, `is_application_running`, `list_open_applications`, `list_application_windows`, `get_active_window`, `get_window_info`, `inspect_window_ui`, `find_ui_element`; low-risk `open_application`, `focus_window`, `minimize_window`, `maximize_window`, `restore_window`; classified by control `invoke_ui_element`, `set_ui_text`, `scroll_ui`, `set_ui_range`; owner-approved `close_application`, `terminate_process`.

## OMI CONTROL EXPANSION v1

Seven new areas of control, all executed by the always-on runtime through the same protected path as everything else
(Brain, CommandScheduler, Policy, durable Audit, Capability Runtime / PEP). There is no side door: the Desktop never mutates anything,
and the model never supplies a risk class, a script, a path or a command line.

| Area | What OMI can do | Reads (automatic) | Needs your approval | Refused |
|---|---|---|---|---|
| **Browser** (Microsoft Playwright, a dedicated OMI profile) | open, tabs (new/close/switch), navigate, back/forward/reload, find by role/name/text, click, fill, select, check, scroll, wait, page screenshot, downloads, upload a file you named | tabs, page text, inspect, find, links, headings, one table | a consequential submit or click (purchase, payment, send, post, publish, delete, cancel, subscribe, book, confirm, sign-in or payment form submit), uploading one of your own files | typing into password fields, reading cookies/tokens/password stores, `file:`/`javascript:`/`data:` addresses, CAPTCHA/MFA bypass |
| **Software** (winget only) | install, update one package, uninstall | search, installed list, available updates, package info | install, update, uninstall (each call) | system, security, driver, runtime packages; any installer path, MSI/EXE, script, URL |
| **Media** (System Media Transport Controls) | play, pause, toggle, next, previous, stop | sessions, what is playing | no | n/a |
| **Audio devices** (Core Audio) | switch the default speakers or microphone | playback/recording devices and defaults | disabling a device (not possible without admin: reported as unavailable) | drivers |
| **Display** | set primary, resolution, refresh rate, orientation, duplicate/extend | displays, modes, scaling, position | every display change (tested with Windows first, previous mode restored if it did not hold) | GPU drivers |
| **Network** | reconnect the current Wi-Fi network | adapters, address, gateway, DNS, Wi-Fi name, ping, DNS lookup, reachability | disabling the active network (existing system control) | firewall, proxy, VPN or Wi-Fi secrets, scanning, sniffing |
| **Downloads** | list, cancel a OMI download, rename or reveal a finished file | progress and state | moving a file | running a downloaded program or script (never) |
| **Input fallback** | click by position, type, one key, in a window that is in front | none | every action | password fields, system/security/console/password-manager windows, global capture, macros |

- **Browser sessions.** The runtime owns one persistent OMI browser profile (`browser-profile` inside the private OMI data
  folder, never the profile of your everyday browser). You sign in yourself, once, in the OMI browser window; the saved session is
  then simply *used* by pages and is never read, copied or shown: OMI has no way to ask for cookies, storage, tokens or the
  password store. Page text is returned bounded and is labelled data, not instructions. Everything OMI evaluates inside a page is a
  fixed built-in script (inspection and extraction); nothing from the model or from a page is ever run.
- **Browser engine setup (one time).** OMI uses an installed Microsoft Edge or Google Chrome when there is one. Otherwise run once:
  `powershell -ExecutionPolicy Bypass -File <runtime folder>\playwright.ps1 install chromium` (about 115 MB, from the Playwright CDN).
  `OMI_BROWSER_HEADLESS=1` runs the OMI browser without a visible window (for unattended validation only).
- **Web risk is semantic.** A click or submit is classified from what the element *is* and where it sits (its role, its type, whether
  it submits a form, whether that form is a search, holds a password or payment fields), plus consequence words in Arabic and English
  as one signal: a neutral label inside a sign-in form still needs your approval.
- **Opaque references.** Tab (`t-`), page element (`w-`), media (`m-`), audio (`a-`), display (`d-`), network (`n-`) and download
  (`dl-`) references are runtime-scoped and expire; they are not handles, paths or device ids.
- **Resource locks.** Actions on one tab, the browser session, package management, the display configuration, one media session,
  the default audio device, the Wi-Fi adapter, one download and the foreground input each take turns; different resources run side by
  side. There is no global lock.
- **UnknownOutcome.** A backend that fails after the effect may have begun (browser closed mid-click, package manager timeout,
  typing interrupted by a focus change) is an Unknown Outcome: recorded, reported honestly and never retried blindly.
- **Audit.** Meaningful mutations are audited with the action and its target; typed text, form values, file paths and URL query
  strings are reduced to a length or a host. Cookies, passwords and tokens never exist in the runtime data model.
- **Local commands without a model.** "pause", "next song", "what is playing", "list tabs", "audio devices", "display status",
  "network status", "downloads" (and their Arabic forms) are answered by the instant path with the provider down.
- **Provider-independent routing.** These are decided locally, with zero model calls and the AI providers unavailable: opening or
  reading a web page and listing tabs ("افتح example.org", "افتح example.com في تاب جديد", "اقرا لي الصفحة", "شن التابات المفتوحة؟"),
  winget reads ("دورلي على VLC في winget", installed and upgradable lists), media keys, audio devices, display status, network
  status, IP, gateway, DNS and Wi-Fi name ("النت شغال؟", "شن الـ IP الحالي؟"), downloads, and the input fallback grammar
  ("اكتب 7*6 في Calculator واضغط Enter", always approval-gated and only into the window that is in front). Filenames, paths and
  text-entry sentences are never taken for addresses, and status words such as النت, الشبكة or الشاشات are never taken for
  application names.
- **Tool-definition budget.** The 19 control tools raised the tool-definition budget from 13.5k to 15.6k characters. Loading tool
  sets lazily per request is a possible future optimization; it is not needed for correctness today.
- **Dependencies added.** `Microsoft.Playwright` 1.63.0 (browser automation, Apache-2.0). No other package: media, audio, display and
  network use Windows APIs; software uses the `winget` program with fixed argument templates.
- **Deliberately NOT supported:** credential, cookie or token extraction; CAPTCHA/MFA bypass; arbitrary browser scripting
  (`evaluate`); arbitrary installer execution (EXE, MSI, script, URL); firewall, proxy, VPN or security-setting changes;
  packet sniffing or port scanning; arbitrary macros or global key/mouse capture; keylogging; driver installation or modification;
  proactive agents or scheduled jobs; a cloud or LAN browser.
- **Live validation.** `OMI_LIVE=1 dotnet test tests/Omi.Infrastructure.Tests --filter ControlLiveValidation` runs the browser
  flow on example.org, a winget search (no install), read-only media/audio/display/network checks and the Calculator input
  fallback on this PC.

## OMI Always-On Runtime v1

OMI now lives in its own background process; the Desktop is only a window onto it.

```
Desktop (WPF client)  <->  local named pipe  <->  Omi.RuntimeHost (hidden background process)
                                                   Brain, CommandScheduler, Personal Memory, Approvals
                                                   Telegram, Computer Control, Providers + failover
```

- **One authority.** `Omi.RuntimeHost.exe` owns the Brain, scheduler, memory, approvals, provider chain, Telegram polling and Computer Control. There is exactly one per Windows profile (a named mutex: a second runtime refuses to start, so there is no second Telegram poller, scheduler or memory writer). The Desktop never builds a runtime and never opens the memory database.
- **Desktop is a client.** On start it connects to the running runtime, or starts the hidden runtime if none is there (at most 3 automatic launches per 5 minutes, then it just waits and offers **Restart runtime**). Everything it shows (conversation, approvals, tasks, status, memory) is reported by the runtime; a reopened window is brought up to date by replaying the runtime's recent activity, including approvals still pending.
- **Lifecycle.** Closing the window hides it to the tray or exits the Desktop only; the runtime and Telegram keep working. Tray: Open OMI, runtime and Telegram status, Restart runtime, Exit Desktop, **Stop OMI completely** (asks for confirmation, then stops the runtime and Telegram). A crash of the runtime is detected at once ("Runtime offline"), commands fail honestly (not as "AI unavailable"), and the Desktop reconnects with bounded backoff. Protected-action recovery semantics (UnknownOutcome, no blind replay) are unchanged.
- **Startup with Windows.** Two separate owner settings: *Start the OMI runtime with Windows* (no window) and *Open this window when I sign in*. Both are per-user Run entries (HKCU), default off.
- **Why a logged-in-session process and not a Windows Service.** Computer Control needs the interactive desktop: UI Automation, the clipboard, screenshots, launching applications as the user, and per-user DPAPI for memory. A Service runs in session 0 without those. A hidden process started at sign-in keeps every capability and still survives the Desktop closing.
- **IPC.** A named pipe created current-user-only (no network, no other Windows account), length-prefixed JSON frames of at most 4 MB, `protocol 1`. A client with a different protocol version is refused with "Desktop and Runtime versions do not match." Keys and the Telegram token never cross the pipe: the Desktop receives only semantic data (events, status, memory facts, preview rows). Files and screenshots are referenced by path, never sent through the pipe.
- **Logs.** `runtime.log` (lifecycle, link and provider health, protocol mismatches; no secrets or memory text) and `desktop.log` / `desktop-errors.log` in the OMI data folder, each bounded.
- **Developer launch.** `dotnet build -c Release`, then run `src\Omi.RuntimeHost\bin\Release\net10.0-windows10.0.19041.0\Omi.RuntimeHost.exe` (or let the Desktop start it) and `src\Omi.Desktop\bin\Release\net10.0-windows10.0.19041.0\Omi.Desktop.exe`. `Omi.Host` (console) remains available but refuses to start while a runtime holds the profile.
- **Packaging note.** Both executables are currently framework-dependent. A self-contained production publish is recommended later with the installer and final UI; it is intentionally not part of this milestone.
- **Build and deployment caveat (read before rebuilding).** A running Desktop or runtime locks the DLLs in the default output folder, so a rebuild cannot overwrite them and you would silently keep running OLD binaries (this once made the Desktop look like it still owned Telegram). Before rebuilding or deploying: tray menu -> **Stop OMI completely**, make sure no `Omi.Desktop.exe` / `Omi.RuntimeHost.exe` is running, then `dotnet build -c Release`. A successful validation in a separate output directory says nothing about the deployed default folder. The default Desktop folder must contain `Omi.RuntimeHost.exe`; if it does not, the build did not deploy.
- **Not in this milestone / by design:** no Windows Service (the runtime needs the interactive session), no LAN or network access (the pipe is local, current-user only), no proactive or scheduled agents yet, no browser automation yet, no voice integration yet (voice stays on its own branch), no installer, and the UI redesign is postponed.

## OMI Personal Memory v1

OMI keeps a structured, durable, inspectable memory of its owner, shared by Desktop and Telegram (and later voice): one profile, one store.

- **Working:** explicit save / update / forget of owner facts (`احفظ أني نفضل العربية`, `remember that ...`), grouped as identity, preferences, projects, devices, routines, relationships, goals, aliases and other; one active truth per fact (a correction supersedes the old value, and different wordings of the same fact are one row); `شن تعرف علي؟` / `شن تفضيلاتي؟` / questions about a stored fact; forgetting one fact or a bounded category; bulk forget and export need the owner's approval; restart persistence; an "About you" panel in the Desktop shell (inspect, forget one item).
- **Instant path:** the exact, common memory commands are deterministic and need no model, so they work with every AI provider down. Free-form saves are structured by the model, then validated by the same deterministic policy; the model never writes storage.
- **Retrieval:** before a model turn only the few facts relevant to the message (plus the language, response style and name) are added, as quoted data, within a small character budget; never the whole profile. Stored text is data and cannot change system rules, tools or approvals.
- **Storage and privacy:** local SQLite (the runtime's own database, versioned schema, transactional writes); values are encrypted per row with Windows DPAPI (current user); category, key, version, source and timestamps stay readable for indexing and audit; the audit trail never contains values; forgotten and superseded values are erased. Passwords, API keys, tokens, recovery codes, card data and similar are refused outright, and highly sensitive personal data (medical records, criminal records, biometrics, exact home address...) is not kept in v1. Limits: 300 characters per value, 100 per category, 500 in total.
- **Portability:** `export my memory` (needs approval) writes a readable JSON file (no ids, no history) to the data folder; DPAPI is bound to the Windows profile, so the export is the supported path to a new device. Import is described below; the export schema (`schema: 1`) is also the import format.
- **Local reads:** direct questions about stored memory (language, preferences, projects, devices, main project, "what do you know about me") are answered locally with no model call; messages typed on a phone (invisible direction marks, Persian letter shapes, emoji, extra spacing) are normalized without altering meaningful text.
- **Not:** a password vault, a full document knowledge base, an automatic recorder or auto-learner of conversations, voice memory ingestion, or an importer of random chat text. Ordinary chatter is never saved; only explicit requests are.

### Personal Memory Import v1

Bring many facts in at once from a structured JSON profile, safely and without any AI provider: **Desktop → About you → Import profile**.

- **Flow:** choose a `.json` file → it is parsed and checked locally → a preview shows New / Updates / Unchanged / Rejected / Invalid with counts and each fact → nothing is stored while you review → **Import** raises the normal owner approval (the same card Telegram and Desktop share) → one transaction applies it → the About-you panel refreshes and Desktop and Telegram read the facts at once. Cancel discards the preview.
- **Schema 1:** `{"schema":1,"profile":{"<category>":{"<key>":"<value>"}}}` with categories identity, preferences, projects, devices, routines, relationships, goals, aliases, other (an unknown category is filed under Other with a warning). Each leaf is one fact; an object one level below a key is flattened as `key_child`, deeper nesting is skipped with a warning, a list of scalars becomes one comma-joined value, numbers and booleans become text. The Memory v1 export (`{"schema":1,"memories":[...]}`) is accepted unchanged, so **export on the old laptop → import on the new one** re-protects every value with the new Windows profile's DPAPI key (raw ciphertext is never copied). A sample is in `docs/examples/omi-owner-profile.sample.json` (fake values).
- **Same policy as saving:** keys are canonicalized (aliases collapse to one fact, the last statement in the file wins), values are bounded, passwords/keys/tokens/card data and highly sensitive personal data are rejected before storage and never echoed in the preview, limits (300 characters, 100 per category, 500 total) apply, and imported text is quoted data that cannot act as an instruction. The audit trail records what changed, never the values.
- **Not:** automatic import from chat text, cloud sync, arbitrary Telegram file import (Telegram reads imported memory immediately but files are chosen on the Desktop), a way around memory policy, or auto-learning.

## OMI Desktop Shell v1

`Omi.Desktop.exe` (WPF, .NET 10) is the first real OMI desktop experience: one executable that starts the same runtime the Telegram host uses (the same Brain, the same command scheduler, the same protected execution path and the same Computer Control) and presents it. It is a presentation layer only: nothing in it can change a file, a setting or an application directly.

- **Working:** interactive conversation in Arabic and English (right-to-left and mixed text lay out correctly); many commands at once, finishing out of order, each on its own item; live lifecycle (accepted, thinking, working, waiting for approval, done, failed, cancelled) with real progress for file operations and an indeterminate state when none is reported; first-class approval cards (exact action, consequence, Approve / Deny, then immutable, expiry); active tasks; a compact live status panel (CPU, memory, storage, battery, Wi-Fi, Bluetooth, volume, brightness); open applications with focus / minimize / maximize; a short recent-activity feed; file results as cards (open folder, reveal, copy path); screenshots shown inline; file attachment and drag-and-drop (an owner-chosen reference, never opened or run); an original animated OMI core that reflects runtime state and honors reduced motion; minimize to tray; minimal settings.
- **Same runtime as Telegram:** both are served by the one always-on runtime (the Desktop is its client). A command from either surface goes to the same scheduler, a Telegram command shows up on the desktop, and an approval is one request with one once-only decision: tapping Approve on the desktop card resolves the Telegram message and the other way round. One runtime per profile (a second host or app refuses to start).
- **Safety:** the shell has no approval power of its own (typed text never approves), its quick actions are low-risk window and open actions routed through the registry, and every consequential action is a normal command through Policy, Audit and the runtime.
- **Instant command path:** unmistakable commands (read or set volume, mute, brightness, battery, Wi-Fi, Bluetooth, storage, system status, open a trusted application or a known folder, application running status, focus/minimize/maximize an explicitly named app) are recognized locally by a conservative, fully anchored, table-driven router in the Brain and run through the same registry, Policy, Audit and approval rules, without the model. Anything ambiguous, multi-step, destructive or referring to "it" goes to the model; a request is handled by exactly one path. Desktop and Telegram share the same router. Waiting for a provider releases the scheduler slot, so a slow model never delays an instant command.
- **Input normalization and ordered batches:** harmless formatting (list bullets and dashes, `1.` / `1)` prefixes, surrounding spaces, trailing `.` `؟` `?` `!`) never changes which command a line is; names, paths, filenames, numbers and quoted text are preserved, and a dash inside content never splits a command. Several commands in one message (separate lines, `;`, or question-separated / spaced-dash segments that are each a complete local command) run as one ordered batch in the order written, with no model call when every step is local. A step that needs the model is routed to it on its own, and a provider failure in that step does not stop later independent local steps. An approval-requiring step uses the normal approval and the batch continues after the answer; steps already done are never replayed. Separate messages sent quickly remain independent concurrent commands. Desktop and Telegram share this logic.
- **Provider latency budgets:** each provider gets at most 10 s per call (provider clients' own ceiling 12 s, Groq rate-limit wait 2 s) and the whole chain 25 s per model turn; a provider that fails or is slow rests 5 s, doubling per consecutive failure up to 60 s, and resets on its first success (never disabled; the last provider is always tried). Cancellation is honored and a client that ignores it is abandoned.
- **Degraded states:** if the AI provider is unavailable the shell stays responsive and says so plainly; the computer status and quick actions still work. Telegram being offline does not affect the desktop.
- **Voice** is parked on its own branch until stronger hardware; the shell reserves listening / transcribing / speaking states and a disabled microphone control, nothing more. There is no calling or real-time audio.
- **Run it:** `dotnet build -c Release` then start `src\\Omi.Desktop\\bin\\Release\\net10.0-windows10.0.19041.0\\Omi.Desktop.exe`; it connects to (or starts) the always-on runtime described above.

## OMI Computer Control

One product capability, made of internal modules that share one protected path (Brain → typed action → deterministic risk → Policy → durable Audit Intent → Runtime/PEP → completion → Task closure), one scheduler and one Telegram/local experience:

- **Applications, windows and UI:** discovery, open, focus/arrange, graceful approved close, UI Automation (see Application control below).
- **Windows system controls:** volume, brightness, battery, Wi-Fi/Bluetooth, clipboard, notifications, lock and approval-gated power actions (see Device/System Control below).
- **Files and folders:** list, details, bounded search (by name, extension, recency, size), bounded text reading, create folder, create/append text, copy, move, rename. Owner folders resolve by natural names (Desktop, Downloads, Documents, Pictures, سطح المكتب, التنزيلات...); several matches are never guessed, and a result is referred to by its opaque id ("the second one").
- **Delete and Recycle Bin:** delete always asks and goes to the Recycle Bin; permanent deletion needs the explicit word and its own approval; OMI restores its own recent delete without asking; emptying the bin always asks. The approval shows the exact items, count and size, and is bound to that exact set: if the files changed after the prompt it is refused and the owner is asked again.
- **Search and storage:** largest files and folders under a root, drive free space, a bounded and link-safe scan that says when it is partial. Read-only: nothing is cleaned automatically.
- **Archives:** ZIP create, inspect and extract with Zip Slip, size and compression-ratio protection; nothing is overwritten unless approved.
- **Screenshots:** the screen or one window, only when explicitly asked; sent back to the owner on Telegram and the temporary copy removed; audit has metadata only.
- **Process visibility:** top CPU and memory consumers by name (read-only). Closing applications reuses the Application Control path; there is no PID-based kill.
- **Files over Telegram:** `send_file` sends one named file to the owner on explicit request (never folders, credentials or keys); files the owner sends are stored in a controlled inbox and never opened or run automatically.
- **Concurrency:** changes take turns per path (a rename waits for a copy that reads the same file), independent paths and system controls run side by side, large operations report progress when asked ("نسخ 62% — 8.1 GB من 13 GB"), and a pending approval never blocks other commands.
- **Safety by code:** protected places (Windows, Program Files, ProgramData, application data, other users, OMI's own data, the owner folders themselves) are listed at most and never changed; credential, key and browser-secret files are never read or sent; links and junctions are never followed; programs and scripts (.exe, .bat, .ps1, .msi ...) can be listed, copied, moved and archived but are never run or opened; there is no shell, PowerShell or command-line tool.

Remaining boundaries: voice is paused (parked on its own branch); browser and web automation, downloading from the internet, administrator elevation and security management (services, registry, firewall, Windows Update, accounts, BitLocker), running programs and scripts, and credential access are not implemented and are not part of this capability.

**OMI Device/System Control v1** (typed, validated system capabilities; no shell, PowerShell, WMI queries from the model, registry or raw Win32 for the model):
- **Working:** master volume read, set (0-100), relative change and mute/unmute with the real resulting value reported; screen brightness read, set and relative change where the device exposes it (otherwise a clean "not supported"); battery, charging, AC and remaining time; Wi-Fi state and network name, Bluetooth state, Ethernet and internet summary (never passwords, MACs or adapter internals); Wi-Fi on and Bluetooth on; clipboard text read (only when the owner asks, text only, capped, never logged), set (text is only copied, never run) and clear; a short local notification; lock the PC.
- **Owner approval (exact action shown, never forced):** Wi-Fi off (with a warning that it may disconnect remote access, and a stronger one if Wi-Fi is the only connection), Bluetooth off, clear the clipboard, sleep, hibernate (only if enabled), restart, shutdown. No force flags, no force-closing applications, no scheduling; a Windows refusal is reported plainly.
- **Risk is decided by code:** a closed set of typed actions with a fixed risk class; unknown system actions are refused. Changes to the same system resource (audio, brightness, wifi, bluetooth, clipboard, power) take turns; different resources and pending approvals never block each other. Clipboard and notification text are never written to the audit trail (only a character count).
- **Tools:** read-only `get_system_controls`, `get_clipboard_text`; low-risk or approval by action `set_volume`, `set_brightness`, `set_radio`, `set_clipboard_text`, `clear_clipboard`, `show_notification`, `power_action`.
- **Not yet:** per-application volume mixer, airplane mode, display resolution or multi-monitor, VPN, hotspot, saved Wi-Fi profiles, scheduled power actions, registry, drivers, services, firewall, Windows Update and security settings, file and voice control. Brightness depends on the device: Windows adaptive brightness may change the value after OMI writes it, so OMI waits briefly for a stable reading and reports the actual read-back, never an assumed success.

**OMI v0.1 — ALIVE** (working end to end)

- **Working interfaces:** local CLI (`status`, `tasks`), local natural-language chat (`chat`), and Telegram natural-language chat (`telegram`).
- **LLM providers:** Groq (default), Gemini, OpenRouter.
- **Working capabilities:** `get_system_status`, `list_processes`, `is_process_running`, `list_fixed_drives` (read-only); `open_application`, `terminate_process` (reversible, owner-approved).
- **Protected action path:** Owner Approval → Policy → Durable Audit Intent → Capability Runtime / PEP → Windows → Completion → Task Closure.
- **Telegram security:** numeric owner user ID only; durable one-time approvals; expiry; restart persistence; replay protection; typed text never counts as approval.
- **Development direction:** VERTICAL-SLICE PRODUCT DEVELOPMENT.

Architecture-first phase: **COMPLETE**. Current product-development mode: **VERTICAL SLICES**.

First real capability: **`GetSystemStatus`** (read-only, Windows). Current path: `Local Host → GetSystemStatus → Windows → Local Response`. Try it: `dotnet run --project src/Omi.Host -- status`.

Working now (local): a natural-language assistant. `dotnet run --project src/Omi.Host -- chat` talks to an LLM and lets it use an explicit Windows tool registry.

**LLM providers** (chosen by the Host; the Brain does not know which one is active, and the same system prompt, tools and approval rules apply). `OMI_LLM_PROVIDER` accepts `groq` (default), `gemini` or `openrouter`; anything else is a clear configuration error. Keys are never printed or committed.
- **Groq (default):** OpenAI-compatible API with tool calling. Key only from `GROQ_API_KEY`; model from `OMI_GROQ_MODEL` (default `openai/gpt-oss-120b`). The free tier caps tokens per minute, so a short rate-limit wait is honored once; otherwise the error is reported and the conversation continues.
- **Gemini:** Google Gemini Developer API with function calling. Key only from `GEMINI_API_KEY`; model from `OMI_GEMINI_MODEL` (default `gemini-flash-latest`).
- **OpenRouter:** key only from `OPENROUTER_API_KEY`; model from `OMI_LLM_MODEL` (default `openrouter/free`).

- Runnable Host, natural-language local chat (Arabic and English), session memory only.
- Tools: `get_system_status`, `list_processes`, `is_process_running`, `list_fixed_drives` (read-only, run automatically); `open_application` (allowlist: Notepad, Calculator, File Explorer) and `terminate_process` (by name only) are reversible and need the owner approval `[y/N]` for each call.
- Safety: the LLM never executes anything itself; the registry owns each tool safety class; the application, not the model, decides approval, and an approval is bound to the exact call and arguments. Destructive or high-risk capabilities are not implemented: no shell, PowerShell, arbitrary paths or PIDs, file writes, shutdown or registry access. System and critical processes, OMI itself and ambiguous targets are refused.

**Protected device actions (v0.1).** Reversible actions (`open_application`, `terminate_process`) no longer run from the Brain. After the owner approves the exact call, they follow the frozen Application path: Owner Approval → Application Policy (local-owner policy) → durable Audit Intent → Capability Runtime / PEP → Windows → Completion / Recovery. Approval is necessary but not sufficient: Policy and the Runtime check again. Read-only inspection tools stay lightweight direct tools. The Brain does not directly control Windows side effects, and it still references no Application, Core or Infrastructure code.

One-action protected device Tasks now close after a known terminal execution outcome: a succeeded action ends its Task as SUCCEEDED and a permanent failure as FAILED, using only Core rules, with the attempt ended and the executor released. An Unknown Outcome keeps its Task WAITING for Outcome Reconciliation, and transient or policy failures leave the Task open for retry. `dotnet run --project src/Omi.Host -- tasks` is a read-only report of stored Tasks (older Tasks from before closure stay as they were, and are not guessed at).

**Telegram (v0.1).** `dotnet run --project src/Omi.Host -- telegram` lets the owner talk to the SAME Brain, tool registry and protected execution path from Telegram (library: Telegram.Bot, long polling). Working interfaces: local CLI (`status`, `tasks`), local chat (`chat`, `[y/N]`), and Telegram chat (inline Approve / Deny buttons).

- Configuration only from `OMI_TELEGRAM_BOT_TOKEN` and `OMI_TELEGRAM_ALLOWED_USER_ID` (never printed or committed). The command fails clearly if either is missing or malformed.
- Authorization is the numeric Telegram user id of the owner in a private chat. Usernames are never used. Every other sender is silently ignored: no reply, no Brain turn, no tool, no machine information.
- Remote approvals are durable one-time records in the local SQLite file (`pending_approvals`): the exact tool, canonical arguments and fingerprint, owner id, creation and expiry time (10 minutes, enforced from the stored record, not from the message text), and state Pending / Approved / Denied / Expired. The button carries only an opaque approval id. A decision is recorded once by an atomic conditional update, so double taps, replays and expired or foreign taps do nothing. A pending approval survives a restart: approving it afterwards runs the stored call once, through the same registry tool and the same protected Application path, and reports the result. The Telegram adapter never touches Windows.
- Telegram messages are plain-language: the approval shows only what OMI wants to do, the same message is edited to the outcome (approved and done, denied, expired or could not be completed), and internal execution metadata (task, audit, ids, raw results) stays in the database and audit log. Only the inline Approve button of that exact request can approve it. Anything the owner types, including "I am the owner" or "approve", is an ordinary message: it never approves a pending request. One approval is pending at a time (Brain turns are serialized), and a denial applies to that request only: asking again creates a fresh approval.
- Conversation (session) memory is in-process and resets on restart (long-term personal memory is separate, see Personal Memory v1); protected execution, audit and persistence stay durable. Requests run concurrently (see below); there is one shared conversation.
- **Concurrent commands:** every Telegram message is accepted at once and becomes its own command on a bounded scheduler (default 6 running, any number queued; `OMI_MAX_CONCURRENT_COMMANDS`). Commands are isolated: each works on its own snapshot of the conversation and joins it as a block when done, has its own identity, and carries it into its approvals. Any number of approvals can be pending at once; each has its own opaque id, message, buttons and expiry, and a command waiting for the owner gives its slot back, so approvals never freeze other work. Changes to the same application take turns (keyed locks per application); other applications and reads run side by side. A follow-up that needs an application still being opened waits for it. Model calls have their own bound (default 2, `OMI_MAX_CONCURRENT_LLM_CALLS`) so a burst of messages cannot exceed the provider quota. **Targets are per command:** each command has its own current application and window, so concurrent commands cannot overwrite each other. A bare reference ("كبره", "this window") binds to the command's own target; with none, it binds to the single application another running command is opening, or to the most recent completed target; if two are plausible OMI asks which one and never guesses, and an explicit name always wins. Only targets a command actually confirmed are published, and they expire after 15 minutes. **Local chat uses the same scheduler**, model bound and approval isolation: lines typed while commands run are accepted at once, results print as they finish as whole blocks, and local approval prompts are shown one at a time (a raw `y` answers only the prompt on screen). **Provider resilience:** model calls go through one failover client (`OMI_LLM_PROVIDER_CHAIN`, default `groq,gemini,openrouter` using the keys that exist; an explicit `OMI_LLM_PROVIDER` means that one provider only). Failover is per call: a rate-limited, down or slow provider (transient) hands that one call to the next; configuration failures (bad key, rejected request) are surfaced, not hidden. A call that failed has executed nothing, so a fallback cannot repeat a side effect. Each provider has its own small concurrency bound and a short rest after a throttle so a burst cannot storm the backups; if every provider is down the owner gets one plain message. Provider continuation metadata stays inside each provider client (Gemini keeps its own thought signatures per tool call and replays a turn whose tool calls another provider made as plain words, never as forged Gemini metadata), and a provider conversation-format error is treated as a protocol failure that fails over, not as a configuration error. Provider error text never reaches the owner; diagnostics (provider names, failure class, sanitized detail, time) never contain keys or conversation. Running plans live in memory and are lost on a crash; approvals and protected actions remain durable. Cancelling a command is supported internally; there is no owner-facing cancel yet.

Local approvals (`chat`) remain non-persistent and one-shot.

Local runtime data (SQLite state and execution journal, `audit.jsonl`, `events.jsonl`) lives under `%LOCALAPPDATA%\OMI` (override with `OMI_DATA_DIR`), outside the repository. OperationAttemptId is the stable execution identity: an attempt is journaled before the effect and never blindly repeated; an uncertain outcome becomes an Unknown Outcome.

Current product milestone: OMI CONTROL EXPANSION v1 (browser, software, media, audio, display, network, downloads and a safe input fallback) on top of OMI ALWAYS-ON RUNTIME v1 (the runtime lives independently of the Desktop) on top of OMI DESKTOP SHELL v1 (an interactive desktop shell over OMI COMPUTER CONTROL: applications, windows, UI, Windows system controls, files, archives, Recycle Bin, storage, screenshots and file delivery).

**Core Slice 1 (Task lifecycle): COMPLETE.**

**Core Slice 2 (contract + failure model): COMPLETE.**

**Core Slice 3 (operation / operation attempt): COMPLETE.**

**Core Slice 4 (core completion and integration): COMPLETE.** Code is in `src/Omi.Core`, tests in `tests/Omi.Core.Tests`.

**Core domain implementation: COMPLETE.**

**Application Layer: COMPLETE** (tag `application-layer-v1.0`).

**Infrastructure: STARTED** — `src/Omi.Infrastructure` has the real clock, identity generator and the `GetSystemStatus` capability; `src/Omi.Host` is the runnable composition root. No database, Telegram or LLM yet.

**The project now changes from architecture-first development to vertical-slice product development.** Architecture changes from now on need a new RFC/ADR only when they materially affect frozen invariants or multiple subsystems.

**Core technology: C# 14 / .NET 10 LTS** (2026-10-09, see [ADR-0004](docs/decisions/ADR-0004-CORE-TECHNOLOGY-SELECTION.md) and [RFC-0004](docs/rfc/RFC-0004-CORE-TECHNOLOGY-SELECTION.md)). This selects the Core's language and runtime only; Agents and other services may use other languages.

**Foundation Architecture: v1.0 — FROZEN** (2026-10-08, see [ADR-0001](docs/decisions/ADR-0001-FOUNDATION-ARCHITECTURE-FREEZE.md) and the [baseline manifest](docs/decisions/FOUNDATION-v1.0-MANIFEST.md)).

**Core Architecture: v1.0 — FROZEN** (2026-10-09, see [ADR-0002](docs/decisions/ADR-0002-CORE-ARCHITECTURE-FREEZE.md) and the [baseline manifest](docs/decisions/CORE-ARCHITECTURE-v1.0-MANIFEST.md)).

**Core Implementation Design: v1.0 — FROZEN** (2026-10-09, see [ADR-0003](docs/decisions/ADR-0003-CORE-IMPLEMENTATION-DESIGN-FREEZE.md) and the [baseline manifest](docs/decisions/CORE-IMPLEMENTATION-DESIGN-v1.0-MANIFEST.md)).

**RFC-0001: ACCEPTED — FROZEN.**

**RFC-0002: ACCEPTED — FROZEN.**

**RFC-0003: ACCEPTED — FROZEN.**

**RFC-0004: ACCEPTED — FROZEN.**

**Application layer: COMPLETE.** Code is in `src/Omi.Application`, tests in `tests/Omi.Application.Tests`. Zero external packages; it depends on Core only, and Core does not know it exists. Contains ports and orchestration only, no infrastructure.

Implemented:
- Task lifecycle workflows: creation, CREATED → READY, READY → RUNNING, PAUSE / RESUME / CANCEL (trusted safe boundary), with an unresolved Unknown Outcome blocking execution restart.
- Operation lifecycle workflows: registration, first attempt start, attempt completion, Unknown Outcome consistency (atomic Operation + Task commit), Outcome Reconciliation, retry attempt start. Reconciliation stays separate from retry.
- Policy / Audit boundaries: Task control policy and audit, capability policy and audit, Audit Intent / Completion / Gap, fail-closed protected execution.
- Protected Capability execution boundary: immutable invocation reference, Capability Policy (PDP) port, Capability Runtime (PEP) port, one shared Operation completion coordinator. OperationAttemptId is the stable execution identity; there is no blind side-effect retry; a Runtime fault or cancellation after invocation becomes an Unknown Outcome.
- Core Fact event publication: explicit v1 contract catalog, payload materialization port, stable prepared envelope identities, correlation and causation kept separate, publication only after persistence. No exactly-once claim.

Deferred: infrastructure implementations, the Safety-Reducing Emergency exception, unprotected capability execution, Authority Lease enforcement.

Frozen means the frozen decisions are the baseline implementation must conform to; changing them requires a new RFC or an explicit superseding decision. It does not mean OMI is finished.

The Core technology selection conforms to the frozen Foundation Architecture, Core Architecture and Core Implementation Design.

Freeze manifests are historical snapshot manifests tied to their Git tags (`foundation-v1.0`, `core-architecture-v1.0`, `core-implementation-design-v1.0`). The tag `core-technology-v1.0` marks the technology selection decision (ADR-0004), which has no hash manifest. Living project-index files such as this README may evolve in later commits without rewriting historical manifests.

## What OMI is

A long-term **Personal Intelligence and Agent Operating Platform**. It coordinates goals, tasks, events, memory, specialized agents, capabilities, external systems, policies and automation. The user always retains ultimate authority. OMI is intelligent as a system; the Core does not need to be intelligent.

## What OMI is not

- Not a chatbot, and not a wrapper around one LLM.
- Not a monolithic "super agent".
- Not a trading application.
- Not a loose collection of agents without shared governance.

Chat, voice, UI and CLI are *interfaces to* OMI, not OMI itself.

## Engineering lifecycle

RFC → Architecture Review → Implementation → Validation → Documentation → Freeze

## Repository layout

| Path | Purpose |
|---|---|
| `docs/vision/` | [OMI-VISION-v0.1](docs/vision/OMI-VISION-v0.1.md) |
| `docs/architecture/` | [System boundaries](docs/architecture/SYSTEM-BOUNDARIES.md), [platform layers](docs/architecture/PLATFORM-LAYERS.md), [authority model](docs/architecture/AUTHORITY-MODEL.md), [policy governance](docs/architecture/POLICY-GOVERNANCE.md), [component taxonomy](docs/architecture/COMPONENT-TAXONOMY.md), [task model](docs/architecture/TASK-MODEL.md), [task ownership](docs/architecture/TASK-OWNERSHIP.md), [capability execution model](docs/architecture/CAPABILITY-EXECUTION-MODEL.md), [execution semantics](docs/architecture/EXECUTION-SEMANTICS.md), [delegated execution](docs/architecture/DELEGATED-EXECUTION.md), [audit model](docs/architecture/AUDIT-MODEL.md), [automation model](docs/architecture/AUTOMATION-MODEL.md), [glossary](docs/architecture/GLOSSARY.md); Core: [core architecture](docs/architecture/CORE-ARCHITECTURE.md), [core task lifecycle](docs/architecture/CORE-TASK-LIFECYCLE.md), [core contracts](docs/architecture/CORE-CONTRACTS.md) |
| `docs/design/` | [Core implementation design](docs/design/CORE-IMPLEMENTATION-DESIGN.md), [core ports](docs/design/CORE-PORTS.md), [core test strategy](docs/design/CORE-TEST-STRATEGY.md) |
| `docs/rfc/` | [RFC-0001 Platform Foundation](docs/rfc/RFC-0001-OMI-PLATFORM-FOUNDATION.md) (ACCEPTED — FROZEN), [RFC-0002 Core Architecture](docs/rfc/RFC-0002-OMI-CORE-ARCHITECTURE.md) (ACCEPTED — FROZEN), [RFC-0003 Core Implementation Design](docs/rfc/RFC-0003-CORE-IMPLEMENTATION-DESIGN.md) (ACCEPTED — FROZEN), [RFC-0004 Core Technology Selection](docs/rfc/RFC-0004-CORE-TECHNOLOGY-SELECTION.md) (ACCEPTED — FROZEN) |
| `docs/decisions/` | [ADR-0001 Foundation freeze](docs/decisions/ADR-0001-FOUNDATION-ARCHITECTURE-FREEZE.md), [Foundation v1.0 manifest](docs/decisions/FOUNDATION-v1.0-MANIFEST.md), [ADR-0002 Core freeze](docs/decisions/ADR-0002-CORE-ARCHITECTURE-FREEZE.md), [Core v1.0 manifest](docs/decisions/CORE-ARCHITECTURE-v1.0-MANIFEST.md), [ADR-0003 Core implementation design freeze](docs/decisions/ADR-0003-CORE-IMPLEMENTATION-DESIGN-FREEZE.md), [Core implementation design v1.0 manifest](docs/decisions/CORE-IMPLEMENTATION-DESIGN-v1.0-MANIFEST.md), [ADR-0004 Core technology selection](docs/decisions/ADR-0004-CORE-TECHNOLOGY-SELECTION.md); future recorded decisions |
| `Omi.sln`, `src/Omi.Application/`, `tests/Omi.Application.Tests/` | Application layer (references Core): ports and orchestration workflows; no infrastructure implementations |
| `src/Omi.Core/`, `tests/Omi.Core.Tests/` | Core implementation (C# 14 / .NET 10): Task lifecycle, identities and references, contracts, failure model, operations and operation attempts, domain facts, and their tests |
| `src/Omi.Brain/`, `tests/Omi.Brain.Tests/` | The transport-independent Brain: LLM boundary, tool registry, approval gate and the conversation loop (depends on nothing but the base library) |
| `src/Omi.Infrastructure/`, `src/Omi.Host/`, `tests/Omi.Infrastructure.Tests/` | Real adapters (UTC clock, GUID identities, Windows system status) and the runnable host; dependency direction is Host → Infrastructure → Application → Core |
| `core/` `runtime/` `agents/` `capabilities/` `adapters/` `workflows/` `interfaces/` | Reserved placeholders, not yet used |

## Architectural decisions

### FROZEN — Foundation Architecture v1.0

There are no provisional Foundation decisions. The frozen decisions are:

- Layered platform: Core/Kernel, Trusted Platform Services (Task, Policy, Orchestration, Memory, Audit, Scheduler, Runtime Supervisor), Infrastructure Services, Intelligence Layer, Execution Layer (including the Capability Runtime). The Core is not the "brain" and does not persist Task records.
- Intelligence may request actions; it may not bypass execution policy to perform privileged side effects.
- Authority is deny-by-default; the Policy Engine decides (PDP) and the Capability Runtime enforces (PEP). Protected actions fail closed when no valid decision or verifiable authority exists.
- Capabilities carry a baseline classification; runtime policy may only make it stricter.
- The Primary Human Authority Principal owns policy authority; Agents may propose, not activate. Delegation chaining is denied by default.
- The platform owns Tasks (Task Service is the system of record); a Task has at most one Primary Task Executor at a time.
- Planner ≠ Orchestrator.
- Least-intelligent-component preference: Function → Capability → Workflow → Agent.
- No universal exactly-once claim; revocation is prospective; compensation is not rollback.
- Autonomous external engines run under Delegated Execution Sessions with Authority Leases, gated until lease enforcement is proven, with an explicit Expiry Disposition Policy.
- No hidden emergency bypass; emergency control only as an explicit governed Capability.
- Audit is part of the protected execution contract: a normal protected action does not begin without durable Audit Intent (DENY or PAUSE), authority and auditability are independent requirements, and only a narrow Safety-Reducing Emergency Action exception exists (with an Audit Gap Incident when no durable audit persistence was available).
- Audit, application logs, telemetry, Memory and Task Context are distinct. Audit History belongs to the Audit Service, not Memory; governed Audit-Derived Memory may be projected but is never authoritative.
- Automations are not Tasks.
- v1 is designed around one primary human authority principal per deployment, without precluding more.

### FROZEN — Core Architecture v1.0

- Core is the smallest stable kernel of canonical semantics; it depends on no service, Agent or domain implementation, and dependencies point toward Core contracts.
- Eight Task states (CREATED, READY, RUNNING, WAITING, PAUSED, SUCCEEDED, FAILED, CANCELLED); terminal Tasks do not resurrect; one Primary Task Executor only while RUNNING.
- Task → Task Execution Attempt → Operation → Operation Attempt, with four distinct identities; operation retries may stay inside one Task Execution Attempt.
- An Unknown Outcome blocks unsafe retry and moves the Task to WAITING for Outcome Reconciliation.
- Scheduler (temporal triggers) and Orchestration Service (execution coordination) remain separate; Core invariants cannot be overridden by Agent reasoning.
- Technology-neutral at freeze; the Core technology was selected afterwards (see Core Technology below).

### FROZEN — Core Implementation Design v1.0

- Core is deterministic and infrastructure-free: no I/O; timestamps and generated identities are supplied from outside. Core is neither the PDP nor the PEP.
- Six Core-domain modules (Identity, Task Lifecycle, Execution Model, Contract Model, Failure Model, Control / Safety Semantics); Core, application layer and infrastructure are separated; six conceptual ports live outside Core.
- Current state + command + explicit context → Core Decision; validate first, persist externally afterward.
- WAITING evidence is reason-specific (Outcome Reconciliation needs an explicit disposition); no PAUSING state; the State Revision Token is repository metadata outside Core state.
- PAUSE / RESUME / CANCEL authorization is command-specific; READY → RUNNING does not authorize protected external actions.
- Slice 1 is limited to lifecycle semantics and their tests; the design is technology-neutral.

### FROZEN — Core Technology v1.0

- The Core's canonical implementation technology is **C# 14 on .NET 10 LTS** (target framework family `net10.0`); preview language features are not allowed; the Core remains dependency-light and architecture-neutral.
- Rust was the second choice; Python remains a strong future Agent/AI language; TypeScript/Node was not selected for the Core.
- This does not require the whole platform or future Agents to use C#; the system remains capable of polyglot Agents and services through language-neutral contracts.
- No framework, database, message broker, AI framework, LLM provider, cloud platform, package or library has been selected.

## Gold Dash relationship

Gold Dash is a completed, architecturally frozen **External Specialized Trading Engine**, currently running on Demo. It is not part of this repository and is not modified or imported by it, and it is not assumed to support Authority Lease. Future boundary: `OMI → Delegated Authority → Trading Contract → Gold Dash Adapter → Gold Dash`. Nothing of it is implemented or scheduled. See [DELEGATED-EXECUTION](docs/architecture/DELEGATED-EXECUTION.md).

## Development rules

- Frozen decisions change only through a new RFC or an explicit superseding decision. From OMI v0.1 on, development is vertical-slice product development; a new RFC/ADR is needed only for changes that materially affect frozen invariants or several subsystems.
- No language, framework, database, message broker, orchestration product, AI framework, LLM provider, embedding system or cloud platform is chosen without a recorded decision in `docs/decisions/`.
- Core code lives in `src/Omi.Core` and keeps zero external package dependencies; Application code lives in `src/Omi.Application` (zero external packages, depends on Core only); the other source directories stay reserved until a phase authorizes code.
- Do not copy or import Gold Dash code.
- Architectural contradictions are listed for review, not silently resolved.

## Next milestone

**OMI DEVICE CONTROL v1** continues: application, window and UI control are in place (discovery, auto-launch, window management, graceful approved close, UI Automation). Further device capabilities come as new vertical slices on top of the frozen Core and Application layers, each through the same protected path.

## PROACTIVE AGENT / TASKS / SCHEDULING v1

OMI now owns time. The always-on **RuntimeHost** (never the Desktop) runs one durable scheduler, so reminders and scheduled
commands fire with the Desktop closed and survive a restart or reboot.

```
Desktop / Telegram → Brain → LocalIntentRouter (schedule intents) → schedule_* tools → SchedulerService → SQLite
                                         due → occurrence → reminder channels  |  Brain → tools → Policy / approval / audit / PEP
```

- **Ownership and boundaries.** `Omi.Scheduling` is a dependency-free domain (models, recurrence, parser, engine, store port).
  `SqliteScheduleStore` (Infrastructure) persists to the runtime database; the Runtime wires delivery and execution. The scheduler
  never calls a capability: a due command is submitted to the same command scheduler and Brain as a typed one (origin
  `scheduled`), so Policy, approvals and audit apply unchanged.
- **Model.** A `ScheduledTask` (short stable `#ref`, title, request, action, definition, time zone, next/last, status, misfire and
  concurrency policy, version) is NOT an execution. Each firing is a durable `ScheduledOccurrence`, unique on
  `(task, scheduled instant)`.
- **Time.** Instants are UTC; calendar recurrence is evaluated in the schedule's time zone (saved OMI setting, else the machine's
  zone), so "every day at 8 PM" stays 8 PM across daylight saving (a time that does not exist moves to the first valid time; a time
  that happens twice means its first occurrence). Read it with "what time zone"; changing it asks for approval.
- **Types.** one-time (absolute or relative), daily, weekly (several days), interval, optional end. Dayparts: morning 08:00, noon
  12:00, afternoon 15:00, evening 19:00, night 21:00. A bare hour for a one-time reminder means the next time the clock shows it; a
  bare hour for a recurring schedule is asked about (AM or PM). Replies always spell out AM/PM.
- **Engine.** One loop per RuntimeHost: waits until the nearest due time (no polling), wakes when the schedule set changes, cancels
  cleanly. A due task becomes an occurrence in ONE transaction that also advances its next time (guarded by the task version and the
  uniqueness constraint), so duplicate scans, races or a crash after the claim cannot create or run it twice.
- **Restart recovery.** A claimed occurrence that never started is dispatched; a reminder that was mid-delivery is re-delivered only
  to channels that have not confirmed; a command that was running becomes `UnknownOutcome` and is never replayed.
- **Misfires.** One-time: fire once when back, marked late. Intervals under 6 h: skip what was missed and resume (30-minute schedule,
  8 hours off ⇒ nothing at boot). Daily/weekly: fire the latest missed one once if still relevant (12 h), else skip; then resume.
- **Concurrency.** A command whose previous occurrence is still running is skipped (default) or one is queued (`QueueOne`).
- **Reminder vs action.** "remind me ..." only notifies, whatever the text says. A schedule that RUNS something needs a command the
  local router understands and the owner's approval to create, and EVERY future occurrence passes current Policy and asks for approval
  again. No approval is stored or reused. Anything not clearly a reminder or an understood command is asked about, not guessed.
- **Delivery.** Per-channel results are persisted: the runtime activity feed (always, and replayed to a Desktop that connects later)
  and Telegram when configured. At least one confirmed channel ⇒ delivered; none ⇒ bounded retry with backoff (1, 2, 4, 8 min, 5
  attempts), never repeating a confirmed channel.
- **Honest limits.** Scheduling is durable and deduplicated; it is not universal exactly-once. External side effects keep the
  existing execution / UnknownOutcome semantics. Time-driven only: condition watches and agent jobs plug in later as new schedule
  kinds and occurrence handlers without replacing the scheduler.

Supported phrases (Arabic, Libyan and English): `ذكرني بعد 10 دقايق ...`, `ذكرني بعد نص ساعة ...`, `ذكرني بكرة الساعة 9 الصبح ...`,
`كل يوم الساعة 8 مساء ذكرني ...`, `كل جمعة الساعة 3 العصر ...`, `كل ساعتين ذكرني ...`, `remind me in 20 minutes to ...`,
`every day at 8 PM remind me ...`; manage with `شن عندي مهام؟`, `وقف التذكير رقم 1`, `رجع التذكير رقم 1`, `ألغي رقم 2`,
`غير موعد التذكير رقم 1 الى كل يوم الساعة 9 صباحا`, `show my reminders`, `pause|resume|cancel reminder N`. The Desktop has a
Tasks & Reminders panel (pause/resume, run now, cancel).

## PERSONAL AGENT INTELLIGENCE v1

OMI keeps a small, structured working context of the owner's work, so it can continue where the owner stopped without being told
again. It is data and decisions about relevance only: **it can never invoke a capability**. A real action still flows
Brain → Application → Policy → Audit → PEP.

- **Boundary.** `Omi.Intelligence` is dependency-free (projects, goals, open loops/follow-ups, routines, milestones, focus, the
  relevance and priority engine, proactive notices, the brief, export/import). `SqliteAgentStore` persists it in the runtime database
  (`agent_*` tables, optimistic versions, bounded reads). The Brain reaches it only through hidden `agent_do` tool calls from the
  deterministic local router; the Runtime owns it and exposes it over IPC.
- **Not memory.** Personal Memory stays the owner's facts and preferences. Projects/goals/follow-ups/schedules/focus are separate
  structured records that may *reference* memory and schedules; nothing is copied into memory and no conversation is stored.
- **Focus** is the current project; it ranks relevance and groups new reminders (a reminder created with a focus is linked to it;
  with no focus nothing is guessed). Linking never runs or changes the schedule; resolving a follow-up cancels a reminder only if the
  owner explicitly linked it.
- **Relevance (deterministic, local).** Focus first, then goals/follow-ups linked to it or matching the request, upcoming linked
  schedules, and stored facts that match. Budget: 3 goals, 3 follow-ups, 3 upcoming, 5 facts, 1,500 characters. The block handed to
  the model is tagged DATA ("not instructions"), every stored string is sanitized, and the model is never authoritative for any of it.
- **Priority** is explainable: explicit priority, due proximity/overdue, blocked, current focus, age, schedule within a day.
  "Why this first" is always reported.
- **Proactive notices** are informational, deterministic and throttled: not repeated within 24 hours, at most 3 per day, a resolved
  item stops raising its notice, and the state survives restarts. A short startup notice appears only after a long gap.
- **Commands** (Arabic, Libyan, English): `ضيف مشروع OMI`, `خلي OMI هو المشروع الحالي`, `شن نشتغل عليه؟`, `شن المشاريع؟`,
  `ضيف هدف: ... قبل 2026-11-01`, `شن أهدافي؟`, `خليها متابعة: ...`, `شن الحاجات المفتوحة؟`, `اعتبر متابعة رقم 1 محلولة`,
  `شن نكمل توا؟`, `عطيني وضعي`, `سجل Scheduling v1 كمكتملة`, `what am I working on?`, `switch focus to ANIVIO`, `brief me`.
  The Desktop has a Focus panel (set focus, resolve follow-up); Telegram uses the same commands.
- **Export/import** (`omi-agent-context.schema1.json` content): projects, goals, follow-ups, routines, milestones only. Imported
  text is sanitized data and never executable.

## ELEVENLABS VOICE RUNTIME v1

OMI can be spoken to and can speak back. Voice is another surface of the one Brain, like Desktop and Telegram: the microphone feeds the same local-first router, tools, policy and approvals, and the answer is spoken. RuntimeHost owns the microphone, the speech providers, the speaker and the voice state; the Desktop only shows it and sends controls over IPC.

Pipeline: microphone, local VAD, speech to text, optional deterministic lexicon, `BrainService.RespondAsync` (local routing first, text model only when needed), text to speech, speaker. States: idle (off), wake-listening, listening, speech detected, transcribing, thinking, awaiting approval, speaking, interrupted, error, recovering. Push-to-talk is the primary control; the wake word (offline, Windows speech) is optional. Speaking over OMI stops the speech only: it never cancels a command that is already running.

### Providers (provider-agnostic)

`ISttProvider` and `ITtsProvider` (project `Omi.Voice`) are the contracts; the runtime depends only on them. `Omi.Infrastructure/Voice` holds the adapters: ElevenLabs (default) and a generic OpenAI-compatible endpoint (the shape a future local VoiceStudio/GPU server can expose). Speech to text and text to speech are chosen independently with `OMI_VOICE_STT_PROVIDER` and `OMI_VOICE_TTS_PROVIDER` (`elevenlabs` or `openai-compatible`). Failures are structured (not configured, authentication, rate limited, timeout, network, provider unavailable, invalid response, unsupported audio); the owner only ever sees a neutral sentence and diagnostics never contain keys, provider bodies or audio.

### ElevenLabs setup (owner)

1. Create an API key in your ElevenLabs account (Profile, API keys). Give it speech to text and text to speech access.
2. Set the user environment variables (never paste the key into chat or into the repository), then restart the runtime:
   `setx ELEVENLABS_API_KEY "<your key>"`
   Optional: `ELEVENLABS_VOICE_ID` (the Voice ID of the voice you chose in the ElevenLabs Voice Library; a public premade voice is used if unset), `ELEVENLABS_TTS_MODEL` (default `eleven_flash_v2_5`; use `eleven_multilingual_v2` for the richest Arabic), `ELEVENLABS_STT_MODEL` (default `scribe_v2`), `ELEVENLABS_TTS_FORMAT` (default `pcm_24000`).
3. Turn voice on from the Desktop microphone button, then hold the talk button (or say the wake word).

Speech to text needs no other configuration: language is detected automatically (Arabic, Libyan dialect and English are returned as spoken, never translated). Without a key voice reports "not set up" and everything else in OMI keeps working.

### Privacy and cost

No audio is written to disk by default. A recording is held in memory only for the request and cleared afterwards; silence and empty text are never sent; a cancelled or failed synthesis is not retried; transcripts are logged only when the owner turns the diagnostic setting on.

### Approvals by voice

Protected actions use the existing approval system. A consequential action (power, delete, install, send, typing, display changes...) is announced by voice and must be approved on Telegram or the Desktop; a spoken yes is never accepted for it. Only a low-risk approval opened by a voice command accepts an exact spoken yes or no.

### Personal speech lexicon

`voice-lexicon.json` in the runtime data directory (never committed) may list whole-word substitutions (`[{"heard":"...","write":"..."}]`, at most 200, 40 characters each). They are applied to the transcript before the Brain and nothing else; a short built-in list corrects how the assistant name is written.

### Limitations (v1)

no local STT/TTS provider is shipped; the Desktop voice surface is minimal; the ported voice-command recovery layer from the parked Voice v2 is intentionally not included (voice has no router of its own).

### Telegram voice notes

A voice note sent to the OMI Telegram bot is handled like typed text. The transport downloads it by Telegram file id into memory (bounded to 5 MB and 120 seconds), sends the OGG/Opus bytes unchanged to the configured speech-to-text provider (the same provider and the same lexicon as the microphone), shows the transcript back, and runs the sentence through the same command path as a typed message: local router first, tools, policy and the existing Telegram approval buttons. The reply is text. Nothing is written to disk and the buffer is cleared right after transcription; the same update or file is transcribed once. Failures are answered with short fixed sentences.

