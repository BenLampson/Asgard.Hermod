using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Asgard.Hermod.Core;

/// <summary>逐表有界读取；预览只保留变更摘要和指纹，不保存凭据或行内容。</summary>
internal static class DatabaseSyncRows
{
    internal const int RowLimit = 1000;
    internal const int ByteLimit = 10 * 1024 * 1024;

    internal sealed record Row(object?[] Values, string Fingerprint);
    internal sealed record Change(Row Source, Row? Target);
    internal sealed record Delta(IReadOnlyList<Change> Changes, int Retained, string Fingerprint)
    {
        internal int Inserts => Changes.Count(c => c.Target is null);
    }

    internal static async Task<Delta?> CompareAsync(IDatabaseSyncProvider provider, DatabaseSyncTable table,
        IDatabaseSyncSession source, string sourceSchema, IDatabaseSyncSession target, string targetSchema,
        DbTransaction? transaction, CancellationToken token)
    {
        var left = await ReadAsync(provider, table, source.Connection, sourceSchema, null, token).ConfigureAwait(false);
        if (left is null) return null;
        var right = await ReadAsync(provider, table, target.Connection, targetSchema, transaction, token).ConfigureAwait(false);
        if (right is null) return null;

        List<Change> changes = [];
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int retained = right.Count;
        foreach (var (key, row) in left.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            right.TryGetValue(key, out var original);
            if (original is not null) retained--;
            if (original?.Fingerprint == row.Fingerprint) continue;
            changes.Add(new(row, original));
            digest.AppendData(Convert.FromHexString(row.Fingerprint));
            digest.AppendData(original is null ? new byte[32] : Convert.FromHexString(original.Fingerprint));
        }
        return new(changes, retained, Convert.ToHexString(digest.GetHashAndReset()));
    }

    private static async Task<Dictionary<string, Row>?> ReadAsync(IDatabaseSyncProvider provider,
        DatabaseSyncTable table, DbConnection connection, string schema, DbTransaction? transaction, CancellationToken token)
    {
        string columns = string.Join(", ", table.Columns.Select(c =>
            c.ReadAsText ? $"CAST({provider.Quote(c.Name)} AS text)" : provider.Quote(c.Name)));
        string name = Qualified(provider, schema, table.Name);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {columns} FROM {name} LIMIT {RowLimit + 1}" + (transaction is null ? "" : " FOR UPDATE");
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token).ConfigureAwait(false);
        var columnNames = table.Columns.Select(c => c.Name).ToList();
        int[] keys = table.PrimaryKey.Select(name => columnNames.IndexOf(name)).ToArray();
        if (keys.Length == 0 || keys.Any(i => i < 0)) throw Text.Exception("DbSyncStale");
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        int remaining = ByteLimit;
        char[] buffer = new char[2048];
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (rows.Count >= RowLimit) return null;
            object?[] values = new object?[table.Columns.Count];
            for (int i = 0; i < values.Length; i++)
            {
                if (await reader.IsDBNullAsync(i, token).ConfigureAwait(false)) continue;
                // 大字段先检查长度，超出整表预算时不将该字段复制到托管对象。
                var type = reader.GetFieldType(i);
                if (type == typeof(byte[]) && reader.GetBytes(i, 0, null, 0, 0) > remaining) return null;
                if (type == typeof(string))
                {
                    using var text = reader.GetTextReader(i);
                    var builder = new StringBuilder();
                    int count;
                    while ((count = await text.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
                    {
                        remaining -= count * sizeof(char);
                        if (remaining < 0) return null;
                        builder.Append(buffer, 0, count);
                    }
                    values[i] = builder.ToString();
                }
                else
                {
                    values[i] = reader.GetValue(i);
                    remaining -= values[i] is byte[] bytes ? bytes.Length : 16;
                    if (remaining < 0) return null;
                }
            }
            string key = HashValues(keys.Select(i => values[i]));
            if (!rows.TryAdd(key, new(values, HashValues(values)))) throw Text.Exception("DbSyncAmbiguousKey");
        }
        return rows;
    }

    // 长度前缀与类型标记保证多列主键、NULL、文本和字节串没有分隔符歧义。
    private static string HashValues(IEnumerable<object?> values)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        foreach (object? value in values)
        {
            writer.Write(value?.GetType().Name ?? "");
            switch (value)
            {
                case null: break;
                case byte[] bytes: writer.Write(bytes.Length); writer.Write(bytes); break;
                // 浮点零的符号不参与数据库键匹配或更新判定，摘要也必须使用相同语义。
                case float number when number == 0: writer.Write("0"); break;
                case double number when number == 0: writer.Write("0"); break;
                case DateTime date: writer.Write(date.ToBinary()); break;
                case TimeSpan time: writer.Write(time.Ticks); break;
                case decimal number: writer.Write(number.ToString("G29", CultureInfo.InvariantCulture)); break;
                case IFormattable formattable: writer.Write(formattable.ToString(null, CultureInfo.InvariantCulture) ?? ""); break;
                default: writer.Write(value.ToString() ?? ""); break;
            }
        }
        return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length))));
    }

    internal static async Task WriteAsync(IDatabaseSyncProvider provider, DatabaseSyncTable table,
        IDatabaseSyncSession target, string schema, DbTransaction transaction, Delta delta, CancellationToken token)
    {
        string destination = Qualified(provider, schema, table.Name);
        foreach (var change in delta.Changes)
        {
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            List<string> names = [], parameters = [], assignments = [], predicates = [];
            for (int i = 0; i < table.Columns.Count; i++)
            {
                string column = table.Columns[i].Name;
                string name = provider.Quote(column);
                object? value = change.Source.Values[i];
                bool key = table.PrimaryKey.Contains(column, StringComparer.Ordinal);
                if (change.Target is not null && !key && SameValue(change.Target.Values[i], value)) continue;
                string parameterName = "@p" + i.ToString(CultureInfo.InvariantCulture);
                var parameter = command.CreateParameter();
                parameter.ParameterName = parameterName;
                target.BindParameter(parameter, table.Columns[i], value);
                command.Parameters.Add(parameter);
                names.Add(name);
                parameters.Add(parameterName);
                (key ? predicates : assignments).Add($"{name} = {parameterName}");
            }
            command.CommandText = change.Target is null
                ? $"INSERT INTO {destination} ({string.Join(", ", names)}) VALUES ({string.Join(", ", parameters)})"
                : $"UPDATE {destination} SET {string.Join(", ", assignments)} WHERE {string.Join(" AND ", predicates)}";
            if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw Text.Exception("DbSyncStale");
        }
    }

    private static bool SameValue(object? first, object? second) =>
        first is byte[] a && second is byte[] b ? a.AsSpan().SequenceEqual(b) : Equals(first, second);

    private static string Qualified(IDatabaseSyncProvider provider, string schema, string table) =>
        provider.Quote(schema) + "." + provider.Quote(table);
}
