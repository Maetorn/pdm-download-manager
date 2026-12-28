# PDM — Project Overview

A complete description of PDM for reviewers (human or AI): what it does, how it is built, where every piece lives,
which security decisions were made and why, how it is tested, and what is still unverified.
User-facing documentation is in [README.md](../README.md); build details in [BUILD.md](../BUILD.md); the test log
in [TEST_RESULTS.md](../TEST_RESULTS.md).

---

## 1. What PDM is

PDM is a download manager for Windows 10/11 (x64), comparable in scope to commercial download managers:

- segmented (multi-connection) HTTP downloads with pause/resume,
- a browser extension (Opera, Chrome, Edge, Firefox) that hands browser downloads and videos to the app,
- video downloads through yt-dlp (optional tools, installed on request),
- queues with schedules, history/statistics, site grabber, archive extraction, MP3/MP4 conversion,
- downloads through the open browser, with its VPN or proxy, for what PDM cannot get itself (see §4.7),
- automatic self-update from this repository's GitHub releases.

Repository: `github.com/Maetorn/pdm-download-manager` (public, MIT). Releases are built by CI on every merge to
`main` and published as `v1.2.<run number>` with `PDM-Setup.exe`, `PDM.exe`, `PDM.exe.sha256`.

### Hard project rules

| Rule | Consequence in the code |
| --- | --- |
| **No third-party packages** | Only .NET 10 and Windows components. `nuget.config` allows only `Microsoft.*` / `runtime.*` packages from nuget.org. JSON via System.Text.Json source generation, HTTP via `SocketsHttpHandler`, zip via `System.IO.Compression`, 7z/rar/tar via Windows' own `tar.exe`. |
| **Security first** | Every input from the browser, servers, files and tools is treated as untrusted (see §6). |
| **Must not slow down the PC or the browser** | Idle work is skipped, the native host is NativeAOT, disk writes are batched, the extension only listens to narrow events (see §8). |
| **Never claim untested things passed** | TEST_RESULTS.md marks anything not run as **MANUAL**. |
| **Everything in English in the repo; UI in 5 languages** | en, de, fr, it, tr for the app and the extension. |

---

## 2. Technology

| Area | Choice |
| --- | --- |
| Language / runtime | C# on .NET 10 (`net10.0-windows`), nullable enabled |
| UI | WPF built entirely in code (no XAML), WinForms only for the tray icon |
| App packaging | Self-contained single-file `PDM.exe` (~175 MB, uncompressed for faster start, ReadyToRun) |
| Native messaging host | Separate project compiled with NativeAOT (`PDM.NativeHost.exe`, starts in milliseconds) |
| Extension | Manifest V3, plain JavaScript, no build step, no libraries |
| IPC app ↔ host | Per-user named pipe, length-prefixed JSON frames |
| Tests | Console test runner (`tests/PDM.Tests`) with its own local HTTP test server |
| CI | GitHub Actions on `windows-latest` (build, tests, release), a run with Edge, and a UI screenshot tour |

---

## 3. Repository map

