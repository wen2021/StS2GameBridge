namespace GameBridge;

/// <summary>通用本地化文本查询参数（HTTP query 与 CLI 都归一到这个结构）。</summary>
public sealed record TextQuery
{
    public List<string> Keys { get; init; } = new();
    /// <summary>显式语言；null = 用活体 LocManager 的值（读不到回落默认）。</summary>
    public string? Lang { get; init; }
    /// <summary>cards | relics | potions | powers | events | characters | card_reward_ui | all（默认 all）。</summary>
    public string Table { get; init; } = "all";
    public bool Raw { get; init; }
    /// <summary>调用方显式给的变量（覆盖模板占位符）。</summary>
    public Dictionary<string, string>? Vars { get; init; }
}

/// <summary>单条文本结果。key 不存在时 Found=false、Text=""；占位符未解析时 TextPartial=true 且 Text 是模板。</summary>
public sealed record TextLookupInfo
{
    public string Key { get; init; } = "";
    public bool Found { get; init; }
    /// <summary>命中的表名（未命中为 ""）。</summary>
    public string Table { get; init; } = "";
    public string Text { get; init; } = "";
    /// <summary>模板里没解析出来的变量名（空 = 全部解析成功）。</summary>
    public List<string> Missing { get; init; } = new();
    /// <summary>true = 文本存在但变量没凑齐（Text 是模板，含 {X:formatter}）。</summary>
    public bool TextPartial { get; init; }
}

public sealed record TextLookupResponse
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string Lang { get; init; } = "";
    /// <summary>process（活体 LocManager）| param（调用方指定）| default（回落默认）。</summary>
    public string LangSource { get; init; } = "";
    public string Source { get; init; } = "none";
    public List<TextLookupInfo> Texts { get; init; } = new();
}

/// <summary>
/// 通用本地化文本查询（GET /api/text）：按 loc key 跨表查模板，做 SmartFormat 子集替换 + BBCode 剥除。
/// 与 <see cref="CardTextService"/> 共用同一份 PCK/LocStore 缓存，区别只是"按 key 查"而不是"按卡牌模型查"，
/// 所以事件选项、遗物、药水、能力都能直接查。
/// </summary>
public sealed class LocTextService
{
    /// <summary>table=all 的查找顺序（先命中先返回）。</summary>
    public static readonly string[] AllTables =
    {
        "cards", "relics", "potions", "powers", "events", "characters", "card_reward_ui",
    };

    private const int LangProbeIntervalMs = 5000;

    private readonly LocStore _loc;
    private readonly ILocLanguageReader? _langReader;
    private readonly object _langLock = new();
    private long _lastProbeMs = long.MinValue / 2;
    private bool _liveLangOk;

    public LocTextService(LocStore loc, object? stateReader)
    {
        _loc = loc;
        _langReader = stateReader as ILocLanguageReader;
    }

    public TextLookupResponse Query(TextQuery query)
    {
        if (!_loc.Available)
        {
            return new TextLookupResponse { Ok = false, Error = _loc.Error ?? "本地化数据不可用" };
        }

        var tables = ResolveTables(query.Table, out string? tableError);
        if (tables is null)
        {
            return new TextLookupResponse { Ok = false, Error = tableError, Lang = _loc.Lang, Source = "pck" };
        }

        string langSource;
        if (!string.IsNullOrWhiteSpace(query.Lang))
        {
            string lang = query.Lang.Trim().ToLowerInvariant();
            if (!_loc.Languages.Contains(lang))
            {
                return new TextLookupResponse
                {
                    Ok = false,
                    Error = $"语言 {lang} 不在 PCK 内（可用：{string.Join('/', _loc.Languages)}）",
                    Lang = lang,
                    LangSource = "param",
                    Source = "pck",
                };
            }

            _loc.Lang = lang;
            langSource = "param";
        }
        else
        {
            langSource = ProbeLiveLang() ? "process" : "default";
        }

        if (query.Keys.Count == 0)
        {
            return new TextLookupResponse
            {
                Ok = false,
                Error = "缺少 key",
                Lang = _loc.Lang,
                LangSource = langSource,
                Source = "pck",
            };
        }

        var texts = new List<TextLookupInfo>();
        foreach (string rawKey in query.Keys)
        {
            texts.Add(Lookup(rawKey, tables, query));
        }

        return new TextLookupResponse
        {
            Ok = true,
            Lang = _loc.Lang,
            LangSource = langSource,
            Source = "pck",
            Texts = texts,
        };
    }

    /// <summary>
    /// 单键查询（observe 热路径用）：当前语言 → eng 回退，做变量替换并剥 BBCode；未命中/不可用返回 null。
    /// 角色名、奖励替代按钮名这类短文本没有调用方变量，缺变量时视同未命中（不返回半成品模板）。
    /// </summary>
    public string? Lookup(string table, string key)
    {
        if (!_loc.Available || string.IsNullOrWhiteSpace(table) || string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        if (!_loc.TryGet(table.Trim(), key.Trim(), out string template, out _))
        {
            return null;
        }

        string formatted = LocFormat.StripTags(LocFormat.Format(template, null, upgraded: false, out List<string> missing));
        return missing.Count == 0 && formatted.Length > 0 ? formatted : null;
    }

    private TextLookupInfo Lookup(string rawKey, IReadOnlyList<string> tables, TextQuery query)
    {
        string key = (rawKey ?? "").Trim();
        if (key.Length == 0)
        {
            return new TextLookupInfo { Key = "", Found = false, TextPartial = true };
        }

        if (!_loc.TryGetAny(tables, key, out string template, out string table, out _))
        {
            // 大小写兜底（loc key 是"ID 大写 + 后缀小写"的混合形态，不能整体 ToUpper）。
            if (!_loc.TryGetAnyLoose(tables, key, out template, out table, out _, out string actualKey))
            {
                return new TextLookupInfo { Key = key, Found = false, Text = "" };
            }

            key = actualKey;
        }

        string formatted = LocFormat.Format(template, query.Vars, upgraded: false, out List<string> missing);
        if (!query.Raw)
        {
            formatted = LocFormat.StripTags(formatted);
        }

        return new TextLookupInfo
        {
            Key = key,
            // 变量没凑齐就不算"拿到了可读文本"：Found=false + TextPartial=true，Text 仍给模板（不编造数值）。
            Found = missing.Count == 0,
            Table = table,
            Text = formatted,
            Missing = missing,
            TextPartial = missing.Count > 0,
        };
    }

    /// <summary>table 参数 → 实际查找表清单；非法表名返回 null（不猜测、不退化成 all）。</summary>
    private static string[]? ResolveTables(string? table, out string? error)
    {
        error = null;
        string name = string.IsNullOrWhiteSpace(table) ? "all" : table.Trim().ToLowerInvariant();
        if (name == "all")
        {
            return AllTables;
        }

        if (Array.IndexOf(AllTables, name) >= 0)
        {
            return new[] { name };
        }

        error = $"未知 table: {table}（可用：{string.Join('/', AllTables)}/all）";
        return null;
    }

    /// <summary>活体语言探测（TTL 内复用上次结果）：命中则更新 LocStore 当前语言。</summary>
    private bool ProbeLiveLang()
    {
        lock (_langLock)
        {
            long now = Environment.TickCount64;
            if (now - _lastProbeMs < LangProbeIntervalMs)
            {
                return _liveLangOk;
            }

            _lastProbeMs = now;
            string? lang = _langReader?.ReadLanguage();
            if (lang is null)
            {
                _liveLangOk = false;
                return false;
            }

            _loc.Lang = lang;
            _liveLangOk = true;
            return true;
        }
    }
}
