# StreamerHub

StreamerHub is a Windows desktop app for streamers that turns Twitch and TikTok chat into a live song-request queue and music player. It includes a local dashboard, a transparent OBS overlay, and an mpv-powered player.

## Preview

Dashboard:

![StreamerHub dashboard](docs/dashboard.gif)

OBS overlay:

![StreamerHub OBS overlay](docs/overlay.png)

## What it does

- Reads song requests from Twitch and/or TikTok chat (command like `!sr <song or link>`).
- Plays audio through local `mpv` (bundled in release builds).
- Shows now playing, queue, chat/activity, likes/history, and settings in a local WebView2 dashboard.
- Serves a transparent overlay for OBS (`/overlay.html`).
- Keeps playing related songs when the queue runs out (radio/autoplay behavior).
- Stores settings locally in `Config.json` next to the app.

## Requirements

- Windows 10/11
- Microsoft Edge WebView2 Runtime (Windows 11 usually already has it)
- For source builds: .NET 9 SDK and Node.js 20+
- `mpv` (included in release zip under `tools/mpv`; source builds should copy `tools/mpv` from a release zip)

## Download and run (recommended)

1. Download the latest `StreamerHub-win-x64.zip` from your release page.
2. Extract it to a normal folder you can write to (not Program Files).
3. Run `StreamerHub.exe`.
4. Open Settings and fill in your Twitch/TikTok channel info and music preferences.

## Run from source

```powershell
cd Web
npm install
npm run build
cd ..
dotnet build WebView2DarkWindow.csproj
.\bin\Debug\net9.0-windows\StreamerHub.exe
```

`build.bat` also builds the web app and publishes a self-contained build to `dist`.

## Build a distributable (self-contained)

```powershell
cd Web
npm run build
cd ..
dotnet publish WebView2DarkWindow.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist
```

Notes:
- `dist/StreamerHub.exe` is the app.
- `dist/wwwroot/` and `dist/Assets/` must stay next to the exe.
- `dist/tools/mpv/` is required for music playback.
- `dist/Config.json` is runtime user config. Do not overwrite a user's existing config when rebuilding.

## OBS overlay

- Add a Browser Source in OBS.
- Use the local overlay URL shown by the app (typically `http://127.0.0.1:<port>/overlay.html`).
- The overlay is transparent and updates live.

## Chat commands (default)

- `!sr <song name or YouTube link>`: request a song
- Mod commands (if enabled in settings): `!skip`, `!volume 5-100`, `!play`/`!pause`, `!requests on/off`, `!revoke` / `!dq <#>` , `!pq <#>` (play queued item by number)

Exact behavior depends on your settings in `Config.json` / Settings UI.

## Configuration

- `Config.json` lives next to `StreamerHub.exe`.
- It stores channel names, music settings, theme, queue/likes/history state, etc.
- When developing, avoid committing personal channel/account values.

## Forking / making your own release (for other developers)

If you fork this project and publish your own builds, update the updater/feed URLs to point to your own GitHub repo/releases:

- `release.ps1` defaults to this repo's GitHub release URL base. Change the default `$BaseUrl` (or pass `-BaseUrl`) to your repo's releases path.
- `Server/UpdateService.cs` contains the default manifest/feed URL. Change it to your repo's raw `version.json` URL.
- `version.txt` and `version.json` must match the version you are shipping.
- The release zip should include `wwwroot/`, `Assets/`, and `tools/mpv/` (unless you intentionally ship without mpv).

Typical release flow (your own repo):
1. Update `version.txt` (and app-facing "What's New" if needed).
2. Run `.\release.ps1 -Version <version> -BaseUrl https://github.com/<you>/<repo>/releases/download/v<version>`
3. Create a GitHub release tagged `v<version>` and upload the generated zip + `version.json`.
4. Commit/push `version.txt` and `version.json` to your main branch (only if your updater reads them from raw GitHub).

## Project layout (high level)

- `Desktop/` - WebView2 desktop window
- `Server/` - local backend, websocket hub, config, update service
- `Chat/` - Twitch/TikTok chat + commands
- `Music/` - mpv playback, YouTube resolve, queue/radio logic
- `Web/` - React dashboard source (builds into `wwwroot/`)
- `web/public/overlay.html` - OBS overlay page

## Notes

- Music resolution/playback depends on YouTube/network availability.
- If you see playback issues, check the Logs tab in Settings and confirm `tools/mpv/mpv.exe` exists.
