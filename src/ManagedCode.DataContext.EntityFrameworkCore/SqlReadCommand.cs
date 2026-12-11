using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore.Storage;

namespace ManagedCode.DataContext.EntityFrameworkCore;

internal static class SqlReadCommand
{
    private const int MaxColumns = 64;
    private const int MaxFilters = 32;
    private static readonly JsonSerializerOptions ParameterJson = new() { Converters = { new JsonStringEnumConverter() } };

    public static bool Configure(DbCommand command, ISqlGenerationHelper sql, string provider, CatalogObject source, SqlRead read, DataLimits limits)
    {
        ArgumentNullException.ThrowIfNull(read.Columns);
        ArgumentOutOfRangeException.ThrowIfLessThan(read.Columns.Count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(read.Columns.Count, MaxColumns);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(read.Filters?.Count ?? 0, MaxFilters);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(read.OrderBy?.Count ?? 0, MaxColumns);

        var identifiers = read.Columns.Select(name => sql.DelimitIdentifier(source.RequireColumn(name).Info.Name)).ToArray();
        var columns = string.Join(", ", identifiers);
        var hasOversizeFlag = provider == DatabaseCatalogQueries.Sqlite;
        if (hasOversizeFlag)
        {
            var sizeLimit = AddInteger(command, sql, "rowBytes", limits.MaxRowBytes * 2);
            var oversize = identifiers.Select(name => $"(typeof({name}) IN ('text', 'blob') AND length(CAST({name} AS BLOB)) > {sizeLimit})");
            columns = $"CASE WHEN {string.Join(" OR ", oversize)} THEN 1 ELSE 0 END, {columns}";
        }
        var table = sql.DelimitIdentifier(source.Name, source.Schema);
        var where = BuildWhere(command, sql, source, read.Filters);
        var order = BuildOrder(sql, source, read.OrderBy);
        var limit = AddInteger(command, sql, "rowLimit", limits.MaxRows + 1);
        command.CommandText = provider switch
        {
            DatabaseCatalogQueries.SqlServer => $"SELECT TOP ({limit}) {columns} FROM {table}{where}{order}",
            DatabaseCatalogQueries.Sqlite or DatabaseCatalogQueries.PostgreSql =>
                $"SELECT {columns} FROM {table}{where}{order} LIMIT {limit}",
            _ => throw new NotSupportedException("The configured EF Core database provider does not have a supported query dialect.")
        };
        return hasOversizeFlag;
    }

    private static string BuildWhere(DbCommand command, ISqlGenerationHelper sql, CatalogObject source, IReadOnlyList<SqlFilter>? filters)
    {
        if (filters is null || filters.Count == 0)
        {
            return string.Empty;
        }

        var conditions = filters.Select((filter, index) => Condition(command, sql, source, filter, index));
        return " WHERE " + string.Join(" AND ", conditions);
    }

    private static string Condition(DbCommand command, ISqlGenerationHelper sql, CatalogObject source, SqlFilter filter, int index)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var column = source.RequireColumn(filter.Column);
        var identifier = sql.DelimitIdentifier(column.Info.Name);
        if (filter.Value.ValueKind == JsonValueKind.Null)
        {
            return filter.Comparison switch
            {
                SqlComparison.Equal => $"{identifier} IS NULL",
                SqlComparison.NotEqual => $"{identifier} IS NOT NULL",
                _ => throw new ArgumentException("Null supports only Equal or NotEqual.", nameof(filter))
            };
        }

        var op = filter.Comparison switch
        {
            SqlComparison.Equal => "=",
            SqlComparison.NotEqual => "<>",
            SqlComparison.GreaterThan => ">",
            SqlComparison.GreaterThanOrEqual => ">=",
            SqlComparison.LessThan => "<",
            SqlComparison.LessThanOrEqual => "<=",
            _ => throw new ArgumentException("Unsupported filter comparison.", nameof(filter))
        };
        var mapping = column.ParameterMapping
            ?? throw new ArgumentException($"The database type '{column.Info.StoreType}' cannot be used as a filter.", nameof(filter));
        var value = filter.Value.Deserialize(mapping.ClrType, ParameterJson);
        var name = $"filter{index}";
        command.Parameters.Add(mapping.CreateParameter(command, sql.GenerateParameterName(name), value, column.Info.Nullable));
        return $"{identifier} {op} {sql.GenerateParameterNamePlaceholder(name)}";
    }

    private static string BuildOrder(ISqlGenerationHelper sql, CatalogObject source, IReadOnlyList<SqlOrder>? order)
    {
        if (order is null || order.Count == 0)
        {
            return string.Empty;
        }

        return " ORDER BY " + string.Join(", ", order.Select(item =>
        {
            ArgumentNullException.ThrowIfNull(item);
            var name = sql.DelimitIdentifier(source.RequireColumn(item.Column).Info.Name);
            return item.Descending ? $"{name} DESC" : name;
        }));
    }

    private static string AddInteger(DbCommand command, ISqlGenerationHelper sql, string name, int value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = sql.GenerateParameterName(name);
        parameter.Value = value;
        command.Parameters.Add(parameter);
        return sql.GenerateParameterNamePlaceholder(name);
    }
}
