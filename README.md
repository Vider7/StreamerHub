# StreamerHub v2

**OBS song request queue, Twitch + TikTok chat, and genre-wandering music radio for Windows streamers.** Viewers request songs from Twitch or TikTok chat; tracks play through a local `mpv` player, appear in a transparent OBS browser overlay, and roll into YouTube radio mixes when the queue empties. Everything runs locally on your PC — no browser tabs, no cloud service, no accounts to link beyond your own chat.

StreamerHub is a Windows desktop companion for streamers: Twitch + TikTok chat in one window, live stats, and viewer song requests that play through a background player you capture in OBS.

v2 replaces the old tray and browser shell with a native WebView2 window. The backend, chat services, music engine, and React dashboard still run locally on your PC. Only the shell changed.

## Screenshots

Music panel — now playing, search, queue, and request counts:

![StreamerHub music panel](docs/dashboard.gif)

Transparent queue overlay for OBS (requester handles are examples):

![StreamerHub OBS overlay](docs/overlay.png)

## Download

1. Open [Releases](https://github.com/Vider7/StreamerHub/releases/latest).
2. Download `StreamerHub-win-x64.zip` and extract it to a folder you can write to.
3. Run `StreamerHub.exe`.

Windows 10/11 and the [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) are required. Windows 11 includes the runtime. On Windows 10, install it if the app does not start.

Music requests need `mpv`. The release zip includes it in `tools/`, so a fresh install can play requests right away. To use a different build, put it in `tools/` or set `Music.MpvPath` in `Config.json`. Song search/resolve uses YoutubeExplode (in-app), not yt-dlp.

## Upgrading from v1.21.1

Existing installs update through the built-in updater (`Settings → Updates`) or by downloading the v2 zip and extracting it over the old install folder after quitting the app.

- The updater preserves `Config.json`, so channel, Twitch/TikTok credentials, music settings, theme, queue, likes, and last position carry over.
- `tools/` is included in the release zip. The updater copies the bundled `tools/` over the old folder; paths set in `Config.json` still win.
- v2 removes the tray icon and browser tab. StreamerHub opens its own desktop window.
- If the update check does not show v2 immediately, use `Check now` in `Settings → Updates`.

## What is here

- `Program.cs`: entry point, single-instance mutex, `--port`, `--restart`, `--apply-update`.
- `Desktop/MainForm.cs`: WebView2 window with a dark title bar; loads the local backend URL.
- `Server/BackendHost.cs`: starts the local ASP.NET host and wires chat, music, updater, and events to the window.
- `Server/WebSocketHub.cs`: `/ws` JSON protocol used by the dashboard and overlay.
- `Chat/`, `Music/`: Twitch/TikTok chat, avatars, stats, and the mpv-based request queue.
- `web/`: React/TypeScript dashboard source. `npm run build` writes to `wwwroot/`.
- `wwwroot/`: built dashboard and public files served by the backend (generated; not committed).
- `Assets/`: app icon plus synced copies of the public static files. `MainForm` reads `Assets/app.ico`.
- `references/`: design source files used while building the dashboard.
- `docs/`: screenshots used in this README.
- `THIRD-PARTY-NOTICES.md`, `licenses/`: notices for bundled third-party builds (e.g. mpv).
- `tools/`: local `mpv` binaries; not committed, copied into release builds.
- `Config.json`: settings template; publish-only so a developer's debug config is not overwritten.
- `version.txt` / `version.json`: current version and the update manifest served from `main`.

## Requirements

- Windows 10/11.
- WebView2 Runtime (Evergreen). The app bundles .NET and its NuGet dependencies, but the browser runtime is a separate Windows component.
- `mpv` ships in `tools/` with the release; it is optional only when building with `release.ps1 -NoTools`.
- To build from source, put `mpv` in `tools\` (copy it from a release zip). The app runs without it, but requests stay off.
- To build from source: .NET 9 SDK and Node.js 20+.

## Run from source

```powershell
cd web
npm install
npm run build          # tsc --noEmit && vite build -> ../wwwroot
cd ..
dotnet build WebView2DarkWindow.csproj
.\bin\Debug\net9.0-windows\StreamerHub.exe
```

The window opens the dashboard at `http://127.0.0.1:<port>/?k=<per-run key>`; the default port is `51324`. Override it with `--port=51400`. If the port is busy, the app picks a free one and saves it to `Config.json`. The key is generated at startup and is not a setting.

## Build and publish

```powershell
dotnet publish WebView2DarkWindow.csproj -c Release -o dist
```

`dist` contains:

- `StreamerHub.exe`: self-contained, single-file, `win-x64`.
- `wwwroot/`: dashboard, overlay, icons. Must stay next to the exe.
- `Assets/`, `Config.json`, `version.txt`.
- `tools/`: bundled `mpv` (required for music).

`build.bat` does the web build and publish in one step.

## Releases and the updater

`release.ps1` builds the distributable, hashes it, and writes the manifest:

```powershell
.\release.ps1 -Version 2.0.1
```

It publishes to `release\stage`, writes `release\StreamerHub-win-x64.zip` + `release\version.json` (also mirrored to the repo root), and copies both into `dist\feed`. The zip includes `tools\mpv` by default; pass `-NoTools` for an app-only build. Asset URLs default to:

```
https://github.com/Vider7/StreamerHub/releases/download/v<version>
```

To ship a release:

1. Run `release.ps1` with the version you are shipping.
2. Create a GitHub release tagged `v<version>` and upload `StreamerHub-win-x64.zip` plus `version.json` as assets.
3. Commit and push the updated `version.txt` and `version.json` to `main`.
4. Check `https://raw.githubusercontent.com/Vider7/StreamerHub/main/version.json` points at the new asset.

Ship the release assets before (or immediately after) the manifest commit. The installed updater reads `main/version.json`, verifies the SHA-256, stages the zip, and swaps files after the user approves. `Config.json`, cookies, logs, and `~updates` are left alone; other files in the archive, including `tools/`, are replaced.

For a local-only feed during development, upload nothing and pass `-BaseUrl http://127.0.0.1:51324/feed`; the backend serves `dist\feed` at `/feed`.

## Configuration

`Config.json` lives next to the exe. The app creates it from defaults if missing.

Running from source rewrites the tracked `Config.json`. Keep your channel names and keys out of commits (or use a local copy when developing).

| Setting | Meaning |
|---|---|
| `Port` | Local dashboard/backend port. `--port=` wins for that run. |
| `Theme` / `ThemeColor` | Shared dashboard theme. Default is `amber` (`#ff9f1c`); `custom` uses `ThemeColor`. |
| `CbMode` | Colorblind mode shared with the overlay. |
| `Twitch.*` | Channel, OAuth client id/secret, viewer polling interval. |
| `TikTok.*` | Username, custom signing server, API key. |
| `Music.*` | Request command, mpv path, queue limits, EQ, loudness, crossfade. |
| `Updater` | Feed URL, enable flag, check interval. Ships enabled against `main/version.json`. |

The dashboard only opens inside the app. Typing `127.0.0.1:<port>` in a browser no longer shows StreamerHub, and there is no phone/LAN connect. The OBS overlay stays at `http://127.0.0.1:<port>/overlay.html`.

## OBS overlay setup

In OBS, add a **Browser** source with:

- URL: `http://127.0.0.1:51324/overlay.html` (replace `51324` if your `Config.json` uses another port)
- Width / Height: `430` × `430`
- Background: transparent (the overlay has no opaque backdrop)

It shows the current track with a progress bar plus the next five queued songs, and scrolls through longer queues. The overlay needs no per-run key.

## Chat commands

`!sr <song>` (or the command set in `Music.Command`) adds a YouTube track to the queue. With `Music.AutoNextRadio` on, the player picks from YouTube radio mixes when the queue is empty, wandering across the genre instead of repeating one artist.

Moderator commands:

| Command | Action |
|---|---|
| `!skip` | Skip the current track |
| `!revoke` | Skip the current track and block it from playing again |
| `!dq <#>` / `!dq <#,#,#>` | Remove queued track numbers |
| `!play` / `!pause` | Control playback |
| `!volume <5-50>` | Set player volume |
| `!requests on` / `!requests off` | Open or close requests |

Each mod command can be disabled individually in `Config.json` (`Mod*` flags under `Music`).

## Development notes

See `DESIGN.md` for architecture, the WebSocket contract, updater flow, and visual direction.

Common tasks:

- Change dashboard UI: edit `web/src`, run `npm run build`, then `dotnet build`.
- Change theme colors: keep `web/src/index.css`, `web/public/overlay.html`, `web/public/favicon.svg`, `web/public/manifest.json`, `Assets/`, `Chat/`, `Server/Config.cs`, and `Server/WebSocketHub.cs` in sync.
- Change backend behavior: `Server/BackendHost.cs` owns service lifetimes; `Server/WebSocketHub.cs` owns the JSON contract.

## Known gaps

- Bundled `mpv` comes from `tools/` in the build folder. Update it by replacing those files before running `release.ps1`; it is not downloaded automatically.
- WebView2 Runtime is not bootstrapped by an installer (there is no installer yet).
- The server does not echo the WebSocket close frame; clients may log a close-handshake warning after an intentional disconnect.

## License

MIT. See `LICENSE`. Bundled music tools keep their own licenses; see `THIRD-PARTY-NOTICES.md`.
