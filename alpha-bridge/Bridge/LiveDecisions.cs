// Builds AlphaDefect Decisions from the live game, for every screen of a run.
// Candidates carry the same game objects AlphaDefect's headless RunSession uses
// (so the encoder sees what the network was trained on); running a candidate
// goes through the STS2AIAgent mod's own action code (GameActionService), which
// already drives each live screen, except combat plays which call the game directly
// like the headless engine does.
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using Sts2Headless;
using STS2AIAgent.Game;

namespace AlphaBridge;

/// <summary>What /obs found: a decision for the network, an automatic step it already took, or nothing to do yet.</summary>
public enum StepKind { Decision, Auto, Wait, Done }

public sealed class LiveStep
{
    public StepKind Kind;
    public Decision? Decision;
    public string Note = "";
}

public static class LiveDecisions
{
    const BindingFlags Priv = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static Player Me => RunSession.State.Players[0];
    static object? _shopRoom;
    /// <summary>Card rewards already opened and skipped (as AlphaDefect's RewardsFlow "attempted"): not offered again.</summary>
    static readonly HashSet<Reward> _attempted = new(ReferenceEqualityComparer.Instance);
    static Reward? _activeCardReward;

    // AlphaDefect's RewardsFlow takes gold and no-downside relics automatically (they are never network
    // decisions, so the network never learned to pick them).
    static HashSet<string>? _noDownside;
    static HashSet<string> NoDownside => _noDownside ??= LoadNoDownside();
    static HashSet<string> LoadNoDownside()
    {
        var path = Path.Combine(Path.GetDirectoryName(BridgeMod.VocabPath)!, "no_downside_relics.txt");
        try { return File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToHashSet(); }
        catch (Exception e) { Log.Warn($"[AlphaBridge] no-downside relic list missing ({path}): {e.Message}"); return new(); }
    }
    static bool IsNoDownside(RelicModel? r) => r != null && NoDownside.Contains(r.Id.Entry);

    static Func<Task> Agent(string action, int? index = null, int? target = null) => async () =>
    {
        var r = await GameActionService.ExecuteAsync(new ActionRequest { action = action, option_index = index, target_index = target });
        Log.Info($"[AlphaBridge] {action}{(index is { } i ? " " + i : "")}: {r.status}");
    };

    static LiveStep Auto(string note, Func<Task> run)
    {
        _ = Task.Run(async () => { try { await BridgeMod.OnGameAsync(run); } catch (Exception e) { Log.Warn($"[AlphaBridge] auto {note} failed: {e.GetBaseException().Message}"); } });
        return new LiveStep { Kind = StepKind.Auto, Note = note };
    }

    static LiveStep Dec(Decision d) => new() { Kind = StepKind.Decision, Decision = d, Note = d.ToString() };
    static LiveStep Wait(string why) => new() { Kind = StepKind.Wait, Note = why };

