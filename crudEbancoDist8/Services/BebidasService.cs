using crudEbancoDist.Data;
using crudEbancoDist8.DTOs;
using Microsoft.EntityFrameworkCore;
using crudEbancoDist8.Models;
using crudEbancoDist8.Controllers;
using crudEbancoDist8.Interfaces;
using AutoMapper;
using AutoMapper.QueryableExtensions;
using crudEbancoDist8.Interface;
using crudEbancoDist8.Concurrency;

namespace crudEbancoDist8.Services;

public class BebidasService : IBebidasService
{

    private readonly AppDbContext _context;
    private readonly IMapper _mapper;
    private readonly ILogger<BebidasService> _logger;
    private readonly IImageStorageService _imageStorageService;
    private readonly IServiceScopeFactory _scopes;
    private static readonly TimeSpan RecoveryTimeout = TimeSpan.FromSeconds(5);

    public BebidasService(
        AppDbContext context,
        IMapper mapper,
        ILogger<BebidasService> logger,
        IImageStorageService imageStorageService,
        IServiceScopeFactory scopes)
    {
        _context = context;
        _mapper = mapper;
        _logger = logger;
        _imageStorageService = imageStorageService;
        _scopes = scopes;
    }


    public async Task<List<ReadBebidaDto>> GetAllAsync()
    {
        var bebidas = await _context.Bebidas
            .AsNoTracking()
            .OrderBy(b => b.Id)
            .ProjectTo<ReadBebidaDto>(
                _mapper.ConfigurationProvider)
            .ToListAsync();

        return bebidas;
    }

    public async Task<ReadBebidaDto?> GetByIdAsync(int id)
    {
        var bebida = await _context.Bebidas
            .AsNoTracking()
            .Where(b => b.Id == id)
            .ProjectTo<ReadBebidaDto>(
                _mapper.ConfigurationProvider)
            .FirstOrDefaultAsync();

        return bebida;
    }



    public async Task<EditSnapshot<BebidaEdicaoDto>?> GetForEditAsync(int id)
    {
        var bebida = await _context.Bebidas.AsNoTracking().SingleOrDefaultAsync(b => b.Id == id);
        return bebida is null ? null : new(BebidaEdicaoDto.From(bebida), bebida.RowVersion);
    }

    public async Task<StoredImageResult?> UploadImageAsync(
        int bebidaId,
        IFormFile file,
        CancellationToken cancellationToken = default,
        EditPrecondition? precondition = null)
    {
        var bebida = await _context.Bebidas
            .FirstOrDefaultAsync(
                b => b.Id == bebidaId,
                cancellationToken);

        if (bebida == null)
        {
            _logger.LogWarning(
                "Tentativa de enviar imagem para bebida inexistente. BebidaId: {BebidaId}",
                bebidaId);

            return null;
        }

        CheckVersion(bebida, precondition);
        var previousId = bebida.ImagePublicId;
        var attemptedId = $"codigo-dos-bares/produtos/{Guid.NewGuid():N}";
        StoredImageResult uploaded;
        try
        {
            uploaded = await _imageStorageService.UploadAsync(file, attemptedId, cancellationToken);
            if (!string.Equals(uploaded.PublicId, attemptedId, StringComparison.Ordinal) ||
                string.Equals(uploaded.PublicId, previousId, StringComparison.Ordinal))
                throw new InvalidOperationException("O armazenamento não confirmou o novo identificador da imagem.");
        }
        catch (Exception error)
        {
            _logger.LogWarning(
                "Upload sem confirmação. BebidaId: {BebidaId}. PublicId tentado: {PublicId}. Tipo: {ErrorType}",
                bebidaId, attemptedId, error.GetType().Name);
            throw;
        }

        var saveStarted = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            bebida.ImageUrl = uploaded.Url;
            bebida.ImagePublicId = uploaded.PublicId;
            await _context.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            {
                // The active strategy suppresses nested EF retries. A transient error may
                // arrive after commit, so a second invocation must never send another UPDATE.
                if (saveStarted)
                    throw new ImageWriteReplayBlockedException();

                token.ThrowIfCancellationRequested();
                saveStarted = true;
                await _context.SaveChangesAsync(token);
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            await CompensateUploadAsync(bebidaId, uploaded.PublicId, "concurrency");
            throw;
        }
        catch (OperationCanceledException) when (!saveStarted)
        {
            await CompensateUploadAsync(bebidaId, uploaded.PublicId, "cancelled-before-save");
            throw;
        }
        catch (Exception error)
        {
            if (await IsPersistedAsync(bebidaId, uploaded))
            {
                _logger.LogInformation(
                    "Referência confirmada após falha de gravação. BebidaId: {BebidaId}. PublicId: {PublicId}",
                    bebidaId, uploaded.PublicId);
                return uploaded;
            }

            _logger.LogWarning(
                "Persistência de imagem sem confirmação. Asset preservado para revisão. BebidaId: {BebidaId}. PublicId: {PublicId}. Tipo: {ErrorType}",
                bebidaId, uploaded.PublicId, error.GetType().Name);
            throw;
        }

        _logger.LogInformation("Imagem atualizada para bebida. BebidaId: {BebidaId}", bebidaId);
        return uploaded;
    }

