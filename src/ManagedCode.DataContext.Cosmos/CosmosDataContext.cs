using ManagedCode.DataContext.Documents;
using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace ManagedCode.DataContext.Cosmos;

public sealed class CosmosDataContext<TContext>(
    IDbContextFactory<TContext> factory,
    IEnumerable<DocumentCollectionAccess> access,
    DataLimits? limits = null) : DocumentDataContext<TContext>(factory, access, limits)
    where TContext : DbContext
{
    protected override string ProviderName => "Microsoft.EntityFrameworkCore.Cosmos";
    protected override string SchemaToolName => "cosmos_schema";

    protected override bool IsProviderException(Exception error) => error is CosmosException;

    protected override DocumentCollection Describe(IEntityType entity, IReadOnlyList<IProperty> properties)
    {
        var partitionKey = entity.GetPartitionKeyPropertyNames().ToList();
        return new DocumentCollection(
            entity.GetContainer() ?? throw new InvalidOperationException($"Document type '{entity.Name}' has no mapped container."),
            entity.ClrType.Name,
            properties.Select(property => DescribeField(property, partitionKey)).ToArray());
    }

    private static DocumentField DescribeField(IProperty property, List<string> partitionKey)
    {
        var name = property.GetJsonPropertyName();
        if (string.IsNullOrEmpty(name))
        {
            throw new InvalidOperationException($"'{property.Name}' is not mapped to a persisted JSON field.");
        }

        var position = partitionKey.IndexOf(property.Name);
        return new DocumentField(name, property.ClrType.Name, property.IsNullable, position < 0 ? null : position + 1);
    }
}
