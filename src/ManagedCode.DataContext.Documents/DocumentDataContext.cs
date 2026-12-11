using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.AI;

namespace ManagedCode.DataContext.Documents;

public sealed record DocumentCollectionAccess(Type EntityType, IReadOnlyList<string> Properties);
public sealed record DocumentField(string Name, string ClrType, bool Nullable, int? PartitionKeyPosition);
public sealed record DocumentCollection(string Name, string DocumentType, IReadOnlyList<DocumentField> Fields);

public abstract class DocumentDataContext<TContext> where TContext : DbContext
{
    private readonly IDbContextFactory<TContext> _factory;
    private readonly DocumentCollectionAccess[] _access;
    private readonly DataLimits _limits;

    protected DocumentDataContext(IDbContextFactory<TContext> factory, IEnumerable<DocumentCollectionAccess> access, DataLimits? limits)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(access);
        _factory = factory;
        _access = access.Select(CopyAccess).ToArray();
        _limits = limits ?? new DataLimits();
        _limits.Validate();
    }

    protected abstract string ProviderName { get; }
    protected abstract string SchemaToolName { get; }
    protected abstract bool IsProviderException(Exception error);
    protected abstract DocumentCollection Describe(IEntityType entity, IReadOnlyList<IProperty> properties);

    public async Task<IReadOnlyList<DocumentCollection>> GetSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        EnsureProvider(db);

        return _access.Select(access =>
        {
            var entity = db.Model.FindEntityType(access.EntityType)
                ?? throw new InvalidOperationException($"'{access.EntityType.Name}' is missing from the EF Core model.");
            var properties = access.Properties.Select(name => entity.FindProperty(name)
                ?? throw new InvalidOperationException($"Property '{name}' is missing from '{entity.Name}'.")).ToArray();
            return Describe(entity, properties);
        }).ToArray();
    }

    /// <summary>Runs a host-defined EF query and projects each document to its public result shape.</summary>
    public async Task<DataPage> QueryAsync<TDocument, TResult>(
        Func<TContext, IQueryable<TDocument>> query,
        Func<TDocument, TResult> project,
        CancellationToken cancellationToken = default)
        where TDocument : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(project);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        operation.CancelAfter(TimeSpan.FromSeconds(_limits.TimeoutSeconds));
        await using var db = await _factory.CreateDbContextAsync(operation.Token);
        EnsureProvider(db);

        var page = new DataPageBuilder(_limits);
        await foreach (var document in query(db).AsNoTracking().Take(_limits.MaxRows + 1)
            .AsAsyncEnumerable().WithCancellation(operation.Token))
        {
            if (!page.TryAdd(project(document)))
            {
                break;
            }
        }

        return page.Build();
    }

    public AIFunction CreateSchemaTool(bool requireApproval = true, string? name = null) =>
        DataTools.Create(GetSchemaAsync, name ?? SchemaToolName, "Describe the approved collections and document fields.", requireApproval);

    /// <summary>Exposes typed inputs to a host-defined query. The host controls filters and returned fields.</summary>
    public AIFunction CreateQueryTool<TInput, TDocument, TResult>(
        string name,
        string description,
        Func<TContext, TInput, IQueryable<TDocument>> query,
        Func<TDocument, TResult> project,
        bool requireApproval = true)
        where TDocument : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(project);

        async Task<DataPage> RunAsync(TInput input, CancellationToken cancellationToken)
        {
            try
            {
                return await QueryAsync(db => query(db, input), project, cancellationToken);
            }
            catch (Exception error) when (IsProviderException(error))
            {
                throw new InvalidOperationException("The document database could not complete the read.");
            }
        }

        return DataTools.Create(RunAsync, name, description, requireApproval);
    }

    private void EnsureProvider(DbContext db)
    {
        if (db.Database.ProviderName != ProviderName)
        {
            throw new InvalidOperationException($"Configure '{ProviderName}' on the supplied DbContext.");
        }
    }

    private static DocumentCollectionAccess CopyAccess(DocumentCollectionAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(access.EntityType);
        ArgumentNullException.ThrowIfNull(access.Properties);
        if (access.Properties.Count == 0 || access.Properties.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Each exposed document type needs a list of properties.", nameof(access));
        }

        return access with { Properties = access.Properties.ToArray() };
    }
}
