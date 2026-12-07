using System.Runtime.CompilerServices;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

namespace Atoll.Api.Extensions;

internal static class MongoBsonInitialization
{
    /// <summary>
    ///     Without a registered serializer the driver class-maps <see cref="DateTimeOffset" /> into an
    ///     embedded { DateTime, Ticks, Offset } document, which silently defeats date range filters,
    ///     TTL indexes, and external tooling. A module initializer (rather than a call at the
    ///     composition root) covers every entry point into the assembly, including tests that build
    ///     repositories directly. The date serializer still reads the legacy embedded form, so old
    ///     documents need no migration; new writes lose sub-millisecond precision (BSON date resolution).
    /// </summary>
    [ModuleInitializer]
    internal static void RegisterDateTimeOffsetSerializer()
    {
        BsonSerializer.TryRegisterSerializer(new DateTimeOffsetSerializer(BsonType.DateTime));
    }
}
