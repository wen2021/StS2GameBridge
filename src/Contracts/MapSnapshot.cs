namespace GameBridge;

/// <summary>地图读取接口（ClrmdStateReader 实现；测试用 fake）。</summary>
public interface IMapReader
{
    MapSnapshot ReadMap();
}

/// <summary>
/// 地图（GET /api/map / run.map）：一次读取返回整张有向图。
/// 节点来自 NMapScreen._mapPointDictionary（MapCoord→NMapPoint），边来自 MapPoint.Children/parents。
/// 坐标与可点状态分别来自原生矩形与 NMapPoint._state（UI 权威）。
/// </summary>
public sealed record MapSnapshot
{
    public bool Ok { get; init; } = true;
    public string? Error { get; init; }

    public bool IsOpen { get; init; }
    public bool IsTraveling { get; init; }
    public int? ActIndex { get; init; }
    public int? ActFloor { get; init; }

    /// <summary>当前坐标 "col,row"；幕首未选点时可能为 null（此时可走 = 起始行节点）。</summary>
    public string? Current { get; init; }
    public List<string> Visited { get; init; } = new();
    public string? Start { get; init; }
    public string? Boss { get; init; }

    public List<MapNode> Nodes { get; init; } = new();
    public List<MapEdge> Edges { get; init; } = new();
    /// <summary>当前可走节点 id（= state==Travelable）。</summary>
    public List<string> Reachable { get; init; } = new();

    public MapFlags Flags { get; init; } = new();

    /// <summary>多人投票汇总（地图打开时给；单人局 VotedCount=PlayerCount，Pending=false）。</summary>
    public MapVoteSummary? Votes { get; init; }

    public static MapSnapshot Failure(string error) => new() { Ok = false, Error = error };

    public MapNode? Find(int col, int row) => Nodes.FirstOrDefault(n => n.Col == col && n.Row == row);
}

public sealed record MapNode
{
    public string Id { get; init; } = "";
    public int Col { get; init; }
    public int Row { get; init; }
    /// <summary>Monster|Elite|Boss|Shop|Treasure|RestSite|Unknown|Ancient|Unassigned。</summary>
    public string Type { get; init; } = "";
    /// <summary>None|Travelable|Traveled|Untravelable（NMapPoint._state）。</summary>
    public string State { get; init; } = "";
    public bool Visited { get; init; }
    public bool Reachable { get; init; }
    /// <summary>客户区可点中心；不在可视区/读不到原生矩形时为 null。</summary>
    public ScreenPoint? Screen { get; init; }
    public List<string> Children { get; init; } = new();
    public List<string> Parents { get; init; } = new();
}

public sealed record MapEdge
{
    public string From { get; init; } = "";
    public string To { get; init; } = "";
}

/// <summary>多人地图投票汇总（来源：各 NMapPoint.VoteContainer._votes 的已投图标）。</summary>
public sealed record MapVoteSummary
{
    public int PlayerCount { get; init; }
    public int VotedCount { get; init; }
    /// <summary>本地玩家已投票（图标出现在某个非当前节点上）。</summary>
    public bool LocalVoted { get; init; }
    /// <summary>本地已投、但还有队友没投 → 此刻任何点选都不会推进，应等待。</summary>
    public bool Pending { get; init; }
    public List<MapVoteInfo> Votes { get; init; } = new();
}

public sealed record MapVoteInfo
{
    /// <summary>投票玩家的 NetId（十进制字符串，避免 JSON 大整数问题）。</summary>
    public string Player { get; init; } = "";
    /// <summary>投给哪个节点（"col,row"）。</summary>
    public string Id { get; init; } = "";
}

public sealed record MapFlags
{
    /// <summary>a.children 含 b 但 b.parents 不含 a（读错布局或地图拓扑异常）。</summary>
    public bool GraphMismatch { get; init; }
    /// <summary>UI 的 Travelable 集合与 current.children 不一致。</summary>
    public bool ReachMismatch { get; init; }
    /// <summary>字典有效 entry 数与 _count-_freeCount 不一致。</summary>
    public bool DictCountMismatch { get; init; }
}
