using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using GameOffsets2.Native;
using static Conquerors.ConquerorsOffsets;
using RectangleF = ExileCore2.Shared.RectangleF;

namespace Conquerors;

public partial class Conquerors
{
    private const string EnemyGridTexture = "CompositionEnemyBg.dds";
    private const string ReserveTexture = "ReserveBg.dds";
    private const string MissionEnemyDat = "Data/Balance/ConquerorsMissionEnemyTroops.dat";
    private const int MaxMissionEnemies = 5000;
    private static readonly Zone SiegeZone = new(BackRow, 1);
    private const int MaxReserve = 256;
    private const int MaxRounds = 24;
    private const int WindowSearchDepth = 11;
    private const float SlotNumberHeight = 0.48f;
    private const float SlotNumberCentre = 0.4f;
    private const float CountTextScale = 1.3f;
    private const float SplitTextScale = 2f;
    private const float SplitTextTop = 0.62f;
    private const float CountTop = 0.68f;

    private Element _enemyGrid;
    private long _missionFile;
    private HashSet<string> _siegeArmies;
    private Element _armyBar;
    private Element _reserve;
    private Element _armyGrid;
    private long _nextPreplanSearch;
    private long _noPortraitsSince;
    private Preplan _preplan;
    private readonly Dictionary<string, Squad[]> _choices = new();
    private Task<Squad[]> _choosing;
    private CancellationTokenSource _cancelChoosing;
    private Squad[] _chosen;
    private string _chooseKey;
    private string _choosingKey;
    private Squad[] _slotsFor;
    private int[] _slots;

    #region Prepla nState

    private void ResetPreplan()
    {
        _enemyGrid = null;
        _armyBar = null;
        _reserve = null;
        _armyGrid = null;
        _nextPreplanSearch = 0;
        _preplan = null;
        CancelChoice();
        _choices.Clear();
        _chosen = null;
        _chooseKey = null;
        _slotsFor = null;
        _slots = null;
    }

    private void UpdatePreplan(MechanicHandler battle, MechanicHandler management)
    {
        _preplan = null;
        if (!TryReadPreplan(battle, management, out var army, out var stock, out var enemy))
        {
            UpdateChoice(null, null, false);
            return;
        }

        UpdateChoice(stock, enemy, IsSiege(enemy));
        if (_chosen != null)
            _preplan = BuildPreplan(army, stock);
    }

    private bool TryReadPreplan(MechanicHandler battle, MechanicHandler management, out Squad[] army, out Squad[] stock, out Squad[] enemy)
    {
        army = null;
        stock = null;
        enemy = null;
        if (battle != null || management == null || !IsPreplanOpen())
        {
            _noPortraitsSince = 0;
            return false;
        }

        if (management.Address == 0)
            return Fail("management handler pointer is 0");

        return TryLoadTroops() && TryReadEnemy(out enemy) && TryReadStateAddress(management.Address, out var state)
            && TryReadArmy(state, true, out army) && TryReadStock(state, army, out stock);
    }

    private bool IsPreplanOpen()
    {
        var popup = IsOpen(_enemyGrid, EnemyGridTexture) && IsOpen(_armyBar, ArmySlotsTexture);
        var armyWindow = IsOpen(_reserve, ReserveTexture) && IsOpen(_armyGrid, ArmySlotsTexture);
        var now = Environment.TickCount64;
        if ((!popup || !armyWindow) && now >= _nextPreplanSearch)
        {
            _nextPreplanSearch = now + WindowSearchMs;
            if (!popup)
                (_enemyGrid, _armyBar) = FindPopupParts();
            if (_enemyGrid != null && !armyWindow)
                (_reserve, _armyGrid) = FindWindowParts(ReserveTexture);
        }

        return IsOpen(_enemyGrid, EnemyGridTexture);
    }

    private (Element Anchor, Element Slots) FindPopupParts()
    {
        var worldMap = GameController.IngameState.IngameUi.WorldMap;
        return worldMap is { IsVisible: true } && IsMissionsMap(worldMap) ? FindParts(worldMap, EnemyGridTexture) : default;
    }

