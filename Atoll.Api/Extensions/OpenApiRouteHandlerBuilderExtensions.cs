using System.Globalization;
using Microsoft.OpenApi;

namespace Atoll.Api.Extensions;

public static class OpenApiRouteHandlerBuilderExtensions
{
    /// <summary>
    ///     Documents JSON response variants that share a status code as an <c>oneOf</c>. Native
    ///     same-status composition keeps every variant but emits <c>anyOf</c>, and this document's
    ///     contract is <c>oneOf</c>, so the transformer stays until that shape is allowed to change.
    /// </summary>
    public static RouteHandlerBuilder ProducesJsonOneOf<TFirst, TSecond>(
        this RouteHandlerBuilder builder,
        int statusCode = StatusCodes.Status200OK)
    {
        return builder.AddOpenApiOperationTransformer(async (operation, context, cancellationToken) =>
        {
            IOpenApiSchema firstSchema = await context.GetOrCreateSchemaAsync(
                typeof(TFirst), null, cancellationToken);
            IOpenApiSchema secondSchema = await context.GetOrCreateSchemaAsync(
                typeof(TSecond), null, cancellationToken);

            if (context.Document is not null)
            {
                var firstSchemaId = SchemaId(typeof(TFirst));
                var secondSchemaId = SchemaId(typeof(TSecond));

                context.Document.AddComponent(firstSchemaId, firstSchema);
                firstSchema = new OpenApiSchemaReference(firstSchemaId, context.Document);

                context.Document.AddComponent(secondSchemaId, secondSchema);
                secondSchema = new OpenApiSchemaReference(secondSchemaId, context.Document);
            }

            var response = operation.Responses![statusCode.ToString(CultureInfo.InvariantCulture)];
            // v3 made IOpenApiMediaType.Schema read-only, so replace the media type; the copy
            // constructor keeps whatever else the generator attached (examples, extensions).
            var mediaType = response.Content!["application/json"];
            response.Content["application/json"] = new OpenApiMediaType(mediaType as OpenApiMediaType)
            {
                Schema = new OpenApiSchema { OneOf = [firstSchema, secondSchema] }
            };
        });
    }

    private static string SchemaId(Type type)
    {
        if (!type.IsGenericType)
            return type.Name;

        var name = type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)];
        return $"{name}Of{string.Concat(type.GetGenericArguments().Select(SchemaId))}";
    }
}