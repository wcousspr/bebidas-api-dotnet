using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using crudEbancoDist.Data;
using crudEbancoDist8.Interface;
using crudEbancoDist8.Interfaces;
using crudEbancoDist8.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace crudEbancoDist8.IntegrationTests;

public sealed class ImageConcurrencyHttpTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const string Previous = "fixture/previous";
    private const string Trace = "15d524f84ae94844a19c22b07122d888";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AuthorizationAndInvalidOrMissingHeadersNeverReachStorage()
    {
        var storage = new FakeStorage();
        using var app = Configure(storage, required: true);
        using var anonymous = Client(app, null);
        using var rejected = await Upload(anonymous, 1, "*");
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        using var user = Client(app, "User");
        using var forbidden = await Upload(user, 1, "*");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var admin = Client(app);
        using var missing = await Upload(admin, 1);
        await AssertProblem(missing, 428, "if-match-required");
        using var invalid = await Upload(admin, 1, "*");
        await AssertProblem(invalid, 400, "invalid-if-match");
        Assert.Empty(storage.Uploads);
        Assert.Empty(storage.Deletes);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task UploadUsesParentTagAndReturnsExistingContractAndNewEditVersion()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        var storage = new FakeStorage();
        using var app = Configure(storage, required: false, db);
        using var client = Client(app);
        var tag = await ReadTag(client, drink.Id);
        using var success = await Upload(client, drink.Id, tag);
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        var newId = Assert.Single(storage.Uploads);
        using var body = JsonDocument.Parse(await success.Content.ReadAsByteArrayAsync());
        Assert.Equal(new[] { "imageUrl", "mensagem" }, body.RootElement.EnumerateObject().Select(x => x.Name).Order());
        Assert.Equal(FakeStorage.Image(newId).Url, body.RootElement.GetProperty("imageUrl").GetString());
        Assert.NotEqual(tag, await ReadTag(client, drink.Id));
        Assert.Empty(storage.Deletes);
        Assert.True(storage.IsAvailable(Previous));
        Assert.True(storage.IsAvailable(newId));

        using var stale = await Upload(client, drink.Id, tag);
        await AssertProblem(stale, 412, "edit-conflict");
        using var absent = await Upload(client, drink.Id + 100, tag);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Single(storage.Uploads);
        Assert.Empty(storage.Deletes);

        using var anonymous = Client(app, null);
        using var catalog = await anonymous.GetAsync("/api/bebidas");
        Assert.Equal(HttpStatusCode.OK, catalog.StatusCode);
        using var listed = JsonDocument.Parse(await catalog.Content.ReadAsByteArrayAsync());
        Assert.Equal(FakeStorage.Image(newId).Url, listed.RootElement[0].GetProperty("imageUrl").GetString());
        Assert.False(listed.RootElement[0].TryGetProperty("rowVersion", out _));

        using var legacy = await Upload(client, drink.Id);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        var secondId = Assert.Single(storage.Uploads.Where(id => id != newId));
        Assert.Equal(secondId, (await ReadDrink(db))!.ImagePublicId);
        Assert.True(storage.IsAvailable(secondId));
        Assert.True(storage.IsAvailable(newId));
        Assert.True(storage.IsAvailable(Previous));
        Assert.Empty(storage.Deletes);
    }

    [RowVersionPersistenceTests.SqlFact]
    public Task ReplacementPreservesImageSharedByLegacyUrl() => VerifySharedImage(sharedPublicId: null);

    [RowVersionPersistenceTests.SqlFact]
    public Task ReplacementPreservesImageSharedByPublicId() => VerifySharedImage(sharedPublicId: Previous);

    private async Task VerifySharedImage(string? sharedPublicId)
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        var shared = new Bebidas
        {
            Name = "Shared image drink", Price = 12, Quantity = 3, CategoryId = drink.CategoryId,
            ImageUrl = drink.ImageUrl, ImagePublicId = sharedPublicId
        };
        db.Add(shared);
        await db.SaveChangesAsync();
        var storage = new FakeStorage();
        using var app = Configure(storage, required: true, db);
        using var client = Client(app);

        using var response = await Upload(client, drink.Id, await ReadTag(client, drink.Id));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var uploaded = Assert.Single(storage.Uploads);
        var replaced = await db.Bebidas.AsNoTracking().SingleAsync(b => b.Id == drink.Id);
        var unchanged = await db.Bebidas.AsNoTracking().SingleAsync(b => b.Id == shared.Id);
        Assert.Equal(uploaded, replaced.ImagePublicId);
        Assert.Equal(FakeStorage.Image(uploaded).Url, replaced.ImageUrl);
        Assert.Equal(sharedPublicId, unchanged.ImagePublicId);
        Assert.Equal(FakeStorage.Image(Previous).Url, unchanged.ImageUrl);
        Assert.True(storage.IsAvailable(uploaded));
        Assert.True(storage.IsAvailable(Previous));
        Assert.Empty(storage.Deletes);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task TwoUploadsUseDifferentAssetsAndOnlyLosingUploadIsCompensated()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        var pause = new UploadPause();
        var ordinal = 0;
        var storage = new FakeStorage
        {
            OnUpload = (id, token) => Interlocked.Increment(ref ordinal) == 1
                ? pause.Hold(id, token) : Task.FromResult(FakeStorage.Image(id))
        };
        using var app = Configure(storage, required: true, db);
        using var client = Client(app);
        var tag = await ReadTag(client, drink.Id);
        var first = Upload(client, drink.Id, tag);
        var loser = await pause.Started.Task.WaitAsync(Deadline);
        try
        {
            using var winnerResponse = await Upload(client, drink.Id, tag);
            Assert.Equal(HttpStatusCode.OK, winnerResponse.StatusCode);
        }
        finally { pause.Release.TrySetResult(); }
        using var loserResponse = await first.WaitAsync(Deadline);
        await AssertProblem(loserResponse, 412, "edit-conflict");

        var winner = Assert.Single(storage.Uploads.Where(id => id != loser));
        Assert.Equal(winner, (await ReadDrink(db))!.ImagePublicId);
        Assert.Equal(loser, Assert.Single(storage.Deletes));
        Assert.False(storage.IsAvailable(loser));
        Assert.True(storage.IsAvailable(winner));
        Assert.True(storage.IsAvailable(Previous));
    }

    [RowVersionPersistenceTests.SqlFact]
    public Task UploadAgainstPutPreservesWinnerEvenIfCompensationFails() => VerifyCompetingWrite(delete: false);

    [RowVersionPersistenceTests.SqlFact]
    public Task UploadAgainstDeleteCompensatesOnlyTheNewAsset() => VerifyCompetingWrite(delete: true);

    private async Task VerifyCompetingWrite(bool delete)
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        var pause = new UploadPause();
        var storage = new FakeStorage { OnUpload = pause.Hold };
        if (!delete)
            storage.OnDelete = (_, _) => throw new IOException("private storage detail");
        using var app = Configure(storage, required: true, db);
        using var client = Client(app);
        var tag = await ReadTag(client, drink.Id);
        var upload = Upload(client, drink.Id, tag);
        var loser = await pause.Started.Task.WaitAsync(Deadline);
        try
        {
            using var competitor = new HttpRequestMessage(delete ? HttpMethod.Delete : HttpMethod.Put, $"/api/bebidas/{drink.Id}");
            competitor.Headers.TryAddWithoutValidation("If-Match", tag);
            if (!delete)
                competitor.Content = JsonContent.Create(new { drink.Name, drink.Price, quantity = 99, drink.CategoryId });
            using var success = await client.SendAsync(competitor);
            Assert.Equal(delete ? HttpStatusCode.NoContent : HttpStatusCode.OK, success.StatusCode);
        }
        finally { pause.Release.TrySetResult(); }
        using var response = await upload.WaitAsync(Deadline);
        await AssertProblem(response, 412, "edit-conflict");
        Assert.DoesNotContain("private storage detail", await response.Content.ReadAsStringAsync());
        Assert.Equal(loser, Assert.Single(storage.Deletes));
        Assert.Equal(!delete, storage.IsAvailable(loser));
        Assert.True(storage.IsAvailable(Previous));
        var final = await ReadDrink(db);
        if (delete)
            Assert.Null(final);
        else
        {
            Assert.Equal(99, final!.Quantity);
            Assert.Equal(Previous, final.ImagePublicId);
        }
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task ProviderFailureDoesNotWriteOrDeleteAssets()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        var storage = new FakeStorage { OnUpload = (_, _) => throw new IOException("private provider detail") };
        using var app = Configure(storage, required: false, db);
        using var client = Client(app);
        using var response = await Upload(client, drink.Id);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("private provider detail", await response.Content.ReadAsStringAsync());
        Assert.Equal(Previous, (await ReadDrink(db))!.ImagePublicId);
        Assert.Empty(storage.Deletes);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task CancellationAfterUploadButBeforeSaveCompensatesWithIndependentToken()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        using var request = new CancellationTokenSource();
        var storage = new FakeStorage
        {
            OnUpload = (id, _) =>
            {
                request.Cancel();
                return Task.FromResult(FakeStorage.Image(id));
            },
            OnDelete = (_, token) =>
            {
                Assert.True(token.CanBeCanceled);
                Assert.False(token.IsCancellationRequested);
                return Task.CompletedTask;
            }
        };
        using var app = Configure(storage, required: false, db);
        await using var scope = app.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IBebidasService>();
        await using var bytes = new MemoryStream([1, 2, 3]);
        var form = new FormFile(bytes, 0, bytes.Length, "file", "test.png");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.UploadImageAsync(drink.Id, form, request.Token));
        Assert.Equal(Assert.Single(storage.Uploads), Assert.Single(storage.Deletes));
        Assert.Equal(Previous, (await ReadDrink(db))!.ImagePublicId);
        Assert.True(storage.IsAvailable(Previous));
    }

    [RowVersionPersistenceTests.SqlFact]
    public Task LostCommitAcknowledgmentIsReconciledWithoutRetryingTheWrite() => VerifyUncertainSave(committed: true);

    [RowVersionPersistenceTests.SqlFact]
    public Task InconclusiveReconciliationPreservesNewAssetWithoutRetryingTheWrite() => VerifyUncertainSave(committed: false);

    private async Task VerifyUncertainSave(bool committed)
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var drink = await Seed(db);
        var storage = new FakeStorage();
        var interceptor = new UncertainSave(committed);
        using var app = Configure(storage, required: true, db, interceptor);
        using var client = Client(app);
        using var response = await Upload(client, drink.Id, await ReadTag(client, drink.Id));
        Assert.Equal(committed ? HttpStatusCode.OK : HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, interceptor.Saves);
        var uploaded = Assert.Single(storage.Uploads);
        Assert.Empty(storage.Deletes);
        Assert.Equal(committed ? uploaded : Previous, (await ReadDrink(db))!.ImagePublicId);
        Assert.True(storage.IsAvailable(uploaded));
        Assert.True(storage.IsAvailable(Previous));
    }

    private WebApplicationFactory<Program> Configure(FakeStorage storage, bool required, AppDbContext? db = null,
        SaveChangesInterceptor? interceptor = null) => factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Concurrency:RequireIfMatch", required ? "true" : "false");
        if (db is not null)
            builder.UseSetting("ConnectionStrings:DefaultConnection", db.Database.GetConnectionString());
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IImageStorageService>();
            services.AddSingleton<IImageStorageService>(storage);
            if (interceptor is not null)
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(interceptor));
        });
    });

    private static HttpClient Client(WebApplicationFactory<Program> app, string? role = "Admin")
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (role is not null)
            client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, role);
        return client;
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, int id, string? tag = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new("image/png");
        form.Add(file, "file", "fixture.png");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/bebidas/{id}/imagem") { Content = form };
        request.Headers.Add("traceparent", $"00-{Trace}-66a15a0c95d9488a-01");
        if (tag is not null)
            request.Headers.TryAddWithoutValidation("If-Match", tag);
        return await client.SendAsync(request);
    }

    private static async Task AssertProblem(HttpResponseMessage response, int status, string code)
    {
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal($"urn:codigo-dos-bares:problem:{code}", json.RootElement.GetProperty("type").GetString());
        Assert.Equal(Trace, json.RootElement.GetProperty("traceId").GetString());
    }

    private static async Task<string> ReadTag(HttpClient client, int id)
    {
        using var response = await client.GetAsync($"/api/bebidas/{id}/edicao");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag!.Tag;
    }

    private static async Task<Bebidas> Seed(AppDbContext db)
    {
        var drink = new Bebidas { Name = "Fixture drink", Price = 10, Quantity = 2,
            Category = new Categoria { Name = "Fixture category" }, ImagePublicId = Previous,
            ImageUrl = FakeStorage.Image(Previous).Url };
        db.Add(drink);
        await db.SaveChangesAsync();
        return drink;
    }

    private static Task<Bebidas?> ReadDrink(AppDbContext db) => db.Bebidas.AsNoTracking().SingleOrDefaultAsync();

    private sealed class FakeStorage : IImageStorageService
    {
        private readonly ConcurrentDictionary<string, StoredImageResult> _assets = new()
        {
            [Previous] = Image(Previous)
        };

        public ConcurrentQueue<string> Uploads { get; } = new();
        public ConcurrentQueue<string> Deletes { get; } = new();
        public Func<string, CancellationToken, Task<StoredImageResult>>? OnUpload { get; init; }
        public Func<string, CancellationToken, Task>? OnDelete { get; set; }
        public static StoredImageResult Image(string id) => new($"https://example.test/{id}.png", id);
        public bool IsAvailable(string id) => _assets.ContainsKey(id);

        public async Task<StoredImageResult> UploadAsync(IFormFile file, string publicId, CancellationToken cancellationToken)
        {
            Uploads.Enqueue(publicId);
            var asset = OnUpload is null ? Image(publicId) : await OnUpload(publicId, cancellationToken);
            Assert.True(_assets.TryAdd(publicId, asset));
            return asset;
        }

        public async Task DeleteAsync(string publicId, CancellationToken cancellationToken)
        {
            Deletes.Enqueue(publicId);
            if (OnDelete is not null)
                await OnDelete(publicId, cancellationToken);
            _assets.TryRemove(publicId, out _);
        }
    }

    private sealed class UploadPause
    {
        public TaskCompletionSource<string> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<StoredImageResult> Hold(string id, CancellationToken token)
        {
            Started.TrySetResult(id);
            await Release.Task.WaitAsync(Deadline, token);
            return FakeStorage.Image(id);
        }
    }

    private sealed class UncertainSave(bool committed) : SaveChangesInterceptor
    {
        public int Saves { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Saves++;
            if (!committed)
                throw new TimeoutException("simulated connection loss before acknowledgment");
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default) =>
            throw new TimeoutException("simulated lost acknowledgment after SQL persisted the row");
    }
}
