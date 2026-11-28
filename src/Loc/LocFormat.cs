using System.Text;
using System.Text.RegularExpressions;

namespace GameBridge;

/// <summary>
/// 本地化模板的离线格式化子集（对应游戏侧 SmartFormat.NET 3.3.0 + 9 个自定义 formatter，
/// 见 docs/p0-coop-loc.md §B3）。桥不能调用游戏方法，只能自实现：
///   {Var}                      → 变量值
///   {Var:diff()}               → 值（染色在剥 BBCode 时丢弃，只留可读字符）
///   {Var:energyIcons()}        → "N点能量"（游戏是图标，这里降级为可读文本）
///   {Var:starIcons()}          → "N点星能"
///   {Var:show:升级值|未升级值}  → 按 upgraded 选一支，可嵌套占位符，可只有一支
///   {Var:abs} / {Var:n}        → 值
/// 未知 formatter：能取到值就给值，取不到保留原占位符并记入 missing（fail-closed，不编造）。
/// </summary>
public static class LocFormat
{
    private const int MaxDepth = 4;

    private static readonly Regex BbCodeTag = new(@"\[/?(?:[a-zA-Z][a-zA-Z0-9_]*(?:=[^\[\]]*)?)\]",
        RegexOptions.Compiled);

    /// <summary>
    /// 格式化模板。<paramref name="vars"/> 提供变量值（已转字符串）；
    /// <paramref name="upgraded"/> 决定 show 分支；未解析占位符写入 <paramref name="missing"/>。
    /// </summary>
    public static string Format(string template, IReadOnlyDictionary<string, string>? vars, bool upgraded,
        out List<string> missing)
    {
        var miss = new List<string>();
        string text = Expand(template, vars, upgraded, miss, 0);
        missing = miss;
        return text;
    }

