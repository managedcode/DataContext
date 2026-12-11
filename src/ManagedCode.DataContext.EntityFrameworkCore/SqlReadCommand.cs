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

    public static void Configure(DbCommand command, ISqlGenerationHelper sql, string provider, CatalogObject source, SqlRead read, int rowLimit)
    {
        ArgumentNullException.ThrowIfNull(read.Columns);
        ArgumentOutOfRangeException.ThrowIfLessThan(read.Columns.Count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(read.Columns.Count, MaxColumns);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(read.Filters?.Count ?? 0, MaxFilters);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(read.OrderBy?.Count ?? 0, MaxColumns);

        var columns = string.Join(", ", read.Columns.Select(name => sql.DelimitIdentifier(source.RequireColumn(name).Name)));
        var table = sql.DelimitIdentifier(source.Store.Name, source.Store.Schema);
        var where = BuildWhere(command, sql, source, read.Filters);
        var order = BuildOrder(sql, source, read.OrderBy);
        var limit = AddLimit(command, sql, rowLimit + 1);
        command.CommandText = provider switch
        {
            "Microsoft.EntityFrameworkCore.SqlServer" => $"SELECT TOP ({limit}) {columns} FROM {table}{where}{order}",
            "Microsoft.EntityFrameworkCore.Sqlite" or "Npgsql.EntityFrameworkCore.PostgreSQL" =>
                $"SELECT {columns} FROM {table}{where}{order} LIMIT {limit}",
            _ => throw new NotSupportedException("The configured EF Core database provider does not have a supported query dialect.")
        };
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
        var identifier = sql.DelimitIdentifier(column.Name);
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
        var mapping = column.StoreTypeMapping;
        var value = filter.Value.Deserialize(mapping.ClrType, ParameterJson);
        var name = $"filter{index}";
        command.Parameters.Add(mapping.CreateParameter(command, sql.GenerateParameterName(name), value, column.IsNullable));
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
            var name = sql.DelimitIdentifier(source.RequireColumn(item.Column).Name);
            return item.Descending ? $"{name} DESC" : name;
        }));
    }

    private static string AddLimit(DbCommand command, ISqlGenerationHelper sql, int rowLimit)
    {
        const string name = "rowLimit";
        var parameter = command.CreateParameter();
        parameter.ParameterName = sql.GenerateParameterName(name);
        parameter.Value = rowLimit;
        command.Parameters.Add(parameter);
        return sql.GenerateParameterNamePlaceholder(name);
    }
}