```
.github/workflows/build.yml     Build + tests on Windows; release job (main only) publishes the GitHub release
.github/workflows/ui-tour.yml   Screenshots of every window in 5 languages × light/dark (test build only)
.github/workflows/browser.yml   The extension in Edge, and the finished PDM.exe together with Edge
build.ps1                       One-command build: icons → native host → extension zip/xpi → tests → app → dist\
tools/make-icons.ps1            Draws the icons (PowerShell + System.Drawing) when missing
nuget.config                    Official feed only, Microsoft packages only

src/PDM.Core/                   Engine and everything without UI (also used by the tests)
  AppPaths.cs                   Data folders (%LOCALAPPDATA%\PDM\…), pipe/mutex names per user SID, version
  Hardening.cs                  Process mitigations at start (DLL search, image-load policy)
  ToolJob.cs                    Windows job objects around helper tools
  Archives.cs                   Zip extraction (.NET) and 7z/rar/tar (Windows tar.exe), MOTW propagation
  BatchPattern.cs               "file[001-120].jpg" / "[a-z]" expansion
  DiskSpace.cs                  Free-space checks, disk-full error code
  GentleMode.cs                 Low CPU, memory and disk priority while PDM works (without Windows' memory cap)
  History.cs                    Finished downloads + per-day totals (history.json), read and written in the background
  ListTransfer.cs               Export/import of the list (.txt links / .json)
  Log.cs                        File logger with secret scrubbing, 7-day retention; writes in the background
  NativeFile.cs                 Preallocated file handles for segmented writes
  PdmJson.cs                    System.Text.Json source-generation context
  RecycleBin.cs                 Delete to Recycle Bin
  SiteGrabber.cs                Breadth-first crawl of pages for file links (http/https HTML only, size caps)
  Store.cs                      Atomic JSON save with .bak (settings.json, downloads.json, history.json); BackgroundSaver
                                writes the download list and the settings in the background
  Engine/
    AddRequest.cs               What a new download asks for (URL, name, folder, cookies, referrer, queue…)
    Cookies.cs                  Cookie data from the extension; per-host container rules
    DownloadManager.cs          The download list, queues, scheduling of jobs, retries, history, events
    HttpDownloader.cs           One URL: probe, up to 16 range connections, dynamic segment splitting, resume
    NetConfig.cs                Proxy (system/none/custom HTTP or SOCKS) and per-site logins (Basic/Digest)
    Connector.cs                A server's addresses (IPv6, IPv4) side by side, the first to answer is used
    SpeedLimiter.cs             Token bucket (global and per download)
  Ipc/
    BridgeProtocol.cs           Parsing/validation of messages from the native host (untrusted input)
    NativeHostRegistration.cs   HKCU registry + host manifests for Chromium browsers and Firefox
    PipeFraming.cs              [uint32 LE length][UTF-8 JSON] framing
    PipeServer.cs               Named pipe server with a current-user-only ACL
  Relay/                        Downloads through the browser (§4.7)
    RelaySession.cs             One connected browser: requests to it, answers from it, flow control
    RelayHub.cs                 The connected browsers and which one a job may use
    RelayRoute.cs               Per job: PDM's own connection or the browser, and how long to wait for it
    RelayHandler.cs             Puts the browser under the download engine (HttpMessageHandler), redirects, cookies
    RelayProxy.cs               Local proxy for yt-dlp and FFmpeg while a video goes through the browser
  Models/
    AppSettings.cs              All settings, queues, versioned migration (Normalize)
    DownloadItem.cs             One download (INotifyPropertyChanged), segments, video options
    FileCategories.cs           Extension → category (Compressed, Documents, Music, Programs, Video, Images, Other)
  Security/
    AttachmentScanner.cs        Mark-of-the-Web + antivirus scan via Windows Attachment Services
    Dpapi.cs                    Per-user encryption of cookies/passwords
    FileNames.cs                Safe file names, Content-Disposition parsing, URL redaction for logs
  Update/UpdateClient.cs        Reads the latest GitHub release, downloads PDM.exe, verifies SHA-256
  Video/
    ToolManager.cs              Installs/updates yt-dlp, FFmpeg, Deno from official GitHub releases (SHA-256)
    YtDlpRunner.cs              Runs yt-dlp (argument list, no shell, config ignored), cookie strategy, retries
    YtDlpRunner.Direct.cs       Multi-connection path: yt-dlp resolves formats, HttpDownloader fetches, FFmpeg merges
    VideoErrors.cs              yt-dlp's messages → reasons PDM can translate, and whether another try can help
    FoundMedia.cs               Which of the streams found by the browser belongs to the video
    MediaConverter.cs           FFmpeg conversion to MP3/MP4 with progress

src/PDM/                        WPF app
  Program.cs                    Entry: hardening, setup/uninstall switches, single instance (mutex), update wait
  App.cs                        PdmApp: startup, bridge message handling, tray, schedule timer, clipboard monitor
  MainWindow.cs                 Toolbar, category/queue sidebar, download list (DataGrid), menus, rubber-band select
  AddDownloadWindow.cs          Single link (live probe) or batch checklist; duplicate prompt; login prompt on 401
  ProgressWindow.cs             Per-download progress window + "Download complete" window
  DetailsWindow.cs              Segment map, connections slider, refresh address, SHA-256
  VideoWindow.cs                Media links from the page, or yt-dlp qualities; tool installation
  SettingsWindow.cs             9 tabs: General, Files, Connection, Site logins, Browser, Security, Video, Updates, About
  SchedulerWindow.cs            Queues and schedules; CountdownWindow before sleep/shutdown
  HistoryWindow.cs              Statistics tiles, 30-day chart, history list
  GrabberWindow.cs              Site grabber UI
  WindowBrowser.cs              Keeps the browser connected while a window looks something up through it
  ConvertWindow.cs              MP3/MP4 conversion UI
  LoginDialog.cs                Site login editor
  SetupWindow.cs                Installer UI; ExtensionGuideWindow (how to load the extension per browser)
  Installer.cs                  Per-user install/uninstall (no admin)
  UpdateService.cs              Update timer, download, swap-on-idle, restart
  Tray.cs                       Notification-area icon on a thread of its own, menu, balloons (many at once become one)
  Standstills.cs                A line in the log for whatever kept the window from reacting for half a second or longer
  Theme.cs                      Light/dark brushes and implicit styles
  Ui.cs                         PdmWindow base class and small UI helpers
  Native.cs                     Win32 calls (dark title bar, foreground, shell icons, power requests)
  Loc.cs                        UI strings: Turkish + English table, language selection ("auto" = Windows language)
  LocDe.cs / LocFr.cs / LocIt.cs  German / French / Italian strings (missing key → English)
  UiTour.cs                     TEST BUILD ONLY (#if UI_TOUR): opens every window, saves PNGs, reports clipped text

src/PDM.NativeHost/Program.cs   Native messaging host (stdin/stdout ↔ named pipe)

extension/opera/                Extension for Opera, Chrome, Edge (fixed ID via manifest "key")
  manifest.json                 MV3, service worker, permissions (see §6.4)
  background.js                 Download capture, context menus, media sniffing, native messaging
  relay.js                      Fetches addresses for PDM (not in the Firefox add-on, §4.7)
  content.js                    Video button (closed shadow root), link collection for "all links"
  popup.* / options.* / grabber.*  Extension pages; i18n.js fills text from _locales
  _locales/{en,de,fr,it,tr}     Extension strings
extension/firefox/manifest.json Firefox manifest (event page, add-on ID); other files shared with extension/opera

tests/PDM.Tests/                Console test runner
  Program.cs                    The tests of engine, manager, video, bridge, security; RelayTests.cs: browser route
  BrowserTests.cs               14 tests of the extension in a real browser (RealBrowser.cs starts and controls it)
  AppTests.cs                   22 tests of the finished PDM.exe with a real browser (build servers only)
  ListTests.cs                  What the list must never do: lose progress, mix up files, start too much, report too early
  TestServer.cs                 Local HTTP server that plays the internet
  FakeBrowser.cs, FakeYtDlp.cs  Stand-ins for the extension and for yt-dlp
  GentleBench.cs                Measures the priorities (§8)
docs/PROJECT_OVERVIEW.md        This file
```

