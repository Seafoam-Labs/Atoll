using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Support;

internal sealed class MongoApiTestFactory : WebApplicationFactory<Program>
{
    private readonly MongoFixture _fixture;

    public MongoApiTestFactory(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    public string Database { get; } = MongoRepositoryFactory.NewDatabaseName();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.UseConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Atoll:Mongo:ConnectionString"] = _fixture.ConnectionString,
                ["Atoll:Mongo:Database"] = Database,
                // These tests check Mongo storage mechanics, not security.
                ["Atoll:Security:Enabled"] = "false"
            })
            .Build());

        builder.ConfigureServices(services => { services.RemoveAll<IHostedService>(); });
    }

    public IPackageRepository CreatePackageRepository()
    {
        return MongoRepositoryFactory.CreatePackageRepository(
            _fixture,
            MongoRepositoryFactory.CreateClient(_fixture),
            Database);
    }
}
