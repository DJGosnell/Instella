# External files

An app can ship files the installer downloads from outside Instella and places outside the install
folder, for example a model of several GB under `%LOCALAPPDATA%`. Each app version declares its
external files in `instella-external.json` at the root of its files. The declaration is a release file,
so it is signed with the app's other files, and both the installer and the in-app updater read it from
the version being installed.

> Status: this page describes the declaration format, its generation by Instella.Sdk, and the record in
> the installed manifest. The install step that downloads and places the files, and the updater and
> uninstall behaviour, are added by later changes (issues #10 to #12) and documented here when they land.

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

## Known limit

The stub in an install folder is never replaced by an in-app update. An installation whose stub predates
external files does not act on `instella-external.json`: it gains the feature only when an installer of a
version that has it runs on the installation (an upgrade or repair).