---

## 4. Architecture

```
 Browser (Opera/Chrome/Edge/Firefox)
   └─ PDM extension (background.js, content.js)
        │ chrome.runtime.sendNativeMessage("com.pdm.host", json)
        ▼
 PDM.NativeHost.exe  (started by the browser per message port; NativeAOT)
   - checks the caller: chrome-extension://<32 a-p>/ origin or the Firefox add-on ID
   - wraps the message: {"origin": "...", "msg": {...}}
        │ named pipe  \\.\pipe\PDM.ipc.<user SID>   (current user only, no network logons)
        ▼
 PDM.exe (WPF app, single instance per user)
   PipeServer → BridgeProtocol.Parse (allow-listed origins, types, sizes, http(s) only)
             → App.HandleBridgeAsync → AddDownloadWindow / VideoWindow / DownloadManager
   DownloadManager ──► HttpDownloader (segments) ──► file (preallocated, <name>.<download>.pdmdl until it is complete)
                   └─► YtDlpRunner (video) ──► yt-dlp / FFmpeg / Deno (in job objects)
   RelayHub ◄── the same pipe and host, kept open ──► relay.js in the browser (only while PDM needs it, §4.7)
   Store (settings.json, downloads.json, history.json)   Log (logs\pdm-YYYYMMDD.log)
   UpdateService ──► api.github.com releases ──► PDM.exe + SHA-256
```

### 4.1 Threading model

- `DownloadManager` and every `DownloadItem` are only touched on the owner (UI) thread.
- The engine (`HttpDownloader`, tool runners) works on its own copies and posts results back through the
  `SynchronizationContext`.
- The manager's 1-second tick is skipped when nothing is active. The main window does no list work while hidden.
- The window's thread does not wait for the disk while PDM works: it only copies the list or the settings, `BackgroundSaver`
  turns the copy into JSON and writes it in the background (each file has its own lock), the history is read and written there,
  too, and files are prepared and flushed by the engine's own threads. Only what the user asks for at that moment (deleting a
  file, opening its folder) and the shutdown wait.
- Nor does it wait for another program: the icon near the clock lives on a thread of its own (`Tray`), because every change of
  it is a call into the taskbar, for which Windows waits some seconds when that is busy.
- While PDM works at low priority (§8) the window's thread keeps the priority that threads of ordinary programs have.
- Saves nobody waits for are merged: at most one a second, less often when the disk is slow. Hundreds of links that are
  added, finished or removed together cost a few saves, not hundreds. A finished file of 100 MB or more is saved at once: after a
  crash PDM would load it again.
- When Windows ends the session, PDM writes the running downloads and the list to the disk first. If the disk is too busy to take
  the partial files within 3 seconds, the last saved progress (at most 30 s old) counts, so PDM does not hold Windows up.
- How PDM ends (`App.ExitAsync`): running downloads are stopped and saved, the files of removed ones deleted, then the window
  closes. PDM asks first only when the user ends it; while that question is open, setup, an update (`PDM.exe --exit`) or
  signing out of Windows end it all the same. A process without its window could neither be started again nor updated, so
  whatever hangs, it is over after 12 seconds (setup waits 15, the updater 30), or 60 when the user ended it.

### 4.2 Data on disk (`%LOCALAPPDATA%\PDM`)

