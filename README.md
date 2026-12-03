# MIRA

Self-hosted personal backup server: phones back up to a drive attached to your Windows PC.
See the SRS (v1.1) for requirements. This repository implements **Phase 1** (Windows server foundation), the desktop
shell and dashboard (most of **Phase 2**), and a first **Phase 3** Android app (`src/Mira.Mobile`).

## Layout

```
src/
  Mira.Domain          Entities and enums. No dependencies.
  Mira.Application     Use cases: storage, pairing, devices, uploads, library. Depends on Domain + EF Core abstractions.
  Mira.Infrastructure  SQLite (EF Core + migrations), Windows volume discovery (volume GUID + serial).
  Mira.Server          In-process ASP.NET Core: admin host + device host, auth, errors, background services.
  Mira.Desktop         WPF + WebView2 shell → MIRA.exe. Owns the server lifetime.
  Mira.Mobile          .NET MAUI Android app (net11.0-android, Android 10+). Not in MIRA.slnx (needs the Android workload).
ui/                    React + TypeScript (Vite) dashboard, copied into MIRA.exe's wwwroot.
tests/Mira.Tests       xUnit: unit tests + integration tests against the real Kestrel hosts.
```

## Runtime architecture

```
MIRA.exe (one process)
├─ WPF window ── WebView2 ── React UI
│                              │  http://127.0.0.1:<random>  + per-launch admin token
├─ Admin host (loopback only) ─┘  UI, owner API, storage monitor, upload maintenance
└─ Device host (HTTPS :47443, all interfaces)  phones: pairing, uploads, files, history
      └─ can be stopped/restarted from the UI without closing the app
```

* **Admin endpoints never reach the network** (NFR-SEC-009). They're only mapped on the loopback host, which needs a
  random token generated at each launch and injected into the WebView. It also filters the Host header to block DNS rebinding.
* **The device API is HTTPS only** (NFR-SEC-001). It uses a self-signed certificate created on first run in `Data\certs`.
  There's no public domain (FR-CON-006), so phones **pin the certificate's SHA-256 fingerprint**, which is delivered in
  the pairing QR code.
* Both hosts share one set of process-wide singletons (storage state, upload locks), so they always see the same state.

## Upload protocol (device API)

1. `POST /api/v1/uploads` `{ fileName, sizeBytes, sha256, mimeType?, originalCreatedAt?, originalModifiedAt?, clientReference? }`
   returns `{ uploadId, chunkSize, totalChunks, receivedChunks, ... }`. Free space is checked here.
2. `PUT /api/v1/uploads/{id}/chunks/{index}` with the raw bytes and an optional `X-Chunk-Sha256` header. The body must be exactly
   `chunkSize` bytes (the last chunk is shorter). Re-sending a chunk is safe.
3. `GET /api/v1/uploads/{id}` lists the chunks received so far, which is how a client resumes after an interruption.
4. `POST /api/v1/uploads/{id}/complete`: the server verifies the size and full-file SHA-256, then **atomically moves** the
   file from same-volume staging into the library and records the metadata. Only then does it return 200. Completing an
   upload again returns the same result.

Step 2 answers with a small acknowledgement, `{ uploadId, chunkIndex, sha256, receivedBytes, receivedChunks, totalChunks, expiresAt }`.
It does not return the list of received chunks; step 3 does that.

A client should mark a file as backed up **only after step 4 returns 200** (BR-005).

Errors use one problem+json shape, `{ code, detail, correlationId, ... }`, with the codes from SRS §10, such as
`STORAGE_UNAVAILABLE`, `STORAGE_FULL`, `FILE_HASH_MISMATCH`, `UPLOAD_INCOMPLETE` (which includes `missingChunks`) and
`DEVICE_UNAUTHORIZED`.

## Storage layout on the selected drive

```
<drive>:\MIRA\
  .mira-destination.json   identity marker (stops a different drive from being mistaken for this one)
  .mira\staging\           in-progress uploads (same volume, so the final move is atomic)
  Library\<device>\<Photos|Videos|Documents|Audio|Other>\<yyyy>\<MM>\<original name>
```

