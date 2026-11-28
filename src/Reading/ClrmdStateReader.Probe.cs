using GameBridge.StateReading;

namespace GameBridge;

/// <summary>
/// 只读探针：把当前手牌 holder 的原生地址与命中区中心报出来，用于验证后台输入通道
/// 是否真的被游戏处理（对应 docs/bridge-state-api.md §25）。
/// 不用托管堆枚举：holder 顺序直接取 CardHolderContainer 的原生子节点。
/// </summary>
public sealed partial class ClrmdStateReader
{
    public HandFocusProbe ReadHandFocusProbe() =>
        ReadWithRetry(ReadHandFocusProbeCore,
            (error, _) => new HandFocusProbe { Ok = false, Error = error });

    private HandFocusProbe ReadHandFocusProbeCore()
    {
        ClrReadHelper h = _helper!;

        ulong ngame = h.ReadStaticObj(NGameType, "<Instance>k__BackingField").Address;
        if (ngame == 0)
        {
            return new HandFocusProbe { Ok = false, Error = "game not attached" };
        }

        ulong sceneContainer = h.ReadAddr(ngame, "<RootSceneContainer>k__BackingField");
        ulong root = sceneContainer != 0 ? h.ReadAddr(sceneContainer, "_currentScene") : 0;
        string rootType = ShortTypeName(h.TypeOf(root));
        if (rootType != "NRun")
        {
            return new HandFocusProbe { Ok = false, Error = $"root scene is '{rootType}', not NRun" };
        }

        ulong roomContainer = h.ReadAddr(root, "_roomContainer");
        ulong roomNode = roomContainer != 0 ? h.ReadAddr(roomContainer, "_currentScene") : 0;
        ulong combatRoom = ResolveCombatRoomNode(roomNode, out _);
        if (combatRoom == 0)
        {
            return new HandFocusProbe { Ok = false, Error = "current room is not a combat/event-combat room" };
        }

        ulong ui = h.ReadAddr(combatRoom, "<Ui>k__BackingField");
        ulong hand = ui != 0 ? h.ReadAddr(ui, "<Hand>k__BackingField") : 0;
        if (hand == 0)
        {
            return new HandFocusProbe { Ok = false, Error = "NPlayerHand not found" };
        }

        List<ulong> holders = ReadHolderNodes(hand, out ulong container, out ulong containerNative);
        var list = new List<ProbeHolder>(holders.Count);
        for (int i = 0; i < holders.Count; i++)
        {
            list.Add(new ProbeHolder { Index = i, Native = holders[i], At = TryHandHolderCenter(holders[i]) });
        }

        ulong focused = h.ReadAddr(hand, "<FocusedHolder>k__BackingField");
        ulong focusedNative = focused != 0 ? NativeUi.NativePtr(h, focused) : 0;

        return new HandFocusProbe
        {
            Ok = true,
            FocusedNative = focusedNative,
            Holders = list,
            CombatRoom = combatRoom,
            Hand = hand,
            Container = container,
            ContainerNative = containerNative,
        };
    }
}
