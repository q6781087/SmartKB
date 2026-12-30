using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartKB.AI.Parsing;

namespace SmartKB.Tests.Documents;

/// <summary>
/// OCR 熔断器（v1.7 第22篇）：服务层连续故障进入冷却窗口快速失败，
/// 窗口结束放行一次探测；识别不出内容不算故障，外部取消不属于故障。
/// </summary>
public class OcrBreakerTests
{
    private static OcrBreakerOptions Opts(int threshold = 3, int cooldown = 60) => new()
    {
        FailureThreshold = threshold, CooldownSeconds = cooldown
    };

    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    // 状态机：连续故障未达阈值时正常放行，达到阈值后冷却窗口内拒绝。
    [Fact]
    public void Breaker_OpensAfterConsecutiveFailures()
    {
        var breaker = new OcrBreaker(Opts(threshold: 3, cooldown: 60));

        Assert.True(breaker.TryAcquire(T0));
        breaker.OnFailure(T0);
        breaker.OnFailure(T0.AddSeconds(1));
        Assert.True(breaker.TryAcquire(T0.AddSeconds(2))); // 2 次 < 阈值 3，仍放行

        breaker.OnFailure(T0.AddSeconds(3));
        Assert.False(breaker.TryAcquire(T0.AddSeconds(4)));   // 第 3 次故障 → 冷却内拒绝
        Assert.False(breaker.TryAcquire(T0.AddSeconds(59)));  // 窗口内一直拒绝
    }

    // 状态机：冷却窗口结束放行且只放行一次探测；探测成功恢复正常。
    [Fact]
    public void Breaker_AllowsSingleProbeAfterCooldown_AndRecoversOnSuccess()
    {
        var breaker = new OcrBreaker(Opts(threshold: 2, cooldown: 60));
        breaker.OnFailure(T0);
        breaker.OnFailure(T0);

        Assert.True(breaker.TryAcquire(T0.AddSeconds(60)));  // 窗口结束：放行探测
        Assert.False(breaker.TryAcquire(T0.AddSeconds(61))); // 探测期间其余调用继续跳过

        breaker.OnSuccess();
        Assert.True(breaker.TryAcquire(T0.AddSeconds(62)));  // 探测成功 → 恢复正常放行
        Assert.True(breaker.TryAcquire(T0.AddSeconds(63)));
    }

    // 状态机：探测失败重新计时，不是立刻恢复放行。
    [Fact]
    public void Breaker_ReopensCooldownWhenProbeFails()
    {
        var breaker = new OcrBreaker(Opts(threshold: 2, cooldown: 60));
        breaker.OnFailure(T0);
        breaker.OnFailure(T0);

        var probeAt = T0.AddSeconds(60);
        Assert.True(breaker.TryAcquire(probeAt));       // 放行探测
        breaker.OnFailure(probeAt.AddSeconds(5));       // 探测也失败

        Assert.False(breaker.TryAcquire(probeAt.AddSeconds(30))); // 从探测失败时刻重新计时
        Assert.True(breaker.TryAcquire(probeAt.AddSeconds(65)));  // 新窗口结束 → 再次放行探测
    }

    // 状态机：中途成功重置计数，不累计"历史失败"。
    [Fact]
    public void Breaker_SuccessResetsFailureCounter()
    {
        var breaker = new OcrBreaker(Opts(threshold: 3));

        breaker.OnFailure(T0);
        breaker.OnFailure(T0);
        breaker.OnSuccess();
        breaker.OnFailure(T0);
        breaker.OnFailure(T0);

        Assert.True(breaker.TryAcquire(T0)); // 2 次 < 3：成功清零后再失败 2 次，不熔断
    }

    // 状态机：FailureThreshold = 0 禁用熔断，行为与旧版一致。
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Breaker_DisabledWhenThresholdNotPositive(int threshold)
    {
        var breaker = new OcrBreaker(Opts(threshold: threshold));
        for (var i = 0; i < 10; i++) breaker.OnFailure(T0.AddSeconds(i));
        Assert.True(breaker.TryAcquire(T0));
    }

    // ---------- HttpOcrClient 集成：假 handler 模拟故障 / 超时 / 取消 ----------

    private static HttpOcrClient CreateClient(StubHandler handler, OcrBreaker breaker)
    {
        var factory = new StubHttpClientFactory(handler);
        return new HttpOcrClient(
            factory,
            Microsoft.Extensions.Options.Options.Create(new OcrOptions
            {
                Enabled = true, Endpoint = "http://ocr.local/api"
            }),
            breaker,
            NullLogger<HttpOcrClient>.Instance);
    }

