using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Elements.Conquerors;
using ExileCore2.PoEMemory.FilesInMemory.Conquerors;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.PoEMemory.MemoryObjects.Conquerors;
using ExileCore2.Shared.Enums;
using RectangleF = ExileCore2.Shared.RectangleF;

namespace Conquerors;

public partial class Conquerors
{
    private static readonly Zone SiegeZone = new(BackRow, 1);
    private const int MaxRounds = 24;
    private const float SlotNumberHeight = 0.48f;
    private const float SlotNumberCentre = 0.4f;
    private const float CountTextScale = 1.3f;
    private const float SplitTextScale = 2f;
    private const float SplitTextTop = 0.62f;
    private const float CountTop = 0.68f;
    private const string EnemyGridTexture = "CompositionEnemyBg.dds";
    private const int PopupSearchMs = 500;
    private static readonly string[] AtlasPopupTextures = ["AtlasMapCoWPopup.dds", "AtlasMapCoWPopupSelected.dds"];

    private Element _atlasGrid;
    private long _nextPopupSearch;
    private Squad[] _atlasEnemy;

    private List<ConquerorsMissionEnemyTroop> _siegesFrom;
    private HashSet<string> _siegeArmies;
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

    #region PreplanState

    private void ResetPreplan()
    {
        _preplan = null;
        _atlasGrid = null;
        _nextPopupSearch = 0;
        _atlasEnemy = null;
        CancelChoice();
        _choices.Clear();
        _chosen = null;
        _chooseKey = null;
        _slotsFor = null;
        _slots = null;
    }

    private void UpdatePreplan(ConquerorsBattle battle, ConquerorsState management)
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

    private bool TryReadPreplan(ConquerorsBattle battle, ConquerorsState management, out Squad[] army, out Squad[] stock, out Squad[] enemy)
    {
        army = null;
        stock = null;
        enemy = null;
        if (battle != null || management == null || !TryReadMissionEnemy(out enemy))
        {
            _noPortraitsSince = 0;
            return false;
        }

        return TryReadArmy(management, true, out army) && TryReadStock(management, army, out stock);
    }

    private bool TryReadMissionEnemy(out Squad[] enemy)
    {
        enemy = null;
        if (AttackWindow() is { } attack)
            return TryReadEnemy(attack.EnemyTroops, out enemy);

        if (AtlasEnemyGrid() is { Parent.Parent: { } section })
        {
            if (!TryReadEnemy(section.AsObject<ConquerorsMissionElement>().EnemyTroops, out enemy))
                return false;
            _atlasEnemy = enemy;
            return true;
        }

        if (_atlasEnemy == null || GameController.IngameState.IngameUi.ConquerorsArmyWindow is not { IsVisible: true })
            return false;

        enemy = _atlasEnemy;
        return true;
    }

    private ConquerorsAttackWindow AttackWindow() =>
        GameController.IngameState.IngameUi.WorldMap?.Conquerors?.AttackMissionWindow is { IsVisible: true } attack ? attack : null;

    private Element AtlasEnemyGrid()
    {
        var worldMap = GameController.IngameState.IngameUi.WorldMap;
        if (worldMap is not { IsVisible: true })
            return null;
        if (_atlasGrid != null && HasTexture(_atlasGrid, EnemyGridTexture) && _atlasGrid.IsVisible)
            return _atlasGrid;

        var now = Environment.TickCount64;
        if (now < _nextPopupSearch)
            return null;
        _nextPopupSearch = now + PopupSearchMs;
        _atlasGrid = worldMap.Children.Where(x => x.IsVisible && AtlasPopupTextures.Any(texture => HasTexture(x, texture)))
            .Select(x => x.FindChildRecursive(child => HasTexture(child, EnemyGridTexture)))
            .FirstOrDefault(x => x is { IsVisible: true });
        return _atlasGrid;
    }

    private static bool HasTexture(Element element, string texture) =>
        element.TextureName?.EndsWith(texture, StringComparison.OrdinalIgnoreCase) == true;

    private bool TryReadEnemy(IReadOnlyList<ConquerorsTroopFrame> frames, out Squad[] enemy)
    {
        var list = new List<Squad>(GridRows * GridCols);
        for (var i = 0; i < Math.Min(frames.Count, GridRows * GridCols); i++)
        {
            if (frames[i] is not { IsEmpty: false, IsVisibleLocal: true } frame || frame.TroopType is not { } type || !IsTroopRow(type))
                continue;
            if (frame.Count is > 0 and <= MaxSquadSize)
                list.Add(new Squad(ToTroop(type), frame.Count, -1, i / GridCols, i % GridCols));
        }

        enemy = list.ToArray();
        return Expect(enemy.Length > 0, ref _noPortraitsSince, "no enemy portraits read on the attack screen");
    }

    private static string ArmyKey(IEnumerable<(int Troop, int Count)> squads) =>
        string.Join(";", squads.OrderBy(x => x).Select(x => $"{x.Troop},{x.Count}"));

    private bool IsSiege(Squad[] enemy)
    {
        var rows = GameController.Files.ConquerorsMissionEnemyTroops.EntriesList;
        if (!ReferenceEquals(rows, _siegesFrom) && !TryLoadSieges(rows))
            return false;

        return _siegeArmies.Contains(ArmyKey(enemy.Select(x => (x.Troop.Row, x.Count))));
    }

