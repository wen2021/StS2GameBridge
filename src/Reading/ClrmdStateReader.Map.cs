using System.Globalization;
using GameBridge.StateReading;

namespace GameBridge;

/// <summary>
/// 地图读取（GET /api/map）：一份快照出整张有向图，节点内部自洽（不存在跨调用漂移）。
/// 数据来源：NMapScreen._mapPointDictionary（MapCoord→NMapPoint）+ NMapPoint.&lt;Point&gt; 模型
/// + MapPoint.&lt;Children&gt;/parents + NMapPoint._state + 原生矩形；当前点取 RunState._visitedMapCoords 末元素。
/// </summary>
public sealed partial class ClrmdStateReader
{
    public MapSnapshot ReadMap() => ReadWithRetry(ReadMapCore, (error, _) => MapSnapshot.Failure(error));

    /// <summary>诊断用：按类型名枚举堆实例（走 ReadWithRetry 保证已附加）。</summary>
    internal List<ulong> FindInstancesForProbe(string typeName, int max) =>
        ReadWithRetry(() => _helper!.FindInstances(typeName, max: max), (error, _) => new List<ulong>());

    private MapSnapshot ReadMapCore()
    {
        ClrReadHelper h = _helper!;

        ulong rm = h.ReadStaticObj(RunManagerType, "<Instance>k__BackingField").Address;
        ulong state = rm != 0 ? h.ReadAddr(rm, "<State>k__BackingField") : 0;
        if (state == 0)
            return MapSnapshot.Failure("no run in progress");

        ulong ngame = h.ReadStaticObj(NGameType, "<Instance>k__BackingField").Address;
        ulong sceneContainer = ngame != 0 ? h.ReadAddr(ngame, "<RootSceneContainer>k__BackingField") : 0;
        ulong run = sceneContainer != 0 ? h.ReadAddr(sceneContainer, "_currentScene") : 0;
        ulong gui = run != 0 ? h.ReadAddr(run, "<GlobalUi>k__BackingField") : 0;
        ulong mapScreen = gui != 0 ? h.ReadAddr(gui, "<MapScreen>k__BackingField") : 0;
        if (mapScreen == 0)
            return MapSnapshot.Failure("map screen not found");

        return ReadMapPayload(mapScreen, state);
    }

