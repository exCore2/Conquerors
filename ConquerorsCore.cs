using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using ExileCore2;
using ExileCore2.PoEMemory.FilesInMemory.Conquerors;
using ExileCore2.PoEMemory.MemoryObjects.Conquerors;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Helpers;

namespace Conquerors;

public partial class Conquerors : BaseSettingsPlugin<ConquerorsSettings>
{
    private const int ArmySlots = ConquerorsState.ArmySlotCount;

    // zone indexing uses GridCols as the stride; the real battle sizes come from battle.Columns and
    // battle.Lanes (TryReadState refuses anything beyond this) and Solve only offers the real cells.
    private const int GridRows = 2;
    private const int GridCols = 4;
    private const float DebugCrossReach = 12f;

    private const int MaxSquadSize = 100000;
    private const int MissingLogMs = 3000;

    // might be a way to mine this from the game data or memory, tbd. just hardcoding based on tooltips for now.
    private const float EffectiveOffence = 2f;
    private const float VulnerableOffence = 2f;
    private const float ResistantOffence = 0.5f;
    private const float HitsTwiceOffence = 2f;
    private const float SturdyToughness = 2f;
    private const float IntangibleToughness = 10f;
    private const float PhysicalResistantToughness = 2f;
    private const float BlocksRangedToughness = 4f;
    private const float GroundedToughness = 2f;
    private const float MotivatingPercentAttack = 1.5f;
    private const float BuffsAlliesAttack = 2f;
    private const float AlliedLifeToughness = 1.5f;
    private const float AlliesIntangibleToughness = 10f;
    private const float SiphonedDamage = 2f;
    private const float VampiricPerOther = 0.2f;
    private const float UnleashedBonus = 2f;
    private const float TieTolerance = 0.001f;

    private const int BackRow = 0;
    private const int FrontRow = 1;
    private const int ColdElement = 1;
    private const int FireElement = 2;
    private const int LightningElement = 4;
    private const int ElementMasks = 8;

    private static readonly (int Bit, string Name)[] Elements = [(ColdElement, "Cold"), (FireElement, "Fire"), (LightningElement, "Lightning")];

    // might be more effective properties in endgame battles, tbd
    private static readonly (string Prop, string Tag)[] EffectiveProps =
    [
        ("EffectiveBeasts", "Beast"),
        ("EffectiveGargantuan", "Gargantuan"),
        ("EffectiveHumans", "Human"),
        ("EffectiveLightweight", "Lightweight"),
        ("EffectiveUndead", "Undead")
    ];

    // again, only based on what i've seen in the game so far
    private static readonly HashSet<string> RuledProps =
    [
        ..EffectiveProps.Select(x => x.Prop),
        ..Elements.Select(x => "Damage" + x.Name),
        "HitsTwice", "Sturdy", "Intangible", "BlocksRanged", "Grounded", "TargetsBackLine", "Unstoppable",
        "Motivating", "MotivatingPercent", "BuffsAllies", "EmpowersMeleeWithFire", "EmpowersWithLightning",
        "BuffAlliedLife", "Healing", "Rebirth", "AlliesIntangible", "SiphoningShot", "DazesFrontline", "DazeRanged", "Vampiric", "Unleashed", "ArmourBreaking"
    ];


    private const float BadgeWidth = 0.6f;
    private const float BadgeHeight = 0.3f;
    private const float BadgePadding = 0.15f;
    private const int BadgeBoxAlpha = 200;
    private const int BenchedAlpha = 90;

    private readonly HashSet<string> _logged = new();
    private BattleState _state;
    private Solution _solution;
    private Task<Solution> _solving;
    private string _solveKey;
    private string _solvingKey;
    private long _noEnemySince;
    private readonly Dictionary<ConquerorsTroopType, Troop> _troops = [];

    #region Render/Tick

    public override bool Initialise()
    {
        Input.RegisterKey(Settings.AutomateHotkey.Value);
        Settings.AutomateHotkey.OnValueChanged = () => Input.RegisterKey(Settings.AutomateHotkey.Value);
        Settings.Enable.OnValueChanged += (_, enabled) =>
        {
            if (!enabled)
                ReleaseAutomation("plugin disabled");
        };
        return true;
    }

