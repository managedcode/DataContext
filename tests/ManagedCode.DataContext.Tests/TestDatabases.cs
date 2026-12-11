using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ManagedCode.DataContext.Tests;

internal static class TestDatabases
{
    internal const string PostgreSql = "DATACONTEXT_TEST_POSTGRES";
    internal const string SqlServer = "DATACONTEXT_TEST_SQLSERVER";
    internal const string Mongo = "DATACONTEXT_TEST_MONGO";
    internal const string Cosmos = "DATACONTEXT_TEST_COSMOS";
    internal const string Neo4j = "DATACONTEXT_TEST_NEO4J";

    internal static string Require(string variable) => Environment.GetEnvironmentVariable(variable)
        ?? throw new InvalidOperationException($"Set {variable} to the dedicated test database server.");
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class DatabaseFactAttribute : FactAttribute
{
    public DatabaseFactAttribute(string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is null &&
            Environment.GetEnvironmentVariable("DATACONTEXT_REQUIRE_SERVERS") != "1")
        {
            Skip = $"Set {variable} to run against the test database.";
        }
    }
}

internal sealed class TestDbContextFactory<TContext>(Func<TContext> create) : IDbContextFactory<TContext>
    where TContext : DbContext
{
    public TContext CreateDbContext() => create();
}
