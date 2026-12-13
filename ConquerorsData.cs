using System;
using System.Collections.Generic;
using System.Numerics;
using ExileCore2.PoEMemory.MemoryObjects.Conquerors;
using ExileCore2.Shared;

namespace Conquerors;

public sealed record Troop(int Row, int Id, string Name, int Power, HashSet<string> Tags, HashSet<string> Resist, HashSet<string> Props);

public sealed record Squad(Troop Troop, int Count, int Slot, int Row, int Col);

public readonly record struct Zone(int Row, int Col);

public sealed record BattleState(Squad[] Army, Squad[] Enemy, Squad[] Placed, Zone? Blocked, ConquerorsBattle Battle);

public sealed record Assignment(Squad Squad, Zone Zone, Squad Target, float Dealt, float Lost);

public sealed record Solution(IReadOnlyList<Assignment> Items, (float Main, float Other) Score, IReadOnlyList<int> BenchedSlots);

public sealed record Portrait(int TroopId, int Count, RectangleF Rect, long Frame);

public sealed record HeldSquad(int TroopId, int Count);

public sealed record SplitWindow(int TroopId, int Value, int Max, RectangleF Rect, RectangleF Bar, RectangleF Confirm);

public sealed record Preplan(Squad[] Chosen, Squad[] Army, Squad[] Stock, RectangleF[] Slots, Portrait[] Reserve, RectangleF? Button, SplitWindow Split, HeldSquad Held);

[Flags]
public enum Buffs // might be more of these in endgame
{
    None = 0,
    Motivating = 1,
    MotivatingPercent = 2,
    Attack = 4,
    Fire = 8,
    Lightning = 16,
    Life = 32,
    Intangible = 64
}

public sealed record Unit(int Index, Squad Squad, float Strength, bool Ranged, int Elements, Buffs Gives, int Dazes, bool Siphons, bool Unstoppable, bool Vampiric, bool Unleashed, bool Breaks);

public sealed record BattleTables(Unit[] Own, Unit[] Foes, int[] FoeElements, float[] FoeMotivation, int[] FoeDazes, bool[] FoeSiphons, float[,,] Outgoing, float[,] Incoming, int[,] Targets);
