namespace GameBridge;

/// <summary>
/// 地图动作（/api/act 的 map:&lt;col&gt;,&lt;row&gt;）：只在节点可走时点击，点后轮询地图校验。
/// 不做盲点：不可走/不在可视区一律拒绝。
/// </summary>
public sealed class MapActions
{
    private const int PollIntervalMs = 150;
    private const int TravelTimeoutMs = 3000;

    private readonly IMapReader _map;
    private readonly InputSender _input;

    public MapActions(IMapReader map, InputSender input)
    {
        _map = map;
        _input = input;
    }

    public ActionOutcome ChooseNode(int col, int row)
    {
        MapSnapshot before = _map.ReadMap();
        if (!before.Ok)
            return ActionOutcome.Fail($"map read failed: {before.Error}");
        if (!before.IsOpen)
            return ActionOutcome.Fail("map screen is not open");
        if (before.IsTraveling)
            return ActionOutcome.Fail("map is already traveling");

        MapNode? node = before.Find(col, row);
        if (node is null)
            return ActionOutcome.Fail($"no map node at {col},{row}");
        if (!node.Reachable)
            return ActionOutcome.Fail($"map node {node.Id} is not travelable (state={node.State})");
        if (node.Screen is null)
            return ActionOutcome.Fail($"map node {node.Id} has no screen position (offscreen or native rect unavailable)");

        string id = node.Id;
        ScreenPoint at = node.Screen with { };
        _input.Click(at.X, at.Y);

        return WaitForTravel(id, at);
    }

    /// <summary>点后轮询地图：traveling / 地图关闭 / visited 命中 都算触发成功。</summary>
    private ActionOutcome WaitForTravel(string id, ScreenPoint at)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(TravelTimeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(PollIntervalMs);
            MapSnapshot s = _map.ReadMap();
            if (!s.Ok)
                continue;
            if (s.IsTraveling)
                return Done("traveling", at, id);
            if (!s.IsOpen || s.Visited.Contains(id))
                return Done("traveled", at, id);
        }
        return new ActionOutcome
        {
            Ok = false,
            Status = "applied_but_unverified",
            Reason = "map did not start traveling after click",
            ScreenBefore = "map",
            ScreenAfter = "map",
            ClickedAt = at,
            RetryAfterMs = PollIntervalMs,
            InputSent = true,
        };
    }

    private static ActionOutcome Done(string status, ScreenPoint at, string id) => new()
    {
        Ok = true,
        Status = status,
        ScreenBefore = "map",
        ScreenAfter = null,
        ClickedAt = at,
        Reason = null,
        InputSent = true,
    };
}
