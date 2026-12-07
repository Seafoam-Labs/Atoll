using MongoDB.Bson;

namespace Atoll.Api.Tests.Support;

internal static class BsonValues
{
    /// <summary>
    ///     The { DateTime, Ticks, Offset } document the driver wrote for <see cref="DateTimeOffset" />
    ///     before the date serializer was registered (UTC values, as stored on production).
    /// </summary>
    public static BsonDocument LegacyEmbeddedDate(DateTimeOffset value) => new()
    {
        ["DateTime"] = new BsonDateTime(value.UtcDateTime),
        ["Ticks"] = value.Ticks,
        ["Offset"] = 0
    };

    public static IEnumerable<BsonValue> Named(BsonValue node, string name)
    {
        switch (node)
        {
            case BsonDocument document:
            {
                foreach (var element in document)
                {
                    if (string.Equals(element.Name, name, StringComparison.Ordinal)) yield return element.Value;
                    foreach (var nested in Named(element.Value, name)) yield return nested;
                }

                break;
            }
            case BsonArray array:
            {
                foreach (var item in array)
                foreach (var nested in Named(item, name)) yield return nested;

                break;
            }
        }
    }
}
