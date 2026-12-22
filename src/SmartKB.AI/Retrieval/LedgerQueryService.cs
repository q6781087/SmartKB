using System.Globalization;
using System.Text.Json;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.Abstractions.Persistence;

namespace SmartKB.AI.Retrieval;

/// <summary>台账过滤条件（LLM 只允许产出此结构，字段必须通过白名单校验）</summary>
public record LedgerFilter(string Field, string Op, string Value);

/// <summary>聚合方式（固定集合）</summary>
public static class LedgerAggregates
{
    public const string Count = "count";
    public const string Sum = "sum";
    public const string Avg = "avg";
    public const string Min = "min";
    public const string Max = "max";

    public static readonly string[] Allowed = [Count, Sum, Avg, Min, Max];
}

/// <summary>聚合结果：Rows 满足条件的行数；NumericRows 其中该字段是数字的行数</summary>
public sealed record LedgerAggregateResult(
    long Rows, long NumericRows, decimal? Sum, decimal? Avg, string? Min, string? Max);

/// <summary>一条已校验的 SQL 及其参数</summary>
public sealed record LedgerQueryPlan(string Sql, IReadOnlyList<object> Parameters);

/// <summary>
/// 台账结构化查询（kb_ledger_rows）。
/// 安全边界：字段名必须在该库实际存在的 JSON 键白名单内（不白名单不进 SQL），
/// 操作符只允许固定集合，值一律走参数化——LLM 产出仅作"参数"，不拼 SQL。
/// SQL 的拼接在 <see cref="LedgerSqlBuilder"/>（纯函数，可单测）。
/// 文档级授权（v1.6）：有授权记录的来源文档仅白名单用户/角色可查。
/// </summary>
public interface ILedgerQueryService
{
    /// <summary>该库台账实际存在的字段名（全部行的 JSON 键，供工具描述与白名单）</summary>
    Task<List<string>> GetLedgerFieldsAsync(long kbId, CancellationToken ct = default);

    /// <summary>按过滤条件查询台账行（最多 maxRows 行）；caller=null 视为管理员，不做文档级过滤</summary>
    Task<List<Dictionary<string, string>>> QueryAsync(
        long kbId, IReadOnlyList<LedgerFilter> filters, int maxRows = 50,
        Tools.ToolCaller? caller = null, CancellationToken ct = default);

    /// <summary>在过滤条件上做聚合（count / sum / avg / min / max）；数值聚合只统计该字段是数字的行</summary>
    Task<LedgerAggregateResult> AggregateAsync(
        long kbId, IReadOnlyList<LedgerFilter> filters, string aggregate, string? aggregateField,
        Tools.ToolCaller? caller = null, CancellationToken ct = default);
}

/// <summary>把 LLM 传入的 filters JSON 解析为过滤条件（纯函数）</summary>
public static class LedgerFilterParser
{
    /// <summary>接受 JSON 数组或单个对象；空串 / [] / {} / null 视为无条件。坏 JSON 抛 JsonException。</summary>
    public static List<LedgerFilter> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() is "[]" or "{}" or "null")
            return [];

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
            return [ReadOne(doc.RootElement)];
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("filters 必须是 JSON 数组或对象");

        return [.. doc.RootElement.EnumerateArray().Select(ReadOne)];

        static LedgerFilter ReadOne(JsonElement el)
        {
            if (el.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("过滤条件必须是对象");
            var field = GetString(el, "field") ?? GetString(el, "Field") ?? "";
            var op = GetString(el, "op") ?? GetString(el, "Op") ?? "eq";
            var value = GetString(el, "value") ?? GetString(el, "Value") ?? "";
            return new LedgerFilter(field.Trim(), op.Trim(), value.Trim());
        }

        static string? GetString(JsonElement el, string name) =>
            el.TryGetProperty(name, out var v)
                ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Null ? null : v.GetRawText()
                : null;
    }
}

