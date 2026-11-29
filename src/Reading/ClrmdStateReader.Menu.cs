using GameBridge.StateReading;

namespace GameBridge;

/// <summary>
/// 主菜单族读取（screen=menu / menu.submenu / menu.patch_notes / menu.modal / menu.character_select）。
/// 字段来源（v0.114 full-decomp）：
///   NMainMenu.&lt;SubmenuStack&gt;k__BackingField → NSubmenuStack._submenus（Stack&lt;NSubmenu&gt;，栈顶 = _array[_size-1]）；
///   NMainMenu.&lt;PatchNotesScreen&gt;k__BackingField.&lt;IsOpen&gt; 覆盖一切；
///   NMainMenu._readRunSaveResult != null ⇔ SaveManager.HasRunSave（RefreshButtons 据此切换按钮可见性，NMainMenu.cs L603-627）；
///   NSingleplayerSubmenu._standardButton/_dailyButton/_dreadButton/_blitzButton/_customButton；
///   NCharacterSelectScreen._charButtonContainer（子节点顺序 = 建按钮顺序）+ _selectedButton/_embarkButton/_backButton，
///     按钮本体用一次堆枚举按 NativePtr 反查（结果按屏实例缓存，见 <see cref="CharButtonHandles"/>）。
/// 全程只读；坐标为客户区像素，读不到就给 null（不猜）。
/// </summary>
public sealed partial class ClrmdStateReader
{
    private const string CharSelectButtonType =
        "MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectButton";

    /// <summary>角色按钮 nativePtr → 托管地址；按角色选择屏实例缓存（换屏/重开必换实例）。</summary>
    private ulong _charButtonsScreen;
    private Dictionary<ulong, ulong> _charButtons = new();
    /// <summary>上次整堆扫描时间：空结果也做短缓存，避免每次 observe 都扫两遍全堆。</summary>
    private DateTime _charButtonsProbedUtc;

    private RunSnapshot ReadMenuScreen(ulong menu)
    {
        ClrReadHelper h = _helper!;

        // modal 盖住一切（含主菜单），与局内判别树同优先级。
        ulong modalContainer = h.ReadStaticObj(NModalContainerType, "<Instance>k__BackingField").Address;
        ulong modal = modalContainer != 0 ? h.ReadAddr(modalContainer, "<OpenModal>k__BackingField") : 0;
        if (modal != 0)
        {
            return Basic("menu.modal", "NMainMenu", ShortTypeName(h.TypeOf(modal)))
                   with { Menu = ReadMenuPayload(menu, 0, "", 0, false, modal) };
        }

        ulong patchNotes = h.ReadAddr(menu, "<PatchNotesScreen>k__BackingField");
        if (patchNotes != 0 && h.ReadBool(patchNotes, "<IsOpen>k__BackingField"))
        {
            return Basic("menu.patch_notes", "NMainMenu", null)
                   with { Menu = ReadMenuPayload(menu, 0, "", patchNotes, true, 0) };
        }

        ulong submenuStack = h.ReadAddr(menu, "<SubmenuStack>k__BackingField");
        ulong top = SubmenuTop(submenuStack, out bool stackReadable);
        // 读不到栈就不能断言"在主菜单本体"——否则会拿主菜单按钮去点子菜单里的东西。
        if (!stackReadable)
            return Basic("menu.unknown", "NMainMenu", ShortTypeName(h.TypeOf(submenuStack)));
        string topType = ShortTypeName(h.TypeOf(top));
        if (top != 0 && topType == "NCharacterSelectScreen")
        {
            return Basic("menu.character_select", "NMainMenu", topType)
                   with { Menu = ReadMenuPayload(menu, top, topType, 0, false, 0) };
        }

        if (top != 0)
            return Basic("menu.submenu", "NMainMenu", topType)
                   with { Menu = ReadMenuPayload(menu, top, topType, 0, false, 0) };

        return Basic("menu", "NMainMenu", null)
               with { Menu = ReadMenuPayload(menu, 0, "", 0, false, 0) };
    }

