namespace GameBridge;

// ============================================================================
// 敌人屏幕坐标（原生内存读取）—— Godot 4.5.1 mono 导出（Slay the Spire 2 v0.114.0）。
//
// 输入：NCreature 的 Godot.GodotObject.NativePtr（原生 Control 对象地址）。
// 输出：设计分辨率 1920×1080 虚拟坐标下的敌人身体中心；调用方再换算客户区像素。
//
// 原理（全部偏移经活体内存经验标定，见 docs/native-coords.md 与 tools/NativeProbe）：
//   NCreature 是一个 0×0 的 Control 锚点（"脚底"），不是身体本身。
//   首选身体中心锚点 VfxSpawnPosition（场景 %CenterPos，Marker2D，Visuals 的子节点）：
//     center = NCreature全局 + NCreature全局缩放 × (Visuals局部原点 + Visuals缩放 × CenterPos局部原点)。
//   兜底用 Hitbox（场景 %Hitbox）局部矩形中心（与 CenterPos 通常相差 ≤1px）。
//   全局位置不取 Godot 缓存的 global_transform（对子节点可能滞后），而是沿原生 parent
//   链累加各祖先的"局部 rect + 缩放"（这些是 Position 赋值时直接写入的，恒为最新）。
//   子节点通过原生 children 链按节点名定位（"CenterPos"/"Hitbox" 跨怪物稳定）。
//
// 只读：本类只通过 ReadNativeMemory 读取，绝不写目标进程。任何一步读不到/校验不过 → null。
// ============================================================================

/// <summary>读目标进程原生内存：从 address 读 buffer.Length 字节，成功返回 true。</summary>
internal delegate bool ReadNativeMemory(ulong address, byte[] buffer);

internal static class NativePositions
{
    // ---- 原生偏移（x86_64，Godot 4.5.1；相对对象基址 NativePtr）----
    // 标定来源：tools/NativeProbe scan/dump/tree/name/verify 模式对活体 Nibbit 战斗的实测。
    internal const int OfNodeParent = 0x128;        // Node::data.parent (Node*)
    internal const int OfNodeChildCount = 0x168;    // 子节点数量 (int32)
    internal const int OfNodeChildren = 0x170;      // 子节点数组指针 (Node**)，元素 8 字节步进
    internal const int OfNodeName = 0x1c0;          // Node::data.name (StringName)：[0x1c0]->P1; [P1+8]->P2; P2=UTF-32 字符(0 结尾)
    internal const int OfControlScale = 0x4a8;      // Control rect_scale (Vector2)
    internal const int OfControlRect = 0x4b8;       // Control 局部 Rect2：pos.x,pos.y,size.x,size.y
    internal const int OfCanvasGlobalXform = 0x3e8; // CanvasItem 缓存 global_transform（origin 在 +0x10）；仅用作旁证，可能滞后
    internal const int OfNode2DXform = 0x42c;       // Node2D 局部 Transform2D（origin 在 +0x10）；Marker2D 身体中心锚点用

    private const int MaxChildren = 64;
    private const int MaxParentHops = 24;

