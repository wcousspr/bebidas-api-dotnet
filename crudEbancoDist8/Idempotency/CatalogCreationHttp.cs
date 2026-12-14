using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using AutoMapper;
using crudEbancoDist.Data;
using crudEbancoDist8.DTOs;
using crudEbancoDist8.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.Extensions.Options;

namespace crudEbancoDist8.Idempotency;

public sealed class IdempotencyOptions
{
    public bool RequireKey { get; set; }
    public bool RequireBatchKey { get; set; }
}

public sealed class CatalogCreationHttp(
    CatalogIdempotencyExecutor executor, IMapper mapper, IOptions<MvcOptions> mvc,
    IOptions<IdempotencyOptions> options, IServiceScopeFactory scopes, IHostApplicationLifetime lifetime,
    ILogger<CatalogCreationHttp> logger)
{
    public Task<ActionResult?> DrinkAsync(ControllerBase controller, CreateBebidaDto dto) =>
        RunAsync(controller, CatalogOperation.CreateDrink, () => CatalogFingerprint.Drink(dto),
            async (db, token) =>
            {
                var body = await CatalogCreation.DrinkAsync(db, mapper, dto, token);
                return body is null ? null : Capture(201, body,
                    $"/api/Bebidas/{body.Id.ToString(CultureInfo.InvariantCulture)}");
            },
            () => controller.BadRequest(new { message = $"A categoria de ID {dto.CategoryId} não existe." }));

    public Task<ActionResult?> CategoryAsync(ControllerBase controller, CreateCategoriasDto dto) =>
        RunAsync(controller, CatalogOperation.CreateCategory, () => CatalogFingerprint.Category(dto),
            async (db, token) => Capture(200, await CatalogCreation.CategoryAsync(db, dto, token)),
            () => throw new InvalidOperationException("Category creation must provide a result."));

    public Task<ActionResult?> BatchAsync(ControllerBase controller, List<CreateBebidaDto> dtos) =>
        RunAsync(controller, CatalogOperation.CreateDrinkBatch, () => CatalogFingerprint.Batch(dtos),
            async (db, token) =>
            {
                var body = await CatalogCreation.BatchAsync(db, mapper, dtos, token);
                return body is null ? null : Capture(201, body);
            },
            () => controller.BadRequest(new { message = "Uma ou mais bebidas não puderam ser criadas." }));

    private static ActionResult? ReadScope(ControllerBase controller, CatalogOperation operation, bool required,
        out CatalogKey? scope)
    {
        scope = null;
        var context = controller.ControllerContext.HttpContext;
        if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var headers))
            return required ? Problem(controller, 400, "key-required", "Envie o cabeçalho Idempotency-Key.") : null;

        if (headers.Count != 1 || headers[0] is not { Length: 36 } value ||
            !Guid.TryParseExact(value, "D", out var key) || key == Guid.Empty ||
            !string.Equals(value, key.ToString("D"), StringComparison.OrdinalIgnoreCase))
            return Problem(controller, 400, "key-invalid", "Envie um único UUID válido no cabeçalho Idempotency-Key.");

        var userId = context.User.Identities.Where(identity => identity.IsAuthenticated)
            .Select(identity => identity.FindFirst(ClaimTypes.NameIdentifier)?.Value)
            .FirstOrDefault(id => id is not null);
        if (userId is null)
            return controller.Forbid();
        try
        {
            var candidate = new CatalogKey(userId, operation, key);
            candidate.Validate();
            scope = candidate;
        }
        catch (ArgumentException)
        {
            return controller.Forbid();
        }
        return null;
    }

    public async Task<ActionResult> RecoverAsync(ControllerBase controller, CatalogOperation operation,
        Func<CatalogFingerprint> fingerprint)
    {
        controller.Response.Headers.CacheControl = "no-store";
        if (ReadScope(controller, operation, true, out var scope) is { } error)
            return error;
        var identity = scope!.Value;
        var result = await executor.RecoverAsync(identity.UserId, identity.Key, fingerprint(),
            controller.HttpContext.RequestAborted);
        if (result.Confirmation is { } confirmation)
        {
            var snapshot = result.Snapshot;
            return controller.Ok(new
            {
                state = snapshot is null ? "confirmed-expired" : "confirmed",
                confirmation.ConfirmedAtUtc,
                confirmation.ExpiresAtUtc,
                confirmation.ResourceIds,
                snapshot = snapshot is null ? null : new
                {
                    snapshot.StatusCode,
                    location = snapshot.LocationPath,
                    body = JsonSerializer.Deserialize<JsonElement>(snapshot.ResponseBody)
                }
            });
        }
        return Failure(controller, result.Outcome);
    }

    private async Task<ActionResult?> RunAsync(ControllerBase controller, CatalogOperation operation,
        Func<CatalogFingerprint> fingerprint,
        Func<AppDbContext, CancellationToken, Task<CatalogCreationSnapshot?>> create,
        Func<ActionResult> businessRejection)
    {
        var required = operation == CatalogOperation.CreateDrinkBatch
            ? options.Value.RequireBatchKey : options.Value.RequireKey;
        var rejection = ReadScope(controller, operation, required, out var scope);
        if (rejection is not null || scope is null)
            return rejection;
        var context = controller.HttpContext;
        CatalogExecutionResult result;
        try
        {
            result = await executor.ExecuteAsync(scope.Value.UserId, scope.Value.Key, fingerprint(), create, context.RequestAborted);
        }
        catch (SnapshotTooLarge)
        {
            return Problem(controller, 413, "response-too-large",
                "A resposta excederia o limite de idempotência. Nenhum item foi criado. Reduza o lote ou o conteúdo.");
        }
        var level = result.Outcome is CatalogExecutionOutcome.Incompatible or CatalogExecutionOutcome.InProgress
            or CatalogExecutionOutcome.Expired or CatalogExecutionOutcome.OutcomeUnknown ? LogLevel.Warning : LogLevel.Information;
        logger.Log(level, "Criação de catálogo com idempotência. Operação: {Operation}. Resultado: {Outcome}.",
            operation, result.Outcome);

        switch (result.Outcome)
        {
            case CatalogExecutionOutcome.Created:
                // Run after the response, in a scope owned by the callback. No detached work.
                var scopeFactory = scopes;
                var cleanupLogger = logger;
                var stopping = lifetime.ApplicationStopping;
                context.Response.OnCompleted(() => CleanupAsync(scopeFactory, cleanupLogger, stopping));
                logger.LogDebug(new EventId(3100, "CatalogCleanupScheduled"), "Limpeza oportunista agendada.");
                return Replay(controller, result.Snapshot!);
            case CatalogExecutionOutcome.Replayed:
                return Replay(controller, result.Snapshot!);
            case CatalogExecutionOutcome.RolledBack:
                return businessRejection();
            default:
                return Failure(controller, result.Outcome);
        }
    }

    private static ActionResult Failure(ControllerBase controller, CatalogExecutionOutcome outcome)
    {
        switch (outcome)
        {
            case CatalogExecutionOutcome.Incompatible:
                return Problem(controller, 409, "key-reused", "A chave já foi usada com outro conteúdo.");
            case CatalogExecutionOutcome.InProgress:
                return Problem(controller, 409, "in-progress", "A criação está em andamento. Tente novamente com a mesma chave e conteúdo.");
            case CatalogExecutionOutcome.Expired:
                return Problem(controller, 409, "key-expired", "O resultado original expirou. Consulte a rota de recuperação com a mesma chave.");
            case CatalogExecutionOutcome.OutcomeUnknown:
                return Problem(controller, 503, "outcome-unknown", "Não foi possível confirmar a criação. Preserve a chave e o conteúdo.");
            default:
                throw new InvalidOperationException("Unexpected catalog execution outcome.");
        }
    }

    private CatalogCreationSnapshot Capture<T>(short status, T body, string? location = null)
    {
        var formatter = mvc.Value.OutputFormatters.OfType<SystemTextJsonOutputFormatter>().First();
        var json = JsonSerializer.Serialize(body, formatter.SerializerOptions);
        if (json.Length > CatalogIdempotencyMapping.SnapshotBytes / sizeof(char))
            throw new SnapshotTooLarge();
        return new(status, json, location);
    }

    private static ContentResult Replay(ControllerBase controller, CatalogCreationSnapshot snapshot)
    {
        controller.Response.Headers.CacheControl = "no-store";
        if (snapshot.LocationPath is not null)
            controller.Response.Headers.Location = snapshot.LocationPath;
        return new ContentResult { StatusCode = snapshot.StatusCode, ContentType = "application/json; charset=utf-8",
            Content = snapshot.ResponseBody };
    }

    private static ObjectResult Problem(ControllerBase controller, int status, string type, string title)
    {
        controller.Response.Headers.CacheControl = "no-store";
        return controller.Problem(statusCode: status, type: $"urn:codigo-dos-bares:problem:idempotency-{type}", title: title);
    }

    private static async Task CleanupAsync(IServiceScopeFactory scopes, ILogger logger, CancellationToken stopping)
    {
        logger.LogDebug(new EventId(3101, "CatalogCleanupStarted"), "Callback de limpeza oportunista iniciado.");
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CatalogIdempotencyCleanup>().RunIfDueAsync(stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            logger.LogWarning("Limpeza oportunista de idempotência sem confirmação. Tipo: {ErrorType}.", error.GetType().Name);
        }
    }

    private sealed class SnapshotTooLarge : Exception;
}
