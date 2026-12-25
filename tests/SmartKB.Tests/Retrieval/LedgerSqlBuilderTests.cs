using System.Text.Json;
using SmartKB.AI.Retrieval;

namespace SmartKB.Tests.Retrieval;

/// <summary>
/// 台账 SQL 构建器（纯函数）：验证拼出来的语句与参数，
/// 不连数据库。覆盖 text 列取键、数值守卫、日期归一、聚合、授权片段。
/// </summary>
public class LedgerSqlBuilderTests
{
    private static readonly string[] Whitelist = ["合同编号", "金额", "签订日期", "客户名称"];

    private static LedgerQueryPlan Rows(params LedgerFilter[] filters) =>
        LedgerSqlBuilder.BuildRows(7, filters, Whitelist, maxRows: 50);

    // 明细查询，text 列先转 jsonb 再取键，值走参数。
    [Fact]
    public void DetailQuery_CastsTextToJsonbAndParameterizesValues()
    {
        var plan = Rows(new LedgerFilter("合同编号", "eq", "HT-001"));

        Assert.Contains("(\"RowDataJson\"::jsonb)->>'合同编号' = {1}", plan.Sql);
        Assert.StartsWith("SELECT * FROM kb_ledger_rows WHERE \"KbId\" = {0}", plan.Sql);
        Assert.Equal(new object[] { 7L, "HT-001", 50 }, plan.Parameters);
    }

    // 直接对 text 列用取键操作符，不会出现在语句里。
    [Fact]
    public void KeyExtraction_NeverAppliesJsonOperatorDirectlyToText()
    {
        // 回归：列是 text，语句里每次取键前都必须有 ::jsonb
        var plan = Rows(new LedgerFilter("金额", "gt", "1000"), new LedgerFilter("客户名称", "contains", "东风"));

        Assert.DoesNotContain("\"RowDataJson\"->>", plan.Sql);
        // 数值守卫里取了两次键，包含条件里取了一次
        Assert.Equal(3, plan.Sql.Split("(\"RowDataJson\"::jsonb)->>").Length - 1);
    }

    // 数值比较，先判断是数字再转换，非数字行不参与也不会报错。
    [Fact]
    public void NumericComparison_ValidatesBeforeCastingAndSkipsNonNumbers()
    {
        var plan = Rows(new LedgerFilter("金额", "gt", "1000"));

        Assert.Contains("(CASE WHEN (\"RowDataJson\"::jsonb)->>'金额' ~ '^-?[0-9]+(\\.[0-9]+)?$' " +
                       "THEN ((\"RowDataJson\"::jsonb)->>'金额')::numeric END) > {1}::numeric", plan.Sql);
        Assert.Equal(new object[] { 7L, "1000", 50 }, plan.Parameters);
    }

    // 数值的写法不规整，参数归一成数字字面量。
    [Theory]
    [InlineData(".5", "0.5")]
    [InlineData(" 12 ", "12")]
    [InlineData("-3.25", "-3.25")]
    public void NumericParameter_NormalizesNonstandardNumberFormats(string input, string expected)
    {
        var plan = Rows(new LedgerFilter("金额", "gt", input));

        Assert.Contains("::numeric END) > {1}::numeric", plan.Sql);
        Assert.Equal(expected, plan.Parameters[1]);
    }

    // 不是纯数字的值，退化为文本比较。
    [Theory]
    [InlineData("1,000")]
    [InlineData("1e5")]
    [InlineData("待定")]
    public void NonNumericValue_FallsBackToTextComparison(string input)
    {
        var plan = Rows(new LedgerFilter("金额", "gt", input));

        Assert.DoesNotContain("CASE WHEN", plan.Sql);
        Assert.Contains("->>'金额' > {1}", plan.Sql);
        Assert.Equal(input, plan.Parameters[1]);
    }

    // 日期的大小比较，按天取边界并统一成 ISO 格式。
    [Theory]
    [InlineData("gt", ">=", "2026-01-06")]  // 某天之后：从次日零点起（含）
    [InlineData("gte", ">=", "2026-01-05")]
    [InlineData("lt", "<", "2026-01-05")]
    [InlineData("lte", "<", "2026-01-06")]  // 含当天：到次日零点为止（不含）
    public void DateComparison_UsesIsoDayBoundaries(string op, string pgOp, string bound)
    {
        var plan = Rows(new LedgerFilter("签订日期", op, "2026/1/5"));

        Assert.Contains("->>'签订日期' " + pgOp + " {1}", plan.Sql);
        Assert.Equal(bound, plan.Parameters[1]);
    }

    // 日期的等于，按天前缀匹配，带时间的行也算命中。
    [Fact]
    public void DateEquality_MatchesDayPrefixIncludingTimestamps()
    {
        var plan = Rows(new LedgerFilter("签订日期", "eq", "2026-01-05"));

        Assert.Contains("->>'签订日期' LIKE {1}", plan.Sql);
        Assert.Equal("2026-01-05%", plan.Parameters[1]);
    }