    private async Task<bool> IsPersistedAsync(int bebidaId, StoredImageResult image)
    {
        using var recovery = new CancellationTokenSource(RecoveryTimeout);
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await db.Bebidas.AsNoTracking().Where(b => b.Id == bebidaId)
                .Select(b => new { b.ImagePublicId, b.ImageUrl }).SingleOrDefaultAsync(recovery.Token);
            return string.Equals(persisted?.ImagePublicId, image.PublicId, StringComparison.Ordinal) &&
                string.Equals(persisted?.ImageUrl, image.Url, StringComparison.Ordinal);
        }
        catch (Exception error)
        {
            _logger.LogWarning(
                "Reconciliação de imagem indisponível. BebidaId: {BebidaId}. PublicId: {PublicId}. Tipo: {ErrorType}",
                bebidaId, image.PublicId, error.GetType().Name);
            return false;
        }
    }

    private async Task CompensateUploadAsync(int bebidaId, string publicId, string reason)
    {
        using var recovery = new CancellationTokenSource(RecoveryTimeout);
        try
        {
            recovery.Token.ThrowIfCancellationRequested();
            await _imageStorageService.DeleteAsync(publicId, recovery.Token).WaitAsync(recovery.Token);
        }
        catch (Exception error)
        {
            _logger.LogWarning(
                "Exclusão de asset sem confirmação. BebidaId: {BebidaId}. PublicId: {PublicId}. Motivo: {Reason}. Tipo: {ErrorType}",
                bebidaId, publicId, reason, error.GetType().Name);
        }
    }

    private sealed class ImageWriteReplayBlockedException : Exception;

    public async Task<ReadBebidaDto?> CreateAsync(CreateBebidaDto createBebidaDto)
    {
        var categoria = await _context.Categorias
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == createBebidaDto.CategoryId);

        if (categoria == null)
        {
            _logger.LogWarning("Tentativa de criar bebida com categoria inexistente. CategoryId: {CategoryId}", createBebidaDto.CategoryId);

            return null;
        }

        var bebida = _mapper.Map<Bebidas>(createBebidaDto);
        

        _context.Bebidas.Add(bebida);
        await _context.SaveChangesAsync();
        _logger.LogInformation(
        "Bebida criada. BebidaId: {BebidaId}, CategoryId: {CategoryId}",
        bebida.Id,
        bebida.CategoryId);


        return new ReadBebidaDto
        {
            Id = bebida.Id,
            Name = bebida.Name,
            Description = bebida.Description,
            Price = bebida.Price,
            Quantity = bebida.Quantity,
            Category = categoria.Name
        };
    }

    public async Task<(ReadBebidaDto? Bebida, string? Erro)> UpdateAsync(
        int id, UpdateBebidaDto updateBebidaDto, EditPrecondition? precondition = null)
    {


        var bebida = await _context.Bebidas
        .FirstOrDefaultAsync(b => b.Id == id);

        if (bebida == null)
        {
            return (null, "bebida_nao_encontrada");
        }

        CheckVersion(bebida, precondition);

        var categoria = await _context.Categorias
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == updateBebidaDto.CategoryId);

        if (categoria == null) {

            _logger.LogWarning(
            "Tentativa de atualizar bebida inexistente. BebidaId: {BebidaId}",
            id
        );


            return (null, "categoria_nao_encontrada"); }

        _mapper.Map(updateBebidaDto, bebida);

        bebida.Name = bebida.Name.Trim();

        await _context.SaveChangesAsync();
        _logger.LogInformation(
        "Bebida atualizada. BebidaId: {BebidaId}, CategoryId: {CategoryId}, Name: {Name}, Quantity: {Quantity}, Price: {Price}",
        bebida.Id,
        bebida.CategoryId,
        bebida.Name,
        bebida.Quantity,
        bebida.Price);

        var updatedBebidaDto = new ReadBebidaDto
        {
            Id = bebida.Id,
            Name = bebida.Name,
            Description = bebida.Description,
            Price = bebida.Price,
            Quantity = bebida.Quantity,
            Category = categoria.Name
        };

        return (updatedBebidaDto, null);

    }

    public async Task<List<ReadBebidaDto>?> CreateBebidasInLote(
    List<CreateBebidaDto> dtos)
    {
        // IDs distintos das categorias recebidas
        var categoryIds = dtos
            .Select(dto => dto.CategoryId)
            .Distinct()
            .ToList();

        // Uma única consulta ao banco
        var categorias = await _context.Categorias
            .AsNoTracking()
            .Where(c => categoryIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id);

        // Se alguma categoria não foi encontrada
        if (categorias.Count != categoryIds.Count)
        {
            return null;
        }

        var bebidas = _mapper.Map<List<Bebidas>>(dtos);

        foreach (var bebida in bebidas)
        {
            bebida.Name = bebida.Name.Trim();
        }

        await _context.Bebidas.AddRangeAsync(bebidas);
        await _context.SaveChangesAsync();

        var resultado = bebidas
            .Select(b => 
            {
                var dto = _mapper.Map<ReadBebidaDto>(b);

                dto.Category = categorias[b.CategoryId].Name;

                return dto;
            })
            .ToList();

        return resultado;
    }

    public async Task<bool> DeleteAsync(int id, EditPrecondition? precondition = null)
    {
        var bebida = await _context.Bebidas
            .FirstOrDefaultAsync(b => b.Id == id);
        if (bebida == null)
        {
            _logger.LogWarning(
            "Tentativa de excluir bebida inexistente. BebidaId: {BebidaId}",
            id);


            return false;
        }
        CheckVersion(bebida, precondition);
        _context.Bebidas.Remove(bebida);
        await _context.SaveChangesAsync();
        _logger.LogInformation(
            "Bebida deletada. BebidaId: {BebidaId}, CategoryId: {CategoryId}",
            bebida.Id,
            bebida.CategoryId
        );
        return true;
    }
    private void CheckVersion(Bebidas bebida, EditPrecondition? precondition)
    {
        if (precondition is not null)
            CatalogConcurrency.Verify(precondition, _context.Entry(bebida).Property(b => b.RowVersion),
                BebidaEdicaoDto.From(bebida));
    }

    public async Task<PagedResult<ReadBebidaDto>> GetPaginadoAsync(
    BebidasQueryDto filtros)
    {
        IQueryable<Bebidas> query = _context.Bebidas
            .AsNoTracking();

        // Filtros
        if (!string.IsNullOrWhiteSpace(filtros.Name))
        {
            var nameFilter = filtros.Name.Trim();

            query = query.Where(b =>
                b.Name.Contains(nameFilter));
        }

        if (filtros.CategoryId.HasValue)
        {
            query = query.Where(b =>
                b.CategoryId == filtros.CategoryId.Value);
        }

        if (filtros.MinPrice.HasValue)
        {
            query = query.Where(b =>
                b.Price >= filtros.MinPrice.Value);
        }

        if (filtros.MaxPrice.HasValue)
        {
            query = query.Where(b =>
                b.Price <= filtros.MaxPrice.Value);
        }

        if (filtros.MinQuantity.HasValue)
        {
            query = query.Where(b =>
                b.Quantity >= filtros.MinQuantity.Value);
        }

        if (filtros.MaxQuantity.HasValue)
        {
            query = query.Where(b =>
                b.Quantity <= filtros.MaxQuantity.Value);
        }

        

        // Conta depois dos filtros e antes da paginação
        var totalRegistros = await query.CountAsync();

        var totalPaginas = (int)Math.Ceiling(
            totalRegistros / (double)filtros.PageSize   
        );

        // Ordenação
        query = filtros.OrderBy switch
        {
            "name" => filtros.Direction == "desc"
                ? query.OrderByDescending(b => b.Name)
                       .ThenByDescending(b => b.Id)
                : query.OrderBy(b => b.Name)
                       .ThenBy(b => b.Id),

            "price" => filtros.Direction == "desc"
                ? query.OrderByDescending(b => b.Price)
                       .ThenByDescending(b => b.Id)
                : query.OrderBy(b => b.Price)
                       .ThenBy(b => b.Id),

            "quantity" => filtros.Direction == "desc"
                ? query.OrderByDescending(b => b.Quantity)
                       .ThenByDescending(b => b.Id)
                : query.OrderBy(b => b.Quantity)
                       .ThenBy(b => b.Id),

            _ => filtros.Direction == "desc"
                ? query.OrderByDescending(b => b.Id)
                : query.OrderBy(b => b.Id)
        };

        var bebidas = await query
            .Skip((filtros.PageNumber - 1) * filtros.PageSize)
            .Take(filtros.PageSize)
            .ProjectTo<ReadBebidaDto>(_mapper.ConfigurationProvider)
            .ToListAsync();

        return new PagedResult<ReadBebidaDto>
        {
            PageNumber = filtros.PageNumber,
            PageSize = filtros.PageSize,
            TotalRegistros = totalRegistros,
            TotalPaginas = totalPaginas,
            TemPaginaAnterior = filtros.PageNumber > 1,
            TemProximaPagina = filtros.PageNumber < totalPaginas,
            QuantidadeRetornada = bebidas.Count,
            OrderBy = filtros.OrderBy,
            Direction = filtros.Direction,
            Dados = bebidas,
            
        };
    }




}