    private static bool IsMissionsMap(Element worldMap) =>
        worldMap.Children.Any(x => x.IsVisible && x.ChildCount >= 2 && x.GetChildAtIndex(1)?.Text?.Trim() == "Missions");

    private (Element Anchor, Element Slots) FindWindowParts(string anchorTexture)
    {
        foreach (var window in GameController.IngameState.IngameUi.Children)
        {
            if (window.IsVisible && FindParts(window, anchorTexture) is { Anchor: not null } parts)
                return parts;
        }

        return default;
    }

    private static (Element Anchor, Element Slots) FindParts(Element window, string anchorTexture) =>
        FindByTexture(window, anchorTexture, true, WindowSearchDepth) is { } anchor
            ? (anchor, FindByTexture(window, ArmySlotsTexture, true, WindowSearchDepth))
            : default;

    private static bool IsOpen(Element element, string texture) => element != null && HasTexture(element, texture) && element.IsVisible;

    private bool TryGetTroop(long row, out Troop troop)
    {
        troop = null;
        var offset = row - _troopBegin;
        return offset >= 0 && offset < (long)_troops.Count * TroopTypeRowOffsets.Stride && offset % TroopTypeRowOffsets.Stride == 0
            && _troops.TryGetValue((int)(offset / TroopTypeRowOffsets.Stride), out troop);
    }

    private bool TryReadPortrait(Element element, out Troop troop, out int count)
    {
        var portrait = Mem.Read<TroopPortraitOffsets>(element.Address);
        count = portrait.Count;
        return TryGetTroop(portrait.TroopRow, out troop);
    }

    private bool TryReadEnemy(out Squad[] enemy)
    {
        var list = new List<Squad>(GridRows * GridCols);
        var lanes = _enemyGrid.Children;
        for (var i = 0; i < Math.Min(lanes.Count, GridRows * GridCols); i++)
        {
            if (lanes[i].ChildCount == 0)
                continue;
            var portrait = lanes[i].GetChildAtIndex(0);
            if (portrait == null || !portrait.IsVisibleLocal || !TryReadPortrait(portrait, out var troop, out var count))
                continue;
            if (count > 0 && count <= MaxSquadSize)
                list.Add(new Squad(troop, count, -1, i / GridCols, i % GridCols));
        }

        enemy = list.ToArray();
        return Expect(enemy.Length > 0, ref _noPortraitsSince, "no enemy portraits read on the attack screen");
    }

    private static string ArmyKey(IEnumerable<(int Troop, int Count)> squads) =>
        string.Join(";", squads.OrderBy(x => x).Select(x => $"{x.Troop},{x.Count}"));

    private bool IsSiege(Squad[] enemy)
    {
        if (!GameController.Files.AllFiles.TryGetValue(MissionEnemyDat, out var file) || file.Ptr == 0)
            return Fail("mission enemy table file not found");
        if (file.Ptr != _missionFile && !TryLoadSieges(file.Ptr))
            return false;

        return _siegeArmies.Contains(ArmyKey(enemy.Select(x => (x.Troop.Row, x.Count))));
    }

    private bool TryLoadSieges(long file)
    {
        var holder = Mem.Read<DatFileOffsets>(file).Rows;
        if (holder == 0 || !TryReadVector<MissionEnemyRowOffsets>(Mem.Read<StdVector>(holder), out var rows, MaxMissionEnemies))
            return Fail("bad mission enemy table");

        var armies = new HashSet<string>();
        foreach (var mission in rows.GroupBy(x => x.Mission))
        {
            if (mission.Key == 0 || Mem.Read<MissionRowOffsets>(mission.Key).Fortified != 1)
                continue;
            var squads = new List<(int Troop, int Count)>();
            foreach (var row in mission)
            {
                if (!TryGetTroop(row.TroopRow, out var troop))
                    return Fail("bad mission troop pointer");
                squads.Add((troop.Row, row.Count));
            }

            armies.Add(ArmyKey(squads));
        }

        _siegeArmies = armies;
        _missionFile = file;
        return true;
    }

