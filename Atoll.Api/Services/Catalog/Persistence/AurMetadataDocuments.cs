using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Atoll.Api.Services.Catalog.Persistence;

[BsonIgnoreExtraElements]
public sealed class AurPackageMetadataDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; init; } = null!;

    [BsonElement("aur_id")] public long AurId { get; init; }

    [BsonElement("name")] public string Name { get; init; } = null!;

    [BsonElement("package_base_id")] public long PackageBaseId { get; init; }

    [BsonElement("package_base")] public string PackageBase { get; init; } = null!;

    [BsonElement("version")] public string Version { get; init; } = null!;

    [BsonElement("description")] public string Description { get; init; } = null!;

    [BsonElement("url")] public string? Url { get; init; }

    [BsonElement("num_votes")] public long NumVotes { get; init; }

    [BsonElement("popularity")] public double Popularity { get; init; }

    [BsonElement("out_of_date")] public long? OutOfDate { get; init; }

    [BsonElement("maintainer")] public string? Maintainer { get; init; }

    [BsonElement("submitter")] public string? Submitter { get; init; }

    [BsonElement("first_submitted")] public long FirstSubmitted { get; init; }

    [BsonElement("last_modified")] public long LastModified { get; init; }

    [BsonElement("url_path")] public string UrlPath { get; init; } = null!;

    [BsonElement("depends")] public string[] Depends { get; init; } = null!;

    [BsonElement("make_depends")] public string[] MakeDepends { get; init; } = null!;

    [BsonElement("opt_depends")] public string[] OptDepends { get; init; } = null!;

    [BsonElement("conflicts")] public string[] Conflicts { get; init; } = null!;

    [BsonElement("provides")] public string[] Provides { get; init; } = null!;

    [BsonElement("license")] public string[] License { get; init; } = null!;

    [BsonElement("keywords")] public string[] Keywords { get; init; } = null!;

    [BsonElement("co_maintainers")] public string[] CoMaintainers { get; init; } = null!;

    [BsonElement("check_depends")] public string[] CheckDepends { get; init; } = [];

    [BsonElement("groups")] public string[] Groups { get; init; } = [];

    [BsonElement("replaces")] public string[] Replaces { get; init; } = [];

    public AurPackageMetadata ToMetadata()
    {
        return new AurPackageMetadata(
            AurId, Name, PackageBaseId, PackageBase, Version, Description,
            Url, NumVotes, Popularity, OutOfDate, Maintainer, Submitter,
            FirstSubmitted, LastModified, UrlPath,
            Depends, MakeDepends, OptDepends, Conflicts, Provides, License,
            Keywords, CoMaintainers
        )
        {
            CheckDepends = CheckDepends,
            Groups = Groups,
            Replaces = Replaces
        };
    }
}

public static class AurMetadataExtensions
{
    public static AurPackageMetadataDocument ToDocument(this AurPackageMetadata p)
    {
        return new AurPackageMetadataDocument
        {
            Id = p.Name,
            AurId = p.Id,
            Name = p.Name,
            PackageBaseId = p.PackageBaseId,
            PackageBase = p.PackageBase,
            Version = p.Version,
            Description = p.Description,
            Url = p.Url,
            NumVotes = p.NumVotes,
            Popularity = p.Popularity,
            OutOfDate = p.OutOfDate,
            Maintainer = p.Maintainer,
            Submitter = p.Submitter,
            FirstSubmitted = p.FirstSubmitted,
            LastModified = p.LastModified,
            UrlPath = p.UrlPath,
            Depends = [.. p.Depends],
            MakeDepends = [.. p.MakeDepends],
            OptDepends = [.. p.OptDepends],
            Conflicts = [.. p.Conflicts],
            Provides = [.. p.Provides],
            License = [.. p.License],
            Keywords = [.. p.Keywords],
            CoMaintainers = [.. p.CoMaintainers],
            CheckDepends = [.. p.CheckDepends],
            Groups = [.. p.Groups],
            Replaces = [.. p.Replaces]
        };
    }
}
