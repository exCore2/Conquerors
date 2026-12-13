using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Windows.Forms;
using ExileCore2;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Elements.Conquerors;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.PoEMemory.MemoryObjects.Conquerors;
using ExileCore2.Shared;
using ExileCore2.Shared.Helpers;

namespace Conquerors;

public partial class Conquerors
{
    private const int ClickPauseMinMs = 75;
    private const int ClickPauseMaxMs = 225;
    private const int StepTimeoutMs = 2000;
    private const float MouseMovedTolerance = 40f;
    private const float ZonePointOffset = 0.3f;
    private const int MaxScrolls = 30;
    private const int MaxReserveClickAttempts = 3;
    private const float SplitArrowInset = 0.25f;

    private SyncTask<bool> _automation;
    private string _abort;
    private Vector2? _cursor;
    private Func<bool> _screenOpen;

    #region Automate

    private ServerData LiveServerData => GameController.InGame ? GameController.IngameState.ServerData : null;

    private ConquerorsBattle LiveBattle => LiveServerData?.ConquerorsBattle is { Address: not 0 } battle ? battle : null;

    private ConquerorsState LiveConquerors => LiveServerData?.Conquerors is { Address: not 0 } conquerors ? conquerors : null;

    private ConquerorsBattleWindow SetupWindow() =>
        GameController.IngameState.IngameUi.ConquerorsBattleWindow is { IsVisible: true, StartBattleButton.IsVisible: true } window ? window : null;

    private ConquerorsArmyWindow ArmyWindow() =>
        GameController.IngameState.IngameUi.ConquerorsArmyWindow is { IsVisible: true } window ? window : null;

    private void UpdateAutomation()
    {
        if (Settings.AutomateHotkey.PressedOnce())
        {
            if (_automation != null)
                Stop("hotkey");
            else if (_state != null)
                _automation = RunAutomation(AutomateField);
            else if (_preplan?.Slots != null)
                _automation = RunAutomation(AutomateReserve);
            else if (_preplan == null && (AttackWindow() != null || AtlasEnemyGrid() != null))
                LogMessage($"{Name}: nothing to automate, still calculating");
            else
                LogMessage($"{Name}: nothing to automate, no battle setup screen or army window open");
        }

        PumpAutomation();
    }

    private void PumpAutomation()
    {
        if (_automation != null)
            TaskUtils.RunOrRestart(ref _automation, () => null);
    }

    private void ReleaseAutomation(string why)
    {
        if (_automation == null)
            return;
        Stop(why);
        Input.KeyUp(Keys.ShiftKey);
        Input.KeyUp(Keys.ControlKey);
        _automation = null;
        LogMessage($"{Name}: stopped, {_abort}");
    }

    private async SyncTask<bool> RunAutomation(Func<SyncTask<bool>> routine)
    {
        _abort = null;
        _cursor = null;
        var done = false;
        try
        {
            if (ReadHeldSquad() != null)
                Stop("a squad is already on the cursor");
            else
                done = await routine();
        }
        catch (Exception e)
        {
            Stop($"{e.GetType().Name}: {e.Message}");
        }

        LogMessage($"{Name}: {(done ? "done" : $"stopped, {_abort}")}");
        return done;
    }

    private bool Stop(string why)
    {
        _abort ??= why;
        return false;
    }

    private bool Stopped()
    {
        if (_abort != null)
            return true;

        if (Input.GetKeyState(Keys.Escape))
            Stop("escape");
        else if (!GameController.Window.IsForeground())
            Stop("game lost focus");
        else if (!_screenOpen())
            Stop("screen closed");
        else if (_cursor is { } cursor && Vector2.Distance(Input.MousePosition, cursor) > MouseMovedTolerance)
            Stop("mouse moved");

        return _abort != null;
    }

    private async SyncTask<bool> Pause()
    {
        var until = Environment.TickCount64 + Random.Shared.Next(ClickPauseMinMs, ClickPauseMaxMs + 1);
        do
        {
            await TaskUtils.NextFrame();
            if (Stopped())
                return false;
        } while (Environment.TickCount64 < until);

        return true;
    }

