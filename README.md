# MIRA: Memory Intelligence and Retrieval Assistant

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

## Browsing (device API)

Devices only ever see their own backups.

* `GET /api/v1/files?media=true&sort=Taken&page=&pageSize=&search=&category=`: `media=true` keeps photos and videos;
  `sort=Taken` orders by the date taken instead of the backup date.
* `GET /api/v1/files/timeline?offsetMinutes=`: the number of files per local month for the same filters. `from` and `to` on `/files`
  then list one period.
* `GET /api/v1/files/{id}/thumbnail?size=Grid|Preview`: an upright JPEG, at most 512 or 2048 px on its longest side. The images
  come from the Windows shell, for known photo, video and PDF types only (never shortcuts, which the shell would follow).
  HEIC and HEVC need Microsoft's extensions from the Store. Otherwise the answer is 404 `THUMBNAIL_UNAVAILABLE`.
* `GET /api/v1/files/{id}/download`: the original, with byte-range support. The phone streams video this way.

## Favorites, albums and trash

* `POST /files/actions {backupIds, action}` with `Trash`, `Restore`, `Favorite` or `Unfavorite` (at most 500 files), and
  `/albums` with `/albums/{id}/items`. `GET /files` takes `favorite`, `albumId` and `trash`. A phone only reaches its own
  files and albums; the PC sees all of them.
* `GET /files/{backupId}/details` (PC only) reads the camera, size and length from the file, for the viewer's Details panel.
* **Trash** only sets a date: the file stays where it is for 30 days and is then deleted by the maintenance service.
  Deleting sooner is only possible on the PC. When a phone has 20 or more trashed files, or is revoked, nothing of it is
  deleted until the owner empties the trash on the PC, so a lost phone can't wipe its backups by trashing and waiting. A file that another phone also backed
  up is kept until nobody uses it. Backing a file up again takes it out of the trash.

## Copying files out of the library

`ExportService` (Library › Copy to folder) copies any number of files to a folder in the background, optionally sorted into
folders such as `2015\2015-03`. It never overwrites a file. One with the same content is skipped, so copying again to the same
folder only adds what is missing, also after it was stopped. "Select all" gets the matching files from `/files/ids`.

## Correcting dates

`DateService` (Library › Change date) sets the day for the chosen files and keeps their time of day, or restores the
original one: from the file, otherwise as it was uploaded. Only the record changes, never the file, so its hash stays valid.

## Adding files from the PC

