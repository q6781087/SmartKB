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

    [Fact]
    public void 明细查询_text列先转jsonb再取键_值走参数()
    {
        var plan = Rows(new LedgerFilter("合同编号", "eq", "HT-001"));

        Assert.Contains("(\"RowDataJson\"::jsonb)->>'合同编号' = {1}", plan.Sql);
        Assert.StartsWith("SELECT * FROM kb_ledger_rows WHERE \"KbId\" = {0}", plan.Sql);
        Assert.Equal(new object[] { 7L, "HT-001", 50 }, plan.Parameters);
    }

    [Fact]
    public void 直接对text列用取键操作符_不会出现在语句里()
    {
        // 回归：列是 text，语句里每次取键前都必须有 ::jsonb
        var plan = Rows(new LedgerFilter("金额", "gt", "1000"), new LedgerFilter("客户名称", "contains", "东风"));

        Assert.DoesNotContain("\"RowDataJson\"->>", plan.Sql);
        // 数值守卫里取了两次键，包含条件里取了一次
        Assert.Equal(3, plan.Sql.Split("(\"RowDataJson\"::jsonb)->>").Length - 1);
    }

    [Fact]
    public void 数值比较_先判断是数字再转换_非数字行不参与也不会报错()
    {
        var plan = Rows(new LedgerFilter("金额", "gt", "1000"));

        Assert.Contains("(CASE WHEN (\"RowDataJson\"::jsonb)->>'金额' ~ '^-?[0-9]+(\\.[0-9]+)?$' " +
                       "THEN ((\"RowDataJson\"::jsonb)->>'金额')::numeric END) > {1}", plan.Sql);
        Assert.Equal(new object[] { 7L, "1000", 50 }, plan.Parameters);
    }

    [Theory]
    [InlineData(".5", "0.5")]
    [InlineData(" 12 ", "12")]
    [InlineData("-3.25", "-3.25")]
    public void 数值的写法不规整_参数归一成数字字面量(string input, string expected)
    {
        var plan = Rows(new LedgerFilter("金额", "gt", input));

        Assert.Contains("::numeric END) > {1}", plan.Sql);
        Assert.Equal(expected, plan.Parameters[1]);
    }

    [Theory]
    [InlineData("1,000")]
    [InlineData("1e5")]
    [InlineData("待定")]
    public void 不是纯数字的值_退化为文本比较(string input)
    {
        var plan = Rows(new LedgerFilter("金额", "gt", input));

        Assert.DoesNotContain("CASE WHEN", plan.Sql);
        Assert.Contains("->>'金额' > {1}", plan.Sql);
        Assert.Equal(input, plan.Parameters[1]);
    }

    [Theory]
    [InlineData("gt", ">=", "2026-01-06")]  // 某天之后：从次日零点起（含）
    [InlineData("gte", ">=", "2026-01-05")]
    [InlineData("lt", "<", "2026-01-05")]
    [InlineData("lte", "<", "2026-01-06")]  // 含当天：到次日零点为止（不含）
    public void 日期的大小比较_按天取边界并统一成ISO格式(string op, string pgOp, string bound)
    {
        var plan = Rows(new LedgerFilter("签订日期", op, "2026/1/5"));

        Assert.Contains("->>'签订日期' " + pgOp + " {1}", plan.Sql);
        Assert.Equal(bound, plan.Parameters[1]);
    }

    [Fact]
    public void 日期的等于_按天前缀匹配_带时间的行也算命中()
    {
        var plan = Rows(new LedgerFilter("签订日期", "eq", "2026-01-05"));

        Assert.Contains("->>'签订日期' LIKE {1}", plan.Sql);
        Assert.Equal("2026-01-05%", plan.Parameters[1]);
    }

    [Fact]
    public void 带时间的筛选值_按完整时间精确比较()
    {
        var plan = Rows(new LedgerFilter("签订日期", "gte", "2026/1/5 9:30"));

        Assert.Contains("->>'签订日期' >= {1}", plan.Sql);
        Assert.Equal("2026-01-05 09:30:00", plan.Parameters[1]);
    }

    [Theory]
    [InlineData("HT-001")]
    [InlineData("2026-01")]
    [InlineData("20260105")]
    [InlineData("1.2.3")]
    [InlineData("2026.1.5")]
    public void 编号和版本号_不会被当成日期(string input)
    {
        var plan = Rows(new LedgerFilter("合同编号", "gte", input));

        // 日期路径会把值改写成 ISO 格式并换成 >= / <；这里要求原值原样作为参数
        Assert.Equal(input, plan.Parameters[1]);
        Assert.DoesNotContain("2026-01-05", plan.Sql);
    }

    [Fact]
    public void 包含_参数两侧加通配并转义()
    {
        var plan = Rows(new LedgerFilter("客户名称", "contains", "50%_x"));

        Assert.Contains("->>'客户名称' ILIKE {1}", plan.Sql);
        Assert.Equal(@"%50\%\_x%", plan.Parameters[1]);
    }

    [Fact]
    public void 多个条件_顺序拼接_参数与占位符一一对应()
    {
        var plan = Rows(
            new LedgerFilter("客户名称", "contains", "东风"),
            new LedgerFilter("金额", "lt", "5000"),
            new LedgerFilter("签订日期", "gte", "2025-06-01"));

        Assert.Equal(3, plan.Sql.Split(" AND ").Length - 1);
        Assert.Equal(new object[] { 7L, "%东风%", "5000", "2025-06-01", 50 }, plan.Parameters);
    }

    [Fact]
    public void 超过八个条件_拒绝()
    {
        var filters = Enumerable.Range(0, LedgerSqlBuilder.MaxFilters + 1)
            .Select(_ => new LedgerFilter("金额", "gt", "1")).ToList();

        var ex = Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildRows(7, filters, Whitelist, 50));
        Assert.Contains("过滤条件最多", ex.Message);
    }

    [Theory]
    [InlineData("", "eq", "x")]
    [InlineData("金额", "eq", "")]
    [InlineData("金额", "eq", "   ")]
    public void 空字段或空值_拒绝(string field, string op, string value)
    {
        Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildRows(7, [new LedgerFilter(field, op, value)], Whitelist, 50));
    }

    [Fact]
    public void 超长值_拒绝()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildRows(7, [new LedgerFilter("金额", "eq", new string('x', 300))], Whitelist, 50));
        Assert.Contains("过滤值过长", ex.Message);
    }

    [Fact]
    public void 行数上限_被夹到1到200之间()
    {
        Assert.Equal(200, LedgerSqlBuilder.BuildRows(7, [new("金额", "gt", "1")], Whitelist, 99999).Parameters[^1]);
        Assert.Equal(1, LedgerSqlBuilder.BuildRows(7, [new("金额", "gt", "1")], Whitelist, 0).Parameters[^1]);
    }

    [Fact]
    public void 授权片段_占位符从1开始编号()
    {
        var (sql, parameters) = LedgerSqlBuilder.DocumentGrantFilter(userId: 42, roleIds: [3L, 5L]);

        Assert.Contains("\"UserId\" = {1}", sql);
        Assert.Contains("\"RoleId\" = {2}", sql);
        Assert.Contains("\"RoleId\" = {3}", sql);
        Assert.Equal(new object[] { 42L, 3L, 5L }, parameters);
    }

    [Fact]
    public void 授权片段_接在知识库条件之后_参数不串位()
    {
        var (aclSql, aclParams) = LedgerSqlBuilder.DocumentGrantFilter(42, [3L]);
        var plan = LedgerSqlBuilder.BuildRows(7, [new("金额", "gt", "1")], Whitelist, 50, aclSql, aclParams);

        var where = plan.Sql[(plan.Sql.IndexOf("WHERE ", StringComparison.Ordinal) + 6)..];
        var parts = where.Split(" AND ", 2);
        Assert.Equal("\"KbId\" = {0}", parts[0]);
        Assert.StartsWith("(\"SourceDocumentId\" NOT IN", parts[1]);
        Assert.Equal(new object[] { 7L, 42L, 3L, "1", 50 }, plan.Parameters);
    }

    [Fact]
    public void 计数_可以不带字段()
    {
        var plan = LedgerSqlBuilder.BuildAggregate(7, [new("客户名称", "contains", "东风")], Whitelist, "count", null);

        Assert.Contains("SELECT NULL::text AS v", plan.Sql);
        Assert.Contains("COUNT(*) AS \"Rows\"", plan.Sql);
        Assert.Equal(new object[] { 7L, "%东风%" }, plan.Parameters);
    }

    [Fact]
    public void 聚合_一次取回计数合计平均和最值()
    {
        var plan = LedgerSqlBuilder.BuildAggregate(7, [new("客户名称", "contains", "东风")], Whitelist, "SUM", "金额");

        Assert.Contains("COUNT(*) AS \"Rows\", COUNT(CASE WHEN v ~ '^-?[0-9]+(\\.[0-9]+)?$' THEN v::numeric END) AS \"NumericRows\"", plan.Sql);
        Assert.Contains("SUM(CASE WHEN v ~ '^-?[0-9]+(\\.[0-9]+)?$' THEN v::numeric END) AS \"Sum\"", plan.Sql);
        Assert.Contains("AS \"Avg\"", plan.Sql);
        Assert.Contains("AS \"MinText\", MAX(v) AS \"MaxText\"", plan.Sql);
        Assert.Contains("FROM (SELECT (\"RowDataJson\"::jsonb)->>'金额' AS v FROM kb_ledger_rows WHERE", plan.Sql);
    }

    [Theory]
    [InlineData("sum", null)]
    [InlineData("avg", "  ")]
    public void 合计平均最值_必须指定聚合字段(string aggregate, string? field)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildAggregate(7, [new("金额", "gt", "1")], Whitelist, aggregate, field));
        Assert.Contains("必须指定聚合字段", ex.Message);
    }

    [Fact]
    public void 聚合字段不在白名单_拒绝()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildAggregate(7, [new("金额", "gt", "1")], Whitelist, "sum", "密码"));
        Assert.Contains("非法台账字段", ex.Message);
    }

    [Theory]
    [InlineData("median")]
    [InlineData("")]
    public void 不支持的聚合方式_拒绝(string aggregate)
    {
        Assert.Throws<ArgumentException>(() =>
            LedgerSqlBuilder.BuildAggregate(7, [new("金额", "gt", "1")], Whitelist, aggregate, "金额"));
    }
}

