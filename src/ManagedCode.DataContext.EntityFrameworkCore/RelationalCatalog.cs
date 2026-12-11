using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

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
                store.FindColumn(name) ?? throw new InvalidOperationException($"Column '{name}' is missing from '{store.Name}'."), StringComparer.Ordinal);
            _objects.Add((item.Name, item.Schema), new CatalogObject(store, columns));
        }
    }

    public CatalogObject GetObject(string name, string? schema) =>
        _objects.TryGetValue((name, schema), out var item)
            ? item
            : throw new ArgumentException("The selected object is outside the configured context.", nameof(name));

    public RelationalSchema Describe(string provider) => new(provider, _objects.Values.Select(DescribeObject).ToArray());

    private SqlObject DescribeObject(CatalogObject item)
    {
        var columns = item.Columns.Values.Select(column => new SqlColumn(column.Name, column.StoreType, column.IsNullable)).ToArray();
        return new SqlObject(item.Store.Name, item.Store.Schema, item.Store is IView, columns,
            DescribePrimaryKey(item), DescribeForeignKeys(item).ToArray());
    }

    private static IReadOnlyList<string> DescribePrimaryKey(CatalogObject item)
    {
        var columns = (item.Store as ITable)?.PrimaryKey?.Columns;
        return columns is not null && columns.All(column => item.Columns.ContainsKey(column.Name))
            ? columns.Select(column => column.Name).ToArray()
            : [];
    }

    private IEnumerable<SqlForeignKey> DescribeForeignKeys(CatalogObject item)
    {
        if (item.Store is not ITable table)
        {
            yield break;
        }

        foreach (var constraint in table.ForeignKeyConstraints)
        {
            var principal = constraint.PrincipalTable;
            if (!_objects.TryGetValue((principal.Name, principal.Schema), out var target) ||
                !constraint.Columns.All(column => item.Columns.ContainsKey(column.Name)) ||
                !constraint.PrincipalColumns.All(column => target.Columns.ContainsKey(column.Name)))
            {
                continue;
            }

            yield return new SqlForeignKey(constraint.Columns.Select(column => column.Name).ToArray(),
                principal.Name, principal.Schema, constraint.PrincipalColumns.Select(column => column.Name).ToArray());
        }
    }
}

internal sealed record CatalogObject(ITableBase Store, IReadOnlyDictionary<string, IColumnBase> Columns)
{
    public IColumnBase RequireColumn(string name) =>
        !string.IsNullOrEmpty(name) && Columns.TryGetValue(name, out var column)
            ? column
            : throw new ArgumentException("A requested column is outside the configured context.", nameof(name));
}
