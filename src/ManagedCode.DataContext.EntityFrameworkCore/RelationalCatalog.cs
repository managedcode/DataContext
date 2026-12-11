using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace ManagedCode.DataContext.EntityFrameworkCore;

internal sealed class RelationalCatalog
{
    private readonly Dictionary<(string Name, string? Schema), CatalogObject> _objects = [];

    public RelationalCatalog(DbContext db, IReadOnlyList<SqlObjectAccess> access)
    {
        var model = db.Model.GetRelationalModel();
        foreach (var item in access)
        {
            ITableBase store = model.FindTable(item.Name, item.Schema)
                ?? (ITableBase?)model.FindView(item.Name, item.Schema)
                ?? throw new InvalidOperationException($"Object '{item.Schema}.{item.Name}' is missing from the EF Core model.");

            var columns = item.Columns.ToDictionary(name => name, name =>
            {
                var column = store.FindColumn(name)
                    ?? throw new InvalidOperationException($"Column '{name}' is missing from '{store.Name}'.");
                return new CatalogColumn(new SqlColumn(column.Name, column.StoreType, column.IsNullable), column.StoreTypeMapping);
            }, StringComparer.Ordinal);
            var (primaryKey, foreignKeys) = DescribeKeys(store);
            _objects.Add((item.Name, item.Schema), new CatalogObject(store.Name, store.Schema, store is IView, columns, primaryKey, foreignKeys));
        }
    }

    public RelationalCatalog(DbContext db, RelationalSchema database, IReadOnlyList<SqlObjectAccess> access)
    {
        var liveObjects = database.Objects.ToDictionary(item => (item.Name, item.Schema));
        var mappings = db.GetService<IRelationalTypeMappingSource>();
        foreach (var item in access)
        {
            if (!liveObjects.TryGetValue((item.Name, item.Schema), out var store))
            {
                throw new InvalidOperationException($"Object '{item.Schema}.{item.Name}' is missing or inaccessible in the connected database.");
            }

            var liveColumns = store.Columns.ToDictionary(column => column.Name, StringComparer.Ordinal);
            var columns = item.Columns.ToDictionary(name => name, name =>
            {
                if (!liveColumns.TryGetValue(name, out var column))
                {
                    throw new InvalidOperationException($"Column '{name}' is missing or inaccessible in '{store.Name}'.");
                }

                var mapping = string.IsNullOrEmpty(column.StoreType) ? null : mappings.FindMapping(column.StoreType);
                return new CatalogColumn(column, mapping);
            }, StringComparer.Ordinal);
            _objects.Add((item.Name, item.Schema), new CatalogObject(store.Name, store.Schema, store.IsView, columns, store.PrimaryKey, store.ForeignKeys));
        }
    }

    public CatalogObject GetObject(string name, string? schema) =>
        _objects.TryGetValue((name, schema), out var item)
            ? item
            : throw new ArgumentException("The selected object is outside the configured context.", nameof(name));

    public RelationalSchema Describe(string provider) => new(provider, _objects.Values.Select(DescribeObject).ToArray());

    private SqlObject DescribeObject(CatalogObject item) => new(
        item.Name,
        item.Schema,
        item.IsView,
        item.Columns.Values.Select(column => column.Info).ToArray(),
        item.PrimaryKey.All(item.Columns.ContainsKey) ? item.PrimaryKey : [],
        item.ForeignKeys.Where(key => _objects.TryGetValue((key.PrincipalTable, key.PrincipalSchema), out var target)
            && key.Columns.All(item.Columns.ContainsKey)
            && key.PrincipalColumns.All(target.Columns.ContainsKey)).ToArray());

    private static (IReadOnlyList<string> PrimaryKey, IReadOnlyList<SqlForeignKey> ForeignKeys) DescribeKeys(ITableBase store)
    {
        if (store is not ITable table)
        {
            return ([], []);
        }

        var primary = table.PrimaryKey?.Columns.Select(column => column.Name).ToArray() ?? [];
        var foreign = table.ForeignKeyConstraints.Select(constraint => new SqlForeignKey(
            constraint.Columns.Select(column => column.Name).ToArray(),
            constraint.PrincipalTable.Name, constraint.PrincipalTable.Schema,
            constraint.PrincipalColumns.Select(column => column.Name).ToArray())).ToArray();
        return (primary, foreign);
    }
}

internal sealed record CatalogObject(
    string Name, string? Schema, bool IsView, IReadOnlyDictionary<string, CatalogColumn> Columns,
    IReadOnlyList<string> PrimaryKey, IReadOnlyList<SqlForeignKey> ForeignKeys)
{
    public CatalogColumn RequireColumn(string name) =>
        !string.IsNullOrEmpty(name) && Columns.TryGetValue(name, out var column)
            ? column
            : throw new ArgumentException("A requested column is outside the configured context.", nameof(name));
}

internal sealed record CatalogColumn(SqlColumn Info, RelationalTypeMapping? ParameterMapping);