| Path | Content |
| --- | --- |
| `data\settings.json` | `AppSettings` (versioned; `Normalize()` migrates old files, e.g. v3 moved the scheduler into queues) |
| `data\downloads.json` | Download list with segment state for resume |
| `data\history.json` | Finished downloads and per-day totals |
| `logs\` | Daily logs, 7 days kept, secrets scrubbed |
| `host\` | Native host exe + manifests (Chromium and Firefox) + `app-path.txt` |
| `extension\`, `firefox\` | Unpacked extension / `.xpi`, re-extracted when the version changes |
| `tools\` | yt-dlp, FFmpeg, Deno (only if installed by the user) |

Saves are atomic (temp file → `File.Replace` with `.bak`). A file that something else has open for a moment (a virus scanner,
a backup) is tried again, for about two seconds when writing and one when reading.

### 4.3 Download engine (`HttpDownloader`)

1. **Probe:** a range request learns the size, range support, ETag/Last-Modified, final URL after redirects and
   the file name (Content-Disposition, RFC 5987 `filename*`). Connecting works as in browsers (`Connector`, "Happy Eyeballs"):
   when one address of a server does not answer within 250 ms the next one is tried beside it, IPv6 and IPv4 in turn. .NET by
   itself tries them one after the other, so a network with a broken IPv6 would make sites look dead that work in the browser.
2. **Download:**
   - The file is preallocated under a name that belongs to this download alone: the final name, the start of the download's
     id, a random part and `.pdmdl` (`DownloadItem.PartFile`). Downloads of the same name do not touch each other's
     unfinished files. The final name is taken in one step at the end and never overwrites a file.
   - Up to N connections (1–16) each fetch a byte range.
   - When a connection is free, the largest remaining range is split in half (dynamic segmentation).
3. **Write path:** reads are gathered into one disk write per ≤1 MB or every 250 ms (ArrayPool buffers). On drives that
   cannot leave gaps in a file (exFAT, FAT32) the connections stay within 16 MB pieces close together. Progress is
   flushed and saved every 30 s. If the disk reports an error, the download stops and only what was confirmed before counts; an
   unfinished file that is shorter than its saved progress is loaded again from zero.
4. **Resume:** segment positions are saved. On restart, a changed ETag, Last-Modified or size means the file is
   restarted from zero, always in a new partial file. The old progress leaves the list in the same step in which the new
   file's data enters it: whatever a crash leaves behind fits together.
5. **Errors:**
   - Transient errors (connection drop, 429/503 with Retry-After) are retried with backoff.
   - With auto-retry on, failed downloads come back when the network returns.
6. **Limits:** speed limiting through a shared token bucket, globally and per download. A connection takes at most 64 KB
   at a time and gives back what it did not use, so a slow server or a download with a lower limit of its own leaves the
   rest to the others.
7. **Bounded requests** (YouTube-style servers that only serve limited ranges) are supported.
   **A web page in place of the file** (an expired link, a login page, a country block) is an error of its own: the page is
   not saved as the file, and what is already downloaded is kept for a refreshed address.
8. **Finish:** rename to the final name (auto-rename on conflict), Attachment Services (Mark-of-the-Web + AV
   scan), optional SHA-256 verification, history record, optional auto-extract (two archives at a time). Windows does not rename
   a file that is open: the engine is only done when a save that is still being written out on a busy disk has ended, and another
   program that has the file open (a virus scanner, a backup) is waited for, up to a minute. A queue is finished
   when nothing in it runs, waits for its turn, for a retry or for the browser. An after-queue action (exit, sleep, shut down)
   also waits until the last archive is unpacked, and its countdown ends when PDM gets something to do.
9. **How many at once:** a single download the user starts begins at once. Several (a page's links, a list, "Download again" for
   a selection) take turns, as many at the same time as the settings and the queue allow.

### 4.4 Video

- **Direct media** found by the extension (webRequest headers, `<video>` sources) is downloaded like any file.
- **yt-dlp path:**
  - `YtDlpRunner` runs yt-dlp with an argument list (no shell), `--ignore-config` and `--` before the URL.
  - The format selection prefers H.264/AAC MP4 and avoids AV1, so files play in Windows' own player.
- **Multi-connection path** (`YtDlpRunner.Direct`): yt-dlp only resolves the formats (`-J`), PDM downloads the
  picture and sound streams with several connections, and FFmpeg merges them without re-encoding. It falls back
  to yt-dlp's own downloader when that is not possible. Progress is saved, so pause/resume works.
- **Cookies:**
  - YouTube is tried *without* browser cookies first, because signed-in clients need a JS runtime; other sites
    are tried with cookies first.
  - On failure the other choice is tried once.
  - Cookies are written to a temporary Netscape file that is deleted afterwards.
- **HLS/DASH** goes to yt-dlp's own downloader with the answer of the first run (`--load-info-json`, so the page is
  read once) and `--concurrent-fragments` (as many as PDM's connections; one with a speed limit).
- **When it fails** (`VideoErrors`): the reason is stored as a code and shown in the user's language. An unreachable
  site, a country block, DRM and a full disk are not tried again in another way; a lost connection is retried later.
  Otherwise, if the browser has loaded a stream that clearly belongs to the video (`FoundMedia.StreamFor`: the clicked
  video's own file, else the page's first playlist, never in feeds), PDM downloads that one, with the page as Referer
  and Origin and the browser's user agent.
- **Names:** a title from a web page never enters yt-dlp's output template; PDM puts it into the finished file's name.
- **Deno** is installed with the tools and passed as `--js-runtimes deno:<path>`. yt-dlp runs it sandboxed
  (`--no-prompt --no-remote`, no `--allow-*`).
- **Tools:**
  - yt-dlp and Deno come from their own projects' GitHub releases; the Windows FFmpeg build comes from
    `yt-dlp/FFmpeg-Builds` (not from the FFmpeg project). Each file is verified against the SHA-256 list in the same
    release, which proves it is that release's file, not who built it.
  - yt-dlp and Deno are kept up to date in the background (every 12 h; while a video downloads or a file is converted it
    looks again after 10 minutes).

### 4.5 Self-update (`UpdateService`, `UpdateClient`)

- **When:** 3 minutes after start, then every 6 hours, or on demand (Settings → Updates → Check now). While something
  downloads, is unpacked or converted the automatic check waits, 10 minutes at a time and at most 6 hours: the update is
  itself a large download.
- **Check:** `GET https://api.github.com/repos/Maetorn/pdm-download-manager/releases/latest` with no token (the
  repository is public).
- **Accepted:** only a newer version, only assets whose API URL belongs to this repository, a size cap of 400 MB,
  and `PDM.exe.sha256` must match the downloaded bytes.
- **Install:**
  - Only when that cuts nothing off (`PdmApp.MayRestart`): nothing downloads, is unpacked or converted, no window of PDM is
    open except the main window in the background, and no countdown to sleep or shutdown runs. Until then the verified file
    waits; it is not downloaded again.
  - Rename `PDM.exe` → `PDM.exe.old`, new file → `PDM.exe`, start it with `--wait-pid <old pid> --updated`, exit.
  - The new instance deletes `.old`. It comes back as it was (tray, minimized or open) and not in front of other windows.
