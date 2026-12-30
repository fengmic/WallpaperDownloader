<p align="center">
  <img src="img/icon.png" alt="WallpaperDownloader" width="128">
</p>

<h1 align="center">WallpaperDownloader</h1>

<p align="center">
  A Windows desktop downloader for the Wallpaper Engine Workshop (Steam App ID <code>431960</code>)<br>
  <sub><a href="README.md">← 简体中文</a> · English</sub>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet" alt=".NET 10">
  <img src="https://img.shields.io/badge/platform-Windows%2010%2F11-0078D6?style=flat-square&logo=windows" alt="Windows 10/11">
  <img src="https://img.shields.io/badge/license-LGPL--2.1--or--later-blue?style=flat-square" alt="License: LGPL-2.1-or-later">
  <img src="https://img.shields.io/badge/SteamKit2-3.4.0-1B2838?style=flat-square&logo=steam" alt="SteamKit2 3.4.0">
  <img src="https://img.shields.io/badge/UI-WPF--UI%204.3-0078D4?style=flat-square" alt="WPF-UI 4.3">
</p>

---

## Overview

**WallpaperDownloader** is an open-source Windows desktop application written in C# / WPF. It focuses on a single task: **browsing, searching, downloading and managing Wallpaper Engine Workshop items (Steam App ID `431960`) without installing the Steam client or SteamCMD**.

