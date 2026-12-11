using System.Text.Json;
using CommunityToolkit.VectorData.InMemory;
using ManagedCode.DataContext.Cosmos;
using ManagedCode.DataContext.VectorData;
using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using Xunit;

namespace ManagedCode.DataContext.Tests;

public sealed class CosmosAndVectorTests
{
    // Public, well-known key for the Azure Cosmos DB emulator.
    private const string EmulatorKey = "C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==";

    [DatabaseFact(TestDatabases.Cosmos)]
    public async Task CosmosReadsOnlyTheRequestedPartitionAndProjectsPublicFields()
    {
        var endpoint = new Uri(TestDatabases.Require(TestDatabases.Cosmos));
        Assert.True(endpoint.IsLoopback, "This test targets a local Cosmos DB emulator.");
        var database = $"datacontext_{Guid.NewGuid():N}";
        using var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (request, _, _, _) => request.RequestUri?.IsLoopback == true
        });
        var options = new DbContextOptionsBuilder<ProductDatabase>()
            .UseCosmos(endpoint.AbsoluteUri, EmulatorKey, database, cosmos =>
                cosmos.ConnectionMode(ConnectionMode.Gateway).LimitToEndpoint().HttpClientFactory(() => http))
            .Options;
        await using var setup = new ProductDatabase(options);
        Assert.True(await setup.Database.EnsureCreatedAsync());
        try
        {
            setup.Products.AddRange(
                new Product { Id = "001", StoreId = "store-a", Name = "Chai", InternalCode = "hidden-1" },
                new Product { Id = "002", StoreId = "store-a", Name = "Sencha", InternalCode = "hidden-2" },
                new Product { Id = "003", StoreId = "store-b", Name = "Coffee", InternalCode = "hidden-3" });
            await setup.SaveChangesAsync();

            var context = new CosmosDataContext<ProductDatabase>(
                new TestDbContextFactory<ProductDatabase>(() => new ProductDatabase(options)),
                [new(typeof(Product), [nameof(Product.StoreId), nameof(Product.Name)])], new DataLimits(MaxRows: 1));
            var schema = Assert.Single(await context.GetSchemaAsync());
            Assert.Equal("products", schema.Name);
            Assert.Equal(1, Assert.Single(schema.Fields, field => field.Name == "storeId").PartitionKeyPosition);
            Assert.DoesNotContain(schema.Fields, field => field.Name == "InternalCode");

            var tool = context.CreateQueryTool<StoreFilter, Product, PublicProduct>(
                "store_products", "List public products in a store.",
                (db, filter) => db.Products.WithPartitionKey(filter.StoreId).OrderBy(product => product.Id),
                product => new PublicProduct(product.Name), requireApproval: false);

            var publicProducts = await InvokeAsync(tool, "input", new { storeId = "store-a" });
            Assert.True(publicProducts.GetProperty("truncated").GetBoolean());
            Assert.Equal("Chai", publicProducts.GetProperty("rows")[0].GetProperty("name").GetString());
            var unmatched = await InvokeAsync(tool, "input", new { storeId = "other" });
            Assert.Equal(0, unmatched.GetProperty("rows").GetArrayLength());
        }
        finally
        {
            await setup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task VectorSearchUsesStandardVectorStoreAndReturnsOnlyConfiguredFields()
    {
        using var store = new InMemoryVectorStore();
        using var collection = store.GetCollection<int, SearchDocument>("products");
        await collection.EnsureCollectionExistsAsync();
        await collection.UpsertAsync(new[]
        {
            new SearchDocument { Id = 1, Name = "Chai", Store = "store-a", Vector = new float[] { 1, 0, 0 } },
            new SearchDocument { Id = 2, Name = "Sencha", Store = "store-a", Vector = new float[] { 0.9f, 0.1f, 0 } },
            new SearchDocument { Id = 3, Name = "Coffee", Store = "store-b", Vector = new float[] { 1, 0, 0 } }
        });

        var context = new VectorDataContext<int, SearchDocument>(collection, new DataLimits(MaxRows: 1));
        var options = new VectorSearchOptions<SearchDocument> { Filter = record => record.Store == "store-a" };
        var tool = context.CreateSearchTool<float[], PublicProduct>("similar_products", "Find public products near a supplied embedding.",
            record => new PublicProduct(record.Name), options, requireApproval: false);
        var result = await InvokeAsync(tool, "search", new[] { 1f, 0f, 0f });
        Assert.True(result.GetProperty("truncated").GetBoolean());
        var hit = result.GetProperty("rows")[0];
        Assert.Equal("Chai", hit.GetProperty("record").GetProperty("name").GetString());
        Assert.False(hit.GetProperty("record").TryGetProperty("vector", out _));
    }

    private static async Task<JsonElement> InvokeAsync(AIFunction tool, string parameter, object input)
    {
        var output = await tool.InvokeAsync(new AIFunctionArguments { [parameter] = JsonSerializer.SerializeToElement(input) });
        return JsonSerializer.SerializeToElement(output, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    public sealed record StoreFilter(string StoreId);
    public sealed record PublicProduct(string Name);

    private sealed class ProductDatabase(DbContextOptions<ProductDatabase> options) : DbContext(options)
    {
        public DbSet<Product> Products => Set<Product>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            var entity = builder.Entity<Product>().ToContainer("products").HasPartitionKey(product => product.StoreId);
            entity.HasKey(product => new { product.Id, product.StoreId });
            entity.Property(product => product.Id).ToJsonProperty("id");
            entity.Property(product => product.StoreId).ToJsonProperty("storeId");
        }
    }

    private sealed class Product
    {
        public string Id { get; set; } = "";
        public string StoreId { get; set; } = "";
        public string Name { get; set; } = "";
        public string InternalCode { get; set; } = "";
    }

    public sealed class SearchDocument
    {
        [VectorStoreKey]
        public int Id { get; set; }

        [VectorStoreData]
        public string Name { get; set; } = "";

        [VectorStoreData(IsIndexed = true)]
        public string Store { get; set; } = "";

        [VectorStoreVector(3, DistanceFunction = Microsoft.Extensions.VectorData.DistanceFunction.CosineSimilarity)]
        public ReadOnlyMemory<float> Vector { get; set; }
    }
}
