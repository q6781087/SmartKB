using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using SmartKB.Abstractions.Tools;

namespace SmartKB.AI.Tools;

/// <summary>
/// 把一个后台登记的 HTTP 工具包装成 MAF/AIFunction 可识别的函数。
/// 与 AIFunctionFactory.Create(委托) 不同：参数 schema 完全来自 sys_agent_tools 的配置，
/// 客户加一个工具不需要改代码、不需要重新发版。
/// RequiresApproval 为真时，真正发请求之前先过审批门；没批就不执行。
/// 没有审批门的链路（如 OpenAI 兼容网关）一律不执行——审批门不是可选增强，是写操作的必要条件。
/// </summary>
public sealed class ConfiguredHttpToolFunction(
    AgentToolDefinition definition,
    IHttpToolExecutor executor,
    Action? onInvoked = null,
    IToolApprovalGate? approvalGate = null) : AIFunction
{
    private readonly JsonElement _schema = AgentToolValidator.BuildJsonSchema(definition);

    public override string Name => definition.Name;

    public override string Description => definition.Description;

    public override JsonElement JsonSchema => _schema;

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var args = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in arguments)
            args[pair.Key] = pair.Value;

        if (definition.RequiresApproval)
        {
            if (approvalGate is null)
            {
                // 标了"需要确认"却跑在没有审批门的链路（如网关：没有前端可弹窗）——
                // 宁可让这次调用失败，也不能静默放行一个写操作。
                return "该工具需要人工确认，当前调用链路没有审批门，操作未执行。";
            }
            try
            {
                var approved = await approvalGate.RequestAsync(
                    definition.DisplayName, Summarize(args), cancellationToken);
                if (!approved) return "用户未批准本次调用，操作未执行。";
            }
            catch (OperationCanceledException)
            {
                return "用户未批准本次调用，操作未执行。";
            }
            catch (Exception ex)
            {
                // 审批环节出错也不能执行工具，更不能中断整轮问答
                return $"审批未完成，操作未执行：{ex.Message}";
            }
        }

        onInvoked?.Invoke();
        return await executor.InvokeAsync(definition, args, cancellationToken);
    }

    /// <summary>
    /// 摘要上限。审计表列是 varchar(500)，多一个字落库就会失败——
    /// 所以这里硬截断，宁可少一个参数也不让审计悄悄丢掉。
    /// </summary>
    internal const int MaxSummaryChars = 500;

    /// <summary>给用户看的调用摘要：工具名和参数，硬截断到 500 字符以内</summary>
    private static string Summarize(IReadOnlyDictionary<string, object?> args)
    {
        var sb = new StringBuilder();
        foreach (var (name, value) in args)
        {
            if (sb.Length > 0) sb.Append("，");
            sb.Append(name).Append('=').Append(Format(value));
            if (sb.Length >= MaxSummaryChars) break;
        }
        if (sb.Length == 0) return "（无参数）";
        return sb.Length > MaxSummaryChars
            ? sb.ToString(0, MaxSummaryChars - 1) + "…"
            : sb.ToString();
    }

    private static string Format(object? value) => value switch
    {
        null => "空",
        JsonElement e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.GetRawText(),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""
    };
}
