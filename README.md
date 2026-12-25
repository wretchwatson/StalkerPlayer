# StalkerPlayer

A Windows 11 desktop IPTV player for **Stalker (Ministra)** portals — live TV,
movies (VOD) and series, built with WPF, .NET 10 and libmpv.

> **Player only.** This app does not provide, sell or host any channels,
> subscriptions or media. You connect it to your own Stalker portal with your
> own credentials. Portal profiles live in the local SQLite database
> (`%AppData%\StalkerPlayer\stalkerplayer.db`) so the file can be copied to
> another machine and everything works there directly — treat that file like
> your credentials (portal URL/MAC/password are stored in it in plain text).
> Nothing leaves your machine except requests to the portal you configured.

## Features

- Live TV with categories, channel logos, EPG (now/next), and jump-in playback
- Live MPEG-TS reconnect: per-load `stream-lavf-o=reconnect=1,reconnect_streamed=1,...`
  (scoped to live TS only) so providers that close HTTP responses early no longer
  cut the channel every 12–40 s (IPTVnator #2749 / PR #2750)
- Movies (VOD) with posters, year/rating and details
- Series with seasons/episodes (supports both Ministra series variants)
- Resume playback ("continue where you left off") for movies and episodes
- Favorites per portal, multiple portal profiles
- **Portal discovery**: probes `portal.php` → `server/load.php` → `stalker_portal/server/load.php`
  and classifies the portal by observed behavior (full Ministers = handshake + Bearer + watchdog,
  simple reseller panel = no auth lifecycle); mode + resolved endpoint are persisted per profile,
  with a one-shot lazy repair when a stored connection stops authenticating
- **Watchdog keep-alive** for full portals (`watchdog/get_events` at the portal's advertised cadence)
- **Search**: portal-side `search=` when no local copy exists; after **Catalog Sync**
  (⇓ button — resumable, one paced page at a time into SQLite) search runs locally over the
  whole synced catalog
- **Full EPG guide**: bulk `get_epg_info` (7-day window, cached per session) merged with
  `get_short_epg` fallback, shown per channel in the detail panel
- **Parental lock**: 4–8 digit PIN (PBKDF2), per-category locks per portal; while locked the
  categories vanish (one "N categories locked" row remains), relocks on restart and after
  15 min idle — a child lock, not a security boundary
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
Stalker/   StalkerClient (handshake/profile/catalog/create_link/series/EPG) + session w/ re-auth
           retry & watchdog, PortalDiscoveryService (endpoint/mode probing), CatalogSyncService
Player/    libmpv P/Invoke bindings, HwndHost embedding, controller (events, seek, volume)
Storage/   Portable SQLite database (`%AppData%\StalkerPlayer\stalkerplayer.db`): portal
           profiles (with discovered mode/endpoint), favorites/resume/catalog cache + sync
           state, parental-lock PIN/locks (ParentalPin PBKDF2). Copying this one file to
           another machine carries everything — note portal credentials are stored in it
           as plain text (portability trade-off; older DPAPI `portals.dat` files are
           auto-imported once on first run)
UI/        Views + ViewModels (incl. fullscreen OSD window)
ProtocolTest/  Fake-portal fixture tests + live protocol probe
docs in PLAN.md — architecture decisions, protocol notes and roadmap
```

## License

MIT — see [LICENSE](LICENSE). libmpv is LGPLv2.1+ (the shinchiro build may
include GPL components; include its license texts when redistributing).
