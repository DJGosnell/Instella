# The Instella CLI

`instella` is the command-line tool for the publishing side of Instella: it scaffolds an installer
project, creates and inspects publisher keys, uploads and signs releases, reviews releases held for
approval, writes a release workflow for CI, and lists and deletes versions on a server. Installers and
apps do not use it at run time.

```bash
dotnet tool install --global instella-cli
instella --help
instella upload --help
```

The tool has its own version, separate from the Instella packages. `instella init` references the
`Instella.Installer.Runtime` and `Instella.Installer.Build` version the tool was built with, and the
workflow `instella ci init` writes installs `instella-cli` at the tool's own version.

This page lists every command and option. For the workflows built from them, see
[Publishing Releases](../publishing.md) (by hand and from CI, release approval) and
[Publisher Signing Keys](../signing-and-keys.md) (keys, KMS signing, hand-signed releases, rotation).

## Commands

| Command | Does |
|---|---|
| [`init`](#init) | Scaffolds an installer project |
| [`keys generate`](#keys-generate) | Creates a publisher key pair |
| [`keys show`](#keys-show) | Prints the public key and key id of a private key |
| [`upload`](#upload) | Uploads a build, signed (or as a draft) |
| [`publish`](#publish) | Signs and publishes a draft uploaded with `upload --draft` |
| [`pending`](#pending-approve-and-reject) | Lists releases waiting for approval, and drafts |
| [`approve`](#pending-approve-and-reject) | Approves a pending release |
| [`reject`](#pending-approve-and-reject) | Rejects (deletes) a pending release or a draft |
| [`ci init`](#ci-init) | Writes a GitHub or Gitea Actions release workflow |
| [`list packages`](#list-packages-and-list-versions) | Lists public packages |
| [`list versions`](#list-packages-and-list-versions) | Lists the versions of a package |
| [`delete`](#delete) | Deletes a version from the server |

## Options shared by server commands

Every command that talks to a server takes these:

| Option | Meaning |
|---|---|
| `--server`, `-s` | Server URL. Required. HTTPS; plain `http` is accepted for a loopback host, or anywhere with `--allow-insecure` (with a warning that credentials and packages travel unencrypted). |
| `--api-key`, `-k` | API key. Default: the `INSTELLA_API_KEY` environment variable. `list packages` takes none. |
| `--allow-insecure` | Accept a plain-`http` URL on a non-loopback host. |

Commands that ask for confirmation (`publish`, `approve`, `reject`, `delete`) take `--yes` / `-y` to skip
the prompt. Without `--yes` they fail when standard input is not interactive, so scripts and CI must pass
it.

Versions are numbers such as `1.2.0` or `1.2.0.4`; `1.2`, `1.2.0` and `1.2.0.0` are the same release.
`--os` is `windows`, `linux` or `macos`; `--arch` is `x64`, `x86`, `arm64` or `arm32`.

## init

```bash
instella init --name "Quick Notes" --app src/QuickNotes/QuickNotes.csproj --server https://updates.example.com
```

Writes `{Name}.Installer/` with the project file, a fluent-builder `Program.cs`, a `README.md` and a
`.gitignore` that excludes `*.pem`. The folder name drops spaces: "Quick Notes" gives
`QuickNotes.Installer`. The package versions in the project are the CLI's own. A self-contained installer
over a framework-dependent app publishes without error (the project sets
`ValidateExecutableReferencesMatchSelfContained=false`).

| Option | Meaning |
|---|---|
| `--name`, `-n` | Application name. Prompted for when omitted; the prompt fails when standard input is redirected. |
| `--output`, `-o` | Directory to write into. Default: the current directory. |
| `--app-id` | Application id. Default: derived from the name. |
| `--server` | Update server URL. Default: a placeholder. |
| `--publisher-key` | Publisher public key (base64, from `keys generate` or `keys show`). Default: a placeholder in `.WithPublisherKey(...)`. |
| `--app` | The app's `.csproj`, added as the payload reference (relative to the installer project). Default: `../{Name}/{Name}.csproj`. |

## keys generate

```bash
instella keys generate --out publisher.key.pem --password-env KEY_PASSWORD
```

Creates an ECDSA P-256 key pair and writes the private key as PKCS#8 PEM. The file is created owner-only
(mode 0600 on Unix; on Windows an ACL for the current user and SYSTEM). It prints the key id, the public
key, the `.WithPublisherKey("...")` line for the installer, and a reminder to create a backup key. It warns
when the file is inside a git work tree.

| Option | Meaning |
|---|---|
| `--out`, `-o` | Where to write the private key. Required. |
| `--password-env` | Name of an environment variable holding a password. When it is set and not empty, the key is encrypted with it. |
| `--force` | Overwrite an existing file. Without it the command refuses. |

## keys show

```bash
instella keys show --key publisher.key.pem --password-env KEY_PASSWORD
```

Prints the same details as `keys generate` for an existing private key.

| Option | Meaning |
|---|---|
| `--key` | Private key file (PKCS#8 PEM). Required. |
| `--password-env` | Environment variable holding the key's password. |

## upload

```bash
instella upload --server https://updates.example.com --package com.example.quicknotes \
    --version 1.2.0 --path ./publish --signing-key publisher.key.pem \
    --installer ./QuickNotes-WebSetup-1.2.0.exe --offline-installer ./QuickNotes-Setup-1.2.0.exe
```

Uploads one build (one version, OS and architecture) and signs it. Before anything is sent, the command
hashes every file and installer, builds the release manifest from exactly those files and signs it; a
signing failure exits 4 with nothing uploaded. It then uploads in a session (files the server already
has, by SHA-256, are skipped) and completes the session with the signed release. Any failure cancels the
session. It prints the state the server reports: published, pending (held for
[release approval](../publishing.md#publishing-tiers-and-release-approval); still exit 0) or draft.

| Option | Meaning |
|---|---|
| `--package`, `-p` | Package id. Required. |
| `--version`, `-v` | Version. Required. |
| `--path` | Directory of published app files. Required. |
| `--os`, `--arch` | Target platform. Detected from a runtime identifier in `--path` (such as `publish/win-x64`) when omitted. |
| `--channel`, `-c` | Release channel. Default: `stable`. |
| `--changelog` | Changelog text (markdown), shown to users before they update. |
| `--installer` | The online installer built for this version and platform. |
| `--offline-installer` | The offline installer (it carries the app) built for this version and platform. |
| `--trusted-key` | Key rotation: a publisher public key (base64) that installations trust after taking this release. Repeat for each key. The list replaces the installation's trusted keys, so include every key to keep. Needs a signing key. |
| `--unsigned` | Upload without a publisher signature. For development only. |
| `--draft` | Upload unsigned and keep the build hidden until `instella publish` signs it. Not combined with a signing key or `--unsigned`. |
| `--signing-key` | The private key: PEM text or a file path. Default: `INSTELLA_SIGNING_KEY`. Its password comes from `INSTELLA_SIGNING_KEY_PASSWORD`. PEM text on the command line is visible in the process list, and the command warns about it. |
| `--sign-command` | Sign through an external command (a KMS or HSM) instead of a local key. Default: `INSTELLA_SIGN_COMMAND`. Not combined with `--signing-key`. |
| `--signing-public-key` | The public key (base64) the sign command signs with. Every signature is checked against it before upload. Default: `INSTELLA_SIGNING_PUBLIC_KEY`. |

Without a signing key or sign command the upload is refused unless `--unsigned` or `--draft` is given.

The installers are listed in the signed release, and their file names are the download names: letters,
digits, spaces and `. _ - + ( )`, at most 128 characters. The server serves them at
`/api/v1/installer/{package}/{version|latest}/{os}/{arch}/{online|offline}`.

### The sign command

`--sign-command` runs once per release, through `cmd /d /s /c` on Windows and `/bin/sh -c` elsewhere,
with a 2-minute time limit. These placeholders are replaced before it runs:

| Placeholder | Value |
|---|---|
| `{digest-hex}`, `{digest-base64}`, `{digest-base64url}` | The SHA-256 digest to sign |
| `{digest-file}` | A file holding the raw digest (inserted quoted) |
| `{message-file}` | A file holding the full message, for services that hash it themselves (inserted quoted) |

The two file paths are also in the command's environment as `INSTELLA_DIGEST_FILE` and
`INSTELLA_MESSAGE_FILE`, for arguments such as `fileb://$INSTELLA_DIGEST_FILE`. The command prints the
signature on standard output: base64, base64url, hex, a raw 64-byte or DER signature, or JSON with a
`result`, `signature` or `Signature` field. Commands for Azure Key Vault, AWS KMS and Google Cloud KMS
are in [Signing releases at upload time](../signing-and-keys.md#signing-releases-at-upload-time), under
"Signing with a key that never leaves a KMS or HSM".

## publish

```bash
instella publish --server https://updates.example.com --package com.example.quicknotes --version 1.2.0 \
    --os windows --arch x64 --path ./publish --signing-key publisher.key.pem
```

Signs and publishes a build uploaded with `upload --draft`. It downloads the draft's manifest, checks the
package, version and platform, and, with `--path`, `--installer` and `--offline-installer`, that the
local files and installers match the draft exactly; any difference refuses. Without `--path` it warns that
it signs the server's file list. It shows the release and asks for confirmation, then signs the exact
manifest bytes. The server accepts the signature only for those bytes and, when the package has
registered publisher keys, only from one of them. The release then goes through the package's release
approval like any upload.

| Option | Meaning |
|---|---|
| `--package`, `-p`, `--version`, `-v` | The draft. Required. |
| `--os`, `--arch` | The draft's platform. Required. |
| `--path` | The files you reviewed, to compare with the draft. |
| `--installer`, `--offline-installer` | The installers you expect the draft to list. |
| `--yes`, `-y` | Skip the confirmation prompt. |
| `--signing-key`, `--sign-command`, `--signing-public-key` | As for `upload`. |

The workflow is described in [Signing releases at upload time](../signing-and-keys.md#signing-releases-at-upload-time),
under "Hand-signed releases".

## pending, approve and reject

```bash
instella pending --server https://updates.example.com --package com.example.quicknotes
instella approve --server https://updates.example.com --package com.example.quicknotes --version 1.2.0 \
    --os windows --arch x64 --path ./publish
instella reject --server https://updates.example.com --package com.example.quicknotes --version 1.2.0 \
    --os windows --arch x64 --reason "unexpected tag"
```

These review releases that a package's release approval holds back. They need an API key with the
Approve releases permission; use a different key from the one CI uploads with.

- `pending` lists the package's pending releases and drafts. Options: `--package`, `-p` (required).
- `approve` shows the release and asks for confirmation, then approves exactly the manifest it showed;
  if the release changed in between, the server refuses (exit 2). It refuses a draft (use `publish`).
  Options: `--package`, `--version`, `--os`, `--arch` (required), `--path`, `--installer`,
  `--offline-installer` (compared with the release as `publish` does), `--yes`.
- `reject` deletes a pending release or a draft. Options: `--package`, `--version`, `--os`, `--arch`
  (required), `--reason` (recorded in the server's security log), `--yes`.

A key without the permission exits 3. See
[Publishing tiers and release approval](../publishing.md#publishing-tiers-and-release-approval).

## ci init

```bash
instella ci init --host github --signing kms-aws --app-project src/QuickNotes/QuickNotes.csproj \
    --installer-project QuickNotes.Installer/QuickNotes.Installer.csproj \
    --package com.example.quicknotes --server https://updates.example.com
```

Writes `.github/workflows/instella-release.yml` or `.gitea/workflows/instella-release.yml` and prints the
secrets and variables to create. The workflow runs on `v*` tags: a `build` job without credentials
publishes the app and builds the online and offline installers, and a `publish` job installs
`instella-cli` and runs `upload` with both installers. The tag gives the version and channel: `v1.3.0` is
1.3.0 on `stable`, `v1.4.0-beta.2` is 1.4.0 on `beta`.

| Option | Meaning |
|---|---|
| `--host` | `github` or `gitea`. Required. |
| `--signing` | How releases are signed. Required. `kms-azure`, `kms-aws`, `kms-gcp`: a key that never leaves the key service (OIDC sign-in on GitHub, secrets on Gitea). `secret`: the PEM key as a CI secret. `manual`: CI uploads a draft and a person runs `instella publish`. (`draft` is a deprecated alias of `manual`.) |
| `--app-project` | The app's `.csproj`, relative to the repository root. Required. |
| `--installer-project` | The installer's `.csproj`, relative to the repository root. Required. |
| `--package`, `-p` | Package id on the server (the installer's app id). Required. |
| `--server`, `-s` | Update server URL. Required. |
| `--name`, `-n` | Name in the installer file names (`{name}-WebSetup-{version}`, `{name}-Setup-{version}`). Default: the app project's name. |
| `--rid` | Runtime identifier to build for. Default: `win-x64`. |
| `--output`, `-o` | Repository root. Default: the current directory. |
| `--force` | Overwrite an existing workflow file. |
| `--no-environment` | GitHub: leave out `environment: release`, for repositories without deployment environments. OIDC subjects then name the `v*` tags, and the server's release approval is the approval step. |

The workflow, its tiers and the cloud setup for each signing choice are described in
[Publishing from CI](../publishing.md#publishing-from-ci).

## list packages and list versions

```bash
instella list packages --server https://updates.example.com
instella list versions --server https://updates.example.com --package com.example.quicknotes
```

`list packages` lists public packages and takes only `--server` and `--allow-insecure`. `list versions`
lists a package's versions (`--package`, `-p`, required); for a private package it needs an API key that
may download it.

## delete

```bash
instella delete --server https://updates.example.com --package com.example.quicknotes --version 1.1.0
```

Deletes a version from the server after a confirmation prompt. Needs an API key with the Manage versions
permission. Options: `--package`, `-p`, `--version`, `-v` (required), `--yes`, `-y`.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success, including a release left pending for approval |
| 1 | Bad arguments, missing input, or a refused operation |
| 2 | The server returned an error or could not be reached; for `approve` and `reject`, the release changed or is no longer pending |
| 3 | The server rejected the API key (401 or 403) |
| 4 | Signing failed (the key, the sign command, or a signature that does not verify); nothing was uploaded |

## Environment variables

| Variable | Used for |
|---|---|
| `INSTELLA_API_KEY` | `--api-key` |
| `INSTELLA_SIGNING_KEY` | `--signing-key` (PEM text or a file path) |
| `INSTELLA_SIGNING_KEY_PASSWORD` | The signing key's password |
| `INSTELLA_SIGN_COMMAND` | `--sign-command` |
| `INSTELLA_SIGNING_PUBLIC_KEY` | `--signing-public-key` |
| `INSTELLA_DIGEST_FILE`, `INSTELLA_MESSAGE_FILE` | Set by the CLI for the sign command |
