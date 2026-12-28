# Android self-update: server side

Server half of the signed Android update (PR 1). The app side (verify signature, sha256, signing certificate) and the
operator publish script come in later PRs. The old `GET /api/app/android/latest` and `GET /download/ipop.apk` are unchanged
and keep serving apps up to 2.1.0.

## Files on the PVC (`/data/android/`, put there by the operator)

| File | Meaning |
|---|---|
| `ipop-<versionCode>.apk` | One immutable APK per version. Served at `/download/android/ipop-<versionCode>.apk`. |
| `release.json` | `{"stable":{"payload":"<json string>","sig":"<base64>"},"pilot":{"payload":"...","sig":"..."}|null}` |
| `latest.json`, `ipop.apk` | Old channel (stable only), unchanged. |

`payload` is the canonical JSON string of one manifest and `sig` the signature over exactly those bytes. The server holds no
signing key and never parses and re-serializes either value: it returns them as written. It only READS `versionCode`
(and, for the admin status, `versionName`, `sizeBytes`, `mandatory`, `minSupported`, `signedAt`, `expiresAt`) from the
payload to pick a channel. Write `release.json` to a temp file and rename it, so a reader never sees half a file.

Manifest fields (decided in the design, signed by the app's key): `package`, `channel`, `versionCode`, `versionName`, `sha256`,
`sizeBytes`, `url` (`/download/android/ipop-<code>.apk`), `mandatory`, `minSupported`, `notes[]`, `signedAt`, `expiresAt`.

## Config

| Key | Used by | Default | k8s value |
|---|---|---|---|
| `AndroidApp:ReleasePath` | API | `C:/ipop-ops/android/release.json` | `/data/android/release.json` |
| `AndroidApp:ReleaseDir` | WebHost | `C:/ipop-ops/android` | `/data/android` (read-only mount is enough) |

## `GET /api/app/android/release` (anonymous)

The bearer token is optional. No token, or a token that does not validate (garbage, expired, revoked session), is simply a
stable caller: never 401. A valid token whose NIK is in `AppReleasePilots` (`App = 'android'`) gets the pilot manifest
when `pilot.versionCode > stable.versionCode`, otherwise stable. `Cache-Control: no-store` (the answer is per person).

```
200 {"payload":"{\"package\":\"id.co.santos.ipop\",\"channel\":\"stable\",\"versionCode\":5,...}","sig":"MEUCIQ..."}
404 (empty body)   file missing, unreadable, or stable has no payload/sig/versionCode. No detail is given.
```
A broken `pilot` entry is ignored (stable is still served).

## Admin (role Admin, same `AdminOnly` policy as the other `/api/admin/*` routes)

- `GET /api/admin/app-releases/android`: `{releaseFileFound, stable, pilot, pilots[], devices}`. `stable`/`pilot` =
  `{versionCode, versionName, sizeBytes, mandatory, minSupported, signedAt, expiresAt, apkPresent}` (`apkPresent` = `ipop-<code>.apk`
  exists next to `release.json`). The signed payload and sig are not echoed.
  `devices` = `{total, windowDays, versions:[{appVersion, devices}]}`: native phones seen in the last 30 days, counted by the app
  version of their latest push receipt (`PushDeliveries.DeviceDetail` "app=..."; the version sent at device registration is not
  stored). Phones that never reported are `unknown`.
- `GET /api/admin/app-releases/android/pilots`: `[{nik, name, department, addedBy, addedAt}]`.
- `POST /api/admin/app-releases/android/pilots` body `{"nik":"..."}`: 201 added, 200 already a pilot, 400 empty/over 32 chars, 404 no such NIK in Users.
- `DELETE /api/admin/app-releases/android/pilots/{nik}`: 204, or 404 when not a pilot.

Add and remove write `AuditLogs` (`app-release.pilot.add` / `.remove`, entity `AppReleasePilot`). The Notifier admin is not changed;
`AppReleasePilots.App = 'notifier'` is reserved for when the Notifier owner decides to share the table.

## `GET|HEAD /download/android/{file}` (WebHost, anonymous)

Only names matching `^ipop-[0-9]{1,9}\.apk$` from `AndroidApp:ReleaseDir`, with range support. Anything else (other names, `release.json`,
sub-folders, `..`) is 404 or the SPA fallback, never a file. Anonymous on purpose: the app verifies sha256, size and the APK's
signing certificate against the signed manifest before it installs.

## Table `AppReleasePilots`

`Id`, `Nik` (32), `App` (16: `android` | `notifier`), `AddedBy` (32), `AddedAt`; unique `(App, Nik)`. Migration `AppReleasePilots`.

## Operator checklist (prod)

1. Copy `ipop-<code>.apk` to the PVC `/data/android/` first, then write `release.json` (temp file + rename).
2. Check `GET /api/admin/app-releases/android` shows the version with `apkPresent: true`.
3. Add pilots with the admin routes above (no UI yet).
