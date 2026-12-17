# UrsaNAS File Manager for Android — design document

Status: **approved** (2026-12-13). Steps 1 and 2 are implemented; the security section was simplified when step 2 started.

## 1. Goal and scope

An Android app to manage the files of the NAS:

- browse volumes, shares and mounted disks;
- create, rename, delete, copy and move, **copies running on the NAS itself**;
- open, download and upload files, including through the Android *Share* button.

Out of scope for version 1: thumbnails and previews, streaming, photo sync, offline access, permission (ACL) management, iOS, and the administration features (containers, VMs, alerts, scheduled tasks).

## 2. Starting point (before step 1)

| Topic | Current state |
|---|---|
| File operations | The agent lists (with sizes and dates), creates, copies, moves and deletes (`/acl/folder…`). |
| Rules, permissions, audit | In `Nas.Web/NasOperations.cs`, above the agent. The API must go through it, not call the agent directly. |
| Access | Administrators only (`admins` group), cookie authentication. |
| Network | HTTP on port 8080. No API for external clients. |
| File upload and download | No endpoint found. |

### Current limitations to fix before the app

A copy or move is today **a single synchronous request**:

- the agent holds its global lock (`Guard`) for the whole duration, so other changes wait;
- `NasOperations` holds its own lock (`_gate`) as well;
- the interface drops the request after **15 minutes** (`Program.cs`, `c.Timeout`);
- there is no progress and no cancellation.

## 3. Architecture

```
Android app ── HTTP 32080, token ──> Nas.Web  /api/v1 ── Unix socket ──> Nas.Agent ── disks
Browser     ── HTTP 8080, cookie ──> Nas.Web  (unchanged)
```

- The agent stays unreachable from the network.
- The API reuses the services of the pages (`NasOperations`, `FileJobCoordinator`), so rules, permissions, shares and the audit log apply to the app too.
- Port 32080 serves only the API, and the API answers only there. `Api:Port` changes it; 0 turns the API off. The API is **off by default**: an administrator turns it on in System settings > Mobile app API (setting `api.enabled`, read at start). The port is only opened at start, so changing the setting restarts the interface (exit code 1, restarted by systemd). Tokens are kept while the API is off. If the port is taken, the interface still starts, without the API.
- Contracts stay in `Nas.Contracts`, shared with the app.

## 4. Security

- **HTTP, on the local network only**: the password at sign-in and the token travel in clear text, as they already do for the web interface. Away from home: through a VPN. No port open to the Internet.
- **Sign-in**: address of the NAS, user name and password. Administrators only.
- **Tokens**: 256 random bits, one per device name. Only the hash is kept in SQLite. The app stores the token, never the password.
- **Revocation**: a password change or the loss of the administrator role invalidates the tokens; signing out removes the one of the device.
- **Attempts**: `LoginThrottle`, shared with the web sign-in.
- **Paths**: only the locations listed by the API can be named; every read or write stays under them. Symbolic links are not followed.

## 5. API (`/api/v1`)

Every call but `GET /info` and `POST /session` needs `Authorization: Bearer <token>`.

| Method and path | Purpose | Step |
|---|---|---|
| `GET /info` | NAS and API versions | 2 |
| `POST /session` | sign in: name, password, device name; returns a token | 2 |
| `DELETE /session` | forget this device | 2 |
| `GET /locations` | volumes and mounted remote storages | 2 |
| `GET /items?location=&path=` | content of a folder | 2 |
| `POST /folders` | create a folder | 2 |
| `POST /items/rename` | rename | 2 |
| `DELETE /items?location=&path=&file=` | delete | 2 |
| `POST /jobs` | copy or move one or more items | 2 |
| `GET /jobs`, `GET /jobs/{id}` | progress and result | 2 |
| `DELETE /jobs/{id}` | cancel, or remove a finished job from the list | 2 |
| `GET /content?location=&path=` | download, with `Range` to resume | 4 |
| `POST /uploads` | announce an upload (name, size, destination) | 5 |
| `PUT /uploads/{id}` | send a chunk (`Content-Range`) | 5 |
| `GET /uploads/{id}` | bytes already received, to resume | 5 |
| `POST /uploads/{id}/commit` | publish the file | 5 |