    /// <summary>
    /// NSubmenuStack._submenus 是 Stack&lt;NSubmenu&gt;（NSubmenuStack.cs L84）：
    /// .NET BCL 标准布局 _array(T[]) + _size，栈顶 = _array[_size-1]。
    /// 注意 _array/_size 在 Stack 对象上，不在 NSubmenuStack 上。
    /// </summary>
    private ulong SubmenuTop(ulong stack, out bool readable)
    {
        readable = false;
        if (stack == 0)
            return 0;
        ClrReadHelper h = _helper!;
        ulong submenus = h.ReadAddr(stack, "_submenus");
        if (submenus == 0)
            return 0;
        readable = true; // 读到 Stack 对象即为可信：空栈 = 主菜单本体
        int size = h.ReadInt(submenus, "_size");
        if (size <= 0 || size > 4096)
            return 0;
        List<ulong> items = h.ReadObjectArrayAddrs(h.ReadAddr(submenus, "_array"));
        return size <= items.Count ? items[size - 1] : 0;
    }

    private MenuPayload ReadMenuPayload(
        ulong menu, ulong top, string topType, ulong patchNotes, bool patchNotesOpen, ulong modal)
    {
        ClrReadHelper h = _helper!;
        var buttons = new List<MenuButtonInfo>();
        var characters = new List<MenuCharacterInfo>();
        string layer;
        string? selectedCharacter = null;
        bool canConfirm = false;
        int ascension = 0;
        (bool ContainerNative, int Handles, int Children, bool Unreadable) charDiag = default;

        if (patchNotesOpen)
        {
            layer = "patch_notes";
            AddMenuButton(buttons, h, "patch_notes_back", "closePatchNotes", patchNotes, "_backButton");
        }
        else if (modal != 0)
        {
            layer = "modal";
            // 通用垂直弹窗（确认/取消）：NAbandonRunConfirmPopup 等都用 NVerticalPopup。
            ModalPayload popup = ReadModalPayload(modal);
            if (popup.Yes is not null)
                buttons.Add(new MenuButtonInfo { Id = "modal_yes", Label = "yes", Screen = popup.Yes });
            if (popup.No is not null)
                buttons.Add(new MenuButtonInfo { Id = "modal_no", Label = "no", Screen = popup.No });
        }
        else if (top != 0)
        {
            switch (topType)
            {
                case "NCharacterSelectScreen":
                    layer = "character_select";
                    var cs = ReadCharacterSelect(top, buttons);
                    characters = cs.Characters;
                    selectedCharacter = cs.Selected;
                    canConfirm = cs.CanConfirm;
                    charDiag = (cs.ContainerNative, cs.Handles, cs.Children, cs.Unreadable);
                    ulong lobby = h.ReadAddr(top, "_lobby");
                    ascension = lobby != 0 ? h.ReadInt(lobby, "<Ascension>k__BackingField") : 0;
                    break;
                case "NSingleplayerSubmenu":
                    layer = "singleplayer";
                    AddMenuButton(buttons, h, "standard", "STANDARD", h.ReadAddr(top, "_standardButton"));
                    AddMenuButton(buttons, h, "daily", "DAILY", h.ReadAddr(top, "_dailyButton"));
                    // Dread 的可见性与启用同步（NSingleplayerSubmenu.cs L211-212）
                    AddMenuButton(buttons, h, "dread", "DREAD", h.ReadAddr(top, "_dreadButton"), mirrorVisibleToEnabled: true);
                    AddMenuButton(buttons, h, "blitz", "BLITZ", h.ReadAddr(top, "_blitzButton"));
                    AddMenuButton(buttons, h, "custom", "CUSTOM", h.ReadAddr(top, "_customButton"));
                    break;
                default:
                    // 其它子菜单（设置/多人/图鉴/时间线…）：只保证能给"返回"。
                    layer = "other";
                    break;
            }

            if (layer != "character_select")
                AddMenuButton(buttons, h, "back", "back", h.ReadAddr(top, "_backButton"));
        }
        else
        {
            layer = "main";
            // RefreshButtons：有存档 → continue + abandon 可见、singleplayer 隐藏；否则相反。
            bool hasSave = h.ReadAddr(menu, "_readRunSaveResult") != 0;
            AddMenuButton(buttons, h, "continue", "continue", h.ReadAddr(menu, "_continueButton"), visible: hasSave);
            AddMenuButton(buttons, h, "abandon", "abandon", h.ReadAddr(menu, "_abandonRunButton"), visible: hasSave);
            AddMenuButton(buttons, h, "singleplayer", "singleplayer", h.ReadAddr(menu, "_singleplayerButton"), visible: !hasSave);
            AddMenuButton(buttons, h, "multiplayer", "multiplayer", h.ReadAddr(menu, "_multiplayerButton"));
            AddMenuButton(buttons, h, "settings", "settings", h.ReadAddr(menu, "_settingsButton"));

            return new MenuPayload
            {
                Layer = layer,
                PatchNotesOpen = false,
                HasSavedRun = hasSave,
                Buttons = buttons,
            };
        }

        return new MenuPayload
        {
            Layer = layer,
            LayerType = topType.Length == 0 ? null : topType,
            PatchNotesOpen = patchNotesOpen,
            Characters = characters,
            SelectedCharacter = selectedCharacter,
            CanConfirm = canConfirm,
            Ascension = ascension,
            Buttons = buttons,
            CharacterContainerNative = charDiag.ContainerNative,
            CharacterButtonHandles = charDiag.Handles,
            CharacterContainerChildren = charDiag.Children,
            CharactersUnreadable = charDiag.Unreadable,
        };
    }

