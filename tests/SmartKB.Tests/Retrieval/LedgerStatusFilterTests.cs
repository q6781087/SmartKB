using SmartKB.AI.Retrieval;
using SmartKB.Abstractions.Domain.Enums;
using Xunit;

namespace SmartKB.Tests.Retrieval;

/// <summary>
/// 台账查询的状态过滤：与检索层"检索只认 Indexed"同一条原则——
/// Disabled/Failed 文档的台账行不参与结构化查询。SQL 是纯函数拼装，测试锁定占位符编号
/// （{0} 永远留给 KbId，后续过滤的参数依次接排）。
/// </summary>
public class LedgerStatusFilterTests
{
    // 状态过滤默认占位符从 1 开始，参数是 Indexed 枚举值。
    [Fact]
    public void StatusFilter_UsesPlaceholderOneAndIndexedEnumByDefault()
    {
        var (sql, parameters) = LedgerSqlBuilder.IndexedSourceFilter();

        Assert.Contains("\"SourceDocumentId\" IN (SELECT \"Id\" FROM kb_documents WHERE \"Status\" = {1})", sql);
        var p = Assert.Single(parameters);
        Assert.Equal((int)DocumentStatus.Indexed, p);
    }

    // 状态过滤占位符可指定起始偏移。
    [Fact]
    public void StatusFilter_SupportsPlaceholderStartIndex()
    {
        var (sql, _) = LedgerSqlBuilder.IndexedSourceFilter(startIndex: 3);

        Assert.Contains("\"Status\" = {3}", sql);
    }

    // 授权过滤占位符从指定偏移开始。
    [Fact]
    public void GrantFilter_SupportsPlaceholderStartIndex()
    {
        var (sql, parameters) = LedgerSqlBuilder.DocumentGrantFilter(7, [3, 8], startIndex: 2);

        // 状态过滤占了 {1}，授权过滤的用户占位符顺延为 {2}，角色依次 {3} {4}
        Assert.Contains("\"UserId\" = {2}", sql);
        Assert.Contains("\"RoleId\" = {3}", sql);
        Assert.Contains("\"RoleId\" = {4}", sql);
        Assert.Equal(3, parameters.Count);
        Assert.Equal(7L, parameters[0]);
        Assert.Equal(3L, parameters[1]);
        Assert.Equal(8L, parameters[2]);
    }

    // 组合状态与授权过滤，占位符编号连续不重叠。
    [Fact]
    public void CombinedStatusAndGrantFilter_KeepsPlaceholdersSequential()
    {
        // 模拟 LedgerQueryService.QueryAsync 的组装：kbId={0}，状态={1}，授权从 {2} 起
        var (statusSql, statusParams) = LedgerSqlBuilder.IndexedSourceFilter();
        var (aclSql, aclParams) = LedgerSqlBuilder.DocumentGrantFilter(7, [3], startIndex: 1 + statusParams.Count);
        var extraWhere = $"{statusSql} AND {aclSql}";
        var extraParameters = statusParams.Concat(aclParams).ToList();

        var plan = LedgerSqlBuilder.BuildRows(
            42, [new LedgerFilter("设备", "eq", "泵A")], ["设备"], 50,
            extraWhere, extraParameters);

        Assert.Contains("\"KbId\" = {0}", plan.Sql);
        Assert.Contains("\"Status\" = {1}", plan.Sql);
        Assert.Contains("\"UserId\" = {2}", plan.Sql);
        Assert.Contains("\"RoleId\" = {3}", plan.Sql);
        // 参数顺序：kbId, Indexed 枚举值, userId, roleId, 过滤值, LIMIT
        Assert.Equal(42L, plan.Parameters[0]);
        Assert.Equal((int)DocumentStatus.Indexed, plan.Parameters[1]);
        Assert.Equal(7L, plan.Parameters[2]);
        Assert.Equal(3L, plan.Parameters[3]);
        Assert.Equal("泵A", plan.Parameters[4]);
    }
}
