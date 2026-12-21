# Design

This document records how the WebView2 desktop app is put together, what was carried over from the v1 app, and what is still outstanding.

## Goal and shape

Original StreamerHub runs an ASP.NET backend on the desktop, opens the dashboard in the default browser, and lives in the system tray. This project keeps the backend and dashboard but replaces the tray/browser shell with one native window:

```
StreamerHub.exe
├─ Program.cs             process entry, args, single instance, app lifetime
├─ MainForm (WebView2)    UI shell, loads http://127.0.0.1:<port>
└─ BackendHost            Kestrel + services + WebSocket hub
```

There is one process. `Application.Run` owns the UI thread; Kestrel and chat/music workers use background threads. Events that must touch the UI (`QuitRequested`, `RestartRequested`) are marshalled with `MainForm.BeginInvoke`; calling `Application.Exit()` from a worker thread is not reliable.

## Port mapping from `StreamerHub-main`

| Original | Here | Note |
|---|---|---|
| `StreamerHub/Server/Program.cs` | `Program.cs` + `Server/BackendHost.cs` | Static host moved into an instance; browser/tray launching removed. |
| `StreamerHub/Server/TrayApp.cs` | `Desktop/MainForm.cs` | Native WebView2 window instead of tray + default browser. |
| `StreamerHub/Server/UpdateService.cs` | `Server/UpdateService.cs` | Copied; wired to the backend and window exit. |
| `StreamerHub/Server/WebSocketHub.cs` | same | Port-specific WS framing fix kept; updater/restart messages added. |
| `web/` | `web/` | Synced to the newer source: amber theme and update chip. |
| `StreamerHub.csproj` | `WebView2DarkWindow.csproj` | net9, WebView2, self-contained single-file publish, external content folders. |

The port carries over the chat and music classes with only the amber color changes, and keeps the WebSocket reassembly loop (`MemoryStream`, `EndOfMessage`, 256 KB cap) from the newer source. The loop is intentional; do not replace it with the original single-read version.

## Startup and lifetime

1. `Main` handles `--apply-update` first and returns; that invocation is the updater helper, not the app.
2. `Log.Init`, then a named mutex `Global\StreamerHub.Desktop` enforces one instance. `--restart` lets a new copy wait for and take over the old instance. Takeover only kills processes in `AppPaths.BaseDir`; another install is left alone.
3. `BackendHost.StartAsync` loads `Config.json`, resolves the port (`Config.Port`, `--port=`, then a free-port fallback), starts mpv players, chat services, updater, and Kestrel.
4. `MainForm` is created after the host start so the URL is known, then `Application.Run(form)` begins the message loop.
5. Quit (window close or updater) marshals `Application.Exit()` to the UI thread; `Main` continues to `StopAsync`/`DisposeAsync`, which saves config and last-played position, closes sockets, and stops services.
6. Restart launches the same exe with `--restart`, then requests UI exit after a short delay. The new copy waits for the mutex to be released.

## HTTP and WebSocket contract

Kestrel binds loopback only. The dashboard is served with a per-run key: `MainForm` navigates to `/?k=<key>` and the backend sets an HttpOnly cookie for later asset requests. A plain request to `/` from a browser gets a 404. OBS still loads `/overlay.html`, and the local API and `/feed` stay reachable without the key. Routes:

- `GET /api/health`: liveness probe.
- `GET /api/stream/{id}`: audio stream for mpv.
- `GET /api/thumb/{id}`, `GET /api/translate`: dashboard helpers.
- `GET /` and static files: built `wwwroot`.
- `/ws`: JSON messages.

The first `/ws` message is `init` with `app`, `music`, `chat`, `activity`, `stats`, `conn`, `setup`, `account`, `theme`, `themeColor`, `cbmode`, and `update`. Later messages are events (`music`, `chat`, `notice`, `theme`, `update`, ...). The dashboard sends typed messages such as `search`, `play`, `config`, `restart`, and `update`.

The hub accepts `update/restart` only from loopback peers because they can replace or terminate the app. There is no LAN or phone client; `/ws` is otherwise open so the OBS overlay can receive state.

## Updater flow

1. `UpdateService.Start()` checks the configured feed after a short delay and periodically afterwards. The service broadcasts status changes as `type:"update"`.
2. The dashboard's Settings → Updates tab calls `send({type:"update",action:"check"|"apply"})`.
3. For `apply`, the hub first checks `Updater.Ready`. If no staged release exists, it broadcasts `status:"error"` and a notice; it does not show the installing overlay.
4. On a real apply, the hub broadcasts "installing update...", the client sets `sh.updating` and shows the overlay, and `ApplyNow()` pauses playback and starts the staged exe with `--apply-update <appDir> <version>`.
5. `QuitRequested` closes the window through the UI thread. The helper waits for old instances in this install directory to exit, swaps `StreamerHub.exe` first, copies the rest of the tree (skipping `Config.json`, logs, cookies, `~updates`), drops stale hashed assets, and relaunches.
6. `ApplyNow` revalidates the staged exe before clearing the ready state and restores readiness if starting the helper fails. Any failure broadcasts `status:"error"`; `web/src/hub.ts` clears `sh.updating` and `applying` so the overlay cannot stick.

