using System.Buffers.Binary;
using System.Text;
using Microsoft.Diagnostics.Runtime;

namespace GameBridge.StateReading;

/// <summary>
/// 集合读取检测到并发修改（撕裂）时抛出；调用方据此重读一次。
/// </summary>
internal sealed class TornReadException : Exception
{
    public TornReadException(string message) : base(message) { }
}

/// <summary>
/// ClrMD 4.x 底层只读读取助手：缓存 ClrType / 字段句柄，按 docs/state-map.md §0 的
/// .NET 9 标准布局读 List / Dictionary / HashSet / decimal / Nullable / string / 数组。
/// 全部读取均为只读（IMemoryReader.Read），不写内存、不注入、不挂起进程。
/// </summary>
internal sealed class ClrReadHelper
{
    private readonly ClrRuntime _runtime;
    private readonly ClrHeap _heap;
    private readonly ClrAppDomain _domain;
    private readonly IDataReader _reader;
    private readonly ClrModule? _sts2;

    private readonly Dictionary<string, ClrType?> _typeCache = new(StringComparer.Ordinal);
    private readonly Dictionary<(ulong, string), ClrInstanceField?> _fieldCache = new();
    private readonly Dictionary<(ulong, string), ClrStaticField?> _staticFieldCache = new();

    public ClrReadHelper(ClrRuntime runtime, ClrModule? sts2)
    {
        _runtime = runtime;
        _heap = runtime.Heap;
        _reader = runtime.DataTarget.DataReader;
        _sts2 = sts2;
        _domain = runtime.AppDomains.Length > 0
            ? runtime.AppDomains[0]
            : throw new InvalidOperationException("target has no AppDomain");
    }

    // ---- 类型 / 字段句柄缓存 -------------------------------------------------

    public ClrType? GetType(string fullName)
    {
        if (_typeCache.TryGetValue(fullName, out ClrType? t))
            return t;
        t = _sts2?.GetTypeByName(fullName);
        _typeCache[fullName] = t;
        return t;
    }

    public ClrType? TypeOf(ulong addr) => addr == 0 ? null : _heap.GetObject(addr).Type;

    public ClrObject Obj(ulong addr) => addr == 0 ? default : _heap.GetObject(addr);

    /// <summary>沿继承链查找实例字段（含编译器生成的背衬字段），按 (MethodTable,名) 缓存。</summary>
    public ClrInstanceField? Field(ClrType? type, string name)
    {
        if (type is null)
            return null;
        (ulong, string) key = (type.MethodTable, name);
        if (_fieldCache.TryGetValue(key, out ClrInstanceField? f))
            return f;
        ClrType? cur = type;
        while (cur is not null)
        {
            f = cur.GetFieldByName(name);
            if (f is not null)
                break;
            cur = cur.BaseType;
        }
        _fieldCache[key] = f;
        return f;
    }

    public ClrStaticField? StaticField(string typeName, string fieldName)
    {
        ClrType? t = GetType(typeName);
        if (t is null)
            return null;
        (ulong, string) key = (t.MethodTable, fieldName);
        if (_staticFieldCache.TryGetValue(key, out ClrStaticField? sf))
            return sf;
        sf = t.GetStaticFieldByName(fieldName);
        _staticFieldCache[key] = sf;
        return sf;
    }

    // ---- 实例基元 / 引用 / 字符串 -------------------------------------------

    public int ReadInt(ulong addr, string field)
    {
        ClrInstanceField? f = Field(TypeOf(addr), field);
        return f is null ? 0 : f.Read<int>(addr, interior: false);
    }

    public uint ReadUInt(ulong addr, string field)
    {
        ClrInstanceField? f = Field(TypeOf(addr), field);
        return f is null ? 0u : f.Read<uint>(addr, interior: false);
    }

    public ulong ReadULong(ulong addr, string field)
    {
        ClrInstanceField? f = Field(TypeOf(addr), field);
        return f is null ? 0ul : f.Read<ulong>(addr, interior: false);
    }

    public bool ReadBool(ulong addr, string field)
    {
        ClrInstanceField? f = Field(TypeOf(addr), field);
        return f is not null && f.Read<bool>(addr, interior: false);
    }

    public float ReadFloat(ulong addr, string field)
    {
        ClrInstanceField? f = Field(TypeOf(addr), field);
        return f is null ? 0f : f.Read<float>(addr, interior: false);
    }

    public ClrObject ReadObj(ulong addr, string field)
    {
        ClrInstanceField? f = Field(TypeOf(addr), field);
        return f is null ? default : f.ReadObject(addr, interior: false);
    }

