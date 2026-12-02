# External files

An app can ship files the installer downloads from outside Instella and places outside the install
folder, for example a model of several GB under `%LOCALAPPDATA%`. Each app version declares its
external files in `instella-external.json` at the root of its files. The declaration is a release file,
so it is signed with the app's other files, and both the installer and the in-app updater read it from
the version being installed.

> Status: the declaration, its generation, the install step, the in-app updater, the installed-manifest record
> and uninstall are in place.

## The declaration: `instella-external.json`

```json
{
  "contractVersion": 1,
  "files": [
    {
      "name": "Example LLM",
      "url": "https://downloads.example.com/llm.gguf",
      "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
      "size": 5000000000,
      "folder": "LocalAppData",
      "path": "ExampleCorp/models/llm.gguf",
      "shared": false
    }
  ]
}
```

| Field | Required | Meaning |
|---|---|---|
| `contractVersion` | yes | The format version: `1`. |
| `files` | yes | The external files; may be empty. |
| `files[].url` | yes | Where the file is downloaded from. Absolute `https`, or `http` only to a loopback host (`localhost`, `127.0.0.1`, `[::1]`). No credentials in the URL. |
| `files[].sha256` | yes | The file's SHA-256, 64 hex characters (either case; stored in lower case). |
| `files[].size` | yes | The file's size in bytes, greater than zero. |
| `files[].folder` | yes | The known folder the path is under: `LocalAppData`, `RoamingAppData` or `ProgramData`, spelled exactly so. |
| `files[].path` | yes | The file under that folder: relative, `/` or `\` separators, at least one folder before the file name (so the file has its own folder), and the rules of every other relative path in Instella: no `.` or `..` segments, no `:`, no control characters, no reserved device names (`CON`, `NUL`, `COM1`, ...), no segment ending in `.` or a space. |
| `files[].name` | no | The name shown while the file is downloaded. Default: the path's file name. |
| `files[].shared` | no | `true` when other apps may use the file: it is kept when a later version no longer lists it. Default `false`. |

The JSON is camelCase. Comments and trailing commas are allowed, and unknown fields are ignored.

An entry is identified by its `folder` and `path`, compared without case. A declaration that names the
same folder and path twice is refused.

### Reader rules

The reader (`ExternalFilesDeclarations` in Instella.Core, internal) returns one of three results:

- **Absent**: there is no `instella-external.json`. The app has no external files.
- **Valid**: every rule above holds.
- **Refused**: anything else, with a message that names the file, the entry (`files[1] ('ExampleCorp/models/llm.gguf')`) and the field. A missing `contractVersion`, one below 1, or one above the reader's version is refused; the message for a newer version ends "Install the latest installer of the app". A refused declaration is never skipped: an installer that cannot honour it fails rather than start the app without its files.

## Generating it with Instella.Sdk

In the app's project (the one whose publish output is the release), add one `InstellaExternalFile` item per
file. The `Include` is the path under the folder:

```xml
<ItemGroup>
  <InstellaExternalFile Include="ExampleCorp/models/llm.gguf"
                        Folder="LocalAppData"
                        Url="https://downloads.example.com/llm.gguf"
                        Sha256="0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
                        Size="5000000000"
                        Name="Example LLM"
                        Shared="false" />
