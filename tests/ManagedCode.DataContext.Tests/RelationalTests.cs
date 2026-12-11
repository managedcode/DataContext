using System.Data.Common;
using System.Text.Json;
using ManagedCode.DataContext.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Npgsql;
using Xunit;

namespace ManagedCode.DataContext.Tests;

public sealed class RelationalTests
{
    private static readonly Guid AccountId = Guid.Parse("319fb600-adcc-43f4-bee5-bb9cb37dd8ea");
    private static readonly SqlObjectAccess[] Exposure =
    [
        new("Invoices", ["Id", "customer name", "AccountId"]),
        new("Accounts", ["Id"])
    ];

    [Fact]
    public async Task SQLiteReadsThroughScopedAgentTool()
    {
        var connection = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var options = new DbContextOptionsBuilder<InvoiceDb>().UseSqlite(connection).Options;
        await using var anchor = new InvoiceDb(options);
        await anchor.Database.OpenConnectionAsync();
        var empty = new DbContextOptionsBuilder<ConnectionOnlyDb>().UseSqlite(connection).Options;
        await ExerciseDatabaseAsync(options, empty, "main");
    }

    [DatabaseFact(TestDatabases.PostgreSql)]
    public async Task PostgreSqlReadsThroughScopedAgentTool()
    {
        var connection = new NpgsqlConnectionStringBuilder(TestDatabases.Require(TestDatabases.PostgreSql))
        {
            Database = $"datacontext_{Guid.NewGuid():N}",
            Pooling = false
        };
        var options = new DbContextOptionsBuilder<InvoiceDb>().UseNpgsql(connection.ConnectionString).Options;
        var empty = new DbContextOptionsBuilder<ConnectionOnlyDb>().UseNpgsql(connection.ConnectionString).Options;
        await ExerciseDatabaseAsync(options, empty, "public");
    }

    [DatabaseFact(TestDatabases.SqlServer)]
    public async Task SqlServerReadsThroughScopedAgentTool()
    {
        var connection = new SqlConnectionStringBuilder(TestDatabases.Require(TestDatabases.SqlServer))
        {
            InitialCatalog = $"datacontext_{Guid.NewGuid():N}",
            Pooling = false
        };
        var options = new DbContextOptionsBuilder<InvoiceDb>().UseSqlServer(connection.ConnectionString).Options;
        var empty = new DbContextOptionsBuilder<ConnectionOnlyDb>().UseSqlServer(connection.ConnectionString).Options;
        await ExerciseDatabaseAsync(options, empty, "dbo");
    }

    [Fact]
    public async Task SQLiteRejectsAnOversizedRowAndTruncatesAtThePageBudget()
    {
        var connection = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var options = new DbContextOptionsBuilder<InvoiceDb>().UseSqlite(connection).Options;
        await using var anchor = new InvoiceDb(options);
        await anchor.Database.OpenConnectionAsync();
        Assert.True(await anchor.Database.EnsureCreatedAsync());
        anchor.Invoices.AddRange(
            new Invoice { Id = 1, CustomerName = "abcdefghijk" },
            new Invoice { Id = 2, CustomerName = "lmnopqrstuv" });
        await anchor.SaveChangesAsync();

        var factory = new TestDbContextFactory<InvoiceDb>(() => new InvoiceDb(options));
        var query = new SqlRead("Invoices", ["customer name"], OrderBy: [new("Id")]);
        var context = new RelationalDataContext<InvoiceDb>(factory, Exposure, new DataLimits(MaxRowBytes: 16, MaxResultBytes: 20));
        var page = (await context.ReadAsync(query)).Page;
        Assert.True(page.Truncated);
        Assert.Equal("abcdefghijk", Assert.Single(page.Rows)[0].GetString());

        var smaller = new RelationalDataContext<InvoiceDb>(factory, Exposure, new DataLimits(MaxRowBytes: 10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => smaller.ReadAsync(query));
    }

    [Fact]
    public async Task SQLiteReadsBackAMutationRegisteredByTheHost()
    {
        var connection = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var options = new DbContextOptionsBuilder<InvoiceDb>().UseSqlite(connection).Options;
        await using var anchor = new InvoiceDb(options);
        await anchor.Database.OpenConnectionAsync();
        Assert.True(await anchor.Database.EnsureCreatedAsync());
        anchor.Invoices.Add(new Invoice { Id = 1, CustomerName = "Before" });
        await anchor.SaveChangesAsync();

        IDbContextFactory<InvoiceDb> factory = new TestDbContextFactory<InvoiceDb>(() => new InvoiceDb(options));
        var context = new RelationalDataContext<InvoiceDb>(factory, Exposure);
        async Task<int> RenameInvoiceAsync(RenameInvoice input, CancellationToken cancellationToken)
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            return await db.Invoices.Where(invoice => invoice.Id == input.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(invoice => invoice.CustomerName, input.CustomerName), cancellationToken);
        }

        Assert.IsType<ApprovalRequiredAIFunction>(DataTools.Create(RenameInvoiceAsync, "rename_invoice", "Change an invoice customer name."));
        var action = DataTools.Create(RenameInvoiceAsync, "rename_invoice", "Change an invoice customer name.", requireApproval: false);
        var changed = JsonSerializer.SerializeToElement(await action.InvokeAsync(new AIFunctionArguments
        {
            ["input"] = JsonSerializer.SerializeToElement(new { id = 1, customerName = "After" })
        }));
        Assert.Equal(1, changed.GetInt32());

        var rows = await context.ReadAsync(new SqlRead("Invoices", ["customer name"]));
        Assert.Equal("After", Assert.Single(rows.Page.Rows)[0].GetString());
    }