/// <summary>台账工具入参（filters JSON）的解析</summary>
public class LedgerFilterParserTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("null")]
    public void 空输入_视为无条件(string? json)
    {
        Assert.Empty(LedgerFilterParser.Parse(json));
    }

    [Fact]
    public void 数组_每项一个条件_字段和值去掉首尾空白_操作符默认eq()
    {
        var filters = LedgerFilterParser.Parse(
            """[{"field":"客户名称","op":"contains","value":" 东风 "},{"field":"金额","value":"1000"}]""");

        Assert.Equal(2, filters.Count);
        Assert.Equal(new LedgerFilter("客户名称", "contains", "东风"), filters[0]);
        Assert.Equal(new LedgerFilter("金额", "eq", "1000"), filters[1]);
    }

    [Fact]
    public void 单个对象_也接受_数字值转成文本()
    {
        var filters = LedgerFilterParser.Parse("""{"Field":"金额","Op":"gte","Value":1000.5}""");

        Assert.Equal(new LedgerFilter("金额", "gte", "1000.5"), Assert.Single(filters));
    }

    [Fact]
    public void 坏JSON_抛JsonException_由工具转成可读错误()
    {
        Assert.ThrowsAny<JsonException>(() => LedgerFilterParser.Parse("[{\"field\":"));
    }

    [Fact]
    public void 不是数组或对象_抛可读异常()
    {
        var ex = Assert.Throws<ArgumentException>(() => LedgerFilterParser.Parse("\"金额=1000\""));
        Assert.Contains("JSON 数组或对象", ex.Message);
    }

    [Fact]
    public void 数组元素不是对象_抛可读异常()
    {
        var ex = Assert.Throws<ArgumentException>(() => LedgerFilterParser.Parse("[\"金额\"]"));
        Assert.Contains("必须是对象", ex.Message);
    }
}
