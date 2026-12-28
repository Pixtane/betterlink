# BetterLink: technical guide

This document is for people who want to know exactly what BetterLink does, audit it, host the relay, or build it from source. The end-user guide is at **https://betterlink.karasevych.com/guide**.

- [Architecture](#architecture)
- [Windows app](#windows-app)
- [Android app](#android-app)
- [Phone ↔ PC protocol](#phone--pc-protocol)
- [Pairing and trust](#pairing-and-trust)
- [Backup algorithm](#backup-algorithm)
- [PC → Phone sync](#pc--phone-sync)
- [Several phones](#several-phones)
- [Internet relay](#internet-relay)
- [Files and settings](#files-and-settings)
- [Building from source](#building-from-source)
- [Install, update, uninstall](#install-update-uninstall)
- [Security model and limits](#security-model-and-limits)

---

## Architecture

```
┌──────────── Android phone ────────────┐        ┌──────────────── Windows PC ────────────────┐
│ BetterLink app (Java, no libraries)   │        │ BetterLink.exe (.NET Framework 4.8)        │
│  • JobScheduler jobs, no service      │  TLS   │  • tray engine: TCP 47800 (HTTPS-like)      │
│  • MediaStore index → missing files   │ ─────► │  • UDP 47801 discovery                       │
│  • SAF folder for PC → Phone files    │ ◄───── │  • adb reverse on USB plug events            │
└───────────────┬───────────────────────┘        │  • optional window (created on demand)      │
                │ Wi-Fi only, end-to-end encrypted └───────────────┬────────────────────────────┘
                ▼                                                 ▲ hourly, only when the phone is away
        ┌───────────────── optional relay (self-hosted on Vercel) ─────────────────┐
        │ 5 serverless functions + private Blob store, all calls need x-relay-key  │
        └──────────────────────────────────────────────────────────────────────────┘
```

| Part | Language / runtime | Size | Source |
|---|---|---|---|
| PC app | C# 7, .NET Framework 4.8 WinForms (ships with Windows 10/11) | ~240 KB exe | [`windows/`](../windows) |
| Phone app | Java 11, Android 11+ (minSdk 30, targetSdk 34), no AndroidX | ~160 KB APK | [`android/`](../android) |
| Relay | Node 22 serverless functions + `@vercel/blob` | 6 files | [`relay/`](../relay) |

Neither app has third-party dependencies.

## Windows app

One process, started with Windows as `BetterLink.exe --tray`. A named mutex keeps one engine per user. Running the exe again just signals the engine to open its window.

- **Engine** (`Engine.cs`): state machine (Idle / Syncing / Paused / Blocked). It accepts transfers only when it isn't paused and battery saver is off (that check can be turned off). Pause options: for 1 h or 4 h, until the evening (default 21:00), until on AC, or until a custom time.
- **Server** (`Server.cs`): a small HTTP/1.1 server over `SslStream` (TLS 1.2/1.3) on TCP 47800, with a thread per connection. It answers UDP 47801 discovery broadcasts with its name, id and port.
- **USB** (`Adb.cs`): runs on `WM_DEVICECHANGE`, debounced, with no polling. Phones are recognised by their hardware serial (`ro.serialno`), so USB and wireless debugging count as the same phone. For each connected phone that has the app installed it runs `adb reverse tcp:47800 tcp:47800`, then broadcasts `com.betterlink.PAIR` (token, PC id, name, certificate fingerprint, port) and `com.betterlink.SYNC` to the app's receiver. adb comes from Settings, `%LOCALAPPDATA%\Android\Sdk\platform-tools`, or `PATH`.
- **Store** (`Store.cs`): per-device index of `name + size` for everything already in that phone's folder, refreshed lazily. Uploads land in `<device folder>\.betterlink\partial\` and are renamed into `<device folder>\<album>\` when complete.
- **Relay client** (`Relay.cs`): see [Internet relay](#internet-relay).
- **Window** (`MainForm.cs`, `UI.cs`, `Gallery.cs`, `Shell.cs`): created only when opened and disposed on close, followed by a working-set trim.
  - Owner-drawn controls in light and dark themes.
  - Thumbnails come from the Windows shell (`IShellItemImageFactory`) on a background STA thread, with an LRU cache.
  - Folder pickers use `IFileOpenDialog`.

## Android app

- **Scheduling** (`Jobs.java`), with no foreground service:
  - a content-trigger job on new media, on unmetered networks
  - an hourly catch-up job (unmetered network, battery not low, optionally only while charging)
  - a boot receiver
  - immediate runs from the UI and from the PC over USB
- **Syncer** (`Syncer.java`): one pass = hello → MediaStore query → `/check` → uploads → PC → Phone pull. Progress goes to a notification and to shared prefs for the UI.
- **Net** (`Net.java`): `HttpsURLConnection` with a custom `TrustManager` that accepts only the pinned SHA-256 fingerprint. Discovery uses a UDP broadcast. The connection order is USB (`127.0.0.1` through adb reverse), then the last known LAN address, then discovery.
- **Pull** (`Pull.java`): PC → Phone files written through the Storage Access Framework into a folder the user picked.
- **Relay** (`Relay.java`): encrypted store-and-forward when the PC isn't reachable.

## Phone ↔ PC protocol

All requests are HTTPS on port 47800 and carry `X-Token: <device token>`, except `/pair`.

| Endpoint | Direction | Purpose |
|---|---|---|
| `POST /pair` | phone → PC | `X-Code` (6 digits), `X-Device` (name) and optionally `X-Token-Hash` (SHA-256 of a previous token, so re-pairing keeps the same record). Returns `token \n pcId \n pcName \n certFingerprint`. |
| `GET /hello` | phone → PC | Handshake (see below). |
| `POST /check` | phone → PC | Body: one candidate file per line (album, name, size). Returns the subset the PC doesn't have, with the byte offset of any partial file (`-1` = album excluded on the PC, only with `X-Skip: 1`). `X-Fresh: 1` makes the PC re-read the folder first. `503` with a reason if the backup folder is unavailable or full. |
| `PUT /upload` | phone → PC | Headers describe the file (`X-Name`, `X-Bucket` = album, `X-Size`, `X-Offset`, `X-Mtime`). Body is the raw bytes from that offset, streamed. |
| `POST /end` | phone → PC | Ends the session (notification on the PC). |
| `GET /push/list` | phone → PC | `X-Push-Dest` (the folder label on the phone). Returns `rel\tsize\tmtimeMs` lines for the PC → Phone folders, or 503 while paused. |
| `GET /push/file` | phone → PC | `X-Path` (URL-encoded), `X-Offset`. Returns the file bytes from that offset. |

`/hello` exchanges state both ways, one value per line:

| Line | PC → phone | Phone → PC (headers) |
|---|---|---|
| 0 | `ok` | |
| 1–2 | PC id, PC name | |
| 3–4 | accepting (`1`/`0`), reason | |
| 5–8 | relay URL, relay key, this phone's relay id, its 32-byte secret (empty if no relay) | |
| 9 | large-file rule `on,MB,changedAtMs` | `X-Relay-Limit` (newest change wins) |
| 10 | PC's relay usage `yyyy-MM,bytes,simple,adv` | `X-Relay-Usage` |
| 11 | relay storage stats `checkedAtMs,stored,count,limits…` | `X-Relay-Stats` |
| 12 | number of PC → Phone folders | `X-Push-Dest` |

The relay URL and key reach the phone only over this pinned TLS channel. The phone never asks the user for them.

## Pairing and trust

- **Certificate:** generated on first start as self-signed ECDSA P-256 and stored in `%APPDATA%\BetterLink\cert.bin`, protected with DPAPI (current user).
- **USB pairing:** the fingerprint travels over adb, so it's authenticated by the cable.
- **Wi-Fi pairing:** trust on first use. The phone pins the fingerprint it saw during `/pair`, and the PC returns its own fingerprint in the body as well. Both apps show a short form (`E755 2CE4 0639`) for comparison.
- **Codes:** single use, valid 10 minutes. A wrong code costs a 1 s delay.
- **Tokens:** 18 random bytes (144 bits) per phone. Unpairing a phone on the PC revokes its token.

## Backup algorithm

1. `/hello`: if the PC isn't accepting (paused, battery saver), stop.
2. Query MediaStore once (images, plus videos if enabled), skipping folders the PC excludes and the PC → Phone folder.
3. Drop files already confirmed by this PC (`synced-<pcId>.bin`, a set of 64-bit file hashes, 8 bytes per file). **Back up now** and **Re-check all files** skip this step, so files deleted on the PC are found and sent again. Automatic runs never do that.
4. If `MediaStore.getGeneration()` hasn't changed since the last complete pass, stop. This makes an idle check almost free.
5. `/check` the rest. The PC answers by **file name + size anywhere in that phone's folder**, so files copied over manually aren't sent again.
6. Upload the missing files, newest first, streamed straight from `ContentResolver` to the socket, resuming from the PC's partial offset. Originals are read with `setRequireOriginal`, so GPS EXIF is kept.

## PC → Phone sync

- On the phone, the user picks a SAF tree (`ACTION_OPEN_DOCUMENT_TREE`, persistable permission). On the PC, they pick folders per phone.
- The phone keeps `pulled-<pcId>.tsv` (`rel → size\tmtime`) and fetches only new or changed files into `<name>.blpart`. It resumes by the part file's length, but only if the PC still has the same version (size and date), then deletes any old copy and renames the part.
- The PC confines paths to the chosen roots: the full path must start with `root + "\"`. It skips hidden and system files, dot-files, `desktop.ini`, `Thumbs.db` and reparse points.
- Sync is one-way and never deletes. It runs over USB / LAN only, never through the relay.
- The destination folder is excluded from the phone's backup scan, so these files never bounce back to the PC.

## Several phones

One PC can back up any number of phones. Each phone pairs with one PC.

- Every phone has its own token, folder (`<backup root>\<phone name>`), relay id, relay secret and PC → Phone folder list.
- Two phones of the same model get distinct names and folders (`Pixel 8`, `Pixel 8 (2)`). Wi-Fi re-pairing is matched by `X-Token-Hash`, never by name.
- Phones can transfer at the same time. Progress is shown as one combined session ("Receiving 3 of 9 from 2 phones").
- USB handles every plugged-in phone with its own `adb reverse`.

## Internet relay

Optional and self-hosted. Nothing about a relay is built into the apps.

**Server** (`relay/api`):

| Function | Method | Purpose |
|---|---|---|
| `/api/ping` | GET | Health check (`betterlink-relay 1`). |
| `/api/blob?p=…` | GET / PUT / DELETE | Read, write (≤ 4.4 MB) or delete a prefix. |
| `/api/list?p=…` | GET | List a prefix. |
| `/api/stats` | GET | Total stored bytes and count, plus plan limits. |
| `/api/cleanup` | GET (cron, `CRON_SECRET`) | Daily: deletes data older than 24 h and receipts older than 7 days. |

- **Authentication:** every `/api/*` call needs `x-relay-key` equal to `RELAY_KEY` (≥ 32 characters, constant-time compare). Anything else gets 403.
- **Paths:** limited to opaque ids (`^[A-Za-z0-9_-]{6,64}(/[A-Za-z0-9_.-]{1,80}){0,2}/?$`).
- **Public pages:** none. `/` and `/guide` redirect to the user guide at betterlink.karasevych.com/guide.

**Data layout:** `q/<relayId>/<fileId>/<part>`, `q/<relayId>/flag`, `q/<relayId>/done/<fileId>`. `relayId` and `fileId` are random. File names never leave the phone in clear text.

**Encryption:** each phone has a 32-byte secret shared only with the PC. Keys are derived from it for AES-256-CBC (random IV per part) and HMAC-SHA256 (encrypt-then-MAC). Metadata (name, size, date, album) is encrypted the same way.

**Flow:**
1. The phone, on validated unmetered Wi-Fi only, uploads 4 MB parts, then the encrypted metadata, then a 1-byte `flag`.
2. The PC checks the flag hourly, and never for phones it has seen directly in the last ~70 minutes.
3. The PC downloads the file, verifies every MAC, saves it, deletes it from the relay at once, and writes a `done` receipt.
4. The phone reads the receipts and marks those files as backed up. If no receipt arrives within 30 h, it re-sends.

**Large files** over a configurable limit (default 25 MB, synced between phone and PC) wait for a "Send now" from a phone notification, or for USB / home Wi-Fi.

**Usage accounting:** both apps count bytes and Blob operations locally. `/api/stats` is called at most once a day, and only after relay traffic happened. The default limits are Vercel Hobby's; override them with `LIMIT_STORAGE_BYTES`, `LIMIT_ADVANCED_OPS`, `LIMIT_SIMPLE_OPS`, `LIMIT_TRANSFER_BYTES`.

### Deploying the relay

1. Fork or clone this repo and create a Vercel project with **root directory `relay`**. Framework: *Other*. No build command.
2. **Storage → Blob → Create** with **Private** access, then connect it to the project. This sets `BLOB_READ_WRITE_TOKEN`.
3. Add environment variables:
   - `RELAY_KEY`: 32+ random characters, for example `[Convert]::ToBase64String((1..32|%{Get-Random -Max 256}) -as [byte[]])`
   - `CRON_SECRET`: another random string
4. Deploy, then optionally add a custom domain.
5. In the PC app, go to Settings → Internet relay, enter the URL and key, and press **Test**.

## Files and settings

| Where | What |
|---|---|
| `%LOCALAPPDATA%\Programs\BetterLink\BetterLink.exe` | Installed program |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\BetterLink` | Autostart (`--tray`) |
| `%APPDATA%\BetterLink\config.ini` | Settings, paired phones, relay settings (key stored here only) |
| `%APPDATA%\BetterLink\cert.bin` | TLS certificate + private key (DPAPI) |
| `%APPDATA%\BetterLink\history.tsv` | Transfer log |
| `<backup root>\<phone>\` | Backups (default `%USERPROFILE%\PhoneBackup`) |
| Phone: app-private storage | Pairing, confirmed-file set, pull index. Nothing readable by other apps. |

## Building from source

Windows, PowerShell:

```powershell
# PC app — needs Visual Studio Build Tools (Roslyn csc). Targets the .NET Framework 4.8 that ships with Windows.
windows\build.ps1             # -> windows\bin\BetterLink.exe
windows\build.ps1 -Install    # also installs, enables autostart and starts it

# Phone app — needs the Android SDK (build-tools, platform 34+), a JDK (Android Studio's JBR works) and Python.
android\build.ps1             # -> android\BetterLink.apk (signed with your local debug key)
android\build.ps1 -Install    # also adb install -r

# Icons — regenerate everything from assets/logo-source.png (needs Pillow)
python assets\make_icons.py
```

Both build scripts call the SDK tools directly (`csc`; `aapt2`, `javac`, `d8`, `zipalign`, `apksigner`). There's no Gradle or MSBuild project.

## Install, update, uninstall

- **PC:** run `BetterLink.exe` from anywhere. It copies itself to `%LOCALAPPDATA%\Programs\BetterLink`, adds a Start menu entry, turns on autostart (first install only), starts, and exits the copy you ran. No admin rights are needed. Running a newer exe the same way updates in place and keeps your settings. `BetterLink.exe --portable` runs without installing. **Settings → Uninstall** removes the program, autostart and shortcut, and keeps your backups and `%APPDATA%\BetterLink`.
- **Phone:** install the APK (allow "Install unknown apps" for your browser or file manager). An update is a newer APK signed with the same key. Release APKs are signed with the maintainer's key, so an APK you build yourself can't update a release install (uninstall first).

## Security model and limits

- **What's protected:** confidentiality and integrity of everything between phone and PC, both on the LAN and through the relay. The relay operator, Wi-Fi peers and the cloud provider see only ciphertext, sizes and timing.
- **Trust:** the first Wi-Fi pairing is TOFU (compare the key, or pair over USB). The PC trusts any paired token. Anyone who can unlock your Windows account can read your settings, including the relay key, and your backups.
- **Not done:** at-rest encryption of the backups, two-way sync, deletion propagation, iOS, macOS/Linux PC app.
- **Unsigned binaries:** Windows SmartScreen and Play Protect may warn on first run. The source and the build scripts are in this repo.
