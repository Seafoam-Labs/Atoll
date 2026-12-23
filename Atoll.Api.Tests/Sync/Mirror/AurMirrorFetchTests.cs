using Atoll.Api.Services.Sync.Mirror;
using Microsoft.Extensions.Logging.Abstractions;

namespace Atoll.Api.Tests.Sync.Mirror;

public class AurMirrorFetchTests
{
    private static FakeAurMirror CreateMirror(params string[] badRefs)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"atoll-mirror-test-{Guid.NewGuid():N}");
        return new FakeAurMirror(tempPath, badRefs);
    }

    [Test]
    public async Task FetchAsync_NoRefs_ReturnsEmptyResult()
    {
        var mirror = CreateMirror();

        var result = await mirror.FetchAsync([], CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(result.Succeeded).IsEmpty();
            await Assert.That(result.Failed).IsEmpty();
            await Assert.That(mirror.AttemptedBatches).IsEmpty();
        }
    }

    [Test]
    public async Task FetchAsync_AllRefsPresent_ReturnsAllSucceeded()
    {
        var mirror = CreateMirror();

        var result = await mirror.FetchAsync(["alpha", "beta", "gamma"], CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(result.Succeeded).IsEquivalentTo(new[] { "alpha", "beta", "gamma" });
            await Assert.That(result.Failed).IsEmpty();
            await Assert.That(mirror.AttemptedBatches).HasSingleItem();
        }
    }

    [Test]
    public async Task FetchAsync_SingleMissingRef_IsolatesViaBisection()
    {
        var mirror = CreateMirror("charlie");

        var result = await mirror.FetchAsync(
            ["alpha", "beta", "charlie", "delta", "echo"],
            CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(result.Succeeded).IsEquivalentTo(new[] { "alpha", "beta", "delta", "echo" });
            await Assert.That(result.Failed).IsEquivalentTo(new[] { "charlie" });
        }
    }

    [Test]
    public async Task FetchAsync_MultipleMissingRefs_IsolatesEach()
    {
        var mirror = CreateMirror("beta", "delta");

        var result = await mirror.FetchAsync(
            ["alpha", "beta", "gamma", "delta", "echo"],
            CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(result.Succeeded).IsEquivalentTo(new[] { "alpha", "gamma", "echo" });
            await Assert.That(result.Failed).IsEquivalentTo(new[] { "beta", "delta" });
        }
    }

    [Test]
    public async Task FetchAsync_SingleBadRef_ReportsFailedWithoutInfiniteLoop()
    {
        var mirror = CreateMirror("only-bad");

        var result = await mirror.FetchAsync(["only-bad"], CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(result.Succeeded).IsEmpty();
            await Assert.That(result.Failed).IsEquivalentTo(new[] { "only-bad" });
        }
    }

    [Test]
    public async Task FetchAsync_AllOtherRefsFail_PreservesSucceededRefs()
    {
        var mirror = CreateMirror("bad1", "bad2", "bad3");

        var result = await mirror.FetchAsync(
            ["good1", "bad1", "good2", "bad2", "good3", "bad3"],
            CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(result.Succeeded).IsEquivalentTo(new[] { "good1", "good2", "good3" });
            await Assert.That(result.Failed).IsEquivalentTo(new[] { "bad1", "bad2", "bad3" });
        }
    }

    private sealed class FakeAurMirror(string cachePath, IEnumerable<string> badRefs)
        : AurMirror("https://mirror.example/aur", cachePath, NullLogger<AurMirror>.Instance)
    {
        private readonly HashSet<string> _badRefs = new(badRefs, StringComparer.Ordinal);

        public List<IReadOnlyList<string>> AttemptedBatches { get; } = [];

        protected override Task FetchBatchCoreAsync(IReadOnlyList<string> pkgBases, CancellationToken ct)
        {
            AttemptedBatches.Add(pkgBases);

            return pkgBases.Any(_badRefs.Contains)
                ? throw new InvalidOperationException("simulated atomic fetch failure")
                : Task.CompletedTask;
        }
    }
}
