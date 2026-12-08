# StreamerHub v2

StreamerHub is a Windows desktop companion for streamers: Twitch + TikTok chat in one window, live stats, and viewer song requests that play through a background player you capture in OBS.

v2 replaces the old tray and browser shell with a native WebView2 window. The backend, chat services, music engine, and React dashboard still run locally on your PC. Only the shell changed.

![StreamerHub dashboard](docs/dashboard.png)

## Download

1. Open [Releases](https://github.com/Vider7/StreamerHub/releases/latest).
2. Download `StreamerHub-win-x64.zip` and extract it to a folder you can write to.
3. Run `StreamerHub.exe`.

Windows 10/11 and the [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) are required. Windows 11 includes the runtime. On Windows 10, install it if the app does not start.

Music requests need `mpv` and `yt-dlp`. The release zip includes both in `tools/`, so a fresh install can play requests right away. To use different builds, put them in `tools/` or set `Music.MpvPath` / `Music.YtDlpPath` in `Config.json`.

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
- `THIRD-PARTY-NOTICES.md`, `licenses/`: notices for the bundled `mpv` and `yt-dlp` builds.
- `tools/`: local `mpv` and `yt-dlp` binaries; not committed, copied into release builds.
- `Config.json`: settings template; publish-only so a developer's debug config is not overwritten.
- `version.txt` / `version.json`: current version and the update manifest served from `main`.

## Requirements

- Windows 10/11.
- WebView2 Runtime (Evergreen). The app bundles .NET and its NuGet dependencies, but the browser runtime is a separate Windows component.
- Music helpers `mpv` and `yt-dlp` ship in `tools/` with the release; they are optional only when building with `release.ps1 -NoTools`.
- To build from source, put `mpv` and `yt-dlp` in `tools\` (copy them from a release zip). The app runs without them, but requests stay off.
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

The window opens the dashboard at `http://127.0.0.1:<port>`; the default port is `51324`. Override it with `--port=51400`. If the port is busy, the app picks a free one and saves it to `Config.json`.

## Build and publish

```powershell
dotnet publish WebView2DarkWindow.csproj -c Release -o dist
```

`dist` contains:

- `StreamerHub.exe`: self-contained, single-file, `win-x64`.
- `wwwroot/`: dashboard, overlay, icons. Must stay next to the exe.
- `Assets/`, `Config.json`, `version.txt`.
- `tools/`: bundled `mpv` and `yt-dlp` (required for music).

`build.bat` does the web build and publish in one step.

## Releases and the updater

`release.ps1` builds the distributable, hashes it, and writes the manifest:

```powershell
.\release.ps1 -Version 2.0.1
```

It publishes to `release\stage`, writes `release\StreamerHub-win-x64.zip` + `release\version.json` (also mirrored to the repo root), and copies both into `dist\feed`. The zip includes `tools\mpv` and `tools\yt-dlp` by default; pass `-NoTools` for an app-only build. Asset URLs default to:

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
| `AllowNetwork` | Bind to `0.0.0.0` and add a Windows Firewall rule for private networks (needs admin once). Off by default. |
| `Theme` / `ThemeColor` | Shared dashboard theme. Default is `amber` (`#ff9f1c`); `custom` uses `ThemeColor`. |
| `CbMode` | Colorblind mode shared with the overlay. |
| `Twitch.*` | Channel, OAuth client id/secret, viewer polling interval. |
| `TikTok.*` | Username, custom signing server, API key. |
| `Music.*` | Request command, mpv/yt-dlp paths, queue limits, EQ, loudness, crossfade. |
| `Updater` | Feed URL, enable flag, check interval. Ships enabled against `main/version.json`. |

`AutoOpenBrowser` and `BrowserOpened` are leftovers from v1 and unused.

## Development notes

See `DESIGN.md` for architecture, the WebSocket contract, updater flow, and visual direction.

Common tasks:

- Change dashboard UI: edit `web/src`, run `npm run build`, then `dotnet build`.
- Change theme colors: keep `web/src/index.css`, `web/public/overlay.html`, `web/public/favicon.svg`, `web/public/manifest.json`, `Assets/`, `Chat/`, `Server/Config.cs`, and `Server/WebSocketHub.cs` in sync.
- Change backend behavior: `Server/BackendHost.cs` owns service lifetimes; `Server/WebSocketHub.cs` owns the JSON contract.

## Known gaps

- Bundled `mpv` and `yt-dlp` come from `tools/` in the build folder. Update them by replacing those files before running `release.ps1`; they are not downloaded automatically.
- WebView2 Runtime is not bootstrapped by an installer (there is no installer yet).
- The server does not echo the WebSocket close frame; clients may log a close-handshake warning after an intentional disconnect.

## License

MIT. See `LICENSE`. Bundled music tools keep their own licenses; see `THIRD-PARTY-NOTICES.md`.