    /// <summary>敌人身体中心（虚拟 1920×1080 坐标）。解不出返回 null。</summary>
    internal static (float X, float Y)? TryGetCenter(ulong ncreaturePtr, ReadNativeMemory read)
    {
        if (ncreaturePtr == 0 || read is null) return null;

        // 1) NCreature 全局位置 + 全局缩放（沿 parent 链累加最新局部 rect）。
        if (!TryGlobalTransform(ncreaturePtr, read, out float gx, out float gy, out float gsx, out float gsy))
            return null;

        // 2) 首选：身体中心锚点 VfxSpawnPosition（场景 %CenterPos，Marker2D）。
        //    Visuals 恒为 NCreature 的 child[0]（NCreature._Ready: MoveChildSafely(Visuals,0)）。
        //    center = NCreature全局 + NCreature全局缩放 × (Visuals局部原点 + Visuals缩放 × CenterPos局部原点)。
        ulong arr = ReadPtr(ncreaturePtr + OfNodeChildren, read);
        ulong visuals = arr != 0 ? ReadPtr(arr, read) : 0;
        if (visuals != 0)
        {
            ulong centerPos = FindChildByName(visuals, "CenterPos", read);
            if (centerPos != 0
                && ReadVec(centerPos + OfNode2DXform + 0x10, read, out float ox, out float oy)
                && ReadVec(visuals + OfNode2DXform + 0x10, read, out float vlx, out float vly)
                && ReadVec(visuals + OfNode2DXform, read, out float vsx, out _)          // xx @0x42c
                && ReadVec(visuals + OfNode2DXform + 0x0c, read, out float vsy, out _))  // yy @0x438
            {
                float cx = gx + gsx * (vlx + vsx * ox);
                float cy = gy + gsy * (vly + vsy * oy);
                if (SanePoint(cx, cy)) return (cx, cy);
            }
        }

        // 3) 兜底：Hitbox 子节点（场景 %Hitbox）局部矩形中心。
        ulong hitbox = FindChildByName(ncreaturePtr, "Hitbox", read);
        if (hitbox == 0) return null;
        if (ReadPtr(hitbox + OfNodeParent, read) != ncreaturePtr) return null;
        if (!ReadRect(hitbox + OfControlRect, read, out float hx, out float hy, out float hw, out float hh))
            return null;
        if (hw <= 0 || hh <= 0 || hw > 4000 || hh > 4000) return null;
        float hx2 = gx + gsx * (hx + hw * 0.5f);
        float hy2 = gy + gsy * (hy + hh * 0.5f);
        if (!SanePoint(hx2, hy2)) return null;
        return (hx2, hy2);
    }

    /// <summary>
    /// 沿原生 parent 链累加局部 rect/缩放，得到 node 的全局位置与全局缩放。
    /// 祖先均为 Control（UI 树）；遇到根 Window（非 Control，rect/缩放为垃圾值）即停。
    /// </summary>
    internal static bool TryGlobalTransform(ulong node, ReadNativeMemory read,
        out float gx, out float gy, out float sx, out float sy)
    {
        gx = gy = 0; sx = sy = 1;
        if (!ReadRect(node + OfControlRect, read, out float px, out float py, out _, out _)) return false;
        if (!ReadVec(node + OfControlScale, read, out sx, out sy)) return false;
        // 自身位置是"局部"坐标：可滚动容器里的子节点可以很大（地图 boss 点 y=-1980），
        // 只挡明显的垃圾值；最终结果仍按 SanePoint（虚拟屏范围）校验。
        if (!SaneScale(sx, sy) || !SaneLocal(px, py)) return false;
        gx = px; gy = py;

        ulong cur = ReadPtr(node + OfNodeParent, read);
        int hops = 0;
        while (cur != 0 && hops < MaxParentHops)
        {
            if (!ReadRect(cur + OfControlRect, read, out float ppx, out float ppy, out _, out _)) break;
            if (!ReadVec(cur + OfControlScale, read, out float pscx, out float pscy)) break;
            // 根 Window 不是 Control：其 rect/缩放读出来是垃圾（缩放≈0），在此停下，保留已累加结果。
            if (!SaneScale(pscx, pscy) || Math.Abs(ppx) > 5000 || Math.Abs(ppy) > 5000) break;
            gx = ppx + pscx * gx;
            gy = ppy + pscy * gy;
            sx *= pscx; sy *= pscy;
            cur = ReadPtr(cur + OfNodeParent, read);
            hops++;
        }
        return SanePoint(gx, gy) && SaneScale(sx, sy);
    }

    /// <summary>
    /// 读 CanvasItem 缓存的 global_transform（0x3e8）：把节点局部坐标映射到屏幕虚拟坐标。
    /// 这是渲染真正使用的变换，含祖先 Control 的 pivot/缩放与相机缩放/偏移。
    /// 只对**节点自身**可信：定位之后才挂树/重算的子节点缓存会滞后（docs/native-coords.md §3）。
    /// </summary>
    internal static bool TryReadCachedGlobal(ulong node, ReadNativeMemory read,
        out float xx, out float xy, out float yx, out float yy, out float ox, out float oy)
    {
        xx = xy = yx = yy = ox = oy = 0;
        if (node == 0 || read is null) return false;
        byte[] b = new byte[24];
        if (!read(node + OfCanvasGlobalXform, b)) return false;
        xx = BitConverter.ToSingle(b, 0);
        xy = BitConverter.ToSingle(b, 4);
        yx = BitConverter.ToSingle(b, 8);
        yy = BitConverter.ToSingle(b, 12);
        ox = BitConverter.ToSingle(b, 16);
        oy = BitConverter.ToSingle(b, 20);
        // 方向基含翻转时可能为负，这里只挡 0/NaN/明显垃圾。
        if (!float.IsFinite(xx) || !float.IsFinite(yy) || !float.IsFinite(ox) || !float.IsFinite(oy))
            return false;
        if (Math.Abs(xx) < 0.01f || Math.Abs(xx) > 100f || Math.Abs(yy) < 0.01f || Math.Abs(yy) > 100f)
            return false;
        if (!float.IsFinite(xy) || !float.IsFinite(yx) || Math.Abs(xy) > 1.5f || Math.Abs(yx) > 1.5f)
            return false;
        return SaneLocal(ox, oy);
    }