`ImportService` (Library › Add files from this PC) adds a folder on the PC to a phone's library, optionally to an album. It uses the
upload path, so files are verified, stored once and safe against a crash. Hidden files, links and MIRA's own folders are skipped,
and so is what the phone already has, in the trash or not. The date is the one the photo was taken according to Windows
(EXIF or the video's own date), otherwise the file's modified date.

## File health

`IntegrityService` re-reads each stored file about once a month (a part every hour, at half speed) and compares it with its
SHA-256. Results are under Storage › File health, where a full check can also be started. It only reports and never changes
a file. An unplugged drive or an unreadable file is not counted as damage. A damaged copy is not reused as a duplicate, so
uploading the file again stores a good one.

## Second copy

`MirrorService` keeps a copy of the library on another drive (Storage › Second copy). It runs every 5 minutes, and re-reads each
copy about once a month.

* A file is compared with its SHA-256 while it is copied, so a damaged original never replaces a good copy. **Repair from second
  copy** does the reverse, and keeps the replaced file in `.mira\damaged`.
* The drive may be unplugged most of the time. After a week without a complete copy, an alert asks for it.
* Files deleted for good in MIRA are deleted there on the next run (`MirrorDeletions`). Files MIRA didn't put there are never touched.
* If the main drive is lost, **Use this drive instead** makes the second drive the main one. No file is moved.

Both drives also get a daily copy of the database in `.mira\database` (the last 7 days that MIRA ran). Copies of an earlier
installation on the same drive are never replaced or removed.

## Recovery

* **New PC:** while MIRA has no files, `RecoveryService` looks for those database copies in the top-level folders of all connected
  drives and offers to restore one (Overview and Storage). It is checked, staged as `Data\mira.db.restore` and put in place at
  the next start; the replaced database is kept as `Data\mira-replaced-*.db`. All phones are signed out in it, because a phone may
  have been revoked after the copy was made. The server certificate isn't in the copy, so they need to be paired again anyway.
* **New phone or reinstalled app:** it is a new device and sees no old files. **Devices › Move backups** gives it the files and
  albums of a revoked phone. Moved trash gets its full 30 days again.

Before a new version changes the database format, a copy is saved as `Data\mira-before-<migration>.db`.

## Alerts, space and memories

`InsightsService` answers three questions. `GET /attention` (PC only) lists what the owner should act on: the drive is missing
or almost full, files are damaged or missing, or a phone hasn't checked in for 7 days. `AttentionMonitorService` announces each new
problem once as a Windows notification (Settings › Background turns this off). `GET /usage` (PC only) shows space by type and
phone, and the largest files. `GET /files/memories?offsetMinutes=` returns photos taken on this local day in earlier years.

## Storage layout on the selected drive

```
<drive>:\MIRA\
  .mira-destination.json   identity marker (stops a different drive from being mistaken for this one)
  .mira\staging\           in-progress uploads (same volume, so the final move is atomic)
  .mira\thumbnails\         generated thumbnails and previews (a cache; safe to delete)
  Library\<device>\<Photos|Videos|Documents|Audio|Other>\<yyyy>\<MM>\<original name>
```

The destination is stored as the **volume GUID plus a relative folder**, not as a drive letter (FR-STO-006). If the drive
is missing, read-only, or carries the wrong identity marker, uploads are refused with `STORAGE_UNAVAILABLE`. MIRA never
falls back to another drive (BR-004).

## Develop

```powershell
dotnet test                                   # 119 tests, including end-to-end upload and crash recovery
dotnet run --project src/Mira.Desktop         # Debug: Data\ next to the exe, Swagger on both hosts at /swagger
```

Live UI development: run `npm run dev` in `ui/`, then start the desktop app with `MIRA_UI_DEV_URL=http://localhost:5173`.
In Debug builds, `MIRA_DEV_ADMIN_TOKEN=<value>` fixes the admin token so scripts and Swagger can call the admin API.

### UI design language: "Holographic Command Center"

This is a dark sci-fi HUD style, with all components drawn from scratch. The tokens live in `ui/src/index.css` (`--bg-void`, `--accent-primary`, ...).
The building blocks are in `ui/src/hud/`:

* `Panel` and `Alert`: chamfered glass panels with an even-odd clip-path outline and `[ ]` corner brackets.
* `ServerCore`: rotating rings that freeze when the server is not running.
* `CapacityGauge`, `Radar` and `ActivityList`.

**Window chrome:** there is no Windows title bar. `MainWindow` uses `WindowChrome` and keeps the default
`WindowStyle` on purpose: that preserves drag-to-restore, Aero Snap and the taskbar entry. The web `NavBar`
(`ui/src/hud/NavBar.tsx`) is both the title bar and the main navigation. Its empty areas are a native drag region
(CSS `app-region: drag` with WebView2's `IsNonClientRegionSupportEnabled`, plus a postMessage fallback), and its
minimize, maximize and close buttons post `{type:'window', action}` messages to the host. The host only accepts
those messages from the UI's own origin. A 4px frame around the WebView is the resize grip.

**Hierarchy:** Overview and the phone's Home start with one plain sentence on whether backups work, then photos, then details.
Cyan is for actions and headings; green, amber and red only mean state. Photos are shown without frames or names. No
decorative codes or numbers, and headings use sentence case.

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
* **Background:** closing the window keeps MIRA running next to the clock (Settings › Background turns this off). Exit is in
  that icon's menu. "Start MIRA when I sign in" adds a per-user `Run` registry entry for this folder; switch it off before
  deleting or moving the folder.
* **Library:** the PC opens photos and documents as read-only temporary copies, so editing can't change a backup, and never
  opens file types that could contain a program or macros. Copies carry Windows' "from the internet" mark, so Office uses
  Protected View.
* **Updating:** use Update now in the window (see [In-app updates](#in-app-updates)). By hand: close MIRA, replace the
  application files, and keep `Data\` and `mira.json`. Neither is shipped in the build, so a copy-over update won't
  overwrite them.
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
  Manual import uses the system document picker (`AndroidDocumentPicker`) and reads each file through the
  ContentResolver. MAUI's `FilePicker` was dropped because it can open picked files by raw path, which Android 11+
  refuses for documents. The picked files are copied into private storage first, so their uploads can resume after a restart.
* **Documents (optional):** the Documents switch in Settings scans shared storage for PDF, Office, OpenDocument, text
  and EPUB files. It needs "All files access" (`MANAGE_EXTERNAL_STORAGE`, granted on a system screen; Android 10 uses
  `READ_EXTERNAL_STORAGE` with `requestLegacyExternalStorage`). It skips `Android/`, hidden folders and `Download/MIRA`
  (where restores go). Documents are read in place and never deleted. A changed file (new modified time or size) is
  backed up as a new version. Automatic runs repeat the walk at most every 15 minutes; Scan for new files forces it.
  This goes beyond SRS FR-BKP-010 (media library only) at the owner's request. Google Play allows this permission
  only for a few app types, so a Play release would need folder picking instead.
* **Share target:** other apps can share images, videos, audio, documents and text files to MIRA (`ShareActivity`). A small dialog
  copies them into the queue while the sender's read grant is still valid, then queues a manual run, which uploads
  even with automatic backup off. Only `content://` URIs from other apps are accepted; `file://` and MIRA's own
  provider are refused, so a malicious app can't make MIRA upload its private files.
* **Favorites, albums, trash:** chips above the library. SELECT marks several files to save, share, favorite, add to an
  album or delete. Deleting never touches the phone's own copy. The PC needs MIRA 0.3 or later for these.
* **Library:** a gallery of photos and videos grouped by day, plus lists of documents and of all files. Tapping a photo opens a
  full-screen viewer (swipe, pinch, double-tap) that loads a screen-sized preview. The original is only downloaded to
  save, share or open it, or when the PC can't make a preview. Videos stream through MIRA's own client
  (`VideoPlayerActivity` with a `MediaDataSource`), so certificate pinning still applies. Thumbnails are cached on the phone.
* **Away from home:** put the PC and the phone on the same private VPN, for example Tailscale. Don't forward the port on your
  router (BR-010). The phone learns the PC's VPN address the next time it connects at home, or it can be typed in
  Settings › Address away from home. The certificate pin is the same on every address. Windows Firewall must allow MIRA
  on the VPN's network.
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

Release APK (sideload): built by `tools/release.ps1`, see below.

## In-app updates

Both apps look at the latest GitHub release once a day (can be turned off) and show "Update available".

* **PC:** Update now downloads the zip, checks it, and unpacks it to `.update\new` next to `MIRA.exe`. MIRA closes, and the
  new `MIRA.exe` (started with `--apply-update`) replaces the application files and opens MIRA again. If a file can't be
  replaced, everything is put back. `Data\` and `mira.json` are never touched. The database is migrated by the new
  version, so going back to an older version isn't supported.
* **Phone:** Update downloads the APK, checks it, and opens Android's installer. The user allows "Install unknown apps" for
  MIRA once and confirms each update.
* **Trust:** `MIRA-update.json` in the release lists each file's size and SHA-256 and is signed with the release key. The
  public key is in `src/Shared/UpdateFeed.cs`, which both apps compile. Unsigned, altered or older versions are refused.
  **If the keystore is lost, installed copies can't be updated any more.** Keep a backup of it.
* The check downloads one small file from GitHub and sends nothing about the installation. Development builds of the PC app don't update.

### Making a release

1. Raise `Version` in `Directory.Build.props`. The Android version number follows from it.
2. Run the script. It needs `mira-release.keystore` and its `.pass` file in `%USERPROFILE%\.mira`.

   ```powershell
   powershell -ExecutionPolicy Bypass -File tools\release.ps1 -Notes "What changed."
   ```

3. Test the files in `artifacts\release-<version>`, then run the `gh release create` command that the script prints. All three
   files must be uploaded, the tag must be `v<version>`, and it must not be a pre-release.

To test the updater without publishing, serve a folder with `latest/download/MIRA-update.json` and `download/v<version>/<files>`.
Point the PC app at it with the `MIRA_UPDATE_FEED` environment variable, and build the APK with `-UpdateFeed <address>`.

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
  and drive unplugged, and the gallery over a VPN).