The destination is stored as the **volume GUID plus a relative folder**, not as a drive letter (FR-STO-006). If the drive
is missing, read-only, or carries the wrong identity marker, uploads are refused with `STORAGE_UNAVAILABLE`. MIRA never
falls back to another drive (BR-004).

## Develop

```powershell
dotnet test                                   # 58 tests, including end-to-end upload and crash recovery
dotnet run --project src/Mira.Desktop         # Debug: Data\ next to the exe, Swagger on both hosts at /swagger
```

Live UI development: run `npm run dev` in `ui/`, then start the desktop app with `MIRA_UI_DEV_URL=http://localhost:5173`.
In Debug builds, `MIRA_DEV_ADMIN_TOKEN=<value>` fixes the admin token so scripts and Swagger can call the admin API.

### UI design language: "Holographic Command Center"

This is a dark sci-fi HUD style, with all components drawn from scratch. The tokens live in `ui/src/index.css` (`--bg-void`, `--accent-primary`, ...).
The building blocks are in `ui/src/hud/`:

* `Panel` and `Alert`: chamfered glass panels with an even-odd clip-path outline and `[ ]` corner brackets.
* `ServerCore`: rotating rings that freeze when the server is not running.
* `CapacityGauge`, `Radar` and `TelemetryLog`.

