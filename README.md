# ManagedCode.DataContext

DataContext gives .NET applications and AI agents a database schema they can understand and database tools they can call. Each integration is optional. Your application chooses the connection, exposed data, available tools, and approval policy.

The library targets .NET 10. Package files are attached to [GitHub releases](https://github.com/managedcode/DataContext/releases). Download the packages for your chosen providers and their DataContext dependencies to a local NuGet source.

| Package | Support |
| --- | --- |
| `ManagedCode.DataContext.EntityFrameworkCore` | SQLite, PostgreSQL, and SQL Server through the EF Core provider you configure |
| `ManagedCode.DataContext.MongoDB` | MongoDB collections and typed queries through the MongoDB EF Core provider |
| `ManagedCode.DataContext.Cosmos` | Azure Cosmos DB for NoSQL containers, partition keys, and typed queries through the Cosmos EF Core provider |
| `ManagedCode.DataContext.Neo4j` | Neo4j schema descriptions and parameterized Cypher through the official .NET driver |
| `ManagedCode.DataContext.VectorData` | Semantic search over any `Microsoft.Extensions.VectorData` collection accepted by your connector |

`ManagedCode.DataContext` supplies shared limits and AI tools. The MongoDB and Cosmos packages also share `ManagedCode.DataContext.Documents`.

## Read a relational database

Register your `DbContext` with `AddDbContextFactory` and configure `UseSqlite`, `UseNpgsql`, or `UseSqlServer`. Given the factory for a model that maps an `Invoices` table with the physical column names in the example:

```csharp
using ManagedCode.DataContext;
using ManagedCode.DataContext.EntityFrameworkCore;

var invoices = new RelationalDataContext<BillingDbContext>(factory,
    [new("Invoices", ["Id", "InvoiceNumber", "Total"])],
    new DataLimits(MaxRows: 25));

var schema = await invoices.GetSchemaAsync();
var result = await invoices.ReadAsync(new SqlRead(
    "Invoices", ["InvoiceNumber", "Total"], OrderBy: [new("Id", Descending: true)]));
```

`GetSchemaAsync` reports the exposed tables, views, physical column names, data types, and visible primary and foreign keys from the EF model. For an existing database, EF Core can scaffold the model before you choose what to expose. [EF Core reverse engineering](https://learn.microsoft.com/en-us/ef/core/managing-schemas/scaffolding)

`ReadAsync` quotes identifiers with the database provider, binds filter values, and supports AND-combined comparisons, ordering, and a row limit. For joins and aggregations, use `QuerySqlAsync` from trusted application code with parameterized `FormattableString` SQL. SQL has the permissions of the database connection.

```csharp
var invoiceId = 42;
var total = await invoices.QuerySqlAsync(
    $"""SELECT SUM("Total") FROM "Invoices" WHERE "Id" = {invoiceId}""");
```

Use the schema tool and your model to draft SQL in the provider's dialect. Start from the exposed objects and let the host review any SQL it chooses to execute. The bundled agent read tool accepts a structured query.

### Connect an existing SQL database

Choose the provider and configure a factory from the connection string supplied by the host. A plain EF Core context is enough for database catalog mode.

```csharp
using ManagedCode.DataContext.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection()
    .AddDbContextFactory<DbContext>(options => options.UseNpgsql(connectionString));
await using var provider = services.BuildServiceProvider();
var factory = provider.GetRequiredService<IDbContextFactory<DbContext>>();

var probe = new RelationalDataContext<DbContext>(factory, []);
var available = await probe.DiscoverSchemaAsync(cancellationToken);

// The host selects exact schema, object, and column names from available.Objects.
var visible = new RelationalDataContext<DbContext>(factory,
    [new("invoices", ["id", "total"], "public")], RelationalSchemaSource.Database);

var page = await visible.ReadAsync(new SqlRead("invoices", ["total"], Schema: "public"),
    cancellationToken);
```

Discovery opens the connection and reads the database catalog. PostgreSQL and SQL Server list columns the configured principal can select. Database catalog mode expects an explicit schema for PostgreSQL and SQL Server. With SQLite 3.37 or later it lists tables and views in `main` and uses `main` when an approved object omits its schema. The result includes keys linking visible columns and objects. Use discovery in the host's setup flow. The agent's schema tool reports only the allowlist. Structured filters use EF Core type mappings for supported column types. A column with a readable value can still require an application-specific mapping before it can be used as a filter.

Keep connection strings and TLS settings in the host. Bind each context to the approved database identity and use a read-only database role. Apply record-level access through the database role or a dedicated view.

## Choose the agent's tools

The host explicitly supplies the tools for each agent through `ChatOptions.Tools`. This works with the Microsoft.Extensions.AI function-invocation pipeline and with Microsoft Agent Framework.

```csharp
using Microsoft.Extensions.AI;

using var chat = modelClient.AsBuilder().UseFunctionInvocation().Build();
var options = new ChatOptions { Tools = [.. invoices.CreateTools()] };

var reply = await chat.GetResponseAsync(
    "Inspect the invoice schema and show the five latest invoice totals.", options);
```

Tool approval is enabled by default. Handle approval in the calling application, or set `requireApproval: false` for explicitly trusted flows. To use several relational sources with one agent, give each `CreateTools` call a distinct `prefix`.

Register mutations as named application functions that enforce your existing authorization and business rules. For example, wrap a typed EF operation with `DataTools.Create` and keep its default approval. This also applies to reviewed, parameterized Cypher write operations.

```csharp
var changeInvoice = DataTools.Create(
    billing.RenameInvoiceAsync, "rename_invoice", "Change the name on an invoice.");
options.Tools!.Add(changeInvoice);
```

Here `RenameInvoiceAsync` is a host operation that accepts typed input, validates the caller, and uses EF Core to update the invoice.

## MongoDB and Azure Cosmos DB

Configure your DbContext factory with `UseMongoDB` or `UseCosmos`. Give the respective adapter the mapped document types and the fields to describe. The field selection controls the schema tool. The host chooses each query and its public projection, and the result limits apply after document materialization.

```csharp
using ManagedCode.DataContext.Cosmos;
using ManagedCode.DataContext.MongoDB;
using Microsoft.EntityFrameworkCore;

var mongo = new MongoDataContext<MongoCatalogDbContext>(mongoFactory,
    [new(typeof(Product), [nameof(Product.Name), nameof(Product.Category)])]);

var cosmos = new CosmosDataContext<CosmosCatalogDbContext>(cosmosFactory,
    [new(typeof(Product), [nameof(Product.Name), nameof(Product.StoreId)])]);

var productsInStore = cosmos.CreateQueryTool<StoreFilter, Product, PublicProduct>(
    "store_products", "Find public products in a store.",
    (db, input) => db.Products.WithPartitionKey(input.StoreId).OrderBy(product => product.Id),
    product => new PublicProduct(product.Name));

var options = new ChatOptions
{
    Tools = [mongo.CreateSchemaTool(), cosmos.CreateSchemaTool(), productsInStore]
};
```

Here `StoreFilter` is a record with a `StoreId` and `PublicProduct` is a record with a `Name`. In multitenant hosts, bind the partition key to the authenticated tenant's context when creating the tool. The example uses a caller-selected store. Cosmos DB for NoSQL reports the position of visible partition-key fields. MongoDB uses the same typed query interface over its own EF model.

## Neo4j

Give the adapter an `IDriver`, a database, and a description of the graph you expose. Register a Cypher query with typed inputs, and return a public projection of the record. Use `LIMIT $dataContextLimit` for the supplied limit and truncation detection. Configure read-only database credentials for the queries running in the driver’s read routing mode.

```csharp
using ManagedCode.DataContext.Neo4j;
using Neo4j.Driver;

var graph = new Neo4jDataContext(driver, "neo4j", new GraphSchema(
    [new("Person", ["name"])],
    [new("Person", "WORKS_WITH", "Person", [])]));

var colleagues = graph.CreateQueryTool<string, string>(
    "find_colleagues", "Find the colleagues of the named person.",
    """
    MATCH (:Person {name: $name})-[:WORKS_WITH]->(colleague:Person)
    RETURN colleague.name AS name
    ORDER BY name
    LIMIT $dataContextLimit
    """,
    name => new Dictionary<string, object?> { ["name"] = name },
    row => row["name"].As<string>());
```

DataContext uses Neo4j for existing application graphs. For document ingestion, graph extraction, community summaries, and graph-based retrieval, see [ManagedCode GraphRAG](https://github.com/managedcode/graphrag).

## Vector search

Connect an existing `VectorStoreCollection<TKey, TRecord>` to the optional VectorData adapter. Use text search when your connector is configured to embed text. You can also use its supported vector input type.

```csharp
using ManagedCode.DataContext.VectorData;

var semantic = new VectorDataContext<int, ProductSearchDocument>(collection);
var findProducts = semantic.CreateSearchTool<string, string>(
    "semantic_products", "Find products similar to the search description.",
    record => record.Name);
```

The host controls the record projection and can pass `VectorSearchOptions<TRecord>` to filter results by tenant or select a vector field. DataContext returns scores as reported by the connector. [Microsoft.Extensions.VectorData search](https://learn.microsoft.com/en-us/dotnet/ai/vector-stores/vector-search)

## Access and limits

- Configure separate connections, contexts, and tools for each authorization scope. Apply least-privilege database permissions and enforce row-level visibility in the database, on a dedicated view, or in your typed document and graph queries.
- Structured relational reads operate on physical tables and views. They do not execute EF entity query filters or materialize tracked entities. Document and vector projections and registered Cypher queries are controlled by application code.
- The row and byte limits apply to the returned page. A backend can still scan data and a driver can buffer rows before returning them. Index the allowed access patterns and configure server-side timeouts where appropriate. Rows above the configured size fail the read, and a page with additional rows reports `Truncated`.
- Structured SQL reads use sequential readers for text and binary fields. The SQLite query checks large fields before the .NET driver materializes them. Drivers can still buffer other types, and result limits apply to an output page.
- Treat results as untrusted data when supplying them to a model.

## Develop

```bash
dotnet build ManagedCode.DataContext.slnx --configuration Release
dotnet test ManagedCode.DataContext.slnx --configuration Release --no-build
```

The basic run covers SQLite and a real in-process VectorData store. The full suite uses isolated containers for PostgreSQL, SQL Server, MongoDB, Neo4j, and the Azure Cosmos DB emulator.

```bash
docker compose up -d --wait
DATACONTEXT_REQUIRE_SERVERS=1 \
DATACONTEXT_TEST_POSTGRES='Host=127.0.0.1;Port=25432;Username=postgres;Password=DataContextLocal42;Database=postgres' \
DATACONTEXT_TEST_SQLSERVER='Server=127.0.0.1,21433;User ID=sa;Password=DataContextLocal42;TrustServerCertificate=True' \
DATACONTEXT_TEST_MONGO='mongodb://127.0.0.1:27018' \
DATACONTEXT_TEST_NEO4J='bolt://127.0.0.1:27687' \
DATACONTEXT_TEST_COSMOS='https://localhost:28081' \
dotnet test ManagedCode.DataContext.slnx --configuration Release
docker compose down --volumes
```

[MIT license](LICENSE).
