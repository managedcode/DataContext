using System.Text.Json;

namespace ManagedCode.DataContext;

public sealed record DataPage(IReadOnlyList<JsonElement> Rows, bool Truncated);

/// <summary>Builds a JSON page while enforcing row count and serialized row size limits.</summary>
public sealed class DataPageBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly DataLimits _limits;
    private readonly List<JsonElement> _rows = [];
    private int _bytes = 2;
    private bool _truncated;

    public DataPageBuilder(DataLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        _limits = limits;
    }

    /// <summary>Returns false when an additional row would exceed the page limits.</summary>
    public bool TryAdd<T>(T row)
    {
        if (_truncated || _rows.Count >= _limits.MaxRows)
        {
            _truncated = true;
            return false;
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(row, JsonOptions);
        if (json.Length > _limits.MaxRowBytes)
        {
            throw new InvalidOperationException("A database row exceeded the configured size limit. Select fewer fields or smaller values.");
        }

        var separatorBytes = _rows.Count == 0 ? 0 : 1;
        if (_bytes + json.Length + separatorBytes > _limits.MaxResultBytes)
        {
            _truncated = true;
            return false;
        }

        using var document = JsonDocument.Parse(json);
        _rows.Add(document.RootElement.Clone());
        _bytes += json.Length + separatorBytes;
        return true;
    }

    public DataPage Build() => new(_rows.ToArray(), _truncated);
}