    private bool TryReadStock(long state, Squad[] army, out Squad[] stock)
    {
        stock = null;
        if (!TryReadVector<ReserveEntryOffsets>(Mem.Read<ConquerorsStateOffsets>(state).Reserve, out var reserve, MaxReserve))
            return Fail("bad reserve vector");

        var totals = new Dictionary<int, int>();
        foreach (var entry in reserve)
        {
            if (entry.Count == 0)
                continue;
            if (entry.Count > MaxSquadSize)
                return Fail("bad reserve count");
            if (!TryGetTroop(entry.TroopRow, out var troop))
                return Fail("bad reserve troop pointer");
            totals[troop.Id] = totals.GetValueOrDefault(troop.Id) + (int)entry.Count;
        }

        foreach (var squad in army)
            totals[squad.Troop.Id] = totals.GetValueOrDefault(squad.Troop.Id) + squad.Count;

        stock = totals.OrderBy(x => x.Key).Select(x => new Squad(_troopsById[x.Key], x.Value, -1, -1, -1)).ToArray();
        return true;
    }

    private Preplan BuildPreplan(Squad[] army, Squad[] stock)
    {
        _slots = AssignSlots(_chosen, army, _slotsFor == _chosen ? _slots : null, Settings.KeepLines.Value);
        _slotsFor = _chosen;
        var chosen = _chosen.Select((x, i) => x with { Slot = _slots[i] }).ToArray();

        RectangleF[] slots = null;
        var reserve = new List<Portrait>();
        if (IsOpen(_reserve, ReserveTexture))
        {
            slots = [];
            if (IsOpen(_armyGrid, ArmySlotsTexture) && _armyGrid.ChildCount >= ArmySlots)
                slots = _armyGrid.Children.Take(ArmySlots).Select(x => x.GetClientRectCache).ToArray();
            else
                Fail("army grid not found");
            CollectPortraits(_reserve, reserve);
        }

        var button = IsOpen(_armyBar, ArmySlotsTexture) ? _armyBar.Parent?.GetChildAtIndex(0)?.GetClientRectCache : null;
        return new Preplan(chosen, army, stock, slots, reserve.ToArray(), button, slots == null ? null : ReadSplitWindow(reserve), slots == null ? null : ReadHeldSquad());
    }

    private SplitWindow ReadSplitWindow(List<Portrait> reserve)
    {
        foreach (var window in GameController.IngameState.IngameUi.Children)
        {
            if (!window.IsVisible)
                continue;
            var source = Mem.Read<SplitWindowOffsets>(window.Address).SourceFrame;
            var portrait = reserve.FirstOrDefault(x => x.Frame == source);
            if (portrait == null || window.ChildCount == 0)
                continue;

            if (window.GetChildAtIndex(0) is not { ChildCount: > 0 } panel || panel.GetChildAtIndex(0) is not { } bar)
                continue;

            var slider = Mem.Read<SplitSliderOffsets>(bar.Address);
            if (slider.Max > 0 && slider.Max <= MaxSquadSize && slider.Value >= 0 && slider.Value <= slider.Max)
                return new SplitWindow(portrait.TroopId, slider.Value, slider.Max, panel.GetClientRectCache);
        }

        return null;
    }

    private HeldSquad ReadHeldSquad()
    {
        foreach (var window in GameController.IngameState.IngameUi.Children)
        {
            if (!window.IsVisible || window.ChildCount == 0)
                continue;
            if (window.GetChildAtIndex(0) is not { ChildCount: > 0 } frame)
                continue;
            var portrait = frame.GetChildAtIndex(0);
            if (portrait == null || !portrait.IsVisibleLocal || !TryReadPortrait(portrait, out var troop, out var count))
                continue;
            if (count > 0 && count <= MaxSquadSize)
                return new HeldSquad(troop.Id, count);
        }

        return null;
    }

