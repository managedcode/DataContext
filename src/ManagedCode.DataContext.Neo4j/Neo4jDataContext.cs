using Microsoft.Extensions.AI;
using Neo4j.Driver;

namespace ManagedCode.DataContext.Neo4j;

public sealed class Neo4jDataContext
{
    private const string LimitParameter = "dataContextLimit";
    private readonly IDriver _driver;
    private readonly string _database;
    private readonly GraphSchema _schema;
    private readonly DataLimits _limits;

    public Neo4jDataContext(IDriver driver, string database, GraphSchema schema, DataLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        ArgumentNullException.ThrowIfNull(schema);
        _driver = driver;
        _database = database;
        _schema = CopySchema(schema);
        _limits = limits ?? new DataLimits();
        _limits.Validate();
    }

    public GraphSchema GetSchema() => CopySchema(_schema);

    /// <summary>Runs host-authored Cypher with bound parameters and a read-routed transaction.</summary>
    public async Task<DataPage> QueryAsync<TResult>(
        string cypher,
        IReadOnlyDictionary<string, object?> parameters,
        Func<IRecord, TResult> project,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cypher);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(project);
        cancellationToken.ThrowIfCancellationRequested();

        var queryParameters = new Dictionary<string, object?>(parameters, StringComparer.Ordinal);
        if (!queryParameters.TryAdd(LimitParameter, _limits.MaxRows + 1))
        {
            throw new ArgumentException($"'${LimitParameter}' is reserved for the result limit.", nameof(parameters));
        }

        await using var session = _driver.AsyncSession(config => config.WithDatabase(_database).WithFetchSize(_limits.MaxRows + 1));
        return await session.ExecuteReadAsync(
            async transaction =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cursor = await transaction.RunAsync(cypher, queryParameters);
                var page = new DataPageBuilder(_limits);
                while (!cancellationToken.IsCancellationRequested && await cursor.FetchAsync())
                {
                    if (!page.TryAdd(project(cursor.Current)))
                    {
                        break;
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                return page.Build();
            },
            config => config.WithTimeout(TimeSpan.FromSeconds(_limits.TimeoutSeconds)));
    }

    public AIFunction CreateSchemaTool(bool requireApproval = true, string name = "graph_schema") =>
        DataTools.Create(GetSchema, name, "Describe configured graph labels, relationship directions, and properties.", requireApproval);

    /// <summary>Exposes typed parameters for fixed Cypher chosen by the host. Include LIMIT $dataContextLimit in read queries.</summary>
    public AIFunction CreateQueryTool<TInput, TResult>(
        string name,
        string description,
        string cypher,
        Func<TInput, IReadOnlyDictionary<string, object?>> bind,
        Func<IRecord, TResult> project,
        bool requireApproval = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cypher);
        ArgumentNullException.ThrowIfNull(bind);
        ArgumentNullException.ThrowIfNull(project);

        async Task<DataPage> RunAsync(TInput input, CancellationToken cancellationToken)
        {
            try
            {
                return await QueryAsync(cypher, bind(input), project, cancellationToken);
            }
            catch (Neo4jException)
            {
                throw new InvalidOperationException("Neo4j could not complete the read.");
            }
        }

        return DataTools.Create(RunAsync, name, description, requireApproval);
    }

    private static GraphSchema CopySchema(GraphSchema schema) => new(
        schema.Nodes.Select(node => node with { Properties = node.Properties.ToArray() }).ToArray(),
        schema.Relationships.Select(edge => edge with { Properties = edge.Properties.ToArray() }).ToArray());
}
