using Atoll.Api.Services.Catalog;

namespace Atoll.Api.Tests.Catalog;

public class AurPackageMetadataTests
{
    [Test]
    public async Task Equals_StructurallyIdenticalInstances_AreEqualAndShareAHashCode()
    {
        var left = Sample();
        var right = Sample();

        using (Assert.Multiple())
        {
            // The list instances differ, so equality has to come from their contents.
            await Assert.That(right).IsNotSameReferenceAs(left);
            await Assert.That(right).IsEqualTo(left);
            await Assert.That(right.GetHashCode()).IsEqualTo(left.GetHashCode());
        }
    }

    [Test]
    public async Task Equals_DifferingCollectionContent_BreaksEquality()
    {
        await Assert.That(Sample() with { Depends = ["other"] }).IsNotEqualTo(Sample());
    }

    [Test]
    public async Task Equals_DifferingCollectionOrder_BreaksEquality()
    {
        await Assert.That(Sample() with { Keywords = ["b", "a"] }).IsNotEqualTo(Sample());
    }

    private static AurPackageMetadata Sample()
    {
        return new AurPackageMetadata(
            7, "ghost-bin", 3, "ghost", "1.0-1",
            "sample metadata", "https://example.test", 12, 4.5, null,
            "alice", "bob", 1600000000, 1700000001,
            "/cgit/ghost.git",
            ["dep1"], ["make1"], ["opt1"],
            ["conflict1"], ["provided"], ["MIT"],
            ["a", "b"], ["bob"])
        {
            CheckDepends = ["check1"],
            Groups = ["group1"],
            Replaces = ["old-ghost"]
        };
    }
}