    // 带时间的筛选值，按完整时间精确比较。
    [Fact]
    public void TimestampFilter_ComparesExactTime()
    {
        var plan = Rows(new LedgerFilter("签订日期", "gte", "2026/1/5 9:30"));

        Assert.Contains("->>'签订日期' >= {1}", plan.Sql);
        Assert.Equal("2026-01-05 09:30:00", plan.Parameters[1]);
    }

    // 编号和版本号，不会被当成日期。
    [Theory]
    [InlineData("HT-001")]
    [InlineData("2026-01")]
    [InlineData("20260105")]
    [InlineData("1.2.3")]
    [InlineData("2026.1.5")]
    public void DateParsing_ExcludesIdentifiersAndVersionNumbers(string input)
    {
        var plan = Rows(new LedgerFilter("合同编号", "gte", input));

        // 日期路径会把值改写成 ISO 格式并换成 >= / <；这里要求原值原样作为参数
        Assert.Equal(input, plan.Parameters[1]);
        Assert.DoesNotContain("2026-01-05", plan.Sql);
    }

    // 包含查询会转义参数并在两侧添加通配符。
    [Fact]
    public void Contains_EscapesValueAndAddsWildcards()
    {
        var plan = Rows(new LedgerFilter("客户名称", "contains", "50%_x"));

        Assert.Contains("->>'客户名称' ILIKE {1}", plan.Sql);
        Assert.Equal(@"%50\%\_x%", plan.Parameters[1]);
    }

    // 多个条件，顺序拼接，参数与占位符一一对应。
    [Fact]
    public void MultipleFilters_PreserveParameterAndPlaceholderOrder()
    {
        var plan = Rows(
            new LedgerFilter("客户名称", "contains", "东风"),
            new LedgerFilter("金额", "lt", "5000"),
            new LedgerFilter("签订日期", "gte", "2025-06-01"));

        Assert.Equal(3, plan.Sql.Split(" AND ").Length - 1);
        Assert.Equal(new object[] { 7L, "%东风%", "5000", "2025-06-01", 50 }, plan.Parameters);
    }

    // 筛选条件超过八个时拒绝查询。
    [Fact]
    public void FilterCount_RejectsMoreThanEightConditions()
    {
        var filters = Enumerable.Range(0, LedgerSqlBuilder.MaxFilters + 1)
            .Select(_ => new LedgerFilter("金额", "gt", "1")).ToList();

        var ex = Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildRows(7, filters, Whitelist, 50));
        Assert.Contains("过滤条件最多", ex.Message);
    }

    // 拒绝字段名或值为空的筛选条件。
    [Theory]
    [InlineData("", "eq", "x")]
    [InlineData("金额", "eq", "")]
    [InlineData("金额", "eq", "   ")]
    public void Filter_RejectsEmptyFieldsAndValues(string field, string op, string value)
    {
        Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildRows(7, [new LedgerFilter(field, op, value)], Whitelist, 50));
    }

    // 拒绝超长的筛选值。
    [Fact]
    public void Filter_RejectsOversizedValues()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildRows(7, [new LedgerFilter("金额", "eq", new string('x', 300))], Whitelist, 50));
        Assert.Contains("过滤值过长", ex.Message);
    }

    // 行数上限，被夹到 1 到 200 之间。
    [Fact]
    public void RowLimit_ClampsBetweenOneAndTwoHundred()
    {
        Assert.Equal(200, LedgerSqlBuilder.BuildRows(7, [new("金额", "gt", "1")], Whitelist, 99999).Parameters[^1]);
        Assert.Equal(1, LedgerSqlBuilder.BuildRows(7, [new("金额", "gt", "1")], Whitelist, 0).Parameters[^1]);
    }

    // 授权片段，占位符从 1 开始编号。
    [Fact]
    public void AuthorizationClause_StartsPlaceholderNumberingAtOne()
    {
        var (sql, parameters) = LedgerSqlBuilder.DocumentGrantFilter(userId: 42, roleIds: [3L, 5L]);

        Assert.Contains("\"UserId\" = {1}", sql);
        Assert.Contains("\"RoleId\" = {2}", sql);
        Assert.Contains("\"RoleId\" = {3}", sql);
        Assert.Equal(new object[] { 42L, 3L, 5L }, parameters);
    }

    // 授权片段，接在知识库条件之后，参数不串位。
    [Fact]
    public void AuthorizationClause_PreservesParametersAfterKnowledgeBaseFilter()
    {
        var (aclSql, aclParams) = LedgerSqlBuilder.DocumentGrantFilter(42, [3L]);
        var plan = LedgerSqlBuilder.BuildRows(7, [new("金额", "gt", "1")], Whitelist, 50, aclSql, aclParams);

        var where = plan.Sql[(plan.Sql.IndexOf("WHERE ", StringComparison.Ordinal) + 6)..];
        var parts = where.Split(" AND ", 2);
        Assert.Equal("\"KbId\" = {0}", parts[0]);
        Assert.StartsWith("(\"SourceDocumentId\" NOT IN", parts[1]);
        Assert.Equal(new object[] { 7L, 42L, 3L, "1", 50 }, plan.Parameters);
    }

    // 统计行数时可省略字段名。
    [Fact]
    public void Count_AllowsMissingField()
    {
        var plan = LedgerSqlBuilder.BuildAggregate(7, [new("客户名称", "contains", "东风")], Whitelist, "count", null);

        Assert.Contains("SELECT NULL::text AS v", plan.Sql);
        Assert.Contains("COUNT(*) AS \"Rows\"", plan.Sql);
        Assert.Equal(new object[] { 7L, "%东风%" }, plan.Parameters);
    }

    // 一次聚合查询返回行数、合计、平均值和极值。
    [Fact]
    public void Aggregation_ReturnsCountSumAverageAndExtremesInOneQuery()
    {
        var plan = LedgerSqlBuilder.BuildAggregate(7, [new("客户名称", "contains", "东风")], Whitelist, "SUM", "金额");

        Assert.Contains("COUNT(*) AS \"Rows\", COUNT(CASE WHEN v ~ '^-?[0-9]+(\\.[0-9]+)?$' THEN v::numeric END) AS \"NumericRows\"", plan.Sql);
        Assert.Contains("SUM(CASE WHEN v ~ '^-?[0-9]+(\\.[0-9]+)?$' THEN v::numeric END) AS \"Sum\"", plan.Sql);
        Assert.Contains("AS \"Avg\"", plan.Sql);
        Assert.Contains("AS \"MinText\", MAX(v) AS \"MaxText\"", plan.Sql);
        Assert.Contains("FROM (SELECT (\"RowDataJson\"::jsonb)->>'金额' AS v FROM kb_ledger_rows WHERE", plan.Sql);
    }

    // 合计平均最值，必须指定聚合字段。
    [Theory]
    [InlineData("sum", null)]
    [InlineData("avg", "  ")]
    public void NumericAggregates_RequireField(string aggregate, string? field)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildAggregate(7, [new("金额", "gt", "1")], Whitelist, aggregate, field));
        Assert.Contains("必须指定聚合字段", ex.Message);
    }

    // 拒绝对白名单外的字段进行聚合。
    [Fact]
    public void Aggregation_RejectsFieldsOutsideAllowlist()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildAggregate(7, [new("金额", "gt", "1")], Whitelist, "sum", "密码"));
        Assert.Contains("非法台账字段", ex.Message);
    }

    // 拒绝不支持的聚合方式。
    [Theory]
    [InlineData("median")]
    [InlineData("")]
    public void Aggregation_RejectsUnsupportedOperations(string aggregate)
    {
        Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildAggregate(7, [new("金额", "gt", "1")], Whitelist, aggregate, "金额"));
    }
}