    /// <summary>读对象引用字段，返回目标地址（null → 0）。</summary>
    public ulong ReadAddr(ulong addr, string field) => ReadObj(addr, field).Address;

    public string? ReadStr(ulong addr, string field)
    {
        ClrInstanceField? f = Field(TypeOf(addr), field);
        return f?.ReadString(addr, interior: false);
    }

    // ---- 静态字段 -----------------------------------------------------------

    public ClrObject ReadStaticObj(string typeName, string fieldName)
    {
        ClrStaticField? sf = StaticField(typeName, fieldName);
        return sf is null ? default : sf.ReadObject(_domain);
    }

    public ulong? ReadStaticNullableULong(string typeName, string fieldName)
    {
        ClrStaticField? sf = StaticField(typeName, fieldName);
        if (sf is null)
            return null;
        return ReadNullableULongStruct(sf.ReadStruct(_domain));
    }

    // ---- 原始字符串（.NET x64：[MT* 8][int len 4][UTF-16 chars...]）----------

    public string? ReadStringAt(ulong addr)
    {
        if (addr == 0)
            return null;
        int len = _reader.Read<int>(addr + 8);
        if (len < 0 || len > 1_000_000)
            return null;
        if (len == 0)
            return "";
        byte[] buf = new byte[len * 2];
        if (_reader.Read(addr + 12, buf) != buf.Length)
            return null;
        return Encoding.Unicode.GetString(buf);
    }

    // ---- decimal（16 字节：flags, hi, lo, mid；见 state-map §0.4）------------

