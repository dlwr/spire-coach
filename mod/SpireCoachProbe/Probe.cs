using HttpClient = System.Net.Http.HttpClient;
using ByteArrayContent = System.Net.Http.ByteArrayContent;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using Sts2Headless;

namespace SpireCoachProbe;

[ModInitializer(nameof(Initialize))]
public static class Probe
{
    private const string Tag = "[SpireCoachProbe]";
    private const string Server = "http://127.0.0.1:8765";
    private const ulong ScanIntervalMs = 200;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static CanvasLayer? _layer;
    private static readonly List<(CanvasItem Anchor, PanelContainer Badge)> Badges = [];
    private static string _signature = "";
    private static ulong _nextScanMs;
    private static int? _obsFormat;
    private static Task<int?>? _formatRequest;
    private static (string Signature, List<CanvasItem> Anchors, float[] P, float?[]? Dv)? _evaluated;
    // サーバーのミラーはセーブと評価を受け取った順に進むので、送信は 1 本の列に並べる
    private static Task _outbox = Task.CompletedTask;

    public static void Initialize()
    {
        var modDir = Path.Combine(Path.GetDirectoryName(OS.GetExecutablePath())!, "mods", "SpireCoachProbe");
        Vocab.Load(Path.Combine(modDir, "vocab.txt"));
        Observation.RouteSummary = true;
        var harmony = new Harmony("dlwr.spire-coach.probe");
        PatchRewards(harmony);
        harmony.Patch(AccessTools.Method(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), [typeof(SerializableRun), typeof(bool)]),
            prefix: new HarmonyMethod(typeof(Probe), nameof(OnRunSaved)));