    private static async Task ExerciseDatabaseAsync(
        DbContextOptions<InvoiceDb> options, DbContextOptions<ConnectionOnlyDb> emptyOptions, string schemaName)
    {
        await using var setup = new InvoiceDb(options);
        Assert.True(await setup.Database.EnsureCreatedAsync());
        try
        {
            setup.Accounts.Add(new Account { Id = AccountId });
            setup.Invoices.AddRange(
                new Invoice { Id = 1, CustomerName = "O'Reilly", AccountId = AccountId, Secret = "private" },
                new Invoice { Id = 2, CustomerName = "O'Reilly", AccountId = AccountId, Secret = "private" },
                new Invoice { Id = 3, CustomerName = null });
            await setup.SaveChangesAsync();

            var factory = new TestDbContextFactory<InvoiceDb>(() => new InvoiceDb(options));
            var context = new RelationalDataContext<InvoiceDb>(factory, Exposure, new DataLimits(MaxRows: 2));
            await AssertCatalogAndToolsAsync(context);
            await AssertBoundedReadsAsync(context);

            var id = 2;
            var raw = await context.QuerySqlAsync($"""SELECT COUNT(*) FROM "Invoices" WHERE "Id" = {id}""");
            Assert.Equal(1, Assert.Single(raw.Page.Rows)[0].GetInt64());
            Assert.False(raw.Page.Truncated);

            var protectedRead = new SqlRead("Invoices", ["Id"], Filters:
                [new SqlFilter("Secret", SqlComparison.Equal, JsonSerializer.SerializeToElement("private"))]);
            await Assert.ThrowsAsync<ArgumentException>(() => context.ReadAsync(protectedRead));
            await Assert.ThrowsAsync<ArgumentException>(() => context.ReadAsync(new SqlRead("Unlisted", ["Id"])));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => context.ReadAsync(new SqlRead("Invoices", ["Id"], MaxRows: 3)));
            await setup.Database.ExecuteSqlRawAsync("""CREATE VIEW "InvoiceNames" AS SELECT "Id", "customer name" FROM "Invoices" """);
            await AssertExternalDiscoveryAsync(emptyOptions, schemaName);
            if (schemaName == "main")
            {
                await AssertSqliteForeignKeyNamesAsync(setup, emptyOptions);
            }
            else
            {
                await AssertRestrictedDiscoveryAsync(setup);
            }

            setup.Invoices.Add(new Invoice
            {
                Id = 4,
                CustomerName = new string('é', 65_536),
                Payload = new byte[65_536]
            });
            setup.Invoices.Add(new Invoice { Id = 5, CustomerName = new string('a', 1_023) + "📚" });
            await setup.SaveChangesAsync();
            await AssertLargeValuesAreRejectedAsync(factory);
            if (schemaName == "public")
            {
                await AssertUnknownFilterTypeAsync(setup, emptyOptions);
            }
        }
        finally
        {
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private static async Task AssertExternalDiscoveryAsync(DbContextOptions<ConnectionOnlyDb> options, string schemaName)
    {
        var factory = new TestDbContextFactory<ConnectionOnlyDb>(() => new ConnectionOnlyDb(options));
        var probe = new RelationalDataContext<ConnectionOnlyDb>(factory, []);
        var discovered = await probe.DiscoverSchemaAsync();
        var invoices = Assert.Single(discovered.Objects, item => item.Name == "Invoices");
        Assert.Equal(schemaName, invoices.Schema);
        Assert.Equal(["Id"], invoices.PrimaryKey);
        Assert.Equal("Accounts", Assert.Single(invoices.ForeignKeys).PrincipalTable);
        Assert.True(Assert.Single(discovered.Objects, item => item.Name == "InvoiceNames").IsView);

        var requestedSchema = schemaName == "main" ? null : schemaName;
        var context = new RelationalDataContext<ConnectionOnlyDb>(factory,
            [new SqlObjectAccess("InvoiceNames", ["Id", "customer name"], requestedSchema)],
            RelationalSchemaSource.Database);
        var schema = await context.GetSchemaAsync();
        Assert.Equal("InvoiceNames", Assert.Single(schema.Objects).Name);
        Assert.Equal(schemaName, Assert.Single(schema.Objects).Schema);

        var related = new RelationalDataContext<ConnectionOnlyDb>(factory,
            [
                new SqlObjectAccess("Invoices", ["Id", "AccountId"], requestedSchema),
                new SqlObjectAccess("Accounts", ["Id"], requestedSchema)
            ], RelationalSchemaSource.Database);
        var relatedSchema = await related.GetSchemaAsync();
        Assert.Equal(2, relatedSchema.Objects.Count);
        Assert.Equal("Accounts", Assert.Single(Assert.Single(relatedSchema.Objects, item => item.Name == "Invoices").ForeignKeys).PrincipalTable);

        var tools = context.CreateTools(requireApproval: false);
        var read = Assert.Single(tools, function => function.Name == "data_read");
        var result = JsonSerializer.SerializeToElement(await read.InvokeAsync(new AIFunctionArguments
        {
            ["query"] = JsonSerializer.SerializeToElement(new
            {
                table = "InvoiceNames",
                schema = requestedSchema,
                columns = new[] { "customer name" },
                filters = new[] { new { column = "Id", comparison = "Equal", value = 2 } }
            })
        }), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("O'Reilly", result.GetProperty("page").GetProperty("rows")[0][0].GetString());

        await Assert.ThrowsAsync<ArgumentException>(() => context.ReadAsync(new SqlRead("Invoices", ["Id"], schemaName)));
        await Assert.ThrowsAsync<ArgumentException>(() => context.ReadAsync(new SqlRead("InvoiceNames", ["Secret"], schemaName)));
    }

    private static async Task AssertSqliteForeignKeyNamesAsync(InvoiceDb setup, DbContextOptions<ConnectionOnlyDb> options)
    {
        await setup.Database.ExecuteSqlRawAsync("""
            CREATE TABLE "MixedCaseParent" ("ExternalId" text PRIMARY KEY);
            CREATE TABLE "MixedCaseChild" ("ReferenceId" text, FOREIGN KEY ("referenceid") REFERENCES "mixedcaseparent" ("externalid"));
            """);
        var factory = new TestDbContextFactory<ConnectionOnlyDb>(() => new ConnectionOnlyDb(options));
        var context = new RelationalDataContext<ConnectionOnlyDb>(factory, []);
        var schema = await context.DiscoverSchemaAsync();
        var child = Assert.Single(schema.Objects, item => item.Name == "MixedCaseChild");
        var key = Assert.Single(child.ForeignKeys);
        Assert.Equal("MixedCaseParent", key.PrincipalTable);
        Assert.Equal(["ReferenceId"], key.Columns);
        Assert.Equal(["ExternalId"], key.PrincipalColumns);
    }

    private static async Task AssertRestrictedDiscoveryAsync(InvoiceDb setup)
    {
        await setup.Database.OpenConnectionAsync();
        try
        {
            var connection = setup.Database.GetDbConnection();
            if (connection is NpgsqlConnection)
            {
                await AssertPostgresCatalogPrivilegesAsync(connection);
            }
            else
            {
                await AssertSqlServerCatalogPrivilegesAsync(connection);
            }
        }
        finally
        {
            await setup.Database.CloseConnectionAsync();
        }
    }

    private static async Task AssertPostgresCatalogPrivilegesAsync(DbConnection connection)
    {
        var role = $"datacontext_reader_{Guid.NewGuid():N}";
        await ExecuteFixtureSqlAsync(connection, $"CREATE ROLE {role}");
        try
        {
            await ExecuteFixtureSqlAsync(connection, $"""GRANT USAGE ON SCHEMA public TO {role}; GRANT SELECT ("Id") ON "Invoices" TO {role}; SET ROLE {role}""");
            var options = new DbContextOptionsBuilder<ConnectionOnlyDb>().UseNpgsql(connection).Options;
            await AssertOnlyGrantedColumnAsync(options, "public");
        }
        finally
        {
            await ExecuteFixtureSqlAsync(connection, $"RESET ROLE; DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }

    private static async Task AssertSqlServerCatalogPrivilegesAsync(DbConnection connection)
    {
        await ExecuteFixtureSqlAsync(connection, """
            CREATE USER datacontext_metadata_reader WITHOUT LOGIN;
            GRANT SELECT ON OBJECT::dbo.Invoices (Id) TO datacontext_metadata_reader;
            EXECUTE AS USER = 'datacontext_metadata_reader'
            """);
        try
        {
            var options = new DbContextOptionsBuilder<ConnectionOnlyDb>().UseSqlServer(connection).Options;
            await AssertOnlyGrantedColumnAsync(options, "dbo");
        }
        finally
        {
            await ExecuteFixtureSqlAsync(connection, "REVERT; DROP USER datacontext_metadata_reader");
        }
    }

    private static async Task AssertOnlyGrantedColumnAsync(DbContextOptions<ConnectionOnlyDb> options, string schemaName)
    {
        var factory = new TestDbContextFactory<ConnectionOnlyDb>(() => new ConnectionOnlyDb(options));
        var probe = new RelationalDataContext<ConnectionOnlyDb>(factory, []);
        var schema = await probe.DiscoverSchemaAsync();
        var invoices = Assert.Single(schema.Objects);
        Assert.Equal("Invoices", invoices.Name);
        Assert.Equal("Id", Assert.Single(invoices.Columns).Name);
        Assert.Empty(invoices.ForeignKeys);

        var context = new RelationalDataContext<ConnectionOnlyDb>(factory,
            [new SqlObjectAccess("Invoices", ["Id"], schemaName)], RelationalSchemaSource.Database);
        var page = await context.ReadAsync(new SqlRead("Invoices", ["Id"], schemaName));
        Assert.Equal(3, page.Page.Rows.Count);

        var inaccessible = new RelationalDataContext<ConnectionOnlyDb>(factory,
            [new SqlObjectAccess("Invoices", ["Secret"], schemaName)], RelationalSchemaSource.Database);
        await Assert.ThrowsAsync<InvalidOperationException>(() => inaccessible.GetSchemaAsync());
    }

    private static async Task ExecuteFixtureSqlAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertUnknownFilterTypeAsync(InvoiceDb setup, DbContextOptions<ConnectionOnlyDb> options)
    {
        await setup.Database.ExecuteSqlRawAsync("""
            CREATE DOMAIN review_code AS text;
            CREATE TABLE review_codes (code review_code NOT NULL);
            INSERT INTO review_codes VALUES ('approved');
            """);
        var factory = new TestDbContextFactory<ConnectionOnlyDb>(() => new ConnectionOnlyDb(options));
        var context = new RelationalDataContext<ConnectionOnlyDb>(factory,
            [new SqlObjectAccess("review_codes", ["code"], "public")], RelationalSchemaSource.Database);
        var read = new SqlRead("review_codes", ["code"], "public");
        var data = await context.ReadAsync(read);
        Assert.Equal("approved", Assert.Single(data.Page.Rows)[0].GetString());

        var filter = new SqlFilter("code", SqlComparison.Equal, JsonSerializer.SerializeToElement("approved"));
        var failure = await Assert.ThrowsAsync<ArgumentException>(() => context.ReadAsync(read with { Filters = [filter] }));
        Assert.Contains("cannot be used as a filter", failure.Message);
    }

    private static async Task AssertLargeValuesAreRejectedAsync(IDbContextFactory<InvoiceDb> factory)
    {
        var context = new RelationalDataContext<InvoiceDb>(factory,
            [new SqlObjectAccess("Invoices", ["Id", "customer name", "Payload"])], new DataLimits(MaxRowBytes: 128));
        var filter = new SqlFilter("Id", SqlComparison.Equal, JsonSerializer.SerializeToElement(4));

        foreach (var column in new[] { "customer name", "Payload" })
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                context.ReadAsync(new SqlRead("Invoices", [column], Filters: [filter])));
            Assert.Contains("size limit", failure.Message);
        }

        var small = await context.ReadAsync(new SqlRead("Invoices", ["customer name"], OrderBy: [new("Id")], MaxRows: 1));
        Assert.True(small.Page.Truncated);
        Assert.Equal("O'Reilly", Assert.Single(small.Page.Rows)[0].GetString());

        var probe = await context.ReadAsync(new SqlRead("Invoices", ["customer name"],
            Filters: [new SqlFilter("Id", SqlComparison.GreaterThanOrEqual, JsonSerializer.SerializeToElement(3))],
            OrderBy: [new("Id")], MaxRows: 1));
        Assert.True(probe.Page.Truncated);
        Assert.Equal(JsonValueKind.Null, Assert.Single(probe.Page.Rows)[0].ValueKind);

        var larger = new RelationalDataContext<InvoiceDb>(factory,
            [new SqlObjectAccess("Invoices", ["Id", "customer name"])], new DataLimits(MaxRowBytes: 4_096));
        var unicodeFilter = new SqlFilter("Id", SqlComparison.Equal, JsonSerializer.SerializeToElement(5));
        var unicode = await larger.ReadAsync(new SqlRead("Invoices", ["customer name"], Filters: [unicodeFilter]));
        Assert.Equal(new string('a', 1_023) + "📚", Assert.Single(unicode.Page.Rows)[0].GetString());
    }

    private static async Task AssertCatalogAndToolsAsync(RelationalDataContext<InvoiceDb> context)
    {
        var schema = await context.GetSchemaAsync();
        var invoices = Assert.Single(schema.Objects, item => item.Name == "Invoices");
        Assert.Equal(["Id"], invoices.PrimaryKey);
        Assert.Equal("Accounts", Assert.Single(invoices.ForeignKeys).PrincipalTable);
        Assert.DoesNotContain(invoices.Columns, column => column.Name == "Secret");
        Assert.All(context.CreateTools(), function => Assert.IsType<ApprovalRequiredAIFunction>(function));

        var tools = context.CreateTools(requireApproval: false);
        var read = Assert.Single(tools, function => function.Name == "data_read");
        var result = JsonSerializer.SerializeToElement(await read.InvokeAsync(new AIFunctionArguments
        {
            ["query"] = JsonSerializer.SerializeToElement(new
            {
                table = "Invoices",
                columns = new[] { "customer name" },
                filters = new[] { new { column = "customer name", comparison = "Equal", value = "O'Reilly" } },
                orderBy = new[] { new { column = "Id", descending = true } },
                maxRows = 1
            })
        }), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var page = result.GetProperty("page");
        Assert.True(page.GetProperty("truncated").GetBoolean());
        Assert.Equal("O'Reilly", page.GetProperty("rows")[0][0].GetString());
    }

    private static async Task AssertBoundedReadsAsync(RelationalDataContext<InvoiceDb> context)
    {
        var ordered = await context.ReadAsync(new SqlRead("Invoices", ["Id"], OrderBy: [new("Id", Descending: true)]));
        Assert.Equal([3, 2], ordered.Page.Rows.Select(row => row[0].GetInt32()));
        Assert.True(ordered.Page.Truncated);

        var filtered = await context.ReadAsync(new SqlRead("Invoices", ["Id"], Filters:
            [new SqlFilter("AccountId", SqlComparison.Equal, JsonSerializer.SerializeToElement(AccountId))]));
        Assert.Equal(2, filtered.Page.Rows.Count);
        Assert.False(filtered.Page.Truncated);

        var unmatched = new SqlRead("Invoices", ["Id", "customer name"], Filters:
            [new SqlFilter("customer name", SqlComparison.Equal, JsonSerializer.SerializeToElement<string?>(null))]);
        var nulls = await context.ReadAsync(unmatched);
        var row = Assert.Single(nulls.Page.Rows);
        Assert.Equal(3, row[0].GetInt32());
        Assert.Equal(JsonValueKind.Null, row[1].ValueKind);
    }

    public sealed record RenameInvoice(int Id, string CustomerName);

    private sealed class ConnectionOnlyDb(DbContextOptions<ConnectionOnlyDb> options) : DbContext(options);

    private sealed class InvoiceDb(DbContextOptions<InvoiceDb> options) : DbContext(options)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Invoice>().Property(row => row.Id).ValueGeneratedNever();
            model.Entity<Invoice>().Property(row => row.CustomerName).HasColumnName("customer name");
            model.Entity<Invoice>().HasOne<Account>().WithMany().HasForeignKey(row => row.AccountId);
        }
    }

    private sealed class Invoice
    {
        public int Id { get; set; }
        public string? CustomerName { get; set; }
        public Guid? AccountId { get; set; }
        public string? Secret { get; set; }
        public byte[]? Payload { get; set; }
    }

    private sealed class Account
    {
        public Guid Id { get; set; }
    }
}