    private void CollectPortraits(Element element, List<Portrait> portraits)
    {
        foreach (var child in element.Children)
        {
            if (!child.IsVisibleLocal)
                continue;
            if (TryReadPortrait(child, out var troop, out _))
                portraits.Add(new Portrait(troop.Id, child.GetClientRectCache, element.Address));
            else
                CollectPortraits(child, portraits);
        }
    }

    private static bool SameSquad(Squad a, Squad b) => a.Troop.Id == b.Troop.Id && a.Count == b.Count;

    private static int[] AssignSlots(Squad[] chosen, Squad[] army, int[] previous, bool keepLines)
    {
        var slots = Enumerable.Repeat(-1, chosen.Length).ToArray();
        var taken = new bool[ArmySlots];

        void Take(int index, int slot)
        {
            slots[index] = slot;
            taken[slot] = true;
        }

        int First(Squad squad) => keepLines ? (FrontRow - Line(squad.Troop)) * GridCols : 0;
        var span = keepLines ? GridCols : ArmySlots;

        foreach (var squad in army)
        {
            var matches = Enumerable.Range(0, chosen.Length)
                .Where(i => slots[i] < 0 && SameSquad(chosen[i], squad) && squad.Slot >= First(squad) && squad.Slot < First(squad) + span).ToArray();
            if (matches.Length > 0)
                Take(matches.OrderByDescending(i => previous?[i] == squad.Slot).First(), squad.Slot);
        }

        for (var i = 0; previous != null && i < chosen.Length; i++)
        {
            if (slots[i] < 0 && !taken[previous[i]])
                Take(i, previous[i]);
        }

        for (var i = 0; i < chosen.Length; i++)
        {
            if (slots[i] < 0)
                Take(i, Array.IndexOf(taken, false, First(chosen[i])));
        }

        return slots;
    }

    #endregion

    #region Choose

    private void UpdateChoice(Squad[] stock, Squad[] enemy, bool siege)
    {
        if (stock != null)
        {
            var key = string.Join(";", stock.Select(x => $"{x.Troop.Id},{x.Count}"))
                + "|" + string.Join(";", enemy.Select(x => $"{x.Row},{x.Col},{x.Troop.Row},{x.Count}"))
                + $"|{Settings.KeepLines.Value}|{siege}";
            if (key != _chooseKey)
            {
                CancelChoice();
                _chooseKey = key;
                _chosen = _choices.GetValueOrDefault(key);
            }
        }

        if (_choosing is { IsCompleted: true } chosen)
        {
            _choosing = null;
            _cancelChoosing = null;
            if (chosen.IsCompletedSuccessfully)
                _chosen = _choices[_chooseKey] = chosen.Result;
            else
                Fail($"choose failed: {chosen.Exception?.GetBaseException().Message}");
        }

        if (stock == null || _chosen != null || _choosing != null || _choosingKey == _chooseKey)
            return;
        _choosingKey = _chooseKey;
        _cancelChoosing = new CancellationTokenSource();
        var token = _cancelChoosing.Token;
        var keepLines = Settings.KeepLines.Value;
        _choosing = Task.Run(() => Choose(stock, enemy, keepLines, siege, token), token);
    }

    private void CancelChoice()
    {
        _cancelChoosing?.Cancel();
        _cancelChoosing = null;
        _choosing = null;
        _choosingKey = null;
    }

