# iPop native Android app (2.2.0)

Native Kotlin shell that replaces the TWA. Kotlin owns notifications, calls, ringtone, CA trust and
updates; every page is the existing Blazor app in an in-app WebView from `https://ipop.santos.co.id`.
Visual spec: `docs/mockups/android-native-app.html` (frames 1–6).

Package `id.co.santos.ipop`, versionCode 6 (2.2.0), signed with the TWA key, so it installs over the TWA.
The launcher component keeps the TWA's name (`.LauncherActivity`, an alias), so existing home-screen
icons and the pinned Chat/Mail/Calendar shortcuts keep working.

## Build

```powershell
$env:JAVA_HOME = "F:\ipop-tools\jdk17"
cd android\native
.\gradlew.bat assembleDebug     # app\build\outputs\apk\debug\app-debug.apk
.\gradlew.bat assembleRelease   # app\build\outputs\apk\release\app-release.apk (R8 + shrinkResources, signed)
```

- `local.properties` (gitignored) must contain `sdk.dir=F\:\\ipop-tools\\android-sdk`.
- Release signing reads `C:/ipop-ops/android/ipop-release.keystore` (alias `ipop`) and the password
  from the file `C:/ipop-ops/android/keystore.secret` at build time. Nothing is hardcoded or printed.
  Override with `-PipopKeystore=... -PipopKeystoreSecret=...`. Without those files the release APK is unsigned.
- Verify:
  `F:\ipop-tools\android-sdk\build-tools\36.1.0\apksigner.bat verify --print-certs app\build\outputs\apk\release\app-release.apk`
  → SHA-256 must be `d13ea89e2c4a4bfc27f0ec47dc894ca39ab06e03e3d85b33be2b8f90c6d5d111` (same as the TWA / assetlinks.json).
- Gradle 8.11.1 (wrapper), AGP 8.9.1, Kotlin 2.1.21, compileSdk 36, targetSdk 35, minSdk 26.
  No AppCompat / Material / Compose: framework `Activity` + programmatic views.

## Publish & channels

The app's self-update trusts a **signed manifest**, not the server. Two PowerShell 7 scripts in this folder (tests:
`tests/android-publish.Tests.ps1`); neither touches the NAS, the cluster or prod, they only fill a stage folder.

1. **Key (once, owner, separate machine/account from the APK keystore).**
   `.\keygen-manifest-key.ps1 -OutDir D:\secure\ipop-manifest-key` makes an ECDSA P-256 pair. The private key is an encrypted
   PKCS#8 PEM (your passphrase, prompted), readable by that user only, and is never printed. Only the public key is printed and
   written as `update_pub.der` (X.509 SPKI): commit that file to `app/src/main/res/raw/` in the app PR. The script refuses a
   folder inside any git checkout. Never put the private key, passphrase or keystore secret in the repo, the PVC, CI or a build machine.
   The real key was created on 2026-12-17 (SHA-256 of `update_pub.der`: `ff9ac91892612d351673f7ba1fbd4bedd049a1f62607bda30f780d8cc13026c8`).
   On the operator PC its passphrase is a random 40-character value in Windows Credential Manager (generic credential
   `orca-bigis-android-manifest-key`), so `publish-android.ps1` needs no input there; elsewhere it prompts. `-KeyPassphrase` /
   `-Passphrase` exist for tests only: never pass a real passphrase on a command line.
2. **Pilot.** Build `assembleRelease`, then (cert = the SHA-256 in *Build* above, also via env `IPOP_ANDROID_CERT_SHA256`):
   `.\publish-android.ps1 -ApkPath app\build\outputs\apk\release\app-release.apk -KeyPath D:\secure\ipop-manifest-key\manifest-signing.key.pem -ExpectedCertSha256 d13ea89e...d111 -Notes 'What changed' [-Mandatory] [-MinSupported <code>]`
   It checks the APK certificate (`apksigner`), reads package/versionCode/versionName (`aapt2`), hashes the file, signs the
   canonical payload (SHA256withECDSA, DER, base64), writes `ipop-<code>.apk` (immutable, never overwritten with different bytes) and
   then `release.json` last (tmp file + atomic rename, under a lock). The versionCode must be higher than everything published.
   Only the **pilot** entry changes. Add `-WhatIf` to validate and sign without writing. `-OutDir` defaults to `C:/ipop-ops/android`.