- **Migration:** an old saved GitHub token (from when the repository was private) is dropped by
  `AppSettings.Normalize()`.

### 4.6 Browser integration

- **Capture in Chromium browsers:** `downloads.onDeterminingFilename`.
- **Capture in Firefox:** `downloads.onCreated`, then pause → ask PDM → cancel and erase if PDM accepted, otherwise
  resume.
- **Rule:** a browser download is cancelled only *after* PDM confirmed it took it over, and PDM confirms only when the
  download is in its list on the disk. If PDM is unreachable, or cannot write the list, the browser keeps the download (PDM
  then drops it again and says why).
- **Cancelled twice:** after two cancels of the same link in PDM's window the browser downloads it itself for 24 hours. What
  the user sends to PDM from the browser's menu always opens the window.
- **Filters:** file extensions, minimum size and excluded sites are configurable in the extension options.
  "Let the browser handle the next download" skips one capture.
- **Context menu:** download link, media, selected links, all links (filtered list page), this page's video.
- **Video button:** a small tab over videos (≥200×120), rendered in a closed shadow root. Only real (`isTrusted`)
  clicks count.
- **Extension updates:** when PDM updates, it re-extracts the extension. The extension sees PDM's version in
  replies and reloads itself (Firefox: the user approves the update of the signed `.xpi`). It then gives its new content
  script to the pages that are open, whose video button would otherwise do nothing until they are loaded again.
- **Native host registration:**
  - HKCU only: Chrome/Chromium keys (Opera reads these), the Edge key and the Mozilla key.
  - Each manifest allows only PDM's fixed extension ID (`dloanbeiidcfnnmdmgpcdhbkenjjangb`) or the Firefox
    add-on ID (`pdm-download-manager@maetorn`).
  - A new version of the host replaces the old one even while a browser is running it: the old file is renamed and deleted
    at a later start.

### 4.7 Downloads through the browser

A VPN that is part of a browser (Opera's free one) covers only that browser. When PDM's own connection cannot get a file,
the browser that has it open often can. PDM has no VPN of its own; it lets the browser do the fetching.

- **Setting** (Connection tab): *Automatic* (default), *Always* or *Never*; "Download through the browser" sends a single
  download, video or site grab that way.
- **Automatic** (`RouteHandler`): the first request of a job goes over PDM's own connection. When that fails (no
  connection, 403, 404, 410, 451, or a web page in place of a file) the browser may try the same address; only if it does
  better the job stays with it. A job that needed the browser once starts with it the next time, if it is connected.
- **Which browser:** the extension makes a random id once per browser profile (`opera-<uuid>`) and sends it with every job,
  except from private windows. A job uses the browser it came from, because links are often valid only for the address that
  asked for them. A job added by hand uses the browser that connected last.
- **Hand-over:** PDM answers "ok" when the download is in its list on the disk, not running. The extension cancels the
  browser's own download, checks that it has stopped and sends `handedOver` (`HandOvers.cs`); then PDM begins. "No": PDM
  drops it. No word within 15 s: it stays in the list, paused.
- **Connection:** PDM cannot call the browser. Its answer to a hand-over (or to the popup's ping) says that it needs the
  browser; then `relay.js` opens a native messaging port, the host passes bytes on in both directions, and `RelayHub`
  serves the connection. After 20 s without use PDM says goodbye, the port closes and the extension can sleep. When PDM
  disappears without a goodbye (update, restart) the extension asks again after 30 s, then less and less often.
- **Requests** are the ones PDM would send itself: `fetch` with `credentials: "omit"`, `cache: "no-store"` and
  `redirect: "manual"`, and a `declarativeNetRequest` session rule for that one address that sets PDM's headers (cookies,
  referrer, user agent, encoding) and removes the browser's own. Two exceptions: the browser adds `Cache-Control` and
  `Pragma: no-cache`, and it writes `'` in a query as `%27`. The extension fetches with low priority, and PDM uses at most
  4 connections per download this way, so the user's own pages come first.
- **Flow control:** at most 1 MB per answer is on its way; the extension stops reading until PDM confirms. A speed limit or a
  slow disk reaches the server instead of filling memory.
- **Videos:** yt-dlp and FFmpeg only know proxies, so `RelayProxy` is one for the time of the job (§6.1).
- **When the browser is not there:** a job that needs it says "Waiting for the browser…" for 75 s, then stops with an error of
  its own and goes on by itself when the browser connects.
- **Private windows** give no id, and the extension never fetches in one. PDM treats their links like links added by hand:
  another connected browser window may fetch them, without its cookies and without leaving anything in its history or cache.
- **Not covered:** Firefox. Its add-on does not contain `relay.js`; it would need a version of its own.

### 4.8 Setup and uninstall (`Installer`, `SetupWindow`)

- **Setup** is `PDM.exe` under the name `PDM-Setup.exe`. It asks a running PDM to exit, copies itself to
  `%LOCALAPPDATA%\Programs\PDM` and writes the shortcuts, the entry in "Installed apps", the start with Windows (if chosen),
  the native host and the extension folders. On an existing installation its boxes start with what is set now.
- **Uninstall** (`PDM.exe --uninstall`) asks first, then whether settings, list and video tools go, too. It removes the
  registry entries, shortcuts, native host and extension folders at once; what is in use, usually `PDM.exe` itself, is
  deleted a few seconds after the last message is closed. Downloaded files stay.

### 4.9 Localization

