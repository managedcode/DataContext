namespace ManagedCode.DataContext.Neo4j;

public sealed record GraphNode(string Label, IReadOnlyList<string> Properties);
public sealed record GraphRelationship(string SourceLabel, string Type, string TargetLabel, IReadOnlyList<string> Properties);
public sealed record GraphSchema(IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphRelationship> Relationships);
