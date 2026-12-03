using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pim.Infrastructure.Extensions;
using Xunit;

namespace Pim.UnitTests.Api;

public class AuthEndpointsValidationTests
{
    // Hangfire graceful degrade
    [Fact]
    public void AddPimInfrastructure_EmptyConnectionString_DoesNotThrow()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "",
                ["DataProtection:KeysPath"] = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pim-test-keys-" + System.Guid.NewGuid().ToString("N")),
            })
            .Build();
        var services = new ServiceCollection();
        var ex = Record.Exception(() => services.AddPimInfrastructure(config));
        Assert.Null(ex);
    }

    [Fact]
    public void AddPimInfrastructure_NullConnectionString_DoesNotThrow()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataProtection:KeysPath"] = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pim-test-keys-" + System.Guid.NewGuid().ToString("N")),
            })
            .Build();
        var services = new ServiceCollection();
        var ex = Record.Exception(() => services.AddPimInfrastructure(config));
        Assert.Null(ex);
    }

    [Fact]
    public void AddPimInfrastructure_DisableHangfire_DoesNotThrowEvenWithConn()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=pim;Username=pim;Password=pim",
                ["DisableHangfire"] = "true",
                ["DataProtection:KeysPath"] = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pim-test-keys-" + System.Guid.NewGuid().ToString("N")),
            })
            .Build();
        var services = new ServiceCollection();
        var ex = Record.Exception(() => services.AddPimInfrastructure(config));
        Assert.Null(ex);
    }
}