</ItemGroup>
```

The build writes `instella-external.json` (contract version 1) to `obj/` and copies it to the root of the
output and publish folders. `Folder` is matched without case and written in its canonical spelling;
`Sha256` is written in lower case; `Name` and `Shared` are optional. MSBuild reads `%XX` in metadata as an
escaped character, so write `%25` for a literal `%` in a `Url`.

Bad metadata fails the build. Every bad item is reported, each with the item it names:

| Code | Problem |
|---|---|
| INSTELLA0305 | `Url`, `Sha256`, `Size` or `Folder` is missing. |
| INSTELLA0306 | `Url` is not absolute `https` (or `http` to a loopback host), or carries credentials. |
| INSTELLA0307 | `Sha256` is not 64 hex characters. |
| INSTELLA0308 | `Size` is not a whole number of bytes greater than zero. |
| INSTELLA0309 | `Folder` is not `LocalAppData`, `RoamingAppData` or `ProgramData`. |
| INSTELLA0310 | The `Include` path is not a safe relative path, or has no folder before the file name. |
| INSTELLA0311 | `Shared` is not `true` or `false`. |
| INSTELLA0312 | Two items name the same folder and path (compared without case, `\` and `/` alike). |
| INSTELLA0313 | The project has items and also copies its own `instella-external.json` to the output. |

Without items, a hand-written `instella-external.json` copied to the output root ships as it is. A file
put into the publish folder by a custom step after the build is not detected.

## The installed manifest record

`.instella-manifest.json` has an optional `externalFiles` list (`ManifestExternalFile` in Instella.Core):

```json
"externalFiles": [
  { "name": "Example LLM", "folder": "LocalAppData", "path": "ExampleCorp/models/llm.gguf",
    "sha256": "0123…cdef", "size": 5000000000, "shared": false }
]
```

The field is additive: `manifestVersion` stays 4, it is absent when an installation has no external files,
and a stub that does not know it keeps it as an unknown field when it rewrites the manifest
([compatibility.md](compatibility.md)).

## At install time

The installer runs the step `external-files` right after it extracts the app's files, before anything is
registered and before the install commits. For each declared file it:

1. Resolves the folder for the install's scope. A machine-wide install refuses `LocalAppData` and
   `RoamingAppData` ("... is a per-user folder and this is a machine-wide install ..."). The folder that
   holds the file must pass the same safety rules as install migrations: not the install folder, inside it
   or above it; not a protected folder or a known folder's root (or a shared one such as
   `LocalAppData/Microsoft`); no symbolic link or junction on the way; not a folder that holds, is inside or
   contains an Instella installation. Every file is checked before anything is downloaded.
2. Skips the file when it is already right: on an upgrade, when the installed record names the same folder,
   path and SHA-256 and the file on disk has the recorded size; on a repair, only after hashing the file again.
   A file with the declared size but no matching record is hashed and kept when it matches.
3. Downloads it to `{file}.instella-partial` in the same folder, with a plain HTTP client (never the update
   server's token), no overall time limit, and a failure when no data arrives for 2 minutes. The download is
   cut off past the declared size, hashed while it is written and flushed to disk. A size or hash mismatch
   fails the install and deletes the partial file: nothing is ever under the final name until it matches.
4. Swaps it in: the previous file (if any) is renamed to `{file}.instella-old`, then the partial file to the
   final name.

Before the first change the step writes a journal to `.instella/external-files/journal.json` in the install
folder. If the install fails or is cancelled, every previous file is put back byte for byte and the folders
the step created are removed. When the install completes, the `.instella-old` copies are deleted, and so is
every file the previous version recorded that this version no longer declares, unless it is `shared`; its
empty parent folders are removed up to, not including, the known folder. Either way the file leaves the
record.

If the installer is killed between the swap and the end of the install, the next Instella run on the
installation (an installer, the updater, uninstall, `--recover` or the manage window) reads the journal: when
the installed manifest shows the run completed, the new files stay and the old copies are deleted; otherwise the
previous files are put back.

Any failure (a refused declaration, a refused folder, a download, size or hash problem, a file that cannot be
written) fails the install with exit code 10 and a message naming the file, and the install is rolled back.

The wizard shows the step as "Downloading {name}… (x MB of y MB)". `--preview` lists the step and downloads
nothing.

## In an in-app update

The updater (the installed stub) reads `instella-external.json` of the version it updates to, never the copy in the
install folder. It takes the file from the release and checks its size and SHA-256 against the release's signed
entry before anything is downloaded (with `AllowUnsignedUpdates`, from the full build like every other file). A
declaration this updater cannot read, such as a newer `contractVersion`, fails the update with exit code 20 and
the reader's message ("... Install the latest installer of the app"); nothing is downloaded or changed.

Then, for each declared file:

1. The same folder rules as at install time, for the scope the app was installed in. Every file is checked first.
2. The same skip rules: an update skips a file whose record names the same folder, path and SHA-256 and whose file
   on disk has the recorded size; `--repair` hashes each file again and downloads it only on a mismatch, including a
   file that was deleted.
3. The download goes to `{file}.instella-partial` **while the app is still running**, so a long download does not
   keep the app closed. The update window shows "Downloading {name}… (x MB of y MB)" with a progress bar, and the
   log has one line per file: skipped, downloaded with its size, or failed with the reason.
4. After the app is closed and the update's files are staged, before the update commits, the file is swapped in
   (the previous one to `{file}.instella-old`).

The journal is the install step's (`.instella/external-files/journal.json`), written before the first download.

| What happens | Exit code | External files |
|---|---|---|
| A download fails in transit (connection, server error, nothing received for 2 minutes) | 21 | unchanged; partial files deleted |
| A download has the wrong size or SHA-256, or a file cannot be written | 20 | unchanged; partial files deleted |
| Cancel in the update window before the commit | 1 | unchanged; partial files deleted |
| The commit fails and is rolled back | 22 | the previous files are put back byte for byte |
| The app's upgrade program fails after the held commit | 25 | the previous files are put back byte for byte |
| A service of the new version will not start | 26 | the previous files are put back byte for byte |
| The update completes | 0 | the `.instella-old` copies are deleted, and so is every recorded file the new version no longer declares (or every recorded file, when the release has no `instella-external.json`), unless it is `shared`. A file that cannot be deleted is a warning in the log, not a failed update. |

The refreshed installed manifest records what the target version declares in `externalFiles` (nothing when it
declares nothing), on update and repair alike; a dropped file leaves the record whether or not it was deleted.

A crash between the swap and the end of the update is handled by the next updater, installer or `--recover` run,
as at install time: the previous files come back when the update did not commit, and the new files stay (with the
previous copies deleted) when it did.

## At uninstall

Uninstall first finishes or reverses an interrupted swap (the journal above), so it acts on the files that
are actually in place. Each recorded file is then resolved for the installation's scope with the same
safety rules as at install time; a per-user folder resolves for the user running the uninstall.

**Interactive (Windows).** When the installation records external files, the uninstall shows its one-page
window instead of the Yes/No message box: the heading "Uninstall {app}", the "Are you sure?" question, one
check box per file labelled with its name, size and resolved path, and the buttons Uninstall and Cancel.
A box starts checked exactly when the file is not `shared`. Cancel, or closing the window, exits 1 with
nothing changed; Uninstall removes exactly the checked files. The same window carries the
`WithUninstallDataChoice` box when the app offers it. The manage window's Uninstall shows the same page.
An installation without external files (or with an empty list) and no data choice keeps the message box.
For a machine-wide installation the page is shown only by the elevated copy.

**Silent.** Files that are not `shared` are removed and shared ones are kept, unless:

| Flag | Effect |
|---|---|
| `--keep-external-files` | Keep every external file. |
| `--remove-external-files` | Remove every external file, shared ones too. |

Both together exit 40 before anything changes; either one with a mode other than `--uninstall` exits 40 too.
They are ignored, with a log line, when the installation records no external files. Interactively they set
the boxes' starting state.

**Removal.** It runs after the app's own files and integrations are deleted. For each chosen file it deletes
the recorded file at `{known folder}/{path}`, any leftover `{path}.instella-partial` or `{path}.instella-old`,
then the empty folders above it up to, not including, the known folder. Nothing else is deleted and nothing
outside the install folder is ever deleted recursively. A file that is not there is skipped (logged at Info).
A file that cannot be deleted (in use, access denied) or that the safety rules refuse is a logged warning and,
on an interactive run, is listed in a notice at the end of the uninstall. It does not change the exit code
and is not handed to the `--cleanup` run, which only ever deletes inside the install folder.

### Testing

`InstellaTestHarness` never touches the network. Answer each URL with `AnswerDownload(url,
DownloadAnswer.Bytes(...))`, `DownloadAnswer.Fail("...")` or `DownloadAnswer.Stall()` (failed after
`DownloadStallTimeout`, 200 ms by default); a download without an answer fails the install. `Downloads` lists
the URLs requested. Harnesses that install and then upgrade on one file system share their known folders with
`Builder.WithKnownFoldersAt(root)`.

## Known limit

The stub in an install folder is never replaced by an in-app update. An installation whose stub predates
external files does not act on `instella-external.json`: it gains the feature only when an installer of a
version that has it runs on the installation (an upgrade or repair).