The updater reads the manifest at `https://raw.githubusercontent.com/Vider7/StreamerHub/main/version.json`. `release.ps1` writes `release\StreamerHub-win-x64.zip` + `release\version.json` and copies both into `dist\feed` for local testing. Asset URLs default to the GitHub release tag for the version being built: `https://github.com/Vider7/StreamerHub/releases/download/v<version>`. Upload both files to that tag, then commit `version.txt` and `version.json` to `main`. For local-only testing, pass `-BaseUrl http://127.0.0.1:51324/feed` and set `Updater.Feed` to `http://127.0.0.1:51324/feed/version.json`.

## Theme

Amber (`#ff9f1c`) is the default named theme. It appears in:

- CSS tokens and the RGB cycle in `web/src/index.css`
- Dashboard theme list, picker presets, and CVD defaults in `web/src/App.tsx`
- Overlay theme table and default accent in `web/public/overlay.html`
- Icon and manifest colors
- Chat palette and activity colors in `Chat/`
- Server defaults and theme validation in `Server/Config.cs` / `Server/WebSocketHub.cs`

The server persists the shared theme and the overlay follows it over `/ws`. Unknown saved themes fall back to amber; `custom` survives when a valid hex color is present.

## Visual direction

Working name: **studio deck**. The dashboard is a live control surface built for use during a stream. It should read like hardware: graphite bays, amber signal lamps, condensed instrumentation type, physical key controls.

Dials: **ENERGY 2 / RHYTHM 2 / MOTION 1**. It should feel confident but quiet. Bay density follows content, and motion only reports state.

### Identity

- Amber (`#ff9f1c`) is the house signal color. It marks action, focus, and live state, never a background wash.
- One accent at a time. Rose, mint, violet, blue, custom, and rgb themes swap it through tokens. New surfaces must use `var(--accent)` plus `color-mix`, never a hardcoded amber.
- Platform logos carry their own brand color; avoid recoloring or tinting them with the accent.
- Dark is deliberate: the window sits beside a stream, inside OBS captures, and often on a second monitor at night.

### Type

- Display: Bahnschrift (Windows condensed industrial), fallbacks Segoe UI Variable Display, Segoe UI. Used for the wordmark, panel titles, and stat values. The music deck reads in the body face. Native font, so the shell stays offline-safe.
- Body: Segoe UI Variable Text, Segoe UI.
- Numerals: Cascadia Mono / Consolas with tabular figures.
- Micro labels stay uppercase at 0.8 to 1.2px tracking; sentences stay sentence case.

### Materials

- Bays: `#101014` over `#08080a`, 1px `#2a2630` hairline, 12px radius, an inset top light at 4 percent white, and a soft shadow only to lift the bay off the shell. No glow on panels.
- Header strips sit one step up (`#15131a`) with a hairline; the content area stays flat.
- LEDs are the only emissive elements, and only for a healthy connection.
- The seek rail carries 8 percent tick marks so its scale is readable; the fill is the only large amber mass in the music bay.

### Layout

- Topbar 56px: wordmark left, connection ports right, hairline below.
- Each panel header is 40px: title left, count and controls right.
- Stats are readout cells in a two-column grid: label above, large tabular value.
- Music is a deck: cover art, title, artist, state lamp, ticked rail, transport keys, volume fader.
- Chat is a log: fixed time gutter, platform tag, user, message.
- At 980px and below, one bay at a time behind the burger. At 640px and below, touch targets are at least 44px, and transport and strips wrap instead of shrinking.

### Motion

120 to 180ms color and transform feedback on hover, press, and state change. No entrance animations. Non-essential motion stops under `prefers-reduced-motion: reduce`.

### Constraints

- No webfonts and no new image assets.
- Every existing control and data binding stays. Restyling is additive; behavior does not change.
- WCAG AA: 4.5:1 for normal text, 3:1 for large text and UI boundaries.

## Build and publish

Development builds copy `wwwroot`, `Assets`, and `version.txt` into the output. `Config.json` is publish-only so debug runs keep their own settings.

Release publish is self-contained and single-file for `win-x64`. All content that the running exe reads from disk (`wwwroot`, `Assets`, `Config.json`, `version.txt`, bundled `tools`) is marked `ExcludeFromSingleFile` and stays as folders/files next to `StreamerHub.exe`. This keeps the output tidy without rewriting static-file serving or the updater's swap logic.

```
npm run build                       # web/ -> wwwroot/
dotnet publish WebView2DarkWindow.csproj -c Release -o dist
```

## Remaining work

1. **Music helper updates.** `mpv` is bundled from `tools/` at release time. There is no automatic updater for it; replace the binaries before running `release.ps1` when a new build is needed. `release.ps1 -NoTools` produces a lean app-only zip. Song resolve/search uses YoutubeExplode (no yt-dlp).
2. **WebView2 Runtime bootstrap.** Published output does not install the Evergreen runtime. Add a bootstrapper or a fixed-runtime distribution if deploying to clean machines.
3. **Global media keys.** Wired in `BackendHost` (play/pause, next, previous); `MediaKeys` skips any key another app already grabbed.
4. **WebSocket close handshake.** The server currently drops the peer without echoing the close frame; harmless for data but noisy in clients.
5. **Pre-existing compiler note.** `Server/BackendHost.cs:313` reports CS1998 (`async` without `await`). Cosmetic, but can be cleaned up.
