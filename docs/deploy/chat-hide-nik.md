# Chat privacy switch: `Chat__HideNik`

Office rule (hide-nik-position, owner, 2026-12-17): a colleague's **NIK** is admin-only data. Since item 237 step B3 the Chat API never sends the NIK of
anybody else to an ordinary user, and an ordinary user cannot look a person up by NIK. An admin is never affected.

| Setting | Meaning |
|---|---|
| `Chat__HideNik` (configuration section `Chat`, key `HideNik`) | **Default `true`: do nothing, it is already on.** |

## What it does when it is on (the default)
* REST, every `/api/chat/**` route (rooms, messages, threads, mentions, media, pins, saved, search, People/pickers, mention-all, stickers): NIK fields are
  blanked (`""` / empty list, the property stays so an older client does not crash). The caller's own NIK stays. A response type that reaches a NIK field
  without a redaction rule is refused with HTTP 500 `nik_redaction_missing` and logged (fail closed).
* Realtime (`/hubs/chat`): `newMessage`, `threadReply`, `messageEdited`, `pinnedChanged`, typing carry ids only, for everybody (one payload per room).
* `GET /api/chat/users/{key}`: a NIK is a valid key only for an admin and for the caller's own NIK; for anybody else it gets the same 404 as a missing person.
* Old polls (voters stored as NIK before item 237) are shown with ids, never rewritten in the database.

## Rules for developers (kept by tests)
* A field that can hold a NIK **must have "nik" in its name** (any case: `Nik`, `ManagerNik`, `MentionedNiks`, `nik`); that is how it is found. A NIK under another
  name (`Nip`, `EmployeeNo`, `Identifier`) cannot be detected.
* A Chat response or realtime payload whose type reaches such a field, or holds something opaque (`object`, `JsonElement`/`JsonNode`, a dictionary, key/value pair or
  tuple with a string in it, a non-generic collection), needs a rule in `ChatNikRedaction`; a record derived from a ruled DTO is refused until it has its own.
  REST: the response is refused with 500 `nik_redaction_missing`. Realtime: the event is logged and dropped (the saved change is not failed); in tests/CI
  (`Chat:StrictRedaction`, never set in a deployment) it throws so the build fails first.

## Emergency way back
Only if a client older than the item 237 step B2 build (or a Notifier older than 1.9.3) mis-shows "mine / received" because it reads `senderNik`:

```yaml
# deploy/k8s/apps/ipop-base/config.yaml  (ConfigMap ipop-api-env), then restart the API pod
Chat__HideNik: "false"
```

`false` **rolls the privacy rule back**: ordinary users receive NIKs again and can look people up by NIK, exactly as before step B3. Use it only as a
short, announced bridge and put it back to `true` (or remove the line) as soon as the old clients are gone. There is no other effect and no data change.

A value that is not `true`/`false` makes configuration binding fail and every Chat call return 500 (an outage, not a leak): fix the value.

## Before turning the default on in production
Wait until (1) the B2 web client is live and (2) the Notifier is at 1.9.3 or newer (older Notifiers recognise "me" by `senderNik` only).

## Tests
`ChatNikPrivacyTests`, `ChatNikRuleCoverageTests`, `ChatNotifierNikTests`, `ChatUserEndpointsTests` (xUnit, real endpoints and services) and
`tests/chat-userid.browser.cjs` (real browser, real REST and SignalR, audits the whole wire).