    /// <summary>OCR sidecar 连续 503：达到阈值后不再发 HTTP 请求（快速失败）</summary>
    [Fact]
    public async Task HttpOcrClient_StopsCallingSidecarAfterThreshold()
    {
        var handler = new StubHandler(_ => Task.FromResult(StubResponse(503)));
        var breaker = new OcrBreaker(Opts(threshold: 3, cooldown: 60));
        var client = CreateClient(handler, breaker);
        var file = CreateTempFile();

        try
        {
            for (var i = 0; i < 3; i++)
                Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Equal(3, handler.Calls); // 前三次真实发出请求

            Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Equal(3, handler.Calls); // 熔断开启：第 4 次不再发请求
        }
        finally { File.Delete(file); }
    }

    /// <summary>
    /// HttpClient 超时（TaskCanceledException，ct 未取消）计入熔断：旧写法
    /// when (ex is not OperationCanceledException) 漏判它，超时既不进失败计数也无口径一致的日志。
    /// </summary>
    [Fact]
    public async Task HttpOcrClient_TimeoutCountsTowardBreaker()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException("HttpClient timeout"));
        var breaker = new OcrBreaker(Opts(threshold: 2, cooldown: 60));
        var client = CreateClient(handler, breaker);
        var file = CreateTempFile();

        try
        {
            for (var i = 0; i < 2; i++)
                Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Equal(2, handler.Calls);

            Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Equal(2, handler.Calls); // 两次超时后熔断：不再发请求，且不抛异常
        }
        finally { File.Delete(file); }
    }

    /// <summary>外部取消（停机 / 租约丢失）原样传播，不吞掉、不计入熔断。</summary>
    [Fact]
    public async Task HttpOcrClient_PropagatesExternalCancellation()
    {
        var handler = new StubHandler(ct => Task.FromCanceled<HttpResponseMessage>(ct));
        var breaker = new OcrBreaker(Opts());
        var client = CreateClient(handler, breaker);
        var file = CreateTempFile();

        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => client.ExtractTextAsync(file, cts.Token));
        }
        finally { File.Delete(file); }
    }

    /// <summary>故障→成功交替：成功重置计数，不因历史故障熔断。</summary>
    [Fact]
    public async Task HttpOcrClient_SuccessBetweenFailuresResetsBreaker()
    {
        var statusCode = 503;
        var handler = new StubHandler(_ => Task.FromResult(StubResponse(statusCode)));
        var breaker = new OcrBreaker(Opts(threshold: 3, cooldown: 60));
        var client = CreateClient(handler, breaker);
        var file = CreateTempFile();

        try
        {
            Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));

            statusCode = 200; // 服务恢复一次：计数清零
            var text = await client.ExtractTextAsync(file, TestContext.Current.CancellationToken);
            Assert.Equal("识别文本", text);

            statusCode = 503;
            Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Equal(5, handler.Calls); // 清零后再失败 2 次 < 3，仍未熔断
        }
        finally { File.Delete(file); }
    }

    /// <summary>端到端口径：冷却窗口结束后放行探测，服务未恢复则探测失败重新计时。</summary>
    [Fact]
    public async Task HttpOcrClient_ProbeAfterCooldown_GoesThroughAndRearms()
    {
        var handler = new StubHandler(_ => Task.FromResult(StubResponse(503)));
        var breaker = new OcrBreaker(Opts(threshold: 2, cooldown: 1)); // 窗口 1 秒，真实时钟可等
        var client = CreateClient(handler, breaker);
        var file = CreateTempFile();

        try
        {
            await client.ExtractTextAsync(file, TestContext.Current.CancellationToken);
            await client.ExtractTextAsync(file, TestContext.Current.CancellationToken);
            Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Equal(2, handler.Calls); // 熔断开启：窗口内不发请求

            await Task.Delay(1100, TestContext.Current.CancellationToken); // 窗口结束 → 探测放行；探测仍 503 → 失败重新计时
            Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Equal(3, handler.Calls);

            Assert.Null(await client.ExtractTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Equal(3, handler.Calls); // 新窗口内继续跳过
        }
        finally { File.Delete(file); }
    }

    private static HttpResponseMessage StubResponse(int status) => new((HttpStatusCode)status)
    {
        Content = new StringContent(status == 200 ? "识别文本" : "boom")
    };

    /// <summary>真实存在的临时文件：ExtractTextAsync 先打开文件流再发请求</summary>
    private static string CreateTempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ocr-breaker-{Guid.NewGuid():N}.pdf");
        File.WriteAllText(path, "fake pdf bytes");
        return path;
    }

    private sealed class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return respond(cancellationToken);
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
