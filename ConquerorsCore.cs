using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using ExileCore2;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Helpers;
using ExileCore2.Shared.Interfaces;
using GameOffsets2.Native;
using static Conquerors.ConquerorsOffsets;

namespace Conquerors;

public partial class Conquerors : BaseSettingsPlugin<ConquerorsSettings>
{
    private const string TroopDat = "Data/Balance/ConquerorsTroopTypes.dat";
    private const string StartButtonTexture = "StartBattleButtonBg.dds";
    private const string MarkerPath = "Metadata/MiscellaneousObjects/Conquerors/PlacementMarkerPlayer";
    private const string CatapultPath = "Metadata/Terrain/Leagues/Conquerors/Battle/Catapult";
    private const int GridRows = 2;
    private const int GridCols = 4;
    private const float ZoneDepth = 78f;
    private const float ZoneWidth = 208f;
    private const float RowGap = 24f;
    private const float LaneGap = 14f;
    private const int MaxEntries = 16;
    private const int MaxTroopRows = 1000;
    private const int MaxRefs = 32;
    private const uint MaxSquadSize = 100000;
    private const int WindowSearchMs = 500;
    private const int TroopRetryMs = 500;
    private const int MissingLogMs = 3000;
    private const string BattleRuleset = "ConquerorsBattleRules";
    private const string ManagementRuleset = "ConquerorsManagementRules";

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

    private const string ArmyPanelTexture = "TownCompositionFrame.dds";
    private const string ArmySlotsTexture = "CompositionBg.dds";
    private const float WorldPerGrid = (float)PoeMapExtension.TileToWorldConversion / PoeMapExtension.TileToGridConversion;
    private const float BadgeWidth = 0.6f;
    private const float BadgeHeight = 0.3f;
    private const float BadgePadding = 0.15f;
    private const int BadgeBoxAlpha = 200;
    private const int BenchedAlpha = 90;
    private const float MinClipW = 0.001f;

    private readonly HashSet<string> _logged = new();
    private BattleState _state;
    private Solution _solution;
    private Task<Solution> _solving;
    private string _solveKey;
    private string _solvingKey;
    private Element _window;
    private Element _startButton;
    private Element _armySlots;
    private long _nextWindowSearch;
    private long _troopFile;
    private long _troopBegin;
    private long _nextTroopLoad;
    private long _noEnemySince;
    private long _noMarkerSince;
    private Dictionary<int, Troop> _troops;
    private Dictionary<int, Troop> _troopsById;

    private IMemory Mem => GameController.Memory;

    #region Render/Tick

    public override void AreaChange(AreaInstance area)
    {
        _state = null;
        _solution = null;
        _solveKey = null;
        if (_solving == null)
            _solvingKey = null;
        _window = null;
        _startButton = null;
        _armySlots = null;
        _nextWindowSearch = 0;
        ResetPreplan();
    }

