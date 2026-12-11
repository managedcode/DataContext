using ManagedCode.DataContext.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;

namespace ManagedCode.DataContext.MongoDB;

public sealed class MongoDataContext<TContext>(
    IDbContextFactory<TContext> factory,
    IEnumerable<DocumentCollectionAccess> access,
    DataLimits? limits = null) : DocumentDataContext<TContext>(factory, access, limits)
    where TContext : DbContext
{
    protected override string ProviderName => "MongoDB.EntityFrameworkCore";
    protected override string SchemaToolName => "mongo_schema";

    protected override bool IsProviderException(Exception error) => error is MongoException;

    protected override DocumentCollection Describe(IEntityType entity, IReadOnlyList<IProperty> properties) => new(
        entity.GetCollectionName(),
        entity.ClrType.Name,
        properties.Select(property => new DocumentField(property.GetElementName(), property.ClrType.Name, property.IsNullable, null)).ToArray());
}