    public override void OnUnload() => ReleaseAutomation("plugin unloaded");

    public override void OnClose() => ReleaseAutomation("overlay closing");

    public override void OnPluginDestroyForHotReload() => ReleaseAutomation("plugin reloading");

    public override void AreaChange(AreaInstance area)
    {
        Stop("area changed");
        _logged.Clear();
        _state = null;
        _solution = null;
        _solveKey = null;
        if (_solving == null)
            _solvingKey = null;
        ResetPreplan();
    }

    public override void Tick()
    {
        try
        {
            var serverData = GameController.InGame ? GameController.IngameState.ServerData : null;
            _state = TryReadState(serverData?.ConquerorsBattle, serverData?.Conquerors, out var state) ? state : null;
            UpdateSolution();
            UpdatePreplan(serverData?.ConquerorsBattle, serverData?.Conquerors);
            UpdateAutomation();
        }
        catch (Exception e)
        {
            _state = null;
            _preplan = null;
            Fail($"{e.GetType().Name}: {e.Message}");
            Stop($"{e.GetType().Name}: {e.Message}");
            PumpAutomation();
        }
    }

    private void UpdateSolution()
    {
        var state = _state;
        var fewestLosses = Settings.Goal.Value == "Fewest losses";
        var keepLines = Settings.KeepLines.Value;
        if (state != null)
        {
            var key = SolveKey(state, fewestLosses) + $"|{keepLines}";
            if (key != _solveKey)
            {
                _solveKey = key;
                _solution = null;
            }
        }

        if (_solving is { IsCompleted: true } solved)
        {
            _solving = null;
            if (_solvingKey != _solveKey)
                _solvingKey = null;
            else if (solved.IsCompletedSuccessfully)
                _solution = solved.Result;
            else
                Fail($"solve failed: {solved.Exception?.GetBaseException().Message}");
        }

        if (state == null || _solving != null || _solvingKey == _solveKey)
            return;
        _solvingKey = _solveKey;
        LogUnknownProps(state);
        _solving = Task.Run(() => Solve(state, fewestLosses, keepLines));
    }

    private static string SolveKey(BattleState state, bool fewestLosses) =>
        string.Join(";", state.Army.Select(x => $"{x.Troop.Row},{x.Count},{x.Slot}"))
        + "|" + string.Join(";", state.Enemy.Select(x => $"{x.Row},{x.Col},{x.Troop.Row},{x.Count}"))
        + $"|{state.Blocked}|{fewestLosses}";

    public override void Render()
    {
        try
        {
            if (_state is { } state && _solution is { } solution)
            {
                DrawField(state, solution);
                DrawBadges(state, solution);
                if (Settings.ShowBreakdown)
                    DrawBreakdown(solution);
            }

            if (_preplan is { } preplan)
                DrawPreplan(preplan);

            if (Settings.DebugCells)
                DrawDebugCells();
        }
        catch (Exception e)
        {
            Fail($"{e.GetType().Name}: {e.Message}");
        }
    }

    private bool Fail(string message)
    {
        if (_logged.Add(message))
            LogError($"{Name}: {message}", 10);
        return false;
    }

    private bool Expect(bool found, ref long missingSince, string message)
    {
        if (found)
        {
            missingSince = 0;
            return true;
        }

        var now = Environment.TickCount64;
        if (missingSince == 0)
            missingSince = now;
        return now - missingSince > MissingLogMs && Fail(message);
    }

    #endregion

    #region State

