# In-App Updates (Instella.Sdk)

`Instella.Sdk` is the package your **app** references (not the installer, which is described in
[The Installer Builder](builder.md)). With it the app reads its
installation details, checks the server for an update, hands over to the installed updater, notices the
first start after an update, and recovers from an interrupted update. Its upgrade-program API is
described in [Upgrading the App's Data](../app-upgrade.md).

```xml
<PackageReference Include="Instella.Sdk" Version="..." />
```

Everything is on the static `InstellaClient` class. The update types (`UpdateCheckResult`, `UpdateInfo`,
`UpdateCheckStatus`) are in `Instella.Core.Update`.

## Installed or not

The SDK finds the installation from the app's own folder: it looks for the installed manifest in
`AppContext.BaseDirectory` and up to three parent folders. An app started from the IDE or a build folder
is not installed, and that is a normal state, not an error.

```csharp
if (InstellaClient.TryGetCurrentInfo(out var info))
    Console.WriteLine($"{info!.AppName} {info.Version} on {info.Channel}, installed in {info.InstallRoot}");
```

`InstellaInfo` has `AppName`, `AppId`, `Version`, `InstallRoot`, `Channel`, `Architecture`, `IsPerUser`
and `ServerUrl`. `GetCurrentInfo()` returns the same and throws `InstellaNotInstalledException` when the
app is not installed.

## At startup

Two checks belong at the very start of `Main`, before any window opens:

```csharp
if (InstellaClient.GetInstallationHealth() == InstallationHealth.InterruptedUpdate)
{
    var exitCode = await InstellaClient.StartRecoveryAsync();
    return exitCode == 0 ? 0 : 1;               // exit: this process's files may be among those repaired
}

if (InstellaClient.PostUpdate is { } update)    // the first start after an update, once per user
    MigrateSettings(update.FromVersion);
```

**Interrupted updates.** A crash or power loss in the middle of an update can leave files from two
versions. The update journal records it, and `GetInstallationHealth()` returns `InterruptedUpdate`.
`StartRecoveryAsync()` runs `instella --recover --path {install root} --silent`, waits for it and returns
its exit code: 0 recovered, 51 the user declined the UAC prompt (machine-wide installation), 23 the journal
could not be read. The recovery can show a UAC prompt even though it is silent; the app started it, so a
user is there to answer.

**After an update.** `PostUpdate` is non-null on the first start after an update, once per user. It holds
`FromVersion`, `ToVersion`, `Channel`, `CompletedAt` and `Arguments` (the `AdditionalArgs` the app
passed when it started the update; the updater restarts the app without them). `IsPostUpdate`,
`PreviousVersion` and `PostUpdateArguments` are shortcuts to the same data. The value is read once from
the newest update marker for this app that is at most 30 days old; which update a user has seen is kept in
`%LOCALAPPDATA%\Instella\{appId}\last-post-update`. A user who first starts the app within 30 days of an
update also sees it once. Per-user data migrations go here; data that must change with the files, for
every user and before the app runs, belongs in an [app upgrade program](../app-upgrade.md).

## Checking for an update

```csharp
var result = await InstellaClient.CheckForUpdateAsync(ct);
switch (result.Status)
{
    case UpdateCheckStatus.UpdateAvailable when result.Update is { } update:
        if (await AskUserAsync(update))                     // version, changelog, download size
            await InstellaClient.LaunchUpdaterAndExitAsync(update, ct: ct);
        break;
    case UpdateCheckStatus.UpToDate:
        break;
    case UpdateCheckStatus.NotInstalled:                   // started from the IDE or a build folder
        break;
    case UpdateCheckStatus.Failed:
        Log($"Update check failed: {result.Error}");
        break;
}
```

`CheckForUpdateAsync` never throws for network or server errors: they come back as `Failed` with an
`Error` message. Only cancellation throws. An update is reported only when its signed release verifies
against the publisher keys the installation trusts (see the [security model](../security-model.md)).

`CheckForUpdateAsync(channel, ct)` checks another channel; `null` means the installation's own channel.

`UpdateInfo` describes the update for the question to the user: `Version`, `Changelog` (markdown),
`FullSize`, `PatchAvailable`, `PatchSize`, `PatchSha256`, `Mandatory` and `Channel`. Ask before
updating: the update closes the app. The sample app's `UpdateDialog` (`samples/SampleApp`) is one way.

### Private packages

A package that needs a download token uses the token stored at install time. To check with another token,
set `InstellaClient.DownloadTokenOverride` before `CheckForUpdateAsync`. It affects only the SDK's check:
the updater always uses the token stored at install time, so that token needs access to the update too. A
token the server refuses looks like "no update"; the server's security log names the token's prefix.

## Starting the update

`LaunchUpdaterAndExitAsync(update, options)` starts the installed updater (`instella` / `instella.exe` in
the install root) with `--update`, then calls `Environment.Exit(0)`. The updater waits for the app's
process to end, replaces the files (or applies a patch), shows the result and restarts the app.

`StartUpdaterAsync(update, options)` only starts the updater and returns its process id in
`UpdaterStartResult`; the app then shuts down by itself, promptly (saving documents, closing
connections). The cancellation token is observed only before the start.

`UpdateOptions`:

| Property | Default | Meaning |
|---|---|---|
| `AllowForceClose` | `true` | Close app processes that are still running after the graceful timeout |
| `GracefulCloseTimeout` | 30 s | How long to wait for the app to exit by itself |
| `AdditionalArgs` | `null` | Arguments for the restarted app, returned by `PostUpdate.Arguments` |
| `RestartAfterUpdate` | `true` | Start the app again after the update |
| `RestartCountdown` | 5 s | Countdown shown before the restart |
| `Silent` | `false` | No updater window |
| `PreferPatch` | `true` | Download a patch when the server has one for this version |

```csharp
await InstellaClient.LaunchUpdaterAndExitAsync(update, new UpdateOptions
{
    GracefulCloseTimeout = TimeSpan.FromSeconds(10),
    AdditionalArgs = ["--show-whats-new"],
});
```

The SDK does not change the app's DLL search policy.

## Windows services

Inside one of the installation's Windows services, `StartUpdaterAsync` and `LaunchUpdaterAndExitAsync`
throw `InvalidOperationException`: the service manager would treat the exit as a crash, and session 0 has
nobody to answer a window or UAC prompt. A service updates itself with
`StartServiceUpdateAsync(update)`, which returns at once and never exits the process; the result's
`IsStarted` and `RefusalReason` say whether the updater started. `IsRunningAsServiceAsync()` tells code
shared between a desktop and a service build which call to make. The rules, the accounts that can update
and an example worker are in [Updating a service](../windows-services.md#updating-a-service).

## Testing an app that uses the SDK

The SDK reads the real installation, so in tests and in the IDE `CheckForUpdateAsync` returns
`NotInstalled` and `PostUpdate` is `null`. Keep the update decision (ask, start, ignore) in your own code
behind the `UpdateCheckResult` it receives; `UpdateCheckResult.Available(update)`, `NoUpdate()`,
`NotInstalled(reason)` and `Failed(error)` create results for those tests. An app upgrade program is
tested as described in [Upgrading the App's Data](../app-upgrade.md#testing).

## Reference

- <xref:Instella.Sdk.InstellaClient>
- <xref:Instella.Sdk.UpdateOptions>
- <xref:Instella.Core.Update.UpdateCheckResult>
- <xref:Instella.Core.Update.UpdateInfo>