**Window chrome:** there is no Windows title bar. `MainWindow` uses `WindowChrome` and keeps the default
`WindowStyle` on purpose: that preserves drag-to-restore, Aero Snap and the taskbar entry. The web `NavBar`
(`ui/src/hud/NavBar.tsx`) is both the title bar and the main navigation. Its empty areas are a native drag region
(CSS `app-region: drag` with WebView2's `IsNonClientRegionSupportEnabled`, plus a postMessage fallback), and its
minimize, maximize and close buttons post `{type:'window', action}` messages to the host. The host only accepts
those messages from the UI's own origin. A 4px frame around the WebView is the resize grip.

Rules: text meets WCAG AA, and animation uses only transform and opacity. `prefers-reduced-motion` turns off every
decorative animation, including the boot sequence, count-ups and typing. Fonts (Orbitron, Rajdhani, Share Tech Mono)
are bundled through `@fontsource`, with no CDN calls. QR codes stay black on white so phones can scan them.

Schema changes: `dotnet ef migrations add <Name> -p src/Mira.Infrastructure -s src/Mira.Infrastructure -o Persistence/Migrations`.
Migrations run automatically at startup.

## Publish (portable folder)

```powershell
dotnet publish src/Mira.Desktop -p:PublishProfile=Portable-win-x64
```

This produces `artifacts/MIRA-win-x64/`, a self-contained folder (about 180 MB) with no installer and no Windows Service.
It needs no admin rights. Copy the folder anywhere writable and run `MIRA.exe`.

* `Data\` (database, logs, certificate) is created next to the exe. Copy `mira.example.json` to `mira.json` to move it
  or to change the port. MIRA refuses to start, rather than create a new database elsewhere, if the configured folder
  is missing or read-only.
* **Updating:** close MIRA, replace the application files, and keep `Data\` and `mira.json`. Neither is shipped in the
  build, so a copy-over update won't overwrite them.
* The first launch may show a Windows Firewall prompt. Allow private networks so phones can connect.
* This build requires the **WebView2 Evergreen Runtime**, which is preinstalled on Windows 11 and most Windows 10 machines.
  If it's missing, the server still runs and the window explains how to install it.

## Android app (`src/Mira.Mobile`)

* **Pairing:** scan the QR code from Devices › Pair a device. Google's code scanner shows the camera UI, so MIRA needs
  no camera permission. The app pins the certificate fingerprint from the QR code and tries every address the QR code
  lists. Without Play services, the user types the address and code instead, and confirms the fingerprint against
  Settings › Certificate fingerprint on the PC (trust on first use). The device token is kept in `SecureStorage`
  (Android Keystore). `allowBackup` is off.
* **Discovery:** MediaStore photos and videos. Each version of a file (MediaStore id, modified time and size) is queued
  once. `ACCESS_MEDIA_LOCATION` plus `setRequireOriginal` give unredacted originals, so EXIF location is kept (FR-BKP-008).
  Manual import copies the picked files into private storage first, so their uploads can resume after a restart.
* **Share target:** other apps can share images, videos, audio and documents to MIRA (`ShareActivity`). A small dialog
  copies them into the queue while the sender's read grant is still valid, then queues a manual run, which uploads
  even with automatic backup off. Only `content://` URIs from other apps are accepted; `file://` and MIRA's own
  provider are refused, so a malicious app can't make MIRA upload its private files.
* **Queue and engine:** a SQLite queue tracks Pending, Uploading, Paused, Failed and Completed. Uploads run one file at a
  time: hash, create or resume the session, send only the missing chunks, complete. An item is Completed only after the
  completion response. Server-wide problems (offline, storage unavailable, storage full) stop the run and keep the jobs.
  A failed file is retried up to 3 times.
* **Scheduling:** WorkManager runs hourly, when new photos or videos appear, and on demand. Wi-Fi only and charging only
  are WorkManager constraints. Each worker has an 8-minute budget and hands the rest to a follow-up worker. While the
  app is open, it uploads directly.
* **Notifications:** while files are uploading, from the app or from WorkManager, a silent notification shows
  "Backing up 3 of 12", the file and its progress, with a Pause button (and Resume after pausing). When the run ends
  it becomes a summary; routine success summaries disappear after 10 minutes. Runs that find nothing to upload show
  nothing. A phone removed on the server gets one alert on a separate "Backup problems" channel. Android 13+ asks
  for notification permission once, on the Home screen after pairing.

Build and run (Visual Studio finds the JDK and SDK itself; on the CLI pass them):

```powershell
dotnet build src/Mira.Mobile -c Debug -p:JavaSdkDirectory="C:\Program Files\Android\openjdk\jdk-21.0.8" `
  -p:AndroidSdkDirectory="C:\Program Files (x86)\Android\android-sdk"
```

Release APK (sideload). **Keep the keystore and its password.** Updates must be signed with the same key, or Android
refuses to install them over the existing app.

```powershell
$env:MIRA_KEYSTORE_PASS = Get-Content $HOME\.mira\mira-release.keystore.pass
dotnet publish src/Mira.Mobile -c Release -f net11.0-android -p:MiraKeystore="$HOME\.mira\mira-release.keystore" `
  -p:JavaSdkDirectory=... -p:AndroidSdkDirectory=... -o artifacts/MIRA-android
```

Not done yet: in-app thumbnails.

## Decisions taken for open SRS items (§16)

| # | Decision (changeable) |
|---|---|
| 4 | One storage destination in this release. Each stored file records its destination, so adding more later won't need an API change. |
| 5 | 8 MiB chunks, 64 GiB maximum file size, 1 GiB free-space reserve (all in `UploadOptions`). |
| 6 | Duplicates (same SHA-256 and size) are stored once, with a separate `DeviceBackup` record per device. There's no server shortcut that skips the transfer, because a hash alone isn't proof the client holds the file. |
| 10 | Idle incomplete uploads expire after 3 days, and orphaned staging files are removed after 6 hours. History is kept indefinitely for now. |
| — | Temporary upload data is kept on the **destination volume** (`.mira\staging`), not in `Data\`. That keeps finalization an atomic move and means nothing is written to the system drive when the external drive is gone (FR-STO-012). |
| — | Device API callers only see their own device's backups. The owner sees everything in the desktop UI. |
| 1, 3 | The first mobile release is Android only. The minimum is Android 10 (API 29) for scoped storage, MediaStore downloads and `ACCESS_MEDIA_LOCATION`. |

## Next

* Phase 2 polish: storage settings UI (low-space threshold, folder template), metadata DB backup, tray mode.
* Phase 3: test the Android app on real phones (pairing, background backup, share target, notifications, server offline
  and drive unplugged), then thumbnails in the library.
