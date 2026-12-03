using Instella.CLI.Templates;

namespace Instella.CLI.Tests;

public class ProjectTemplateTests
{
    [Test]
    public async Task ExtractAsync_ThePayloadReference_CarriesTheMetadataThatLetsItPublish()
    {
        // Without it a self-contained Release publish fails with NETSDK1150.
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            await ProjectTemplate.ExtractAsync(tempDir, new TemplateOptions { AppName = "TestApp" });
            var csproj = await File.ReadAllTextAsync(Path.Combine(tempDir, "TestApp.Installer", "TestApp.Installer.csproj"));
            await Assert.That(csproj).Contains("<OutputItemType>_InstellaPayloadAssembly</OutputItemType>");
            await Assert.That(csproj).Contains("<SkipGetTargetFrameworkProperties>true</SkipGetTargetFrameworkProperties>");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_WritesAGitignoreThatKeepsKeysOut()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            await ProjectTemplate.ExtractAsync(tempDir, new TemplateOptions { AppName = "TestApp" });
            var gitignore = await File.ReadAllTextAsync(Path.Combine(tempDir, "TestApp.Installer", ".gitignore"));
            await Assert.That(gitignore.Split('\n').Select(l => l.Trim())).Contains("*.pem");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_CreatesProjectDirectory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions { AppName = "TestApp" };
            await ProjectTemplate.ExtractAsync(tempDir, options);
            await Assert.That(Directory.Exists(Path.Combine(tempDir, "TestApp.Installer"))).IsTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_CreatesCsprojFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions
            {
                AppName = "TestApp",
                AppId = "com.test.app",
                ServerUrl = "https://test.example.com",
            };
            await ProjectTemplate.ExtractAsync(tempDir, options);

            var csprojPath = Path.Combine(tempDir, "TestApp.Installer", "TestApp.Installer.csproj");
            await Assert.That(File.Exists(csprojPath)).IsTrue();

            var content = await File.ReadAllTextAsync(csprojPath);
            await Assert.That(content).Contains("<AssemblyName>TestApp.Installer</AssemblyName>");
            await Assert.That(content).Contains("<OutputType>WinExe</OutputType>");
            await Assert.That(content).Contains("Instella.Installer.Runtime");
            await Assert.That(content).Contains("Instella.Installer.Build");
            await Assert.That(content).Contains("<InstellaPayload>true</InstellaPayload>");
            await Assert.That(content).Contains("<ReferenceOutputAssembly>false</ReferenceOutputAssembly>");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_CreatesProgramCs_withFluentBuilderCall()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions
            {
                AppName = "TestApp",
                AppId = "com.test.app",
                ServerUrl = "https://test.example.com",
            };
            await ProjectTemplate.ExtractAsync(tempDir, options);

            var programPath = Path.Combine(tempDir, "TestApp.Installer", "Program.cs");
            await Assert.That(File.Exists(programPath)).IsTrue();

            var content = await File.ReadAllTextAsync(programPath);
            await Assert.That(content).Contains("using Instella.Installer.Runtime.Builders;");
            await Assert.That(content).Contains("InstellaInstaller.Create()");
            await Assert.That(content).Contains(".WithApp(\"TestApp\", \"com.test.app\"");
            await Assert.That(content).Contains(".WithServer(\"https://test.example.com\")");
            await Assert.That(content).Contains(".Build()");
            await Assert.That(content).Contains(".RunAsync(args)");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_CreatesReadmeFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions { AppName = "TestApp" };
            await ProjectTemplate.ExtractAsync(tempDir, options);

            var readmePath = Path.Combine(tempDir, "TestApp.Installer", "README.md");
            await Assert.That(File.Exists(readmePath)).IsTrue();

            var content = await File.ReadAllTextAsync(readmePath);
            await Assert.That(content).Contains("# TestApp Installer");
            await Assert.That(content).Contains("dotnet publish");
            await Assert.That(content).Contains("dotnet run");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_omitsInstellaJsonFile()
    {
        // The manifest is emitted at build time via --emit-manifest, so init
        // writes no static instella.json.
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions { AppName = "TestApp" };
            await ProjectTemplate.ExtractAsync(tempDir, options);

            var manifestPath = Path.Combine(tempDir, "TestApp.Installer", "instella.json");
            await Assert.That(File.Exists(manifestPath)).IsFalse();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_GeneratesAppIdFromName_whenNotSupplied()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions { AppName = "My Cool App" };
            await ProjectTemplate.ExtractAsync(tempDir, options);

            var programPath = Path.Combine(tempDir, "MyCoolApp.Installer", "Program.cs");
            var content = await File.ReadAllTextAsync(programPath);
            await Assert.That(content).Contains("com.example.my-cool-app");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_SanitizesProjectNameWithSpaces()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions { AppName = "My App Name" };
            await ProjectTemplate.ExtractAsync(tempDir, options);
            await Assert.That(Directory.Exists(Path.Combine(tempDir, "MyAppName.Installer"))).IsTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_SanitizesProjectNameWithSpecialChars()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions { AppName = "My-App_Test123" };
            await ProjectTemplate.ExtractAsync(tempDir, options);
            await Assert.That(Directory.Exists(Path.Combine(tempDir, "MyApp_Test123.Installer"))).IsTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_UsesDefaultServerUrlPlaceholder_whenOmitted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions { AppName = "TestApp" };
            await ProjectTemplate.ExtractAsync(tempDir, options);

            var programPath = Path.Combine(tempDir, "TestApp.Installer", "Program.cs");
            var content = await File.ReadAllTextAsync(programPath);
            await Assert.That(content).Contains("https://updates.example.com");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_EscapesXmlCharactersInCsproj()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions { AppName = "Test<App>Name" };
            await ProjectTemplate.ExtractAsync(tempDir, options);

            var csprojPath = Path.Combine(tempDir, "TestAppName.Installer", "TestAppName.Installer.csproj");
            var content = await File.ReadAllTextAsync(csprojPath);
            // Name was sanitized before XML escaping — AssemblyName should not contain < or >.
            await Assert.That(content).DoesNotContain("<AssemblyName>Test<");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_CancellationTokenCancels()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions { AppName = "TestApp" };
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var ex = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await ProjectTemplate.ExtractAsync(tempDir, options, cts.Token));
            await Assert.That(ex).IsNotNull();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ExtractAsync_HonorsAppProjectPathOverride()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        try
        {
            var options = new TemplateOptions
            {
                AppName = "TestApp",
                AppProjectPath = @"..\src\MyApp\MyApp.csproj",
            };
            await ProjectTemplate.ExtractAsync(tempDir, options);

            var csprojPath = Path.Combine(tempDir, "TestApp.Installer", "TestApp.Installer.csproj");
            var content = await File.ReadAllTextAsync(csprojPath);
            await Assert.That(content).Contains(@"..\src\MyApp\MyApp.csproj");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