/// <summary>台账工具入参（filters JSON）的解析</summary>
public class LedgerFilterParserTests
{
    // 空输入表示没有筛选条件。
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("null")]
    public void EmptyInput_ReturnsNoFilters(string? json)
    {
        Assert.Empty(LedgerFilterParser.Parse(json));
    }

    // 数组中每项对应一个条件，字段和值去除首尾空白，操作符默认为 eq。
    [Fact]
    public void FilterArray_TrimsFieldsAndValuesAndDefaultsToEquality()
    {
        var filters = LedgerFilterParser.Parse(
            """[{"field":"客户名称","op":"contains","value":" 东风 "},{"field":"金额","value":"1000"}]""");

        Assert.Equal(2, filters.Count);
        Assert.Equal(new LedgerFilter("客户名称", "contains", "东风"), filters[0]);
        Assert.Equal(new LedgerFilter("金额", "eq", "1000"), filters[1]);
    }

    // 接受单个筛选对象，并将数字值转成文本。
    [Fact]
    public void SingleFilterObject_ConvertsNumbersToText()
    {
        var filters = LedgerFilterParser.Parse("""{"Field":"金额","Op":"gte","Value":1000.5}""");

        Assert.Equal(new LedgerFilter("金额", "gte", "1000.5"), Assert.Single(filters));
    }

    // 坏 JSON，抛 JsonException，由工具转成可读错误。
    [Fact]
    public void InvalidJson_ThrowsJsonException()
    {
        Assert.ThrowsAny<JsonException>(() => LedgerFilterParser.Parse("[{\"field\":"));
    }

    // 不是数组或对象，抛可读异常。
    [Fact]
    public void FilterInput_RejectsNonArrayAndNonObjectValues()
    {
        var ex = Assert.Throws<ArgumentException>(() => LedgerFilterParser.Parse("\"金额=1000\""));
        Assert.Contains("JSON 数组或对象", ex.Message);
    }

    // 数组元素不是对象，抛可读异常。
    [Fact]
    public void FilterArray_RejectsNonObjectEntries()
    {
        var ex = Assert.Throws<ArgumentException>(() => LedgerFilterParser.Parse("[\"金额\"]"));
        Assert.Contains("必须是对象", ex.Message);
    }
}
