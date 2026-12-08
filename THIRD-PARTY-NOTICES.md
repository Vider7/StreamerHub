# Third-party notices

StreamerHub itself is MIT licensed; see `LICENSE`.

Release zips bundle these unmodified programs under `tools/` so music requests
work on a fresh install.

## mpv

- Project: https://github.com/mpv-player/mpv
- License: GNU GPL v2 or later. Full text: `licenses/GPL-2.0.txt`.
- Bundled build: `mpv v0.42.0-248-g97f1d5071` (run `tools\mpv\mpv.exe --version`).
- Matching source: https://github.com/mpv-player/mpv/tree/97f1d5071
- The build links FFmpeg `N-129488-g2c28a8c9a`, which is LGPL/GPL depending on
  its configuration. Source: https://github.com/FFmpeg/FFmpeg/tree/2c28a8c9a

## yt-dlp

- Project: https://github.com/yt-dlp/yt-dlp
- License: Unlicense (public domain). Full text: `licenses/UNLICENSE.txt`.
- Bundled build: `2026.11.23` (run `tools\yt-dlp.exe --version`).

The bundled versions are whatever `tools/` contains when `release.ps1` runs.
Replace the binaries to ship a newer build, and update the version strings
above if they change.
