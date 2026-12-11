using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.AI;

namespace ManagedCode.DataContext.EntityFrameworkCore;

public sealed class RelationalDataContext<TContext> where TContext : DbContext
{
    private readonly IDbContextFactory<TContext> _factory;
    private readonly SqlObjectAccess[] _access;
    private readonly DataLimits _limits;

    public RelationalDataContext(IDbContextFactory<TContext> factory, IEnumerable<SqlObjectAccess> access, DataLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(access);
        _factory = factory;
        _access = access.Select(CopyAccess).ToArray();
        _limits = limits ?? new DataLimits();
        _limits.Validate();
    }

    public async Task<RelationalSchema> GetSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return new RelationalCatalog(db, _access).Describe(ProviderName(db));
    }

    public async Task<SqlResult> ReadAsync(SqlRead query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limits = WithRowLimit(query.MaxRows);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        operation.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
        await using var db = await _factory.CreateDbContextAsync(operation.Token);
        var source = new RelationalCatalog(db, _access).GetObject(query.Table, query.Schema);
        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = limits.TimeoutSeconds;
        SqlReadCommand.Configure(command, db.GetService<ISqlGenerationHelper>(), ProviderName(db), source, query, limits.MaxRows);

        await db.Database.OpenConnectionAsync(operation.Token);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, operation.Token);
            return await ReadResultAsync(reader, limits, operation.Token);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>Executes host-authored SQL with EF Core parameter binding. The supplied SQL has the database user's permissions.</summary>
    public async Task<SqlResult> QuerySqlAsync(FormattableString sql, int? maxRows = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var limits = WithRowLimit(maxRows);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        operation.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
        await using var db = await _factory.CreateDbContextAsync(operation.Token);
        db.Database.SetCommandTimeout(limits.TimeoutSeconds);
        var command = db.GetService<IRawSqlCommandBuilder>().Build(sql.Format, sql.GetArguments(), db.Model);
        var parameters = new RelationalCommandParameterObject(db.GetService<IRelationalConnection>(),
            command.ParameterValues, null, db, db.GetService<IRelationalCommandDiagnosticsLogger>(), CommandSource.ExecuteSqlRaw);
        await using var reader = await command.RelationalCommand.ExecuteReaderAsync(parameters, operation.Token);
        return await ReadResultAsync(reader.DbDataReader, limits, operation.Token);
    }

    public IReadOnlyList<AIFunction> CreateTools(bool requireApproval = true, string prefix = "data")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        return
        [
            DataTools.Create(GetSchemaAsync, $"{prefix}_schema", "Describe the approved database tables, columns, and relationships.", requireApproval),
            DataTools.Create(ReadForToolAsync, $"{prefix}_read", "Read approved columns with parameterized filters and optional ordering.", requireApproval)
        ];
    }

    private async Task<SqlResult> ReadForToolAsync(SqlRead query, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(query, cancellationToken);
        }
        catch (DbException)
        {
            throw new InvalidOperationException("The database could not complete the read.");
        }
    }

    private static async Task<SqlResult> ReadResultAsync(DbDataReader reader, DataLimits limits, CancellationToken cancellationToken)
    {
        if (reader.FieldCount == 0)
        {
            throw new InvalidOperationException("The SQL command did not return tabular data.");
        }

        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var page = new DataPageBuilder(limits);
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new object[columns.Length];
            reader.GetValues(row);
            for (var index = 0; index < row.Length; index++)
            {
                if (row[index] is DBNull)
                {
                    row[index] = null!;
                }
            }

            if (!page.TryAdd(row))
            {
                break;
            }
        }

        return new SqlResult(columns, page.Build());
    }

    private static SqlObjectAccess CopyAccess(SqlObjectAccess item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Name);
        ArgumentNullException.ThrowIfNull(item.Columns);
        if (item.Columns.Count == 0 || item.Columns.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Each exposed table or view must have an explicit list of columns.", nameof(item));
        }

        return item with { Columns = item.Columns.ToArray() };
    }

    private static string ProviderName(DbContext db) =>
        db.Database.ProviderName ?? throw new InvalidOperationException("Configure an EF Core database provider.");

    private DataLimits WithRowLimit(int? maxRows)
    {
        if (maxRows is null)
        {
            return _limits;
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows.Value, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRows.Value, _limits.MaxRows);
        return _limits with { MaxRows = maxRows.Value };
    }
}
