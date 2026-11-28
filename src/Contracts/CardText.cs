namespace GameBridge;

/// <summary>
/// 卡牌本地化文本（离线 PCK 提取 + 变量替换）。
/// 契约见 docs/bridge-state-api.md §23；`description` 是给人/LLM 读的可读文本，
/// `descriptionTemplate` 是未替换变量、未剥 BBCode 的原始模板。
/// </summary>
public sealed record CardTextInfo
{
    /// <summary>查询用的模型 id（ModelId.Entry，如 STRIKE_IRONCLAD）；规范化后的大写形式。</summary>
    public string Id { get; init; } = "";
    /// <summary>是否在本地化表里找到这张牌。</summary>
    public bool Found { get; init; }
    public string Title { get; init; } = "";
    /// <summary>标题的本地化键（cards 表 + "&lt;ID&gt;.title"）；未找到时为空。</summary>
    public string TitleKey { get; init; } = "";
    public string DescriptionKey { get; init; } = "";
    /// <summary>原始模板（变量未替换、BBCode 未剥）：出问题时可自证。</summary>
    public string DescriptionTemplate { get; init; } = "";
    /// <summary>可读描述：变量已替换，BBCode 已剥（stripTags=false 时保留标签）。</summary>
    public string Description { get; init; } = "";
    /// <summary>本次替换用到的变量值（含从卡牌实例读到的 Damage/Block 等）。</summary>
    public Dictionary<string, string> Variables { get; init; } = new();
    /// <summary>未能解析的占位符（原文形如 "Damage:diff()"）；非空即 textPartial=true。</summary>
    public List<string> Missing { get; init; } = new();
    /// <summary>文本不完整（缺占位符变量，或缺 title/description 之一）。</summary>
    public bool TextPartial { get; init; }
}

/// <summary>GET /api/card-text 的响应。</summary>
public sealed record CardTextResponse
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    /// <summary>实际使用的语言码（eng/zhs/...）。</summary>
    public string Lang { get; init; } = "";
    /// <summary>语种来源：process（活体 LocManager）| param（请求指定）| default（读不到，回落默认）。</summary>
    public string LangSource { get; init; } = "default";
    public bool Upgraded { get; init; }
    /// <summary>文本数据来源：pck（离线提取）| none。</summary>
    public string Source { get; init; } = "none";
    public List<CardTextInfo> Texts { get; init; } = new();
}

/// <summary>活体语言码读取能力（ClrmdStateReader 实现；测试假读器可不实现）。</summary>
public interface ILocLanguageReader
{
    /// <summary>读游戏当前语言码；读不到返回 null（禁止返回猜测值）。</summary>
    string? ReadLanguage();
}

/// <summary>卡牌实例文本来源读取能力（id + 升级标记 + DynamicVar 变量）。</summary>
public interface ICardTextSourceReader
{
    /// <summary>读卡牌实例的 id、升级状态与动态变量；读不到时 Id 为空、Vars 为 null。</summary>
    (string Id, bool Upgraded, Dictionary<string, string>? Vars) ReadCardTextSource(ulong cardAddr);
}
