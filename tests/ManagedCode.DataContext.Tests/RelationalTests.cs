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
        await ExerciseDatabaseAsync(options);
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
        await ExerciseDatabaseAsync(options);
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
        await ExerciseDatabaseAsync(options);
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

    private static async Task ExerciseDatabaseAsync(DbContextOptions<InvoiceDb> options)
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
        }
        finally
        {
            await setup.Database.EnsureDeletedAsync();
        }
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
    }

    private sealed class Account
    {
        public Guid Id { get; set; }
    }
}
