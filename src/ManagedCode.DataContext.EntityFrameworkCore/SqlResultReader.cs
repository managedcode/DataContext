using System.Data.Common;
using System.Text;

namespace ManagedCode.DataContext.EntityFrameworkCore;

internal static class SqlResultReader
{
    public static async Task<SqlResult> ReadAsync(
        DbDataReader reader, DataLimits limits, CancellationToken cancellationToken, bool hasOversizeFlag = false)
    {
        var firstColumn = hasOversizeFlag ? 1 : 0;
        if (reader.FieldCount <= firstColumn)
        {
            throw new InvalidOperationException("The SQL command did not return tabular data.");
        }

        var columns = Enumerable.Range(firstColumn, reader.FieldCount - firstColumn).Select(reader.GetName).ToArray();
        var page = new DataPageBuilder(limits);
        for (var index = 0; await reader.ReadAsync(cancellationToken); index++)
        {
            if (index >= limits.MaxRows)
            {
                return new SqlResult(columns, page.Build() with { Truncated = true });
            }

            if (hasOversizeFlag && reader.GetBoolean(0))
            {
                throw RowTooLarge();
            }

            var row = await ReadRowAsync(reader, firstColumn, limits.MaxRowBytes, cancellationToken);
            if (!page.TryAdd(row))
            {
                break;
            }
        }

        return new SqlResult(columns, page.Build());
    }

    private static async Task<object?[]> ReadRowAsync(
        DbDataReader reader, int firstColumn, int remaining, CancellationToken cancellationToken)
    {
        var row = new object?[reader.FieldCount - firstColumn];
        for (var ordinal = firstColumn; ordinal < reader.FieldCount; ordinal++)
        {
            if (await reader.IsDBNullAsync(ordinal, cancellationToken))
            {
                continue;
            }

            var type = reader.GetFieldType(ordinal);
            if (type == typeof(string))
            {
                var (text, utf8Bytes) = await ReadTextAsync(reader, ordinal, remaining, cancellationToken);
                row[ordinal - firstColumn] = text;
                remaining -= utf8Bytes;
            }
            else if (type == typeof(byte[]))
            {
                var data = await ReadBinaryAsync(reader, ordinal, remaining, cancellationToken);
                row[ordinal - firstColumn] = data;
                remaining -= data.Length;
            }
            else
            {
                row[ordinal - firstColumn] = reader.GetValue(ordinal);
            }
        }

        return row;
    }

    private static async Task<(string Text, int Utf8Bytes)> ReadTextAsync(
        DbDataReader reader, int ordinal, int limit, CancellationToken cancellationToken)
    {
        using var field = reader.GetTextReader(ordinal);
        var buffer = new char[Math.Min(1024, limit + 1)];
        var encoder = Encoding.UTF8.GetEncoder();
        var bytes = new byte[Encoding.UTF8.GetMaxByteCount(buffer.Length)];
        var result = new StringBuilder();
        var utf8Bytes = 0;
        while (true)
        {
            var count = await field.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit - utf8Bytes + 1)), cancellationToken);
            encoder.Convert(buffer.AsSpan(0, count), bytes, flush: count == 0, out _, out var written, out _);
            utf8Bytes += written;
            if (utf8Bytes > limit)
            {
                throw RowTooLarge();
            }

            if (count == 0)
            {
                return (result.ToString(), utf8Bytes);
            }

            result.Append(buffer, 0, count);
        }
    }

    private static async Task<byte[]> ReadBinaryAsync(DbDataReader reader, int ordinal, int limit, CancellationToken cancellationToken)
    {
        using var field = reader.GetStream(ordinal);
        var buffer = new byte[Math.Min(4096, limit + 1)];
        using var result = new MemoryStream();
        while (true)
        {
            var count = await field.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit - (int)result.Length + 1)), cancellationToken);
            if (count == 0)
            {
                return result.ToArray();
            }

            if (count > limit - result.Length)
            {
                throw RowTooLarge();
            }

            result.Write(buffer, 0, count);
        }
    }

    private static InvalidOperationException RowTooLarge() =>
        new("A database row exceeded the configured size limit. Select fewer fields or smaller values.");
}