    private static Squad[] Choose(Squad[] stock, Squad[] enemy, bool keepLines, bool siege, CancellationToken token)
    {
        var parts = new int[stock.Length];
        foreach (var line in Enumerable.Range(0, stock.Length).GroupBy(i => Pool(stock[i].Troop, keepLines)))
        {
            foreach (var i in line.OrderByDescending(i => (long)stock[i].Count * stock[i].Troop.Power).Take(Capacity(line.Key, keepLines, siege)))
                parts[i] = 1;
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = token };
        var score = Score(Split(stock, parts), enemy, keepLines, siege);
        for (var round = 0; round < MaxRounds; round++)
        {
            token.ThrowIfCancellationRequested();
            var neighbours = Neighbours(stock, parts, keepLines, siege).ToArray();
            var fills = neighbours.Where(x => x.Sum() > parts.Sum()).ToArray();
            if (fills.Length > 0)
                neighbours = fills;
            if (neighbours.Length == 0)
                break;
            var scores = new (float Main, float Other)[neighbours.Length];
            Parallel.For(0, neighbours.Length, options, i => scores[i] = Score(Split(stock, neighbours[i]), enemy, keepLines, siege));
            var best = 0;
            for (var i = 1; i < scores.Length; i++)
            {
                if (Beats(scores[i], scores[best]))
                    best = i;
            }

            if (fills.Length == 0 && !Beats(scores[best], score))
                break;
            parts = neighbours[best];
            score = scores[best];
        }

        return Split(stock, parts);
    }

    private static int Pool(Troop troop, bool keepLines) => keepLines ? Line(troop) : 0;

    private static int Capacity(int line, bool keepLines, bool siege) =>
        keepLines ? GridCols - (siege && line == SiegeZone.Row ? 1 : 0) : ArmySlots - (siege ? 1 : 0);

    private static (float Main, float Other) Score(Squad[] squads, Squad[] enemy, bool keepLines, bool siege) =>
        Solve(new BattleState(squads, enemy, [], siege ? SiegeZone : null, default, default), false, keepLines).Score;

    private static Squad[] Split(Squad[] stock, int[] parts)
    {
        var squads = new List<Squad>(ArmySlots);
        for (var i = 0; i < stock.Length; i++)
        {
            for (var part = 0; part < parts[i]; part++)
            {
                var count = stock[i].Count / parts[i] + (part < stock[i].Count % parts[i] ? 1 : 0);
                squads.Add(new Squad(stock[i].Troop, count, squads.Count, -1, -1));
            }
        }

        return squads.ToArray();
    }

    private static IEnumerable<int[]> Neighbours(Squad[] stock, int[] parts, bool keepLines, bool siege)
    {
        var used = new int[GridRows];
        for (var i = 0; i < stock.Length; i++)
            used[Pool(stock[i].Troop, keepLines)] += parts[i];

        for (var add = 0; add < stock.Length; add++)
        {
            if (parts[add] >= stock[add].Count)
                continue;
            var line = Pool(stock[add].Troop, keepLines);
            var room = used[line] < Capacity(line, keepLines, siege);
            if (room)
                yield return Moved(parts, add, -1);
            for (var drop = 0; drop < stock.Length; drop++)
            {
                if (drop != add && parts[drop] > 0 && (room || Pool(stock[drop].Troop, keepLines) == line))
                    yield return Moved(parts, add, drop);
            }
        }
    }

    private static int[] Moved(int[] parts, int add, int drop)
    {
        var next = (int[])parts.Clone();
        next[add]++;
        if (drop >= 0)
            next[drop]--;
        return next;
    }

    #endregion

    #region Preplan Drawing

    private void DrawPreplan(Preplan view)
    {
        var pending = view.Chosen.Where(x => !view.Army.Any(y => y.Slot == x.Slot && SameSquad(x, y))).OrderBy(x => x.Slot).ToArray();
        if (view.Slots is { } slots)
        {
            if (slots.Length == ArmySlots)
                DrawArmySlots(view, slots, pending);
            DrawReserve(view.Reserve, pending);
            if (view.Split is { } split)
                DrawSplitHint(split, pending);
        }
        else if (view.Button is { } button && (pending.Length > 0 || view.Army.Length != view.Chosen.Length))
        {
            Graphics.DrawFrame(button, Settings.NumberColor.Value, Settings.LineThickness.Value);
        }
    }

