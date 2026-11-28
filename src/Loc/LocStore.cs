using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameBridge;

/// <summary>
/// 本地化文本存储：从游戏 PCK 按需提取单张表并常驻缓存，当前语言缺键回退 eng。
///
/// 设计取舍（docs/p0-coop-loc.md §B3 推荐方案 (a)+(b)）：
///   - 文本本体走离线 PCK：不依赖游戏是否在跑，无撕裂，可 diff 版本；
///   - 语言码走活体 LocManager（读不到就回落默认语言并在响应里标 langSource=default）；
///   - 卡牌模板按 "语言|id" 缓存，变量替换在每次请求时实时做（伤害/格挡随 buff 变化，不能缓存结果）。
/// 只读 PCK，不写游戏目录。
/// </summary>
public sealed class LocStore : IDisposable
{
    private static readonly Regex LocPath = new(@"^localization/([a-z]{3})/([a-z0-9_]+)\.json$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string FallbackLang = "eng";

    private readonly PckArchive? _pck;
    /// <summary>资源读取（res:// 路径 → 文本）；测试可替换成内存表。</summary>
    private readonly Func<string, string?>? _read;
    /// <summary>键 = "语言/表名"；值 = null 表示该表在该语言下不存在（负缓存）。</summary>
    private readonly ConcurrentDictionary<string, Dictionary<string, string>?> _tables = new(StringComparer.Ordinal);
    private readonly HashSet<string> _languages = new(StringComparer.Ordinal);

    private LocStore(PckArchive? pck, Func<string, string?>? read, IEnumerable<string> languages, string lang,
        string? error)
    {
        _pck = pck;
        _read = read;
        Lang = lang;
        Error = error;
        foreach (string item in languages)
        {
            _languages.Add(item);
        }
    }

    /// <summary>PCK 是否可用（不可用时所有查询返回 found=false，不编造文本）。</summary>
    public bool Available => _read is not null;
    public string? Error { get; private set; }
    public string PckPath => _pck?.Path ?? "";

    /// <summary>当前语言码。由调用方在语言可能变化时更新（活体读 LocManager）。</summary>
    public string Lang { get; set; }

    /// <summary>PCK 里实际存在的语种（目录扫描结果，升序）。</summary>
    public IReadOnlyList<string> Languages => _languages.OrderBy(x => x, StringComparer.Ordinal).ToList();

    /// <summary>打开 PCK 构造；PCK 缺失或格式不符时返回 Available=false 的实例（不抛）。</summary>
    public static LocStore Create(string? pckPath, string? defaultLang, out string? error)
    {
        error = null;
        string lang = NormalizeLang(defaultLang);
        PckArchive? pck = null;
        if (!string.IsNullOrWhiteSpace(pckPath))
        {
            pck = PckArchive.TryOpen(pckPath, out error);
        }
        else
        {
            error = "未找到 SlayTheSpire2.pck（可用 --pck 指定）";
        }

        if (pck is null)
        {
            return new LocStore(null, null, Array.Empty<string>(), lang, error);
        }

        var languages = new List<string>();
        foreach (string path in pck.Entries)
        {
            Match m = LocPath.Match(path);
            if (m.Success)
            {
                languages.Add(m.Groups[1].Value);
            }
        }

        var store = new LocStore(pck, pck.TryReadText, languages, lang, null);
        if (!store._languages.Contains(lang))
        {
            // 请求语言在包里不存在：回落 eng，并把原因留在 Error 上（响应仍标 langSource）。
            error = $"语言 {lang} 不在 PCK 内（可用：{string.Join('/', store._languages.OrderBy(x => x))}）";
            store.Error = error;
            if (store._languages.Contains(FallbackLang))
            {
                store.Lang = FallbackLang;
            }
        }

        return store;
    }

    /// <summary>测试用：用委托提供 localization/&lt;lang&gt;/&lt;table&gt;.json 文本，不碰 PCK。</summary>
    internal static LocStore CreateForTest(Func<string, string?> read, IEnumerable<string> languages, string lang)
        => new(null, read, languages, lang, null);

    private static string NormalizeLang(string? lang)
        => string.IsNullOrWhiteSpace(lang) ? "zhs" : lang.Trim().ToLowerInvariant();

    // ---- 表级查询 -----------------------------------------------------------

    /// <summary>按当前语言 → eng 的顺序查键。命中回退英文时 out 参数指出实际语种。</summary>
    public bool TryGet(string table, string key, out string text, out string hitLang)
    {
        text = "";
        hitLang = "";
        if (_read is null)
        {
            return false;
        }

        string lang = NormalizeLang(Lang);
        if (TryGetInLang(lang, table, key, ref text))
        {
            hitLang = lang;
            return true;
        }

        if (lang != FallbackLang && TryGetInLang(FallbackLang, table, key, ref text))
        {
            hitLang = FallbackLang;
            return true;
        }

        return false;
    }

    private bool TryGetInLang(string lang, string table, string key, ref string text)
    {
        Dictionary<string, string>? t = GetTable(lang, table);
        if (t is null || !t.TryGetValue(key, out string? value) || value.Length == 0)
        {
            return false;
        }

        text = value;
        return true;
    }

    /// <summary>
    /// 跨表查键（按给定顺序逐表尝试，同一张表仍走"当前语言 → eng"回退）。
    /// 命中时 out 出实际表名与实际语种；未命中返回 false。
    /// </summary>
    public bool TryGetAny(IReadOnlyList<string> tables, string key, out string text, out string table, out string hitLang)
    {
        text = "";
        table = "";
        hitLang = "";
        foreach (string candidate in tables)
        {
            if (TryGet(candidate, key, out text, out hitLang))
            {
                table = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 大小写不敏感的跨表查找：只在精确命中全部落空后使用（线性扫表，别放热路径）。
    /// 命中时 out 出表里真实键名（loc key 是"ID 大写 + 后缀小写"的混合形态，整体 ToUpper 查不到）。
    /// </summary>
    public bool TryGetAnyLoose(IReadOnlyList<string> tables, string key, out string text, out string table,
        out string hitLang, out string actualKey)
    {
        text = "";
        table = "";
        hitLang = "";
        actualKey = "";
        foreach (string candidate in tables)
        {
            foreach (string lang in new[] { Lang, FallbackLang })
            {
                Dictionary<string, string>? t = GetTable(lang, candidate);
                if (t is null)
                {
                    continue;
                }

                foreach (KeyValuePair<string, string> kv in t)
                {
                    if (kv.Value.Length > 0 && kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                    {
                        text = kv.Value;
                        table = candidate;
                        hitLang = lang;
                        actualKey = kv.Key;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>懒加载一张表并缓存（含负缓存）。表缺失/解析失败返回 null。</summary>
    public Dictionary<string, string>? GetTable(string lang, string table)
    {
        string cacheKey = lang + "/" + table;
        if (_tables.TryGetValue(cacheKey, out Dictionary<string, string>? cached))
        {
            return cached;
        }

        Dictionary<string, string>? loaded = null;
        string? json = _read?.Invoke($"localization/{lang}/{table}.json");
        if (json is not null)
        {
            try
            {
                loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            }
            catch (JsonException)
            {
                loaded = null;
            }
        }

        _tables[cacheKey] = loaded;
        return loaded;
    }

    // ---- 卡牌文本 -----------------------------------------------------------

    /// <summary>
    /// 组装一张牌的 title/description。id 不区分大小写（内部先原样再转大写）。
    /// <paramref name="vars"/> 来自卡牌实例（可空）；缺失的占位符会记入 missing。
    /// </summary>
    public CardTextInfo GetCardText(string id, bool upgraded, IReadOnlyDictionary<string, string>? vars, bool stripTags)
    {
        string raw = (id ?? "").Trim();
        if (raw.Length == 0)
        {
            return new CardTextInfo { Id = "", Found = false, TextPartial = true };
        }

        (string canonical, string title, string desc) = ResolveCardTemplate(raw);
        var info = new CardTextInfo
        {
            Id = canonical,
            Found = title.Length > 0 || desc.Length > 0,
            Title = title,
            TitleKey = canonical.Length > 0 ? canonical + ".title" : "",
            DescriptionKey = canonical.Length > 0 ? canonical + ".description" : "",
            DescriptionTemplate = desc,
        };

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (vars is not null)
        {
            foreach (var kv in vars)
            {
                merged[kv.Key] = kv.Value;
            }
        }

        if (upgraded)
        {
            merged["IfUpgraded"] = "true";
        }

        string formatted = LocFormat.Format(desc, merged, upgraded, out List<string> missing);
        if (stripTags)
        {
            formatted = LocFormat.StripTags(formatted);
        }

        return info with
        {
            Description = formatted,
            Variables = merged,
            Missing = missing,
            TextPartial = missing.Count > 0 || title.Length == 0 || desc.Length == 0
        };
    }

    /// <summary>查 title/description 模板：先按原样，再按大写；两者都缺返回空。</summary>
    private (string Canonical, string Title, string Desc) ResolveCardTemplate(string id)
    {
        foreach (string candidate in new[] { id, id.ToUpperInvariant() })
        {
            if (TryGet("cards", candidate + ".title", out string title, out _))
            {
                TryGet("cards", candidate + ".description", out string desc, out _);
                return (candidate, title, desc);
            }
        }

        foreach (string candidate in new[] { id, id.ToUpperInvariant() })
        {
            if (TryGet("cards", candidate + ".description", out string desc, out _))
            {
                return (candidate, "", desc);
            }
        }

        return (id.ToUpperInvariant(), "", "");
    }

    public void Dispose()
    {
        _pck?.Dispose();
        _tables.Clear();
    }
}