    /// <summary>在 parent 的原生 children 中按节点名查找子节点；找不到返回 0。</summary>
    internal static ulong FindChildByName(ulong parent, string name, ReadNativeMemory read)
    {
        int count = ReadInt(parent + OfNodeChildCount, read);
        ulong arr = ReadPtr(parent + OfNodeChildren, read);
        if (count <= 0 || count > MaxChildren || arr == 0) return 0;
        for (int i = 0; i < count && i < MaxChildren; i++)
        {
            ulong child = ReadPtr(arr + (ulong)(i * 8), read);
            if (child == 0) continue;
            if (ReadNodeName(child, read) == name) return child;
        }
        return 0;
    }

    /// <summary>
    /// 深度优先（BFS）在子树里按节点名找后代；用于 %Hitbox 等可能被场景嵌深的节点。
    /// 最多 maxDepth 层、512 个节点。
    /// </summary>
    internal static ulong FindDescendantByName(ulong parent, string name, ReadNativeMemory read, int maxDepth = 4)
    {
        if (parent == 0 || read is null) return 0;
        var queue = new System.Collections.Generic.Queue<(ulong Node, int Depth)>();
        queue.Enqueue((parent, 0));
        int visited = 0;
        while (queue.Count > 0 && visited < 512)
        {
            (ulong node, int depth) = queue.Dequeue();
            visited++;
            int count = ReadInt(node + OfNodeChildCount, read);
            ulong arr = ReadPtr(node + OfNodeChildren, read);
            if (count <= 0 || count > MaxChildren || arr == 0) continue;
            for (int i = 0; i < count && i < MaxChildren; i++)
            {
                ulong child = ReadPtr(arr + (ulong)(i * 8), read);
                if (child == 0) continue;
                if (ReadNodeName(child, read) == name) return child;
                if (depth + 1 < maxDepth) queue.Enqueue((child, depth + 1));
            }
        }
        return 0;
    }

    /// <summary>
    /// 从 node 沿 parent 链组合到 stopAt（不含 stopAt），返回 node 局部空间原点在 stopAt 局部空间中的
    /// 位置与累计缩放。node2dA/node2dB 这两层按 Node2D xform 读，其余按 Control rect+scale 读；
    /// nodeIs2D 指定 node 自身类型。用于 NCreature→Visuals(Node2D)→body(Node2D)→Bounds/CenterPos 混合链。
    /// </summary>
    internal static bool TryComposeTo(ulong node, ulong stopAt, ulong node2dA, ulong node2dB,
        bool nodeIs2D, ReadNativeMemory read, out float x, out float y, out float sx, out float sy)
    {
        x = y = 0; sx = sy = 1;
        if (node == 0 || read is null) return false;
        if (!TryLocal(node, nodeIs2D || node == node2dA || node == node2dB, read, out x, out y, out sx, out sy))
            return false;

        ulong cur = ReadPtr(node + OfNodeParent, read);
        int hops = 0;
        while (cur != 0 && cur != stopAt && hops < 8)
        {
            bool is2D = cur == node2dA || cur == node2dB;
            if (!TryLocal(cur, is2D, read, out float px, out float py, out float psx, out float psy))
                return false;
            x = px + psx * x;
            y = py + psy * y;
            sx *= psx;
            sy *= psy;
            if (!SaneLocal(x, y) || !SaneScale(sx, sy)) return false;
            cur = ReadPtr(cur + OfNodeParent, read);
            hops++;
        }
        if (cur != 0 && cur != stopAt) return false; // 8 跳还没到 stopAt：链路异常
        return SaneLocal(x, y) && SaneScale(sx, sy);
    }

