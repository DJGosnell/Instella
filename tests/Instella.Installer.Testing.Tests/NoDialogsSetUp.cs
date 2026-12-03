using Instella.Installer.Runtime.Runners;

namespace Instella.Installer.Testing.Tests;

/// <summary>No test may open a real message box: nobody would close it and the run would hang.</summary>
public static class NoDialogsSetUp
{
    [Before(HookType.Assembly)]
    public static void DisableDialogs() => UserMessages.DialogsDisabled = true;
}