    private bool TryLoadSieges(List<ConquerorsMissionEnemyTroop> rows)
    {
        if (rows.Count == 0)
            return false;

        var armies = new HashSet<string>();
        foreach (var mission in rows.GroupBy(x => x.Mission))
        {
            if (mission.Key is not { Fortified: true })
                continue;
            var squads = new List<(int Troop, int Count)>();
            foreach (var row in mission)
            {
                if (row.TroopType is not { } type)
                    return Fail("bad mission troop pointer");
                squads.Add((ToTroop(type).Row, row.Count));
            }

            armies.Add(ArmyKey(squads));
        }

        _siegeArmies = armies;
        _siegesFrom = rows;
        return true;
    }

    private bool TryReadStock(ConquerorsState management, Squad[] army, out Squad[] stock)
    {
        stock = null;
        var totals = new Dictionary<int, int>();
        foreach (var troops in management.Reserves)
        {
            if (troops is not { Count: > 0 })
                continue;
            if (troops.Count > MaxSquadSize)
                return Fail("bad reserve count");
            if (troops.Type is not { } type)
                return Fail("bad reserve troop pointer");
            totals[type.Key] = totals.GetValueOrDefault(type.Key) + troops.Count;
        }

        foreach (var squad in army)
            totals[squad.Troop.Id] = totals.GetValueOrDefault(squad.Troop.Id) + squad.Count;

        var list = new List<Squad>(totals.Count);
        foreach (var (key, count) in totals.OrderBy(x => x.Key))
        {
            if (GameController.Files.ConquerorsTroopTypes.GetByKey(key) is not { } type)
                return Fail($"unknown reserve troop key {key}");
            list.Add(new Squad(ToTroop(type), count, -1, -1, -1));
        }

        stock = list.ToArray();
        return true;
    }

    private Preplan BuildPreplan(Squad[] army, Squad[] stock)
    {
        _slots = AssignSlots(_chosen, army, _slotsFor == _chosen ? _slots : null, Settings.KeepLines.Value);
        _slotsFor = _chosen;
        var chosen = _chosen.Select((x, i) => x with { Slot = _slots[i] }).ToArray();

        RectangleF[] slots = null;
        var reserve = new List<Portrait>();
        if (GameController.IngameState.IngameUi.ConquerorsArmyWindow is { IsVisible: true } armyWindow)
        {
            slots = [];
            if (armyWindow.ArmyTroops.Count >= ArmySlots)
                slots = armyWindow.ArmyTroops.Take(ArmySlots).Select(x => x.GetClientRectCache).ToArray();
            else
                Fail("army grid not found");
            if (armyWindow.ReserveList is { } list)
                CollectPortraits(list, reserve);
        }

        var button = AttackWindow() is { } attack
            ? attack.AttackButton?.GetClientRectCache
            : GameController.IngameState.IngameUi.WorldMap?.Conquerors?.Army?.ManageButton is { IsVisible: true } manage ? manage.GetClientRectCache : null;
        return new Preplan(chosen, army, stock, slots, reserve.ToArray(), button, slots == null ? null : ReadSplitWindow(reserve), slots == null ? null : ReadHeldSquad());
    }

    private bool IsTroopRow(ConquerorsTroopType type) =>
        GameController.Files.ConquerorsTroopTypes.EntriesList.Any(x => x.Address == type.Address);

    private bool TryReadPortrait(Element element, out Troop troop, out int count)
    {
        troop = null;
        count = 0;
        if (element.AsObject<ConquerorsTroopFrame>() is not { IsEmpty: false } frame || frame.TroopType is not { } type || !IsTroopRow(type))
            return false;
        troop = ToTroop(type);
        count = frame.Count;
        return true;
    }

    private void CollectPortraits(Element element, List<Portrait> portraits, bool live = false)
    {
        foreach (var child in element.Children)
        {
            if (!child.IsVisibleLocal)
                continue;
            var frame = child.AsObject<ConquerorsTroopFrame>();
            if (TryReadPortrait(child, out var troop, out var count) && count is > 0 and <= MaxSquadSize && frame.Portrait?.IsVisibleLocal != false)
            {
                var shown = frame.Portrait ?? child;
                portraits.Add(new Portrait(troop.Id, count, live ? shown.GetClientRect() : shown.GetClientRectCache, child.Address));
            }
            else
            {
                CollectPortraits(child, portraits, live);
            }
        }
    }

    private SplitWindow ReadSplitWindow(List<Portrait> reserve)
    {
        foreach (var element in GameController.IngameState.IngameUi.Children)
        {
            if (!element.IsVisible)
                continue;
            var window = element.AsObject<ConquerorsConfirmationWindow>();
            if (window.SourceFrame is not { } source || reserve.FirstOrDefault(x => x.Frame == source.Address) is not { } portrait)
                continue;
            if (window.SliderPanel is not { } panel || window.Slider is not { } bar || panel.GetChildAtIndex(1) is not { } confirm)
                continue;

            var value = window.SliderValue;
            var max = window.SliderMax;
            if (max > 0 && max <= MaxSquadSize && value >= 0 && value <= max)
                return new SplitWindow(portrait.TroopId, value, max, panel.GetClientRectCache, bar.GetClientRect(), confirm.GetClientRect());
        }

        return null;
    }

    private HeldSquad ReadHeldSquad()
    {
        foreach (var window in GameController.IngameState.IngameUi.Children)
        {
            if (!window.IsVisible || window.GetChildAtIndex(0) is not { ChildCount: > 0 } frame)
                continue;
            if (frame.IsVisibleLocal && frame.AsObject<ConquerorsTroopFrame>().Portrait is { IsVisibleLocal: true }
                && TryReadPortrait(frame, out var troop, out var count) && count is > 0 and <= MaxSquadSize)
                return new HeldSquad(troop.Id, count);
        }

        return null;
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
        Solve(new BattleState(squads, enemy, [], siege ? SiegeZone : null, null), false, keepLines).Score;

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