    private bool TryReadState(ConquerorsBattle battle, ConquerorsState management, out BattleState state)
    {
        state = null;
        if (GameController.IngameState.IngameUi.ConquerorsBattleWindow?.StartBattleButton is not { IsVisible: true } || battle == null || management == null)
        {
            _noEnemySince = 0;
            return false;
        }

        if (!TryReadArmy(management, false, out var army) || !TryReadFormation(battle.EnemyPlacements, false, out var enemy) || !TryReadFormation(battle.PlayerPlacements, true, out var placed))
            return false;
        if (!Expect(enemy.Length > 0, ref _noEnemySince, "enemy formation is empty"))
            return false;
        if (battle.Columns != GridRows || battle.Lanes is < 1 or > GridCols)
            return Fail($"battle grid is {battle.Columns}x{battle.Lanes}, solver knows up to {GridRows}x{GridCols}");
        if (enemy.Concat(placed).Any(s => s.Row >= battle.Columns || s.Col >= battle.Lanes))
            return Fail("a squad sits outside the battle grid");
        if (GameController.IngameState.Camera.ConquerorsCamera == null)
            return Fail("battle camera not found");

        Zone? blocked = battle.CatapultCell is { } cell && cell.X >= 0 && cell.X < GridRows && cell.Y >= 0 && cell.Y < battle.Lanes ? new Zone(cell.X, cell.Y) : null;
        state = new BattleState(army, enemy, placed, blocked, battle);
        return true;
    }

    private bool TryReadArmy(ConquerorsState management, bool allowEmpty, out Squad[] army)
    {
        army = null;
        var slots = management.Army;
        if (slots.Count != ArmySlots)
            return Fail($"army has {slots.Count} slots, expected {ArmySlots}");
        var squads = new List<Squad>(ArmySlots);
        for (var slot = 0; slot < slots.Count; slot++)
        {
            if (slots[slot] is not { Count: > 0 } troops)
                continue;
            if (troops.Count > MaxSquadSize)
                return Fail("bad army squad count");
            if (troops.Type is not { } type)
                return Fail($"army slot {slot} has no troop row");
            squads.Add(new Squad(ToTroop(type), troops.Count, slot, -1, -1));
        }

        if (squads.Count == 0 && !allowEmpty)
            return Fail("army empty");
        army = squads.ToArray();
        return true;
    }

    private bool TryReadFormation(IReadOnlyList<ConquerorsPlacement> placements, bool placed, out Squad[] squads)
    {
        squads = null;
        var kind = placed ? "placed" : "enemy";
        var list = new List<Squad>(placements.Count);
        foreach (var placement in placements)
        {
            if (placement.Count is < 0 or > MaxSquadSize)
                return Fail($"bad {kind} squad count");
            if (placement.Count == 0)
                continue;
            if (placement.Type is not { } type)
                return Fail($"bad {kind} troop pointer");
            if (placement.Column >= GridRows || placement.Lane >= GridCols || (placed && placement.ArmySlot >= ArmySlots))
                return Fail($"bad {kind} entry");
            list.Add(new Squad(ToTroop(type), placement.Count, placed ? placement.ArmySlot : -1, placement.Column, placement.Lane));
        }

        squads = list.ToArray();
        return true;
    }

    private Troop ToTroop(ConquerorsTroopType type) =>
        _troops.TryGetValue(type, out var troop)
            ? troop
            : _troops[type] = new(
                GameController.Files.ConquerorsTroopTypes.EntriesList.IndexOf(type), type.Key, type.Name, type.Power,
                [.. type.Tags.Select(x => x?.Id).Where(x => x != null)], [.. type.Resistances.Select(x => x?.Id).Where(x => x != null)],
                [.. type.Properties.Select(x => x?.Id).Where(x => x != null)]);

    #endregion

    #region Scoring

    private void LogUnknownProps(BattleState state)
    {
        var unknown = state.Army.Concat(state.Enemy).SelectMany(x => x.Troop.Props)
            .Where(x => !RuledProps.Contains(x) && _logged.Add($"unscored {x}"))
            .ToArray();
        if (unknown.Length > 0)
            LogMessage($"{Name}: properties not scored: {string.Join(", ", unknown)}", 10);
    }