    private void DrawSplitHint(SplitWindow split, Squad[] pending)
    {
        var wanted = pending.Where(x => x.Troop.Id == split.TroopId && x.Count <= split.Max).ToArray();
        if (wanted.Length == 0)
            return;

        var squad = wanted.FirstOrDefault(x => x.Count == split.Value) ?? wanted[0];
        var color = squad.Count == split.Value ? Settings.CorrectColor.Value : Settings.NumberColor.Value;
        using (Graphics.SetTextScale(SplitTextScale))
        {
            var text = $"Select {squad.Count}";
            var position = new Vector2(split.Rect.Center.X, split.Rect.Y + split.Rect.Height * SplitTextTop);
            Graphics.DrawTextWithBackground(text, position, color, FontAlign.Center, Color.Black);
        }
    }

    private void DrawArmySlots(Preplan view, RectangleF[] slots, Squad[] pending)
    {
        var wrong = view.Army.Where(x => !view.Chosen.Any(y => y.Slot == x.Slot && SameSquad(x, y))).ToList();
        var open = pending.ToList();
        foreach (var squad in wrong.ToArray())
        {
            var here = open.FirstOrDefault(x => x.Slot == squad.Slot && x.Troop.Id == squad.Troop.Id);
            if (here == null)
                continue;
            open.Remove(here);
            wrong.Remove(squad);
        }

        var moves = wrong.SelectMany(x => open.Where(y => y.Troop.Id == x.Troop.Id).Select(y => (From: x, To: y)))
            .OrderBy(x => Math.Abs(x.From.Count - x.To.Count)).ThenBy(x => x.To.Slot).ToArray();
        foreach (var (from, to) in moves)
        {
            if (!wrong.Contains(from) || !open.Contains(to))
                continue;
            wrong.Remove(from);
            open.Remove(to);
            var rect = slots[from.Slot];
            DrawBadge(to.Slot, new Vector2(rect.X, rect.Y), rect.Height * BadgeHeight, Settings.NumberColor.Value, BadgeBoxAlpha);
        }

        foreach (var squad in wrong)
            Graphics.DrawBox(slots[squad.Slot], Color.FromArgb(BenchedAlpha, Color.Black));

        Squad destination = null;
        if (view.Held is { } held)
        {
            var same = pending.Where(x => x.Troop.Id == held.TroopId).ToArray();
            destination = same.FirstOrDefault(x => x.Count == held.Count) ?? same.FirstOrDefault();
        }

        foreach (var squad in view.Chosen)
        {
            var rect = slots[squad.Slot];
            var color = squad == destination ? Settings.HeldColor.Value
                : pending.Contains(squad) ? Settings.NumberColor.Value
                : Settings.CorrectColor.Value;
            var height = rect.Height * SlotNumberHeight;
            var centre = new Vector2(rect.Center.X, rect.Y + rect.Height * SlotNumberCentre);
            DrawBadge(squad.Slot, centre - BadgeSize(height) / 2, height, color, BadgeBoxAlpha);

            if (!pending.Contains(squad) || squad.Count >= view.Stock.First(x => x.Troop.Id == squad.Troop.Id).Count)
                continue;
            using (Graphics.SetTextScale(CountTextScale))
                Graphics.DrawTextWithBackground(squad.Count.ToString(), new Vector2(rect.Center.X, rect.Y + rect.Height * CountTop), color, FontAlign.Center, Color.FromArgb(BadgeBoxAlpha, Color.Black));
        }
    }

    private void DrawReserve(Portrait[] portraits, Squad[] pending)
    {
        foreach (var portrait in portraits)
        {
            var height = portrait.Rect.Height * BadgeHeight;
            if (height <= 0)
                continue;

            var origin = new Vector2(portrait.Rect.X, portrait.Rect.Y);
            foreach (var squad in pending.Where(x => x.Troop.Id == portrait.TroopId))
            {
                DrawBadge(squad.Slot, origin, height, Settings.NumberColor.Value, BadgeBoxAlpha);
                origin.X += BadgeSize(height).X + height * BadgePadding;
            }
        }
    }

    #endregion
}