    /// <summary>角色选择屏：角色按钮（容器子节点顺序）+ 已选 + Embark/返回 + 诊断。</summary>
    private (List<MenuCharacterInfo> Characters, string? Selected, bool CanConfirm,
        bool ContainerNative, int Handles, int Children, bool Unreadable) ReadCharacterSelect(
        ulong screen, List<MenuButtonInfo> buttons)
    {
        ClrReadHelper h = _helper!;
        var characters = new List<MenuCharacterInfo>();
        string? selected = null;

        Dictionary<ulong, ulong> byNative = CharButtonHandles(screen);
        ulong container = h.ReadAddr(screen, "_charButtonContainer");
        ulong containerNative = container != 0 ? NativeUi.NativePtr(h, container) : 0;
        ulong selectedNative = NativeUi.NativePtr(h, h.ReadAddr(screen, "_selectedButton"));

        // InitCharacterButtons 逐个 AddChild 到 _charButtonContainer：原生子节点顺序 = 界面顺序。
        List<ulong> children = containerNative != 0 && _readNative is not null
            ? NativeUi.Children(containerNative, _readNative, 16)
            : new List<ulong>();

        int index = 0;
        foreach (ulong child in children)
        {
            // 容器里除了角色按钮还可能挂装饰节点：只认堆里搜到的 NCharacterSelectButton。
            if (!byNative.TryGetValue(child, out ulong managed))
                continue;
            characters.Add(ReadCharacterButton(managed, child, index++, selectedNative, ref selected));
        }

        // 兜底一：堆里找到按钮、但原生容器读不到（未挂树/父指针不一致）时，按屏幕位置排序填充，
        // 保证 index 在多次读取间稳定（按钮是一次性创建的，位置不会变）。
        if (characters.Count == 0 && byNative.Count > 0)
        {
            var fallback = byNative
                .Select(kv => new { Native = kv.Key, Managed = kv.Value, Screen = TryNativeCenterOfNative(kv.Key) })
                .OrderBy(x => x.Screen is null ? 1 : 0)
                .ThenBy(x => x.Screen?.Y ?? 0)
                .ThenBy(x => x.Screen?.X ?? 0)
                .ToList();
            foreach (var b in fallback)
                characters.Add(ReadCharacterButton(b.Managed, b.Native, index++, selectedNative, ref selected));
        }

        // 兜底二：托管实例一个都搜不到（characterButtonHandles==0）时，不再依赖托管映射，
        // 直接按 _charButtonContainer 的原生子节点生成 char:0..N。选中态仍可靠——_selectedButton
        // 是屏对象字段，原生指针可直接比对；角色名读不到就用 char<i>（节点名是场景根名，通常不含角色 id）。
        if (characters.Count == 0 && children.Count > 0 && _readNative is not null)
        {
            foreach (ulong child in children)
            {
                string label = NativeCharacterLabel(NativePositions.ReadNodeName(child, _readNative), index);
                bool isSelected = selectedNative != 0 && child == selectedNative;
                if (isSelected)
                    selected = label;
                characters.Add(new MenuCharacterInfo
                {
                    Index = index++,
                    Id = label,
                    Locked = false,
                    Selected = isSelected,
                    Random = false,
                    Screen = TryNativeCenterOfNative(child),
                });
            }
        }

        bool unreadable = characters.Count == 0 && children.Count > 0;

        ulong embark = h.ReadAddr(screen, "_embarkButton");
        bool canConfirm = embark != 0 && h.ReadBool(embark, "_isEnabled");
        AddMenuButton(buttons, h, "confirm", "embark", embark);
        AddMenuButton(buttons, h, "back", "back", h.ReadAddr(screen, "_backButton"));
        return (characters, selected, canConfirm, containerNative != 0, byNative.Count, children.Count, unreadable);
    }