    public static LiveStep Build(RunSession run)
    {
        run.Selecting = null;
        run.SelectedIndices = Array.Empty<int>();
        RewardsFlow.SetPending(null);
        RewardsFlow.ActiveSet = null; RewardsFlow.ActiveChoice = null; RewardsFlow.ActiveAttempted = null;
        FakeScreens.CrystalSphere = null;
        UiFlows.Track();
        var st = GameStateService.BuildStatePayload();
        var acts = new HashSet<string>(st.available_actions);
        var scr = ActiveScreenContext.Instance.GetCurrentScreen();

        if (acts.Contains("return_to_main_menu") || st.screen is "GAME_OVER")
            return new LiveStep { Kind = StepKind.Done, Note = $"run over ({st.screen})" };
        if (st.screen == "MAIN_MENU" || st.screen == "CHARACTER_SELECT")
            return new LiveStep { Kind = StepKind.Done, Note = "not in a run" };
        if (RunManager.Instance.DebugOnlyGetState() == null) return Wait("no run state");

        // Overlays that only need closing.
        foreach (var a in new[] { "close_capstone_overlay", "close_cards_view", "close_pause_menu", "confirm_modal" })
            if (acts.Contains(a)) return Auto(a, Agent(a));

        if (scr is NChooseABundleSelectionScreen) return Dec(BundleDecision(scr));
        if (scr is NCardRewardSelectionScreen crs) return Dec(CardRewardDecision(crs));
        if (st.selection != null && (acts.Contains("select_deck_card") || acts.Contains("confirm_selection")))
            return ForcedSelection(st, scr, acts) ?? Dec(CardSelectDecision(run, st, scr, acts));
        if (scr is NRewardsScreen) return RewardsDecision(scr, acts);

        if (CombatManager.Instance.IsInProgress)
        {
            // A move we sent may still be queued (end turn, a card resolving): read the fight only once the queue is idle.
            if (RunManager.Instance.ActionExecutor.IsRunning || !RunManager.Instance.ActionQueueSet.IsEmpty)
                return Wait("combat: actions resolving");
            if (acts.Contains("play_card") || acts.Contains("end_turn")) return Dec(CombatDecision());
            return Wait("combat: not our move");
        }
        if (acts.Contains("choose_map_node")) return Dec(MapDecision(scr));
        if (acts.Contains("buy_card") || acts.Contains("buy_relic") || acts.Contains("buy_potion") || acts.Contains("remove_card_at_shop") || acts.Contains("close_shop_inventory"))
            return Dec(ShopDecision(scr, acts));
        if (acts.Contains("choose_event_option") || acts.Contains("crystal_sphere_click_cell"))
        {
            if (scr is MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere.NCrystalSphereScreen || acts.Contains("crystal_sphere_click_cell"))
            {
                var mg = GameStateService.GetCrystalSphereMinigame(scr);
                if (mg == null || mg.IsFinished || !acts.Contains("crystal_sphere_click_cell"))
                    return acts.Contains("crystal_sphere_proceed") ? Auto("crystal sphere proceed", Agent("crystal_sphere_proceed")) : Wait("crystal sphere: animating");
                FakeScreens.CrystalSphere = mg;
                return Dec(CrystalSphereDecision(mg, scr));
            }
            if (GameStateService.TryGetActiveEventModel(scr, out var ev) && ev != null)
            {
                if (ev.IsFinished) return Auto("event done", Agent("choose_event_option", 0));
                return Dec(EventDecision(ev));
            }
        }
        if (acts.Contains("choose_rest_option"))
        {
            var rd = RestDecision(acts);
            if (rd == null) return Auto("rest done", Agent("proceed"));
            return Dec(rd);
        }
        if (acts.Contains("open_shop_inventory") && !ReferenceEquals(_shopRoom, RunSession.State.CurrentRoom))
        {
            _shopRoom = RunSession.State.CurrentRoom;
            return Auto("open shop", Agent("open_shop_inventory"));
        }
        if (acts.Contains("open_chest")) return Auto("open chest", Agent("open_chest"));
        if (acts.Contains("choose_treasure_relic")) return Dec(TreasureDecision(acts));
        if (acts.Contains("proceed")) return Auto("proceed", Agent("proceed"));
        return Wait($"nothing to do on {st.screen} [{string.Join(",", acts)}]");
    }

    // ------------------------------------------------------------ combat

