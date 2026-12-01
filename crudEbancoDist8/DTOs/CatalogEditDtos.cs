using crudEbancoDist8.Models;

namespace crudEbancoDist8.DTOs;

public sealed record BebidaEdicaoDto(
    int Id, string Name, string? Description, decimal Price, int Quantity, int CategoryId, string? ImageUrl)
{
    internal static BebidaEdicaoDto From(Bebidas bebida) =>
        new(bebida.Id, bebida.Name, bebida.Description, bebida.Price, bebida.Quantity, bebida.CategoryId, bebida.ImageUrl);
}

public sealed record CategoriaEdicaoDto(int Id, string Name)
{
    internal static CategoriaEdicaoDto From(Categoria categoria) => new(categoria.Id, categoria.Name);
}