    /// <summary>读整张地图（供 /api/map 与 /api/run 的 map 负载共用）。</summary>
    private MapSnapshot ReadMapPayload(ulong mapScreen, ulong state)
    {
        ClrReadHelper h = _helper!;

        bool isOpen = h.ReadBool(mapScreen, "<IsOpen>k__BackingField");
        bool isTraveling = h.ReadBool(mapScreen, "<IsTraveling>k__BackingField");

        ulong dict = h.ReadAddr(mapScreen, "_mapPointDictionary");
        List<(int A, int B, ulong Value)> entries =
            h.ReadDictStruct2IntRefValue(dict, "col", "row", out bool countMismatch);

        // 已访问坐标（List<MapCoord>，值类型元素）
        ulong visitedAddr = h.ReadAddr(state, "_visitedMapCoords");
        List<(int A, int B)> visited = h.ReadStructList2Int(visitedAddr, "col", "row");
        var visitedIds = new HashSet<string>();
        foreach ((int a, int b) in visited)
            visitedIds.Add(CoordId(a, b));

        // 第一遍：node 地址 → 坐标
        var addrToId = new Dictionary<ulong, string>();
        var raw = new List<(int Col, int Row, ulong Nmap, ulong Point, int Type, int State, ScreenPoint? Screen)>();
        foreach ((int col, int row, ulong nmap) in entries)
        {
            ulong point = h.ReadAddr(nmap, "<Point>k__BackingField");
            int pointType = point != 0 ? h.ReadInt(point, "<PointType>k__BackingField") : -1;
            int pointState = h.ReadInt(nmap, "_state");
            ScreenPoint? screen = isOpen ? TryMapPointCenter(nmap) : null;
            raw.Add((col, row, nmap, point, pointType, pointState, screen));
            if (point != 0)
                addrToId[point] = CoordId(col, row);
        }

        // 第二遍：边（Children/parents 都是 HashSet<MapPoint>）
        var nodes = new List<MapNode>();
        var edges = new List<MapEdge>();
        var childrenById = new Dictionary<string, HashSet<ulong>>(); // id → 子节点模型地址
        var graphMismatch = false;

        foreach ((int col, int row, ulong nmap, ulong point, int pointType, int pointState, ScreenPoint? screen) in raw)
        {
            string id = CoordId(col, row);
            var childIds = new List<string>();
            var parentIds = new List<string>();
            var childAddrs = new HashSet<ulong>();

            if (point != 0)
            {
                foreach (ulong c in h.ReadHashSetRefValues(h.ReadAddr(point, "<Children>k__BackingField")))
                {
                    childAddrs.Add(c);
                    if (addrToId.TryGetValue(c, out string? cid))
                    {
                        childIds.Add(cid);
                        edges.Add(new MapEdge { From = id, To = cid });
                    }
                }
                foreach (ulong p in h.ReadHashSetRefValues(h.ReadAddr(point, "parents")))
                {
                    if (addrToId.TryGetValue(p, out string? pid))
                        parentIds.Add(pid);
                }
            }

            childrenById[id] = childAddrs;
            bool reachable = pointState == (int)MapPointStateTravelable;
            nodes.Add(new MapNode
            {
                Id = id,
                Col = col,
                Row = row,
                Type = MapPointTypeName(pointType),
                State = MapPointStateName(pointState),
                Visited = visitedIds.Contains(id),
                Reachable = reachable,
                Screen = screen,
                Children = childIds,
                Parents = parentIds,
            });
        }

        // 子→父 互证（读错布局会立刻暴露）
        var parentSets = nodes.ToDictionary(n => n.Id, n => new HashSet<string>(n.Parents));
        foreach (MapNode n in nodes)
        {
            foreach (string cid in n.Children)
            {
                if (!parentSets.TryGetValue(cid, out HashSet<string>? ps) || !ps.Contains(n.Id))
                    graphMismatch = true;
            }
        }

        nodes.Sort((x, y) => x.Row != y.Row ? x.Row.CompareTo(y.Row) : x.Col.CompareTo(y.Col));

        string? current = visited.Count > 0 ? CoordId(visited[^1].A, visited[^1].B) : null;
        List<string> reachableIds = nodes.Where(n => n.Reachable).Select(n => n.Id).ToList();

        // UI 可达集合 vs 模型 current.children 交叉校验（幕首无 current 时跳过）
        bool reachMismatch = false;
        if (current is not null && childrenById.TryGetValue(current, out HashSet<ulong>? curChildren) && curChildren.Count > 0)
        {
            var modelReach = curChildren
                .Select(a => addrToId.TryGetValue(a, out string? cid) ? cid : null)
                .Where(cid => cid is not null)
                .ToHashSet();
            if (modelReach.Count > 0 && !modelReach.SetEquals(reachableIds))
                reachMismatch = true;
        }

        int actIndex = h.ReadInt(state, "_currentActIndex");
        int actFloor = h.ReadInt(state, "<ActFloor>k__BackingField");

        // 多人投票：票源取各节点 VoteContainer 的已投图标（NMapPoint.ShouldDisplayPlayerVote：
        // 投了票的玩家显示在目标点；"没投票"的玩家图标会落在当前点，所以排除当前点）。
        MapVoteSummary? votes = null;
        if (isOpen)
        {
            var voted = new Dictionary<ulong, string>(); // netId → 目标节点 id
            foreach ((int col, int row, ulong nmap, ulong _, int _, int _, ScreenPoint? _) in raw)
            {
                string id = CoordId(col, row);
                if (current is not null && id == current)
                    continue;
                ulong vc = h.ReadAddr(nmap, "<VoteContainer>k__BackingField");
                if (vc == 0)
                    continue;
                foreach (ulong icon in h.ReadListAddrs(h.ReadAddr(vc, "_votes")))
                {
                    ulong player = h.ReadAddr(icon, "player");
                    if (player == 0)
                        continue;
                    ulong netId = h.ReadULong(player, "<NetId>k__BackingField");
                    if (netId != 0 && !voted.ContainsKey(netId))
                        voted[netId] = id;
                }
            }

            ulong localNetId = h.ReadStaticNullableULong(LocalContextType, "<NetId>k__BackingField") ?? 0;
            int playerCount = h.ReadListAddrs(h.ReadAddr(state, "_players")).Count;
            bool localVoted = localNetId != 0 && voted.ContainsKey(localNetId);
            votes = new MapVoteSummary
            {
                PlayerCount = playerCount,
                VotedCount = voted.Count,
                LocalVoted = localVoted,
                Pending = playerCount > 1 && localVoted && voted.Count < playerCount,
                Votes = voted
                    .Select(kv => new MapVoteInfo
                    {
                        Player = kv.Key.ToString(CultureInfo.InvariantCulture),
                        Id = kv.Value,
                    })
                    .ToList(),
            };
        }

        string? start = nodes.FirstOrDefault(n => n.Row == nodes.Min(x => x.Row))?.Id;
        string? boss = nodes.FirstOrDefault(n => n.Type == "Boss")?.Id;

        return new MapSnapshot
        {
            Ok = true,
            IsOpen = isOpen,
            IsTraveling = isTraveling,
            ActIndex = actIndex,
            ActFloor = actFloor,
            Current = current,
            Visited = visitedIds.ToList(),
            Start = start,
            Boss = boss,
            Nodes = nodes,
            Edges = edges,
            Reachable = reachableIds,
            Votes = votes,
            Flags = new MapFlags
            {
                GraphMismatch = graphMismatch,
                ReachMismatch = reachMismatch,
                DictCountMismatch = countMismatch,
            },
        };
    }

    /// <summary>
    /// 地图节点的点击点：优先"矩形 ∩ 虚拟屏"的可见中心（手牌 holder 同理），
    /// 0×0 的特殊节点（如 <c>NBossMapPoint</c>）退化到节点自身全局原点。
    /// 两者都越界/读不到时返回 null——绝不返回 (0,0) 或容器原点（那会点到窗口左上角）。
    /// </summary>
    private ScreenPoint? TryMapPointCenter(ulong managedNode)
    {
        if (managedNode == 0 || _helper is null || _readNative is null)
            return null;
        ulong native = NativeUi.NativePtr(_helper, managedNode);
        if (native == 0)
            return null;
        (float X, float Y)? point = NativeUi.TryVisibleClickPoint(native, _readNative)
                                   ?? NativeUi.TryVisibleOrigin(native, _readNative);
        return NativeUi.ToClient(point, _window.ClientRect);
    }

    private const int MapPointStateTravelable = 1;

    internal static string CoordId(int col, int row) =>
        string.Create(CultureInfo.InvariantCulture, $"{col},{row}");

    private static string MapPointTypeName(int type) => type switch
    {
        0 => "Unassigned",
        1 => "Unknown",
        2 => "Shop",
        3 => "Treasure",
        4 => "RestSite",
        5 => "Monster",
        6 => "Elite",
        7 => "Boss",
        8 => "Ancient",
        _ => $"type{type}",
    };

    private static string MapPointStateName(int state) => state switch
    {
        0 => "None",
        1 => "Travelable",
        2 => "Traveled",
        3 => "Untravelable",
        _ => $"state{state}",
    };
}