Errors are `{"error": "…"}`, translated following `Accept-Language`.

## 6. Background jobs

- The **agent** runs the copy, counts bytes and supports cancellation, following the model of backups (`/backup/runs`). It does not take the global lock.
- **Nas.Web** records the job in SQLite and, when it ends, applies the permissions of the destination folder and writes the audit entry. This happens even if the client is gone.
- One job runs at a time; the others wait in a queue.
- Move within one location (share or disk): instant rename, no job. Between locations, even on the same file system: copy, then delete the original only if the copy succeeded (current rule).
- Cancellation or failure: the partial copy is removed.
- Name already present: refused, as today.
- Restart during a copy: the job is marked "interrupted" and the partial copy is cleaned up.
- The web interface uses the same mechanism and shows the progress.

## 7. Upload and download

- Upload in 8 MB chunks to a temporary file in the destination folder, renamed at the end: an incomplete file never appears under its name.
- On `commit` the file receives the group, Unix rights and ACL of the destination, like a copy coming from elsewhere (`ReceiveCopyAsync`).
- Abandoned uploads are removed after 24 hours.
- Free space is checked when the upload is announced.
- Content is streamed from the agent to Nas.Web without being loaded in memory.

## 8. Android app

**Technology**: .NET MAUI Blazor Hybrid with MudBlazor, project `src/Nas.Mobile` in **its own solution**, so the server builds in WSL do not need the Android workload. Android 10 or later.

**Language**: English is the primary language of the interface, with a French translation, as in the web interface.

**Screens**: sign-in; locations; folder content (sorting, multiple selection); destination picker; jobs and transfers; settings (device, download folder).

**Background transfers**: an Android foreground service with a notification. This code is Android specific. The duration limits of recent Android versions are to be validated by a prototype at the start of step 5.

**Permissions requested**: network (clear-text HTTP must be allowed in the manifest), notifications. File access goes through the Android file picker, without a global storage permission.

## 9. Deployment

**NAS**: with `deploy.ps1` and the release package, as today. Nothing to configure; after a reinstallation the devices sign in again.

**Android**:

1. Once: install the `maui-android` workload and the Android SDK; create the signing key, kept out of Git and backed up.
2. Build: `dotnet publish -f net10.0-android -c Release`, which produces a signed APK.
3. Distribute: APK attached to the GitHub release, installed by hand.
4. Update: raise the version number; the app warns when the API version is not compatible.

Google Play, and the developer verification requirement for APKs installed outside Play, are to be checked before distributing to other people.

## 10. Steps

Each step is usable and ends with tests on the test VMs.

| # | Content | Accepted when |
|---|---|---|
| 1 | Background copy jobs (agent and web interface) | a large copy shows its progress, can be cancelled, and the rest of the interface still responds |
| 2 | Sign-in with tokens, browsing and operations API | calls succeed with a token and fail without one, or after revocation |
| 3 | App: sign in, browse, create, rename, delete, copy, move | the basic needs work on a phone |
| 4 | Download and open | a large file resumes after an interruption |
| 5 | Upload, *Share* button, background | an upload continues with the screen off; the file permissions are correct |

Step 1 is useful even if the app is never built.

## 11. Decisions (approved 2026-12-13)

| # | Decision |
|---|---|
| A | .NET MAUI Blazor Hybrid |
| B | Administrators only, like the web interface |
| C | HTTP on port 32080 for the API (replaces HTTPS on 8443 with a self-signed certificate and QR pairing); the web interface stays on 8080 |
| D | Same repository, separate solution |
| E | Do step 1 alone first, then reassess |