- **App:**
  - `Loc.T(key)` covers 402 keys.
  - The Turkish + English table is in `Loc.cs`; German, French and Italian are in `LocDe/Fr/It.cs`.
  - A missing key falls back to English.
  - Settings → General → Language offers Automatic (the Windows display language, English if unsupported) or a
    fixed language. It takes effect after restart.
  - `CultureInfo.CurrentUICulture` is set too, so yt-dlp subtitles default to the app language plus English.
- **Extension:** `_locales/{en,de,fr,it,tr}/messages.json`; English is the default locale.
- **Test:** the "Languages" test checks that every key exists in every language and that the `{0}` / `$A$`
  placeholders match.

---

## 5. Features (user view)

- **Downloads:**
  - 1–16 connections, pause and resume (also after a restart or power cut), "Refresh address" for expired links.
  - Speed limits, global and per download.
  - Auto retry, and the computer is kept awake while downloading.
  - Disk-space check, duplicate detection, batch patterns, "Check links" in batch lists.
- **Organisation:**
  - Categories and subfolders by type (`Downloads\Compressed`, `Documents`, `Music`, `Programs`, `Video`).
  - Search, drag & drop.
  - Multiple named queues with start/stop times, days, parallelism and an after-queue action (exit, sleep,
    shutdown, with a 60 s countdown).
- **Video:** direct media; yt-dlp with quality, container, audio-only, subtitles and playlists; conversion to
  MP3/MP4.
- **Other:**
  - Archive auto-extraction (zip, 7z, rar, tar), off by default.
  - History and statistics, export/import of the list, site grabber.
- **Network:** system, direct or custom proxy (HTTP/SOCKS5, optional login); per-site logins (Basic over https
  only, or Digest); downloads through the browser, with its VPN or proxy.
- **App:** tray mode, notifications, light/dark theme, five languages, per-user setup/uninstall, automatic
  updates.

---

## 6. Security design

### 6.1 Trust boundaries

