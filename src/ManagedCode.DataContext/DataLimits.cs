namespace ManagedCode.DataContext;

/// <summary>Limits each database read and the JSON payload of its returned rows.</summary>
public sealed record DataLimits(int MaxRows = 50, int MaxRowBytes = 16_384, int MaxResultBytes = 262_144, int TimeoutSeconds = 15)
{
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxRows, 1_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRowBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxResultBytes, 3);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxRowBytes, MaxResultBytes - 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxResultBytes, 4_194_304);
        ArgumentOutOfRangeException.ThrowIfLessThan(TimeoutSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(TimeoutSeconds, 120);
    }
}
