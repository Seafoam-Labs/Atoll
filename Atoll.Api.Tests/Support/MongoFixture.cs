using Testcontainers.MongoDb;
using Xunit;

// Root namespace (not Support) because the Mongo tests span Packages/, Security/, Catalog/, and Endpoints/
// and reach this fixture unqualified.
// ReSharper disable once CheckNamespace
#pragma warning disable IDE0130 // The namespace is the root by design, for the reason above.
namespace Atoll.Api.Tests;
#pragma warning restore IDE0130

public sealed class MongoFixture : IAsyncLifetime
{
    private static MongoDbContainer? Container { get; set; }

    public static string? UnavailableReason { get; private set; }

    public static bool IsAvailable => Container is not null;

    public static string ConnectionString =>
        Container?.GetConnectionString() ?? throw new InvalidOperationException("Mongo container is unavailable.");

    public async ValueTask InitializeAsync()
    {
        try
        {
            Container = new MongoDbBuilder("mongo:8.3.11")
                .WithEnvironment("GLIBC_TUNABLES", "glibc.pthread.rseq=1") // https://jira.mongodb.org/browse/SERVER-121912
                .Build();

            // An assembly fixture starts outside any test, so there is no TestContext token to
            // forward; the start is not cancellable by design.
            await Container.StartAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Container = null;
            UnavailableReason = ex.Message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Container is not null)
            await Container.DisposeAsync();
    }
}