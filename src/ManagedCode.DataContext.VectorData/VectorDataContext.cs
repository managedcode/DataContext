using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;

namespace ManagedCode.DataContext.VectorData;

public sealed record VectorHit<TResult>(TResult Record, double? Score);

public sealed class VectorDataContext<TKey, TRecord> where TKey : notnull where TRecord : class
{
    private readonly VectorStoreCollection<TKey, TRecord> _collection;
    private readonly DataLimits _limits;

    public VectorDataContext(VectorStoreCollection<TKey, TRecord> collection, DataLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(collection);
        _collection = collection;
        _limits = limits ?? new DataLimits();
        _limits.Validate();
    }

    public async Task<DataPage> SearchAsync<TSearch, TResult>(
        TSearch search,
        Func<TRecord, TResult> project,
        VectorSearchOptions<TRecord>? options = null,
        CancellationToken cancellationToken = default)
        where TSearch : notnull
    {
        ArgumentNullException.ThrowIfNull(search);
        ArgumentNullException.ThrowIfNull(project);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        operation.CancelAfter(TimeSpan.FromSeconds(_limits.TimeoutSeconds));

        var page = new DataPageBuilder(_limits);
        await foreach (var match in _collection.SearchAsync(search, _limits.MaxRows + 1, options, operation.Token))
        {
            if (!page.TryAdd(new VectorHit<TResult>(project(match.Record), match.Score)))
            {
                break;
            }
        }

        return page.Build();
    }

    /// <summary>Creates a search tool over the configured vector collection and the host's public record projection.</summary>
    public AIFunction CreateSearchTool<TSearch, TResult>(
        string name,
        string description,
        Func<TRecord, TResult> project,
        VectorSearchOptions<TRecord>? options = null,
        bool requireApproval = true)
        where TSearch : notnull
    {
        ArgumentNullException.ThrowIfNull(project);

        async Task<DataPage> RunAsync(TSearch search, CancellationToken cancellationToken)
        {
            try
            {
                return await SearchAsync(search, project, options, cancellationToken);
            }
            catch (VectorStoreException)
            {
                throw new InvalidOperationException("The vector store could not complete the search.");
            }
        }

        return DataTools.Create(RunAsync, name, description, requireApproval);
    }
}
