namespace ManagedCode.DataContext.EntityFrameworkCore;

public sealed record SqlObjectAccess(string Name, IReadOnlyList<string> Columns, string? Schema = null);

public sealed record SqlColumn(string Name, string StoreType, bool Nullable);

public sealed record SqlForeignKey(
    IReadOnlyList<string> Columns,
    string PrincipalTable,
    string? PrincipalSchema,
    IReadOnlyList<string> PrincipalColumns);

public sealed record SqlObject(
    string Name,
    string? Schema,
    bool IsView,
    IReadOnlyList<SqlColumn> Columns,
    IReadOnlyList<string> PrimaryKey,
    IReadOnlyList<SqlForeignKey> ForeignKeys);

public sealed record RelationalSchema(string Provider, IReadOnlyList<SqlObject> Objects);
