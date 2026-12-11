using System.Data;
using System.Data.Common;

namespace ManagedCode.DataContext.EntityFrameworkCore;

internal static class DatabaseCatalog
{
    private const int ObjectsPerQuery = 128;

    internal static async Task<RelationalSchema> ReadAsync(
        DbConnection connection, string provider, int timeout, CancellationToken cancellationToken,
        IReadOnlyList<SqlObjectAccess>? selection = null, bool includeForeignKeys = true)
    {
        var batches = selection?.DistinctBy(item => (item.Schema, item.Name)).Chunk(ObjectsPerQuery)
            ?? [Array.Empty<SqlObjectAccess>()];
        var objects = new Dictionary<(string Schema, string Name), TableMetadata>();
        var columnQuery = DatabaseCatalogQueries.Columns(provider);
        foreach (var batch in batches)
        {
            await ReadObjectsAsync(connection, columnQuery, timeout, cancellationToken, batch, objects);
        }

        if (includeForeignKeys && objects.Count > 0)
        {
            var foreignKeyQuery = DatabaseCatalogQueries.ForeignKeys(provider);
            foreach (var batch in batches)
            {
                await ReadForeignKeysAsync(connection, foreignKeyQuery, timeout, cancellationToken, batch, objects);
            }
        }

        return new RelationalSchema(provider, objects.Values.Select(item => item.Describe()).ToArray());
    }

    private static async Task ReadObjectsAsync(
        DbConnection connection, (string Query, string Schema, string Name) query, int timeout, CancellationToken cancellationToken,
        SqlObjectAccess[] selection, Dictionary<(string Schema, string Name), TableMetadata> objects)
    {
        await using var command = connection.CreateCommand();
        Configure(command, query, timeout, selection);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = (Schema: reader.GetString(0), Name: reader.GetString(1));
            if (!objects.TryGetValue(key, out var item))
            {
                item = new TableMetadata(key.Name, key.Schema, reader.GetBoolean(2), reader.GetInt32(7));
                objects.Add(key, item);
            }

            var column = new SqlColumn(reader.GetString(3), reader.GetString(4), reader.GetBoolean(5));
            item.Columns.Add(column);
            var position = reader.GetInt32(6);
            if (position > 0)
            {
                item.KeyColumns.Add(position, column.Name);
            }
        }

    }

    private static async Task ReadForeignKeysAsync(
        DbConnection connection, (string Query, string Schema, string Name) query, int timeout, CancellationToken cancellationToken,
        SqlObjectAccess[] selection, Dictionary<(string Schema, string Name), TableMetadata> objects)
    {
        await using var command = connection.CreateCommand();
        Configure(command, query, timeout, selection);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken);
        var keys = new Dictionary<(string Schema, string Name, string Constraint), List<ForeignKeyColumn>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var foreign = (Schema: reader.GetString(0), Name: reader.GetString(1));
            var principal = (Schema: reader.GetString(5), Name: reader.GetString(6));
            if (!objects.ContainsKey(foreign) || !objects.ContainsKey(principal))
            {
                continue;
            }

            var key = (foreign.Schema, foreign.Name, reader.GetString(2));
            if (!keys.TryGetValue(key, out var columns))
            {
                columns = [];
                keys.Add(key, columns);
            }

            columns.Add(new ForeignKeyColumn(reader.GetInt32(3), reader.GetString(4), principal,
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        foreach (var (key, columns) in keys)
        {
            var source = objects[(key.Schema, key.Name)];
            var principal = objects[columns[0].Principal];
            AddForeignKey(source, principal, columns);
        }
    }

    private static void AddForeignKey(TableMetadata source, TableMetadata principal, List<ForeignKeyColumn> mapping)
    {
        var sourceColumns = source.Columns.Select(column => column.Name).ToHashSet(StringComparer.Ordinal);
        var principalColumns = principal.Columns.Select(column => column.Name).ToHashSet(StringComparer.Ordinal);
        var from = new List<string>(mapping.Count);
        var to = new List<string>(mapping.Count);
        foreach (var column in mapping.OrderBy(column => column.Position))
        {
            var target = column.PrincipalColumn ?? principal.KeyColumns.GetValueOrDefault(column.Position);
            if (target is null || !sourceColumns.Contains(column.Column) || !principalColumns.Contains(target))
            {
                return;
            }

            from.Add(column.Column);
            to.Add(target);
        }

        source.ForeignKeys.Add(new SqlForeignKey(from, principal.Name, principal.Schema, to));
    }

    private static void Configure(DbCommand command, (string Query, string Schema, string Name) query, int timeout, SqlObjectAccess[] selection)
    {
        command.CommandTimeout = timeout;
        var condition = "1 = 1";
        if (selection.Length > 0)
        {
            var clauses = new string[selection.Length];
            for (var index = 0; index < selection.Length; index++)
            {
                var schemaParameter = $"schema{index}";
                var nameParameter = $"name{index}";
                Bind(command, schemaParameter, selection[index].Schema);
                Bind(command, nameParameter, selection[index].Name);
                clauses[index] = $"({query.Schema} = @{schemaParameter} AND {query.Name} = @{nameParameter})";
            }

            condition = "(" + string.Join(" OR ", clauses) + ")";
        }

        command.CommandText = query.Query.Replace(DatabaseCatalogQueries.Selection, condition, StringComparison.Ordinal);
    }

    private static void Bind(DbCommand command, string name, string? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.String;
        parameter.Value = (object?)value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private sealed class TableMetadata(string name, string schema, bool isView, int keyCount)
    {
        public string Name { get; } = name;
        public string Schema { get; } = schema;
        public List<SqlColumn> Columns { get; } = [];
        public SortedDictionary<int, string> KeyColumns { get; } = [];
        public List<SqlForeignKey> ForeignKeys { get; } = [];

        public SqlObject Describe() => new(Name, Schema, isView, Columns,
            KeyColumns.Count == keyCount ? KeyColumns.Values.ToArray() : [], ForeignKeys);
    }

    private sealed record ForeignKeyColumn(int Position, string Column, (string Schema, string Name) Principal, string? PrincipalColumn);
}