    private static Unit ToUnit(Squad squad, int index)
    {
        var props = squad.Troop.Props;

        var elements = 0;
        foreach (var (bit, name) in Elements)
        {
            if (props.Contains("Damage" + name))
                elements |= bit;
        }

        var gives = Buffs.None;
        if (props.Contains("Motivating"))
            gives |= Buffs.Motivating;
        if (props.Contains("MotivatingPercent"))
            gives |= Buffs.MotivatingPercent;
        if (props.Contains("BuffsAllies"))
            gives |= Buffs.Attack;
        if (props.Contains("EmpowersMeleeWithFire"))
            gives |= Buffs.Fire;
        if (props.Contains("EmpowersWithLightning"))
            gives |= Buffs.Lightning;
        if (props.Contains("BuffAlliedLife") || props.Contains("Healing") || props.Contains("Rebirth"))
            gives |= Buffs.Life;
        if (props.Contains("AlliesIntangible"))
            gives |= Buffs.Intangible;

        var dazes = (props.Contains("DazesFrontline") ? 1 << FrontRow : 0) | (props.Contains("DazeRanged") ? 1 << BackRow : 0);

        var ranged = squad.Troop.Tags.Contains("Ranged");
        return new Unit(index, squad, (float)squad.Count * squad.Troop.Power, ranged, elements, gives, dazes,
            props.Contains("SiphoningShot"), props.Contains("Unstoppable"), props.Contains("Vampiric"), props.Contains("Unleashed"),
            !ranged && props.Contains("ArmourBreaking"));
    }

    private static float Matchup(Unit attacker, int elements, Unit defender)
    {
        var props = attacker.Squad.Troop.Props;
        var defence = defender.Squad.Troop;

        var offence = 1f;
        if (EffectiveProps.Any(x => props.Contains(x.Prop) && defence.Tags.Contains(x.Tag)))
            offence *= EffectiveOffence;
        if (props.Contains("HitsTwice"))
            offence *= HitsTwiceOffence;

        var toughness = 1f;
        if (elements == 0)
        {
            if (defence.Resist.Contains("PhysicalVulnerable"))
                offence *= VulnerableOffence;
            if (defence.Props.Contains("Sturdy"))
                toughness *= SturdyToughness;
            if (defence.Props.Contains("Intangible"))
                toughness *= IntangibleToughness;
            if (defence.Resist.Contains("PhysicalResistant"))
                toughness *= PhysicalResistantToughness;
        }
        else
        {
            var best = 0f;
            foreach (var (bit, name) in Elements)
            {
                if ((elements & bit) == 0)
                    continue;
                var multiplier = defence.Resist.Contains(name + "Vulnerable") ? VulnerableOffence
                    : defence.Resist.Contains(name + "Resistant") ? ResistantOffence
                    : 1f;
                best = Math.Max(best, multiplier);
            }

            offence *= best;
        }

        if (attacker.Ranged && defence.Props.Contains("BlocksRanged"))
            toughness *= BlocksRangedToughness;
        if ((elements & LightningElement) != 0 && defence.Props.Contains("Grounded"))
            toughness *= GroundedToughness;

        return offence / toughness;
    }

    private static bool Adjacent(int from, int to) => Math.Abs(to / GridCols - from / GridCols) + Math.Abs(to % GridCols - from % GridCols) == 1;

    private static float OwnBonus(Unit unit, int zone, Unit[] board, int vampires)
    {
        var bonus = unit.Vampiric ? 1f + VampiricPerOther * (vampires - 1) : 1f;
        if (!unit.Unleashed)
            return bonus;

        for (var other = 0; other < board.Length; other++)
        {
            if (board[other] != null && Adjacent(other, zone))
                return bonus;
        }

        return bonus * UnleashedBonus;
    }

    private static Buffs Reach(int from, int to)
    {
        var rows = to / GridCols - from / GridCols;
        var cols = to % GridCols - from % GridCols;
        var reach = Buffs.None;
        if (rows == 0 || cols == 0)
            reach |= Buffs.Motivating | Buffs.MotivatingPercent;
        if (Adjacent(from, to))
            reach |= Buffs.Fire | Buffs.Lightning | Buffs.Life;
        if (cols == 0 && rows == FrontRow - BackRow)
            reach |= Buffs.Attack | Buffs.Intangible;
        return reach;
    }