    public decimal ReadDecimal(ulong addr, string field)
    {
        ClrInstanceField? f = Field(TypeOf(addr), field);
        if (f is null)
            return 0m;
        ulong fa = f.GetAddress(addr);
        Span<byte> buf = stackalloc byte[16];
        if (_reader.Read(fa, buf) != 16)
            return 0m;
        int flags = BinaryPrimitives.ReadInt32LittleEndian(buf[..4]);
        int hi = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(4, 4));
        int lo = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(8, 4));
        int mid = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(12, 4));
        bool negative = (flags & unchecked((int)0x80000000)) != 0;
        byte scale = (byte)((flags >> 16) & 0xFF);
        return new decimal(lo, mid, hi, negative, scale);
    }

    // ---- Nullable<T>（hasValue@0, value 按对齐；用字段偏移读，interior:true）--

    public ulong? ReadNullableULong(ulong addr, string field)
    {
        ClrInstanceField? f = Field(TypeOf(addr), field);
        if (f is null)
            return null;
        return ReadNullableULongStruct(f.ReadStruct(addr, interior: false));
    }

    private static ulong? ReadNullableULongStruct(ClrValueType vt)
    {
        if (!vt.IsValid || vt.Type is null)
            return null;
        ClrInstanceField? hv = vt.Type.GetFieldByName("hasValue");
        ClrInstanceField? vf = vt.Type.GetFieldByName("value");
        if (hv is null || vf is null)
            return null;
        if (!hv.Read<bool>(vt.Address, interior: true))
            return null;
        return vf.Read<ulong>(vt.Address, interior: true);
    }

    public uint? ReadNullableUInt(ulong addr, string field)
    {
        ClrInstanceField? f = Field(TypeOf(addr), field);
        if (f is null)
            return null;
        ClrValueType vt = f.ReadStruct(addr, interior: false);
        if (!vt.IsValid || vt.Type is null)
            return null;
        ClrInstanceField? hv = vt.Type.GetFieldByName("hasValue");
        ClrInstanceField? vf = vt.Type.GetFieldByName("value");
        if (hv is null || vf is null)
            return null;
        if (!hv.Read<bool>(vt.Address, interior: true))
            return null;
        return vf.Read<uint>(vt.Address, interior: true);
    }

    // ---- List<T>（_items + _size；撕裂校验）---------------------------------

    /// <summary>读 List 的元素对象地址列表。读前后校验 _size 与 _items 一致性，撕裂抛 TornReadException。</summary>
    public List<ulong> ReadListAddrs(ulong listAddr)
    {
        var result = new List<ulong>();
        if (listAddr == 0)
            return result;

        int size1 = ReadInt(listAddr, "_size");
        ulong itemsAddr = ReadAddr(listAddr, "_items");
        if (size1 < 0)
            throw new TornReadException($"negative list _size={size1}");
        if (size1 == 0)
        {
            if (ReadInt(listAddr, "_size") != 0)
                throw new TornReadException("empty list size changed during read");
            return result;
        }
        if (itemsAddr == 0)
            throw new TornReadException("list _items null with _size>0");

        ClrObject itemsObj = _heap.GetObject(itemsAddr);
        if (!itemsObj.IsValid || !itemsObj.IsArray)
            throw new TornReadException("list _items is not a valid array");
        ClrArray arr = itemsObj.AsArray();
        int len = arr.Length;
        if (size1 > len)
            throw new TornReadException($"list _size={size1} > array length={len}");

        ulong first = arr.Type.GetArrayElementAddress(itemsAddr, 0);
        byte[] buf = new byte[size1 * 8];
        if (_reader.Read(first, buf) != buf.Length)
            throw new TornReadException("short read on list elements");
        for (int i = 0; i < size1; i++)
            result.Add(BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(i * 8, 8)));

        // 复读校验：_size 与 _items 指针均未变才算一致。
        if (ReadInt(listAddr, "_size") != size1 || ReadAddr(listAddr, "_items") != itemsAddr)
            throw new TornReadException("list mutated during read");
        return result;
    }

    /// <summary>只读 List 计数（_size），并校验不超过数组长度。用于牌堆计数。</summary>
    public int ReadListCount(ulong listAddr)
    {
        if (listAddr == 0)
            return 0;
        int size = ReadInt(listAddr, "_size");
        if (size < 0)
            throw new TornReadException($"negative list _size={size}");
        ulong itemsAddr = ReadAddr(listAddr, "_items");
        if (itemsAddr != 0)
        {
            ClrObject o = _heap.GetObject(itemsAddr);
            if (o.IsValid && o.IsArray && size > o.AsArray().Length)
                throw new TornReadException($"list _size={size} > array length");
        }
        return size;
    }

    // ---- 对象数组（AbstractIntent[] 等）-------------------------------------

    public List<ulong> ReadObjectArrayAddrs(ulong arrAddr)
    {
        var result = new List<ulong>();
        if (arrAddr == 0)
            return result;
        ClrObject o = _heap.GetObject(arrAddr);
        if (!o.IsValid || !o.IsArray)
            return result;
        ClrArray arr = o.AsArray();
        int len = arr.Length;
        if (len <= 0)
            return result;
        if (len > 100_000)
            throw new TornReadException($"array length suspiciously large: {len}");
        ulong first = arr.Type.GetArrayElementAddress(arrAddr, 0);
        byte[] buf = new byte[len * 8];
        if (_reader.Read(first, buf) != buf.Length)
            throw new TornReadException("short read on object array");
        for (int i = 0; i < len; i++)
            result.Add(BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(i * 8, 8)));
        return result;
    }

    // ---- Dictionary<string, TValue>（_entries + _count；按 key 字符串找值）---

    /// <summary>在 Dictionary&lt;string,object&gt; 中按 key 找 value 的对象地址，找不到返回 0。</summary>
    public ulong FindDictValueAddr(ulong dictAddr, string key)
    {
        if (dictAddr == 0)
            return 0;
        int count = ReadInt(dictAddr, "_count");
        ulong entriesAddr = ReadAddr(dictAddr, "_entries");
        if (count <= 0 || entriesAddr == 0)
            return 0;
        ClrObject entriesObj = _heap.GetObject(entriesAddr);
        if (!entriesObj.IsValid || !entriesObj.IsArray)
            return 0;
        ClrArray arr = entriesObj.AsArray();
        ClrType? entryType = arr.Type.ComponentType;
        int entrySize = arr.Type.ComponentSize;
        if (entryType is null || entrySize <= 0)
            return 0;
        if (count > arr.Length)
            count = arr.Length;

        ClrInstanceField? keyField = entryType.GetFieldByName("key");
        ClrInstanceField? valueField = entryType.GetFieldByName("value");
        if (keyField is null || valueField is null)
            return 0;
        int keyOff = keyField.Offset;
        int valOff = valueField.Offset;

        ulong first = arr.Type.GetArrayElementAddress(entriesAddr, 0);
        byte[] buf = new byte[count * entrySize];
        if (_reader.Read(first, buf) != buf.Length)
            return 0;
        for (int i = 0; i < count; i++)
        {
            int b = i * entrySize;
            ulong keyPtr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(b + keyOff, 8));
            // .NET 9 的 hashCode 是未掩码 uint（最高位可为 1），不能按 int 符号判有效；
            // 空/已删除槽的 key 为 null（指针 0），据此跳过。
            if (keyPtr == 0)
                continue;
            if (ReadStringAt(keyPtr) == key)
                return BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(b + valOff, 8));
        }
        return 0;
    }

    /// <summary>诊断用：dump Dictionary&lt;string,object&gt; 的全部有效 key/value 地址。</summary>
    public List<(string Key, ulong Value)> DumpDict(ulong dictAddr)
    {
        var result = new List<(string, ulong)>();
        if (dictAddr == 0)
            return result;
        int count = ReadInt(dictAddr, "_count");
        ulong entriesAddr = ReadAddr(dictAddr, "_entries");
        if (count <= 0 || entriesAddr == 0)
            return result;
        ClrObject entriesObj = _heap.GetObject(entriesAddr);
        if (!entriesObj.IsValid || !entriesObj.IsArray)
            return result;
        ClrArray arr = entriesObj.AsArray();
        ClrType? entryType = arr.Type.ComponentType;
        int entrySize = arr.Type.ComponentSize;
        if (entryType is null || entrySize <= 0)
            return result;
        if (count > arr.Length)
            count = arr.Length;
        ClrInstanceField? keyField = entryType.GetFieldByName("key");
        ClrInstanceField? valueField = entryType.GetFieldByName("value");
        if (keyField is null || valueField is null)
            return result;
        int keyOff = keyField.Offset, valOff = valueField.Offset;
        ulong first = arr.Type.GetArrayElementAddress(entriesAddr, 0);
        byte[] buf = new byte[count * entrySize];
        if (_reader.Read(first, buf) != buf.Length)
            return result;
        for (int i = 0; i < count; i++)
        {
            int b = i * entrySize;
            ulong keyPtr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(b + keyOff, 8));
            if (keyPtr == 0)
                continue; // 空/已删除槽 key 为 null
            ulong valPtr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(b + valOff, 8));
            result.Add((ReadStringAt(keyPtr) ?? "<null>", valPtr));
        }
        return result;
    }

    // ---- HashSet<枚举>（_slots/_entries + _count；读 int 值）----------------

    /// <summary>诊断用：报告 HashSet 的 _slots/_count 与 Slot 结构字段偏移，确认布局可解析。</summary>
    public string DumpHashSetStructure(ulong setAddr)
    {
        if (setAddr == 0)
            return "<null set>";
        int count = ReadInt(setAddr, "_count");
        ulong slotsAddr = ReadAddr(setAddr, "_slots");
        if (slotsAddr == 0)
            slotsAddr = ReadAddr(setAddr, "_entries");
        var sb = new StringBuilder();
        sb.Append($"_count={count} _slots=0x{slotsAddr:x}");
        if (slotsAddr == 0)
            return sb.ToString();
        ClrObject o = _heap.GetObject(slotsAddr);
        if (!o.IsValid || !o.IsArray)
            return sb.Append(" <not array>").ToString();
        ClrArray arr = o.AsArray();
        ClrType? st = arr.Type.ComponentType;
        sb.Append($" slotType={st?.Name} slotSize={arr.Type.ComponentSize} len={arr.Length} fields=[");
        if (st is not null)
            foreach (ClrInstanceField f in st.Fields)
                sb.Append($"{f.Name}@{f.Offset}({f.Type?.Name});");
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>读 HashSet（元素为 4 字节枚举/int）的成员值。用于 CardKeyword 集合。</summary>
    public List<int> ReadHashSetIntValues(ulong setAddr)
    {
        var result = new List<int>();
        if (setAddr == 0)
            return result;
        int count = ReadInt(setAddr, "_count");
        ulong slotsAddr = ReadAddr(setAddr, "_slots");
        if (slotsAddr == 0)
            slotsAddr = ReadAddr(setAddr, "_entries");
        if (count <= 0 || slotsAddr == 0)
            return result;
        ClrObject slotsObj = _heap.GetObject(slotsAddr);
        if (!slotsObj.IsValid || !slotsObj.IsArray)
            return result;
        ClrArray arr = slotsObj.AsArray();
        ClrType? slotType = arr.Type.ComponentType;
        int slotSize = arr.Type.ComponentSize;
        if (slotType is null || slotSize <= 0)
            return result;

        ClrInstanceField? hashField = slotType.GetFieldByName("HashCode") ?? slotType.GetFieldByName("hashCode");
        ClrInstanceField? valueField = slotType.GetFieldByName("Value") ?? slotType.GetFieldByName("value");
        if (valueField is null)
            return result;
        int hashOff = hashField?.Offset ?? 0;
        int valOff = valueField.Offset;

        int scan = arr.Length;
        ulong first = arr.Type.GetArrayElementAddress(slotsAddr, 0);
        byte[] buf = new byte[scan * slotSize];
        int got = _reader.Read(first, buf);
        if (got < buf.Length)
            scan = got / slotSize; // 容忍部分读
        for (int i = 0; i < scan && result.Count < count; i++)
        {
            int b = i * slotSize;
            uint hash = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(b + hashOff, 4));
            if (hash == 0)
                continue;
            int val = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(b + valOff, 4));
            if (val != 0)
                result.Add(val);
        }
        return result;
    }
}
