namespace GameBridge;

/// <summary>
/// 通用 Godot UI 定位（只读）：托管节点 → NativePtr → 原生 Control 矩形中心 → 客户区像素。
/// 底层原语复用 <see cref="NativePositions"/>（parent 链累加，不用 Godot 缓存 global_transform）。
/// 见 docs/p0-node-tree.md §5/§6：矩形中心 = 全局原点 + 全局缩放 × size/2（全局原点已含自身 local pos）。
/// </summary>
internal static class NativeUi
{
    /// <summary>读托管 Godot 节点的原生对象地址（Godot.GodotObject.NativePtr）。</summary>
    internal static ulong NativePtr(StateReading.ClrReadHelper h, ulong managedNode)
    {
        if (managedNode == 0)
            return 0;
        Microsoft.Diagnostics.Runtime.ClrInstanceField? f = h.Field(h.TypeOf(managedNode), "NativePtr");
        // NativePtr 是 internal nint（x64 下 8 字节），按 ulong 读原始指针值。
        return f is null ? 0 : f.Read<ulong>(managedNode, interior: false);
    }

    /// <summary>原生 Control 矩形的全局中心（虚拟 1920×1080 坐标）。</summary>
    internal static (float X, float Y)? TryControlCenter(ulong nativePtr, ReadNativeMemory read)
    {
        if (nativePtr == 0)
            return null;
        if (!NativePositions.TryGlobalTransform(nativePtr, read, out float gx, out float gy, out float sx, out float sy))
            return null;
        if (!NativePositions.ReadRect(nativePtr + NativePositions.OfControlRect, read, out _, out _, out float w, out float h))
            return null;
        if (w <= 0 || h <= 0)
            return null;
        float cx = gx + sx * w / 2f;
        float cy = gy + sy * h / 2f;
        return (cx, cy);
    }

    /// <summary>虚拟坐标 → 客户区像素；越界/NaN 返回 null（不猜）。</summary>
    internal static ScreenPoint? ToClient((float X, float Y)? virtualPoint, GameWindow.Rect client)
    {
        if (virtualPoint is null || client.IsEmpty)
            return null;
        float vx = virtualPoint.Value.X, vy = virtualPoint.Value.Y;
        if (float.IsNaN(vx) || float.IsNaN(vy) || float.IsInfinity(vx) || float.IsInfinity(vy))
            return null;
        if (vx < -200 || vx > 2200 || vy < -200 || vy > 1300)
            return null;
        return new ScreenPoint
        {
            X = (int)Math.Round(vx * client.Width / 1920.0),
            Y = (int)Math.Round(vy * client.Height / 1080.0),
        };
    }

    /// <summary>枚举父节点的原生 children（校验 child.parent 指回父节点，顺序即子节点序）。</summary>
    internal static List<ulong> Children(ulong parent, ReadNativeMemory read, int cap = 128)    {
        var result = new List<ulong>();
        if (parent == 0)
            return result;
        int count = NativePositions.ReadInt(parent + NativePositions.OfNodeChildCount, read);
        ulong arr = NativePositions.ReadPtr(parent + NativePositions.OfNodeChildren, read);
        if (count <= 0 || count > 1024 || arr == 0)
            return result;
        int n = Math.Min(count, cap);
        for (int i = 0; i < n; i++)
        {
            ulong child = NativePositions.ReadPtr(arr + (ulong)(i * 8), read);
            if (child < 0x10000 || child > 0x7fffffffffff)
                continue;
            if (NativePositions.ReadPtr(child + NativePositions.OfNodeParent, read) != parent)
                continue; // 已释放/脏指针，跳过
            result.Add(child);
        }
        return result;
    }

    /// <summary>
    /// 按 '/' 分隔路径逐级找子节点（每级"名字包含"匹配，忽略大小写）。
    /// 例：FindPath(root, "Rewards/RewardsContainer")。缺级返回 0。
    /// </summary>
    internal static ulong FindPath(ulong root, string path, ReadNativeMemory read)
    {
        if (root == 0 || string.IsNullOrEmpty(path))
            return 0;
        ulong cur = root;
        foreach (string seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            ulong next = 0;
            foreach (ulong child in Children(cur, read))
            {
                string? name = NativePositions.ReadNodeName(child, read);
                if (name is not null && name.Contains(seg, StringComparison.OrdinalIgnoreCase))
                {
                    next = child;
                    break;
                }
            }
            if (next == 0)
                return 0;
            cur = next;
        }
        return cur;
    }