    private static (Buffs Buffs, float Motivation) Received(Unit recipient, int zone, Unit[] board)
    {
        var buffs = Buffs.None;
        var motivation = 0f;
        for (var other = 0; other < board.Length; other++)
        {
            var giver = board[other];
            if (other == zone || giver == null)
                continue;
            var got = giver.Gives & Reach(other, zone);
            if ((got & Buffs.Motivating) != 0)
                motivation = Math.Max(motivation, giver.Strength);
            buffs |= got;
        }

        if (recipient.Ranged)
            buffs &= ~(Buffs.Fire | Buffs.Lightning);
        return (buffs, motivation);
    }

    private static int EmpoweredElements(Unit unit, Buffs buffs) =>
        unit.Elements | ((buffs & Buffs.Fire) != 0 ? FireElement : 0) | ((buffs & Buffs.Lightning) != 0 ? LightningElement : 0);

    private static float AttackBuff(Buffs buffs) =>
        ((buffs & Buffs.MotivatingPercent) != 0 ? MotivatingPercentAttack : 1f) * ((buffs & Buffs.Attack) != 0 ? BuffsAlliesAttack : 1f);

    private static float ToughnessBuff(Buffs buffs, int attackerElements) =>
        ((buffs & Buffs.Life) != 0 ? AlliedLifeToughness : 1f) * ((buffs & Buffs.Intangible) != 0 && attackerElements == 0 ? AlliesIntangibleToughness : 1f);

    private static int Line(Troop troop) => troop.Tags.Contains("Ranged") ? BackRow : FrontRow;

    private static int TargetFor(Unit unit, int col, Unit[] enemyBoard)
    {
        var backFirst = unit.Squad.Troop.Props.Contains("TargetsBackLine");
        int[] rows = backFirst ? [BackRow, FrontRow] : [FrontRow, BackRow];
        foreach (var lane in Enumerable.Range(0, GridCols).OrderBy(x => Math.Abs(x - col)).ThenBy(x => x))
        {
            foreach (var row in rows)
            {
                if (enemyBoard[row * GridCols + lane] is { } enemy)
                    return enemy.Index;
            }
        }

        throw new InvalidOperationException("no enemy to target");
    }

    private static BattleTables BuildTables(BattleState state)
    {
        var own = state.Army.Select(ToUnit).ToArray();
        var foes = state.Enemy.Select(ToUnit).ToArray();
        var foeBoard = new Unit[GridRows * GridCols];
        foreach (var foe in foes)
            foeBoard[foe.Squad.Row * GridCols + foe.Squad.Col] = foe;

        var foeElements = new int[foes.Length];
        var foeAttack = new float[foes.Length];
        var foeMotivation = new float[foes.Length];
        var foeBuffs = new Buffs[foes.Length];
        var foeDazes = new int[GridCols];
        var foeSiphons = new bool[GridCols];
        var foeBonus = new float[foes.Length];
        var foeVampires = foes.Count(x => x.Vampiric);
        foreach (var foe in foes)
        {
            var zone = foe.Squad.Row * GridCols + foe.Squad.Col;
            var (buffs, motivation) = Received(foe, zone, foeBoard);
            foeBonus[foe.Index] = OwnBonus(foe, zone, foeBoard, foeVampires);
            foeBuffs[foe.Index] = buffs;
            foeMotivation[foe.Index] = motivation;
            foeElements[foe.Index] = EmpoweredElements(foe, buffs);
            foeAttack[foe.Index] = foe.Strength * AttackBuff(buffs) * foeBonus[foe.Index];
            foeDazes[foe.Squad.Col] |= foe.Dazes;
            foeSiphons[foe.Squad.Col] |= foe.Siphons;
        }

        var outgoing = new float[own.Length, foes.Length, ElementMasks];
        var incoming = new float[foes.Length, own.Length];
        var targets = new int[own.Length, GridCols];
        foreach (var unit in own)
        {
            foreach (var foe in foes)
            {
                for (var elements = 0; elements < ElementMasks; elements++)
                    outgoing[unit.Index, foe.Index, elements] = unit.Strength * Matchup(unit, elements, foe) / (ToughnessBuff(foeBuffs[foe.Index], elements) * foeBonus[foe.Index]);
                incoming[foe.Index, unit.Index] = foeAttack[foe.Index] * Matchup(foe, foeElements[foe.Index], unit);
            }

            for (var col = 0; col < GridCols; col++)
                targets[unit.Index, col] = TargetFor(unit, col, foeBoard);
        }

        return new BattleTables(own, foes, foeElements, foeMotivation, foeDazes, foeSiphons, outgoing, incoming, targets);
    }

