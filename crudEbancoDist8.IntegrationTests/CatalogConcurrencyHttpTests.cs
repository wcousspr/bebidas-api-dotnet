using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using crudEbancoDist.Data;
using crudEbancoDist8.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace crudEbancoDist8.IntegrationTests;

public sealed class CatalogConcurrencyHttpTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const string Origin = "http://localhost:5173";
    private const string KnownTrace = "15d524f84ae94844a19c22b07122d888";
    private static byte[] EncodeVersion(uint version)
    {
        var encoded = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(encoded, version);
        return encoded;
    }

    private const string ValidSyntax = "\"v1.AQIDBAUGBwg=.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"";

    [Theory]
    [InlineData("bebidas")]
    [InlineData("categorias")]
    public async Task EditAndMutationPreserveAuthenticationAndAuthorization(string resource)
    {
        using var app = Configure(required: true);
        using var client = Client(app, role: null);
        using var edit = await client.GetAsync($"/api/{resource}/1/edicao");
        Assert.Equal(HttpStatusCode.Unauthorized, edit.StatusCode);
        using var mutation = await Mutate(client, HttpMethod.Delete, $"/api/{resource}/1", "*");
        Assert.Equal(HttpStatusCode.Unauthorized, mutation.StatusCode);

        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "User");
        using var forbiddenEdit = await client.GetAsync($"/api/{resource}/1/edicao");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenEdit.StatusCode);
        using var forbiddenMutation = await Mutate(client, HttpMethod.Delete, $"/api/{resource}/1", "*");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenMutation.StatusCode);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("W/\"v1.AQIDBAUGBwg=.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"")]
    [InlineData(ValidSyntax + ", " + ValidSyntax)]
    [InlineData("v1.AQIDBAUGBwg=.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("\"v1.!!!DBAUGBwg=.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"")]
    [InlineData("\"v1.AQIDBAUGBwgJ.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"")]
    [InlineData("\"v1.AQIDBAUGBwg=.BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB\"")]
    public async Task InvalidHeaderIsRejectedEvenInCompatibilityMode(string tag)
    {
        using var app = Configure(required: false);
        using var client = Client(app);
        using var response = await Mutate(client, HttpMethod.Delete, "/api/bebidas/1", tag);
        await AssertProblem(response, 400, "invalid-if-match");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyOrRepeatedHeaderLinesArePresentButInvalid(bool repeated)
    {
        using var app = Configure(required: false);
        // HttpClient drops empty If-Match values. Set the actual incoming header collection.
        var response = await app.Server.SendAsync(context =>
        {
            context.Request.Scheme = "https";
            context.Request.Path = "/api/bebidas/1";
            context.Request.Method = "DELETE";
            context.Request.Headers[TestAuthHandler.RoleHeader] = "Admin";
            context.Request.Headers.IfMatch = repeated
                ? new Microsoft.Extensions.Primitives.StringValues([ValidSyntax, ValidSyntax])
                : new Microsoft.Extensions.Primitives.StringValues("");
        });
        Assert.Equal(400, response.Response.StatusCode);
    }

    [Theory]
    [InlineData("bebidas", "PUT")]
    [InlineData("bebidas", "DELETE")]
    [InlineData("categorias", "PUT")]
    [InlineData("categorias", "DELETE")]
    public async Task AllFourMutationsRequireHeaderInStrictMode(string resource, string method)
    {
        using var app = Configure(required: true);
        using var client = Client(app);
        using var response = await Mutate(client, new HttpMethod(method), $"/api/{resource}/1",
            body: new { name = "Valid name", price = 2, quantity = 2, categoryId = 1 });
        await AssertProblem(response, 428, "if-match-required");
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task CorsPreflightAllowsIfMatchAndAuthorizationWithoutAddingOrigins()
    {
        using var client = Client(factory);
        foreach (var origin in new[] { Origin, "https://other.example.test" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, "/api/bebidas/1");
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", "PUT");
            request.Headers.Add("Access-Control-Request-Headers", "authorization,if-match,content-type");
            using var response = await client.SendAsync(request);
            if (origin == Origin)
            {
                Assert.Equal(Origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
                var headers = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers")).ToLowerInvariant();
                Assert.Contains("if-match", headers);
                Assert.Contains("authorization", headers);
            }
            else
                Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task DrinkEditUsesPersistedVersionAndExactJson_AndPublicCatalogIsUnchanged()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        using var app = Configure(required: true, db);
        using var client = Client(app);
        var path = $"/api/bebidas/{drink.Id}";
        client.DefaultRequestHeaders.Add("Origin", Origin);
        using var response = await client.GetAsync($"{path}/edicao");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("ETag", string.Join(",", response.Headers.GetValues("Access-Control-Expose-Headers")));
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var tag = response.Headers.ETag!;
        Assert.False(tag.IsWeak);
        Assert.Equal($"\"v2.{Convert.ToBase64String(EncodeVersion(drink.RowVersion))}.{Convert.ToBase64String(SHA256.HashData(bytes))}\"", tag.Tag);
        using var edit = JsonDocument.Parse(bytes);
        Assert.Equal(drink.CategoryId, edit.RootElement.GetProperty("categoryId").GetInt32());
        Assert.Equal(drink.ImageUrl, edit.RootElement.GetProperty("imageUrl").GetString());
        Assert.False(edit.RootElement.TryGetProperty("category", out _));
        Assert.False(edit.RootElement.TryGetProperty("rowVersion", out _));

        var sqlServerTag = tag.Tag.Replace("\"v2.", "\"v1.", StringComparison.Ordinal);
        using var previousProvider = await Mutate(client, HttpMethod.Put, path, sqlServerTag, DrinkBody(drink, 9));
        await AssertProblem(previousProvider, 412, "edit-conflict");

        drink.Category.Name = "Renamed category";
        await db.SaveChangesAsync();
        Assert.Equal(tag.Tag, await ReadTag(client, path));
        using var anonymous = Client(app, role: null);
        using var catalog = await anonymous.GetAsync("/api/bebidas");
        Assert.Equal(HttpStatusCode.OK, catalog.StatusCode);
        using var publicJson = JsonDocument.Parse(await catalog.Content.ReadAsByteArrayAsync());
        Assert.Equal("Renamed category", publicJson.RootElement[0].GetProperty("category").GetString());
        Assert.False(publicJson.RootElement[0].TryGetProperty("categoryId", out _));
        Assert.False(publicJson.RootElement[0].TryGetProperty("rowVersion", out _));
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task PaginatedSearchUsesCaseInsensitiveLiteralSubstringOnPostgres()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        drink.Name = "Coffee %_ Blend";
        db.Bebidas.Add(new Bebidas { Name = "Coffee XX Blend", CategoryId = drink.CategoryId });
        await db.SaveChangesAsync();
        using var app = Configure(required: true, db);
        using var client = Client(app);
        var query = Uri.EscapeDataString("COFFEE %_");
        using var response = await client.GetAsync($"/api/bebidas/paginado?name={query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(drink.Id, Assert.Single(result.RootElement.GetProperty("dados").EnumerateArray()).GetProperty("id").GetInt32());
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task DrinkMutationsProtectVersionInCompatibilityModeIncludingStaleNoOp()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        using var app = Configure(required: false, db);
        using var client = Client(app);
        var path = $"/api/bebidas/{drink.Id}";
        var original = await ReadTag(client, path);
        using var noOp = await Mutate(client, HttpMethod.Put, path, original, DrinkBody(drink, 4));
        Assert.Equal(HttpStatusCode.OK, noOp.StatusCode);
        Assert.Equal(original, await ReadTag(client, path));

        using var update = await Mutate(client, HttpMethod.Put, path, original, DrinkBody(drink, 9));
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.False(update.Headers.Contains("ETag"));
        var current = await ReadTag(client, path);
        Assert.NotEqual(original, current);
        using var staleNoOp = await Mutate(client, HttpMethod.Put, path, original, DrinkBody(drink, 9));
        await AssertProblem(staleNoOp, 412, "edit-conflict");
        using var staleDelete = await Mutate(client, HttpMethod.Delete, path, original);
        await AssertProblem(staleDelete, 412, "edit-conflict");
        using var legacy = await Mutate(client, HttpMethod.Put, path, body: DrinkBody(drink, 11));
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        using var delete = await Mutate(client, HttpMethod.Delete, path, await ReadTag(client, path));
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        using var missing = await Mutate(client, HttpMethod.Delete, path, current);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task CategoryUpdatesAndDeletesDistinguishConcurrencyAndBusinessConflict()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        var free = new Categoria { Name = "Available category" };
        db.Add(free);
        await db.SaveChangesAsync();
        using var app = Configure(required: true, db);
        using var client = Client(app);
        var linkedPath = $"/api/categorias/{drink.CategoryId}";
        using var linked = await Mutate(client, HttpMethod.Delete, linkedPath, await ReadTag(client, linkedPath));
        Assert.Equal(HttpStatusCode.Conflict, linked.StatusCode);

        var freePath = $"/api/categorias/{free.Id}";
        var original = await ReadTag(client, freePath);
        using var update = await Mutate(client, HttpMethod.Put, freePath, original, new { name = "Updated name" });
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);
        using var staleUpdate = await Mutate(client, HttpMethod.Put, freePath, original, new { name = "Stale name" });
        await AssertProblem(staleUpdate, 412, "edit-conflict");
        using var staleDelete = await Mutate(client, HttpMethod.Delete, freePath, original);
        await AssertProblem(staleDelete, 412, "edit-conflict");
        using var delete = await Mutate(client, HttpMethod.Delete, freePath, await ReadTag(client, freePath));
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }

    [RowVersionPersistenceTests.SqlFact]
    public Task DeleteDetectsACompetingUpdateBetweenCheckAndSave() => VerifyRace(removeCompetitor: false);

    [RowVersionPersistenceTests.SqlFact]
    public Task UpdateDetectsACompetingDeleteBetweenCheckAndSave() => VerifyRace(removeCompetitor: true);

    [RowVersionPersistenceTests.SqlFact]
    public async Task CategoryLinkedAfterInitialCheckStillReturnsBusinessConflict()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var category = new Categoria { Name = "Initially empty" };
        db.Add(category);
        await db.SaveChangesAsync();
        var interceptor = new BeforeSave(async () =>
        {
            db.Add(new Bebidas { Name = "New drink", CategoryId = category.Id, Price = 2 });
            await db.SaveChangesAsync();
        });
        using var app = Configure(required: true, db, interceptor);
        using var client = Client(app);
        var path = $"/api/categorias/{category.Id}";
        using var response = await Mutate(client, HttpMethod.Delete, path, await ReadTag(client, path));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.True(await db.Categorias.AsNoTracking().AnyAsync(item => item.Id == category.Id));
        Assert.True(await db.Bebidas.AsNoTracking().AnyAsync(item => item.CategoryId == category.Id));
    }

    private async Task VerifyRace(bool removeCompetitor)
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        var interceptor = new BeforeSave(async () =>
        {
            var match = db.Bebidas.Where(item => item.Id == drink.Id);
            var changed = removeCompetitor ? await match.ExecuteDeleteAsync()
                : await match.ExecuteUpdateAsync(set => set.SetProperty(item => item.Quantity, 77));
            Assert.Equal(1, changed);
        });
        using var app = Configure(required: true, db, interceptor);
        using var client = Client(app);
        var path = $"/api/bebidas/{drink.Id}";
        var tag = await ReadTag(client, path);
        using var response = removeCompetitor
            ? await Mutate(client, HttpMethod.Put, path, tag, DrinkBody(drink, 12))
            : await Mutate(client, HttpMethod.Delete, path, tag);
        await AssertProblem(response, 412, "edit-conflict");
        var persisted = await db.Bebidas.AsNoTracking().SingleOrDefaultAsync();
        if (removeCompetitor)
            Assert.Null(persisted);
        else
            Assert.Equal(77, persisted?.Quantity);
    }

    private WebApplicationFactory<Program> Configure(bool required, AppDbContext? sql = null,
        SaveChangesInterceptor? interceptor = null) => factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Concurrency:RequireIfMatch", required ? "true" : "false");
        if (sql is not null)
            builder.UseSetting("ConnectionStrings:DefaultConnection", sql.Database.GetConnectionString());
        if (interceptor is not null)
            builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(interceptor)));
    });

    private static HttpClient Client(WebApplicationFactory<Program> app, string? role = "Admin")
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (role is not null)
            client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, role);
        return client;
    }

    private static async Task<HttpResponseMessage> Mutate(HttpClient client, HttpMethod method, string path,
        string? tag = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("traceparent", $"00-{KnownTrace}-66a15a0c95d9488a-01");
        if (tag is not null)
            Assert.True(request.Headers.TryAddWithoutValidation("If-Match", tag));
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static async Task AssertProblem(HttpResponseMessage response, int status, string code)
    {
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal($"urn:codigo-dos-bares:problem:{code}", json.RootElement.GetProperty("type").GetString());
        Assert.Equal(KnownTrace, json.RootElement.GetProperty("traceId").GetString());
    }

    private static async Task<string> ReadTag(HttpClient client, string path)
    {
        using var edit = await client.GetAsync($"{path}/edicao");
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        return Assert.IsType<System.Net.Http.Headers.EntityTagHeaderValue>(edit.Headers.ETag).Tag;
    }

    private static async Task<Bebidas> Seed(AppDbContext db)
    {
        var drink = new Bebidas
        {
            Name = "Fixture drink", Quantity = 4, Price = 8, Category = new Categoria { Name = "Fixture category" },
            ImageUrl = "https://example.test/fixture.png", ImagePublicId = "fixture/image"
        };
        db.Add(drink);
        await db.SaveChangesAsync();
        return drink;
    }

    private static object DrinkBody(Bebidas drink, int quantity) => new
    {
        drink.Name, drink.Description, drink.Price, Quantity = quantity, drink.CategoryId
    };

    private sealed class BeforeSave(Func<Task> replace) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await replace();
            return result;
        }
    }
}
