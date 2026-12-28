<p align="center">
  <img src="assets/logo-256.png" width="128" height="128" alt="BetterLink logo">
</p>

<h1 align="center">BetterLink</h1>

<p align="center">
  Automatic photo &amp; video backup from your Android phone to your Windows PC.<br>
  Over USB, home Wi-Fi, or your own encrypted relay. No accounts, no cloud, no ads.
</p>

<p align="center">
  <a href="https://github.com/Pixtane/betterlink/releases/latest"><b>Download</b></a> ·
  <a href="https://betterlink.karasevych.com/guide">User guide</a> ·
  <a href="docs/TECHNICAL.md">Technical guide</a>
</p>

---

## Download

| | File | Needs |
|---|---|---|
| **Windows PC** | [`BetterLink.exe`](https://github.com/Pixtane/betterlink/releases/latest/download/BetterLink.exe) | Windows 10 or 11 (uses the built-in .NET Framework 4.8) |
| **Android phone** | [`BetterLink.apk`](https://github.com/Pixtane/betterlink/releases/latest/download/BetterLink.apk) | Android 11 or newer |

1. **PC:** run `BetterLink.exe`. It installs itself for your user (no admin), starts with Windows and sits in the tray.
   Windows may show *"Windows protected your PC"* because the exe isn't code-signed. Click **More info → Run anyway**.
2. **Phone:** open the APK and allow your browser or file manager to *install unknown apps*. Then open BetterLink and allow photo access and notifications.
3. **Pair:** plug the phone in with **USB debugging** on (needs [adb / platform-tools](https://developer.android.com/tools/releases/platform-tools) on the PC), **or** on the same Wi-Fi tap *Pair with PC* and type the 6-digit code from *Phones* in the PC app.

That's it. New photos and videos now arrive on the PC on their own. The [user guide](https://betterlink.karasevych.com/guide) covers everything else.

## Features

- **Hands-off:** backs up shortly after you take a photo (on Wi-Fi), hourly as a catch-up, and instantly when you plug in. Only missing files are sent, newest first, and interrupted transfers resume from the exact byte.
- **Light:** the PC part is one ~240 KB exe with no dependencies. The phone app is ~160 KB with no background service and no copies of your media.
- **Respects your devices:** pause for an hour, until the evening, or until the laptop is charging. It waits during battery saver. The phone can be limited to charging only and never uses mobile data.
- **Photos on the PC:** a fast built-in browser with month groups, search, folder and type filters, and Explorer integration. Light and dark themes.
- **PC → Phone:** pick folders on the PC and they're copied to a folder you choose on the phone. One-way, never deletes.
- **Several phones** per PC, each with its own folder.
- **Away from home (optional):** a relay **you host yourself** (free on Vercel). It's end-to-end encrypted, data is deleted as soon as the PC has it, files over 25 MB ask first, and both apps show usage.
- **Private by design:** TLS with certificate pinning between phone and PC, AES-256 + HMAC through the relay, and no telemetry.

## How it works

```
phone ── USB (adb reverse) ──┐
phone ── same Wi-Fi ─────────┼──► BetterLink on the PC ──► C:\Users\you\PhoneBackup\<phone>\<album>\
phone ── your relay (E2EE) ──┘         (tray, TLS on :47800)
```

The phone reads Android's MediaStore index, asks the PC which files it's missing (matched by name + size, so existing backups are recognised), and streams just those. Everything is explained in detail in the **[technical guide](docs/TECHNICAL.md)**: protocol, pairing and trust, relay design and encryption, file locations, and building.

## Repository

```
windows/   PC app: C#, .NET Framework 4.8 WinForms, built with csc (windows\build.ps1)
android/   phone app: Java, no libraries, built without Gradle (android\build.ps1)
relay/     optional self-hosted relay: Vercel functions + private Blob store, and the user guide page
assets/    logo and the script that generates every app icon
docs/      technical guide
```

Build from source:

```powershell
windows\build.ps1 -Install   # needs Visual Studio Build Tools
android\build.ps1 -Install   # needs Android SDK + JDK + Python
```

## Host your own relay

Optional, only for backing up while away from home. Create a Vercel project with root directory `relay/`, connect a **private** Blob store, and set `RELAY_KEY` (32+ random characters) and `CRON_SECRET`. Then enter the URL and key in the PC app's *Settings → Internet relay*. The phone gets them from the PC automatically. Every API call requires the key, so nobody else can use your relay. Step by step: [technical guide → Deploying the relay](docs/TECHNICAL.md#deploying-the-relay).

## Privacy

BetterLink has no accounts, analytics or servers of its own. Your photos go from your phone to your PC, and through a relay only if you set one up. Even then, they're encrypted so that only your phone and PC can read them.

## License

[MIT](LICENSE)
