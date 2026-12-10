using Godot;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;

namespace SpireCoachProbe;

[ModInitializer(nameof(Initialize))]
public static class Probe
{
    private const string Tag = "[SpireCoachProbe]";
    private const ulong ScanIntervalMs = 200;

    private static CanvasLayer? _layer;
    private static readonly List<(CanvasItem Anchor, PanelContainer Badge)> Badges = [];
    private static string _signature = "";
    private static ulong _nextScanMs;
    private static bool _visible = true;
    private static bool _toggleHeld;

    public static void Initialize()
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        _layer = new CanvasLayer { Layer = 128, Name = "SpireCoachProbeOverlay" };
        tree.Root.CallDeferred(Node.MethodName.AddChild, _layer);
        tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(OnFrame));
        GD.Print($"{Tag} initialized");
    }

    private static void OnFrame()
    {
        try
        {
            HandleToggle();
            ulong now = Time.GetTicksMsec();
            if (now >= _nextScanMs)
            {
                _nextScanMs = now + ScanIntervalMs;
                Scan();
            }
            FollowAnchors();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"{Tag} {ex}");
        }
    }

    private static void HandleToggle()
    {
        bool down = Input.IsPhysicalKeyPressed(Key.F8);
        if (down && !_toggleHeld && _layer != null)
        {
            _visible = !_visible;
            _layer.Visible = _visible;
            GD.Print($"{Tag} overlay {(_visible ? "shown" : "hidden")}");
        }
        _toggleHeld = down;
    }

    private static void Scan()
    {
        var candidates = ReadCandidates(out string screen);
        string signature = screen + "|" + string.Join(",", candidates.Select(c => c.Label));
        if (signature == _signature)
            return;
        _signature = signature;
        if (screen != "none")
            GD.Print($"{Tag} {screen}: {string.Join(" / ", candidates.Select(c => c.Label))}");
        Rebuild(candidates);
    }

    private static List<(CanvasItem Anchor, string Label)> ReadCandidates(out string screen)
    {
        var overlay = NOverlayStack.Instance?.Peek();
        var map = NMapScreen.Instance;
        bool mapOpen = map != null && map.IsOpen;

        if (!mapOpen && overlay is NCardRewardSelectionScreen cardScreen)
        {
            screen = "card_reward";
            return FindAll<NCardHolder>(cardScreen)
                .Where(h => h.CardModel != null && h.IsVisibleInTree())
                .OrderBy(h => h.GlobalPosition.X)
                .Select(h => ((CanvasItem)h, h.CardModel!.Id.Entry))
                .ToList();
        }

        if (mapOpen)
        {
            screen = "map";
            return FindAll<NMapPoint>(map!)
                .Where(p => p.State == MapPointState.Travelable && p.Point != null)
                .OrderBy(p => p.Point!.coord.col)
                .Select(p => ((CanvasItem)p, $"({p.Point!.coord.col},{p.Point.coord.row}) {p.Point.PointType}"))
                .ToList();
        }

        screen = "none";
        return [];
    }

    private static void Rebuild(List<(CanvasItem Anchor, string Label)> candidates)
    {
        foreach (var (_, badge) in Badges)
            badge.QueueFree();
        Badges.Clear();
        if (_layer == null)
            return;

        for (int i = 0; i < candidates.Count; i++)
        {
            var (anchor, label) = candidates[i];
            var badge = MakeBadge($"#{i + 1} {label}");
            _layer.AddChild(badge);
            Badges.Add((anchor, badge));
        }
    }

    private static PanelContainer MakeBadge(string text)
    {
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.08f, 0.08f, 0.1f, 0.85f),
            BorderColor = new Color(0.95f, 0.8f, 0.3f),
        };
        style.SetBorderWidthAll(2);
        style.SetContentMarginAll(6);
        var panel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        panel.AddThemeStyleboxOverride("panel", style);
        var label = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore };
        label.AddThemeFontSizeOverride("font_size", 20);
        label.AddThemeColorOverride("font_color", Colors.White);
        panel.AddChild(label);
        return panel;
    }

    private static void FollowAnchors()
    {
        foreach (var (anchor, badge) in Badges)
        {
            if (!GodotObject.IsInstanceValid(anchor) || !anchor.IsInsideTree())
            {
                badge.Visible = false;
                continue;
            }
            badge.Visible = anchor.IsVisibleInTree();
            badge.Position = anchor.GetGlobalTransformWithCanvas().Origin + new Vector2(0, -40);
        }
    }

    private static List<T> FindAll<T>(Node start) where T : Node
    {
        var found = new List<T>();
        var stack = new Stack<Node>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is T t)
                found.Add(t);
            foreach (var child in node.GetChildren())
                stack.Push(child);
        }
        return found;
    }
}