    private static (float Main, float Other) Evaluate(BattleTables tables, Unit[] board, bool fewestLosses, List<Assignment> items)
    {
        Span<int> dazes = stackalloc int[GridCols];
        Span<bool> siphons = stackalloc bool[GridCols];
        dazes.Clear();
        siphons.Clear();
        var vampires = 0;
        var broken = 0;
        for (var zone = 0; zone < board.Length; zone++)
        {
            if (board[zone] is not { } unit)
                continue;
            dazes[zone % GridCols] |= unit.Dazes;
            siphons[zone % GridCols] |= unit.Siphons;
            if (unit.Vampiric)
                vampires++;
            if (unit.Breaks)
                broken |= 1 << tables.Targets[unit.Index, zone % GridCols];
        }

        var totalDealt = 0f;
        var totalLost = 0f;
        for (var zone = 0; zone < board.Length; zone++)
        {
            if (board[zone] is not { } unit)
                continue;
            var row = zone / GridCols;
            var col = zone % GridCols;
            var (buffs, motivation) = Received(unit, zone, board);
            var foe = tables.Foes[tables.Targets[unit.Index, col]];
            var bonus = OwnBonus(unit, zone, board, vampires);

            var dealt = 0f;
            if (unit.Unstoppable || (tables.FoeDazes[col] & (1 << row)) == 0)
            {
                dealt = tables.Outgoing[unit.Index, foe.Index, EmpoweredElements(unit, buffs)] * AttackBuff(buffs) * bonus
                    * (siphons[foe.Squad.Col] ? SiphonedDamage : 1f)
                    * (unit.Ranged && (broken & (1 << foe.Index)) != 0 && foe.Squad.Troop.Props.Contains("BlocksRanged") ? BlocksRangedToughness : 1f)
                    + motivation;
            }

            var lost = 0f;
            if (foe.Unstoppable || (dazes[foe.Squad.Col] & (1 << foe.Squad.Row)) == 0)
            {
                var hit = tables.Incoming[foe.Index, unit.Index] / ToughnessBuff(buffs, tables.FoeElements[foe.Index])
                    * (tables.FoeSiphons[col] ? SiphonedDamage : 1f) + tables.FoeMotivation[foe.Index];
                lost = Math.Min(unit.Strength, hit / bonus);
            }

            totalDealt += dealt;
            totalLost += lost;
            items?.Add(new Assignment(unit.Squad, new Zone(row, col), foe.Squad, dealt, lost));
        }

        return fewestLosses ? (-totalLost, totalDealt) : (totalDealt, -totalLost);
    }

    #endregion

    #region Search

    private static float Margin(float value) => Math.Abs(value) * TieTolerance;

    private static bool Beats((float Main, float Other) score, (float Main, float Other) than) =>
        score.Main > than.Main + Margin(than.Main) || (score.Main >= than.Main - Margin(than.Main) && score.Other > than.Other + Margin(than.Other));

    private static bool SameTroopAndCount(Squad a, Squad b) => a.Troop.Row == b.Troop.Row && a.Count == b.Count;

