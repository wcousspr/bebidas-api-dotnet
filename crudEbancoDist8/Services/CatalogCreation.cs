using AutoMapper;
using crudEbancoDist.Data;
using crudEbancoDist8.DTOs;
using crudEbancoDist8.Models;
using Microsoft.EntityFrameworkCore;

namespace crudEbancoDist8.Services;

internal static class CatalogCreation
{
    public static async Task<ReadBebidaDto?> DrinkAsync(AppDbContext db, IMapper mapper, CreateBebidaDto dto,
        CancellationToken token = default)
    {
        var category = await db.Categorias.AsNoTracking().FirstOrDefaultAsync(c => c.Id == dto.CategoryId, token);
        if (category is null)
            return null;
        var drink = mapper.Map<Bebidas>(dto);
        db.Bebidas.Add(drink);
        await db.SaveChangesAsync(token);
        return new ReadBebidaDto
        {
            Id = drink.Id, Name = drink.Name, Description = drink.Description, Price = drink.Price,
            Quantity = drink.Quantity, Category = category.Name
        };
    }

    public static async Task<Categoria> CategoryAsync(AppDbContext db, CreateCategoriasDto dto,
        CancellationToken token = default)
    {
        var category = new Categoria { Name = dto.Name };
        db.Categorias.Add(category);
        await db.SaveChangesAsync(token);
        return category;
    }

    public static async Task<List<ReadBebidaDto>?> BatchAsync(AppDbContext db, IMapper mapper,
        List<CreateBebidaDto> dtos, CancellationToken token = default)
    {
        var ids = dtos.Select(dto => dto.CategoryId).Distinct().ToList();
        var categories = await db.Categorias.AsNoTracking().Where(c => ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, token);
        if (categories.Count != ids.Count)
            return null;

        var drinks = mapper.Map<List<Bebidas>>(dtos);
        foreach (var drink in drinks)
            drink.Name = drink.Name.Trim();

        db.Bebidas.AddRange(drinks);
        await db.SaveChangesAsync(token);
        return drinks.Select(drink =>
        {
            var result = mapper.Map<ReadBebidaDto>(drink);
            result.Category = categories[drink.CategoryId].Name;
            return result;
        }).ToList();
    }
}
