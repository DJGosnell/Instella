using Instella.Core.Platform;
using Instella.Core.Platform.Windows;
using Microsoft.Win32;

using TUnit.Core.Enums;

namespace Instella.Core.Tests;

public class PathListEditorTests
{
    [Test]
    public async Task AddThenRemove_KeepsUnexpandedEntriesVerbatim()
    {
        const string original = @"%JAVA_HOME%\bin;%SystemRoot%\system32;C:\Tools";
        var added = PathListEditor.Add(original, @"C:\Users\a\AppData\Local\Programs\QuickNotes");
        await Assert.That(added).IsEqualTo(original + @";C:\Users\a\AppData\Local\Programs\QuickNotes");

        var removed = PathListEditor.Remove(added!, @"C:\Users\a\AppData\Local\Programs\QuickNotes\");
        await Assert.That(removed).IsEqualTo(original);
    }

    [Test]
    public async Task Add_IsIdempotentAndCaseInsensitive()
    {
        await Assert.That(PathListEditor.Add(@"C:\Tools\;D:\x", @"c:\tools")).IsNull();
    }

    [Test]
    public async Task Remove_MatchesWholeEntriesOnly()
    {
        // Substring matching would strip C:\App from C:\AppData\bin as well.
        const string path = @"C:\AppData\bin;C:\App;C:\App\sub";
        await Assert.That(PathListEditor.Remove(path, @"C:\App")).IsEqualTo(@"C:\AppData\bin;C:\App\sub");
    }

    [Test]
    public async Task Remove_AbsentEntry_ReportsNoChange()
    {
        await Assert.That(PathListEditor.Remove(@"C:\a;C:\b", @"C:\c")).IsNull();
    }
}

[RunOn(OS.Windows)]
[NotInParallel("Registry")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class WindowsPlatformServicesTests
{
    [Test]
    [Arguments(@"C:\App\QuickNotes.exe", @"C:\App", true)]
    [Arguments(@"C:\App\sub\tool.exe", @"C:\App\", true)]
    [Arguments(@"C:\AppData\evil.exe", @"C:\App", false)]
    [Arguments(@"C:\Apps.exe", @"C:\App", false)]
    public async Task IsUnderDirectory_RequiresSeparatorBoundary(string path, string dir, bool expected)
    {
        await Assert.That(WindowsPlatformServices.IsUnderDirectory(path, dir)).IsEqualTo(expected);
    }

    private RegistryKey _root = null!;
    private string _rootPath = null!;

    [Before(Test)]
    public void SetUp()
    {
        _rootPath = $@"Software\InstellaTests\{Guid.NewGuid():N}";
        _root = Registry.CurrentUser.CreateSubKey(_rootPath);
    }

    [After(Test)]
    public void TearDown()
    {
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_rootPath, throwOnMissingSubKey: false);
    }

    private static FileAssociationInfo Info(string appId) =>
        new(".qnote", "QuickNotes note", appId, @"C:\App\QuickNotes.exe", IconPath: null);

    [Test]
    public async Task Association_WeCreated_IsDeletedOnUnregister()
    {
        WindowsPlatformServices.RegisterFileAssociation(_root, Info("com.example.quicknotes"));
        using (var ext = _root.OpenSubKey(@"Software\Classes\.qnote"))
        {
            await Assert.That(ext!.GetValue(null)).IsEqualTo("com.example.quicknotes.qnote");
            await Assert.That(ext.GetValue(WindowsPlatformServices.OwnerValueName)).IsEqualTo("com.example.quicknotes");
        }

        WindowsPlatformServices.UnregisterFileAssociation(_root, ".qnote", "com.example.quicknotes");
        await Assert.That(_root.OpenSubKey(@"Software\Classes\.qnote")).IsNull();
        await Assert.That(_root.OpenSubKey(@"Software\Classes\com.example.quicknotes.qnote")).IsNull();
    }

    [Test]
    public async Task Association_OnSomeoneElsesKey_RestoresTheirDefault()
    {
        using (var ext = _root.CreateSubKey(@"Software\Classes\.qnote"))
        {
            ext.SetValue(null, "Other.App.qnote");
            ext.SetValue("Content Type", "text/plain");
        }

        WindowsPlatformServices.RegisterFileAssociation(_root, Info("com.example.quicknotes"));
        WindowsPlatformServices.UnregisterFileAssociation(_root, ".qnote", "com.example.quicknotes");

        using var after = _root.OpenSubKey(@"Software\Classes\.qnote");
        await Assert.That(after).IsNotNull().Because("a key we did not create must survive uninstall");
        await Assert.That(after!.GetValue(null)).IsEqualTo("Other.App.qnote");
        await Assert.That(after.GetValue("Content Type")).IsEqualTo("text/plain");
        await Assert.That(after.GetValue(WindowsPlatformServices.PreviousDefaultValueName)).IsNull();
        using var openWith = after.OpenSubKey("OpenWithProgids");
        await Assert.That(openWith?.GetValueNames() ?? []).DoesNotContain("com.example.quicknotes.qnote");
    }

    [Test]
    public async Task Association_OtherAppsUnregister_DoesNotTouchOurKey()
    {
        WindowsPlatformServices.RegisterFileAssociation(_root, Info("com.example.quicknotes"));
        WindowsPlatformServices.UnregisterFileAssociation(_root, ".qnote", "com.other.app");

        using var ext = _root.OpenSubKey(@"Software\Classes\.qnote");
        await Assert.That(ext!.GetValue(null)).IsEqualTo("com.example.quicknotes.qnote");
    }
}

[RunOn(OS.Windows)]
public class ShortcutIconTests
{
    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task AnIconThatIsNotOnDiskYet_IsUsed_NotTheExe()
    {
        // On a first install the shortcut is made while app.ico is still staged, so an
        // existence check would fall back to the exe icon.
        var icon = System.IO.Path.Combine(System.IO.Path.GetTempPath(), System.Guid.NewGuid().ToString("N"), ".instella", "app.ico");

        await Assert.That(WindowsShortcutCreator.IconLocationFor(icon, @"C:\Apps\QN\QuickNotes.exe")).IsEqualTo(icon);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments(@"..\..\Assets\icon.ico")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task NoIcon_OrABuildMachinePath_UsesTheExe(string? icon)
    {
        await Assert.That(WindowsShortcutCreator.IconLocationFor(icon, @"C:\Apps\QN\QuickNotes.exe")).IsEqualTo(@"C:\Apps\QN\QuickNotes.exe");
    }
}
