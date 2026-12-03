using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using Instella.Core.Platform.Windows;
using TUnit.Core.Enums;

namespace Instella.Installer.Runtime.Tests.Platform;

/// <summary>
/// The real <c>WinVerifyTrust</c> path of the handoff signer check: struct layout and the
/// WTHelper plumbing. Run by <c>verify.ps1 -Stage Signing</c>, which creates two throwaway
/// code-signing certificates and passes signtool and their thumbprints in the environment.
/// </summary>
[Category("Signing")]
[RunOn(OS.Windows)]
[SupportedOSPlatform("windows")]
public class AuthenticodeTests
{
    private string _dir = null!;

    [Before(Test)]
    public void SetUp() => _dir = Directory.CreateTempSubdirectory("instella-authenticode-").FullName;

    [After(Test)]
    public void TearDown() => Directory.Delete(_dir, recursive: true);

    [Test]
    public async Task SubjectsOfSignedFiles_MatchPerCertificate()
    {
        var signtool = Environment.GetEnvironmentVariable("INSTELLA_SIGNTOOL");
        var certA = Environment.GetEnvironmentVariable("INSTELLA_SIGN_CERT_A");
        var certB = Environment.GetEnvironmentVariable("INSTELLA_SIGN_CERT_B");
        Skip.Unless(!string.IsNullOrEmpty(signtool), "run through verify.ps1 -Stage Signing");
        Skip.Unless(!string.IsNullOrEmpty(certA), "INSTELLA_SIGN_CERT_A is not set");
        Skip.Unless(!string.IsNullOrEmpty(certB), "INSTELLA_SIGN_CERT_B is not set");

        var first = await Signed("first.exe", certA!, signtool!);
        var second = await Signed("second.exe", certA!, signtool!);
        var other = await Signed("other.exe", certB!, signtool!);
        var unsigned = Copy("unsigned.exe");

        var a1 = Authenticode.Instance.Read(first);
        var a2 = Authenticode.Instance.Read(second);
        var b = Authenticode.Instance.Read(other);
        var none = Authenticode.Instance.Read(unsigned);

        await Assert.That(a1.SignerSubject).Contains("CN=Instella verify");
        await Assert.That(a2.SignerSubject).IsEqualTo(a1.SignerSubject);
        await Assert.That(b.SignerSubject).IsNotNull().And.IsNotEqualTo(a1.SignerSubject);
        await Assert.That(none.SignerSubject).IsNull();
        await Assert.That(none.IsValid).IsFalse();
        // Throwaway certificates are not trusted roots: the signature is read, but not valid.
        await Assert.That(a1.IsValid).IsFalse().Because($"status 0x{a1.Status:X8}");
    }

    private string Copy(string name)
    {
        var path = Path.Combine(_dir, name);
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "where.exe"), path);
        return path;
    }

    private async Task<string> Signed(string name, string thumbprint, string signtool)
    {
        var path = Copy(name);
        using var sign = Process.Start(new ProcessStartInfo(signtool)
        {
            ArgumentList = { "sign", "/fd", "SHA256", "/sha1", thumbprint, path },
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        var output = sign.StandardOutput.ReadToEnd() + sign.StandardError.ReadToEnd();
        sign.WaitForExit();
        await Assert.That(sign.ExitCode).IsZero().Because(output);
        return path;
    }
}
