using crudEbancoDist.Data;
using crudEbancoDist8.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static System.Net.WebRequestMethods;
using crudEbancoDist8.DTOs;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using crudEbancoDist8.Authorization;
using crudEbancoDist8.Concurrency;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using crudEbancoDist8.Idempotency;
using crudEbancoDist8.Services;


namespace crudEbancoDist8.Controllers

{
    [ApiController]
    [Authorize(Roles = AppRoles.Admin)]
    [Route("api/[controller]")]
    public class CategoriasController : ControllerBase
    {

        private readonly AppDbContext _context;
        private readonly bool _requireIfMatch;
        private readonly CatalogCreationHttp? _idempotency;

        public CategoriasController(AppDbContext context, IOptions<ConcurrencyOptions>? concurrency = null,
            CatalogCreationHttp? idempotency = null)
        {
            _context = context;
            _requireIfMatch = concurrency?.Value.RequireIfMatch ?? false;
            _idempotency = idempotency;
        }

        
        [HttpGet]
        [AllowAnonymous]

        public async Task<ActionResult<IEnumerable<ReadCategoriasDto>>> GetCategorias()
        {
            var categorias = await _context.Categorias
                .Select(c => new ReadCategoriasDto { Name = c.Name, Id = c.Id })
                .ToListAsync();
            return categorias;
        }

        [Authorize(Roles = AppRoles.Admin)]
        [HttpPost]

        public async Task<IActionResult> CreateCategoria([FromBody] CreateCategoriasDto categoriaDto)
        {
            if (_idempotency is not null && await _idempotency.CategoryAsync(this, categoriaDto) is { } keyed)
                return keyed;

            var categoria = await CatalogCreation.CategoryAsync(_context, categoriaDto);
            return Ok(categoria);
        }

        [Authorize(Roles = AppRoles.Admin)]
        [HttpPost("recuperacao")]
        public Task<ActionResult> RecoverCategoria([FromServices] CatalogCreationHttp idempotency,
            [FromBody] CreateCategoriasDto dto) =>
            idempotency.RecoverAsync(this, CatalogOperation.CreateCategory, () => CatalogFingerprint.Category(dto));

        [Authorize(Roles = AppRoles.Admin)]
        [HttpGet("{id}")]

        public async Task<ActionResult<ReadCategoriasDto>> GetCategoria(int id)
        {
            var categoria = await _context.Categorias
                .Where(c => c.Id == id)
                .Select(c => new ReadCategoriasDto { Name = c.Name, Id = c.Id })
                .FirstOrDefaultAsync();


            if (categoria == null)
            {
                return NotFound();
            }
            return Ok(categoria);
        }

        [HttpGet("{id:int}/edicao")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> GetCategoriaForEdit(int id)
        {
            var categoria = await _context.Categorias.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id);
            return categoria is null ? NotFound() : CatalogConcurrency.EditResponse(this,
                new EditSnapshot<CategoriaEdicaoDto>(CategoriaEdicaoDto.From(categoria), categoria.RowVersion));
        }

        [Authorize(Roles = AppRoles.Admin)]
        [HttpPut("{id}")]

        public async Task<IActionResult> UpdateCategoria(int id, [FromBody] UpdateCategoriasDto categoriaDto)
        {
            if (CatalogConcurrency.ReadIfMatch(this, _requireIfMatch, out var precondition) is { } invalid)
                return invalid;

            var categoria = await _context.Categorias.FindAsync(id);
            if (categoria == null)
            {
                return NotFound();
            }
            try
            {
                CheckVersion(categoria, precondition);
                categoria.Name = categoriaDto.Name;
                await _context.SaveChangesAsync();
            }
            catch (Exception error) when (error is StaleEditException or DbUpdateConcurrencyException)
            {
                return CatalogConcurrency.Stale(this);
            }
            return NoContent();
        }

        [Authorize(Roles = AppRoles.Admin)]
        [HttpDelete("{id:int}")]
        public async Task<IActionResult> DeleteCategoria(int id)
        {
            if (id <= 0)
            {
                return BadRequest(new
                {
                    message = "O identificador deve ser maior que zero."
                });
            }

            if (CatalogConcurrency.ReadIfMatch(this, _requireIfMatch, out var precondition) is { } invalid)
                return invalid;

            var categoria = await _context.Categorias
                .FirstOrDefaultAsync(c => c.Id == id);

            if (categoria is null)
            {
                return NotFound(new
                {
                    message = "Categoria não encontrada."
                });
            }

            try
            {
                CheckVersion(categoria, precondition);
                if (await _context.Bebidas.AnyAsync(b => b.CategoryId == id))
                    return CategoryInUse();
                _context.Categorias.Remove(categoria);
                await _context.SaveChangesAsync();
            }
            catch (Exception error) when (error is StaleEditException or DbUpdateConcurrencyException)
            {
                return CatalogConcurrency.Stale(this);
            }
            catch (DbUpdateException error) when (error.InnerException is SqlException sql &&
                sql.Errors.Cast<SqlError>().Any(e => e.Number == 547 &&
                    e.Message.Contains("FK_Bebidas_Categorias_CategoryId", StringComparison.Ordinal)))
            {
                return CategoryInUse();
            }

            return NoContent();
        }

        private void CheckVersion(Categoria categoria, EditPrecondition? precondition)
        {
            if (precondition is not null)
                CatalogConcurrency.Verify(precondition, _context.Entry(categoria).Property(c => c.RowVersion),
                    CategoriaEdicaoDto.From(categoria));
        }

        private ConflictObjectResult CategoryInUse() =>
            Conflict(new { message = "Não é possível excluir uma categoria que possui bebidas." });

    }
}
