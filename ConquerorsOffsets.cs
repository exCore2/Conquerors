using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using GameOffsets2.Native;

namespace Conquerors;

public static class ConquerorsOffsets
{
    // Ruleset handlers are ConquerorsBattleRules (row 101, in the battle area) and ConquerorsManagementRules (row 102, always).

    public const int ArmySlots = 8;

    // ManagementRulesetOffsets.States and ConquerorsStateOffsets.Army. Signature (ConquerorsUI_RefreshArmyFromState):
    // 48 8B CF 49 8B D0 4D 8B D8 E8 ? ? ? ? 48 85 C0 74 ? 80 7B 18 00 74 ? 49 8B D3 48 8B CF E8 ? ? ? ? 8B 4B 10 4C 8B D8 48 83 F9 03 73 ? 48 8D 04 89 48 8D 14 C5 ? ? ? ? 49 03 D3 48 8D 8B ? ? ? ? E8 ? ? ? ? 48 8D 4B 09 48 8D 53 10 48 8B 5C 24 30 48 83 C4 20 5F E9 ? ? ? ? 48 8D 50
    // rel32 at match+10 -> ClientConquerorsManagement_FindState (target = match + 14 + rel32). In that function: disp32 at +3 = States.Last, disp32 at +13 = States.First (= offset of States, Last must be First + 8). byte at match+101 = offset of Army.
    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct ManagementRulesetOffsets
    {
        [FieldOffset(0x198)] public StdVector States;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct StateEntryOffsets
    {
        public long PlayerKey;
        public long State;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct ConquerorsStateOffsets
    {
        [FieldOffset(0x10)] public ArmyOffsets Army;
        [FieldOffset(0x38)] public StdVector Reserve;
    }

    [InlineArray(ArmySlots)]
    public struct ArmyOffsets
    {
        private ArmySlotOffsets _slot;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct ArmySlotOffsets
    {
        public byte TroopId;
        public uint Count;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1, Size = 0x18)]
    public struct ReserveEntryOffsets
    {
        [FieldOffset(0x00)] public long TroopRow;
        [FieldOffset(0x10)] public uint Count;
    }

    // BattleRulesetOffsets. Signature (five "lea rcx,[rdi+offset]; call" pairs, sig is ONLY unique if you match all five pairs.)
    // 48 8D 8F ? ? 00 00 E8 ? ? ? ? 48 8D 8F ? ? 00 00 E8 ? ? ? ? 48 8D 8F ? ? 00 00 E8 ? ? ? ? 48 8D 8F ? ? 00 00 E8 ? ? ? ? 48 8D 8F ? ? 00 00 E8 ? ? ? ? 48 8D 4F 50 E8
    // disp32 at match+15 = offset of Enemy, +27 = Placed, +39 = TypeInfo. Sanity: Enemy == Placed + 0x18. 
    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct BattleRulesetOffsets
    {
        [FieldOffset(0x1D0)] public StdVector TypeInfo;
        [FieldOffset(0x228)] public StdVector Placed;
        [FieldOffset(0x240)] public StdVector Enemy;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1, Size = 0x28)]
    public struct PlacementOffsets
    {
        [FieldOffset(0x00)] public byte Row;
        [FieldOffset(0x01)] public byte Col;
        [FieldOffset(0x08)] public long TypeInfo;
        [FieldOffset(0x10)] public int Count;
        [FieldOffset(0x16)] public byte ArmySlot;
    }

    [StructLayout(LayoutKind.Explicit, Size = Stride)]
    public struct TroopTypeInfoOffsets
    {
        public const int Stride = 104;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct TroopPortraitOffsets
    {
        [FieldOffset(0x2D8)] public long TroopRow;
        [FieldOffset(0x2E8)] public int Count;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct SplitWindowOffsets
    {
        [FieldOffset(0x318)] public long SourceFrame;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct SplitSliderOffsets
    {
        [FieldOffset(0x36C)] public int Value;
        [FieldOffset(0x37C)] public int Max;
    }

    // CameraOffsets is IngameState.Camera, BattleCamera points to a second camera object with the same vtable (sizeof camera = 0x3C0), null outside the battle screen. ViewProjection is row-vector convention. Camera.WorldToScreen is wrong on the battle screen.
    // this camera shit is 100% copilot slop - I can't wrap my brain around 3D transformations
    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct CameraOffsets
    {
        [FieldOffset(0x00)] public long VTable;
        [FieldOffset(0x3C0)] public long BattleCamera;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct BattleCameraOffsets
    {
        [FieldOffset(0x00)] public long VTable;
        [FieldOffset(0xF0)] public Matrix4x4 ViewProjection;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct DatFileOffsets
    {
        [FieldOffset(0x28)] public long Rows;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1, Size = Stride)]
    public struct TroopTypeRowOffsets
    {
        public const int Stride = 310;

        [FieldOffset(0x18)] public int Id;
        [FieldOffset(0x1D)] public long Name;
        [FieldOffset(0x2D)] public DatArrayOffsets Properties;
        [FieldOffset(0x4D)] public int Power;
        [FieldOffset(0xDD)] public DatArrayOffsets Tags;
        [FieldOffset(0x101)] public DatArrayOffsets Resistances;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1, Size = 38)]
    public struct MissionEnemyRowOffsets
    {
        [FieldOffset(0x00)] public long Mission;
        [FieldOffset(0x12)] public long TroopRow;
        [FieldOffset(0x22)] public int Count;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct MissionRowOffsets
    {
        [FieldOffset(0x28)] public byte Fortified;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct DatArrayOffsets
    {
        public long Count;
        public long Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct DatRefOffsets
    {
        public long Row;
        public long File;
    }
}