3. **Promote (owner's decision).** `.\publish-android.ps1 -Release -KeyPath ...` re-verifies the pilot signature, APK hash and
   certificate, copies the pilot manifest to stable with `channel=stable` and a fresh signature, clears the pilot, and updates
   `latest.json` + `ipop.apk` (what apps <= 2.1.0 read). The first release has no stable yet: bootstrap with `-Channel stable`
   (same as a direct, no-pilot release afterwards).
4. **Go live.** Copy the stage folder to the PVC `/data/android` (separate, manual step; copy `release.json` last).
5. **Rotation.** Ship an app that carries the new public key as `update_pub_next.der` (max two keys), then sign with the new key.
   Manifests expire (`-ExpiresInDays`, default 365): publish again before that.
6. **Backup.** Keep `ipop-release.keystore` (+ its secret) and the manifest private key (+ passphrase) as separate offline,
   encrypted copies (the passphrase lives only in Credential Manager of the operator PC: export it into the password vault, or losing
   that Windows profile means a key rotation). Losing the keystore means no in-place update ever again (users would have to uninstall and lose data).

## Server endpoints the app calls

All on `https://ipop.santos.co.id`.

| Method | Path | Auth | Used for |
|---|---|---|---|
| GET | `/dashboard?source=android` | cookie (WebView) | start page |
| GET | `/api/push/native/config` | none | `{"enabled","projectId","applicationId","apiKey","senderId"}`; cached; `enabled=false` or non-200 = no FCM |
| POST | `/api/push/native/devices` | Bearer | `{"token","platform":"android","appVersion":"2.0.0","deviceName":Build.MODEL}` after `onSignedIn()` / token refresh |
| POST | `/api/push/native/devices/remove` | Bearer | `{"token"}` on `onSignedOut()` |
| POST | `/api/push/call-action` (on `apiBase` from the push if https, else the host above) | none (signed `actionToken`) | `{"token":actionToken,"action":"decline"}` for Tolak |
| POST | `/api/chat/rooms/{roomId}/messages` | Bearer (stored session) | notification "Balas": `{"content":text,"idempotencyKey":uuid}` |
| POST | `/api/chat/rooms/{roomId}/read` | Bearer (stored session) | notification "Tandai dibaca", body `{}` |
| POST | `/api/push/native/receipt` | none (server-issued `deliveryId` is the capability) | delivery receipt per push: `{"deliveryId","kind","outcome","detail","appVersion","model","sdk"}`; 5 s timeout, queued (max 50) on network failure, 4xx dropped |
| POST | `/api/push/test` | Bearer (page token) | `window.iPopAndroid.sendTestNotification()` |
| GET | `/api/app/android/release` | Bearer when a session is stored (server picks stable / pilot per NIK) | `{"payload","sig"}` signed manifest, see "Self-update"; 404 = no update (silent); every 6 h after a successful answer, every resume while a mandatory update is pending |
| GET | `url` from the manifest (`/download/android/ipop-<versionCode>.apk`) | none | APK download into app cache, verified, then a PackageInstaller session |

Notes for the server side:
- **`POST /api/chat/rooms/{roomId}/read` does not exist yet** in `ChatEndpoints.cs` (read state is
  currently set through the SignalR hub `MarkRead(messageId)`). Until it is added, "Tandai dibaca" only
  dismisses the notification locally.
- `SendMessageBody` has a non-nullable `IdempotencyKey`, so the app sends one with each reply.
- Pushes are data-only FCM messages. String fields: `kind` (chat|notif|call|close|test), `title`, `body`,
  `url`, `tag`, `callId`, `actionToken`, `apiBase`, `roomId`, `sender`, `channel`
  (chat|mail|calls|meetings|tickets|news|system), optional `urgent="1"`. `FcmTransport.DataOf` does not
  send `sender` today; the app falls back to `title` (and strips an `Incoming call · ` prefix for calls).
- On 2026-10-20 both `/api/push/native/config` and `/api/app/android/latest` return 404 on prod (server
  commit 2b7186e not deployed), so FCM stays off and the update check is silent until it is.

## Web side: `window.iPopAndroid`

Exposed only to pages on `https://ipop.santos.co.id` (every method re-checks the current top URL).
`src/IPop.Web/wwwroot/js/native-app.js` already wraps it as `window.ipopNative`.

| Method | Returns | Notes |
|---|---|---|
| `getAppVersion()` | `"2.0.0"` | presence = native app; the UA also ends with ` iPopAndroid/2.0.0` |
| `getFcmToken()` | string | empty until Firebase has a token |
| `setSession(accessToken, expiresAtEpochMs)` | – | after every login/refresh; stored in app-private prefs for Balas / Tandai dibaca; empty token clears |
| `onSignedIn()` | – | native asks the page for `window.iPopNativeAuth()` (bearer or null), falls back to the stored session, and registers the FCM token |
| `onSignedOut()` | – | unregisters the token (remove endpoint + `deleteToken`), clears session, chat history and all notifications |
| `openSettings(kind)` | – | `notifications` \| `fullscreen` \| `battery` (anything else = app details) |
| `getPermissionState()` | JSON string | `{notifications, fullscreen, battery, mic, camera}` → `granted` \| `denied` \| `default` |
| `setBadge(n)` | – | no-op (launcher badges follow notifications) |
| `callStarted(name)` / `callEnded()` | – | "Sedang menelepon" notification with Tutup / Bisukan (mic foreground service when mic is granted, else a plain ongoing notification). 2.1.1: `callStarted` also silences any ringing incoming call and points the volume keys at the call volume until `callEnded` |
| `getAudioRoutes()` | JSON string | 2.1.0. `[{"id","type","label","active"}]`, `type` = `earpiece` \| `speaker` \| `bluetooth` \| `headset` (wired / USB). Only what the phone has now: no earpiece on a tablet, Bluetooth / headset only while connected. `id` is `earpiece`, `speaker` or `bluetooth:<n>` / `headset:<n>` |
| `setAudioRoute(typeOrId)` | boolean | 2.1.0. Route id from the list, or a bare type (first device of that type). `false` = not available or the OS refused. Puts `AudioManager.mode` in `MODE_IN_COMMUNICATION` on first use |
| `resetAudioRoute()` | – | 2.1.0. Back to the system route and the previous audio mode. `callEnded()`, `onSignedOut()` and closing the app do this too |
| `supportsVideo()` | boolean | 2.2.0. `true` = this app can hold the camera in a call. 1:1 video is on by default (server switch `Calls:Video:Enabled`, opt-out `localStorage['ipop.call.video']='0'`); in the app only when this returns true, so 2.1.1 and older (no method) stay voice-only |
| `cameraStarted()` / `cameraStopped()` | – | 2.2.0. The page's 1:1 camera went on / off. The ongoing-call service is restarted as `microphone\|camera` (title "Panggilan video") so the camera keeps working with the app in the background; back to `microphone` on `cameraStopped`, `callEnded`, sign-out or closing the app. Camera type only when the CAMERA permission is granted (else microphone only, never a crash) |
| `isMetered()` | boolean | 2.2.0. Active network is metered (`NET_CAPABILITY_NOT_METERED` / `TEMPORARILY_NOT_METERED` absent; falls back to `isActiveNetworkMetered`). `webrtc-quality.js` uses it for "Low data"; on a Wi-Fi ↔ mobile change the app calls `window.ipopCallQuality.recheck()` |
| `sendTestNotification()` | – | POST /api/push/test with the page token; toast + `ipop-native` event `{action:'test', status}` |
| `saveBase64(name, mime, b64)` | – | internal: used by the injected download shim |

### Call audio route (2.1.0)

`callStarted(name)` also puts the phone in call mode and switches to Bluetooth, else a wired headset, when one is
connected (an earpiece / speaker call is left to the system, or to the page via `setAudioRoute`). API 31+ uses
`getAvailableCommunicationDevices` + `setCommunicationDevice`; API 26–30 uses `setSpeakerphoneOn` and Bluetooth SCO.
Plugging or unplugging a device (and a route change made by the system) calls
`window.ipopNative.onAudioRoutesChanged(routes)` with the same array as `getAudioRoutes()`; a newly connected
Bluetooth / wired device is selected automatically, like a normal phone call. `BLUETOOTH_CONNECT` (Android 12+) is asked
once, and only when a Bluetooth device is connected during a call.

`native-app.js` wraps it: `ipopNative.supportsAudioRoute()` (false in a browser and on apps older than 2.1.0),
`audioRoutes()` (array or `null`), `setAudioRoute(typeOrId)` (boolean), `resetAudioRoute()`,
`onAudioRoutes(fn)` (returns an unsubscribe function). Pure rules live in `AudioRoutes.kt` (no `android.*`), the
AudioManager side in `AudioRouter.kt`.

**Volume keys (2.1.1).** From `callStarted` (1:1 call or Meeting Room) to `callEnded` / sign-out / closing the app,
MainActivity's `volumeControlStream` is `STREAM_VOICE_CALL`, so the keys change the call volume on every route
(earpiece, speaker, wired; Bluetooth SCO uses the same voice-call index); afterwards it is back to
`USE_DEFAULT_STREAM_TYPE`. Limit: the WebView (Chromium) owns its audio output and picks the usage of the far-end
audio itself; the app cannot set `USAGE_VOICE_COMMUNICATION` on it. Check on a phone with
`adb shell dumpsys audio` → *playback activity*: the iPop player should show `usage=USAGE_VOICE_COMMUNICATION`
during a call. If it shows `USAGE_MEDIA`, the keys change the call volume but the far end follows media volume.
The incoming-call screen sets `STREAM_RING`.

Tutup / Bisukan arrive in the page as
`window.dispatchEvent(new CustomEvent('ipop-native', {detail:{action:'hangup'|'mute'}}))`.
The web must define `window.iPopNativeAuth = () => bearerOrNull` (native-app.js does).

Navigation from a notification: if the page is loaded, native calls `Blazor.navigateTo(path)` (or
`history.pushState` + `popstate`), otherwise `loadUrl`. Call answer opens `/calls?answer={callId}`,
"Pesan" on the call screen opens `/chat?new=dm`.

## Behaviour summary

- **CA trust:** `res/raw/sja_root_ca.pem` + `network_security_config.xml` (system + SJA) for native HTTP.
  WebView ignores that file, so `onReceivedSslError` proceeds only for host `ipop.santos.co.id`, only for an
  untrusted-issuer error (never expired / mismatch / not-yet-valid), and only when the leaf validates against
  a trust manager that contains *only* the bundled SJA root and its SAN covers the host. Everything else is
  cancelled. DownloadManager runs in another process and does not see the SJA root, so iPop-host downloads
  are fetched in-app (HttpURLConnection) and written to Download via MediaStore.
- **Downloads:** iPop host → in-app fetch with the WebView cookie + Content-Disposition; other hosts →
  DownloadManager with the cookie header; `blob:` / `data:` links (how the web saves authenticated files)
  are caught by a small injected shim and passed to `saveBase64`. The shim also delays `URL.revokeObjectURL`
  by 60 s so the blob is still readable.
- **Uploads:** `onShowFileChooser` → chooser with camera capture (FileProvider) + documents/gallery,
  multiple when the input allows it.
- **Mic/camera:** WebView `onPermissionRequest` from the iPop origin → runtime permission → grant (only the granted
  resources; nothing granted = `deny()`, the page then says "Open Android Settings > Apps > iPop > Permissions > Camera").
  2.2.0: the camera is used only in a call, and while it is on the ongoing-call service carries the `camera` type
  (`FOREGROUND_SERVICE_CAMERA`, see `cameraStarted`). Screen share from the app is not supported yet (no MediaProjection):
  the page keeps its "Share your screen from a computer." message (share support `native`).
- **Links:** other hosts open in a Custom Tab; `tel:`/`mailto:`/`intent:` go to the system.
- **Channels:** chat, mail, calls (`calls_v3`: the default ringtone, see Calls), meetings, tickets, news, system, ongoing_call.
- **Chat notifications:** one MessagingStyle notification per `tag`, last 6 messages kept, Balas (RemoteInput)
  and Tandai dibaca when a session token is stored; without one, Balas opens the conversation.
- **Calls:** CallStyle notification with full-screen intent (45 s timeout) → `IncomingCallActivity` over the
  lock screen. 2.1.1: the ring is the `calls_v3` channel sound (`Settings.System.DEFAULT_RINGTONE_URI`,
  `USAGE_NOTIFICATION_RINGTONE` = ring volume) + vibration `[0,800,400,800]`, looped by `FLAG_INSISTENT`. The
  system plays it, so it rings with the app in the background, frozen or killed, and applies silent (nothing),
  vibrate (vibration only) and Do Not Disturb (the phone's own rule for calls; no DND bypass). It stops when the
  notification goes: Angkat, Tolak, `close` push, 45 s timeout, or the page starting a call. The in-app `Ringer`
  only plays when the system did not take the notification (`not-active-after-notify` / `security-exception`). Angkat
  dismisses the keyguard and opens `/calls?answer={id}`; Tolak posts decline and leaves the phone locked;
  Ingatkan declines and posts a reminder ~5 min later (inexact `AlarmManager`); a `close` push stops it all.
- **First run:** shown on first launch and whenever notifications or full-screen intent are off, at most
  once per process. **Offline:** native screen on main-frame errors or no network; auto-retries when a
  network comes back. **Update:** see "Self-update" below.

## Self-update

Contract: signed manifest from `GET /api/app/android/release` (server PR #51). Code: `Updater.kt` (controller,
checks, call gate), `UpdateManifest.kt` + `UpdateJson.kt` (signature + payload rules), `UpdateFile.kt` (size,
SHA-256, certificate comparison), `UpdateDownloader.kt`, `UpdateInstaller.kt` (PackageInstaller session),
`UpdateUi.kt` / `UpdatePanel.kt` (sheet) and `UpdateBlock.kt` (mandatory screen). UI text is English (mockup
`reports/android-updater/mockup`).

Order of checks; any failure deletes the file and shows an error card:
0. The `/release` answer is read only up to 16 KB: a longer 2xx = "Update can't be verified"; 404 = no update (silent);
   any other status (5xx, a large proxy error page) = silent, retried on the next resume without the 6 h stamp, which
   is written only after an answer was applied to the live activity. The JSON reader is strict
   (no duplicate keys, `\u` = exactly 4 hex digits, ASCII JSON numbers only).
1. `sig` = ECDSA P-256 / SHA-256 (DER, base64) over the exact UTF-8 bytes of `payload`, against
   `res/raw/update_pub.der` or `res/raw/update_pub_next.der` (rotation). Only then is the payload parsed.
2. `package` = `id.co.santos.ipop`, `expiresAt` not passed, `url` exactly `/download/android/ipop-<versionCode>.apk`
   (relative or on `https://ipop.santos.co.id`),
   `versionCode` > installed (anti-downgrade). Expired / not newer = silent; anything else = "Update can't be verified".
3. Free space ≥ 3 × `sizeBytes`, download (never more than `sizeBytes`), then size + SHA-256 ("Download is damaged").
4. `getPackageArchiveInfo` (API 28+ `GET_SIGNING_CERTIFICATES`, 26–27 `GET_SIGNATURES`): packageName and
   versionCode equal the manifest and the signer certificates equal the installed app's ("Update can't be verified").
5. PackageInstaller session + status receiver; the bytes written into the session are hashed again and the session
   is abandoned before commit if they differ from the manifest's SHA-256. Android always asks the user to confirm; there is no silent install.
   "Allow installs from iPop" (`REQUEST_INSTALL_PACKAGES`) is asked before the download.

Mandatory = `mandatory: true` or installed `versionCode < minSupported`: a full-screen block over the app
(onCreate and onResume, also from the last verified manifest before the network answers), no Later, Back leaves
the app. Pushes and the call screen keep working; answering a call (`/calls?answer=`) lets the call page through
until `callEnded()`, then the block returns. A new MainActivity (cold start, renderer crash, recreate) forgets a
call the page never ended unless the ongoing-call service still runs, and a call lifts the block for at most 4 h. Only the signed manifest is used: there is no fallback to the unsigned
`/api/app/android/latest` (that feed stays for apps ≤ 2.1.0 without the updater). "iPop updated to X" shows once on the first start of the new build.
Pilot builds (`channel: "pilot"`) get a Pilot badge and note. TLS pinning: none (the host serves a Let's Encrypt
chain on some networks and the bundled SJA root on others, so a pin would cut off the native API).

### Manifest public key (real key installed)

`app/src/main/res/raw/update_pub.der` is the real manifest public key (ECDSA P-256, X.509 SPKI DER, 91 bytes, created
2026-12-17), SHA-256 fingerprint `ff9ac91892612d351673f7ba1fbd4bedd049a1f62607bda30f780d8cc13026c8`. Builds from this
commit on accept manifests signed with the matching private key and reject everything else ("Update can't be verified").
The private key never goes into the repo, the PVC or the build machine (see *Publish & channels*).

Key rotation: add the new public key as `res/raw/update_pub_next.der` in one release (max two keys; made by
`keygen-manifest-key.ps1`, or `openssl ec -in new-key.pem -pubout -outform DER -out update_pub_next.der`), sign with the
new key in a later publish, then make it `update_pub.der`. `res/raw/keep.xml` keeps both from resource shrinking.
Check before shipping: `.\gradlew.bat :checks:updaterChecks` must pass (it fails if `update_pub.der` is not exactly one P-256 key).

### JVM checks

`.\gradlew.bat :checks:updaterChecks` (also part of `check`): compiles `UpdateJson.kt`, `UpdateManifest.kt` and
`UpdateFile.kt` from `:app` on the JVM and runs signature / rotation / expiry / anti-downgrade / url / payload /
SHA-256 / size / certificate rules plus an `openssl`-signed fixture (public key only). Keys are generated per run.
No test library; `main()` exits 1 on a failure. `update_pub.der` must be exactly one P-256 public key (a placeholder
or a missing file fails the run).

`.\gradlew.bat :checks:callChecks` (2.1.1, also part of `check`): `CallRing.kt` rules (app ringer only on a
technical notify failure, ringer mode → sound / vibration, volume-key stream) and its AudioManager constants
against `platforms/android-36/android.jar` from `sdk.dir`. 2.2.0 adds `CallMedia.kt`: the service type for
camera on/off × permission × API level, the metered rule, and the `ServiceInfo` type constants against android.jar.

## Delivery receipts (2.0.1)

Every push is shown first, then reported. Outcomes: `shown` (notify() ok and present in
getActiveNotifications), `blocked-permission`, `blocked-channel`, `not-active-after-notify`,
`security-exception`, `call-fullscreen-denied` (34+, heads-up only), `call-activity-started` (sent by the call
screen), `closed`, `error`. `detail` carries channel id/importance/sound, notification priority/category/
shortcut, areNotificationsEnabled, POST_NOTIFICATIONS, canUseFullScreenIntent, DND filter,
battery-optimisation exemption, isBackgroundRestricted, standby bucket, screen interactive, coldStart
(first push within 10 s of process start) and the FCM priority. Logcat tag `iPopReceipt`.

Channels moved to `*_v2` ids in 2.0.1 (old ids deleted) so settings reach existing installs; calls moved to
`calls_v3` in 2.1.1 (a channel's sound cannot change after creation; `calls_v2` is deleted, so a user's custom
setting on the old silent channel is reset).
Chat notifications carry a long-lived conversation shortcut (`conv:{roomId}`) + LocusId.

## Debug QA (debug builds only, `src/debug`)

```sh
ADB="adb -s emulator-5554"
# incoming call
$ADB shell am broadcast -a id.co.santos.ipop.debug.PUSH -p id.co.santos.ipop --es kind call \
  --es title "'Incoming call · RM Bagastyo'" --es tag call:1111 --es callId 1111 --es actionToken x
# stop it
$ADB shell am broadcast -a id.co.santos.ipop.debug.PUSH -p id.co.santos.ipop --es kind close --es tag call:1111
# chat message (repeat to build the conversation)
$ADB shell am broadcast -a id.co.santos.ipop.debug.PUSH -p id.co.santos.ipop --es kind chat \
  --es title "'RM Bagastyo'" --es sender "'RM Bagastyo'" --es body "'tes'" --es tag chat:r1 \
  --es roomId 00000000-0000-0000-0000-0000000000a1 --es url /chat/00000000-0000-0000-0000-0000000000a1
# any fake push accepts --es deliveryId <32 hex> to exercise the receipt POST
# check the WebView SSL rule against the live certificate (logcat -s iPop)
$ADB shell am broadcast -a id.co.santos.ipop.debug.PUSH -p id.co.santos.ipop --es kind ssltest
# preview an updater screen without a release (no network check, no install):
#   debug_state = offer | permission | downloading | verifying | ready | damaged | unverified | storage
#                 | unverified-manifest | success;  --ez debug_mandatory true  --ez debug_pilot true  --ez debug_perm_done true
$ADB shell am start -n id.co.santos.ipop/.MainActivity --ez debug_update_sheet true --es debug_state offer --ez debug_pilot true
```

Debug builds also enable WebView remote debugging (`chrome://inspect`). Screenshots go in `qa/` (gitignored).
The emulator's lock-screen credential must be unlocked once after boot, or no app activity resolves.