        var tree = (SceneTree)Engine.GetMainLoop();
        _layer = new CanvasLayer { Layer = 128, Name = "SpireCoachProbeOverlay" };
        tree.Root.CallDeferred(Node.MethodName.AddChild, _layer);
        tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(OnFrame));
        tree.Root.Connect(Window.SignalName.WindowInput, Callable.From<InputEvent>(OnInput));
        GD.Print($"{Tag} initialized, vocab {Vocab.Count}");
    }

    // カード報酬の観測には、同じ報酬画面でまだ取っていない報酬も載る（エンジンの RewardsFlow と同じ情報を実機から拾う）
    private static void PatchRewards(Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(NRewardsScreen), nameof(NRewardsScreen.ShowScreen)),
            prefix: new HarmonyMethod(typeof(Probe), nameof(OnRewardsShown)));
        h.Patch(AccessTools.Method(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SelectLocalReward)),
            prefix: new HarmonyMethod(typeof(Probe), nameof(OnRewardSelected)));
    }

    private static void OnRewardsShown(RewardsSet set)
    {
        RewardsFlow.ActiveSet = set;
        RewardsFlow.ActiveChoice = null;
        RewardsFlow.Attempted.Clear();
    }

    private static void OnRewardSelected(Reward __0)
    {
        RewardsFlow.ActiveChoice = __0;
        RewardsFlow.Attempted.Add(__0);
    }

    private static void OnRunSaved(SerializableRun __0)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(__0, JsonSerializationUtility.GetTypeInfo<SerializableRun>());
        Send(async () => await Http.PostAsync($"{Server}/save", new ByteArrayContent(json)), "save");
    }

    private static void Send(Func<Task> request, string what)
    {
        _outbox = _outbox.ContinueWith(async _ =>
        {
            try
            {
                await request();
            }
            catch (Exception ex)
            {
                GD.PrintErr($"{Tag} {what} failed: {ex.Message}");
            }
        }).Unwrap();
    }

    private static void OnInput(InputEvent e)
    {
        if (e is not InputEventKey { Pressed: true, Echo: false, PhysicalKeycode: Key.F8 } || _layer == null)
            return;
        _layer.Visible = !_layer.Visible;
        GD.Print($"{Tag} overlay {(_layer.Visible ? "shown" : "hidden")}");
    }

    private static void OnFrame()
    {
        try
        {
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

    private static void Scan()
    {
        if (_evaluated is { } ev && ev.Signature == _signature)
        {
            _evaluated = null;
            Rebuild(ev.Anchors.Select((a, i) => (a, $"p {ev.P[i]:0.00}" + (ev.Dv?[i] is { } dv ? $"  ΔV {dv:+0.00;-0.00}" : ""))).ToList());
        }

        if (_obsFormat == null)
        {
            _formatRequest ??= FetchFormat();
            if (!_formatRequest.IsCompleted)
                return;
            _obsFormat = _formatRequest.Result;
            _formatRequest = null;
            if (_obsFormat == null)
                return;
            Observation.FormatOverride = _obsFormat;
            GD.Print($"{Tag} obs_format {_obsFormat}");
        }

        var (decision, anchors) = ReadDecision();
        string signature = decision == null ? "" : decision.Kind + "|" + string.Join(",", decision.Choices.Select(c => c.Label));
        if (signature == _signature)
            return;
        _signature = signature;
        Rebuild([]);
        if (decision == null)
            return;

        var obs = Observation.Build(new RunSession(), decision, labels: true);
        var s = RunSession.State;
        var unlocks = s.Players[0].UnlockState.ToSerializable();
        var meta = new Dictionary<string, object>
        {
            // エンジンは既定で全解放のランを作るので、同じシードでも幕やネオーの選択肢が変わる
            ["unlock_state"] = new Dictionary<string, object>
            {
                ["unlocked_epochs"] = unlocks.UnlockedEpochs,
                ["encounters_seen"] = unlocks.EncountersSeen.Select(id => id.ToString()).ToList(),
                ["number_of_runs"] = unlocks.NumberOfRuns,
            },
            ["character"] = s.Players[0].Character.Id.Entry,
            ["ascension"] = s.AscensionLevel,
            ["seed"] = s.Rng.StringSeed,
            ["act"] = s.CurrentActIndex,
            ["floor"] = s.TotalFloor,
            ["labels"] = decision.Choices.Select(c => c.Label).ToList(),
        };
        GD.Print($"{Tag} {decision.Kind}: {string.Join(" / ", meta["labels"] as List<string>)}");
        var frame = obs.Serialize();
        Send(() => Evaluate(signature, anchors, frame, meta), "evaluate");
    }

    private static async Task<int?> FetchFormat()
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync($"{Server}/config"));
            return doc.RootElement.GetProperty("obs_format").GetInt32();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"{Tag} server {Server} unreachable: {ex.Message}");
            _nextScanMs = Time.GetTicksMsec() + 5000;
            return null;
        }
    }

    private static async Task Evaluate(string signature, List<CanvasItem> anchors, byte[] frame, Dictionary<string, object> meta)
    {
        var content = new ByteArrayContent(frame);
        content.Headers.Add("X-Meta", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(meta)));
        var res = await Http.PostAsync($"{Server}/evaluate", content);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var p = doc.RootElement.GetProperty("p").EnumerateArray().Select(x => x.GetSingle()).ToArray();
        var dvs = doc.RootElement.GetProperty("dv");
        float?[]? dv = dvs.ValueKind == JsonValueKind.Array
            ? dvs.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetSingle() : (float?)null).ToArray()
            : null;
        GD.Print($"{Tag} V(s) {doc.RootElement.GetProperty("v").GetSingle():+0.000;-0.000} p {string.Join(" ", p.Select(x => x.ToString("0.000")))}"
                 + (dv == null ? " (ミラー不一致)" : $" ΔV {string.Join(" ", dv.Select(x => x?.ToString("+0.000;-0.000") ?? "-"))}"));
        _evaluated = (signature, anchors, p, dv);
    }

    // 候補の並びと文言はエンジンの RunSession.MapDecision / CardRewardDecision と同じにする（フレームをバイト単位で比べるため）
    private static (Decision? Decision, List<CanvasItem> Anchors) ReadDecision()
    {
        var overlay = NOverlayStack.Instance?.Peek();
        var map = NMapScreen.Instance;
        bool mapOpen = map != null && map.IsOpen;

        if (!mapOpen && overlay is NCardRewardSelectionScreen cardScreen)
            return CardRewardDecision(cardScreen);
        if (mapOpen)
            return MapDecision(map!);
        return (null, []);
    }

    private static (Decision?, List<CanvasItem>) MapDecision(NMapScreen screen)
    {
        var s = RunSession.State;
        var nodes = FindAll<NMapPoint>(screen).Where(n => n.Point != null).ToDictionary(n => n.Point!, n => n);
        var d = new Decision(DecisionKind.Map);
        var anchors = new List<CanvasItem>();
        foreach (var p in RunSessionMap.Travelable(s).OrderBy(p => p.coord.col))
        {
            if (!nodes.TryGetValue(p, out var node))
                return (null, []);
            d.Add(ActionKind.MapMove, $"→ ({p.coord.col},{p.coord.row}) {p.PointType}", () => { }, a: p);
            anchors.Add(node);
        }
        var me = s.Players[0];
        if (me.CanUseOrRemovePotions && !me.Creature.IsDead)
            foreach (var p in me.Potions.Where(p => !p.IsQueued && p.PassesCustomUsabilityCheck && p.Usage == PotionUsage.AnyTime))
                if (p.IsValidTarget(me.Creature) || p.IsValidTarget(null))
                    d.Add(ActionKind.UsePotion, "用 " + p.Id.Entry, () => { }, a: p);
        return d.Choices.Count == 0 ? (null, []) : (d, anchors);
    }

    private static (Decision?, List<CanvasItem>) CardRewardDecision(NCardRewardSelectionScreen screen)
    {
        var cards = Traverse.Create(screen).Field<IReadOnlyList<CardCreationResult>>("_options").Value;
        var alts = Traverse.Create(screen).Field<IReadOnlyList<CardRewardAlternative>>("_extraOptions").Value;
        if (cards == null || cards.Count == 0)
            return (null, []);
        var d = new Decision(DecisionKind.CardReward);
        if (RewardsFlow.ActiveSet is { } set)
            foreach (var r in RewardsFlow.Unclaimed(set, RewardsFlow.ActiveAttempted, RewardsFlow.ActiveChoice))
            {
                d.Shown.Add((r, Zone.Offer, 0));
                if (r is CardReward other)
                {
                    var z = Observation.RewardZone(set, other);
                    foreach (var c in other.Cards) d.Shown.Add((c, z, 0));
                }
            }
        var holders = FindAll<NCardHolder>(screen).Where(h => h.CardModel != null).ToList();
        var anchors = new List<CanvasItem>();
        foreach (var c in cards)
        {
            d.Add(ActionKind.PickCardReward, "拿 " + c.Card.Id.Entry, () => { }, a: c.Card);
            if (holders.FirstOrDefault(h => h.CardModel == c.Card) is not { } holder)
                return (null, []);
            anchors.Add(holder);
        }
        foreach (var alt in alts ?? [])
            d.Add(ActionKind.CardRewardAlt, alt.OptionId, () => { }, key: Vocab.Alt(alt.OptionId));
        return (d, anchors);
    }

    private static void Rebuild(List<(CanvasItem Anchor, string Label)> badges)
    {
        foreach (var (_, badge) in Badges)
            badge.QueueFree();
        Badges.Clear();
        if (_layer == null)
            return;
        foreach (var (anchor, label) in badges)
        {
            var badge = MakeBadge(label);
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