    private static Solution Solve(BattleState state, bool fewestLosses, bool keepLines)
    {
        var tables = BuildTables(state);
        var own = tables.Own;
        var lanes = state.Battle?.Lanes ?? GridCols;
        var zones = new List<int>();
        for (var row = FrontRow; row >= BackRow; row--)
        {
            for (var col = 0; col < lanes; col++)
            {
                if (state.Blocked != new Zone(row, col))
                    zones.Add(row * GridCols + col);
            }
        }

        var keeps = new bool[own.Length, GridRows * GridCols];
        foreach (var unit in own)
        {
            foreach (var placed in state.Placed)
            {
                if (SameTroopAndCount(placed, unit.Squad))
                    keeps[unit.Index, placed.Row * GridCols + placed.Col] = true;
            }
        }

        var board = new Unit[GridRows * GridCols];

        var spare = new int[GridRows];
        foreach (var zone in zones)
            spare[keepLines ? zone / GridCols : 0]++;
        foreach (var unit in own)
            spare[keepLines ? Line(unit.Squad.Troop) : 0]--;

        void Arrange(int position, int used, Action visit)
        {
            if (position == zones.Count)
            {
                visit();
                return;
            }

            var row = zones[position] / GridCols;
            var pool = keepLines ? row : 0;
            foreach (var unit in own)
            {
                if ((used & (1 << unit.Index)) != 0 || (keepLines && Line(unit.Squad.Troop) != row))
                    continue;
                board[zones[position]] = unit;
                Arrange(position + 1, used | (1 << unit.Index), visit);
                board[zones[position]] = null;
            }

            if (spare[pool] > 0)
            {
                spare[pool]--;
                Arrange(position + 1, used, visit);
                spare[pool]++;
            }
        }

        var max = (Main: float.MinValue, Other: float.MinValue);
        Unit[] best = null;
        Arrange(0, 0, () =>
        {
            var score = Evaluate(tables, board, fewestLosses, null);
            if (!Beats(score, max))
                return;
            max = score;
            best = (Unit[])board.Clone();
        });

        if (state.Placed.Length > 0)
        {
            var bestKept = -1;
            Arrange(0, 0, () =>
            {
                if (Beats(max, Evaluate(tables, board, fewestLosses, null)))
                    return;
                var kept = 0;
                for (var zone = 0; zone < board.Length; zone++)
                {
                    if (board[zone] is { } unit && keeps[unit.Index, zone])
                        kept++;
                }

                if (kept <= bestKept)
                    return;
                bestKept = kept;
                best = (Unit[])board.Clone();
            });
        }

        var items = new List<Assignment>(own.Length);
        var total = Evaluate(tables, best, fewestLosses, items);
        var benched = own.Where(x => !best.Contains(x)).Select(x => x.Squad.Slot).ToArray();
        return new Solution(items, total, benched);
    }

    #endregion

    #region Field

    private void DrawField(BattleState state, Solution solution)
    {
        if (GameController.IngameState.Camera.ConquerorsCamera is not { } camera)
            return;
        var half = Vector2.UnitX * (state.Battle.CellSize.X * Settings.NumberSize.Value / 200f / PoeMapExtension.WorldToGridConversion);
        foreach (var item in solution.Items)
        {
            var grid = state.Battle.CellCenter(false, item.Zone.Row, item.Zone.Col);
            var centre = grid.GridToWorld();
            var terrainZ = GameController.IngameState.Data.GetTerrainHeightAt(grid);
            var middle = camera.Project(new Vector3(centre, terrainZ));
            var height = Vector2.Distance(
                    camera.Project(new Vector3(centre + half, terrainZ)),
                    camera.Project(new Vector3(centre - half, terrainZ))) /
                (1 + 2 * BadgePadding);
            var placed = state.Placed.Any(x => x.Row == item.Zone.Row && x.Col == item.Zone.Col && SameTroopAndCount(x, item.Squad));
            DrawBadge(item.Squad.Slot, middle - BadgeSize(height) / 2, height, placed ? Settings.CorrectColor.Value : Settings.NumberColor.Value, BadgeBoxAlpha);
        }
    }

    #endregion

    #region Badges

    private void DrawBadges(BattleState state, Solution solution)
    {
        if (GameController.IngameState.IngameUi.ConquerorsBattleWindow?.Army?.Troops is not { Count: >= ArmySlots } slots)
        {
            Fail("army panel not found");
            return;
        }

        foreach (var squad in state.Army)
        {
            var rect = slots[squad.Slot].GetClientRectCache;
            var height = rect.Height * BadgeHeight;
            if (height <= 0)
                continue;

            var benched = solution.BenchedSlots.Contains(squad.Slot);
            var color = Settings.NumberColor.Value;
            if (benched)
                color = Color.FromArgb(color.A * BenchedAlpha / byte.MaxValue, color);
            DrawBadge(squad.Slot, new Vector2(rect.X, rect.Y), height, color, benched ? BenchedAlpha : BadgeBoxAlpha);
        }
    }