    static Decision CombatDecision()
    {
        var pcs = Me.PlayerCombatState;
        if (pcs == null || pcs.Phase != PlayerTurnPhase.Play)
            return new Decision(DecisionKind.Stuck) { Context = $"not in play phase ({pcs?.Phase})" };
        var cs = Me.Creature.CombatState!;
        var d = new Decision(DecisionKind.Combat) { Context = $"turn {pcs.TurnNumber}" };
        var targets = new List<Creature?> { null };
        targets.AddRange(cs.Creatures.Where(x => x.IsAlive));
        foreach (CardModel card in PileType.Hand.GetPile(Me).Cards)
        {
            if (!card.CanPlay(out _, out _)) continue;
            foreach (var t in targets)
                if (card.CanPlayTargeting(t))
                {
                    var target = t;
                    d.Add(ActionKind.PlayCard, $"play {card.Id.Entry}{Tgt(t)}", () => card.TryManualPlay(target), a: card, b: t);
                }
        }
        foreach (var p in UsablePotions(inCombat: true))
            foreach (var t in targets)
                if (p.IsValidTarget(t))
                {
                    var target = t;
                    d.Add(ActionKind.UsePotion, $"use {p.Id.Entry}{Tgt(t)}", () => p.EnqueueManualUse(target), a: p, b: t);
                }
        int turn = pcs.TurnNumber;
        d.Add(ActionKind.EndTurn, "end turn",
            () => RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(Me, turn)));
        return d;
    }

    static IEnumerable<PotionModel> UsablePotions(bool inCombat) =>
        Me.CanUseOrRemovePotions && !Me.Creature.IsDead
            ? Me.Potions.Where(p => !p.IsQueued && p.PassesCustomUsabilityCheck &&
                                   (p.Usage == PotionUsage.AnyTime || (inCombat && p.Usage == PotionUsage.CombatOnly)))
            : Enumerable.Empty<PotionModel>();

    /// <summary>AlphaDefect's AddPotionActions: "any time" potions offered on rewards, events, rest, shop, treasure and map.</summary>
    static void AddPotionActions(Decision d)
    {
        var slots = Me.PotionSlots;
        for (int i = 0; i < slots.Count; i++)
            if (slots[i] is { } p && UsablePotions(inCombat: false).Contains(p) && (p.IsValidTarget(Me.Creature) || p.IsValidTarget(null)))
                d.Add(ActionKind.UsePotion, "use " + p.Id.Entry, Agent("use_potion", i), a: p);
    }

    /// <summary>AlphaDefect's AddPotionDiscards: only when a potion is on offer and the belt is full.</summary>
    static void AddPotionDiscards(Decision d)
    {
        if (!Me.CanUseOrRemovePotions) return;
        var slots = Me.PotionSlots;
        for (int i = 0; i < slots.Count; i++)
            if (slots[i] is { IsQueued: false } p)
                d.Add(ActionKind.DiscardPotion, "discard " + p.Id.Entry, Agent("discard_potion", i), a: p);
    }

    static string Tgt(Creature? t) => t == null ? "" : t.IsPlayer ? " -> self" : $" -> {t.Monster?.Id.Entry}";

    // ------------------------------------------------------------ card selection screens

    static Decision CardSelectDecision(RunSession run, GameStatePayload st, MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext.IScreenContext? scr, HashSet<string> acts)
    {
        var sel = st.selection!;
        var holders = GameStateService.GetDeckSelectionOptions(scr);
        var options = holders.Select(h => h.CardModel!).ToList();
        var picked = ReadSelected(scr);
        var selectedIdx = Enumerable.Range(0, options.Count).Where(i => picked.Any(c => ReferenceEquals(c, options[i]))).ToList();
        string prompt = (sel.prompt ?? "") + " " + (sel.kind ?? "");
        bool upgrade = prompt.Contains("pgrade", StringComparison.OrdinalIgnoreCase);
        int max = Math.Min(sel.max_select, options.Count), min = Math.Min(sel.min_select, max);
        bool cancel = acts.Contains("cancel_selection") && selectedIdx.Count == 0 && !upgrade;
        if (upgrade && max > 0) min = Math.Max(min, 1);
        var pc = new PendingCardChoice(options, min, max, cancel, new SelectInfo(null, null, upgrade ? "FromDeckForUpgrade" : "Live", null));
        run.Selecting = pc;
        run.SelectedIndices = selectedIdx;
        var d = new Decision(DecisionKind.CardSelect) { Context = $"pick {min}..{max}, picked {selectedIdx.Count}: {sel.prompt}", Selected = selectedIdx.Count };
        for (int i = 0; i < options.Count; i++)
        {
            if (selectedIdx.Contains(i)) continue;
            var card = options[i];
            d.Add(ActionKind.SelectCard, "select " + card.Id.Entry, Agent("select_deck_card", i), a: card, b: upgrade ? Observation.UpgradedCopy(card) : null);
        }
        if (selectedIdx.Count >= min && (acts.Contains("confirm_selection") || ConfirmButton(scr) != null))
            d.Add(ActionKind.ConfirmSelection, "confirm", Confirm(scr, acts));
        if (cancel) d.Add(ActionKind.Leave, "cancel", Agent("cancel_selection"));
        if (d.Choices.Count == 0 && acts.Contains("confirm_selection"))
            d.Add(ActionKind.ConfirmSelection, "confirm", Agent("confirm_selection"));
        return d;
    }

    /// <summary>The cards already picked on the open selection screen (its private _selectedCards; the hand for in-combat picks).</summary>
    static List<CardModel> ReadSelected(IScreenContext? scr)
    {
        object? holder = scr;
        if (GameStateService.TryGetCombatHandSelection(scr, out var hand) && hand != null) holder = hand;
        for (var t = holder?.GetType(); t != null; t = t.BaseType)
            if (t.GetField("_selectedCards", Priv | BindingFlags.DeclaredOnly)?.GetValue(holder) is IEnumerable<CardModel> cards)
                return cards.ToList();
        return new();
    }

    /// <summary>The screen's confirm button: the preview's (deck screens open a preview once max cards are picked) or the plain one.</summary>
    static MegaCrit.Sts2.Core.Nodes.CommonUi.NConfirmButton? ConfirmButton(IScreenContext? scr)
    {
        foreach (var name in new[] { "_previewConfirmButton", "_confirmButton" })
            for (var t = scr?.GetType(); t != null; t = t.BaseType)
                if (t.GetField(name, Priv | BindingFlags.DeclaredOnly)?.GetValue(scr) is MegaCrit.Sts2.Core.Nodes.CommonUi.NConfirmButton b
                    && Godot.GodotObject.IsInstanceValid(b) && b.IsEnabled && b.IsVisibleInTree())
                    return b;
        return null;
    }

    static Func<Task> Confirm(IScreenContext? scr, HashSet<string> acts) => acts.Contains("confirm_selection")
        ? Agent("confirm_selection")
        : async () => { ConfirmButton(scr)?.ForceClick(); await Task.CompletedTask; };

    /// <summary>AlphaDefect submits a pick without asking when there is no choice (max 0, or every card must be taken).</summary>
    static LiveStep? ForcedSelection(GameStatePayload st, MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext.IScreenContext? scr, HashSet<string> acts)
    {
        var sel = st.selection!;
        int n = GameStateService.GetDeckSelectionOptions(scr).Count;
        int max = Math.Min(sel.max_select, n), min = Math.Min(sel.min_select, max);
        bool cancel = acts.Contains("cancel_selection");
        int picked = ReadSelected(scr).Count;
        bool canConfirm = acts.Contains("confirm_selection") || ConfirmButton(scr) != null;
        if (max == 0 && canConfirm) return Auto("nothing to pick: confirm", Confirm(scr, acts));
        // Headless resolves the pick as soon as max cards are chosen.
        if (max > 0 && picked >= max)
            return canConfirm ? Auto($"picked {picked}: confirm", Confirm(scr, acts)) : Wait("selection: waiting for preview");
        if (min == max && max == n && !cancel)
        {
            var next = sel.cards.FirstOrDefault(c => !c.is_selected);
            if (next != null && acts.Contains("select_deck_card")) return Auto("must take all: select " + next.card_id, Agent("select_deck_card", next.index));
            if (acts.Contains("confirm_selection")) return Auto("must take all: confirm", Agent("confirm_selection"));
        }
        return null;
    }

    static Decision BundleDecision(MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext.IScreenContext? scr)
    {
        var bundles = GameStateService.GetBundleSelectionOptions(scr);
        var d = new Decision(DecisionKind.Bundle);
        for (int i = 0; i < bundles.Count; i++)
        {
            foreach (var c in bundles[i].Bundle) d.Shown.Add((c, i == 0 ? Zone.Pack1 : Zone.Pack2, 0));
            d.Add(ActionKind.PickBundle, "pack " + string.Join("+", bundles[i].Bundle.Select(c => c.Id.Entry)),
                Agent("select_deck_card", i), a: bundles[i].Bundle.FirstOrDefault(), f0: i);
        }
        return d;
    }

    // ------------------------------------------------------------ rewards

    static LiveStep RewardsDecision(MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext.IScreenContext? scr, HashSet<string> acts)
    {
        var buttons = GameStateService.GetRewardButtons(scr);
        var set = new RewardsSet(Me);
        foreach (var b in buttons) if (b.Reward != null) set.Rewards.Add(b.Reward);
        RewardsFlow.SetPending(new PendingRewards(set, _attempted));
        for (int i = 0; i < buttons.Count; i++)
        {
            if (!buttons[i].IsEnabled) continue;
            if (buttons[i].Reward is GoldReward) return Auto("take gold", Agent("claim_reward", i));
            if (buttons[i].Reward is RelicReward { ParentRewardSet: null } fr && IsNoDownside(fr.Relic))
                return Auto("take relic " + fr.Relic?.Id.Entry, Agent("claim_reward", i));
        }
        var d = new Decision(DecisionKind.Rewards) { Context = "rewards" };
        for (int i = 0; i < buttons.Count; i++)
        {
            var r = buttons[i].Reward;
            if (r == null || !buttons[i].IsEnabled) continue;
            if (_attempted.Contains(r)) { d.Shown.Add((r, Zone.Offer, 0)); continue; }
            if (r is PotionReward && !Me.HasOpenPotionSlots) { if (r is PotionReward { Potion: { } p }) d.Shown.Add((p, Zone.Offer, 0)); continue; }
            var take = Agent("claim_reward", i);
            var rr = r;
            d.Add(ActionKind.TakeReward, "take " + RewardLabel(r), r is CardReward ? async () => { _activeCardReward = rr; await take(); } : take, a: r);
            if (r is CardReward cr) foreach (var c in cr.Cards) d.Shown.Add((c, Observation.RewardZone(set, cr), 0));
        }
        if (d.Choices.Count == 0)
            return Auto("rewards done", async () => { var btn = GameStateService.GetRewardProceedButton(scr); if (btn != null) btn.ForceClick(); await Task.CompletedTask; });
        if (!Me.HasOpenPotionSlots && set.Rewards.Any(r => r is PotionReward)) AddPotionDiscards(d);
        AddPotionActions(d);
        if (GameStateService.GetRewardProceedButton(scr) is { IsEnabled: true })
            d.Add(ActionKind.Leave, "leave", async () => { var btn = GameStateService.GetRewardProceedButton(scr); if (btn != null) btn.ForceClick(); await Task.CompletedTask; });
        return Dec(d);
    }

    static string RewardLabel(Reward r) => r switch
    {
        GoldReward => "gold",
        PotionReward p => "potion " + p.Potion?.Id.Entry,
        RelicReward rr => "relic " + rr.Relic?.Id.Entry,
        CardReward => "card reward",
        _ => r.GetType().Name,
    };

    static NRewardsScreen? FindParentRewards(Godot.Node node)
    {
        for (var cur = node.GetParent(); cur != null; cur = cur.GetParent()) if (cur is NRewardsScreen rs) return rs;
        // The card screen may be a sibling overlay: fall back to any open rewards screen in the tree.
        return FindDown(((Godot.SceneTree)Godot.Engine.GetMainLoop()).Root, 0);
    }

    static NRewardsScreen? FindDown(Godot.Node n, int depth)
    {
        if (n is NRewardsScreen rs) return rs;
        if (depth > 12) return null;
        foreach (var c in n.GetChildren()) if (FindDown(c, depth + 1) is { } hit) return hit;
        return null;
    }

    static Decision CardRewardDecision(NCardRewardSelectionScreen screen)
    {
        var opts = (IReadOnlyList<CardCreationResult>?)typeof(NCardRewardSelectionScreen).GetField("_options", Priv)?.GetValue(screen)
                   ?? Array.Empty<CardCreationResult>();
        var alts = (IReadOnlyList<CardRewardAlternative>?)typeof(NCardRewardSelectionScreen).GetField("_extraOptions", Priv)?.GetValue(screen)
                   ?? Array.Empty<CardRewardAlternative>();
        var d = new Decision(DecisionKind.CardReward);
        // Headless version 18 (DR 210): the other unclaimed rewards of the same screen stay in the frame.
        if (FindParentRewards(screen) is { } parent)
        {
            var set = new RewardsSet(Me);
            foreach (var b in GameStateService.GetRewardButtons(parent)) if (b.Reward != null) set.Rewards.Add(b.Reward);
            RewardsFlow.ActiveSet = set; RewardsFlow.ActiveChoice = _activeCardReward; RewardsFlow.ActiveAttempted = _attempted;
            foreach (var r in RewardsFlow.Unclaimed(set, _attempted, _activeCardReward))
            {
                d.Shown.Add((r, Zone.Offer, 0));
                if (r is CardReward other) foreach (var c in other.Cards) d.Shown.Add((c, Observation.RewardZone(set, other), 0));
            }
        }
        for (int i = 0; i < opts.Count; i++)
            d.Add(ActionKind.PickCardReward, "take " + opts[i].Card.Id.Entry, Agent("choose_reward_card", i), a: opts[i].Card);
        for (int i = 0; i < alts.Count; i++)
        {
            var alt = Agent("choose_reward_alternative", i);
            d.Add(ActionKind.CardRewardAlt, alts[i].OptionId, async () => { if (_activeCardReward != null) _attempted.Add(_activeCardReward); await alt(); },
                key: Vocab.Alt(alts[i].OptionId));
        }
        return d;
    }

    /// <summary>AlphaDefect's CrystalSphereDecision: every hidden cell with the small tool and with the big tool.</summary>
    static Decision CrystalSphereDecision(MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame m, IScreenContext? scr)
    {
        var d = new Decision(DecisionKind.Minigame) { Context = $"Crystal Sphere, {m.DivinationCount} left" };
        bool big = GameStateService.GetCrystalSphereToolButton(scr, "big") != null;
        int w = m.GridSize.X, h = m.GridSize.Y;
        for (int x = 0; x < w; x++)
        for (int y = 0; y < h; y++)
        {
            if (!m.cells[x, y].IsHidden) continue;
            int cx = x, cy = y;
            d.Add(ActionKind.MinigameCell, $"small ({x},{y})", Cell("small", cx, cy), f0: x, f1: y, f2: 0);
            if (big) d.Add(ActionKind.MinigameCell, $"big ({x},{y})", Cell("big", cx, cy), f0: x, f1: y, f2: 1);
        }
        return d;
    }

    static Func<Task> Cell(string tool, int x, int y) => async () =>
    {
        await GameActionService.ExecuteAsync(new ActionRequest { action = "crystal_sphere_set_tool", tool = tool });
        await Task.Delay(250);
        var r = await GameActionService.ExecuteAsync(new ActionRequest { action = "crystal_sphere_click_cell", x = x, y = y });
        Log.Info($"[AlphaBridge] crystal sphere {tool} ({x},{y}): {r.status}");
    };

    // ------------------------------------------------------------ map, events, rest, shop, treasure

    static Decision MapDecision(MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext.IScreenContext? scr)
    {
        var s = RunSession.State;
        var nodes = GameStateService.GetAvailableMapNodes(scr, s);
        var d = new Decision(DecisionKind.Map) { Context = $"act {s.CurrentActIndex + 1}" };
        for (int i = 0; i < nodes.Count; i++)
        {
            var p = nodes[i].Point;
            d.Add(ActionKind.MapMove, $"-> ({p.coord.col},{p.coord.row}) {p.PointType}", Agent("choose_map_node", i), a: p);
        }
        AddPotionActions(d);
        return d;
    }

    static object? HoverObject(EventOption opt)
    {
        if (opt.HoverTips == null) return null;
        foreach (var t in opt.HoverTips)
        {
            object? m = t is MegaCrit.Sts2.Core.HoverTips.CardHoverTip ct ? ct.Card
                : t is MegaCrit.Sts2.Core.HoverTips.HoverTip ht ? ht.CanonicalModel : null;
            if (m is CardModel or PotionModel || (m is RelicModel r && r.Id != opt.Relic?.Id)) return m;
        }
        return null;
    }

    static readonly HashSet<string> ExcludedEventOptions = new() { "TRIAL.pages.REJECT.options.DOUBLE_DOWN" };

    static Decision EventDecision(EventModel ev)
    {
        var d = new Decision(DecisionKind.Event) { Context = ev.Id.Entry };
        var opts = ev.CurrentOptions;
        for (int i = 0; i < opts.Count; i++)
        {
            if (opts[i].IsLocked || ExcludedEventOptions.Contains(opts[i].TextKey)) continue;
            d.Add(ActionKind.EventOption, opts[i].TextKey, Agent("choose_event_option", i), a: opts[i], b: HoverObject(opts[i]));
        }
        AddPotionActions(d);
        return d;
    }

    static object? _restRoom;
    static bool _restChosen;

    static Decision? RestDecision(HashSet<string> acts)
    {
        if (!ReferenceEquals(_restRoom, RunSession.State.CurrentRoom)) { _restRoom = RunSession.State.CurrentRoom; _restChosen = false; }
        var opts = RunManager.Instance.RestSiteSynchronizer.GetLocalOptions();
        var d = new Decision(DecisionKind.RestSite);
        bool canSmith = opts.Any(o => o is SmithRestSiteOption && o.IsEnabled);
        for (int i = 0; i < opts.Count; i++)
        {
            if (!opts[i].IsEnabled) continue;
            if (opts[i] is HealRestSiteOption && canSmith && RunSession.RestHealInfo(Me) is { actual: 0, extra: 0 }) continue;
            var run = Agent("choose_rest_option", i);
            d.Add(ActionKind.RestOption, opts[i].OptionId, async () => { _restChosen = true; await run(); }, a: opts[i]);
        }
        if (d.Choices.Count == 0) return null;
        if (_restChosen)
        {
            if (!acts.Contains("proceed")) return d.Choices.Count > 0 ? d : null;
            d.Add(ActionKind.Leave, "leave", Agent("proceed"));
            if (d.Choices.Count == 1) return null;
        }
        AddPotionActions(d);
        return d;
    }

    static Decision ShopDecision(MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext.IScreenContext? scr, HashSet<string> acts)
    {
        _shopRoom = RunSession.State.CurrentRoom;
        var d = new Decision(DecisionKind.Shop) { Context = $"gold {Me.Gold}" };
        var cards = GameStateService.GetMerchantCardEntries(scr).ToList();
        var relics = GameStateService.GetMerchantRelicEntries(scr).ToList();
        var potions = GameStateService.GetMerchantPotionEntries(scr).ToList();
        void Add(MerchantEntry e, object obj, string label, Func<Task> run)
        {
            if (e.IsStocked && !e.EnoughGold) { d.Locked.Add((obj, e.Cost)); return; }
            if (!e.IsStocked) return;
            d.Add(ActionKind.Buy, $"buy {label} ({e.Cost})", run, a: obj, f0: e.Cost);
        }
        for (int i = 0; i < cards.Count; i++)
            if (cards[i].IsStocked && cards[i].CreationResult?.Card is { } cc) Add(cards[i], cc, cc.Id.Entry, Agent("buy_card", i));
        for (int i = 0; i < relics.Count; i++) if (relics[i].IsStocked && relics[i].Model is { } r) Add(relics[i], r, r.Id.Entry, Agent("buy_relic", i));
        for (int i = 0; i < potions.Count; i++)
            if (potions[i].Model is { } p)
            {
                if (!Me.HasOpenPotionSlots) { if (potions[i].IsStocked) d.Shown.Add((p, Zone.Offer, potions[i].Cost)); continue; }
                Add(potions[i], p, p.Id.Entry, Agent("buy_potion", i));
            }
        var inv = GameStateService.GetMerchantInventory(scr);
        if (inv?.CardRemovalEntry is { } rem && acts.Contains("remove_card_at_shop") && !rem.Used)
            Add(rem, rem, "card removal", Agent("remove_card_at_shop"));
        d.Add(ActionKind.Leave, "leave", async () =>
        {
            await GameActionService.ExecuteAsync(new ActionRequest { action = "close_shop_inventory" });
            await Task.Delay(400);
            await GameActionService.ExecuteAsync(new ActionRequest { action = "proceed" });
        });
        AddPotionActions(d);
        if (!Me.HasOpenPotionSlots && potions.Any(e => e.IsStocked && e.EnoughGold)) AddPotionDiscards(d);
        return d;
    }

    static Decision TreasureDecision(HashSet<string> acts)
    {
        var relics = RunManager.Instance.TreasureRoomRelicSynchronizer.CurrentRelics;
        var d = new Decision(DecisionKind.Treasure);
        if (relics is { Count: 1 } && IsNoDownside(relics[0]))
            d.Add(ActionKind.PickRelic, "take " + relics[0].Id.Entry, Agent("choose_treasure_relic", 0), a: relics[0]);
        if (d.Choices.Count == 1) return d;   // single no-downside relic: AlphaDefect takes it without asking
        if (relics != null)
            for (int i = 0; i < relics.Count; i++)
                d.Add(ActionKind.PickRelic, "take " + relics[i].Id.Entry, Agent("choose_treasure_relic", i), a: relics[i]);
        if (acts.Contains("proceed")) d.Add(ActionKind.SkipRelic, "skip", Agent("proceed"));
        AddPotionActions(d);
        return d;
    }
}