    private static string Expand(string template, IReadOnlyDictionary<string, string>? vars, bool upgraded,
        List<string> missing, int depth)
    {
        if (string.IsNullOrEmpty(template) || depth > MaxDepth)
        {
            return template;
        }

        var sb = new StringBuilder(template.Length + 16);
        int i = 0;
        while (i < template.Length)
        {
            char c = template[i];
            if (c == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    sb.Append('{');
                    i += 2;
                    continue;
                }

                int close = FindMatchingBrace(template, i);
                if (close < 0)
                {
                    // 括号不配平：原样保留，不猜。
                    sb.Append(template.AsSpan(i));
                    break;
                }

                string inner = template[(i + 1)..close];
                sb.Append(Evaluate(inner, vars, upgraded, missing, depth));
                i = close + 1;
                continue;
            }

            if (c == '}' && i + 1 < template.Length && template[i + 1] == '}')
            {
                sb.Append('}');
                i += 2;
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    /// <summary>找与 template[open] 处 '{' 配对的 '}'，跳过 {{ }} 转义与嵌套占位符。</summary>
    private static int FindMatchingBrace(string template, int open)
    {
        int level = 0;
        for (int i = open; i < template.Length; i++)
        {
            char c = template[i];
            if (c == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{' && level == 0)
                {
                    i++; // {{ 转义，整体跳过
                    continue;
                }

                level++;
            }
            else if (c == '}')
            {
                level--;
                if (level == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    /// <summary>求值单个占位符（inner 不含外层花括号）。</summary>
    private static string Evaluate(string inner, IReadOnlyDictionary<string, string>? vars, bool upgraded,
        List<string> missing, int depth)
    {
        if (inner.Length == 0)
        {
            return "";
        }

        // 拆 name / formatter / args。
        int colon = inner.IndexOf(':');
        string name = colon < 0 ? inner : inner[..colon];
        string rest = colon < 0 ? "" : inner[(colon + 1)..];
        string formatter = "";
        string args = "";
        if (rest.Length > 0)
        {
            int paren = rest.IndexOf('(');
            if (paren >= 0)
            {
                formatter = rest[..paren];
                int closeParen = rest.LastIndexOf(')');
                args = closeParen > paren ? rest[(paren + 1)..closeParen] : rest[(paren + 1)..];
            }
            else
            {
                int secondColon = rest.IndexOf(':');
                if (secondColon >= 0)
                {
                    formatter = rest[..secondColon];
                    args = rest[(secondColon + 1)..];
                }
                else
                {
                    formatter = rest;
                }
            }
        }

        string? value = ResolveVar(name, vars, upgraded);

        switch (formatter)
        {
            case "show":
            {
                // ShowIfUpgradedFormatter：参数形如 "升级值|未升级值"，可只给一支。
                string[] parts = args.Split('|');
                string branch = upgraded
                    ? (parts.Length > 0 ? parts[0] : "")
                    : (parts.Length > 1 ? parts[1] : "");
                return Expand(branch, vars, upgraded, missing, depth + 1);
            }

            case "diff":
            case "inverseDiff":
            case "abs":
            case "n":
            case "":
                break;

            case "energyIcons":
                return value is null ? RecordMissing(inner, missing) : $"{value}点能量";

            case "starIcons":
                return value is null ? RecordMissing(inner, missing) : $"{value}点星能";

            case "percentMore":
            case "percentLess":
                return value is null ? RecordMissing(inner, missing) : $"{value}%";

            case "plural":
            case "cond":
            case "choose":
                return PickBranch(args, value, formatter) ?? RecordMissing(inner, missing);

            default:
                // 未知 formatter：有值就给值，没值保留占位符并记 missing。
                if (value is not null)
                {
                    return value;
                }

                return RecordMissing(inner, missing);
        }

        if (value is null)
        {
            return RecordMissing(inner, missing);
        }

        if (formatter == "abs" && decimal.TryParse(value, out decimal dec))
        {
            return Math.Abs(dec).ToString("0.##");
        }

        return value;
    }

    private static string RecordMissing(string inner, List<string> missing)
    {
        // 只记变量名（去掉 :formatter / :formatter(...)），调用方看到的就是变量字典的键。
        int cut = inner.IndexOfAny(new[] { ':', '(' });
        string name = cut > 0 ? inner[..cut] : inner;
        if (!missing.Contains(name))
        {
            missing.Add(name);
        }

        return "{" + inner + "}";
    }

    private static string? ResolveVar(string name, IReadOnlyDictionary<string, string>? vars, bool upgraded)
    {
        if (vars is not null && vars.TryGetValue(name, out string? v))
        {
            return v;
        }

        // 游戏内置变量：卡牌描述里的 IfUpgraded 由 CardModel 注入，singleStarIcon 是图标常量。
        return name switch
        {
            "IfUpgraded" => upgraded ? "true" : "false",
            "singleStarIcon" => "★",
            "singleEnergyIcon" => "⚡",
            _ => null,
        };
    }

    private static string? PickBranch(string args, string? value, string formatter)
    {
        if (args.Length == 0)
        {
            return null;
        }

        string[] parts = args.Split('|');
        if (formatter == "plural")
        {
            // plural:单数|复数（中文同形，英文靠这个区分）
            if (value is null || !decimal.TryParse(value, out decimal n))
            {
                return parts[0];
            }

            return n == 1m ? parts[0] : parts.Length > 1 ? parts[1] : parts[0];
        }

        // cond / choose：0|1|其余
        if (value is null || !decimal.TryParse(value, out decimal num))
        {
            return parts[0];
        }

        int idx = num switch
        {
            0m => 0,
            1m => 1,
            _ => 2,
        };
        return idx < parts.Length ? parts[idx] : parts[^1];
    }

    /// <summary>
    /// 剥掉 BBCode 标签与游戏自定义图标标记，返回纯文本。
    /// [lb]/[rb] 是方括号转义（见 zhs/cards.json 的 UNSEEN.monsterName），必须还原成 [ ]。
    /// </summary>
    public static string StripTags(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('[') < 0)
        {
            return text;
        }

        string s = text.Replace("[lb]", "[").Replace("[rb]", "]");
        return BbCodeTag.Replace(s, "");
    }
}