    private MenuCharacterInfo ReadCharacterButton(ulong managed, ulong native, int index,
        ulong selectedNative, ref string? selected)
    {
        ClrReadHelper h = _helper!;
        string id = ReadModelEntry(h.ReadAddr(managed, "_character"));
        bool isSelected = selectedNative != 0 && native == selectedNative;
        if (isSelected)
            selected = id;
        return new MenuCharacterInfo
        {
            Index = index,
            Id = id,
            Locked = h.ReadBool(managed, "_isLocked"),
            Selected = isSelected,
            Random = h.ReadBool(managed, "<IsRandom>k__BackingField"),
            Screen = TryNativeCenterOfNative(native),
        };
    }

    /// <summary>
    /// 原生兜底时的角色标签：节点名是 Godot 场景根名（"CharacterSelectButton" 之类，重名会带尾号），
    /// 不含角色 id 时就退化成 char&lt;index&gt;，保证 7 个选项不同名、index 稳定。
    /// </summary>
    private static string NativeCharacterLabel(string? nodeName, int index)
    {
        if (string.IsNullOrWhiteSpace(nodeName))
            return $"char{index}";
        string name = nodeName.Trim();
        if (name.StartsWith('@'))
            return $"char{index}";
        int end = name.Length;
        while (end > 0 && char.IsDigit(name[end - 1]))
            end--;
        string stem = end > 0 ? name[..end] : name;
        if (stem.Contains("CharacterSelect", StringComparison.OrdinalIgnoreCase)
            || stem.Contains("Button", StringComparison.OrdinalIgnoreCase))
            return $"char{index}";
        return name;
    }

