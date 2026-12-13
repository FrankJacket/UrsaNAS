# UrsaNAS File Manager for Android — design document

Status: **approved** (2026-12-13), not implemented yet.

## 1. Goal and scope

An Android app to manage the files of the NAS:

- browse volumes, shares and mounted disks;
- create, rename, delete, copy and move, **copies running on the NAS itself**;
- open, download and upload files, including through the Android *Share* button.

Out of scope for version 1: thumbnails and previews, streaming, photo sync, offline access, permission (ACL) management, iOS, and the administration features (containers, VMs, alerts, scheduled tasks).

## 2. What exists today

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
Android app ── HTTPS 8443, token ──> Nas.Web  /api/v1 ── Unix socket ──> Nas.Agent ── disks
Browser     ── HTTP 8080, cookie ──> Nas.Web  (unchanged)
```

- The agent stays unreachable from the network.
- The API reuses `NasOperations`. Its dependency on `AuthenticationStateProvider` is replaced by a small "current user" abstraction, so the audit log also names the user of the app.
- Contracts stay in `Nas.Contracts`, shared with the app.

## 4. Security

- **HTTPS**: a second endpoint on port 8443 with a self-signed certificate created at installation. The API refuses HTTP.
- **Pairing**: the web interface shows a QR code holding the address, the SHA-256 fingerprint of the certificate and a single-use code (valid 5 minutes). From then on the app only accepts that certificate.
- **Tokens**: 256 random bits, one per device. Only the hash is kept in SQLite. The app stores the token in the Android Keystore.
- **Revocation**: a "Devices" page in the web interface. A password change or the loss of the administrator role also invalidates the token.
- **Attempts**: reuse `LoginThrottle`.
- **Paths**: every read or write stays under the root of the location. Symbolic links are not followed. Tests cover these cases, since the agent runs with full privileges.
- **Away from home**: through a VPN. No port open to the Internet.

## 5. API (`/api/v1`)

| Method and path | Purpose |
|---|---|
| `GET /info` | NAS and API versions |
| `POST /pair` | exchange the pairing code for a token |
| `DELETE /session` | forget this device |
| `GET /locations` | volumes, shares, disks |
| `GET /items?location=&path=` | content of a folder |
| `POST /folders` | create a folder |
| `POST /items/rename` | rename |
| `DELETE /items` | delete |
| `POST /jobs` | copy or move one or more items |
| `GET /jobs`, `GET /jobs/{id}` | progress and result |
| `DELETE /jobs/{id}` | cancel, or remove a finished job from the list |
| `GET /content?location=&path=` | download, with `Range` to resume |
| `POST /uploads` | announce an upload (name, size, destination) |
| `PUT /uploads/{id}` | send a chunk (`Content-Range`) |
| `GET /uploads/{id}` | bytes already received, to resume |
| `POST /uploads/{id}/commit` | publish the file |

Errors reuse the existing translated messages (`Msg`), following `Accept-Language`.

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

**Screens**: pairing; locations; folder content (sorting, multiple selection); destination picker; jobs and transfers; settings (device, download folder).

**Background transfers**: an Android foreground service with a notification. This code is Android specific. The duration limits of recent Android versions are to be validated by a prototype at the start of step 5.

**Permissions requested**: network, notifications, camera (QR code). File access goes through the Android file picker, without a global storage permission.

## 9. Deployment

**NAS**: with `deploy.ps1` and the release package, as today. The certificate is created at first start if missing and kept on updates. It must be part of the configuration backup, otherwise a reinstallation forces every device to be paired again.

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
| 2 | HTTPS, pairing, "Devices" page, browsing and operations API | calls succeed with a token and fail without one, or after revocation |
| 3 | App: pair, browse, create, rename, delete, copy, move | the basic needs work on a phone |
| 4 | Download and open | a large file resumes after an interruption |
| 5 | Upload, *Share* button, background | an upload continues with the screen off; the file permissions are correct |

Step 1 is useful even if the app is never built.

## 11. Decisions (approved 2026-12-13)

| # | Decision |
|---|---|
| A | .NET MAUI Blazor Hybrid |
| B | Administrators only, like the web interface |
| C | HTTPS on 8443 for the API; the web interface stays on HTTP |
| D | Same repository, separate solution |
| E | Do step 1 alone first, then reassess |
