using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using crudEbancoDist.Data;
using crudEbancoDist8.Idempotency;
using crudEbancoDist8.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit.Abstractions;

namespace crudEbancoDist8.IntegrationTests;

public sealed class CatalogIdempotencyHttpTests(ApiFactory factory, ITestOutputHelper output) : IClassFixture<ApiFactory>
{
    private const string JwtKey = "chave-ficticia-exclusiva-para-testes-123456789";
    private const string Trace = "15d524f84ae94844a19c22b07122d888";
    private const string Drinks = "/api/bebidas";
    private const string Categories = "/api/categorias";
    private const string Batch = "/api/bebidas/lote";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false, false, "/api/categorias", "invalid")]
    [InlineData(false, false, "/api/categorias", "00000000-0000-0000-0000-000000000000")]
    [InlineData(false, false, "/api/categorias", "{d234a710-36d2-4450-b6eb-11c87652b1ea}")]
    [InlineData(false, false, "/api/categorias", " d234a710-36d2-4450-b6eb-11c87652b1ea ")]
    [InlineData(false, false, "/api/categorias", "d234a710-36d2-4450-b6eb-11c87652b1ea,d234a710-36d2-4450-b6eb-11c87652b1ea")]
    [InlineData(true, false, "/api/categorias", null)]
    [InlineData(false, true, "/api/bebidas/lote", null)]
    public async Task InvalidOrRequiredKeyFailsBeforeDatabaseAccess(bool required, bool batch, string path, string? key)
    {
        using var app = Configure(required, batch);
        using var client = Client(app);
        object body = path == Batch ? new[] { Drink("Fixture", 1) } : new { name = "Fixture" };
        using var response = await Post(client, path, body, key);
        await AssertProblem(response, 400, key is null ? "key-required" : "key-invalid");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyAndRepeatedHeaderLinesAreInvalid(bool repeated)
    {
        using var app = Configure();
        var response = await app.Server.SendAsync(context =>
        {
            context.Request.Scheme = "https";
            context.Request.Path = Categories;
            context.Request.Method = "POST";
            context.Request.Headers.Authorization = "Bearer " + Jwt("admin", "Admin");
            context.Request.Headers["Idempotency-Key"] = repeated
                ? new Microsoft.Extensions.Primitives.StringValues([Guid.NewGuid().ToString(), Guid.NewGuid().ToString()])
                : new Microsoft.Extensions.Primitives.StringValues("");
            var body = Encoding.UTF8.GetBytes("""{"name":"Fixture"}""");
            context.Request.Body = new MemoryStream(body);
            context.Request.ContentLength = body.Length;
            context.Request.ContentType = "application/json";
        });
        Assert.Equal(400, response.Response.StatusCode);
        using var problem = await JsonDocument.ParseAsync(response.Response.Body);
        Assert.Equal("urn:codigo-dos-bares:problem:idempotency-key-invalid", problem.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task JwtAuthorizationRunsBeforeHeaderValidationAndCorsKeepsExistingOrigins()
    {
        using var app = Configure(required: true);
        using var client = Client(app, user: null);
        using var noToken = await Post(client, Categories, new { name = "Fixture" }, "invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "invalid-fixture-token");
        using var invalidToken = await Post(client, Categories, new { name = "Fixture" }, "invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, invalidToken.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Jwt("viewer", "User"));
        using var forbidden = await Post(client, Categories, new { name = "Fixture" }, "invalid");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        foreach (var origin in new[] { "http://localhost:5173", "https://unexpected.example.test" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, Drinks);
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", "POST");
            request.Headers.Add("Access-Control-Request-Headers", "Authorization, Content-Type, Idempotency-Key");
            using var response = await client.SendAsync(request);
            if (origin.StartsWith("http://localhost", StringComparison.Ordinal))
            {
                Assert.Equal(origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
                var headers = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers")).ToLowerInvariant();
                Assert.Contains("authorization", headers);
                Assert.Contains("content-type", headers);
                Assert.Contains("idempotency-key", headers);
            }
            else
                Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task AllThreeRoutesReplayExactSnapshotsAfterCatalogChangesAndKeepAuthorization()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        using var app = Configure(required: true, batchRequired: true, db);
        using var client = Client(app);
        var key = Guid.NewGuid().ToString();
        var categoryBody = new { name = "Categoria original" };
        using var category = await Post(client, Categories, categoryBody, key);
        Assert.Equal(HttpStatusCode.OK, category.StatusCode);
        var categoryId = await Id(category);
        var drinkBody = Drink("Bebida original", categoryId);
        using var drink = await Post(client, Drinks, drinkBody, key);
        Assert.Equal(HttpStatusCode.Created, drink.StatusCode);
        Assert.Equal($"/api/Bebidas/{await Id(drink)}", drink.Headers.Location?.OriginalString);
        var batchBody = new[] { Drink("Primeira bebida", categoryId), Drink("Segunda bebida", categoryId) };
        using var batch = await Post(client, Batch, batchBody, key);
        Assert.Equal(HttpStatusCode.Created, batch.StatusCode);
        using var batchJson = JsonDocument.Parse(await batch.Content.ReadAsByteArrayAsync());
        Assert.Equal(new[] { "Primeira bebida", "Segunda bebida" },
            batchJson.RootElement.EnumerateArray().Select(row => row.GetProperty("name").GetString()));
        Assert.Equal(3, await db.CatalogIdempotency.CountAsync());
        Assert.Equal(3, await db.Bebidas.CountAsync());

        await db.Bebidas.ExecuteDeleteAsync();
        await db.Categorias.ExecuteDeleteAsync();
        using var categoryReplay = await Post(client, Categories, categoryBody, key);
        using var drinkReplay = await Post(client, Drinks, drinkBody, key);
        using var batchReplay = await Post(client, Batch, batchBody, key);
        await SameResponse(category, categoryReplay);
        await SameResponse(drink, drinkReplay);
        await SameResponse(batch, batchReplay);
        Assert.Equal(0, await db.Bebidas.CountAsync());
        Assert.Equal(0, await db.Categorias.CountAsync());

        using var otherUser = Client(app, "other-admin");
        using var other = await Post(otherUser, Categories, categoryBody, key);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.NotEqual(categoryId, await Id(other));
        using var reused = await Post(client, Categories, new { name = "Outro conteúdo" }, key);
        await AssertProblem(reused, 409, "key-reused");
        using var noLongerAdmin = Client(app, role: "User");
        using var forbidden = await Post(noLongerAdmin, Categories, categoryBody, key);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task CompatibilityPreservesLegacyWritesAndExistingIfMatchRequirement()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        using var app = Configure(db: db);
        using var client = Client(app);
        using var category = await Post(client, Categories, new { name = "Legacy category" });
        Assert.Equal(HttpStatusCode.OK, category.StatusCode);
        var id = await Id(category);
        using var drink = await Post(client, Drinks, Drink("Legacy drink", id));
        using var batch = await Post(client, Batch, new[] { Drink("Legacy batch", id) });
        Assert.Equal(HttpStatusCode.Created, drink.StatusCode);
        Assert.Equal(HttpStatusCode.Created, batch.StatusCode);
        Assert.NotNull(drink.Headers.Location);
        Assert.Equal(0, await db.CatalogIdempotency.CountAsync());
        using var change = await client.PutAsJsonAsync($"{Categories}/{id}", new { name = "Requires tag" });
        Assert.Equal(428, (int)change.StatusCode);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task SameKeyWaitsOrTimesOutWhileDifferentKeysCanProceed()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var pause = new PauseFirstSave();
        using var app = Configure(db: db, interceptor: pause);
        using var client = Client(app);
        var key = Guid.NewGuid().ToString();
        var body = new { name = "Concurrent category" };
        var pending = Post(client, Categories, body, key);
        await pause.Started.Task.WaitAsync(Deadline);
        try
        {
            using var otherKey = await Post(client, Categories, body, Guid.NewGuid().ToString()).WaitAsync(Deadline);
            Assert.Equal(HttpStatusCode.OK, otherKey.StatusCode);
            using var timeout = await Post(client, Categories, body, key).WaitAsync(Deadline);
            await AssertProblem(timeout, 409, "in-progress");
        }
        finally { pause.Release.TrySetResult(); }
        using var first = await pending.WaitAsync(Deadline);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var replay = await Post(client, Categories, body, key);
        await SameResponse(first, replay);
        Assert.Equal(2, await db.Categorias.CountAsync());
    }

    [RowVersionPersistenceTests.SqlFact]
    public Task RealCommitWithLostAcknowledgmentReturnsPersistedSuccess() => VerifyCommit(committed: true);

    [RowVersionPersistenceTests.SqlFact]
    public Task InconclusiveCommitReturns503AndAllowsSameKeyAfterRollback() => VerifyCommit(committed: false);

    private async Task VerifyCommit(bool committed)
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var failure = new CommitFault(committed);
        using var app = Configure(db: db, interceptor: failure);
        using var client = Client(app);
        var key = Guid.NewGuid().ToString();
        var body = new { name = "Commit fixture" };
        using var first = await Post(client, Categories, body, key);
        if (committed)
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(1, await db.Categorias.CountAsync());
        }
        else
        {
            await AssertProblem(first, 503, "outcome-unknown");
            Assert.Equal(0, await db.Categorias.CountAsync());
            Assert.Equal(0, await db.CatalogIdempotency.CountAsync());
        }
        using var next = await Post(client, Categories, body, key);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        if (committed)
            await SameResponse(first, next);
        Assert.Equal(1, await db.Categorias.CountAsync());
        Assert.Equal(1, await db.CatalogIdempotency.CountAsync());
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task InvalidAndOversizedBatchesLeaveNoPartialWritesAndLegacyCountIsNotRestricted()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var category = new Categoria { Name = new string('\u0001', 100) };
        db.Add(category);
        await db.SaveChangesAsync();
        using var app = Configure(db: db);
        using var client = Client(app);
        var key = Guid.NewGuid().ToString();
        using var invalid = await Post(client, Batch, new[] { Drink("Valid item", category.Id), Drink("Invalid category", category.Id + 99) }, key);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var malformed = await Post(client, Batch, new object?[] { null }, key);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(0, await db.Bebidas.CountAsync());
        Assert.Equal(0, await db.CatalogIdempotency.CountAsync());

        var large = Enumerable.Range(0, 25).Select(_ =>
            Drink(new string('\u0001', 100), category.Id, new string('\u0001', 1000))).ToArray();
        using var oversized = await Post(client, Batch, large, key);
        await AssertProblem(oversized, 413, "response-too-large");
        Assert.Equal(0, await db.Bebidas.CountAsync());
        Assert.Equal(0, await db.CatalogIdempotency.CountAsync());
        using var legacy = await Post(client, Batch, large);
        Assert.Equal(HttpStatusCode.Created, legacy.StatusCode);
        var bytes = Encoding.Unicode.GetByteCount(await legacy.Content.ReadAsStringAsync());
        Assert.True(bytes > 128 * 1024);
        output.WriteLine($"25-item response measured along the legacy HTTP path: {bytes} UTF-16 bytes.");
        Assert.Equal(25, await db.Bebidas.CountAsync());
        Assert.Equal(0, await db.CatalogIdempotency.CountAsync());
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task CompactedKeysProtectAllThreeRoutesAndRecoveryReturnsOriginalReferences()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var clock = new RecoveryClock();
        using var app = Configure(db: db, clock: clock);
        using var client = Client(app);
        using var other = Client(app, "other");
        using var viewer = Client(app, "viewer", "User");
        using var anonymous = Client(app, user: null);
        var key = Guid.NewGuid().ToString();
        var category = new { name = "Tombstone category" };
        using var createdCategory = await Post(client, Categories, category, key);
        Assert.Equal(HttpStatusCode.OK, createdCategory.StatusCode);
        var categoryId = await Id(createdCategory);
        var drink = Drink("Tombstone drink", categoryId);
        var batch = new[] { Drink("First batch item", categoryId), Drink("Second batch item", categoryId) };
        using var createdDrink = await Post(client, Drinks, drink, key);
        using var createdBatch = await Post(client, Batch, batch, key);
        Assert.Equal(HttpStatusCode.Created, createdDrink.StatusCode);
        Assert.Equal(HttpStatusCode.Created, createdBatch.StatusCode);
        var drinkId = await Id(createdDrink);
        using var batchBody = JsonDocument.Parse(await createdBatch.Content.ReadAsByteArrayAsync());
        var batchIds = batchBody.RootElement.EnumerateArray().Select(item => item.GetProperty("id").GetInt32()).ToArray();
        (string Path, object Body, int[] Ids)[] operations =
            [(Categories, category, [categoryId]), (Drinks, drink, [drinkId]), (Batch, batch, batchIds)];

        using var replay = await Post(client, Drinks, drink, key);
        await SameResponse(createdDrink, replay);
        using var active = await Post(client, Drinks + "/recuperacao", drink, key);
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        using var activeBody = JsonDocument.Parse(await active.Content.ReadAsByteArrayAsync());
        Assert.Equal("confirmed", activeBody.RootElement.GetProperty("state").GetString());
        var snapshot = activeBody.RootElement.GetProperty("snapshot");
        Assert.Equal(201, snapshot.GetProperty("statusCode").GetInt32());
        Assert.Equal(createdDrink.Headers.Location!.OriginalString, snapshot.GetProperty("location").GetString());
        Assert.Equal(drinkId, snapshot.GetProperty("body").GetProperty("id").GetInt32());

        using var unauthorized = await Post(anonymous, Drinks + "/recuperacao", drink, key);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var forbidden = await Post(viewer, Drinks + "/recuperacao", drink, key);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var wrongUser = await Post(other, Drinks + "/recuperacao", drink, key);
        await AssertProblem(wrongUser, 503, "outcome-unknown");
        using var missing = await Post(client, Categories + "/recuperacao", category, Guid.NewGuid().ToString());
        await AssertProblem(missing, 503, "outcome-unknown");

        clock.Now = clock.Now.AddHours(49);
        using var expiredBeforeCompaction = await Post(client, Drinks, drink, key);
        await AssertProblem(expiredBeforeCompaction, 409, "key-expired");
        await using (var scope = app.Services.CreateAsyncScope())
            Assert.Equal(3, await scope.ServiceProvider.GetRequiredService<CatalogIdempotencyCleanup>().RunIfDueAsync());

        var ledger = await db.CatalogIdempotency.AsNoTracking().ToListAsync();
        Assert.Equal(3, ledger.Count);
        Assert.All(ledger, row =>
        {
            Assert.Null(row.StatusCode);
            Assert.Null(row.ResponseBody);
            Assert.Null(row.LocationPath);
        });
        foreach (var (path, body, ids) in operations)
        {
            using var late = await Post(client, path, body, key);
            await AssertProblem(late, 409, "key-expired");
            using var recovery = await Post(client, path + "/recuperacao", body, key);
            Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
            Assert.True(recovery.Headers.CacheControl?.NoStore);
            using var receipt = JsonDocument.Parse(await recovery.Content.ReadAsByteArrayAsync());
            Assert.Equal("confirmed-expired", receipt.RootElement.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, receipt.RootElement.GetProperty("snapshot").ValueKind);
            Assert.Equal(ids, receipt.RootElement.GetProperty("resourceIds").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        }
        using var conflict = await Post(client, Drinks + "/recuperacao", Drink("Changed", categoryId), key);
        await AssertProblem(conflict, 409, "key-reused");
        using var conflictPost = await Post(client, Drinks, Drink("Changed", categoryId), key);
        await AssertProblem(conflictPost, 409, "key-reused");
        Assert.Equal(1, await db.Categorias.CountAsync(c => c.Id == categoryId));
        Assert.Equal(3, await db.Bebidas.CountAsync());
        await db.Bebidas.ExecuteDeleteAsync();
        await db.Categorias.Where(c => c.Id == categoryId).ExecuteDeleteAsync();
        using var deleted = await Post(client, Categories + "/recuperacao", category, key);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        using var lateDeleted = await Post(client, Categories, category, key);
        await AssertProblem(lateDeleted, 409, "key-expired");
        Assert.False(await db.Categorias.AnyAsync(c => c.Id == categoryId));
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task ExpiryAndFailureInPostResponseCleanupDoNotChangeCreationOrReplay()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var cleanup = new FailSecondTransaction();
        using var app = Configure(db: db, interceptor: cleanup);
        using var client = Client(app);
        var key = Guid.NewGuid().ToString();
        var body = new { name = "Cleanup fixture" };
        using var first = await Post(client, Categories, body, key);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await cleanup.Failed.Task.WaitAsync(Deadline);
        using var replay = await Post(client, Categories, body, key);
        await SameResponse(first, replay);
        Assert.Equal(3, cleanup.Transactions);
        await db.CatalogIdempotency.ExecuteUpdateAsync(update => update.SetProperty(row => row.ExpiresAtUtc,
            DateTimeOffset.UtcNow.AddDays(-1)));
        using var expired = await Post(client, Categories, body, key);
        await AssertProblem(expired, 409, "key-expired");
        Assert.Equal(1, await db.Categorias.CountAsync());
    }

    private WebApplicationFactory<Program> Configure(bool required = false, bool batchRequired = false,
        AppDbContext? db = null, IInterceptor? interceptor = null, TimeProvider? clock = null) => factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Idempotency:RequireKey", required.ToString());
        builder.UseSetting("Idempotency:RequireBatchKey", batchRequired.ToString());
        builder.UseSetting("Concurrency:RequireIfMatch", "true");
        if (db is not null)
            builder.UseSetting("ConnectionStrings:DefaultConnection", db.Database.GetConnectionString());
        builder.ConfigureTestServices(services =>
        {
            if (clock is not null)
                services.AddSingleton(clock);
            services.PostConfigure<AuthenticationOptions>(auth =>
            {
                auth.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                auth.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                auth.DefaultForbidScheme = JwtBearerDefaults.AuthenticationScheme;
            });
            if (interceptor is not null)
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(interceptor));
        });
    });

    private sealed class RecoveryClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static HttpClient Client(WebApplicationFactory<Program> app, string? user = "admin", string role = "Admin")
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (user is not null)
            client.DefaultRequestHeaders.Authorization = new("Bearer", Jwt(user, role));
        return client;
    }

    private static string Jwt(string user, string role) => new JwtSecurityTokenHandler().WriteToken(
        new JwtSecurityToken("TestIssuer", "TestAudience", [new Claim("sub", user), new Claim("role", role)],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey)),
                SecurityAlgorithms.HmacSha256)));

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, object body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("traceparent", $"00-{Trace}-66a15a0c95d9488a-01");
        if (key is not null)
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static object Drink(string name, int categoryId, string? description = null) =>
        new { name, description, categoryId, price = 12.34m, quantity = 3 };

    private static async Task<int> Id(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        return json.RootElement.GetProperty("id").GetInt32();
    }

    private static async Task SameResponse(HttpResponseMessage first, HttpResponseMessage second)
    {
        Assert.Equal(first.StatusCode, second.StatusCode);
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.Equal(first.Content.Headers.ContentType, second.Content.Headers.ContentType);
        Assert.Equal(await first.Content.ReadAsByteArrayAsync(), await second.Content.ReadAsByteArrayAsync());
    }

    private static async Task AssertProblem(HttpResponseMessage response, int status, string suffix)
    {
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal($"urn:codigo-dos-bares:problem:idempotency-{suffix}", json.RootElement.GetProperty("type").GetString());
        Assert.Equal(Trace, json.RootElement.GetProperty("traceId").GetString());
    }

    private sealed class PauseFirstSave : SaveChangesInterceptor
    {
        private int _calls;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Started.SetResult();
                await Release.Task.WaitAsync(Deadline, cancellationToken);
            }
            return result;
        }
    }

    private sealed class CommitFault(bool committed) : DbTransactionInterceptor
    {
        private int _fault;
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!committed && Interlocked.Increment(ref _fault) == 1)
                throw new TimeoutException("fixture before commit");
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (committed && Interlocked.Increment(ref _fault) == 1)
                throw new TimeoutException("fixture after real commit");
            return Task.CompletedTask;
        }
    }

    private sealed class FailSecondTransaction : DbTransactionInterceptor
    {
        private int _transactions;
        public int Transactions => Volatile.Read(ref _transactions);
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _transactions) == 2)
            {
                Failed.SetResult();
                throw new TimeoutException("fixture cleanup failure");
            }
            return ValueTask.FromResult(result);
        }
    }
}