/// <summary>
/// 台账 SQL 构建器（纯函数，无 DB 依赖，可单测）。
///
/// 三个此前的问题在这里一并处理：
/// 1. RowDataJson 列在 PostgreSQL 里是 text，不是 jsonb：取键前必须先 ::jsonb，否则操作符不存在、查询直接报错。
/// 2. 数值比较原先对整列 ::numeric，列里有一行不是数字就整条查询失败：
///    现在用 CASE WHEN 先判断是否为数字再转换，非数字的行不参与数值比较。
/// 3. 日期原先按单元格显示出来的文字比较，格式不统一就比错：
///    筛选值里的日期统一成 ISO 格式（入库时 Excel 日期单元格同样已统一，见 XlsxDocumentParser）。
/// </summary>
public static class LedgerSqlBuilder
{
    public static readonly string[] AllowedOps = ["eq", "contains", "gt", "gte", "lt", "lte"];

    public const int MaxFilters = 8;
    public const int MaxValueLength = 256;

    /// <summary>可以安全转成 numeric 的文本形态：可选负号 + 数字 + 可选小数部分</summary>
    private const string NumericPattern = @"^-?[0-9]+(\.[0-9]+)?$";

    private const NumberStyles NumericStyle =
        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;

    /// <summary>认定为日期的输入形态。只认年月日的分隔写法，避免把编号、版本号当成日期</summary>
    private static readonly string[] DateFormats =
    [
        "yyyy-M-d", "yyyy/M/d",
        "yyyy-M-d H:mm", "yyyy/M/d H:mm",
        "yyyy-M-d H:mm:ss", "yyyy/M/d H:mm:ss"
    ];

    /// <summary>行里某个字段的取值表达式。列是 text，先转 jsonb 再取键。</summary>
    private static string ValueExpr(string field) =>
        $"(\"RowDataJson\"::jsonb)->>'{field.Replace("'", "''")}'";

