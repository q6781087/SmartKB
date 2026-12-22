using SmartKB.AI.Agent;
using SmartKB.AI.Retrieval;

namespace SmartKB.Tests.Retrieval;

/// <summary>
/// 引用序号：答案里的 [n] 与前端引用卡片序号必须始终一致。
/// 重点覆盖「重复命中」——同一片段被两次检索命中时，编号要回填而不是重新分配，
/// 且返回值必须与入参等长（调用方按下标取号，缺号会错位、越界会抛异常）。
/// </summary>
public class CitationNumberingTests
{
    private static RetrievedChunk Chunk(long id, string? content = null, int seq = 0) =>
        new(id, DocumentId: id * 10, FileName: $"doc{id}.md", Seq: seq,
            Content: content ?? $"片段{id}的正文", Title: null, Score: 0.9f);

    // 首次命中，按顺序编全局序号且全部累积。
    [Fact]
    public void FirstHits_AssignGlobalNumbersInOrderAndAccumulateAll()
    {
        var acc = new CitationAccumulator();

        var indexes = acc.Add([Chunk(1), Chunk(2), Chunk(3)]);

        Assert.Equal([1, 2, 3], indexes);
        Assert.Equal([1L, 2L, 3L], acc.Citations.Select(c => c.ChunkId));
    }

    // 跨调用重复命中，回填既有序号且不重复累积。
    [Fact]
    public void RepeatedHits_ReuseNumbersAcrossCallsWithoutDuplicates()
    {
        var acc = new CitationAccumulator();
        acc.Add([Chunk(1), Chunk(2)]);

        // 第二次检索命中 2（重复）与 3（新增）
        var indexes = acc.Add([Chunk(2), Chunk(3)]);

        Assert.Equal([2, 3], indexes);                        // 2 回填原号，3 继续递增
        Assert.Equal([1L, 2L, 3L], acc.Citations.Select(c => c.ChunkId)); // 不重复累积
    }

    // 整批重复命中，返回值仍与入参等长。
    [Fact]
    public void DuplicateBatch_ReturnsOneNumberPerInput()
    {
        var acc = new CitationAccumulator();
        acc.Add([Chunk(1)]);

        // 整批都是已引用片段：这是修复前 indexes[i] 越界抛异常的路径
        var indexes = acc.Add([Chunk(1), Chunk(1)]);

        Assert.Equal([1, 1], indexes);
        Assert.Single(acc.Citations);
    }

    // 重复与新片段混合，序号不错位。
    [Fact]
    public void MixedHits_PreserveNumberAlignment()
    {
        var acc = new CitationAccumulator();
        acc.Add([Chunk(1), Chunk(2)]);

        var chunks = new List<RetrievedChunk> { Chunk(3), Chunk(1), Chunk(4) };
        var indexes = acc.Add(chunks);

        // 逐位核对：编号必须与入参位置一一对应，不能因为中间的重复项整体前移
        Assert.Equal(chunks.Count, indexes.Count);
        Assert.Equal(3, indexes[0]);   // 新片段 3
        Assert.Equal(1, indexes[1]);   // 重复片段 1 回填
        Assert.Equal(4, indexes[2]);   // 新片段 4
    }

    // 同一片段重复命中，保留首次摘要不被覆盖。
    [Fact]
    public void RepeatedChunk_PreservesFirstSummary()
    {
        var acc = new CitationAccumulator();
        acc.Add([Chunk(1, content: "首次命中的正文")]);

        acc.Add([Chunk(1, content: "第二次命中的另一段正文")]);

        Assert.Equal("首次命中的正文", Assert.Single(acc.Citations).Excerpt);
    }

    // 摘要按码点截断，不切坏 emoji。
    [Fact]
    public void Summary_TruncatesByCodePointWithoutSplittingEmoji()
    {
        var acc = new CitationAccumulator();
        var content = string.Concat(Enumerable.Repeat("🧩", 250)); // 250 个码点，500 个 char

        acc.Add([Chunk(1, content: content)]);

        var excerpt = Assert.Single(acc.Citations).Excerpt;
        Assert.Equal(200, new System.Globalization.StringInfo(excerpt).LengthInTextElements);
        Assert.Equal(400, excerpt.Length);   // 200 个代理对 = 400 个 char，未切半
    }

    // 并发命中同一片段，只编一个号且各线程拿到的号一致。
    [Fact]
    public async Task ConcurrentHits_AssignOneConsistentNumberPerChunk()
    {
        var acc = new CitationAccumulator();
        const int threads = 8;
        const int rounds = 25;
        var observed = new System.Collections.Concurrent.ConcurrentBag<(long ChunkId, int Index)>();

        // 每个线程每一轮都命中完全重叠的 1..40 号片段：编号必须稳定，不能出现两个号
        await Task.WhenAll(Enumerable.Range(0, threads).Select(_ => Task.Run(() =>
        {
            for (var r = 0; r < rounds; r++)
            {
                var chunks = Enumerable.Range(1, 40).Select(i => Chunk(i)).ToList();
                var indexes = acc.Add(chunks);
                for (var i = 0; i < chunks.Count; i++)
                    observed.Add((chunks[i].ChunkId, indexes[i]));
            }
        })));

        var snapshot = acc.Citations;

        Assert.Equal(40, snapshot.Count);                                            // 无重复累积
        Assert.Equal(40, snapshot.Select(c => c.ChunkId).Distinct().Count());         // 无重复片段

        var expected = snapshot
            .Select((c, i) => (c.ChunkId, Index: i + 1))
            .ToDictionary(x => x.ChunkId, x => x.Index);

        foreach (var group in observed.GroupBy(o => o.ChunkId))
        {
            var distinct = group.Select(o => o.Index).Distinct().ToList();
            Assert.Single(distinct);                          // 同一片段并发拿到的号完全一致
            Assert.Equal(expected[group.Key], distinct[0]);    // 且等于它在最终列表里的位置
        }
    }
}
