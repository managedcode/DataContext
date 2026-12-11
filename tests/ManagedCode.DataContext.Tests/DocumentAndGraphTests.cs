using System.Text.Json;
using ManagedCode.DataContext.MongoDB;
using ManagedCode.DataContext.Neo4j;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using Neo4j.Driver;
using Xunit;

namespace ManagedCode.DataContext.Tests;

public sealed class DocumentAndGraphTests
{
    [DatabaseFact(TestDatabases.Mongo)]
    public async Task MongoDbReadsMappedDocumentsThroughAPublicProjection()
    {
        var client = new MongoClient(TestDatabases.Require(TestDatabases.Mongo));
        var database = $"datacontext_{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<DocumentDb>()
            .UseMongoDB(client, database)
            .Options;
        var collection = client.GetDatabase(database).GetCollection<Document>("products");
        try
        {
            await collection.InsertManyAsync([
                new Document { Id = ObjectId.GenerateNewId(), Name = "Chai", Category = "Tea", InternalCode = "hidden-1" },
                new Document { Id = ObjectId.GenerateNewId(), Name = "Sencha", Category = "Tea", InternalCode = "hidden-2" },
                new Document { Id = ObjectId.GenerateNewId(), Name = "Decaf", Category = "Coffee", InternalCode = "hidden-3" }
            ]);
            var context = new MongoDataContext<DocumentDb>(
                new TestDbContextFactory<DocumentDb>(() => new DocumentDb(options)),
                [new(typeof(Document), [nameof(Document.Name), nameof(Document.Category)])],
                new DataLimits(MaxRows: 1));
            var schema = Assert.Single(await context.GetSchemaAsync());
            Assert.Equal("products", schema.Name);
            Assert.Equal(["Name", "Category"], schema.Fields.Select(field => field.Name));

            var tool = context.CreateQueryTool<CategoryFilter, Document, PublicDocument>(
                "products_by_category", "List public products in a category.",
                (db, input) => db.Products.Where(product => product.Category == input.Category).OrderBy(product => product.Name),
                product => new PublicDocument(product.Name), requireApproval: false);
            var result = await InvokeAsync(tool, new { category = "Tea" });
            Assert.True(result.GetProperty("truncated").GetBoolean());
            Assert.Equal("Chai", result.GetProperty("rows")[0].GetProperty("name").GetString());
            Assert.False(result.GetProperty("rows")[0].TryGetProperty("internalCode", out _));
            var unmatched = await InvokeAsync(tool, new { category = "Juice" });
            Assert.Equal(0, unmatched.GetProperty("rows").GetArrayLength());
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [DatabaseFact(TestDatabases.Neo4j)]
    public async Task Neo4jTraversesRelationshipsThroughATypedCypherTool()
    {
        var key = Guid.NewGuid().ToString("N");
        await using var driver = GraphDatabase.Driver(TestDatabases.Require(TestDatabases.Neo4j),
            AuthTokens.Basic("neo4j", Environment.GetEnvironmentVariable("DATACONTEXT_TEST_NEO4J_PASSWORD") ?? "DataContextLocal42"));
        await using var setup = driver.AsyncSession(config => config.WithDatabase("neo4j"));
        try
        {
            var seed = await setup.RunAsync("""
                CREATE (p:DataContextTestPerson {batch: $batch, name: 'Ada'})
                    -[:WORKS_WITH]->(:DataContextTestPerson {batch: $batch, name: 'Grace'})
                CREATE (p)-[:WORKS_WITH]->(:DataContextTestPerson {batch: $batch, name: 'Lin'})
                """, new { batch = key });
            Assert.Equal(2, (await seed.ConsumeAsync()).Counters.RelationshipsCreated);

            var context = new Neo4jDataContext(driver, "neo4j", new GraphSchema(
                [new("DataContextTestPerson", ["name"])],
                [new("DataContextTestPerson", "WORKS_WITH", "DataContextTestPerson", [])]), new DataLimits(MaxRows: 1));
            Assert.Equal("WORKS_WITH", Assert.Single(context.GetSchema().Relationships).Type);
            Assert.IsType<ApprovalRequiredAIFunction>(context.CreateSchemaTool());

            var tool = context.CreateQueryTool<ColleagueFilter, PublicDocument>(
                "colleagues", "Find colleagues by name.", """
                MATCH (p:DataContextTestPerson {batch: $batch, name: $name})-[:WORKS_WITH]->(other:DataContextTestPerson)
                RETURN other.name AS name
                ORDER BY name
                LIMIT $dataContextLimit
                """, input => new Dictionary<string, object?> { ["batch"] = key, ["name"] = input.Name },
                record => new PublicDocument(record["name"].As<string>()), requireApproval: false);

            var result = await InvokeAsync(tool, new { name = "Ada" });
            Assert.True(result.GetProperty("truncated").GetBoolean());
            Assert.Equal("Grace", result.GetProperty("rows")[0].GetProperty("name").GetString());
            var unmatched = await InvokeAsync(tool, new { name = "Unknown" });
            Assert.Equal(0, unmatched.GetProperty("rows").GetArrayLength());
        }
        finally
        {
            var cleanup = await setup.RunAsync("MATCH (p:DataContextTestPerson {batch: $batch}) DETACH DELETE p", new { batch = key });
            await cleanup.ConsumeAsync();
        }
    }

    private static async Task<JsonElement> InvokeAsync(AIFunction tool, object input)
    {
        var output = await tool.InvokeAsync(new AIFunctionArguments { ["input"] = JsonSerializer.SerializeToElement(input) });
        return JsonSerializer.SerializeToElement(output, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    public sealed record CategoryFilter(string Category);
    public sealed record ColleagueFilter(string Name);
    public sealed record PublicDocument(string Name);

    private sealed class DocumentDb(DbContextOptions<DocumentDb> options) : DbContext(options)
    {
        public DbSet<Document> Products => Set<Document>();

        protected override void OnModelCreating(ModelBuilder builder) => builder.Entity<Document>().ToCollection("products");
    }

    private sealed class Document
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = "";
        public string Category { get; set; } = "";
        public string InternalCode { get; set; } = "";
    }
}
