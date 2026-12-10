using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace crudEbancoDist8.Concurrency;

public sealed class ConcurrencyOptions
{
    public bool RequireIfMatch { get; set; }
}

public sealed record EditSnapshot<T>(T Data, uint RowVersion);

public sealed class EditPrecondition
{
    internal EditPrecondition(string tag)
    {
        Tag = tag;

    }

    internal string Tag { get; }

}

internal sealed class StaleEditException : Exception;

internal static class CatalogConcurrency
{
    private const string Format = "v2";
    private static readonly JsonSerializerOptions EditJson = new(JsonSerializerDefaults.Web);

    public static FileContentResult EditResponse<T>(ControllerBase controller, EditSnapshot<T> snapshot)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot.Data, EditJson);
        controller.Response.Headers.ETag = CreateTag(snapshot.RowVersion, bytes);
        controller.Response.Headers.CacheControl = "no-store, no-transform";
        return controller.File(bytes, "application/json; charset=utf-8");
    }

    public static ObjectResult? ReadIfMatch(ControllerBase controller, bool required, out EditPrecondition? precondition)
    {
        precondition = null;
        var request = controller.ControllerContext.HttpContext?.Request;
        if (request is null || !request.Headers.TryGetValue("If-Match", out var values))
            return required ? Problem(controller, StatusCodes.Status428PreconditionRequired, "if-match-required",
                "Consulte os dados de edição e envie a ETag em If-Match.") : null;

        if (values.Count == 1 && Parse(values[0]) is { } parsed)
        {
            precondition = parsed;
            return null;
        }

        return Problem(controller, StatusCodes.Status400BadRequest, "invalid-if-match",
            "Envie exatamente uma ETag forte de edição no cabeçalho If-Match.");
    }

    public static void Verify<TEntity, T>(EditPrecondition expected,
        PropertyEntry<TEntity, uint> rowVersion, T representation) where TEntity : class
    {
        var actual = CreateTag(rowVersion.CurrentValue!, JsonSerializer.SerializeToUtf8Bytes(representation, EditJson));
        if (!string.Equals(expected.Tag, actual, StringComparison.Ordinal))
            throw new StaleEditException();

        rowVersion.OriginalValue = rowVersion.CurrentValue;
    }

    public static ObjectResult Stale(ControllerBase controller) =>
        Problem(controller, StatusCodes.Status412PreconditionFailed, "edit-conflict",
            "O registro mudou ou foi removido. Consulte os dados de edição antes de tentar novamente.");

    private static ObjectResult Problem(ControllerBase controller, int status, string code, string title)
    {
        controller.Response.Headers.CacheControl = "no-store";
        return controller.Problem(statusCode: status, type: $"urn:codigo-dos-bares:problem:{code}", title: title);
    }

    private static string CreateTag(uint version, byte[] representation)
    {
        Span<byte> encoded = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(encoded, version);
        return $"\"{Format}.{Convert.ToBase64String(encoded)}.{Convert.ToBase64String(SHA256.HashData(representation))}\"";
    }

    private static EditPrecondition? Parse(string? value)
    {
        // HTTP permits surrounding OWS, but this contract requires one concrete strong tag.
        var tag = value?.Trim(' ', '\t');
        if (tag is null || tag.Length is < 62 or > 70 || tag[0] != '"' || tag[^1] != '"')
            return null;
        var parts = tag[1..^1].Split('.');
        if (parts.Length != 3 || parts[0].Length < 2 || parts[0][0] != 'v' ||
            !parts[0][1..].All(char.IsAsciiDigit) ||
            !TryDecode(parts[1], 8, out _) || !TryDecode(parts[2], 32, out _))
            return null;
        return new EditPrecondition(tag);
    }

    private static bool TryDecode(string value, int size, out byte[] decoded)
    {
        decoded = new byte[size];
        return Convert.TryFromBase64String(value, decoded, out var written) && written == size &&
            string.Equals(Convert.ToBase64String(decoded), value, StringComparison.Ordinal);
    }
}