The app talks to Steam directly through [SteamKit2](https://github.com/SteamRE/SteamKit), supporting QR-code login via the Steam mobile app, ownership verification, Workshop browsing with multi-dimensional filters, a resumable download queue, local media previews, and extraction of embedded resources from Scene wallpapers. It does **not** launch, depend on, or interact with the Steam client, SteamCMD, or the Wallpaper Engine app.

## Preview

| Workshop search and filters | Settings, account and download folder |
| :---: | :---: |
| ![Search and filters](img/筛选.png) | ![Settings and account](img/steam扫码登录页面.png) |

> Screenshots: left — keyword search and filter panel on the "Discover" page; right — the "Settings" page with Steam account status, download folder, window theme, downloaded-page size, and storage policy.

## Features

- **Simplified Chinese WPF-UI Fluent interface** with system / light / dark theme support.
- **Workshop search** — normal and exact-phrase modes; sort by popular / recent, time range, wallpaper type, resolution, topic, and age rating. Filter state is persisted across sessions.
- **Steam mobile QR login** — no password field. Credentials flow through the official Steam QR challenge protocol.
- **Local token encryption** — refresh tokens are encrypted with Windows DPAPI `CurrentUser` and wiped on sign-out.
- **Ownership verification** — the app checks whether the signed-in account owns Wallpaper Engine; unlicensed accounts can still browse, but cannot download.
- **Resumable download queue** — single-task queue, 4 Steam CDN chunks in parallel by default; supports pause, resume, cancel, retry, cross-launch resumption, and update checks.
- **Integrity verification** — per-chunk Adler32 plus final SHA-1; old versions are only replaced after validation; unchanged files are reused by hash during updates.
- **Local media preview** — images, animated GIFs, and Windows-decodable videos preview directly in-app; GIF thumbnails play automatically.
- **Scene wallpaper extraction** — bundled [RePKG](https://github.com/notscuffed/repkg) extracts embedded images, videos, and converted textures to a `pkg提取` folder inside the project.
- **Recycle Bin integration** — the "Downloaded" page can move entire projects to the Windows Recycle Bin and clean up the corresponding task records.
- **Storage policy** — the thumbnail cache defaults to 512 MB and is trimmed periodically. Settings lets you change the cache size and parallel chunks (1–16). Each preview is limited to 32 MB. Settings, the queue and local indexes use atomic JSON writes.

## Using 0.2.0

- **Discover** — Filters take effect when applied. Esc dismisses the filter panel first, then closes details and returns focus to the card.
- **Downloads** — Filter failed jobs by cause. Use Ctrl or Shift to select multiple jobs, or select all visible jobs and retry together. The queue waits for a verified Steam session and license. Removing a job discards partial progress and keeps completed wallpaper files.
- **Library** — Press Ctrl+F to search by title or Workshop ID. Filter by type, sort, or jump to a page. Video previews support pause, seeking, and mute.
- **Settings** — A new download folder takes effect immediately. Other changes can be reverted before saving.

## Quick Start

1. Download the latest `WallpaperDownloader-win-x64.zip` from [Releases](../../releases) and extract it.
2. Launch `WallpaperDownloader.exe` and pick a download folder when prompted on first run.
3. Open "Discover" or "Settings" and click **Steam QR Login**; scan the QR code with the Steam mobile app and confirm.
4. Once signed in, browse, search, and queue Workshop items for download.
5. Finished content is saved to `<download-folder>\<wallpaper-name>--<PublishedFileId>`.

> App data is stored in `%LOCALAPPDATA%\WallpaperDownloader`. Staging files for downloads and media extraction are kept in a hidden `.wallpaper-downloader` directory at the root of the download folder.

## Safety Boundaries

- Only requests content the signed-in Steam account is entitled to; never bypasses ownership or visibility restrictions.
- Rejects absolute paths, `..` traversal, and symlinked manifest entries.
- Downloaded HTML, scripts, and executables are **only saved** — the app never executes them.
- PKG extraction validates entry ranges and paths; only plain images and videos are kept. The RePKG helper is pinned to a specific version and verified with SHA-256.
- QR challenge URLs, refresh tokens, and authentication data are never written to app logs.
- The tool does not subscribe to Workshop items, register files with Steam or Wallpaper Engine, or render Scene / Web / Application wallpapers.

## Development

**Requirements**: Windows 10 / 11 x64 and the .NET 10 SDK.

```powershell
# Restore dependencies
dotnet restore WallpaperDownloader.sln

# Build
dotnet build WallpaperDownloader.sln

# Run tests
dotnet test WallpaperDownloader.sln

# Publish a self-contained win-x64 build (untrimmed, not single-file)
.\scripts\publish.ps1
```

**Project layout**:

- `src/WallpaperDownloader.Core` — catalog, authentication, Steam CDN, downloading, and persistence.
- `src/WallpaperDownloader.App` — WPF-UI desktop interface.
- `tests/WallpaperDownloader.Tests` — xUnit tests for sample parsing and download reliability.

The publish script checks RePKG and ZIP contents, writes a SHA-256 file and moves existing builds to a previous-* folder under artifacts. Use -NoRestore after restoring dependencies.

Library updates retain the selected folder even after title changes. If ownership is uncertain, files are missing from the index, or file sizes or timestamps differ, the previous folder is kept under .wallpaper-downloader/<ID>/backup-*. Canceling a job leaves these backups intact. They are separate from the thumbnail cache.

Publish output is written to `artifacts\WallpaperDownloader-win-x64\` along with a same-named ZIP. `SteamKit2.dll` is shipped as a separate, dynamically linked library to satisfy the LGPL-2.1 dynamic-linking exception.

## Manual Acceptance Testing

The following steps **must** be executed with a real Steam account that owns Wallpaper Engine:

- Sign in via QR code and confirm the ownership status is reported correctly.
- Download a small, public wallpaper and verify `project.json` and the file manifest.
- Force-kill the app during a download, relaunch, and confirm already-completed chunks are not re-requested.
- Run the published package inside a clean Windows sandbox without .NET, Steam, or SteamCMD.
- Re-test the QR login window and real media previews at 125% / 150% DPI and common resolutions.

> The Steam community browse page is not a stable API. When its markup changes, the in-app search may temporarily stop working, but the Workshop link / ID entry point remains functional. Steam protocol changes may require upgrading SteamKit2.

## License

This project is released under the **GNU Lesser General Public License v2.1 or any later version (LGPL-2.1-or-later)**, aligned with its core dependency [SteamKit2](https://github.com/SteamRE/SteamKit). The full license text is in [LICENSE](LICENSE).

```
Copyright (c) 2026 fengmic
```

Third-party components and their licenses are documented in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and the [licenses/](licenses/) directory. Wallpaper Engine, Steam, and their respective trademarks belong to their respective owners. This project is not affiliated with Valve or the Wallpaper Engine developers.

## Acknowledgments

- [SteamKit2](https://github.com/SteamRE/SteamKit) — the .NET Steam protocol implementation that makes this possible.
- [WPF-UI](https://github.com/lepoco/wpfui) — Fluent-styled WPF control library.
- [AngleSharp](https://github.com/AngleSharp/AngleSharp) · [QRCoder](https://github.com/Shane32/QRCoder) · [WpfAnimatedGif](https://github.com/XamlAnimatedGif/WpfAnimatedGif) · [protobuf-net](https://github.com/protobuf-net/protobuf-net) · [ZstdSharp](https://github.com/oleg-st/ZstdSharp) · [RePKG](https://github.com/notscuffed/repkg) · [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) — excellent foundational libraries.

---

<p align="center">
  <sub>If this project helps you, a ⭐ Star is greatly appreciated.</sub>
</p>
