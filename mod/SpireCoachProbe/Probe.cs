using HttpClient = System.Net.Http.HttpClient;
using ByteArrayContent = System.Net.Http.ByteArrayContent;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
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

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static CanvasLayer? _layer;
    private static Label? _status;
    // 評価を頼んだ画面・サーバーが今評価している画面・評価できなかった画面（評価は別スレッドで進む）
    private static volatile string? _awaiting, _running, _failed, _runningWhat;
    private static ulong _runningSinceMs;
    private static readonly List<(CanvasItem Anchor, PanelContainer Badge, int Stack)> Badges = [];
    private static string _signature = "";
    private static ulong _nextScanMs;
    private static int? _obsFormat;
    private static string? _obsFormatFor;
    private static Task<int?>? _formatRequest;
    private static (string Signature, List<CanvasItem> Anchors, List<string> Labels, float?[] P, float?[]? Dv)? _evaluated;
    // 一度評価した画面に戻ったときはサーバーに聞き直さない（セーブが書かれたら捨てる）
    private static readonly Dictionary<string, (float?[] P, float?[]? Dv)> Evaluated = [];
    private static readonly List<string?> CombatTargets = [];
    // 同じ札（強化・エンチャント・コストまで同じ）が手札に何枚あっても手は同じなので、モデルが札ごとに分けた確率を足して見せる
    private static readonly Dictionary<CanvasItem, string> SameCard = [];
    private static byte[] _combatState = [];
    // サーバーのミラーはセーブと評価を受け取った順に進むので、送信は 1 本の列に並べる
    private static Task _outbox = Task.CompletedTask;

    public static void Initialize()
    {
        StartServer();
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
        _status = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, Position = new Vector2(24, 120) };
        _status.AddThemeFontSizeOverride("font_size", 20);
        _status.AddThemeColorOverride("font_color", new Color(0.95f, 0.8f, 0.3f));
        _status.AddThemeColorOverride("font_outline_color", Colors.Black);
        _status.AddThemeConstantOverride("outline_size", 6);
        _layer.AddChild(_status);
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
        Evaluated.Clear();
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
                GD.PrintErr($"{Tag} {what} failed: {ex.Message} ({ex.GetBaseException().Message})");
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
            ShowStatus();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"{Tag} {ex}");
        }
    }

    private static void ShowStatus()
    {
        if (_status == null || string.IsNullOrEmpty(_signature))
        {
            if (_status != null) _status.Visible = false;
            return;
        }
        _status.Visible = true;
        if (_failed == _signature)
            _status.Text = "AlphaDefect: この画面は評価できませんでした";
        else if (_running == _signature)
            _status.Text = $"AlphaDefect: {_runningWhat}… {(Time.GetTicksMsec() - _runningSinceMs) / 1000}秒";
        else if (_awaiting == _signature)
            _status.Text = "AlphaDefect: 前の画面の評価を待っています…";
        else
            _status.Visible = false;
    }

    private static void Scan()
    {
        if (_evaluated is { } ev && ev.Signature == _signature)
        {
            _evaluated = null;
            _awaiting = null;
            Evaluated[ev.Signature] = (ev.P, ev.Dv);
            // 同じ種類の敵が 2 体いると対象の文言が同じになるので、対象は表示名（#n 付き）で見分ける
            bool combat = ev.Signature.StartsWith("Combat");
            var merged = ev.P.Select((v, i) => v == null || !SameCard.TryGetValue(ev.Anchors[i], out var k) ? v
                : ev.P.Select((w, j) => (w, j)).Where(y => y.w != null && ev.Labels[y.j] == ev.Labels[i] && SameCard.GetValueOrDefault(ev.Anchors[y.j]) == k
                    && (!combat || CombatTargets.ElementAtOrDefault(y.j) == CombatTargets.ElementAtOrDefault(i))).Sum(y => y.w)).ToArray();
            ev = ev with { P = merged };
            // 占いは候補が 200 近くあるので、上位 3 つだけ出す
            float? top = ev.Labels.Any(l => l.StartsWith("小 (")) ? ev.P.Where(v => v != null).OrderByDescending(v => v).Take(3).Last() : null;
            Rebuild(ev.Anchors.Select((a, i) => (a, i)).Where(x => ev.P[x.i] != null && !(ev.P[x.i] < top))
                .GroupBy(x => ev.Signature.StartsWith("Combat") && CombatTargets.ElementAtOrDefault(x.i) != null ? (object)x.a : x.i).Select(g => g.Count() == 1 ? g.First() : (a: g.First().a, i: -1))
                .Select(x => x.i < 0 ? (x.a, TargetedBadge(ev.Anchors, ev.Labels, ev.P, x.a)) : (x.a, x.a is NPotionHolder
                    // ポーション枠は横に詰まっているので、枠の幅に収まるよう 2 行にする
                    ? (ev.Labels[x.i].StartsWith("用") ? "用" : "捨") + $" {ev.P[x.i]:0.00}" + (ev.Dv?[x.i] is { } pdv ? $"\nΔ{pdv:+0.00;-0.00}" : "")
                    : (top == null ? "p" : ev.Labels[x.i][..1]) + $" {ev.P[x.i]:0.00}" + (ev.Dv?[x.i] is { } dv ? $"  ΔV {dv:+0.00;-0.00}" : ""))).ToList());
        }

        // 重みはキャラごとに違い、観測の形式も重みごとに違う
        if (RunSession.State?.Players.FirstOrDefault()?.Character.Id.Entry is not { } character)
            return;
        if (_obsFormat == null || _obsFormatFor != character)
        {
            _formatRequest ??= FetchFormat(character);
            if (!_formatRequest.IsCompleted)
                return;
            _obsFormat = _formatRequest.Result;
            _formatRequest = null;
            if (_obsFormat == null)
                return;
            _obsFormatFor = character;
            Observation.FormatOverride = _obsFormat;
            Evaluated.Clear();
            _signature = "";
            GD.Print($"{Tag} {character} obs_format {_obsFormat}");
        }

        var (decision, anchors, byLabel, required) = ReadDecision();
        string signature = decision == null ? "" : decision.Kind + "|" + decision.Context + "|" + string.Join(",", decision.Choices.Select(c => c.Label));
        if (signature == _signature)
            return;
        _signature = signature;
        Rebuild([]);
        if (decision == null)
            return;
        if (Evaluated.TryGetValue(signature, out var known))
        {
            _evaluated = (signature, anchors, decision.Choices.Select(c => c.Label).ToList(), known.P, known.Dv);
            return;
        }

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
        // フレームを作らない画面は、候補の文言とプレイヤーだけ送り、サーバーのミラーのフレームで評価してもらう
        var content = byLabel != null
            ? new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
                {
                    ["kind"] = byLabel,
                    ["labels"] = (meta["labels"] as List<string>)!.Take(required).ToList(),
                    ["optional"] = (meta["labels"] as List<string>)!.Skip(required).ToList(),
                    ["combat"] = CombatManager.Instance.IsInProgress,
                    ["picked"] = decision.Selected,
                    // 戦闘中はプレイヤーのセーブ形式の一部（ポーションなど）が実機とエンジンで食い違うので、戦闘の状態で見分けてもらう
                    [CombatManager.Instance.IsInProgress ? "state" : "player"] = CombatManager.Instance.IsInProgress
                        ? JsonDocument.Parse(byLabel == "COMBAT" ? _combatState : StateProbe.Json(new RunSession(), null)).RootElement
                        : PlayerSnapshot(s.Players[0]),
                }))
            : new ByteArrayContent(Observation.Build(new RunSession(), decision, labels: true).Serialize());
        if (byLabel != null)
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        _awaiting = signature;
        Send(async () =>
        {
            // 順番待ちのあいだに画面が変わっていたら、古い画面は評価しない
            if (_signature != signature)
                return;
            _running = signature;
            _runningWhat = "評価中";
            _runningSinceMs = Time.GetTicksMsec();
            try
            {
                if (await Evaluate(signature, anchors, content, meta) is not { } evaluated)
                    _failed = signature;
                else if (evaluated.Id != null)
                {
                    _awaiting = signature;
                    Send(() => DeltaV(signature, anchors, (meta["labels"] as List<string>)!, evaluated.P, evaluated.Id), "deltav");
                }
            }
            catch
            {
                _failed = signature;
                throw;
            }
            finally
            {
                _running = null;
            }
        }, "evaluate");
    }

    // 対象を選ぶカードやポーションは、対象ごとの確率を足して 1 つのバッジにし、いちばん良い対象を添える
    private static string TargetedBadge(List<CanvasItem> anchors, List<string> labels, float?[] p, CanvasItem anchor)
    {
        var mine = anchors.Select((a, i) => (a, i)).Where(x => x.a == anchor && p[x.i] != null).Select(x => x.i).ToList();
        int best = mine.MaxBy(i => p[i]!.Value);
        string head = anchor is NPotionHolder ? "用" : "p";
        return $"{head} {mine.Sum(i => p[i]!.Value):0.00}\n→{CombatTargets.ElementAtOrDefault(best) ?? "?"} {p[best]:0.00}";
    }

    // 推論サーバーが動いていなければ、リポジトリの serve.ps1 で立ち上げる（ゲームを閉じても残し、次の起動で使い回す）
    private static void StartServer()
    {
        var script = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "ghq", "github.com", "dlwr", "spire-coach", "serve.ps1");
        try
        {
            using (var probe = new System.Net.Sockets.TcpClient())
                if (probe.ConnectAsync("127.0.0.1", 8765).Wait(300))
                    return;
            if (!File.Exists(script))
            {
                GD.Print($"{Tag} サーバーの起動スクリプトがない: {script}");
                return;
            }
            // Steam はゲームの子プロセスが残っている間は起動中とみなすので、WMI に作らせて親子関係を切る
            var serve = $"powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"";
            var detach = "$si = New-CimInstance -ClassName Win32_ProcessStartup -ClientOnly -Property @{ShowWindow=[uint16]0}; " +
                $"Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{CommandLine='{serve}'; ProcessStartupInformation=$si}}";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
                $"-NoProfile -EncodedCommand {Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(detach))}") { UseShellExecute = false, CreateNoWindow = true });
            GD.Print($"{Tag} サーバーを起動した: {script}");
        }
        catch (Exception ex)
        {
            GD.Print($"{Tag} サーバーを起動できなかった: {ex.GetBaseException().Message}");
        }
    }

    private static async Task<int?> FetchFormat(string character)
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync($"{Server}/config?character={character}"));
            return doc.RootElement.GetProperty("obs_format").GetInt32();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"{Tag} server {Server} unreachable: {ex.Message}");
            _nextScanMs = Time.GetTicksMsec() + 5000;
            return null;
        }
    }

    // エンジンの Snapshot.Player と同じ形（サーバーのミラーが {"op":"player"} と比べる）
    private static string PlayerSnapshot(Player me)
    {
        var sp = me.ToSerializable();
        sp.Rng = null!; sp.Odds = null!; sp.RelicGrabBag = null!; sp.UnlockState = null!;
        sp.DiscoveredCards = new(); sp.DiscoveredEnemies = new(); sp.DiscoveredEpochs = new(); sp.DiscoveredPotions = new(); sp.DiscoveredRelics = new();
        return JsonSerializer.Serialize(sp, JsonSerializationUtility.Options);
    }

    // ΔV は時間がかかるので、p のバッジを出したあとで頼む。そのころ別の画面に移っていたら頼まない
    private static async Task DeltaV(string signature, List<CanvasItem> anchors, List<string> labels, float?[] p, string id)
    {
        if (_signature != signature)
            return;
        _running = signature;
        _runningWhat = "ΔV を計算中";
        _runningSinceMs = Time.GetTicksMsec();
        try
        {
            var res = await Http.PostAsync($"{Server}/deltav", new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["id"] = id })));
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var dvs = doc.RootElement.GetProperty("dv");
            if (dvs.ValueKind != JsonValueKind.Array)
                return;
            var dv = dvs.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetSingle() : (float?)null).ToArray();
            GD.Print($"{Tag} ΔV {string.Join(" ", dv.Select(x => x?.ToString("+0.000;-0.000") ?? "-"))}");
            _evaluated = (signature, anchors, labels, p, dv);
        }
        finally
        {
            _running = null;
            if (_awaiting == signature && _evaluated?.Signature != signature)
                _awaiting = null;
        }
    }

    private static async Task<(float?[] P, string? Id)?> Evaluate(string signature, List<CanvasItem> anchors, ByteArrayContent content, Dictionary<string, object> meta)
    {
        content.Headers.Add("X-Meta", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(meta)));
        System.Net.Http.HttpResponseMessage res;
        try
        {
            res = await Http.PostAsync($"{Server}/evaluate", content);
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            GD.PrintErr($"{Tag} evaluate retry: {ex.GetBaseException().Message}");
            await Task.Delay(500);
            res = await Http.PostAsync($"{Server}/evaluate", content);
        }
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        if (doc.RootElement.GetProperty("p").ValueKind != JsonValueKind.Array)
        {
            GD.Print($"{Tag} ミラー不一致（評価なし）");
            return null;
        }
        var p = doc.RootElement.GetProperty("p").EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetSingle() : (float?)null).ToArray();
        var dvs = doc.RootElement.GetProperty("dv");
        float?[]? dv = dvs.ValueKind == JsonValueKind.Array
            ? dvs.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetSingle() : (float?)null).ToArray()
            : null;
        GD.Print($"{Tag} V(s) {doc.RootElement.GetProperty("v").GetSingle():+0.000;-0.000} p {string.Join(" ", p.Select(x => x?.ToString("0.000") ?? "-"))}"
                 + (dv == null ? "" : $" ΔV {string.Join(" ", dv.Select(x => x?.ToString("+0.000;-0.000") ?? "-"))}"));
        _evaluated = (signature, anchors, (meta["labels"] as List<string>)!, p, dv);
        return (p, doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null);
    }

    // 地図とカード報酬は観測フレームを作る（候補の並びと文言はエンジンの RunSession.MapDecision / CardRewardDecision と同じ）。
    // それ以外の画面は候補の文言だけを作り（エンジンの RunSession の同じ画面の文言）、サーバーのミラーで評価する。第 3 要素がその画面の種類
    private static (Decision?, List<CanvasItem>, string?, int) ReadDecision()
    {
        var overlay = NOverlayStack.Instance?.Peek();
        var map = NMapScreen.Instance;
        bool mapOpen = map != null && map.IsOpen;

        if (!mapOpen && overlay is NCardRewardSelectionScreen cardScreen)
            return WithFrame(CardRewardDecision(cardScreen));
        if (mapOpen)
            return WithFrame(MapDecision(map!));
        // スキルポーションなどの 3 枚から 1 枚。エンジンでは CardSelect で、飛ばせるときは「确认」（0 枚で確定）が飛ばすにあたる
        if (overlay is NChooseACardSelectionScreen choose)
            return ByLabel("CARD_SELECT", ChooseACardChoices(choose),
                FindAll<NChoiceSelectionSkipButton>(choose).Where(b => b.IsVisibleInTree()).Take(1).Select(b => ("确认", (CanvasItem)b)));
        if (overlay is NCardGridSelectionScreen grid)
        {
            if (RunSession.State.CurrentRoom is MerchantRoom)
                _removalOpenedIn = RunSession.State.CurrentRoom;
            return ByLabel("CARD_SELECT", CardSelectChoices(grid, out int picked),
                FindAll<NConfirmButton>(grid).Where(b => b.IsVisibleInTree()).Take(1).Select(b => ("确认", (CanvasItem)b))
                    .Concat(FindAll<NBackButton>(grid).Where(b => b.IsVisibleInTree()).Take(1).Select(b => ("取消", (CanvasItem)b))), picked);
        }
        if (CombatManager.Instance.IsInProgress)
            return overlay == null ? CombatDecision() : (null, [], null, 0);
        if (overlay is NRewardsScreen rewards)
            return ByLabel("REWARDS", RewardChoices(rewards), FindAll<NProceedButton>(rewards).Where(b => b.IsVisibleInTree()).Take(1).Select(b => ("离开", (CanvasItem)b)));
        // 占いの盤面。エンジンは 1 回掘るごとに、まだ隠れているマスそれぞれを小・大の道具で掘る手を候補にする
        if (overlay is MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere.NCrystalSphereScreen sphere)
            return Traverse.Create(sphere).Field<MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame>("_entity").Value is { IsFinished: false }
                ? ByLabel("MINIGAME", FindAll<MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere.NCrystalSphereCell>(sphere).Where(c => c.Entity.IsHidden)
                    .SelectMany(c => new[] { ($"小 ({c.Entity.X},{c.Entity.Y})", (CanvasItem)c), ($"大 ({c.Entity.X},{c.Entity.Y})", (CanvasItem)c) }).ToList())
                : (null, [], null, 0);
        if (overlay != null)
            return (null, [], null, 0);
        var root = ((SceneTree)Engine.GetMainLoop()).Root;
        return RunSession.State.CurrentRoom switch
        {
            // 偽商人はイベントだが売り買いは店と同じ画面で、エンジンも店として候補を作る
            EventRoom { CanonicalEvent: MegaCrit.Sts2.Core.Models.Events.FakeMerchant } => ByLabel("SHOP", ShopChoices(root)),
            // エンジンは終わったイベントの「進む」画面を経ずに地図へ進むので、その画面は比べようがない
            EventRoom when RunManager.Instance.EventSynchronizer.GetLocalEvent() is { IsFinished: true } => (null, [], null, 0),
            EventRoom => ByLabel("EVENT", EventChoices(root)),
            RestSiteRoom => ByLabel("REST_SITE", RestChoices(root)),
            MerchantRoom => ByLabel("SHOP", ShopChoices(root)),
            TreasureRoom => ByLabel("TREASURE", TreasureChoices(root)),
            _ => (null, [], null, 0),
        };
    }

    // 候補の並びと文言はエンジンの RunSession.CombatDecision と同じ。局面は StateProbe の形で送り、サーバーのミラーが戦闘を追って探す
    private static (Decision?, List<CanvasItem>, string?, int) CombatDecision()
    {
        var me = RunSession.State.Players[0];
        var pcs = me.PlayerCombatState;
        var root = ((SceneTree)Engine.GetMainLoop()).Root;
        var holders = FindAll<NHandCardHolder>(root);
        SameCard.Clear();
        foreach (var h in holders.Where(h => h.CardModel != null))
            SameCard[h] = CardKey(h.CardModel!);
        // 手札から札を選ぶ（サバイバーで捨てるなど）。エンジンでは戦闘中の CardSelect で、候補は選べる手札を手札の順に並べたもの
        if (pcs != null && NPlayerHand.Instance is { IsInCardSelection: true } hand)
            return ByLabel("CARD_SELECT", pcs.Hand.Cards
                    .Select(c => holders.FirstOrDefault(h => h.CardModel == c && h.IsVisibleInTree()))
                    .Where(h => h != null).Select(h => ("选 " + h!.CardModel!.Id.Entry, (CanvasItem)h)).ToList(),
                FindAll<NConfirmButton>(hand).Where(b => b.IsVisibleInTree()).Take(1).Select(b => ("确认", (CanvasItem)b)));
        if (pcs == null || pcs.Phase != MegaCrit.Sts2.Core.Combat.PlayerTurnPhase.Play || RunManager.Instance.ActionExecutor.IsRunning || me.Creature.CombatState is not { } cs)
            return (null, [], null, 0);
        var targets = new List<MegaCrit.Sts2.Core.Entities.Creatures.Creature?> { null };
        targets.AddRange(cs.Creatures.Where(c => c.IsAlive));
        var choices = new List<(string, CanvasItem, string?)>();
        var enemies = targets.Where(t => t is { IsPlayer: false }).ToList();
        string? Name(MegaCrit.Sts2.Core.Entities.Creatures.Creature? t) =>
            t == null ? null : t.IsPlayer ? "自分"
            : enemies.Count(e => e!.Name == t.Name) > 1 ? $"{t.Name}#{enemies.Where(e => e!.Name == t.Name).ToList().IndexOf(t) + 1}" : t.Name;
        foreach (var c in pcs.Hand.Cards)
        {
            if (!c.CanPlay(out _, out _))
                continue;
            if (holders.FirstOrDefault(h => h.CardModel == c) is not { } holder)
                return (null, [], null, 0);
            foreach (var t in targets.Where(c.CanPlayTargeting))
                choices.Add((Target($"出 {c.Id.Entry}", t), holder, Name(t)));
        }
        if (FindAll<NEndTurnButton>(root).FirstOrDefault(b => b.IsVisibleInTree()) is not { } end)
            return (null, [], null, 0);
        choices.Add(("结束回合", end, null));
        var potions = new List<(string, CanvasItem, string?)>();
        var potionHolders = FindAll<NPotionHolder>(root).Where(h => h.Potion?.Model != null).ToList();
        if (me.CanUseOrRemovePotions && !me.Creature.IsDead)
            foreach (var p in me.Potions.Where(p => !p.IsQueued && p.PassesCustomUsabilityCheck && p.Usage is PotionUsage.AnyTime or PotionUsage.CombatOnly))
                if (potionHolders.FirstOrDefault(h => h.Potion!.Model == p) is { } holder)
                    foreach (var t in targets.Where(p.IsValidTarget))
                        potions.Add((Target($"用 {p.Id.Entry}", t), holder, Name(t)));
        _combatState = StateProbe.Json(new RunSession(), null);
        var d = new Decision(DecisionKind.Combat) { Context = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(_combatState)) };
        CombatTargets.Clear();
        foreach (var (label, _, name) in choices.Concat(potions))
        {
            d.Add(ActionKind.None, label, () => { });
            CombatTargets.Add(name);
        }
        return (d, choices.Concat(potions).Select(c => c.Item2).ToList(), "COMBAT", choices.Count);
    }

    private static string CardKey(CardModel c)
    {
        string cost;
        try { cost = c.EnergyCost.CostsX ? "X" : c.EnergyCost.GetWithModifiers(CostModifiers.All).ToString(); } catch { cost = "?"; }
        return $"{c.Id.Entry}|{c.CurrentUpgradeLevel}|{c.Enchantment?.Id.Entry}|{cost}|{c.BaseReplayCount}";
    }

    private static string Target(string label, MegaCrit.Sts2.Core.Entities.Creatures.Creature? t) =>
        t == null ? label : label + (t.IsPlayer ? " → 自己" : $" → {t.Monster?.Id.Entry}");

    private static (Decision?, List<CanvasItem>, string?, int) WithFrame((Decision?, List<CanvasItem>) r) => (r.Item1, r.Item2, null, 0);

    // ポーションの「用」「丢弃」は画面によってエンジンが候補に入れたり入れなかったりするので、合わなくてもよい候補として送る
    private static (Decision?, List<CanvasItem>, string?, int) ByLabel(string kind, List<(string Label, CanvasItem Anchor)> choices,
        IEnumerable<(string, CanvasItem)>? optional = null, int picked = -1)
    {
        // 報酬画面はポーション枠が満杯だと取れる報酬が無くても、ポーションを捨てるか進むかの判断になる
        var all = choices.Concat(optional ?? []).Concat(PotionChoices(use: true, discard: true)).ToList();
        if (choices.Count == 0 && (kind != "REWARDS" || all.Count == 0))
            return (null, [], null, 0);
        var d = new Decision(DecisionKind.Stuck) { Selected = picked };
        foreach (var (label, _) in all)
            d.Add(ActionKind.None, label, () => { });
        return (d, all.Select(c => c.Item2).ToList(), kind, choices.Count);
    }

    private static List<(string, CanvasItem)> PotionChoices(bool use, bool discard)
    {
        var me = RunSession.State.Players[0];
        var holders = FindAll<NPotionHolder>(((SceneTree)Engine.GetMainLoop()).Root).Where(h => h.Potion?.Model != null).ToList();
        var outList = new List<(string, CanvasItem)>();
        if (!me.CanUseOrRemovePotions || me.Creature.IsDead)
            return outList;
        foreach (var p in me.Potions.Where(p => !p.IsQueued))
        {
            if (holders.FirstOrDefault(h => h.Potion!.Model == p) is not { } holder)
                continue;
            if (use && p.PassesCustomUsabilityCheck && p.Usage == PotionUsage.AnyTime && (p.IsValidTarget(me.Creature) || p.IsValidTarget(null)))
                outList.Add(("用 " + p.Id.Entry, holder));
            if (discard)
                outList.Add(("丢弃 " + p.Id.Entry, holder));
        }
        return outList;
    }

    private static List<(string, CanvasItem)> RewardChoices(NRewardsScreen screen)
    {
        var me = RunSession.State.Players[0];
        return FindAll<NRewardButton>(screen)
            .Where(b => b.IsVisibleInTree() && b.Reward is { SuccessfullySelected: false } r && !RewardsFlow.Attempted.Contains(r)
                        && !(r is PotionReward && !me.HasOpenPotionSlots))
            .Select(b => ("领 " + (b.Reward switch
            {
                GoldReward => "金币",
                PotionReward p => "药水 " + p.Potion?.Id.Entry,
                RelicReward rr => "遗物 " + rr.Relic?.Id.Entry,
                CardReward => "卡牌奖励",
                var r => r!.GetType().Name,
            }), (CanvasItem)b)).ToList();
    }

    // 一覧の札は見えているぶんしか作られないので、候補はエンジンより少ないことがある。選んだ枚数を添えて局面を見分けてもらう
    private static List<(string, CanvasItem)> CardSelectChoices(NCardGridSelectionScreen grid, out int picked)
    {
        var t = Traverse.Create(grid);
        // 戦闘の山から選ぶ画面（ヘッドバットなど）は _cards を空のままにして、山から直接並べる
        var cards = grid is NCombatPileCardSelectScreen
            ? t.Field<CardPile>("_pile").Value.Cards.Where(t.Field<Func<CardModel, bool>?>("_filter").Value ?? (_ => true)).ToList()
            : t.Field<IReadOnlyList<CardModel>>("_cards").Value ?? [];
        var selected = t.Field<HashSet<CardModel>>("_selectedCards").Value ?? [];
        picked = selected.Count;
        var holders = FindAll<NCardHolder>(grid).Where(h => h.CardModel != null).ToList();
        return cards.Where(c => !selected.Contains(c))
            .Select(c => (c, holders.FirstOrDefault(h => h.CardModel == c)))
            .Where(x => x.Item2 != null)
            .Select(x => ("选 " + x.c.Id.Entry, (CanvasItem)x.Item2!)).ToList();
    }

    private static List<(string, CanvasItem)> ChooseACardChoices(NChooseACardSelectionScreen screen)
    {
        var cards = Traverse.Create(screen).Field<IReadOnlyList<CardModel>>("_cards").Value ?? [];
        var holders = FindAll<NCardHolder>(screen).Where(h => h.CardModel != null).ToList();
        return cards.Select(c => (c, holders.FirstOrDefault(h => h.CardModel == c)))
            .Where(x => x.Item2 != null)
            .Select(x => ("选 " + x.c.Id.Entry, (CanvasItem)x.Item2!)).ToList();
    }

    private static List<(string, CanvasItem)> EventChoices(Node root) =>
        FindAll<NEventOptionButton>(root)
            .Where(b => b.IsVisibleInTree() && b.Option is { IsLocked: false } o && o.TextKey != "TRIAL.pages.REJECT.options.DOUBLE_DOWN")
            .Select(b => (EventLabel(b.Option), (CanvasItem)b)).ToList();

    private static readonly Dictionary<string, Dictionary<string, string>?> EnglishTables = new();

    // 人形部屋の人形など、遺物名をそのまま TextKey にする選択肢は表示言語で変わるので、エンジン（英語）と同じ英語名にする
    private static string EventLabel(MegaCrit.Sts2.Core.Events.EventOption o)
    {
        var t = o.Title;
        if (t == null || string.IsNullOrEmpty(t.LocEntryKey) || o.TextKey != t.GetRawText())
            return o.TextKey;
        if (!EnglishTables.TryGetValue(t.LocTable, out var table))
        {
            var text = Godot.FileAccess.GetFileAsString($"res://localization/eng/{t.LocTable}.json");
            EnglishTables[t.LocTable] = table = string.IsNullOrEmpty(text) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(text);
        }
        return table?.GetValueOrDefault(t.LocEntryKey) ?? o.TextKey;
    }

    private static List<(string, CanvasItem)> RestChoices(Node root)
    {
        var me = RunSession.State.Players[0];
        var buttons = FindAll<NRestSiteButton>(root).Where(b => b.IsVisibleInTree() && b.Option is { IsEnabled: true }).ToList();
        bool canSmith = buttons.Any(b => b.Option is SmithRestSiteOption);
        // エンジンは、回復できる血も付随効果もないのに強化できるとき「休息」を候補から外す
        return buttons
            .Where(b => !(b.Option is HealRestSiteOption && canSmith && RunSession.RestHealInfo(me) is { actual: 0, extra: 0 }))
            .Select(b => (b.Option.OptionId, (CanvasItem)b)).ToList();
    }

    // エンジンは削牌の画面を開いて取り消すと、その来店では削牌を候補から外す
    private static AbstractRoom? _removalOpenedIn;

    private static List<(string, CanvasItem)> ShopChoices(Node root)
    {
        var me = RunSession.State.Players[0];
        bool removalTried = ReferenceEquals(_removalOpenedIn, RunSession.State.CurrentRoom);
        return FindAll<NMerchantSlot>(root)
            .Where(n => n.IsVisibleInTree() && n.Entry is { IsStocked: true, EnoughGold: true } e
                        && !(e is MerchantPotionEntry && !me.HasOpenPotionSlots) && !(e is MerchantCardRemovalEntry r && (r.Used || removalTried)))
            .Select(n => ($"买 {EntryLabel(n.Entry)} ({n.Entry.Cost})", (CanvasItem)n))
            .Concat(FindAll<NBackButton>(root).Concat<CanvasItem>(FindAll<NProceedButton>(root)).Where(b => b.IsVisibleInTree()).Take(1).Select(b => ("离开", b)))
            .ToList();
    }

    private static string EntryLabel(MerchantEntry e) => e switch
    {
        MerchantCardEntry c => c.CreationResult.Card.Id.Entry,
        MerchantRelicEntry r => r.Model?.Id.Entry ?? "遗物",
        MerchantPotionEntry p => p.Model?.Id.Entry ?? "药水",
        MerchantCardRemovalEntry => "删牌",
        _ => e.GetType().Name,
    };

    private static List<(string, CanvasItem)> TreasureChoices(Node root) =>
        FindAll<NTreasureRoomRelicHolder>(root)
            .Where(h => h.IsVisibleInTree() && h.Relic?.Model != null)
            .Select(h => ("拿 " + h.Relic.Model.Id.Entry, (CanvasItem)h)).ToList();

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
        foreach (var (_, holder) in PotionChoices(use: true, discard: false))
            anchors.Add(holder);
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
        var altButtons = FindAll<NCardRewardAlternativeButton>(screen).ToList();
        foreach (var (alt, i) in (alts ?? []).Select((a, i) => (a, i)))
        {
            d.Add(ActionKind.CardRewardAlt, alt.OptionId, () => { }, key: Vocab.Alt(alt.OptionId));
            if (anchors.Count == cards.Count + i && i < altButtons.Count)
                anchors.Add(altButtons[i]);
        }
        return (d, anchors);
    }

    private static void Rebuild(List<(CanvasItem Anchor, string Label)> badges)
    {
        foreach (var (_, badge, _) in Badges)
            badge.QueueFree();
        Badges.Clear();
        if (_layer == null)
            return;
        foreach (var (anchor, label) in badges)
        {
            var badge = MakeBadge(label, anchor is NPotionHolder ? 15 : 20);
            _layer.AddChild(badge);
            Badges.Add((anchor, badge, Badges.Count(b => b.Anchor == anchor)));
        }
    }

    private static PanelContainer MakeBadge(string text, int fontSize)
    {
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.08f, 0.08f, 0.1f, 0.85f),
            BorderColor = new Color(0.95f, 0.8f, 0.3f),
        };
        style.SetBorderWidthAll(2);
        style.SetContentMarginAll(fontSize < 20 ? 3 : 6);
        var panel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        panel.AddThemeStyleboxOverride("panel", style);
        var label = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", Colors.White);
        panel.AddChild(label);
        return panel;
    }

    private static void FollowAnchors()
    {
        foreach (var (anchor, badge, stack) in Badges)
        {
            if (!GodotObject.IsInstanceValid(anchor) || !anchor.IsInsideTree())
            {
                badge.Visible = false;
                continue;
            }
            badge.Visible = anchor.IsVisibleInTree();
            var origin = anchor.GetGlobalTransformWithCanvas().Origin;
            // ポーション枠は画面上端にあるので、バッジを枠の下に縦に並べる
            badge.Position = anchor is Control { } c && anchor is NPotionHolder
                ? origin + new Vector2(c.Size.X / 2 - badge.Size.X / 2, c.Size.Y + 4 + stack * (badge.Size.Y + 2))
                : origin + new Vector2(-badge.Size.X / 2, -40);
            var view = anchor.GetViewportRect().Size;
            badge.Position = new Vector2(Mathf.Clamp(badge.Position.X, 4, Math.Max(4, view.X - badge.Size.X - 4)),
                                         Mathf.Clamp(badge.Position.Y, 4, Math.Max(4, view.Y - badge.Size.Y - 4)));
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
            foreach (var child in Enumerable.Reverse(node.GetChildren()))
                stack.Push(child);
        }
        return found;
    }
}
