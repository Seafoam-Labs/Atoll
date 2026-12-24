using MongoDB.Driver;
using TUnit.Core.Interfaces;
using Testcontainers.MongoDb;

// Root namespace (not Support) because the Mongo tests span Packages/, Security/, Catalog/, and Endpoints/
// and reach this fixture unqualified.
// ReSharper disable once CheckNamespace
#pragma warning disable IDE0130 // The namespace is the root by design, for the reason above.
namespace Atoll.Api.Tests;
#pragma warning restore IDE0130

public sealed class MongoFixture : IAsyncInitializer, IAsyncDisposable
{
    private MongoDbContainer? _container;
    private MongoClient? _client;

    public string? UnavailableReason { get; private set; }

    public bool IsAvailable => _container is not null && _client is not null;

    public string ConnectionString =>
        _container?.GetConnectionString() ?? throw new InvalidOperationException("Mongo container is unavailable.");

    public IMongoClient Client =>
        _client ?? throw new InvalidOperationException("Mongo container is unavailable.");

    public async Task InitializeAsync()
    {
        try
        {
            _container = new MongoDbBuilder("mongo:8.3.11")
                .WithEnvironment("GLIBC_TUNABLES", "glibc.pthread.rseq=1") // https://jira.mongodb.org/browse/SERVER-121912
                .Build();

            // The fixture starts before any test body, and the start is not cancellable by design.
            await _container.StartAsync(CancellationToken.None);
            _client = new MongoClient(_container.GetConnectionString());
        }
        catch (Exception ex)
        {
            _client?.Dispose();
            _client = null;
            if (_container is not null)
            {
                try
                {
                    await _container.DisposeAsync();
                }
                catch
                {
                    // Preserve the startup failure as the unavailable reason.
                }
            }

            _container = null;
            UnavailableReason = ex.Message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        _client = null;
        if (_container is not null)
        {
            await _container.DisposeAsync();
            _container = null;
        }
    }
}
