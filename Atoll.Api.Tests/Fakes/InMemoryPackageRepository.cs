using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Fakes;

internal sealed class InMemoryPackageRepository : IPackageRepository
{
    private readonly Dictionary<string, PackageDocument> _docs = new(StringComparer.Ordinal);

    // Bulk seeding and refresh process pkgbases concurrently, so every access is guarded.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PackageRevisionContentDocument> _revisions = new(StringComparer.Ordinal);

    /// <summary>Test seam awaited after <see cref="ListAsync"/> snapshots the names, to hold one open.</summary>
    internal Func<Task>? AfterListAsync { get; set; }

    /// <summary>Counts calls so tests can pin the ranker's cached name list.</summary>
    internal int ListCalls { get; private set; }

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct = default)
    {
        IReadOnlyList<string> result;
        lock (_gate)
        {
            result = [.. _docs.Keys];
            ListCalls++;
        }

        if (AfterListAsync is { } hook)
            await hook();

        return result;
    }

    public Task<long> CountAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult((long)_docs.Count);
        }
    }

    public Task<IReadOnlyList<PackageIndexEntry>> ListIndexPageAsync(int skip, int take, CancellationToken ct = default)
    {
        lock (_gate)
        {
            // ASCII package names sort identically under StringComparer.Ordinal and Mongo's
            // binary collation, so the fake's paging matches the repository's.
            IReadOnlyList<PackageIndexEntry> result =
            [
                .. _docs.Values
                    .OrderBy(d => d.PackageName, StringComparer.Ordinal)
                    .Select(d => new PackageIndexEntry(
                        d.PackageName, d.CreatedAt, d.UpdatedAt, d.HeadRevisionId,
                        d.Revisions.Count))
                    .Skip(skip)
                    .Take(take)
            ];

            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<PackageIndexEntry>> ListIndexEntriesAsync(
        IReadOnlyCollection<string> names, CancellationToken ct = default)
    {
        lock (_gate)
        {
            IReadOnlyList<PackageIndexEntry> result =
            [
                .. names
                    .Where(_docs.ContainsKey)
                    .Select(name =>
                    {
                        var d = _docs[name];
                        return new PackageIndexEntry(
                            d.PackageName, d.CreatedAt, d.UpdatedAt, d.HeadRevisionId,
                            d.Revisions.Count);
                    })
            ];

            return Task.FromResult(result);
        }
    }

    public Task<bool> ExistsAsync(string packageName, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_docs.ContainsKey(packageName));
        }
    }

    public Task<PackageDocument?> GetHeadAsync(string packageName, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_docs.TryGetValue(packageName, out var doc) ? doc : null);
        }
    }

    public Task<string?> GetHeadRevisionIdAsync(string packageName, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_docs.TryGetValue(packageName, out var doc) ? doc.HeadRevisionId : null);
        }
    }

    public Task<PackageRevisionContentDocument?> GetRevisionAsync(
        string packageName,
        string revisionId,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            var id = PackageSchema.RevisionDocumentId(packageName, revisionId);
            return Task.FromResult(_revisions.TryGetValue(id, out var revision) ? revision : null);
        }
    }

    public Task<IReadOnlyList<PackageVersion>> GetHistoryAsync(
        string packageName,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_docs.TryGetValue(packageName, out var doc))
                return Task.FromResult<IReadOnlyList<PackageVersion>>([]);

            IReadOnlyList<PackageVersion> result =
            [
                .. doc.Revisions
                    .Select(r => new PackageVersion(r.RevisionId, r.CreatedAt, r.Message, r.Author))
            ];

            return Task.FromResult(result);
        }
    }

    public Task InsertSeedAsync(PackageDocument doc, PackageRevisionContentDocument revision, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_docs.TryAdd(doc.PackageName, doc))
                throw new PackageConflictException(doc.PackageName);

            _revisions[revision.Id] = revision;
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<string>> AppendRevisionAsync(
        string packageName,
        PackageRevisionContentDocument revision,
        int maxRevisions,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_docs.TryGetValue(packageName, out var existing))
                throw new KeyNotFoundException($"Package '{packageName}' not found.");

            // Upsert: revision ids are content hashes, so identical content can legitimately
            // reappear and its document may already exist.
            _revisions[revision.Id] = revision;

            List<PackageRevisionDocument> revisions =
            [
                new()
                {
                    RevisionId = revision.RevisionId,
                    CreatedAt = revision.CreatedAt,
                    Author = revision.Author,
                    Message = revision.Message
                },
                .. existing.Revisions
            ];
            var retained = revisions.Take(maxRevisions).ToList();

            // Mirrors MongoPackageRepository: delete revision documents that no longer appear
            // anywhere in the retained list, and report the evicted ids for the scan cascade.
            // The freshly appended id is always retained.
            var retainedIds = retained.Select(r => r.RevisionId).ToHashSet(StringComparer.Ordinal);
            IReadOnlyList<string> evicted =
            [
                .. existing.Revisions
                    .Where(old => !retainedIds.Contains(old.RevisionId))
                    .Select(old => old.RevisionId)
                    .Distinct(StringComparer.Ordinal)
            ];
            foreach (var revisionId in evicted)
                _revisions.Remove(PackageSchema.RevisionDocumentId(packageName, revisionId));

            _docs[packageName] = new PackageDocument
            {
                Id = existing.Id,
                PackageName = existing.PackageName,
                CreatedAt = existing.CreatedAt,
                UpdatedAt = DateTimeOffset.UtcNow,
                HeadRevisionId = revision.RevisionId,
                Revisions = retained,
                LastSyncedUpstreamHead = existing.LastSyncedUpstreamHead,
                LastSyncAttemptAt = existing.LastSyncAttemptAt,
                LastSyncSucceededAt = existing.LastSyncSucceededAt,
                LastSyncError = existing.LastSyncError
            };

            return Task.FromResult(evicted);
        }
    }

    public Task<RevisionTrimResult> TrimExcessRevisionsAsync(int maxRevisions, CancellationToken ct = default)
    {
        lock (_gate)
        {
            long trimmed = 0;
            var evictedRevisions = new List<EvictedRevisions>();
            foreach (var packageName in _docs.Keys.ToList())
            {
                var existing = _docs[packageName];
                if (existing.Revisions.Count <= maxRevisions)
                    continue;

                var retained = existing.Revisions.Take(maxRevisions).ToList();
                var retainedIds = retained.Select(r => r.RevisionId).ToHashSet(StringComparer.Ordinal);
                IReadOnlyList<string> evicted =
                [
                    .. existing.Revisions
                        .Where(r => !retainedIds.Contains(r.RevisionId))
                        .Select(r => r.RevisionId)
                        .Distinct(StringComparer.Ordinal)
                ];
                foreach (var revisionId in evicted)
                    _revisions.Remove(PackageSchema.RevisionDocumentId(packageName, revisionId));
                if (evicted.Count > 0)
                    evictedRevisions.Add(new EvictedRevisions(packageName, evicted));

                _docs[packageName] = new PackageDocument
                {
                    Id = existing.Id,
                    PackageName = existing.PackageName,
                    CreatedAt = existing.CreatedAt,
                    UpdatedAt = existing.UpdatedAt,
                    HeadRevisionId = existing.HeadRevisionId,
                    Revisions = retained,
                    LastSyncedUpstreamHead = existing.LastSyncedUpstreamHead,
                    LastSyncAttemptAt = existing.LastSyncAttemptAt,
                    LastSyncSucceededAt = existing.LastSyncSucceededAt,
                    LastSyncError = existing.LastSyncError
                };
                trimmed++;
            }

            return Task.FromResult(new RevisionTrimResult(trimmed, evictedRevisions));
        }
    }

    public Task<IReadOnlyList<PackageSyncState>> ListSyncStatesAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            IReadOnlyList<PackageSyncState> result =
            [
                .. _docs.Values
                    .Select(d => new PackageSyncState
                    {
                        PackageName = d.PackageName,
                        LastSyncedUpstreamHead = d.LastSyncedUpstreamHead,
                        LastSyncSucceededAt = d.LastSyncSucceededAt
                    })
            ];

            return Task.FromResult(result);
        }
    }

    public Task UpdateSyncStateAsync(
        IReadOnlyCollection<string> packageNames,
        string? upstreamHead,
        bool succeeded,
        string? errorMessage,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var name in packageNames)
            {
                if (!_docs.TryGetValue(name, out var existing)) continue;

                _docs[name] = new PackageDocument
                {
                    Id = existing.Id,
                    PackageName = existing.PackageName,
                    CreatedAt = existing.CreatedAt,
                    UpdatedAt = existing.UpdatedAt,
                    HeadRevisionId = existing.HeadRevisionId,
                    Revisions = existing.Revisions,
                    LastSyncAttemptAt = now,
                    LastSyncSucceededAt = succeeded ? now : existing.LastSyncSucceededAt,
                    LastSyncedUpstreamHead = succeeded ? upstreamHead : existing.LastSyncedUpstreamHead,
                    LastSyncError = succeeded ? null : errorMessage
                };
            }

            return Task.CompletedTask;
        }
    }

    public Task DeleteAsync(string packageName, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _docs.Remove(packageName);

            // Cascade: mirrors MongoPackageRepository.DeleteAsync.
            var prefix = packageName + ":";
            foreach (var id in _revisions.Keys.Where(id => id.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _revisions.Remove(id);

            return Task.CompletedTask;
        }
    }
}