using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Atoll.Api.Services.Packages.Persistence;

public sealed class MongoPackageRepository : IPackageRepository
{
    private readonly IMongoCollection<PackageDocument> _packages;
    private readonly IMongoCollection<PackageRevisionContentDocument> _revisions;

    public MongoPackageRepository(IMongoClient client, IOptions<AtollOptions> options)
    {
        var o = options.Value.Mongo;
        var db = client.GetDatabase(o.Database);
        _packages = db.GetCollection<PackageDocument>(o.Collections.Packages);
        _revisions = db.GetCollection<PackageRevisionContentDocument>(o.Collections.PackageRevisions);

        EnsureIndexes();
    }

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct = default)
    {
        // Sorting on the scanned key lets the planner pick the covered packageName_1 index scan
        // instead of the COLLSCAN the empty filter alone wins; callers are order-insensitive.
        return await _packages
            .Find(Builders<PackageDocument>.Filter.Empty)
            .SortBy(p => p.PackageName)
            .Project(p => p.PackageName)
            .ToListAsync(ct);
    }

    public Task<long> CountAsync(CancellationToken ct = default)
    {
        // An empty-filter count is answered from an index-only COUNT_SCAN instead of
        // streaming and deserializing every PackageName.
        return _packages.CountDocumentsAsync(
            Builders<PackageDocument>.Filter.Empty,
            cancellationToken: ct);
    }

    public async Task<IReadOnlyList<PackageIndexEntry>> ListIndexPageAsync(
        int skip,
        int take,
        CancellationToken ct = default)
    {
        return await _packages
            .Find(Builders<PackageDocument>.Filter.Empty)
            .SortBy(p => p.PackageName)
            .Skip(skip)
            .Limit(take)
            .Project(p => new PackageIndexEntry(
                p.PackageName, p.CreatedAt, p.UpdatedAt, p.HeadRevisionId,
                p.Revisions.Count))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<PackageIndexEntry>> ListIndexEntriesAsync(
        IReadOnlyCollection<string> names,
        CancellationToken ct = default)
    {
        if (names.Count == 0)
            return [];

        return await _packages
            .Find(Builders<PackageDocument>.Filter.In(p => p.PackageName, names))
            .Project(p => new PackageIndexEntry(
                p.PackageName, p.CreatedAt, p.UpdatedAt, p.HeadRevisionId,
                p.Revisions.Count))
            .ToListAsync(ct);
    }

    public async Task<bool> ExistsAsync(string packageName, CancellationToken ct = default)
    {
        var count = await _packages.CountDocumentsAsync(
            Builders<PackageDocument>.Filter.Eq(p => p.PackageName, packageName),
            new CountOptions { Limit = 1 },
            ct);
        return count > 0;
    }

    public async Task<PackageDocument?> GetHeadAsync(string packageName, CancellationToken ct = default)
    {
        return await _packages
            .Find(Builders<PackageDocument>.Filter.Eq(p => p.PackageName, packageName))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<string?> GetHeadRevisionIdAsync(string packageName, CancellationToken ct = default)
    {
        return await _packages
            .Find(Builders<PackageDocument>.Filter.Eq(p => p.PackageName, packageName))
            .Project(p => p.HeadRevisionId)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<PackageRevisionContentDocument?> GetRevisionAsync(
        string packageName,
        string revisionId,
        CancellationToken ct = default)
    {
        var id = PackageSchema.RevisionDocumentId(packageName, revisionId);
        return await _revisions
            .Find(Builders<PackageRevisionContentDocument>.Filter.Eq(r => r.Id, id))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<PackageVersion>> GetHistoryAsync(
        string packageName,
        CancellationToken ct = default)
    {
        var doc = await _packages
            .Find(Builders<PackageDocument>.Filter.Eq(p => p.PackageName, packageName))
            .FirstOrDefaultAsync(ct);

        if (doc is null)
            return [];

        return
        [
            .. doc.Revisions
                .Select(r => new PackageVersion(r.RevisionId, r.CreatedAt, r.Message, r.Author))
        ];
    }

    public async Task InsertSeedAsync(PackageDocument doc, PackageRevisionContentDocument revision, CancellationToken ct = default)
    {
        try
        {
            await _revisions.InsertOneAsync(revision, cancellationToken: ct);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new PackageConflictException(doc.PackageName);
        }

        try
        {
            await _packages.InsertOneAsync(doc, cancellationToken: ct);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            await _revisions.DeleteOneAsync(
                Builders<PackageRevisionContentDocument>.Filter.Eq(r => r.Id, revision.Id), ct);
            throw new PackageConflictException(doc.PackageName);
        }
    }

    public async Task<IReadOnlyList<string>> AppendRevisionAsync(
        string packageName,
        PackageRevisionContentDocument revision,
        int maxRevisions,
        CancellationToken ct = default)
    {
        var doc = await _packages
            .Find(Builders<PackageDocument>.Filter.Eq(p => p.PackageName, packageName))
            .FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException($"Package '{packageName}' not found.");

        // Upsert: revision ids are content hashes, so identical content can legitimately
        // reappear and its document may already exist.
        await _revisions.ReplaceOneAsync(
            Builders<PackageRevisionContentDocument>.Filter.Eq(r => r.Id, revision.Id),
            revision,
            new ReplaceOptions { IsUpsert = true },
            ct);

        var metadata = new PackageRevisionDocument
        {
            RevisionId = revision.RevisionId,
            CreatedAt = revision.CreatedAt,
            Author = revision.Author,
            Message = revision.Message
        };

        // Push at position 0 (newest first) and slice to keep the last maxRevisions.
        var update = Builders<PackageDocument>.Update
            .Set(p => p.HeadRevisionId, revision.RevisionId)
            .Set(p => p.UpdatedAt, DateTimeOffset.UtcNow)
            .PushEach(p => p.Revisions, [metadata], position: 0, slice: maxRevisions);

        var result = await _packages.UpdateOneAsync(
            Builders<PackageDocument>.Filter.Eq(p => p.PackageName, packageName),
            update,
            cancellationToken: ct);

        if (result.MatchedCount == 0)
            throw new KeyNotFoundException($"Package '{packageName}' not found.");

        return await DeleteEvictedRevisionDocsAsync(packageName, doc.Revisions, revision.RevisionId, maxRevisions, ct);
    }

    public async Task<RevisionTrimResult> TrimExcessRevisionsAsync(int maxRevisions, CancellationToken ct = default)
    {
        // Array length is compared in an expression: no filter shape gets an index here either way,
        // and $ifNull keeps a document that lacks the field from failing the whole sweep.
        var arraySize = new BsonDocument(
            "$size", new BsonDocument("$ifNull", new BsonArray { "$revisions", new BsonArray() }));
        var filter = new BsonDocumentFilterDefinition<PackageDocument>(
            new BsonDocument("$expr", new BsonDocument("$gt", new BsonArray { arraySize, maxRevisions })));

        var overCap = await _packages
            .Find(filter)
            .Project(p => new { p.PackageName, p.Revisions })
            .ToListAsync(ct);

        if (overCap.Count == 0)
            return new RevisionTrimResult(0, []);

        // Slice in place instead of rewriting each array: an empty $each turns the append operator
        // into a trim, and an append racing this pass keeps its newest revisions at the array head.
        var result = await _packages.UpdateManyAsync(
            filter,
            Builders<PackageDocument>.Update.PushEach(
                p => p.Revisions, Array.Empty<PackageRevisionDocument>(), slice: maxRevisions),
            cancellationToken: ct);

        var evicted = overCap
            .Select(p => new EvictedRevisions(
                p.PackageName,
                [.. p.Revisions.Skip(maxRevisions).Select(r => r.RevisionId).Distinct(StringComparer.Ordinal)]))
            .Where(e => e.RevisionIds.Count > 0)
            .ToList();

        const int deleteBatchSize = 500;
        var evictedDocIds = evicted
            .SelectMany(e => e.RevisionIds.Select(r => PackageSchema.RevisionDocumentId(e.PackageName, r)))
            .ToList();

        foreach (var batch in evictedDocIds.Chunk(deleteBatchSize))
        {
            await _revisions.DeleteManyAsync(
                Builders<PackageRevisionContentDocument>.Filter.In(r => r.Id, batch), ct);
        }

        return new RevisionTrimResult(result.MatchedCount, evicted);
    }

    public async Task<IReadOnlyList<PackageSyncState>> ListSyncStatesAsync(CancellationToken ct = default)
    {
        return await _packages
            .Find(Builders<PackageDocument>.Filter.Empty)
            .Project(p => new PackageSyncState
            {
                PackageName = p.PackageName,
                LastSyncedUpstreamHead = p.LastSyncedUpstreamHead,
                LastSyncSucceededAt = p.LastSyncSucceededAt
            })
            .ToListAsync(ct);
    }

    public Task UpdateSyncStateAsync(
        IReadOnlyCollection<string> packageNames,
        string? upstreamHead,
        bool succeeded,
        string? errorMessage,
        CancellationToken ct = default)
    {
        if (packageNames.Count == 0) return Task.CompletedTask;

        var now = DateTimeOffset.UtcNow;
        const int maxErrorLength = 500;
        string? truncatedError;
        if (succeeded)
            truncatedError = null;
        else
            truncatedError = string.IsNullOrEmpty(errorMessage)
                ? null
                : errorMessage[..Math.Min(errorMessage.Length, maxErrorLength)];

        var update = succeeded
            ? Builders<PackageDocument>.Update
                .Set(p => p.LastSyncedUpstreamHead, upstreamHead)
                .Set(p => p.LastSyncSucceededAt, now)
                .Set(p => p.LastSyncAttemptAt, now)
                .Set(p => p.LastSyncError, null)
            : Builders<PackageDocument>.Update
                .Set(p => p.LastSyncAttemptAt, now)
                .Set(p => p.LastSyncError, truncatedError);

        return _packages.UpdateManyAsync(
            Builders<PackageDocument>.Filter.In(p => p.PackageName, [.. packageNames]),
            update,
            cancellationToken: ct);
    }

    public async Task DeleteAsync(string packageName, CancellationToken ct = default)
    {
        await _packages.DeleteOneAsync(
            Builders<PackageDocument>.Filter.Eq(p => p.PackageName, packageName),
            ct);

        await _revisions.DeleteManyAsync(
            Builders<PackageRevisionContentDocument>.Filter.Eq(r => r.PackageName, packageName),
            ct);
    }

    private async Task<IReadOnlyList<string>> DeleteEvictedRevisionDocsAsync(
        string packageName,
        IReadOnlyList<PackageRevisionDocument> previousRevisions,
        string appendedRevisionId,
        int maxRevisions,
        CancellationToken ct)
    {
        var retained = new HashSet<string>(StringComparer.Ordinal) { appendedRevisionId };
        foreach (var revision in previousRevisions.Take(Math.Max(0, maxRevisions - 1)))
            retained.Add(revision.RevisionId);

        var evictedRevisionIds = previousRevisions
            .Select(r => r.RevisionId)
            .Where(revisionId => !retained.Contains(revisionId))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (evictedRevisionIds.Count == 0) return [];

        var evictedDocIds = evictedRevisionIds
            .Select(revisionId => PackageSchema.RevisionDocumentId(packageName, revisionId))
            .ToList();

        await _revisions.DeleteManyAsync(
            Builders<PackageRevisionContentDocument>.Filter.In(r => r.Id, evictedDocIds),
            ct);

        return evictedRevisionIds;
    }

    private void EnsureIndexes()
    {
        _packages.Indexes.CreateOne(
            new CreateIndexModel<PackageDocument>(
                Builders<PackageDocument>.IndexKeys.Ascending(p => p.PackageName)));

        _revisions.Indexes.CreateOne(
            new CreateIndexModel<PackageRevisionContentDocument>(
                Builders<PackageRevisionContentDocument>.IndexKeys.Ascending(r => r.PackageName)));
    }
}