    /// <summary>白名单 + 操作符 + 取值长度校验；不过直接抛 ArgumentException（工具捕获后回给模型）</summary>
    public static void Validate(IReadOnlyList<LedgerFilter> filters, IReadOnlyCollection<string> whitelist)
    {
        if (filters.Count == 0)
            throw new ArgumentException("至少需要一个过滤条件");
        if (filters.Count > MaxFilters)
            throw new ArgumentException($"过滤条件最多 {MaxFilters} 个");

        foreach (var f in filters)
        {
            if (string.IsNullOrWhiteSpace(f.Field))
                throw new ArgumentException("过滤字段不能为空");
            if (!whitelist.Contains(f.Field.Trim(), StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"非法台账字段：{f.Field}");
            if (!AllowedOps.Contains(f.Op.Trim().ToLowerInvariant()))
                throw new ArgumentException($"非法操作符：{f.Op}（仅支持 eq/contains/gt/gte/lt/lte）");
            if (string.IsNullOrWhiteSpace(f.Value))
                throw new ArgumentException($"字段 {f.Field} 的过滤值不能为空");
            if (f.Value.Trim().Length > MaxValueLength)
                throw new ArgumentException("过滤值过长（上限 256 字符）");
        }
    }

    /// <summary>
    /// 台账行只认已入库文档的分块——与检索层"检索只认 Indexed"（文档生命周期篇）是同一条原则：
    /// Disabled（软下线）、Failed（失败清残留，正常无行）文档的行不参与结构化查询。
    /// 占位符从 <paramref name="startIndex"/> 开始（0 固定留给 KbId）。
    /// </summary>
    public static (string Sql, IReadOnlyList<object> Parameters) IndexedSourceFilter(int startIndex = 1) =>
        ($"\"SourceDocumentId\" IN (SELECT \"Id\" FROM kb_documents WHERE \"Status\" = {{{startIndex}}})",
        [BoxedIndexedStatus]);

    private static readonly object BoxedIndexedStatus = (int)DocumentStatus.Indexed;

    /// <summary>
    /// 文档级授权过滤片段：来源文档没有授权记录 → 可查；有授权记录 → 仅本人或本角色在名单内可查。
    /// 占位符从 <paramref name="startIndex"/> 开始编号（0 固定留给 KbId，前面可能还有状态过滤等参数）。
    /// </summary>
    public static (string Sql, IReadOnlyList<object> Parameters) DocumentGrantFilter(
        long userId, IReadOnlyList<long> roleIds, int startIndex = 1)
    {
        var conds = new List<string> { $"\"UserId\" = {{{startIndex}}}" };
        var parameters = new List<object> { userId };
        foreach (var roleId in roleIds)
        {
            conds.Add($"\"RoleId\" = {{{parameters.Count + startIndex}}}");
            parameters.Add(roleId);
        }
        var granted = $"SELECT \"DocumentId\" FROM kb_document_grants WHERE {string.Join(" OR ", conds)}";
        return ($"(\"SourceDocumentId\" NOT IN (SELECT \"DocumentId\" FROM kb_document_grants) " +
                $"OR \"SourceDocumentId\" IN ({granted}))", parameters);
    }

    /// <summary>明细查询：SELECT * ... WHERE 条件 ... LIMIT maxRows</summary>
    public static LedgerQueryPlan BuildRows(
        long kbId, IReadOnlyList<LedgerFilter> filters, IReadOnlyCollection<string> whitelist, int maxRows,
        string? extraWhere = null, IReadOnlyList<object>? extraParameters = null)
    {
        var (wheres, parameters) = BuildWhere(kbId, filters, whitelist, extraWhere, extraParameters);

        var sql = $"SELECT * FROM kb_ledger_rows WHERE {string.Join(" AND ", wheres)} LIMIT {{{parameters.Count}}}";
        parameters.Add(Math.Clamp(maxRows, 1, 200));
        return new LedgerQueryPlan(sql, parameters);
    }

    /// <summary>聚合查询：一次取回计数、数值合计/平均、数值与文本的最值，由调用方按需挑选</summary>
    public static LedgerQueryPlan BuildAggregate(
        long kbId, IReadOnlyList<LedgerFilter> filters, IReadOnlyCollection<string> whitelist,
        string aggregate, string? aggregateField,
        string? extraWhere = null, IReadOnlyList<object>? extraParameters = null)
    {
        var agg = aggregate.Trim().ToLowerInvariant();
        if (!LedgerAggregates.Allowed.Contains(agg))
            throw new ArgumentException($"不支持的聚合方式：{aggregate}（仅支持 count/sum/avg/min/max）");

        var field = aggregateField?.Trim();
        if (string.IsNullOrEmpty(field))
        {
            if (agg != LedgerAggregates.Count)
                throw new ArgumentException($"聚合 {agg} 必须指定聚合字段");
            field = null; // count 可以不带字段
        }

        if (field is not null && !whitelist.Contains(field, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"非法台账字段：{field}");

        var (wheres, parameters) = BuildWhere(kbId, filters, whitelist, extraWhere, extraParameters);

        var v = field is null ? "NULL::text" : ValueExpr(field);
        var numeric = $"CASE WHEN v ~ '{NumericPattern}' THEN v::numeric END";
        var sql = $"SELECT COUNT(*) AS \"Rows\", COUNT({numeric}) AS \"NumericRows\", " +
                  $"SUM({numeric}) AS \"Sum\", AVG({numeric}) AS \"Avg\", " +
                  $"MIN({numeric}) AS \"MinNumeric\", MAX({numeric}) AS \"MaxNumeric\", " +
                  $"MIN(v) AS \"MinText\", MAX(v) AS \"MaxText\" " +
                  $"FROM (SELECT {v} AS v FROM kb_ledger_rows WHERE {string.Join(" AND ", wheres)}) AS t";
        return new LedgerQueryPlan(sql, parameters);
    }

    private static (List<string> Wheres, List<object> Parameters) BuildWhere(
        long kbId, IReadOnlyList<LedgerFilter> filters, IReadOnlyCollection<string> whitelist,
        string? extraWhere, IReadOnlyList<object>? extraParameters)
    {
        Validate(filters, whitelist);

        var wheres = new List<string> { "\"KbId\" = {0}" };
        var parameters = new List<object> { kbId };

        if (extraWhere is not null)
        {
            wheres.Add(extraWhere);
            parameters.AddRange(extraParameters ?? []);
        }

        foreach (var f in filters)
        {
            var field = f.Field.Trim();
            var op = f.Op.Trim().ToLowerInvariant();
            var value = f.Value.Trim();
            var v = ValueExpr(field);

            void Add(string condition, object parameter)
            {
                wheres.Add(condition);
                parameters.Add(parameter);
            }

            switch (op)
            {
                case "eq" when TryNormalizeDate(value, out var eqDate, out _):
                    // 日期只精确到天：库里带时间的行也算命中
                    Add($"{v} LIKE {{{parameters.Count}}}", EscapeLike(eqDate) + "%");
                    break;

                case "eq":
                    Add($"{v} = {{{parameters.Count}}}", value);
                    break;

                case "contains":
                    Add($"{v} ILIKE {{{parameters.Count}}}", $"%{EscapeLike(value)}%");
                    break;

                default:
                    if (TryNormalizeDate(value, out var dateText, out var hasTime))
                    {
                        // 按天比较：gte/lt 用当天，lte 用次日零点（不含），gt 用次日零点（含）
                        if (hasTime)
                        {
                            Add($"{v} {PgOp(op)} {{{parameters.Count}}}", dateText);
                        }
                        else
                        {
                            var day = DateTime.ParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                            var nextDay = day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                            var (bound, pgOp) = op switch
                            {
                                "gt" => (nextDay, ">="),
                                "lte" => (nextDay, "<"),
                                _ => (dateText, PgOp(op))
                            };
                            Add($"{v} {pgOp} {{{parameters.Count}}}", bound);
                        }
                    }
                    else if (IsNumeric(value, out var numericText))
                    {
                        // CASE 保证先判断再转换：非数字的行得到 NULL，不参与比较，也不会让整条查询失败
                        Add($"(CASE WHEN {v} ~ '{NumericPattern}' THEN ({v})::numeric END) {PgOp(op)} {{{parameters.Count}}}", numericText);
                    }
                    else
                    {
                        Add($"{v} {PgOp(op)} {{{parameters.Count}}}", value);
                    }
                    break;
            }
        }

        return (wheres, parameters);
    }

    private static bool IsNumeric(string value, out string normalized)
    {
        normalized = value;
        if (!decimal.TryParse(value, NumericStyle, CultureInfo.InvariantCulture, out var number))
            return false;
        if (!System.Text.RegularExpressions.Regex.IsMatch(value, NumericPattern))
            normalized = number.ToString(CultureInfo.InvariantCulture); // 如 ".5" → "0.5"
        return true;
    }

    /// <summary>
    /// 把筛选值识别为日期并格式化成 ISO（yyyy-MM-dd 或 yyyy-MM-dd HH:mm[:ss]）。
    /// hasTime = true 时返回值带时间部分。不是日期时返回 false。
    /// </summary>
    public static bool TryNormalizeDate(string value, out string normalized, out bool hasTime)
    {
        normalized = value;
        hasTime = false;
        if (value.Length is < 8 or > 19 || !(value.Contains('/') || value.Contains('-')))
            return false;

        if (!DateTime.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var date))
            return false;

        hasTime = date.TimeOfDay != TimeSpan.Zero;
        normalized = hasTime
            ? date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return true;
    }

    private static string PgOp(string op) => op switch
    {
        "gt" => ">",
        "gte" => ">=",
        "lt" => "<",
        "lte" => "<=",
        _ => "="
    };

    private static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}

public class LedgerQueryService(ILedgerStore store, IUserStore users) : ILedgerQueryService
{
    public async Task<List<string>> GetLedgerFieldsAsync(long kbId, CancellationToken ct = default)
    {
        if (store.IsRelational)
            // 在数据库端取该库全部行的键（不再只采样前 200 行）
            return await store.ListFieldNamesAsync(kbId, ct);

        // 非关系型提供程序（单测用 InMemory）：逐行解析
        var jsons = await store.ListRowJsonsAsync(kbId, ct);

        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var json in jsons)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in doc.RootElement.EnumerateObject())
                    keys.Add(prop.Name);
            }
            catch (JsonException) { /* 单行坏数据跳过 */ }
        }
        return [.. keys];
    }

    public async Task<List<Dictionary<string, string>>> QueryAsync(
        long kbId, IReadOnlyList<LedgerFilter> filters, int maxRows = 50,
        Tools.ToolCaller? caller = null, CancellationToken ct = default)
    {
        var whitelist = await GetLedgerFieldsAsync(kbId, ct);
        var (statusSql, statusParams) = LedgerSqlBuilder.IndexedSourceFilter();
        var (aclSql, aclParameters) = await BuildDocumentGrantFilterAsync(kbId, caller, ct);

        // 两段过滤都拼进 extraWhere：状态过滤参数在前（{1}），授权过滤占位符接着编号
        var extraWhere = aclSql is null ? statusSql : $"{statusSql} AND {aclSql}";
        var extraParameters = statusParams.Concat(aclParameters).ToList();
        var plan = LedgerSqlBuilder.BuildRows(kbId, filters, whitelist, maxRows, extraWhere, extraParameters);

        var rows = await store.QueryRowsAsync(plan.Sql, plan.Parameters, ct);

        return rows.Select(ToPlainDict).ToList();
    }

    public async Task<LedgerAggregateResult> AggregateAsync(
        long kbId, IReadOnlyList<LedgerFilter> filters, string aggregate, string? aggregateField,
        Tools.ToolCaller? caller = null, CancellationToken ct = default)
    {
        var whitelist = await GetLedgerFieldsAsync(kbId, ct);
        var (statusSql, statusParams) = LedgerSqlBuilder.IndexedSourceFilter();
        var (aclSql, aclParameters) = await BuildDocumentGrantFilterAsync(kbId, caller, ct);

        var extraWhere = aclSql is null ? statusSql : $"{statusSql} AND {aclSql}";
        var extraParameters = statusParams.Concat(aclParameters).ToList();
        var plan = LedgerSqlBuilder.BuildAggregate(
            kbId, filters, whitelist, aggregate, aggregateField, extraWhere, extraParameters);

        var row = await store.AggregateAsync(plan.Sql, plan.Parameters, ct);

        // 该列全部是数字时，最值按数值比较（否则 "9" 会大于 "10"）；否则按文本比较
        var allNumeric = row.Rows > 0 && row.NumericRows == row.Rows;
        var min = row.Rows == 0 ? null : allNumeric ? Format(row.MinNumeric) : row.MinText;
        var max = row.Rows == 0 ? null : allNumeric ? Format(row.MaxNumeric) : row.MaxText;
        var avg = row.Avg is { } a
            ? Math.Round(a, 4, MidpointRounding.AwayFromZero)
            : (decimal?)null;

        return new LedgerAggregateResult(row.Rows, row.NumericRows, row.Sum, avg, min, max);

        static string? Format(decimal? value) => value?.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>该库来源文档存在授权记录时，非管理员按本人 / 本角色的授权过滤</summary>
    private async Task<(string? Sql, IReadOnlyList<object> Parameters)> BuildDocumentGrantFilterAsync(
        long kbId, Tools.ToolCaller? caller, CancellationToken ct)
    {
        if (caller is null || caller.IsAdmin) return (null, []);

        var hasGrants = await store.AnyDocumentGrantInKbAsync(kbId, ct);
        if (!hasGrants) return (null, []);

        var roleIds = await users.ListRoleIdsAsync(caller.UserId, ct);

        return LedgerSqlBuilder.DocumentGrantFilter(caller.UserId, roleIds);
    }

    private static Dictionary<string, string> ToPlainDict(KbLedgerRow row)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(row.RowDataJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                    result[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText();
            }
        }
        catch (JsonException)
        {
            result["_raw"] = row.RowDataJson;
        }
        return result;
    }
}
