namespace crudEbancoDist8.Idempotency;

public enum CatalogOperation : short
{
    CreateDrink = 1, CreateCategory = 2, CreateDrinkBatch = 3
}

public sealed class CatalogIdempotency
{
    public required string UserId { get; init; }
    public CatalogOperation Operation { get; init; }
    public Guid Key { get; init; }
    public required byte[] RequestHash { get; init; }
    public byte HashVersion { get; init; }
    public short? StatusCode { get; init; }
    public string? ResponseBody { get; init; }
    public string? LocationPath { get; init; }
    public string? ResourceIdsJson { get; init; }
    public DateTimeOffset ConfirmedAtUtc { get; init; }
    public DateTimeOffset ExpiresAtUtc { get; init; }
}

public sealed record CatalogCreationSnapshot(short StatusCode, string ResponseBody, string? LocationPath = null);

public enum CatalogExecutionOutcome
{
    Created, Replayed, Incompatible, Expired, InProgress, RolledBack, OutcomeUnknown
}

public sealed record CatalogConfirmation(DateTimeOffset ConfirmedAtUtc, DateTimeOffset ExpiresAtUtc, int[]? ResourceIds);

public sealed record CatalogExecutionResult(CatalogExecutionOutcome Outcome, CatalogCreationSnapshot? Snapshot = null,
    CatalogConfirmation? Confirmation = null);
