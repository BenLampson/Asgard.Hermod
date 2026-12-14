using System.Text.Json;
using System.Text.RegularExpressions;

namespace Asgard.Hermod.MySql;

/// <summary>完整比较 SHOW CREATE TABLE；仅将已识别的独立 InnoDB 定义用于自动 DDL。</summary>
internal static partial class MySqlSyncDefinition
{
    private const string Identifier = "`(?:[^`]|``)+`";
    private const string Literal = @"'(?:[^'\\]|\\[\s\S]|'')*'";
    private const string Digits = "[0-9]+";
    private const string Fraction = @"(?:\([0-6]\))?";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    [GeneratedRegex(@"\A(?<type>(?:(?:tinyint|smallint|mediumint|int|bigint)(?:\([0-9]+\))?|(?:float|double)|decimal\((?<precision>[0-9]+),[0-9]+\))(?: unsigned)?|date|(?:datetime|time|timestamp)" + Fraction
        + @"|year|(?:var)?(?:char|binary)\([0-9]+\)|(?:tiny|medium|long)?(?:blob|text)|json)"
        + @"(?:(?: CHARACTER SET [a-z0-9_]+)? COLLATE (?<collation>[a-z0-9_]+))?"
        + @"(?<nullability> NOT NULL| NULL)?(?: DEFAULT (?<default>NULL|CURRENT_TIMESTAMP" + Fraction + "|" + Literal + @"|-?[0-9]+(?:\.[0-9]+)?))?"
        + @"(?<onupdate> ON UPDATE CURRENT_TIMESTAMP" + Fraction + @")?(?<identity> AUTO_INCREMENT)?(?: COMMENT " + Literal + @")?\z", Options)]
    private static partial Regex SimpleColumn();

    [GeneratedRegex(@"\A(?<engine>ENGINE=InnoDB)(?: AUTO_INCREMENT=" + Digits + @")? DEFAULT CHARSET=(?<charset>[a-z0-9_]+)(?: COLLATE=(?<collation>[a-z0-9_]+))?(?<comment> COMMENT=" + Literal + @")?\z", Options)]
    private static partial Regex SimpleOptions();

    [GeneratedRegex(@"\A(?:PRIMARY KEY|(?:UNIQUE )?KEY " + Identifier + @") \((?<keys>" + Identifier + "(?:," + Identifier + @")*)\)\z", Options)]
    private static partial Regex SimpleIndex();

    [GeneratedRegex(Identifier, RegexOptions.NonBacktracking)]
    private static partial Regex QuotedName();

    [GeneratedRegex(@"\A[a-z0-9_]+\z", Options)]
    private static partial Regex OptionName();