    private async SyncTask<bool> WaitFor(Func<bool> condition)
    {
        var until = Environment.TickCount64 + StepTimeoutMs;
        while (!Stopped())
        {
            if (condition())
                return true;
            if (Environment.TickCount64 >= until)
                return false;
            await TaskUtils.NextFrame();
        }

        return false;
    }

    private async SyncTask<bool> MoveTo(Vector2 point)
    {
        if (Stopped())
            return false;
        if (point == _cursor)
            return true;

        Input.SetCursorPos(GameController.Window.GetWindowRectangleTimeCache.TopLeft + point);
        _cursor = point;
        return await Pause();
    }

    private async SyncTask<bool> ClickAt(Vector2 point, Keys modifier = Keys.None)
    {
        if (!await MoveTo(point))
            return false;

        if (modifier == Keys.None)
        {
            if (Stopped())
                return false;
            Input.Click(MouseButtons.Left);
            return await Pause();
        }

        Input.KeyDown(modifier);
        try
        {
            if (!await Pause() || Stopped())
                return false;
            Input.Click(MouseButtons.Left);
            return await Pause();
        }
        finally
        {
            Input.KeyUp(modifier);
        }
    }

    #endregion

    #region AutomateReserve

    private async SyncTask<bool> AutomateReserve()
    {
        _screenOpen = () => ArmyWindow() != null;
        if (_preplan is not { } preplan)
            return Stop("still calculating");

        var targets = preplan.Chosen.OrderBy(x => x.Slot).ToArray();
        if (targets.Length == 0)
            return Stop("no army to field");
        if (ArmyWindow()?.ArmyTroops is not { Count: >= ArmySlots })
            return Stop("army grid not found");
        if (!TryReadLiveArmy(out var army))
            return Stop("army not readable");
        if (ReadSplitWindow(ReservePortraits()) != null)
            return Stop("split window already open");

        foreach (var squad in army)
        {
            if (targets.Any(x => x.Slot == squad.Slot && SameSquad(x, squad)))
                continue;
            if (ArmyCell(squad.Slot) is not { } occupied)
                return Stop("army grid not found");
            if (!await ClickAt(occupied, Keys.ControlKey))
                return false;
            if (!await WaitFor(() => TryReadLiveArmy(out var now) && now.All(x => x.Slot != squad.Slot)))
                return Stop($"slot {squad.Slot + 1} did not clear");
        }

        foreach (var target in targets)
        {
            if (InSlot(target))
                continue;
            Portrait portrait = null;
            if (!await WaitFor(() => (portrait = FindReserve(target.Troop.Id, target.Count)) != null))
                return !Stopped() && Stop(ReservePortraits().Any(x => x.TroopId == target.Troop.Id) ? $"not enough {target.Troop.Name} in reserve" : $"{target.Troop.Name} not in reserve");
            if (!TryReadLiveArmy(out army))
                return Stop("army not readable");

            var firstEmpty = Enumerable.Range(0, ArmySlots).FirstOrDefault(slot => army.All(x => x.Slot != slot), -1);
            if (target.Count == portrait.Count && target.Slot == firstEmpty && army.All(x => x.Troop.Id != target.Troop.Id) && targets.Count(x => x.Troop.Id == target.Troop.Id) == 1)
            {
                if (!await ClickReserve(target.Troop, portrait.Count, Keys.ControlKey))
                    return false;
            }
            else
            {
                if (!await PickUp(target, portrait))
                    return false;
                if (ArmyCell(target.Slot) is not { } destination)
                    return Stop("army grid not found");
                if (!await ClickAt(destination))
                    return false;
            }

            if (!await WaitFor(() => InSlot(target)))
                return Stop($"slot {target.Slot + 1} did not fill");
        }

        return true;
    }

    private async SyncTask<bool> PickUp(Squad target, Portrait portrait)
    {
        if (!await (target.Count < portrait.Count ? SplitStack(target, portrait.Count) : ClickReserve(target.Troop, portrait.Count)))
            return false;

        return await WaitFor(() => ReadHeldSquad() is { } held && held.TroopId == target.Troop.Id && held.Count == target.Count)
            || Stop($"{target.Troop.Name} was not picked up");
    }

