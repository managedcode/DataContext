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
    private readonly RelationalSchemaSource _schemaSource;

    public RelationalDataContext(IDbContextFactory<TContext> factory, IEnumerable<SqlObjectAccess> access, DataLimits? limits = null)
        : this(factory, access, RelationalSchemaSource.EntityFrameworkModel, limits)
    {
    }

    public RelationalDataContext(
        IDbContextFactory<TContext> factory, IEnumerable<SqlObjectAccess> access, RelationalSchemaSource schemaSource,
        DataLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(access);
        if (!Enum.IsDefined(schemaSource))
        {
            throw new ArgumentOutOfRangeException(nameof(schemaSource));
        }

        _factory = factory;
        _access = access.Select(CopyAccess).ToArray();
        _limits = limits ?? new DataLimits();
        _limits.Validate();
        _schemaSource = schemaSource;
    }

    /// <summary>Opens the configured connection and discovers the tables and views visible to its database user.</summary>
    /// <remarks>Use this from trusted application code. Agent tools use <see cref="GetSchemaAsync"/> instead.</remarks>
    public async Task<RelationalSchema> DiscoverSchemaAsync(CancellationToken cancellationToken = default)
    {
        using var operation = StartOperation(cancellationToken);
        await using var db = await _factory.CreateDbContextAsync(operation.Token);
        return await ReadDatabaseSchemaAsync(db, operation.Token);
    }

    public async Task<RelationalSchema> GetSchemaAsync(CancellationToken cancellationToken = default)
    {
        using var operation = StartOperation(cancellationToken);
        await using var db = await _factory.CreateDbContextAsync(operation.Token);
        if (_access.Length == 0)
        {
            return new RelationalSchema(ProviderName(db), []);
        }

        var provider = ProviderName(db);
        if (_schemaSource == RelationalSchemaSource.EntityFrameworkModel)
        {
            return new RelationalCatalog(db, _access).Describe(provider);
        }

        var access = _access.Select(item => item with { Schema = ResolveSchema(provider, item.Schema) }).ToArray();
        var liveSchema = await ReadDatabaseSchemaAsync(db, operation.Token, access);
        return new RelationalCatalog(db, liveSchema, access).Describe(provider);
    }

    public async Task<SqlResult> ReadAsync(SqlRead query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limits = WithRowLimit(query.MaxRows);
        using var operation = StartOperation(cancellationToken);
        await using var db = await _factory.CreateDbContextAsync(operation.Token);
        var provider = ProviderName(db);
        var schema = ResolveSchema(provider, query.Schema);
        var access = _access.FirstOrDefault(item => item.Name == query.Table && ResolveSchema(provider, item.Schema) == schema)
            ?? throw new ArgumentException("The selected object is outside the configured context.", nameof(query));
        access = access with { Schema = schema };
        var modelCatalog = _schemaSource == RelationalSchemaSource.EntityFrameworkModel ? new RelationalCatalog(db, _access) : null;
        var connection = db.Database.GetDbConnection();

        await db.Database.OpenConnectionAsync(operation.Token);
        try
        {
            var catalog = modelCatalog ?? new RelationalCatalog(db,
                await DatabaseCatalog.ReadAsync(connection, provider, limits.TimeoutSeconds, operation.Token, [access], includeForeignKeys: false), [access]);
            var source = catalog.GetObject(query.Table, schema);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = limits.TimeoutSeconds;
            var hasOversizeFlag = SqlReadCommand.Configure(command, db.GetService<ISqlGenerationHelper>(), provider, source, query, limits);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult | CommandBehavior.SequentialAccess, operation.Token);
            return await SqlResultReader.ReadAsync(reader, limits, operation.Token, hasOversizeFlag);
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
        using var operation = StartOperation(cancellationToken);
        await using var db = await _factory.CreateDbContextAsync(operation.Token);
        db.Database.SetCommandTimeout(limits.TimeoutSeconds);
        var command = db.GetService<IRawSqlCommandBuilder>().Build(sql.Format, sql.GetArguments(), db.Model);
        var parameters = new RelationalCommandParameterObject(db.GetService<IRelationalConnection>(),
            command.ParameterValues, null, db, db.GetService<IRelationalCommandDiagnosticsLogger>(), CommandSource.ExecuteSqlRaw);
        await using var reader = await command.RelationalCommand.ExecuteReaderAsync(parameters, operation.Token);
        return await SqlResultReader.ReadAsync(reader.DbDataReader, limits, operation.Token);
    }

    public IReadOnlyList<AIFunction> CreateTools(bool requireApproval = true, string prefix = "data")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        return
        [
            DataTools.Create(GetSchemaForToolAsync, $"{prefix}_schema", "Describe the approved database tables, columns, and relationships.", requireApproval),
            DataTools.Create(ReadForToolAsync, $"{prefix}_read", "Read approved columns with parameterized filters and optional ordering.", requireApproval)
        ];
    }

    private async Task<RelationalSchema> GetSchemaForToolAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await GetSchemaAsync(cancellationToken);
        }
        catch (DbException)
        {
            throw new InvalidOperationException("The database could not describe the configured objects.");
        }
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

    private async Task<RelationalSchema> ReadDatabaseSchemaAsync(
        DbContext db, CancellationToken cancellationToken, IReadOnlyList<SqlObjectAccess>? selection = null)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            return await DatabaseCatalog.ReadAsync(db.Database.GetDbConnection(), ProviderName(db),
                _limits.TimeoutSeconds, cancellationToken, selection);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private CancellationTokenSource StartOperation(CancellationToken cancellationToken)
    {
        var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        operation.CancelAfter(TimeSpan.FromSeconds(_limits.TimeoutSeconds));
        return operation;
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

    private string? ResolveSchema(string provider, string? name) =>
        _schemaSource == RelationalSchemaSource.Database && provider == DatabaseCatalogQueries.Sqlite ? name ?? "main" : name;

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