| Source | Treated as | Main defences |
| --- | --- | --- |
| Web pages | Hostile | Extension content script in a closed shadow root, `isTrusted` clicks, no page data trusted beyond URLs |
| Extension → host | Untrusted input | Host accepts only PDM's extension ID / Firefox add-on ID; JSON depth limit; 8 MB frame cap |
| Browser that fetches for PDM (`RelaySession`) | Untrusted input: it carries what servers sent | Frame size, nesting and types checked, a malformed frame ends the connection; at most 4 MB of an answer wait in memory, at most 200 headers are read; redirects never from https to http; a site login only goes to its own host |
| Local proxy for yt-dlp (`RelayProxy`) | Untrusted clients | Exists only while a video goes through the browser; listens on 127.0.0.1 only; 128-bit random password per job, handed to yt-dlp in its environment, compared in constant time; size limits; no header with a line break is passed on. For https it answers with a certificate of its own, made anew in every run of PDM and put into no certificate store (Windows keeps its key in the user's profile until PDM exits); the site's real certificate is checked by the browser |
| Pipe clients | Untrusted input | Pipe ACL: current user only, network logons denied; `FirstPipeInstance`; client checks server ownership (`CurrentUserOnly`); `BridgeProtocol` re-validates origin, types, counts (≤500 items), string lengths (≤16 KB), only http(s) URLs |
| Servers | Hostile | Certificate validation always on; file names sanitized; size/redirect limits; cookies sent only to their own host across redirects |
| Downloaded files | Hostile | Never run automatically; Mark-of-the-Web + AV scan; warning before opening executables (long list incl. .chm, .msc, .library-ms, .appinstaller …) |
| Archives | Hostile | Extracted only into a new folder next to the archive; `..`/absolute/link escapes refused; size checked; MOTW copied to the extracted files |
| Media files / tool output | Hostile | FFmpeg, tar run in job objects that forbid child processes and UI access; yt-dlp has no shell, ignores config files |
| Tools from GitHub | Verified | Official release assets only, SHA-256 checked against the release's checksum file |
| App updates | Verified | Public GitHub release of this repo only, SHA-256, newer version only |

### 6.2 Process hardening (`Hardening.cs`, `ToolJob.cs`, `Program.cs`)

- `[DefaultDllImportSearchPaths(System32)]` in all three assemblies.
- `SetDllDirectory("")` and the image-load mitigation policy: no remote images, no low-integrity images,
  System32 first. A planted DLL next to `PDM-Setup.exe` in Downloads is never loaded.
- Job objects for helper tools:
  - kill on job close and on unhandled exceptions;
  - an active-process limit of 1 for FFmpeg and tar;
  - UI restrictions (no clipboard, desktop, system parameters, display settings, global atoms, exit-windows).
  - **Limits:** this is not a file-system or network sandbox. The process is put in the job right after it starts,
    and if that fails PDM logs it and continues. No isolation guarantee is claimed.
- The native host grants `AllowSetForegroundWindow` only to the PID at the other end of the pipe
  (`GetNamedPipeServerProcessId`).

### 6.3 Secrets

- **Browser cookies:** DPAPI-encrypted (current user) while a download needs them, deleted when it finishes.
- **Site and proxy passwords:** DPAPI-encrypted in settings.
  - A site password is sent only to that host, and Basic only over https or loopback.
  - The proxy password is passed to yt-dlp via environment variables, not the command line.
- **Logs:** no cookies, headers, query strings or passwords. `FileNames.RedactUrlsIn` removes URLs from tool
  error texts, and `Log` scrubs obvious secrets again.
- **The app contains no keys:** updates use the public API anonymously, and CI uses the short-lived
  `GITHUB_TOKEN`.

### 6.4 Extension permissions

`downloads, nativeMessaging, contextMenus, cookies, storage, webRequest, tabs` plus `host_permissions: <all_urls>`; in
Opera, Chrome and Edge also `declarativeNetRequestWithHostAccess`, `alarms` and `scripting`. Each is needed:

| Permission | Why |
| --- | --- |
| `downloads` | Capture downloads |
| `cookies` | Logged-in downloads (only when the "send cookies" option is on) |
| `webRequest` | Media sniffing, narrowed to media/object types and media URL patterns, headers only |
| `tabs` | Per-tab media lists and the page URL for videos |
| `<all_urls>` | The content script runs on all pages for the video button; downloads through the browser can be on any site |
| `declarativeNetRequestWithHostAccess` | Sets PDM's headers on the requests the extension makes for PDM, and only on those (by address, own extension, no tab) |
| `alarms` | Finds PDM again after it was updated in the middle of a download through the browser |
| `scripting` | After an update of the extension: gives pages that are open its new content script (`content.js`, nothing else) |

There is no remote code and no `eval`. The extension makes network requests only when PDM asks for an address (§4.7), and
PDM can only ask over a connection the extension opened itself, to the host it is allowed to talk to.

### 6.5 CI / supply chain

- **Build job:** `contents: read`, and checkout without persisted credentials. It runs the build and tests, so it
  must not be able to write.
- **Release job** (main only): `contents: write`. It downloads the tested artifact, re-checks `PDM.exe` against
  `PDM.exe.sha256`, publishes the release and keeps the 5 newest.
- **Workflows** run on `push` only (fork PRs get no secrets or write token). Only GitHub's and Microsoft's own
  actions are used, plus a pinned `web-ext@10.7.0` for optional Firefox signing.
- **UI tour workflow:** `contents: write` only to force-push screenshots to the `ui-tour-results` branch.
- **Browser workflow:** `contents: read`; uses the Edge that is part of the Windows runner, nothing is downloaded for it.
- **Repository settings:**
  - Secret scanning and push protection, private vulnerability reporting, Dependabot alerts, CodeQL (C#,
    JS, Actions).
  - A ruleset on `main` blocks force pushes and deletion. It does **not** require pull-request review or passing
    checks, so the account owner can still ship an update directly (see §9).
  - Outside contributors need approval to run workflows; the default workflow token is read-only.

---

## 7. Build, test, release

- **Local build:** `powershell -ExecutionPolicy Bypass -File build.ps1`. The output goes to `dist\` (see
  BUILD.md).
- **Tests:** `tests/PDM.Tests`, a console runner, 120 tests (`--part=1/4` runs every fourth one, `--only=text`
  those with the text in their name). They cover:
  - file names, bridge validation, Firefox manifests, languages;
  - yt-dlp arguments and format choice, cookies, updater parsing;
  - batch patterns, retries, disk space, security helpers, settings migration;
  - queues, archives, history, export/import, proxy and site logins, the grabber, conversion;
  - an end-to-end engine against the local test server (parallel, no-range, bounded, drops, pause/resume,
    changed file, 429, 404/403, chunked, redirects, cookies, speed limit, a busy disk and a file in use at the end);
  - the manager end to end, job objects, IPC, and the native host exe;
  - the list: downloads of the same name, a crash at a bad moment, 500 links with 10,000 entries, saving when the file is in use,
    the window's thread and a busy disk, Windows shutting down;
  - downloads through the browser with a stand-in for the extension: when it takes over, waiting, coming back, flow control,
    cookies and redirects, yt-dlp's proxy.
  - On Linux 3 Windows-only tests fail and 9 are skipped; everything else runs.
- **Tests with a real browser** (`--browser=<path of the browser>`): 14 tests of the extension in it, with PDM's engine at the
  other end. They run with Edge on every change of a work branch (`browser.yml`) and on Linux with any Chromium. With `--app=<PDM-Setup.exe>`
  20 more operate the finished program from outside, through Windows' interface for screen readers: setup, hand-over, window,
  download through the browser, cancelling twice, a list that cannot be written, 500 links at once, 8 GB at full speed, a
  taskbar that does not answer, the icon near the clock with its menu, starting and closing PDM, setup or Windows ending it while
  it asks a question, setup again, uninstall with and without the settings. With `--published=<PDM-Setup.exe>` 2 more take the newest release to this version,
  during a download, and this version to that release. These only start where PDM has never been used.
- **UI tour:** `ui-tour.yml` builds with `-p:UiTour=true` and runs `PDM.exe --ui-tour <dir> <lang> <theme>` for
  5 languages × light/dark. It produces 330 screenshots and a report of text that is cut, clipped by a parent or
  below 3:1 contrast. The last run reported none.
- **Release:** every push to `main` builds, tests and publishes `v1.2.<run>`. Installed apps update themselves.
- **Failures on work branches** mark the job as failed but not the whole run, because GitHub sends the owner an e-mail for
  every failed run. On `main` they count.

---

## 8. Performance decisions

- The native host is NativeAOT: no JIT, a few ms per browser message.
- The manager tick runs only while something is active. The main window skips list work while hidden or
  minimized, and the browser-bridge status is cached.
- Hundreds of links at once with thousands of entries in the list: one pass through the list for all of them, one save, one
  notification for everything that ends within ten seconds (measured with 500 links and 10,000 entries, see TEST_RESULTS.md).
- The log is written in the background: a virus scanner or a busy disk holds up no window. Each finished download is logged with
  the time until the server answered, the time for loading, and the time for renaming and the virus scan.
- The log also says how long the window needed to react at most ("Load:" line, every 30 s while something downloads) and names
  whatever kept it busy for half a second or longer ("The window stood still …"), a taskbar that took long to answer, and a disk
  that was busy when a file was prepared.
- When idle in the tray the app runs a GC and trims its working set. GC is workstation and concurrent: the non-concurrent one of
  earlier versions saved a thread, but let up to 200 MB of garbage pile up and stopped the window while it cleaned up.
- The list is written piece by piece, never as one text in memory (10,500 entries are 6 MB).
- Disk writes are batched (≤1 MB / 250 ms). Buffers come from `ArrayPool`.
- While it downloads, unpacks or converts, PDM lowers its CPU, memory and disk priority (`GentleMode`), except for the window's
  thread. Windows' own background mode is not used: it caps the process at about 31 MB of RAM and makes it page all the time
  (measured, see TEST_RESULTS.md).
- Segment bars redraw only when something visible changed; minimized progress windows only update their title.
- `PDM.exe` is uncompressed single-file with ReadyToRun, so it maps straight from disk and starts faster.
- Downloads through the browser cost nothing while they are not needed: no connection, no listeners in the extension, no
  polling. While one runs, every byte passes the browser, the host and a pipe as base64 in JSON, which costs CPU time (measured
  in TEST_RESULTS.md); PDM's own connection is always the first choice in the automatic mode.
- The extension uses narrow `webRequest` filters. The content script has no timers while idle, handles mouse
  moves once per frame, and only looks at videos when the page has any.

---

## 9. Known limitations and open items

- **Not code-signed:** SmartScreen warns on first run ("More info → Run anyway").
- **Firefox add-on is unsigned** unless `AMO_JWT_ISSUER`/`AMO_JWT_SECRET` are set in CI. Release Firefox then only
  loads it temporarily.
- **Chromium extension is loaded unpacked** (developer mode). It is not published in a store.
- **Trust model of updates:** anyone who controls the GitHub account or the `main` branch can ship an update to
  every user. Mitigated by 2FA, branch rules and the separate release job. There is no offline signing key.
- **DRM-protected video is not supported** (by design).
- **No VPN in PDM itself:** it would need servers somebody runs, or the unofficial use of another product's. PDM uses this PC's
  connection, a proxy, or the browser (§4.7). In the automatic mode a site therefore sees this PC's own address first, even
  while the browser's VPN is on; "Always" avoids that. Whether requests of an extension really take Opera's free VPN
  has not been tested (MANUAL in TEST_RESULTS.md).
- **Browser capture limits:**
  - A download that follows a POST (a form) stays in the browser. PDM can only repeat a GET. This is decided from
    POST requests the extension saw in the last 5 minutes. A POST that is answered by a redirect to a different
    file address is not recognised.
  - Firefox container tabs send their own container's cookies, but cookies of first-party-isolated (partitioned)
    storage are not collected.
  - At most 500 links go in one send from the link list; the page shows how many were handed over and keeps the rest
    ticked.
- **A queue waits for the browser:** while one of its downloads needs a browser that is closed, the queue is not finished and
  the PC does not go to sleep or shut down after it.
- **MANUAL items** in TEST_RESULTS.md: Opera and Firefox themselves (automatic tests use Edge and Chromium), real video
  sites, sleep/shutdown actions, high-DPI, language switching through Settings, the extension in German/French/Italian
  browsers.

---

## 10. Suggested review focus

Areas where a careful second look is most valuable:

1. **`src/PDM.Core/Ipc/BridgeProtocol.cs`, `PipeServer.cs`, `src/PDM.NativeHost/Program.cs`:** can any local
   process or web page make PDM download to an arbitrary path, run something, or read data?
2. **`src/PDM.Core/Security/FileNames.cs`, `Archives.cs`:** path traversal, reserved names, Unicode tricks,
   archive escapes.
3. **`src/PDM.Core/Engine/HttpDownloader.cs`:** segment arithmetic, resume correctness, races between
   connections, ETag/size change handling, cookie scoping across redirects.
4. **`src/PDM.Core/Engine/DownloadManager.cs`:** queue scheduling, retry timing, state persistence, thread
   affinity.
5. **`src/PDM.Core/Video/*`:** yt-dlp argument construction, temporary cookie files, tool installation and
   checksum parsing.
6. **`src/PDM.Core/Update/UpdateClient.cs`, `src/PDM/UpdateService.cs`:** release parsing, size cap, hash check,
   exe swap and rollback.
7. **`extension/opera/background.js`, `relay.js`:** the "cancel only after PDM confirmed" rule, the Firefox capture path,
   message validation from content scripts and pages; which requests the header rules can touch.
8. **`src/PDM.Core/Relay/*`:** what a hostile server can do through the browser's answers, who can use the local proxy,
   when PDM's own connection is used although the user wants only the browser's.
9. **`.github/workflows/*.yml`:** token permissions, what runs with write access.
10. **UI (`src/PDM/*Window.cs`, `Theme.cs`):** dark theme and the five languages (the UI tour covers the layout;
   behaviour is mostly MANUAL).

Constraints for any proposed change: no third-party packages, keep the hot paths cheap, keep every user-facing
string in all five languages (the Languages test enforces this), and update TEST_RESULTS.md honestly.
