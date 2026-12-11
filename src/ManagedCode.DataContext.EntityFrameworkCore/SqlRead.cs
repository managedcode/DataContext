using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ManagedCode.DataContext.EntityFrameworkCore;

[JsonConverter(typeof(JsonStringEnumConverter<SqlComparison>))]
public enum SqlComparison
{
    Equal,
    NotEqual,
    GreaterThan,
    GreaterThanOrEqual,
    LessThan,
    LessThanOrEqual
}

public sealed record SqlFilter(string Column, SqlComparison Comparison, JsonElement Value);

public sealed record SqlOrder(string Column, bool Descending = false);

public sealed record SqlRead(
    [property: Description("Exact table or view name from the schema tool.")] string Table,
    [property: Description("One or more exposed columns to return.")] IReadOnlyList<string> Columns,
    string? Schema = null,
    IReadOnlyList<SqlFilter>? Filters = null,
    IReadOnlyList<SqlOrder>? OrderBy = null,
    [property: Description("Optional maximum number of rows to return.")] int? MaxRows = null);

public sealed record SqlResult(IReadOnlyList<string> Columns, DataPage Page);
