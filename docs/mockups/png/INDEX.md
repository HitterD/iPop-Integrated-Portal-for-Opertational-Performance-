# Mail mockups: PNG index (BIGIS 202 / bot item 209)

Chromium via Playwright. Desktop 1440x900, phone 390x844 (rendered at 2x). Source files sit one folder up: `mail-tags.html`, `mail-compose-window.html`, `mail-settings-panel.html`. Open a file with `#before`, `#after` or the state name after the `#` to see the same view.

## Tags in the subject (`mail-tags.html`)
| PNG | What it shows |
|---|---|
| mail-tags-desktop-before.png | Today's inbox: `[KPI]` and `[URGENT][SIGN]` are plain subject text and the sidebar has no tag list. |
| mail-tags-desktop-after.png | Same inbox with coloured tag chips before the subject, a Tags section (official + my tags) in the sidebar, and the tag meaning under the reading-pane subject. |
| mail-tags-desktop-after-kpi-filter.png | Sidebar KPI selected: list filtered to KPI mail with a removable "Tag: KPI" pill. |
| mail-tags-desktop-after-admin-official-tags.png | Admin console, Mail section: official tags table (name, meaning, colour, usage, on/off) plus a preview of how a tag looks. |
| mail-tags-mobile-before.png | Phone inbox with raw `[KPI]` text in subjects. |
| mail-tags-mobile-after.png | Phone inbox with a tag filter strip under the search and chips in each row. |
| mail-tags-mobile-after-mailboxes-sheet.png | Phone Mailboxes sheet with the Official / My tags sections. |

## New Message window (`mail-compose-window.html`)
| PNG | What it shows |
|---|---|
| mail-compose-desktop-before.png | Current window: name-only recipient chips (two "Budi Santoso" look identical), plain subject, schedule hidden behind the Send caret, no drop area, no resize cue. |
| mail-compose-desktop-after.png | Recipient chips with photo and department, KPI tag chip plus "Sent as" line, "Draft saved" pill, visible Schedule send button, drop zone, resize handle with remembered-size badge. |
| mail-compose-desktop-after-recipient-search.png | Typing "bud": Directory results with photo, department, site, and email only for the two same-name people. |
| mail-compose-desktop-after-tag-picker.png | Tag picker popover: official tags (from Admin) and my tags, KPI selected. |
| mail-compose-desktop-after-schedule-menu.png | Schedule send presets (later today, tomorrow morning/afternoon, pick date and time). |
| mail-compose-desktop-after-dragging-files.png | Drop zone in its "Release to attach 2 files" state while a file is dragged over. |
| mail-compose-mobile-before.png | Current phone compose: name-only chips, plain subject, no schedule button. |
| mail-compose-mobile-after.png | Phone compose with photo/department chips, tap-to-add tag row, "Draft saved" under the title, attach tiles and a Schedule button. |

## Mail settings (`mail-settings-panel.html`)
| PNG | What it shows |
|---|---|
| mail-settings-desktop-before.png | Current flow: popup menu from "Mail settings" and a small Signature modal per item. |
| mail-settings-desktop-after-display.png | Settings panel, Display: density cards with preview, tag-chip toggle, reset pane widths, Empty Trash. |
| mail-settings-desktop-after-signature.png | Signature section with a live "as sent" preview. |
| mail-settings-desktop-after-out-of-office.png | Out of office: switch, dates, message and a preview of the auto-reply senders get. |
| mail-settings-desktop-after-rules.png | Rules & filters: rule list with switches and a "would match 12 of your last 200 messages" preview. |
| mail-settings-desktop-after-labels-tags.png | Labels & tags: my labels, official tags (read-only, managed by Admin) and my tags, with a list-row preview. |
| mail-settings-desktop-after-templates.png | Templates: list with Use/Delete and a preview of the selected template. |
| mail-settings-mobile-before.png | Current phone settings: bottom sheet menu. |
| mail-settings-mobile-after-home.png | Phone settings home: six sections, each with a one-line explanation. |
| mail-settings-mobile-after-signature.png | Phone Signature screen: back, Save, explanation, field and preview. |
| mail-settings-mobile-after-labels-tags.png | Phone Labels & tags screen with official tags marked as Admin-managed. |
