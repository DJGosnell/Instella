using System.Reflection;

namespace Instella.E2E.Tests;

/// <summary>
/// The one test a default <c>dotnet test</c> runs here: every other test in this assembly must be
/// <see cref="ExplicitAttribute"/> (on the test or its class), so a plain run never installs
/// software into the user profile or starts Docker. It also gives the default run a test to report.
/// </summary>
public sealed class ExplicitGuardTests
{
    [Test]
    public async Task EveryOtherTest_IsExplicit()
    {
        // Every TUnit test carries [Test], data-driven ones included.
        var notExplicit = typeof(ExplicitGuardTests).Assembly.GetTypes()
            .Where(t => t != typeof(ExplicitGuardTests) && t.GetCustomAttribute<ExplicitAttribute>(inherit: true) is null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Where(m => m.GetCustomAttributes(inherit: true).Any(a => a is TestAttribute))
                .Where(m => m.GetCustomAttribute<ExplicitAttribute>(inherit: true) is null)
                .Select(m => $"{t.FullName}.{m.Name}"))
            .ToArray();

        await Assert.That(notExplicit).IsEmpty()
            .Because("E2E and Docker tests touch the machine; mark them [Explicit] and run them through verify.ps1");
    }
}
