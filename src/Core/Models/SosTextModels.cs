namespace Core.Models;

/// <summary>正文索引的候选文件（来自元数据索引的 Files 表）</summary>
public sealed class SosTextCandidate
{
    public string ParentPath { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Version { get; init; } = "";
    public string CheckInDate { get; init; } = "";
}

/// <summary>已索引正文的版本戳，用来判断「这个文件要不要重抽」</summary>
public sealed class SosTextStamp
{
    public string Version { get; init; } = "";
    public string CheckInDate { get; init; } = "";
    /// <summary>抽取算法版本：算法升级后旧行会被判定过期并自动重抽</summary>
    public int ExtVer { get; init; }
}

/// <summary>要写进正文索引的一行</summary>
public sealed class SosTextRow
{
    public string ParentPath { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Version { get; init; } = "";
    public string CheckInDate { get; init; } = "";
    /// <summary>正文类型：word / excel / ppt / pdf / text</summary>
    public string Kind { get; init; } = "";
    public long Size { get; init; }
    public int Chars { get; init; }
    /// <summary>正文原文（检索结果里的片段从这里截，不用 FTS 的分词结果）</summary>
    public string Body { get; init; } = "";
    /// <summary>抽取过程中的说明（如「超过 40 万字，只取前面这些」）</summary>
    public string Note { get; init; } = "";
    /// <summary>抽不出正文的原因（空表示正常）</summary>
    public string Error { get; init; } = "";
    public int ExtVer { get; init; }
}

public sealed class SosTextPutResult
{
    public int Put { get; init; }
    public long Chars { get; init; }
}

/// <summary>正文搜索的一条命中</summary>
public sealed class SosTextHit
{
    public string ParentPath { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Path { get; init; } = "";
    public string Version { get; init; } = "";
    public string CheckInDate { get; init; } = "";
    public string Kind { get; init; } = "";
    public int Chars { get; init; }
    /// <summary>命中词前后的一段原文</summary>
    public string Snippet { get; init; } = "";
    /// <summary>bm25 分值（越小越相关，FTS5 的约定）</summary>
    public double Score { get; init; }
}

public sealed class SosTextSearchResult
{
    public List<SosTextHit> Hits { get; init; } = new();

    /// <summary>
    /// 本次查询识别出的时间过滤（人话，如「2026-11-30 ~ 2026-12-06」）。空表示没识别到时间词。
    /// <para>要回给模型看：它才知道"搜不到"是因为时间窗太窄，而不是库里没有。</para>
    /// </summary>
    public string TimeFilter { get; init; } = "";
    public bool FtsReady { get; init; }
    /// <summary>索引里一共有多少个文件抽过正文（0 说明还没建过索引）</summary>
    public int IndexedFiles { get; init; }
}

public sealed class SosTextStats
{
    public int Files { get; init; }
    public long Chars { get; init; }
    public int Failed { get; init; }
    public string LastIndexed { get; init; } = "";
    public Dictionary<string, int> Kinds { get; init; } = new();
    public bool FtsReady { get; init; }
}
