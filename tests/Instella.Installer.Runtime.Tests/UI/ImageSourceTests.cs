using System;
using System.Reflection;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.UI;

public sealed class ImageSourceTests
{
    [Test]
    public async Task FromFile_storesPath()
    {
        var source = ImageSource.FromFile("C:/assets/logo.png");
        await Assert.That(source).IsAssignableTo<FileImageSource>();
        await Assert.That(((FileImageSource)source).Path).IsEqualTo("C:/assets/logo.png");
    }

    [Test]
    public void FromFile_rejectsEmpty()
    {
        Assert.ThrowsExactly<ArgumentException>(() => ImageSource.FromFile(""));
    }

    [Test]
    public async Task FromResource_defaultsToCallingAssembly()
    {
        var source = ImageSource.FromResource("MyApp.Assets.icon.png");
        await Assert.That(source).IsAssignableTo<ResourceImageSource>();
        var resource = (ResourceImageSource)source;
        await Assert.That(resource.Name).IsEqualTo("MyApp.Assets.icon.png");
        await Assert.That(resource.Assembly).IsEqualTo(System.Reflection.Assembly.GetExecutingAssembly());
    }

    [Test]
    public async Task FromResource_respectsExplicitAssembly()
    {
        var runtimeAsm = typeof(ImageSource).Assembly;
        var source = ImageSource.FromResource("x.png", runtimeAsm);
        var resource = (ResourceImageSource)source;
        await Assert.That(resource.Assembly).IsSameReferenceAs(runtimeAsm);
    }

    [Test]
    public void FromResource_rejectsEmpty()
    {
        Assert.ThrowsExactly<ArgumentException>(() => ImageSource.FromResource(""));
    }

    [Test]
    public async Task FromBytes_storesBytes()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var source = ImageSource.FromBytes(bytes);
        await Assert.That(source).IsAssignableTo<BytesImageSource>();
        await Assert.That(((BytesImageSource)source).Bytes).IsSameReferenceAs(bytes);
    }

    [Test]
    public void FromBytes_rejectsNull()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => ImageSource.FromBytes(null!));
    }

    [Test]
    public async Task RecordEquality_sameFile_areEqual()
    {
        var a = ImageSource.FromFile("same.png");
        var b = ImageSource.FromFile("same.png");
        await Assert.That(a).IsEqualTo(b);
    }
}
