namespace GameBridge;

/// <summary>卡牌文本查询参数（HTTP query 与 CLI 参数都归一到这个结构）。</summary>
public sealed record CardTextQuery
{
    public List<string> Ids { get; init; } = new();
    public List<ulong> Uids { get; init; } = new();
    /// <summary>显式语言；null = 用活体 LocManager 的值（读不到回落默认）。</summary>
    public string? Lang { get; init; }
    public bool Upgraded { get; init; }
    /// <summary>true = 不剥 BBCode、不做图标降级，返回接近原文的文本。</summary>
    public bool Raw { get; init; }
    /// <summary>调用方显式给的变量（覆盖实例读到值）。</summary>
    public Dictionary<string, string>? Vars { get; init; }
}

/// <summary>
/// 卡牌 title/description 查询服务：离线 PCK 文本 + 活体实例变量，进程内缓存表。
/// 这是"按需查"的入口——高频快照（/api/observe）不背文本，避免每轮循环都搬运大段字符串。
/// </summary>
public sealed class CardTextService
{
    private const int LangProbeIntervalMs = 5000;

    private readonly LocStore _loc;
    private readonly ICardTextSourceReader? _source;
    private readonly ILocLanguageReader? _langReader;
    private readonly object _langLock = new();
    private long _lastProbeMs = long.MinValue / 2;
    private bool _liveLangOk;

    public CardTextService(LocStore loc, object? stateReader)
    {
        _loc = loc;
        _source = stateReader as ICardTextSourceReader;
        _langReader = stateReader as ILocLanguageReader;
    }

    public CardTextResponse Query(CardTextQuery query)
    {
        if (!_loc.Available)
        {
            return new CardTextResponse
            {
                Ok = false,
                Error = _loc.Error ?? "本地化数据不可用",
                Source = "none",
            };
        }

        string langSource;
        if (!string.IsNullOrWhiteSpace(query.Lang))
        {
            string lang = query.Lang.Trim().ToLowerInvariant();
            if (!_loc.Languages.Contains(lang))
            {
                return new CardTextResponse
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

        if (query.Ids.Count == 0 && query.Uids.Count == 0)
        {
            return new CardTextResponse
            {
                Ok = false,
                Error = "缺少 id 或 uid",
                Lang = _loc.Lang,
                LangSource = langSource,
                Source = "pck",
            };
        }

        bool strip = !query.Raw;
        var texts = new List<CardTextInfo>();
        foreach (string id in query.Ids)
        {
            texts.Add(_loc.GetCardText(id, query.Upgraded, query.Vars, strip));
        }

        string? instanceError = null;
        if (query.Uids.Count > 0)
        {
            if (_source is null)
            {
                instanceError = "当前读器不支持卡牌实例读取（uid 模式不可用）";
                // 仍按 uid 数量给占位结果：texts 与请求的 id/uid 顺序一一对应，调用方才对得上。
                foreach (ulong _ in query.Uids)
                {
                    texts.Add(new CardTextInfo { Id = "", Found = false, TextPartial = true });
                }
            }
            else
            {
                foreach (ulong uid in query.Uids)
                {
                    (string id, bool upgraded, Dictionary<string, string>? vars) = _source.ReadCardTextSource(uid);
                    if (id.Length == 0)
                    {
                        instanceError = $"uid 0x{uid:x} 读不到卡牌模型（地址失效或不是卡牌对象）";
                        texts.Add(new CardTextInfo { Id = "", Found = false, TextPartial = true });
                        continue;
                    }

                    texts.Add(_loc.GetCardText(id, upgraded, MergeVars(vars, query.Vars), strip));
                }
            }
        }

        return new CardTextResponse
        {
            Ok = true,
            Error = instanceError,
            Lang = _loc.Lang,
            LangSource = langSource,
            Source = "pck",
            Upgraded = query.Upgraded,
            Texts = texts,
        };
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

    /// <summary>实例变量打底，手工 vars 覆盖（调用方显式给的值优先）。</summary>
    private static Dictionary<string, string>? MergeVars(Dictionary<string, string>? instance,
        Dictionary<string, string>? manual)
    {
        if (instance is null && manual is null)
        {
            return null;
        }

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (instance is not null)
        {
            foreach (var kv in instance)
            {
                merged[kv.Key] = kv.Value;
            }
        }

        if (manual is not null)
        {
            foreach (var kv in manual)
            {
                merged[kv.Key] = kv.Value;
            }
        }

        return merged;
    }

    /// <summary>解析 vars=Damage:12,Block:5（也接受 = 分隔）；格式不合法返回 null。</summary>
    public static Dictionary<string, string>? ParseVarSpec(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int sep = pair.IndexOf(':');
            if (sep < 0)
            {
                sep = pair.IndexOf('=');
            }

            if (sep <= 0 || sep + 1 >= pair.Length)
            {
                return null;
            }

            result[pair[..sep].Trim()] = pair[(sep + 1)..].Trim();
        }

        return result.Count == 0 ? null : result;
    }

    /// <summary>托管地址解析：支持十进制与 0x 前缀十六进制。</summary>
    public static bool TryParseUid(string text, out ulong addr)
    {
        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, null, out addr);
        }

        return ulong.TryParse(s, out addr);
    }
}
