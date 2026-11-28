using GameBridge.StateReading;

namespace GameBridge;

/// <summary>
/// 本地化相关的只读读取：活体语言码 + 卡牌实例的动态变量。
/// 文本本体不从这里读（在 PCK 里，见 <see cref="LocStore"/>）；这里只补"实例相关"的部分。
/// </summary>
public sealed partial class ClrmdStateReader : ILocLanguageReader, ICardTextSourceReader
{
    private const string LocManagerType = "MegaCrit.Sts2.Core.Localization.LocManager";

    /// <summary>
    /// 读游戏当前语言码（eng/zhs/...）。读不到返回 null——调用方据此标记 langSource=default，
    /// 不要拿默认语言冒充活体值。
    /// </summary>
    public string? ReadLanguage()
    {
        if (_disposed)
        {
            return null;
        }

        try
        {
            EnsureAttached();
        }
        catch
        {
            return null;
        }

        try
        {
            ClrReadHelper h = _helper!;
            ulong mgr = h.ReadStaticObj(LocManagerType, "<Instance>k__BackingField").Address;
            if (mgr == 0)
            {
                return null;
            }

            string? lang = h.ReadStr(mgr, "<Language>k__BackingField");
            return string.IsNullOrWhiteSpace(lang) ? null : lang.Trim().ToLowerInvariant();
        }
        catch
        {
            DisposeAttach();
            return null;
        }
    }

    /// <summary>
    /// 读卡牌实例的文本来源：模型 id、是否升级、DynamicVar 变量（取预览值=当前生效值）。
    /// 变量读不到时 Vars 为 null（调用方回落到模板 + missing 清单，不编造数值）。
    /// </summary>
    public (string Id, bool Upgraded, Dictionary<string, string>? Vars) ReadCardTextSource(ulong cardAddr)
    {
        if (cardAddr == 0 || _disposed)
        {
            return ("", false, null);
        }

        try
        {
            EnsureAttached();
        }
        catch
        {
            return ("", false, null);
        }

        try
        {
            ClrReadHelper h = _helper!;
            string id = ReadModelEntry(cardAddr);
            bool upgraded = h.ReadInt(cardAddr, "_currentUpgradeLevel") > 0;

            ulong dv = h.ReadAddr(cardAddr, "_dynamicVars");
            ulong vars = dv == 0 ? 0 : h.ReadAddr(dv, "_vars");
            if (vars == 0)
            {
                return (id, upgraded, null);
            }

            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach ((string key, ulong addr) in h.DumpDict(vars))
            {
                if (addr == 0 || key.Length == 0)
                {
                    continue;
                }

                decimal preview = h.ReadDecimal(addr, "_previewValue");
                decimal baseValue = h.ReadDecimal(addr, "_baseValue");
                decimal value = preview != 0m || baseValue == 0m ? preview : baseValue;
                result[key] = value.ToString("0.##");
            }

            return (id, upgraded, result);
        }
        catch
        {
            DisposeAttach();
            return ("", false, null);
        }
    }
}
