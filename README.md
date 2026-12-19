# StalkerPlayer

A Windows 11 desktop IPTV player for **Stalker (Ministra)** portals — live TV,
movies (VOD) and series, built with WPF, .NET 10 and libmpv.

> **Player only.** This app does not provide, sell or host any channels,
> subscriptions or media. You connect it to your own Stalker portal with your
> own credentials. Portal URLs, MAC addresses and passwords are stored locally
> in encrypted form (Windows DPAPI) and never leave your machine except for
> requests to the portal you configured.

## Features

- Live TV with categories, channel logos, EPG (now/next), and jump-in playback
- Movies (VOD) with posters, year/rating and details
- Series with seasons/episodes (supports both Ministra series variants)
- Resume playback ("continue where you left off") for movies and episodes
- Favorites per portal, multiple portal profiles
- Fullscreen OSD (seek bar, ±10 s, volume/mute, LIVE badge) and rich normal-mode control bar
- Keyboard shortcuts: `Space`/`K` play-pause, `←`/`→` ±10 s, `↑`/`↓` volume, `M` mute, `F11`/`F` fullscreen
- Category pages load fully (up to 700 items) for specific categories; big "All" lists page manually

## Requirements

- Windows 11 (Windows 10 should work too)
- .NET 10 SDK — if you don't have it, install locally without admin rights:

  ```powershell
  Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile .\dotnet-install.ps1
  .\.dotnet-install.ps1 -Channel 10.0 -InstallDir .\.dotnet -NoPath
  ```

- **libmpv-2.dll** (x86_64): download a dev build from
  [shinchiro/mpv-winbuild-cmake](https://github.com/shinchiro/mpv-winbuild-cmake/releases)
  (e.g. `mpv-dev-x86_64-*.7z`), extract `libmpv-2.dll` into `Player\native\`.
  It is copied to the output directory at build time (and is git-ignored).
  See `Player/native/README.md` for the exact build used during development.

## Build & run

```powershell
.\.dotnet\dotnet.exe build -c Debug
.\bin\Debug\net10.0-windows\StalkerPlayer.exe
```

If you have the .NET SDK installed system-wide, plain `dotnet build` works too.

Enter your portal URL (e.g. `http://your-panel:8080/c` or `.../portal.php`)
and the MAC address registered on the panel, then press **Kaydet & Bağlan**
(Save & Connect). Use **+ Yeni** to keep several portals as named profiles.

## Protocol tests

A fake-portal fixture suite (no real portal needed) covers handshake/prehash,
profile auth, categories, paging, series variants, `create_link` normalization,
favorites/resume storage and multi-portal DPAPI round-trips:

```powershell
.\.dotnet\dotnet.exe run --project ProtocolTest
```

Against your own portal (credentials stay in your terminal; output is redacted):

```powershell
$env:STALKER_USER="..."  # only if your panel requires login/password
$env:STALKER_PASS="..."
.\.dotnet\dotnet.exe run --project ProtocolTest -- "http://your-panel/c" "00:11:22:33:44:55"
```

## Project layout

```
Core/      Models & portal config (MAC canonicalization, URL resolution, cmd normalization)
Stalker/   StalkerClient (handshake/profile/catalog/create_link/series/EPG) + session w/ re-auth retry
Player/    libmpv P/Invoke bindings, HwndHost embedding, controller (events, seek, volume)
Storage/   DPAPI-encrypted portal profiles, SQLite favorites/resume/catalog cache
UI/        Views + ViewModels (incl. fullscreen OSD window)
ProtocolTest/  Fake-portal fixture tests + live protocol probe
docs in PLAN.md — architecture decisions, protocol notes and roadmap
```

## License

MIT — see [LICENSE](LICENSE). libmpv is LGPLv2.1+ (the shinchiro build may
include GPL components; include its license texts when redistributing).
