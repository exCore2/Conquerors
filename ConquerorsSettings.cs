using System.Drawing;
using System.Windows.Forms;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;

namespace Conquerors;

public class ConquerorsSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new ToggleNode(true);
    public ListNode Goal { get; set; } = new ListNode { Values = ["Surest win", "Fewest losses"], Value = "Surest win" };

    [Menu("Melee in front, ranged in rear")]
    public ToggleNode KeepLines { get; set; } = new ToggleNode(true);
    public ColorNode NumberColor { get; set; } = new ColorNode(Color.White);
    public ColorNode CorrectColor { get; set; } = new ColorNode(Color.Lime);
    public ColorNode HeldColor { get; set; } = new ColorNode(Color.Orange);
    public RangeNode<int> NumberSize { get; set; } = new RangeNode<int>(70, 30, 100);
    public RangeNode<int> LineThickness { get; set; } = new RangeNode<int>(6, 1, 15);

    [Menu("Automate placement hotkey")]
    public HotkeyNodeV2 AutomateHotkey { get; set; } = new HotkeyNodeV2(Keys.None);

    [Menu("Show score breakdown")]
    public ToggleNode ShowBreakdown { get; set; } = new ToggleNode(false);

    [Menu("Debug: draw projected grid cells with coordinates")]
    public ToggleNode DebugCells { get; set; } = new ToggleNode(false);
}
