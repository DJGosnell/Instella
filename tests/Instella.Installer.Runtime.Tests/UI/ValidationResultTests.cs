using Instella.Installer.Runtime.Builders;

namespace Instella.Installer.Runtime.Tests.UI;

public sealed class ValidationResultTests
{
    [Test]
    public async Task Ok_isValid_noError()
    {
        await Assert.That(ValidationResult.Ok.IsValid).IsTrue();
        await Assert.That(ValidationResult.Ok.Error).IsNull();
    }

    [Test]
    public async Task Fail_carriesMessage()
    {
        var r = ValidationResult.Fail("install path is not writable");
        await Assert.That(r.IsValid).IsFalse();
        await Assert.That(r.Error).IsEqualTo("install path is not writable");
    }
}
