using System.Buffers.Binary;
using System.Text;

namespace GameBridge;

/// <summary>
/// Godot 4 PCK v3 只读访问器：解析目录索引后按资源路径提取单个文件的字节。
/// 只读打开（FileShare.ReadWrite），不写游戏目录、不修改 PCK。
///
/// 格式（docs/p0-coop-loc.md §B2，本机 v0.114.0 实测校正）：
///   0x00 magic "GDPC"(u32=0x43504447)；0x04 packVer(u32, 必须=3)；
///   0x18 file_base(u64)；0x20 dir_offset(u64)；
///   目录：file_count(u32) + 每项 { path_len(u32), path(UTF8, 4 字节对齐含 NUL),
///                                  offset(u64), size(u64), md5(16B), flags(u32) }
/// 数据绝对位置 = file_base + offset。**与 flags 无关**：本机全表 flags=0 仍需加 file_base，
/// 文档原写的"flags=2 才相对"不成立（已用 eng/zhs cards.json 起点逐字节验证）。
/// </summary>
public sealed class PckArchive : IDisposable
{
    private const uint Magic = 0x43504447; // "GDPC"
    private const uint SupportedPackVersion = 3;
    private const long MaxDirBytes = 64L * 1024 * 1024;
    private const long MaxFileBytes = 32L * 1024 * 1024;

    private readonly FileStream _stream;
    private readonly long _fileBase;
    private readonly Dictionary<string, (long Offset, int Size)> _index;
    private readonly object _lock = new();
    private bool _disposed;

    private PckArchive(FileStream stream, long fileBase, Dictionary<string, (long, int)> index)
    {
        _stream = stream;
        _fileBase = fileBase;
        _index = index;
    }

    public string Path { get; private init; } = "";
    public int EntryCount => _index.Count;
    public IEnumerable<string> Entries => _index.Keys;

    /// <summary>打开 PCK 并建立目录索引；任何格式不符都返回 null + error，不做猜测。</summary>
    public static PckArchive? TryOpen(string pckPath, out string? error)
    {
        error = null;
        FileStream? stream = null;
        try
        {
            stream = new FileStream(pckPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);

            Span<byte> head = stackalloc byte[0x30];
            if (stream.Read(head) != head.Length)
            {
                error = "PCK 头部不足 0x30 字节";
                return null;
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(head);
            if (magic != Magic)
            {
                error = $"不是 PCK 文件（magic=0x{magic:x8}）";
                return null;
            }

            uint ver = BinaryPrimitives.ReadUInt32LittleEndian(head[0x04..]);
            if (ver != SupportedPackVersion)
            {
                error = $"不支持的 PCK 版本 {ver}（本实现只支持 {SupportedPackVersion}）";
                return null;
            }

            long fileBase = (long)BinaryPrimitives.ReadUInt64LittleEndian(head[0x18..]);
            long dirOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(head[0x20..]);
            long dirBytes = stream.Length - dirOffset;
            if (dirOffset <= 0 || dirBytes <= 0 || dirBytes > MaxDirBytes)
            {
                error = $"PCK 目录偏移异常 dirOffset={dirOffset} 剩余={dirBytes}";
                return null;
            }

            byte[] dir = new byte[dirBytes];
            stream.Position = dirOffset;
            stream.ReadExactly(dir);

            Dictionary<string, (long, int)> index = ParseDirectory(dir, fileBase, out error);
            if (index is null)
            {
                return null;
            }

            var archive = new PckArchive(stream, fileBase, index) { Path = pckPath };
            // 自校验：读一张已知表，确认偏移公式成立，否则明确报错而不是静默给乱码。
            byte[]? probe = archive.TryRead("localization/eng/cards.json");
            if (probe is null || probe.Length == 0 || probe[0] != (byte)'{')
            {
                error = "PCK 数据偏移自校验失败（localization/eng/cards.json 不是 JSON 起点）";
                archive.Dispose();
                return null;
            }

            return archive;
        }
        catch (Exception e)
        {
            stream?.Dispose();
            error = e.Message;
            return null;
        }
    }

    private static Dictionary<string, (long, int)> ParseDirectory(byte[] dir, long fileBase, out string? error)
    {
        error = null;
        var index = new Dictionary<string, (long, int)>(StringComparer.Ordinal);
        int p = 0;
        if (!TryReadU32(dir, ref p, out uint count))
        {
            error = "PCK 目录项计数读取失败";
            return null!;
        }

        for (uint i = 0; i < count; i++)
        {
            if (!TryReadU32(dir, ref p, out uint pathLen) || pathLen == 0 || p + pathLen > dir.Length)
            {
                error = $"PCK 目录第 {i} 项路径长度异常";
                return null!;
            }

            string name = Encoding.UTF8.GetString(dir, p, (int)pathLen).TrimEnd('\0');
            p += (int)pathLen;

            if (p + 8 + 8 + 16 + 4 > dir.Length)
            {
                error = $"PCK 目录第 {i} 项字段越界";
                return null!;
            }

            long offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(dir.AsSpan(p));
            ulong rawSize = BinaryPrimitives.ReadUInt64LittleEndian(dir.AsSpan(p + 8));
            p += 32; // offset(8) + size(8) + md5(16)
            p += 4;  // flags：数据位置不看它，见类注释

            if (rawSize > (ulong)MaxFileBytes)
            {
                continue; // 超大条目（视频等）不进索引，本地化表用不到
            }

            index[name] = (fileBase + offset, (int)rawSize);
        }

        if (index.Count == 0)
        {
            error = "PCK 目录为空";
            return null!;
        }

        return index;
    }

    private static bool TryReadU32(byte[] buf, ref int p, out uint value)
    {
        if (p + 4 > buf.Length)
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(p));
        p += 4;
        return true;
    }

    public bool Contains(string resPath) => _index.ContainsKey(resPath);

    /// <summary>读资源文件的完整字节；不存在或读失败返回 null。</summary>
    public byte[]? TryRead(string resPath)
    {
        if (_disposed || !_index.TryGetValue(resPath, out var entry) || entry.Size <= 0)
        {
            return null;
        }

        var buf = new byte[entry.Size];
        lock (_lock)
        {
            _stream.Position = entry.Offset;
            int got = 0;
            while (got < buf.Length)
            {
                int n = _stream.Read(buf, got, buf.Length - got);
                if (n <= 0)
                {
                    return null;
                }
                got += n;
            }
        }

        return buf;
    }

    /// <summary>读资源文件为 UTF-8 文本（去 BOM）；不存在或读失败返回 null。</summary>
    public string? TryReadText(string resPath)
    {
        byte[]? bytes = TryRead(resPath);
        if (bytes is null)
        {
            return null;
        }

        int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();
    }
}
