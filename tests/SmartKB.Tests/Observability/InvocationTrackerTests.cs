using SmartKB.AI.Agent;

namespace SmartKB.Tests.Observability;

/// <summary>
/// 观测落库前的截断规则：超宽文本会让整条观测记录落库失败（被 catch 吞掉后，
/// 观测恰好在你最需要它的那轮问答消失）。截断必须按完整码点，不切在代理对中间。
/// </summary>
public class InvocationTrackerTests
{
    // 短文本原样返回。
    [Fact]
    public void Truncate_PreservesShortText()
    {
        Assert.Equal("设备保养周期", InvocationTracker.Truncate("设备保养周期", 200));
        Assert.Equal(string.Empty, InvocationTracker.Truncate(null, 200));
        Assert.Equal(string.Empty, InvocationTracker.Truncate("", 200));
    }

    // 超长文本截断到上限。
    [Fact]
    public void Truncate_LimitsLongText()
    {
        var text = new string('a', 800);
        Assert.Equal(500, InvocationTracker.Truncate(text, 500).Length);
    }

    // 截断不切在 emoji 代理对中间。
    [Fact]
    public void Truncate_PreservesEmojiSurrogatePairs()
    {
        // emoji 占 2 个 UTF-16 字符但只算 1 个码点；混排汉字让"按字符切"和"按码点切"必然不同
        var text = "\U0001F9CA" + new string('保', 300); // 🧊 + 300 汉字 = 301 码点 / 302 字符
        var cut = InvocationTracker.Truncate(text, 100);

        Assert.Equal(100, new System.Globalization.StringInfo(cut).LengthInTextElements);
        Assert.Equal("\U0001F9CA" + new string('保', 99), cut); // emoji 完整 + 99 个汉字
        // 按 UTF-16 字符切 100 个只会得到 emoji + 98 个汉字（99 码点），且若上限落在
        // emoji 中间还会切出孤立的半个代理项——码点截断不会
        Assert.NotEqual(text[..100], cut);
    }

    // 码点数与列宽口径一致。
    [Fact]
    public void CodePointCount_MatchesDatabaseColumnWidth()
    {
        // 3 个 emoji(3 码点) + 5 个汉字(5 码点) = 8 码点
        var text = "\U0001F9CA\U0001F9CA\U0001F9CA保养周期表";
        Assert.Equal(8, new System.Globalization.StringInfo(text).LengthInTextElements);
        Assert.Equal(text, InvocationTracker.Truncate(text, 8));   // 恰好等于上限：原样返回
        Assert.Equal("\U0001F9CA\U0001F9CA\U0001F9CA保养周", InvocationTracker.Truncate(text, 6));
        Assert.Equal("\U0001F9CA\U0001F9CA\U0001F9CA保养周期", InvocationTracker.Truncate(text, 7));
    }
}