    /// <summary>按名字 BFS 找后代节点（忽略大小写，名字"包含"匹配）。</summary>
    internal static ulong FindDescendant(ulong root, string name, ReadNativeMemory read, int maxDepth = 3)
    {
        if (root == 0)
            return 0;
        var queue = new Queue<(ulong Node, int Depth)>();
        queue.Enqueue((root, 0));
        int visited = 0;
        while (queue.Count > 0 && visited < 256)
        {
            var (node, depth) = queue.Dequeue();
            visited++;
            if (depth > 0)
            {
                string? n = NativePositions.ReadNodeName(node, read);
                if (n is not null && n.Contains(name, StringComparison.OrdinalIgnoreCase))
                    return node;
            }
            if (depth >= maxDepth)
                continue;
            foreach (ulong child in Children(node, read, 32))
                queue.Enqueue((child, depth + 1));
        }
        return 0;
    }

    /// <summary>
    /// 可点击点，但**按虚拟屏（1920×1080）裁剪**：手牌这类卡片的几何中心会落在下沿之外
    /// （实测手牌 holder 中心 y≈1130 > 1080），直接点中心等于点空。
    /// 这里取"矩形 ∩ 虚拟屏"的交集中心；交集太小视为不可点，返回 null（不猜）。
    /// </summary>
    internal static (float X, float Y)? TryVisibleClickPoint(ulong nativePtr, ReadNativeMemory read)
    {
        if (nativePtr == 0)
            return null;
        if (TryVisibleCenter(nativePtr, read) is { } direct)
            return direct;

        ulong hitbox = FindDescendant(nativePtr, "Hitbox", read, 3);
        if (hitbox != 0 && TryVisibleCenter(hitbox, read) is { } viaHitbox)
            return viaHitbox;

        return null;
    }

    /// <summary>
    /// 节点自身的全局原点（虚拟坐标）：给"自身 0×0、视觉以原点为中心"的节点兜底（如地图 boss 点）。
    /// 只要原点落在虚拟屏内就返回；读不到/越界返回 null（不猜）。
    /// </summary>
    internal static (float X, float Y)? TryVisibleOrigin(ulong nativePtr, ReadNativeMemory read)
    {
        if (nativePtr == 0)
            return null;
        if (!NativePositions.TryGlobalTransform(nativePtr, read, out float gx, out float gy, out _, out _))
            return null;
        if (gx < 0 || gx > 1920 || gy < 0 || gy > 1080)
            return null;
        return (gx, gy);
    }

    private static (float X, float Y)? TryVisibleCenter(ulong nativePtr, ReadNativeMemory read)
    {
        if (!NativePositions.TryGlobalTransform(nativePtr, read, out float gx, out float gy, out float sx, out float sy))
            return null;
        if (!NativePositions.ReadRect(nativePtr + NativePositions.OfControlRect, read, out _, out _, out float w, out float h))
            return null;
        if (w <= 0 || h <= 0)
            return null;

        float x1 = gx, x2 = gx + sx * w;
        float y1 = gy, y2 = gy + sy * h;
        float left = MathF.Max(MathF.Min(x1, x2), 0f);
        float right = MathF.Min(MathF.Max(x1, x2), 1920f);
        float top = MathF.Max(MathF.Min(y1, y2), 0f);
        float bottom = MathF.Min(MathF.Max(y1, y2), 1080f);
        if (right - left < 4f || bottom - top < 4f)
            return null;

        return ((left + right) / 2f, (top + bottom) / 2f);
    }

    /// <summary>可点击中心：优先节点自身矩形；零尺寸锚点（CardRow/NGridCardHolder 这类）退回
    /// Hitbox 后代，再退回面积最大的可见后代 Control。读不到返回 null（不猜）。
    /// </summary>
    internal static (float X, float Y)? TryClickPoint(ulong nativePtr, ReadNativeMemory read)
    {
        if (nativePtr == 0)
            return null;
        (float X, float Y)? direct = TryControlCenter(nativePtr, read);
        if (direct is not null)
            return direct;

        ulong hitbox = FindDescendant(nativePtr, "Hitbox", read, 3);
        if (hitbox != 0)
        {
            (float X, float Y)? c = TryControlCenter(hitbox, read);
            if (c is not null)
                return c;
        }

        // 最后：遍历后代找面积最大的可见 Control（锚点容器本身 0×0 时用）。
        (float X, float Y)? best = null;
        float bestArea = 0;
        var queue = new Queue<(ulong Node, int Depth)>();
        queue.Enqueue((nativePtr, 0));
        int visited = 0;
        while (queue.Count > 0 && visited < 256)
        {
            var (node, depth) = queue.Dequeue();
            visited++;
            if (TryControlCenter(node, read) is { } center
                && NativePositions.ReadRect(node + NativePositions.OfControlRect, read, out _, out _, out float w, out float h)
                && w > 0 && h > 0 && w * h > bestArea)
            {
                bestArea = w * h;
                best = center;
            }
            if (depth >= 2)
                continue;
            foreach (ulong child in Children(node, read, 32))
                queue.Enqueue((child, depth + 1));
        }
        return best;
    }
}
