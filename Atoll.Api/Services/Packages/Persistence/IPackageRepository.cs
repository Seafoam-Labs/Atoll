namespace Atoll.Api.Services.Packages.Persistence;

public interface IPackageRepository
{
    Task<IReadOnlyList<string>> ListAsync(CancellationToken ct = default);

    Task<long> CountAsync(CancellationToken ct = default);

    Task<IReadOnlyList<PackageIndexEntry>> ListIndexPageAsync(int skip, int take, CancellationToken ct = default);

    /// <summary>Name-filtered index rows for one page, returned unordered.</summary>
    Task<IReadOnlyList<PackageIndexEntry>> ListIndexEntriesAsync(
        IReadOnlyCollection<string> names, CancellationToken ct = default);

    Task<bool> ExistsAsync(string packageName, CancellationToken ct = default);

    Task<PackageDocument?> GetHeadAsync(string packageName, CancellationToken ct = default);

    Task<string?> GetHeadRevisionIdAsync(string packageName, CancellationToken ct = default);

    Task<PackageRevisionContentDocument?> GetRevisionAsync(string packageName, string revisionId, CancellationToken ct = default);

    Task<IReadOnlyList<PackageVersion>> GetHistoryAsync(string packageName, CancellationToken ct = default);

    Task InsertSeedAsync(PackageDocument doc, PackageRevisionContentDocument revision, CancellationToken ct = default);

    /// <summary>
    ///     Appends a revision, trims history to <paramref name="maxRevisions" />, and deletes evicted
    ///     content documents. Returns the evicted revision ids so the caller can cascade derived
    ///     per-revision state (security scan rows) after the content documents are gone.
    /// </summary>
    Task<IReadOnlyList<string>> AppendRevisionAsync(string packageName, PackageRevisionContentDocument revision,
        int maxRevisions, CancellationToken ct = default);

    /// <summary>
    ///     Trims every package above the cap and deletes evicted content documents. The result carries
    ///     the evicted ids per package for the same derived-state cascade as <see cref="AppendRevisionAsync" />.
    /// </summary>
    Task<RevisionTrimResult> TrimExcessRevisionsAsync(int maxRevisions, CancellationToken ct = default);

    Task<IReadOnlyList<PackageSyncState>> ListSyncStatesAsync(CancellationToken ct = default);

    Task UpdateSyncStateAsync(IReadOnlyCollection<string> packageNames, string? upstreamHead, bool succeeded, string? errorMessage,
        CancellationToken ct = default);

    Task DeleteAsync(string packageName, CancellationToken ct = default);
}