    internal static DatabaseSyncTable Parse(string name, string ddl, string collation, bool canSeeTriggers, IReadOnlyList<string[]> triggers)
    {
        string header = $"CREATE TABLE {MySqlSql.Quote(name)} (";
        if (!ddl.StartsWith(header, StringComparison.Ordinal) || !SplitBody(ddl, header.Length, out var items, out string options))
            return new(name, [], [], Signature(ddl, [], canSeeTriggers, triggers), false, null);

        var tableOptions = SimpleOptions().Match(options);
        bool supported = tableOptions.Success && OptionName().IsMatch(collation) && canSeeTriggers && triggers.Count == 0;
        if (tableOptions.Success && OptionName().IsMatch(collation))
        {
            // 自增计数属于数据状态；字符排序规则始终取实际目录值，避免目标服务器采用另一默认值。
            options = $"ENGINE=InnoDB DEFAULT CHARSET={tableOptions.Groups["charset"].Value} COLLATE={collation}{tableOptions.Groups["comment"].Value}";
        }

        var columns = new List<DatabaseSyncColumn>();
        var keys = new List<string>();
        var indexes = new List<string>();
        var nonOrdinalKeys = new HashSet<string>(StringComparer.Ordinal);
        bool lossless = true;
        foreach (string item in items)
        {
            if (item.StartsWith('`'))
            {
                var columnName = QuotedName().Match(item);
                if (!columnName.Success || columnName.Index != 0 || columnName.Length >= item.Length || item[columnName.Length] != ' ')
                    return new(name, [], [], Signature(ddl, [], canSeeTriggers, triggers), false, null);
                string definition = item[(columnName.Length + 1)..];
                var column = SimpleColumn().Match(definition);
                bool hasDefault = column.Groups["default"].Success;
                bool constantDefault = !column.Groups["default"].Value.StartsWith("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase);
                bool canAdd = column.Success && !column.Groups["identity"].Success && !column.Groups["onupdate"].Success
                    && constantDefault && (hasDefault || column.Groups["nullability"].Value != " NOT NULL");
                supported &= column.Success;
                lossless &= !column.Groups["onupdate"].Success
                    && (!column.Groups["precision"].Success || int.TryParse(column.Groups["precision"].Value, CultureInfo.InvariantCulture, out int precision) && precision <= 28);
                string field = Unquote(columnName.Value);
                string type = column.Groups["type"].Value;
                if (type.StartsWith("char", StringComparison.OrdinalIgnoreCase) || type.StartsWith("varchar", StringComparison.OrdinalIgnoreCase))
                {
                    string keyCollation = column.Groups["collation"].Success ? column.Groups["collation"].Value : collation;
                    // 共享主键使用值的精确字节身份。忽略大小写、重音或尾空格的排序规则不具备这一语义。
                    if (!string.Equals(keyCollation, "utf8mb4_0900_bin", StringComparison.OrdinalIgnoreCase)) nonOrdinalKeys.Add(field);
                }
                columns.Add(new(field, definition, column.Success ? definition : null, canAdd));
                continue;
            }

            indexes.Add(item);
            var index = SimpleIndex().Match(item);
            supported &= index.Success;
            if (index.Success && item.StartsWith("PRIMARY KEY ", StringComparison.Ordinal))
                keys.AddRange(QuotedName().Matches(index.Groups["keys"].Value).Select(match => Unquote(match.Value)));
        }

        supported &= columns.Count > 0;
        if (!supported) columns = columns.Select(column => column with { CanAdd = false }).ToList();
        return new(name, columns, keys, Signature(options, indexes, canSeeTriggers, triggers), supported && lossless && keys.Count > 0 && !keys.Any(nonOrdinalKeys.Contains),
            supported ? $"({string.Join(", ", items)}) {options}" : null);
    }

    private static string Signature(string options, IReadOnlyList<string> indexes, bool canSeeTriggers, IReadOnlyList<string[]> triggers) =>
        JsonSerializer.Serialize(new { options, indexes, canSeeTriggers, triggers });

    private static string Unquote(string value) => value[1..^1].Replace("``", "`", StringComparison.Ordinal);

    // 按顶层逗号切分。列注释、标识符和复杂表达式可以含换行、括号或逗号。
    private static bool SplitBody(string ddl, int start, out List<string> items, out string options)
    {
        items = [];
        options = "";
        int depth = 1;
        char quote = '\0';
        for (int i = start; i < ddl.Length; i++)
        {
            char next = ddl[i];
            if (quote != '\0')
            {
                if (quote != '`' && next == '\\') i++;
                else if (next == quote)
                {
                    if (i + 1 < ddl.Length && ddl[i + 1] == quote) i++;
                    else quote = '\0';
                }
                continue;
            }
            if (next is '`' or '\'' or '"') quote = next;
            else if (next == '(') depth++;
            else if (next == ')' && --depth == 0)
            {
                items.Add(ddl[start..i].Trim());
                options = ddl[(i + 1)..].Trim();
                return true;
            }
            else if (next == ',' && depth == 1)
            {
                items.Add(ddl[start..i].Trim());
                start = i + 1;
            }
        }
        return false;
    }
}