    private static Vector2 BadgeSize(float height) => new Vector2(height * BadgeWidth, height) + new Vector2(height * BadgePadding * 2);

    private void DrawBadge(int slot, Vector2 origin, float height, Color color, int boxAlpha)
    {
        var size = BadgeSize(height);
        Graphics.DrawBox(origin, origin + size, Color.FromArgb(boxAlpha, Color.Black));
        var text = (slot + 1).ToString();
        var textHeight = Graphics.MeasureText(text).Y;
        using (Graphics.SetTextScale(size.Y / textHeight))
            Graphics.DrawText(text, origin + new Vector2(size.X / 2, 0), color, FontAlign.Center);
    }

    // Crosshair + grid coords at the projected center of every real cell: all player cells first,
    // then all enemy cells. Works without a solved state — pure projection check.
    private void DrawDebugCells()
    {
        if (GameController.IngameState.ServerData.ConquerorsBattle is not { } battle
            || GameController.IngameState.Camera.ConquerorsCamera is not { } camera)
            return;

        var halfCell = battle.CellSize / (2 * PoeMapExtension.WorldToGridConversion);
        foreach (var isEnemy in new[] { false, true })
            for (var column = 0; column < battle.Columns; column++)
                for (var lane = 0; lane < battle.Lanes; lane++)
                {
                    var grid = battle.CellCenter(isEnemy, column, lane);
                    var centre = grid.GridToWorld();
                    var terrainZ = GameController.IngameState.Data.GetTerrainHeightAt(grid);
                    var middle = camera.Project(new Vector3(centre, terrainZ));
                    var color = isEnemy ? Color.OrangeRed : Color.DeepSkyBlue;

                    var corners = new[]
                    {
                        new Vector2(centre.X - halfCell.X, centre.Y - halfCell.Y),
                        new Vector2(centre.X + halfCell.X, centre.Y - halfCell.Y),
                        new Vector2(centre.X + halfCell.X, centre.Y + halfCell.Y),
                        new Vector2(centre.X - halfCell.X, centre.Y + halfCell.Y),
                    }.Select(c => camera.Project(new Vector3(c, terrainZ))).ToArray();
                    for (var i = 0; i < 4; i++)
                        Graphics.DrawLine(corners[i], corners[(i + 1) % 4], 1.5f, color);

                    Graphics.DrawLine(middle - new Vector2(DebugCrossReach, 0), middle + new Vector2(DebugCrossReach, 0), 2, color);
                    Graphics.DrawLine(middle - new Vector2(0, DebugCrossReach), middle + new Vector2(0, DebugCrossReach), 2, color);
                    Graphics.DrawTextWithBackground($"{(isEnemy ? "foe" : "our")} {column},{lane}  {grid.X:0},{grid.Y:0}",
                        middle + new Vector2(-50, DebugCrossReach), color, Color.Black);
                }
    }

    #endregion

    #region Breakdown

    private void DrawBreakdown(Solution solution)
    {
        var position = new Vector2(100, 100);
        foreach (var item in solution.Items.OrderBy(x => x.Squad.Slot))
        {
            var row = item.Zone.Row == FrontRow ? "front" : "back";
            DrawBreakdownLine(ref position,
                $"{item.Squad.Slot + 1} {item.Squad.Troop.Name} -> {row} lane {item.Zone.Col} vs {item.Target.Troop.Name}  D {item.Dealt:0}  L {item.Lost:0}");
        }

        DrawBreakdownLine(ref position,
            $"sum D {solution.Items.Sum(x => x.Dealt):0}  sum L {solution.Items.Sum(x => x.Lost):0}");
    }

    private void DrawBreakdownLine(ref Vector2 position, string text) =>
        position.Y += Graphics.DrawTextWithBackground(text, position, Color.White, Color.Black).Y;

    #endregion
}
