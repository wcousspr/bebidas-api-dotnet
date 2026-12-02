using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using crudEbancoDist8.DTOs;

namespace crudEbancoDist8.Idempotency;

public sealed class CatalogFingerprint
{
    private CatalogFingerprint(CatalogOperation operation, byte[] hash)
    {
        Operation = operation;
        Hash = hash;
    }

    public CatalogOperation Operation { get; }
    public byte Version => 1;
    public ReadOnlyMemory<byte> Hash { get; }

    public static CatalogFingerprint Drink(CreateBebidaDto dto) =>
        Create(CatalogOperation.CreateDrink, writer => WriteDrink(writer, dto, trimName: false));

    public static CatalogFingerprint Category(CreateCategoriasDto dto) =>
        Create(CatalogOperation.CreateCategory, writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("name", dto.Name);
            writer.WriteEndObject();
        });

    public static CatalogFingerprint Batch(IReadOnlyList<CreateBebidaDto> batch) =>
        Create(CatalogOperation.CreateDrinkBatch, writer =>
        {
            writer.WriteStartArray();
            foreach (var dto in batch)
                WriteDrink(writer, dto, trimName: true);
            writer.WriteEndArray();
        });

    private static CatalogFingerprint Create(CatalogOperation operation, Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        write(writer);
        writer.Flush();
        return new(operation, SHA256.HashData(buffer.WrittenSpan));
    }

    private static void WriteDrink(Utf8JsonWriter writer, CreateBebidaDto dto, bool trimName)
    {
        writer.WriteStartObject();
        writer.WriteString("name", trimName ? dto.Name.Trim() : dto.Name);
        writer.WriteString("description", dto.Description);
        writer.WritePropertyName("price");
        writer.WriteRawValue(dto.Price.ToString("G29", CultureInfo.InvariantCulture));
        writer.WriteNumber("quantity", dto.Quantity);
        writer.WriteNumber("categoryId", dto.CategoryId);
        writer.WriteEndObject();
    }
}
