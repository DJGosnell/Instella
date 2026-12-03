# Running the Server

Instella Server stores your releases and serves them to installers and installed apps. It is one
ASP.NET Core process with a SQLite database, blob storage on a local disk or an S3-compatible bucket,
and an admin web UI. This page describes how the server works from an operator's and admin's point of
view: API keys, admin sign-in, rate limits and bans, uploads, publisher keys, release approval,
deletion and storage.

Installing and running it (Docker Compose, the reverse proxy, the configuration reference, backups and
upgrades) is covered in [Deploying Instella Server](../server-deployment.md). Uploading and approving
releases from the publisher's side is covered in [Publishing Releases](../publishing.md). What the
server is and is not trusted with is in the [security model](../security-model.md#what-the-server-can-and-cannot-do).

## What the server consists of

| Part | Path | Who uses it |
|---|---|---|
| Update API | `/api/v1/...` | installers, installed apps ([`Instella.Sdk`](sdk.md)) and `instella` ([the CLI](cli.md)) |
| Admin UI | `/`, `/packages`, `/links`, `/api-keys`, `/settings`, `/docs` | admins, after signing in |
| Public pages | `/download/{packageId}`, `/download`, `/get/{key}` | anyone; plain HTML, no scripts |
| Health check | `/healthz` | monitoring; anonymous, not rate limited |
| Background workers | - | patch generation, delayed release publishing, the orphan sweeper |

The admin UI is a Blazor Server app and needs WebSockets through the proxy. The public pages and the API
work without scripts.

All state is in two places, which belong together:

- **The config directory** (`/config` in the Docker image): the SQLite database `instella.db`
  (packages, versions, API keys, admin users, settings, the security log), the Data Protection keys in
  `keys/`, the first-run `setup-token`, and optionally an `appsettings.json`.
- **Blob storage**: one object per unique file content, named by its SHA-256, plus the generated patches.
  Local disk (`/packages` in the image) or an S3-compatible bucket.

Identical files are stored once, whatever package, version or platform they belong to. The database
counts the references to each blob, and a blob is deleted when nothing refers to it any more.

**Run one server per database.** Uploads, deletions and the sweeper coordinate through locks inside the
server process, and the rate-limit and backoff state is in memory. Two servers over the same database
and storage can lose blobs. Scale the one server up, not out.

Background work runs inside the server process:

- **Patch generation.** Each completed upload queues a job that builds a binary patch from the previous
  version on the same channel and platform. The job is stored in the database, so it survives a
  restart; a failed job is retried after 30 seconds, 2 minutes and 10 minutes, and marked dead after
  three attempts. Without a patch, clients download the changed files whole. The `Diff:*` settings
  control it ([configuration reference](../server-deployment.md#configuration-reference)).
- **Delayed releases.** Every 30 seconds the server publishes the releases whose
  [release approval](#release-approval) delay has ended.
- **Orphan sweeper.** At startup and then hourly: deletes expired upload sessions, unreferenced blobs
  older than 24 hours, and security-log and download-log entries older than the retention settings.

## First run

On first start the server creates the database and, because no admin exists, writes a random setup
token to `setup-token` in the config directory. It logs the file's path, not the token. Open `/setup`,
enter the token, an admin username and a password of at least 8 characters, then choose the storage
provider. The token file is deleted once the admin exists, and `/setup` then redirects to `/login`.
The full procedure is in [Start and complete first-run setup](../server-deployment.md#start-and-complete-first-run-setup).

After setup:

1. Create a package in **Packages** (its package id is what installers use, for example
   `com.example.quicknotes`), and choose its download access.
2. Register the package's [publisher keys](#publisher-keys).
3. Create an [API key](#api-keys-and-permissions) for uploads.
4. Turn on two-factor authentication in **Settings**.

Packages are created only in the admin UI; an upload to a package id that does not exist fails.

## Download access

Each package has a download access mode, set in its properties pane:

| Mode | Who can download, check for updates and list versions |
|---|---|
| **Open** | anyone, without credentials |
| **Package Key Required** | an API key with the Download permission for the package (admin scope or this package's scope), or a download token issued for the package |
| **Master Key Required** | an admin-scope API key with the Download permission only |

Only Open packages appear in the package list API and on the public download pages. For any other
package, a request without valid credentials gets the same answer as a request for an unknown package
(404, or "no update" from the update check), so package ids cannot be probed. Only a valid credential
that lacks the permission gets 403. See
[Private packages don't reveal that they exist](../security-model.md#private-packages-dont-reveal-that-they-exist).

Installed apps of a Package Key Required package carry a **download token**: create one in the
package's **Download tokens** section (it is shown once) and compile it into the installer with
`WithDownloadToken(token)`. A token only reads, and only its own package. Revoking it takes effect
within a minute. See [Download tokens](../security-model.md#download-tokens).

**Download links** (`/get/{key}`, managed in **Links**) hand installers to people without an
account or token: a link serves the packages that carry any of its tags, on its channel, whatever their
download access mode. See [Download links](../security-model.md#download-links).

## API keys and permissions

API keys authenticate the CLI and CI to the API (`Authorization: Bearer`). Create them in
**API Keys**. A key has a name, a scope and a set of permissions:

- **Scope.** `Admin` covers every package. `Package` covers one package.
- **Permissions:**

| Permission | Allows | Default |
|---|---|---|
| Can Upload | upload sessions (`instella upload`) and signing drafts (`instella publish`) | on |
| Can Download | downloads, patches, releases and update checks of packages that are not Open | off |
| Manage versions | editing a version's changelog, deprecating it, and deleting it (`instella delete`) | off |
| Approve releases | listing, approving and rejecting held releases (`instella pending`, `approve`, `reject`) | off |

A key is allowed an action when it is not revoked, its scope covers the package, and it has the
permission. A key without a permission gets 403. Upload sessions also belong to the key that started
them: another key cannot add files to, complete or cancel them.

A key cannot have both **Can Upload** and **Approve releases**, and a key never approves a build it
uploaded itself. Keep the upload key in CI and the approve key on a person's machine, so that CI cannot
approve its own releases.

The key is 64 random bytes, shown once when it is created. The server stores only its SHA-256, so a lost
key cannot be shown again: revoke it and create a new one. The list shows when each key was last used. A
request with an unknown or revoked key is written to the security log.

Admins signed in to the admin UI can do everything, including approving and rejecting any release and
deleting packages and builds. There are no admin roles yet.

## Admin sign-in

- **Accounts.** The first admin is created at `/setup`. Passwords are hashed with PBKDF2.
- **Session.** Signing in sets the cookie `Instella.Admin`: HttpOnly, SameSite=Strict, 8 hours, extended
  while you use the UI. Outside Development it is always `Secure`, so the admin UI must be reached over
  HTTPS; signing in over plain HTTP does not work.
- **Two-factor authentication.** Set up TOTP in **Settings → Two-Factor Authentication**. With TOTP on,
  a correct password leads to a code prompt that is valid for 5 minutes and allows 5 attempts. Each code
  is accepted once.
- **Every admin page requires sign-in** except `/login`, `/setup` and the error pages.
- **Failed sign-ins back off.** See [Rate limiting and bans](#rate-limiting-and-bans).

The cookies, the 2FA prompt, and two secrets in the database (the S3 secret key and the TOTP secrets)
are protected with the Data Protection keys in `keys/` in the config directory. Back them up with the
database: without them, everyone signs in again, S3 storage stops working and 2FA sign-in fails. See
[The keys are part of the backup](../server-deployment.md#the-keys-are-part-of-the-backup).

## Rate limiting and bans

All limits apply per client address. Behind a reverse proxy, that is the address from
`X-Forwarded-For` only when the proxy is listed in `ReverseProxy:KnownProxies` or `KnownNetworks`;
otherwise every client has the proxy's address and shares its limits and bans. See
[Trusting the proxy](../server-deployment.md#trusting-the-proxy-knownproxies--knownnetworks).

| Mechanism | Applies to | Behaviour |
|---|---|---|
| Request rate limits | downloads and update checks (600/min), the package API (300/min), sign-in (20/min), download links (60/min) | fixed one-minute window; excess requests get 429. Set with `Downloads:`, `Api:`, `Auth:` and `Links:PermitsPerMinute`. |
| Sign-in backoff | login and 2FA | after a failed attempt for a username from an address, the next one waits 1 s, then 2 s, doubling up to 15 minutes; it resets 15 minutes after the last failure. After 20 failures from one address across any usernames, the address backs off as a whole. |
| Upload backoff | uploads | the same doubling delay per API key and address after failed uploads (a hash mismatch, for example); 429 with `Retry-After`. |
| Download link passwords | `/get` pages | three free attempts per link and address, then the same doubling delay. |
| IP bans | every request except `/healthz` | permanent until removed; banned addresses get 403. |

Manage bans in **Settings → Security**: **Permanent IP Bans** adds and removes bans (changes apply at
once), **Temporary Blocks** lists the sign-in and upload backoffs in effect and clears them, and
**Recent Security Events** shows the security log. Backoff state is kept in memory and is cleared by a restart;
bans are stored in the database.

The security log records sign-ins, failed sign-ins, uploads, hash mismatches, denied downloads, invalid
API keys, ban changes, release decisions and key changes. A repeat of the same event from the same
address for the same package within 60 seconds is counted rather than written, and the next entry
written says "(+N similar)". Release decisions and publisher key changes are always written in full.

## Uploads

`instella upload` sends a build in a session:

1. **Start** names the package, version, OS, architecture and channel. The server refuses a version
   that is not a version number (`1.2.3` or `1.2.3.4`), an invalid channel name, a version that already
   exists on another channel, and a build (package, version, OS, architecture) that already exists.
   Versions are stored in canonical form: `1.2` becomes `1.2.0`.
2. **Files**, one per request, each with its relative path and SHA-256. The server streams the file,
   checks its hash and size, and stores it by content. A file whose content is already stored is not
   stored again (the CLI reports it as deduplicated). A hash mismatch fails with 400 and is logged.
3. **Installers**, optionally: the online and the offline installer, stored the same way.
4. **Complete** with the signed release (or an unsigned draft, see below) and the changelog. The server
   checks the release (see [Publisher keys](#publisher-keys)), then creates the version and build in one
   transaction and queues patch generation.

Limits per session, from configuration (`Upload:*`): 2 GiB per file, 20 000 files, paths of at most 260
characters and 32 segments. Paths are normalised and must stay inside the build. The reverse proxy must
allow request bodies of `Upload:MaxFileBytes`.

Sessions are stored in the database, so an upload survives a server restart. A session expires 2 hours
after its last file; the sweeper then deletes it, and content uploaded only for it is deleted 24 hours
later. Cancelling a session leaves nothing behind.

A completed build is **published** (visible to clients), **pending** (held by
[release approval](#release-approval)), or a **draft**: `instella upload --draft` stores an unsigned
build that no client can see until someone signs it with `instella publish`. Draft and pending builds are
visible in the admin UI, where an admin can download their installers and files.

## Publisher keys

Releases are signed by the publisher, never by the server. Installations check every release against the
publisher keys compiled into their installer (`WithPublisherKey`), whatever the server says. Registering
the same public keys on the server adds a check at upload time.

Register keys in the package's **Publisher keys** section (paste the output of `instella keys show`).
The server accepts only ECDSA P-256 public keys and derives each key's id from it. The procedure is in
[Registering publisher keys on the server](../signing-and-keys.md#registering-publisher-keys-on-the-server).

At upload completion:

| Package has registered keys | Unsigned upload | Signed upload |
|---|---|---|
| no | accepted | parsed; the signature is not checked |
| yes | refused | accepted only if the signature verifies against a registered key |

Either way the server checks that the release names the upload's package, version, platform and channel,
and that its list of files (path, SHA-256, size) and installers equals what was uploaded. The release is
then stored exactly as uploaded and relayed to clients unchanged.

Adding and removing keys is written to the security log with the admin who did it. The last key cannot be
removed while release approval is `Delayed` or `Required`, or while a release is pending. Register the
offline backup key too, so a switch to it needs no server change.

## Release approval

Release approval is a package setting (**Release approval** section of the package pane) that decides
whether a correctly signed upload is published at once:

| Setting | A signed upload becomes |
|---|---|
| `Automatic` (default) | published |
| `Delayed` (1 hour to 7 days) | pending; published when the delay ends, unless rejected first |
| `Required` | pending until an admin or an API key with **Approve releases** approves it |

`Delayed` and `Required` need at least one registered publisher key. A pending release is invisible to
installers, apps, the download pages and "latest". Approving re-checks the signature against the keys
registered at that moment and that the release is the one that was reviewed; rejecting deletes the
build. Every decision is written to the security log with the admin or API key that made it. Changing the
setting never publishes anything, and switching to `Required` stops running delays.

Release approval only holds releases back. It does not change what installations verify, so it protects
against a compromised CI or account, not a compromised server. How to choose a setting, and how to approve
and reject from the CLI, is in
[Publishing tiers and release approval](../publishing.md#publishing-tiers-and-release-approval). The commands
are listed in [The Instella CLI](cli.md#pending-approve-and-reject).

## Deleting packages, versions and builds

| What | Where | Needs |
|---|---|---|
| A package | admin UI, package pane, **Delete** | an admin |
| A version and all its builds | admin UI, version pane, **Delete**; or `instella delete` | an admin, or an API key with **Manage versions** |
| One build | admin UI, build pane, **Delete** | an admin |
| A pending or draft build | **Reject** (admin UI or `instella reject`) | an admin, or an API key with **Approve releases** |

A deletion runs in one database transaction. It removes the builds, every patch to or from them, their
queued patch jobs and download logs, and, when a package is deleted, its API keys, publisher keys and
download tokens. Blobs that no other build uses are deleted after the transaction commits. If deleting a
blob fails, the orphan sweeper deletes it later. Content shared with builds that remain stays.

Deleting cannot be undone except from a backup. To stop offering a version without deleting it, deprecate
it (version pane, or `PUT` with **Manage versions**): it is no longer "latest" or offered as an update,
and installations that have it keep working. To hold a channel at an older version, cap "latest" in the
package's **Channels** table (see [Channels and "latest"](../publishing.md#channels-and-latest)).

A deleted version number can be uploaded again.

## Storage providers

| Provider | Configured in | Notes |
|---|---|---|
| Local | `/setup` step 2 or **Settings → Storage Configuration** | an absolute folder; not a filesystem root, and not the config directory or a folder containing it |
| S3-compatible | the same | AWS S3, MinIO, Cloudflare R2, Backblaze B2, DigitalOcean Spaces or a custom endpoint; the secret key is encrypted in the database |

Use **Test Connection** before saving S3 settings: it writes a 12-byte object under
`__instella_connection_test__/`, reads it back and deletes it, and reports a failure as the HTTP status
and S3 error code. A saved change applies without a restart.

- Content is stored under `ab/cd/<sha256>`, patches under `patches/`. Local storage writes each object to
  a temporary file and renames it into place.
- With S3, single-file, patch and installer downloads redirect clients to presigned URLs (valid for the
  configured expiry, 60 minutes by default); full-build ZIPs are streamed through the server.
- The S3 endpoint must use HTTPS. **Allow insecure endpoint** is for a local MinIO during development only.
- Switching providers does not copy existing content. Switch before the first upload, or copy the objects
  (same keys) first.
- Give Instella a bucket or folder of its own. The orphan sweeper lists the whole storage root and deletes
  objects in Instella's layout that the database does not refer to once they are 24 hours old; other
  objects are left alone and reported in the log.

Until setup saves storage settings, the server uses `Storage:Local:BasePath` from configuration. After
that, the settings saved in the admin UI apply. More in [Storage](../server-deployment.md#storage) and
[Backups](../server-deployment.md#backups).