    private async SyncTask<bool> SplitStack(Squad target, int stackCount)
    {
        if (!await ClickReserve(target.Troop, stackCount, Keys.ShiftKey))
            return false;

        SplitWindow split = null;
        if (!await WaitFor(() => (split = FindSplit(target.Troop.Id)) != null))
            return Stop($"split window did not open for {target.Troop.Name}");

        while (split.Value != target.Count)
        {
            var value = split.Value;
            var inset = split.Bar.Height * SplitArrowInset;
            var arrow = new Vector2(value > target.Count ? split.Bar.X + inset : split.Bar.Right - inset, split.Bar.Center.Y);
            if (!split.Rect.Contains(arrow))
                return Stop("split arrow outside the split window");
            if (!await ClickAt(arrow))
                return false;
            if (!await WaitFor(() => (split = FindSplit(target.Troop.Id)) != null && split.Value != value))
                return Stop(split == null ? "split window closed" : $"split count did not change from {value}");
            if (Math.Abs(split.Value - target.Count) >= Math.Abs(value - target.Count))
                return Stop($"split count went from {value} to {split.Value}, wanted {target.Count}");
        }

        if (!split.Rect.Contains(split.Confirm.Center))
            return Stop("split confirm outside the split window");

        return await ClickAt(split.Confirm.Center);
    }

    private SplitWindow FindSplit(int troopId) => ReadSplitWindow(ReservePortraits()) is { } split && split.TroopId == troopId ? split : null;

    private async SyncTask<bool> ClickReserve(Troop troop, int count, Keys modifier = Keys.None)
    {
        for (var attempt = 0; attempt < MaxReserveClickAttempts; attempt++)
        {
            if (!await ScrollIntoView(troop, count))
                return false;
            if (FindReserve(troop.Id, count) is { } aimed)
            {
                if (!await MoveTo(aimed.Rect.Center))
                    return false;
                if (FindReserve(troop.Id, count) is { } current && current.Count == count && current.Rect.Center == aimed.Rect.Center)
                    return await ClickAt(current.Rect.Center, modifier);
            }

            if (!await Pause())
                return false;
        }

        return Stop("reserve changed");
    }

    private async SyncTask<bool> ScrollIntoView(Troop troop, int count)
    {
        for (var scrolls = 0; ; scrolls++)
        {
            if (FindReserve(troop.Id, count) is not { } portrait)
                return Stop($"{troop.Name} not in reserve");
            if (ArmyWindow()?.ReserveList?.GetChildAtIndex(1)?.GetClientRect() is not { } view)
                return Stop("reserve panel not found");
            if (view.Contains(portrait.Rect.Center))
                return true;
            if (scrolls == MaxScrolls)
                return Stop("reserve portrait out of view");
            if (!await MoveTo(view.Center) || Stopped())
                return false;
            Input.VerticalScroll(portrait.Rect.Center.Y < view.Center.Y, 1);
            if (!await Pause())
                return false;
            if (!await WaitFor(() => FindReserve(troop.Id, count)?.Rect != portrait.Rect))
                return Stop("reserve portrait out of view");
        }
    }

    private Portrait FindReserve(int troopId, int count) => ReservePortraits().Where(x => x.TroopId == troopId && x.Count >= count).MinBy(x => x.Count);

    private List<Portrait> ReservePortraits()
    {
        var portraits = new List<Portrait>();
        if (ArmyWindow()?.ReserveList is { } list)
            CollectPortraits(list, portraits, true);
        return portraits;
    }

    private Vector2? ArmyCell(int slot) =>
        ArmyWindow()?.ArmyTroops is { } cells && slot >= 0 && slot < cells.Count ? cells[slot].GetClientRectCache.Center : null;

    private bool TryReadLiveArmy(out Squad[] army)
    {
        army = null;
        return LiveConquerors is { } conquerors && TryReadArmy(conquerors, true, out army);
    }

