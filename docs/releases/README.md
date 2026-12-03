# How to write release notes

Instella releases three components, each with its own notes: the packages (`packages/`), the
`instella-cli` tool (`cli/`) and the server image (`server/`). These rules are for everyone who
changes Instella, people and coding agents alike.

## Where notes go

| File | What it is |
|---|---|
| `<component>/unreleased.md` | Notes for the next release of that component. Add your bullet here. |
| `<component>/<version>.md` | The notes of a released (or about to be released) version, such as `cli/0.2.0.md`. |

- Every pull request with a user-visible change adds a bullet to the `unreleased.md` of each component
  it changes. A change to Instella.Core can need a bullet in more than one.
- Changes users cannot see (tests, refactoring, CI, internal docs) get no bullet.
- The documentation site lists every `unreleased.md` and `<version>.md` by itself: there is no menu
  or index to update when a file is added or renamed.
- The pull request that bumps a component's version in `Version.props` renames `unreleased.md` to
  `<version>.md` with `git mv`, sets its heading and summary, deletes empty sections and HTML comments,
  and adds a new `unreleased.md` from the template below.
- The release job publishes `<version>.md` word for word as the GitHub release page, titled with its
  first heading. It fails before anything is published when the file is missing, has no notes, or its
  heading is not `# <component title> <version>`.

## Format

```markdown
# Instella CLI 0.2.0

One to three sentences on what this release brings.

## Added

- ...

## Changed

## Fixed

## Breaking
```

- The heading is `# Instella packages <version>`, `# Instella CLI <version>` or
  `# Instella server <version>`. No dates: the tag records when it was released.
- Keep only the sections you need, in this order: **Added** (new things), **Changed** (things that work
  differently), **Fixed** (bugs that are gone), **Breaking** (what users must change or redo when they
  update, such as reinstalling or a new database).

## Style

The notes are for the people who use the component, not for the people who wrote the change. Each
release should be easy to read in a minute.

- One short bullet per user-visible change, in plain language: say what users can now do, or what is
  different for them. A pull request gets one bullet, or a few when it adds several separate things.
- Name things users type or see: builder methods, CLI commands and flags, settings, config keys, admin
  pages. Do not name internal classes, files, steps or tests.
- No commit hashes, pull request or issue numbers, test counts or implementation details.
- Start with what it does; a bold lead-in of a few words helps when the list is long.
- Link to a guide only with a full URL (the notes are shown on GitHub release pages, where relative
  links do not work), and only when users need it.

Good:

```markdown
- **Windows services.** Declare a service with `OnWindows(w => w.AddService(...))` and installs,
  updates and uninstalls stop and restart it, rolling back if it fails to start.
- `instella approve` shows a pending release and publishes it.
```

Not like this:

```markdown
- Added ServiceInstallStep and ServiceRegistrar (register-services/stop-services steps) with
  journaled rollback; new exit code 16 (InstallServiceFailed); 42 new tests (#87, 3f2c1ab).
```

## Template for unreleased.md

```markdown
# Instella CLI (unreleased)

<!--
Release notes for the next CLI release. Add one short, plain-language bullet per user-visible
change under the section that fits: docs/releases/README.md has the rules and an example.
When the version is bumped: git mv this file to <version>.md, change the heading to
"# Instella CLI <version>", write a one to three sentence summary, delete this comment and the empty
sections, and add a new unreleased.md (the template is in docs/releases/README.md).
-->

## Added

## Changed

## Fixed

## Breaking
```

Use `Instella packages` or `Instella server` in place of `Instella CLI` for the other components.

## Checks

- `./scripts/Get-ReleaseNotes.ps1 -Component <packages|cli|server>` prints the notes of the
  current version, or says why the release would fail.
- On every pull request, `scripts/Test-VersionBumps.ps1` warns when a component changed but its
  `unreleased.md` (or the notes of its pending version) did not, and when a pending version has no
  usable `<version>.md`. [docs/releasing.md](../releasing.md) describes the whole release flow.