    /// <summary>
    /// 角色选择屏按钮是运行时 Instantiate 到 _charButtonContainer 的，托管侧没有列表可达，
    /// 只能整堆枚举一次 NCharacterSelectButton 再按 NativePtr 与原生子节点对齐；按屏实例缓存。
    /// 精确类型名对不上时（命名空间变体）退回按后缀扫描。
    /// </summary>
    private Dictionary<ulong, ulong> CharButtonHandles(ulong screen)
    {
        if (screen != 0 && _charButtonsScreen == screen)
        {
            if (_charButtons.Count > 0)
                return _charButtons;
            // 空结果也短缓存：整堆扫描很贵，observe 每 2s 一次不能每次都扫两遍。
            if ((DateTime.UtcNow - _charButtonsProbedUtc).TotalMilliseconds < 2000)
                return _charButtons;
        }

        ClrReadHelper h = _helper!;
        var map = new Dictionary<ulong, ulong>();
        List<ulong> handles = h.FindInstances(CharSelectButtonType, max: 16);
        if (handles.Count == 0)
            handles = h.FindInstancesByTypeSuffix("NCharacterSelectButton", max: 16);
        foreach (ulong managed in handles)
        {
            ulong native = NativeUi.NativePtr(h, managed);
            if (native != 0)
                map[native] = managed;
        }

        _charButtonsScreen = screen;
        _charButtons = map;
        _charButtonsProbedUtc = DateTime.UtcNow;
        return map;
    }

    /// <summary>加一颗菜单按钮：坐标走原生矩形，启用态读 NClickableControl._isEnabled。</summary>
    private void AddMenuButton(
        List<MenuButtonInfo> buttons, ClrReadHelper h, string id, string label, ulong node,
        string? field = null, bool visible = true, bool mirrorVisibleToEnabled = false)
    {
        ulong target = field is null ? node : h.ReadAddr(node, field);
        bool enabled = target != 0 && h.ReadBool(target, "_isEnabled");
        buttons.Add(new MenuButtonInfo
        {
            Id = id,
            Label = label,
            Enabled = enabled,
            Visible = mirrorVisibleToEnabled ? enabled : visible,
            Screen = target != 0 ? TryNativeCenter(target) : null,
        });
    }

    // ---- 局内：暂停菜单 / 确认弹窗 -------------------------------------------

    /// <summary>
    /// 暂停菜单（capstone NCapstoneSubmenuStack.&lt;Type&gt;=4）：
    /// &lt;Stack&gt;k__BackingField(NRunSubmenuStack)._submenus 栈顶 = NPauseMenu，
    /// 按钮语义与主菜单一致（放弃本局 = give_up）。
    /// </summary>
    private PausePayload ReadPausePayload(ulong capstone)
    {
        ClrReadHelper h = _helper!;
        var buttons = new List<MenuButtonInfo>();
        ulong top = SubmenuTop(h.ReadAddr(capstone, "<Stack>k__BackingField"), out _);
        if (top == 0)
            return new PausePayload { Buttons = buttons };

        AddMenuButton(buttons, h, "resume", "resume", h.ReadAddr(top, "_resumeButton"));
        AddMenuButton(buttons, h, "settings", "settings", h.ReadAddr(top, "_settingsButton"));
        AddMenuButton(buttons, h, "compendium", "compendium", h.ReadAddr(top, "_compendiumButton"));
        AddMenuButton(buttons, h, "give_up", "giveUp", h.ReadAddr(top, "_giveUpButton"));
        AddMenuButton(buttons, h, "disconnect", "disconnect", h.ReadAddr(top, "_disconnectButton"));
        AddMenuButton(buttons, h, "save_and_quit", "saveAndQuit", h.ReadAddr(top, "_saveAndQuitButton"));
        AddMenuButton(buttons, h, "back", "back", h.ReadAddr(top, "_backButton"));
        return new PausePayload { Buttons = buttons };
    }

    /// <summary>通用确认弹窗：NVerticalPopup 的 &lt;YesButton&gt;/&lt;NoButton&gt;。</summary>
    private ModalPayload ReadModalPayload(ulong modal)
    {
        ClrReadHelper h = _helper!;
        ulong popup = h.ReadAddr(modal, "_verticalPopup");
        return new ModalPayload
        {
            Type = ShortTypeName(h.TypeOf(modal)),
            Yes = popup != 0 ? TryNativeCenter(h.ReadAddr(popup, "<YesButton>k__BackingField")) : null,
            No = popup != 0 ? TryNativeCenter(h.ReadAddr(popup, "<NoButton>k__BackingField")) : null,
        };
    }
}