    private bool InSlot(Squad target) => TryReadLiveArmy(out var army) && army.Any(x => x.Slot == target.Slot && SameSquad(x, target));

    #endregion

    #region AutomateField

    private async SyncTask<bool> AutomateField()
    {
        _screenOpen = () => SetupWindow() != null;
        if (_state is not { } state || _solution is not { } solution)
            return Stop("still calculating");

        foreach (var item in solution.Items.OrderBy(x => x.Squad.Slot).ToArray())
        {
            if (IsPlaced(item))
                continue;

            var slots = SetupWindow()?.Army?.Troops;
            if (slots == null || slots.Count < ArmySlots)
                return Stop("army panel not found");
            if (!await ClickAt(slots[item.Squad.Slot].GetClientRectCache.Center))
                return false;

            var placed = false;
            foreach (var point in ZonePoints(item.Zone, state.Battle))
            {
                if (!await ClickAt(point))
                    return false;
                placed = await WaitFor(() => IsPlaced(item));
                if (placed)
                    break;
            }

            if (!placed)
                return Stop($"squad {item.Squad.Slot + 1} did not place");
        }

        if (!solution.Items.All(IsPlaced))
            return Stop("placement changed");

        return await PlaceSiege(state);
    }

    private async SyncTask<bool> PlaceSiege(BattleState state)
    {
        if (Catapult() is not { } catapult || SiegePlaced(catapult))
            return true;
        if (catapult.GetChildAtIndex(0) is not { } portrait)
            return Stop("siege machine portrait not found");
        if (state.Blocked is not { } zone)
            return Stop("siege zone unknown");
        if (!await ClickAt(portrait.GetClientRectCache.Center))
            return false;

        foreach (var point in ZonePoints(zone, state.Battle))
        {
            if (!await ClickAt(point))
                return false;
            if (await WaitFor(() => Catapult() is { } current && SiegePlaced(current)))
                return true;
        }

        return Stop("siege machine did not place");
    }

    private ConquerorsTroopFrame Catapult() => SetupWindow()?.Catapult is { Parent.IsVisible: true } catapult ? catapult : null;

    private static bool SiegePlaced(Element catapult) => catapult.GetChildAtIndex(0)?.GetChildAtIndex(0)?.IsVisible == true;

    private bool IsPlaced(Assignment item) =>
        LiveBattle is { } battle && TryReadFormation(battle.PlayerPlacements, true, out var placed)
        && placed.Any(x => x.Row == item.Zone.Row && x.Col == item.Zone.Col && x.Slot == item.Squad.Slot && SameTroopAndCount(x, item.Squad));

    private IEnumerable<Vector2> ZonePoints(Zone zone, ConquerorsBattle battle)
    {
        if (SetupWindow() is not { } window || GameController.IngameState.Camera.ConquerorsCamera is not { } camera)
            yield break;

        var centre = battle.CellCenter(false, zone.Row, zone.Col);
        var cell = battle.CellSize;
        var depth = new Vector2(cell.X * ZonePointOffset, 0);
        var width = new Vector2(0, cell.Y * ZonePointOffset);
        var screen = GameController.IngameState.Camera.Size;
        var button = window.StartBattleButton.GetClientRectCache;
        var panel = window.Army?.GetClientRectCache;
        var catapult = Catapult()?.Parent.GetClientRectCache;

        foreach (var grid in new[] { centre, centre + depth, centre - depth, centre + width, centre - width })
        {
            if (TryProject(grid, GameController.IngameState.Data.GetTerrainHeightAt(grid), camera, out var point)
                && point.X >= 0 && point.Y >= 0 && point.X < screen.X && point.Y < screen.Y
                && !button.Contains(point) && panel?.Contains(point) != true && catapult?.Contains(point) != true)
                yield return point;
        }
    }

    private static bool TryProject(Vector2 grid, float z, ConquerorsBattleCamera camera, out Vector2 point)
    {
        point = camera.Project(new Vector3(grid.GridToWorld(), z));
        return float.IsFinite(point.X) && float.IsFinite(point.Y);
    }

    #endregion
}
