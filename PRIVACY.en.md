# Privacy Policy — Panz

Panz runs offline by default. It makes exactly two kinds of outbound network requests, and both are triggered by an explicit action from the user: **clicking "Check for updates"**, and **using the optional AI features with an endpoint the user configured**.

Nothing else leaves the machine.

---

## What is stored on your computer

Except for the model configuration, everything the program writes lives in `%LOCALAPPDATA%\Winshir\Panz` and is never uploaded:

| Item | Contents |
|---|---|
| `panz.db` | Scan snapshots (directory paths, allocated size, file counts, timestamps), owner/category assignments, rule tables |
| `summaries/` | Per-snapshot summaries, tied to the database |
| `settings.json` | UI preferences, window state |
| `client.json` | The client's own location and version — exe path, version, write timestamp. Written at startup, skipped when both path and version are unchanged. The portable build has no registry entry, so external tools rely on this file to find the program |
| `logs/` | Run log, one file per day — startup, scan, categorisation, WebView and errors; capped at 8 MB per day, kept 30 days |
| `evidence/` | System evidence collected after each scan — installed apps, shortcuts, uninstall entries — used for categorisation; 7-day cache |
| `cache/` | On-disk cache of derived views (first-screen data, directory rows), rebuilt on demand — contains no user data |
| `native/` | Unpacked native libraries (SQLite) |
| `WebView2/` | Cache and cookies of the embedded UI framework |

Backing up means closing the program and copying that one directory. Deleting it clears all scan history and settings.

One more file sits in the user profile: `%USERPROFILE%\.panz\model.json`, holding the model configuration — endpoint URL, model name and API key.

**The API key is stored in plain text in that file**, readable only by the current user account. The UI never receives the key itself, only a "configured" flag — the interface runs HTML/JS, where a single `console.log` or crash snapshot could leak it, so the key is never passed to the page by design.

The program itself is installed in `%LOCALAPPDATA%\Programs\Winshir\Panz`, with a Start menu shortcut and an uninstall entry in the current user's registry. Nothing else is written elsewhere on the system.

## What is not collected

- No account, no sign-up, no login
- No telemetry, no usage statistics, no crash reporting
- Scanning reads file names, sizes and timestamps only — it does **not** open files to read their contents (the single exception is AI evidence gathering, described below: string fragments from program files, triggered by the user)
- No documents, photos, videos, chat histories or browser history are read

There is no code path that transmits data automatically. Local files are never sent anywhere on their own, logs included.

## When Panz goes online

### 1. Update check

Happens only when the user clicks "Check for updates" under About. The program does **not** check on startup and does not poll in the background.

```
GET https://panz.winshir.com/latest.json
User-Agent: Panz-UpdateCheck
```

No query parameters, no device identifier, no version reporting, no scan data. If the primary endpoint is unreachable, the client falls back to the GitHub releases page and reads only the `Location` header of the 302 redirect — it does not download the page.

The result is a version comparison shown in the UI. Nothing is downloaded or installed; updating is the user's decision.

### 2. AI features

These require the user to configure an endpoint URL, model name and API key under Settings → Model configuration first. Without that configuration the features are unavailable; the entire categorisation workflow works manually without them.

Requests go **directly to the endpoint the user configured**, never through `panz.winshir.com`.

**AI summary** sends:

- Volume totals: capacity, used, free, reserved storage, hidden usage
- Paths of the top 15 directories by growth or shrink, with their deltas
- Usage rankings for up to 12 owners and 12 categories
- File count, directory count, duration of the last scan

**AI evidence gathering** sends:

- The full path, size and file count of the directory under review, plus the reason it needs review
- When the model asks for evidence: file names in that directory, version metadata of executables (company name / product name), collected uninstall entries and shortcut names
- Where necessary, string fragments read from program files (exe / dll / sys) — **only the matching fragments, never whole files**

**Neither feature** reads documents, photos, videos, chat histories or databases; modifies or deletes any file; or traverses the disk without limit (evidence gathering is capped per run).

Both features show a disclosure dialog the first time they are used, listing what is and is not sent. Nothing is transmitted until the user agrees.

## Server logs

`panz.winshir.com` keeps standard HTTP access logs: request time, source IP address, User-Agent.

The client sends no identifiers. Log entries are not correlated across requests and are not combined with any other data.

## Uninstallation

Uninstall from the Windows control panel, or delete `%LOCALAPPDATA%\Winshir\Panz`. No services are installed and no scheduled tasks are created.

The uninstaller asks what to do with the data:

- **Keep the data** (default): `panz.db`, `summaries/`, `rules/` and `settings.json` stay, so history, rules and preferences survive a reinstall. Only the five directories the client rebuilds on its own are removed: `cache/`, `evidence/`, `logs/`, `native/` and `WebView2/`.
- **Delete the data**: the whole `%LOCALAPPDATA%\Winshir\Panz` folder is removed.

Silent uninstall (`/VERYSILENT`) shows no prompt and keeps the data.

`%USERPROFILE%\.panz\model.json` is **not** removed by the uninstaller — it contains the user's API key, and an uninstaller should not make that decision on the user's behalf. Delete the file manually to remove it.

## Changes

This document is updated with each release. Any change in network behaviour is called out explicitly in the release notes — it is never changed silently.

## Contact

- General: <hello@winshir.com>
- Security: <security@winshir.com> — please do not open a public issue