    public override void Tick()
    {
        try
        {
            var (battle, management) = GameController.InGame ? FindHandlers() : default;
            _state = TryReadState(battle, management, out var state) ? state : null;
            UpdateSolution();
            UpdatePreplan(battle, management);
        }
        catch (Exception e)
        {
            _state = null;
            _preplan = null;
            Fail($"{e.GetType().Name}: {e.Message}");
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

    private bool TryReadState(MechanicHandler battle, MechanicHandler management, out BattleState state)
    {
        state = null;
        if (battle == null || !IsSetupOpen())
        {
            _noEnemySince = 0;
            _noMarkerSince = 0;
            return false;
        }

        if (battle.Address == 0)
            return Fail("battle handler pointer is 0");
        if (management == null || management.Address == 0)
            return Fail("management handler missing");
        if (!TryLoadTroops() || !TryReadStateAddress(management.Address, out var stateAddress) || !TryReadArmy(stateAddress, false, out var army))
            return false;
        var ruleset = Mem.Read<BattleRulesetOffsets>(battle.Address);
        if (!TryReadSquads(ruleset.Enemy, ruleset.TypeInfo.First, false, out var enemy) || !TryReadSquads(ruleset.Placed, ruleset.TypeInfo.First, true, out var placed))
            return false;
        if (!Expect(enemy.Length > 0, ref _noEnemySince, "enemy formation is empty"))
            return false;
        if (!TryReadCamera(out var camera) || !TryReadField(out var marker, out var blocked))
            return false;

        state = new BattleState(army, enemy, placed, blocked, marker, camera);
        return true;
    }

    private (MechanicHandler Battle, MechanicHandler Management) FindHandlers()
    {
        var handlers = GameController.IngameState.ServerData.MechanicHandlersByRulesetName;
        return (handlers.GetValueOrDefault(BattleRuleset), handlers.GetValueOrDefault(ManagementRuleset));
    }

    private bool IsSetupOpen()
    {
        if (_startButton != null && IsStartButton(_startButton) && _startButton.IsVisible)
            return true;

        var now = Environment.TickCount64;
        if (now < _nextWindowSearch)
            return false;
        _nextWindowSearch = now + WindowSearchMs;

        foreach (var window in GameController.IngameState.IngameUi.Children)
        {
            if (!window.IsVisible)
                continue;
            foreach (var child in window.Children)
            {
                if (!IsStartButton(child))
                    continue;
                _window = window;
                _armySlots = null;
                _startButton = child;
                return child.IsVisible;
            }
        }

        return false;
    }

    private static bool IsStartButton(Element element) => HasTexture(element, StartButtonTexture);

    private static bool HasTexture(Element element, string texture) =>
        element.TextureName?.EndsWith(texture, StringComparison.OrdinalIgnoreCase) == true;

    private bool TryReadVector<T>(StdVector vector, out T[] items, int max = MaxEntries) where T : unmanaged
    {
        items = null;
        var size = Unsafe.SizeOf<T>();
        var span = vector.Last - vector.First;
        if (span < 0 || span > (long)max * size || span % size != 0 || (span != 0 && vector.First == 0))
            return false;
        if (span == 0)
        {
            items = [];
            return true;
        }

        var data = Mem.ReadBytes(vector.First, (int)span);
        if (data == null || data.Length != span)
            return false;
        items = MemoryMarshal.Cast<byte, T>(data).ToArray();
        return true;
    }

    private bool TryReadStateAddress(long management, out long stateAddress)
    {
        stateAddress = 0;
        if (!TryReadVector<StateEntryOffsets>(Mem.Read<ManagementRulesetOffsets>(management).States, out var states) || states.Length == 0)
            return Fail("bad state vector");
        if (states.Length > 1)
            return Fail($"{states.Length} conquerors states (party?), can't tell which one is ours");
        stateAddress = states[0].State;
        return stateAddress != 0 || Fail("state pointer is 0");
    }

    private bool TryReadArmy(long stateAddress, bool allowEmpty, out Squad[] army)
    {
        army = null;
        var slots = Mem.Read<ConquerorsStateOffsets>(stateAddress).Army;
        var squads = new List<Squad>(ArmySlots);
        for (var slot = 0; slot < ArmySlots; slot++)
        {
            var id = slots[slot].TroopId;
            var count = slots[slot].Count;
            if (count == 0)
                continue;
            if (count > MaxSquadSize)
                return Fail("bad army squad count");
            if (!_troopsById.TryGetValue(id, out var troop))
                return Fail($"unknown troop id {id}");
            squads.Add(new Squad(troop, (int)count, slot, -1, -1));
        }

        if (squads.Count == 0 && !allowEmpty)
            return Fail("army empty");
        army = squads.ToArray();
        return true;
    }

    private bool TryReadSquads(StdVector vector, long types, bool placed, out Squad[] squads)
    {
        squads = null;
        var kind = placed ? "placed" : "enemy";
        if (!TryReadVector<PlacementOffsets>(vector, out var entries))
            return Fail($"bad {kind} vector");
        if (entries.Length > 0 && types == 0)
            return Fail("type info pointer is 0");

        var list = new List<Squad>(entries.Length);
        foreach (var entry in entries)
        {
            var slot = placed ? entry.ArmySlot : -1;
            var typeOffset = entry.TypeInfo - types;
            if (entry.Row >= GridRows || entry.Col >= GridCols || slot >= ArmySlots || entry.Count < 0 || entry.Count > MaxSquadSize)
                return Fail($"bad {kind} entry");
            if (entry.Count == 0)
                continue;
            if (typeOffset < 0 || typeOffset % TroopTypeInfoOffsets.Stride != 0 || typeOffset / TroopTypeInfoOffsets.Stride >= _troops.Count)
                return Fail($"bad {kind} troop pointer");
            list.Add(new Squad(_troops[(int)(typeOffset / TroopTypeInfoOffsets.Stride)], entry.Count, slot, entry.Row, entry.Col));
        }

        squads = list.ToArray();
        return true;
    }

    private bool TryReadCamera(out Matrix4x4 camera)
    {
        camera = default;
        var framework = Mem.Read<CameraOffsets>(GameController.IngameState.Camera.Address);
        var battle = framework.BattleCamera == 0 ? default : Mem.Read<BattleCameraOffsets>(framework.BattleCamera);
        if (framework.BattleCamera == 0 || battle.VTable != framework.VTable)
            return Fail("battle camera not found");
        camera = battle.ViewProjection;
        return IsUsable(camera) || Fail("bad battle camera matrix");
    }

    private static bool IsUsable(Matrix4x4 camera)
    {
        for (var row = 0; row < 4; row++)
        {
            for (var col = 0; col < 4; col++)
            {
                if (!float.IsFinite(camera[row, col]))
                    return false;
            }
        }

        return camera.M44 != 0;
    }

    private bool TryReadField(out Vector2 marker, out Zone? blocked)
    {
        marker = default;
        blocked = null;
        var found = false;
        var catapults = new List<Vector2>();
        foreach (var entity in GameController.Entities)
        {
            var path = entity.Metadata;
            if (path == MarkerPath)
            {
                marker = entity.GridPos;
                found = true;
            }
            else if (path == CatapultPath)
            {
                catapults.Add(entity.GridPos);
            }
        }

        if (!Expect(found, ref _noMarkerSince, "placement marker not found"))
            return false;

        var position = marker;
        blocked = catapults.Select(x => ZoneAt(position, x)).Where(x => x != null)
            .GroupBy(x => x).OrderByDescending(x => x.Count()).FirstOrDefault()?.Key;
        return true;
    }

    private static Vector2 ZoneCentre(Vector2 marker, int row, int col) =>
        new(marker.X - ZoneDepth / 2 - (row == 1 ? 0 : ZoneDepth + RowGap), marker.Y + (col - 1.5f) * (ZoneWidth + LaneGap));

    private static Zone? ZoneAt(Vector2 marker, Vector2 position)
    {
        for (var row = 0; row < GridRows; row++)
        {
            for (var col = 0; col < GridCols; col++)
            {
                var distance = Vector2.Abs(position - ZoneCentre(marker, row, col));
                if (distance.X <= (ZoneDepth + RowGap) / 2 && distance.Y <= (ZoneWidth + LaneGap) / 2)
                    return new Zone(row, col);
            }
        }

        return null;
    }

    #endregion

    #region Troops

    private bool TryLoadTroops()
    {
        if (!GameController.Files.AllFiles.TryGetValue(TroopDat, out var file) || file.Ptr == 0)
            return Fail("troop table file not found");
        if (file.Ptr == _troopFile)
            return true;

        var now = Environment.TickCount64;
        if (now < _nextTroopLoad)
            return false;
        _nextTroopLoad = now + TroopRetryMs;

        _troopFile = 0;
        var holder = Mem.Read<DatFileOffsets>(file.Ptr).Rows;
        if (holder == 0)
            return Fail("troop table holder is 0");
        var table = Mem.Read<StdVector>(holder);
        if (!TryReadVector<TroopTypeRowOffsets>(table, out var rows, MaxTroopRows) || rows.Length == 0)
            return Fail($"bad troop table span {table.Last - table.First}");

        var troops = new Dictionary<int, Troop>();
        var troopsById = new Dictionary<int, Troop>();
        for (var row = 0; row < rows.Length; row++)
        {
            var props = ReadRefIds(rows[row].Properties);
            var tags = ReadRefIds(rows[row].Tags);
            var resist = ReadRefIds(rows[row].Resistances);
            if (props == null || tags == null || resist == null)
                return Fail($"bad troop table list in row {row}");

            var troop = new Troop(row, rows[row].Id, ReadString(rows[row].Name), rows[row].Power, tags, resist, props);
            troops[row] = troop;
            troopsById.TryAdd(troop.Id, troop);
        }

        _troopBegin = table.First;
        _troops = troops;
        _troopsById = troopsById;
        _troopFile = file.Ptr;
        return true;
    }

    private HashSet<string> ReadRefIds(DatArrayOffsets array)
    {
        if (array.Count < 0 || array.Count > MaxRefs || (array.Count > 0 && array.Data == 0))
            return null;

        var ids = new HashSet<string>();
        for (var i = 0; i < array.Count; i++)
        {
            var row = Mem.Read<DatRefOffsets>(array.Data + i * Unsafe.SizeOf<DatRefOffsets>()).Row;
            if (row == 0)
                return null;
            var id = ReadString(Mem.Read<long>(row));
            if (id.Length == 0)
                return null;
            ids.Add(id);
        }

        return ids;
    }

    private string ReadString(long address) => address == 0 ? string.Empty : Mem.ReadStringU(address) ?? string.Empty;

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
        var zones = new List<int>();
        for (var row = FrontRow; row >= BackRow; row--)
        {
            for (var col = 0; col < GridCols; col++)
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
        var screen = GameController.IngameState.Camera.Size;
        var half = new Vector2(ZoneDepth * Settings.NumberSize.Value / 200f, 0);
        foreach (var item in solution.Items)
        {
            var centre = ZoneCentre(state.Marker, item.Zone.Row, item.Zone.Col);
            var z = GameController.IngameState.Data.GetTerrainHeightAt(centre);
            if (!TryProject(centre, z, state.Camera, screen, out var middle) || !TryProject(centre + half, z, state.Camera, screen, out var top)
                || !TryProject(centre - half, z, state.Camera, screen, out var bottom))
                continue;

            var height = Vector2.Distance(top, bottom) / (1 + 2 * BadgePadding);
            var placed = state.Placed.Any(x => x.Row == item.Zone.Row && x.Col == item.Zone.Col && SameTroopAndCount(x, item.Squad));
            DrawBadge(item.Squad.Slot, middle - BadgeSize(height) / 2, height, placed ? Settings.CorrectColor.Value : Settings.NumberColor.Value, BadgeBoxAlpha);
        }
    }

    private static bool TryProject(Vector2 grid, float z, Matrix4x4 camera, Vector2 screen, out Vector2 point)
    {
        var clip = Vector4.Transform(new Vector4(grid * WorldPerGrid, z, 1), camera);
        point = default;
        if (MathF.Abs(clip.W) < MinClipW)
            return false;
        point = new Vector2((clip.X / clip.W + 1) * screen.X / 2, (1 - clip.Y / clip.W) * screen.Y / 2);
        return true;
    }

    #endregion

    #region Badges

    private void DrawBadges(BattleState state, Solution solution)
    {
        var slots = ArmyPanelSlots();
        if (slots == null || slots.Count < ArmySlots)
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

    private IList<Element> ArmyPanelSlots()
    {
        if (_armySlots == null || !HasTexture(_armySlots, ArmySlotsTexture))
        {
            var panel = _window?.Children.FirstOrDefault(x => HasTexture(x, ArmyPanelTexture));
            _armySlots = panel?.FindChildRecursive(x => HasTexture(x, ArmySlotsTexture));
        }

        return _armySlots?.Children;
    }

    private static Element FindByTexture(Element element, string texture, bool visibleOnly, int maxDepth)
    {
        foreach (var child in element.Children)
        {
            if (visibleOnly && !child.IsVisibleLocal)
                continue;
            if (HasTexture(child, texture))
                return child;
            if (maxDepth > 1 && FindByTexture(child, texture, visibleOnly, maxDepth - 1) is { } found)
                return found;
        }

        return null;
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