    private static bool TryLocal(ulong node, bool isNode2D, ReadNativeMemory read,
        out float x, out float y, out float sx, out float sy)
    {
        x = y = 0; sx = sy = 1;
        if (isNode2D)
        {
            if (!ReadVec(node + OfNode2DXform + 0x10, read, out x, out y)
                || !ReadVec(node + OfNode2DXform, read, out sx, out _)          // xx @0x42c
                || !ReadVec(node + OfNode2DXform + 0x0c, read, out sy, out _))  // yy @0x438
                return false;
        }
        else
        {
            if (!ReadRect(node + OfControlRect, read, out x, out y, out _, out _)
                || !ReadVec(node + OfControlScale, read, out sx, out sy))
                return false;
        }
        return SaneLocal(x, y) && SaneScale(sx, sy);
    }

    /// <summary>读节点名（Godot StringName → UTF-32）。读不出返回 null。</summary>
    internal static string? ReadNodeName(ulong node, ReadNativeMemory read)
    {
        ulong p1 = ReadPtr(node + OfNodeName, read);
        if (p1 == 0) return null;
        ulong p2 = ReadPtr(p1 + 8, read);
        if (p2 == 0) return null;
        byte[] buf = new byte[256];
        if (!read(p2, buf)) return null;
        var sb = new System.Text.StringBuilder();
        for (int k = 0; k + 4 <= buf.Length; k += 4)
        {
            uint ch = BitConverter.ToUInt32(buf, k);
            if (ch == 0) break;
            if (ch > 0xFFFF) return null;
            sb.Append((char)ch);
            if (sb.Length >= 64) break;
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    // ---- 基础读取 ----
    internal static ulong ReadPtr(ulong addr, ReadNativeMemory read)
    {
        byte[] b = new byte[8];
        return read(addr, b) ? BitConverter.ToUInt64(b, 0) : 0;
    }
    internal static int ReadInt(ulong addr, ReadNativeMemory read)
    {
        byte[] b = new byte[4];
        return read(addr, b) ? BitConverter.ToInt32(b, 0) : 0;
    }
    internal static bool ReadVec(ulong addr, ReadNativeMemory read, out float x, out float y)
    {
        byte[] b = new byte[8];
        if (!read(addr, b)) { x = y = 0; return false; }
        x = BitConverter.ToSingle(b, 0); y = BitConverter.ToSingle(b, 4);
        return !float.IsNaN(x) && !float.IsNaN(y) && !float.IsInfinity(x) && !float.IsInfinity(y);
    }
    internal static bool ReadRect(ulong addr, ReadNativeMemory read, out float px, out float py, out float sx, out float sy)
    {
        byte[] b = new byte[16];
        if (!read(addr, b)) { px = py = sx = sy = 0; return false; }
        px = BitConverter.ToSingle(b, 0); py = BitConverter.ToSingle(b, 4);
        sx = BitConverter.ToSingle(b, 8); sy = BitConverter.ToSingle(b, 12);
        return !float.IsNaN(px) && !float.IsNaN(py) && !float.IsNaN(sx) && !float.IsNaN(sy)
            && !float.IsInfinity(px) && !float.IsInfinity(py) && !float.IsInfinity(sx) && !float.IsInfinity(sy);
    }

    // ---- 校验 ----
    private static bool SanePoint(float x, float y)
        => !float.IsNaN(x) && !float.IsNaN(y) && !float.IsInfinity(x) && !float.IsInfinity(y)
           && x > -500 && x < 2500 && y > -500 && y < 1600;
    /// <summary>局部坐标的宽松校验（只挡 NaN/无穷/明显垃圾；可滚动容器允许大位移）。</summary>
    private static bool SaneLocal(float x, float y)
        => !float.IsNaN(x) && !float.IsNaN(y) && !float.IsInfinity(x) && !float.IsInfinity(y)
           && x > -20000 && x < 20000 && y > -20000 && y < 20000;
    private static bool SaneScale(float x, float y)
        => !float.IsNaN(x) && !float.IsNaN(y) && x > 0.01f && x < 100f && y > 0.01f && y < 100f;
}
