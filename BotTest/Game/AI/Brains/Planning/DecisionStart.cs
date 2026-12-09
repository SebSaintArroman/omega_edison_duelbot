using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BotTest.Game.AI.Search;
using DuelSim.Engine;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;

namespace BotTest.Game.AI.Brains
{
    // The search's board built at the decision (TurnReplay.AtDecision; DuelSim/engine-patches/PLAN.md), for every live search.
    public abstract partial class DeckBotBrain
    {
        [Tunable("Starts tried for a board built at the decision (the decision itself, then earlier prompts of the turn).", Section = "Search")]
        public static readonly Tuned<int> DecisionStartsTried = new(6);
        [Tunable("Lines each start of a board built at the decision is tried with.", Section = "Search")]
        public static readonly Tuned<int> DecisionProbeLines = new(6);

        // This decision's start, kept for its other searches (the rule gate's check): its key, the prompts recorded, the start (null: none reached it).
        private (string Key, int Turn, int Checkpoints, TurnReplay? Replay)? _decisionStart;

        /// <summary>The turn's board built at this prompt (or at the latest earlier one whose lines reach it), or null.</summary>
        private async Task<TurnReplay?> AtDecisionAsync(DuelBotWrapper bot, BotState rootState, IReadOnlyList<string> options, string rootKey,
            List<ReplayCheckpoint> checkpoints, SearchView turnStart, bool ours, bool quiet)
        {
            if (!OcgDuel.SupportsMidTurn || checkpoints.Count == 0)
                return null;
            int turn = _currentHeader.CurrentTurn;
            if (_decisionStart is { } kept && kept.Key == rootKey && kept.Turn == turn && kept.Checkpoints == checkpoints.Count)
                return kept.Replay;
            var root = checkpoints[^1].View.Clone();
            await FillTurnFactsAsync(root);
            checkpoints = checkpoints.Take(checkpoints.Count - 1).Append(checkpoints[^1] with { View = root }).ToList();
            TurnReplay? replay = null;
            List<string> tried = new();
            try
            {
                (replay, tried, _) = await Task.Run(() => TurnReplay.FindStart(checkpoints, turnStart, ours, turn, options, !ours, DecisionStartsTried,
                    start => ProbeStart(start, rootState, options, rootKey)));
            }
            catch (Exception ex)
            {
                tried.Add($"failed: {ex.Message}");
            }
            if (replay != null)
                bot.LogNote($"search: {replay.DescribeBuild()}");
            else if (!quiet)
                bot.LogNote($"search: no board built at the decision reaches this {rootState} ({string.Join(" | ", tried.Take(3))})");
            _decisionStart = (rootKey, turn, checkpoints.Count, replay);
            return replay;
        }

        /// <summary>A main or battle decision of ours: its board built at it, its earlier effects this turn recreated; null: the plain rebuild.</summary>
        private async Task<TurnReplay?> AtMainDecisionAsync(DuelBotWrapper bot, BotState rootState, IReadOnlyList<string> options, string rootKey, SearchView view)
        {
            if (IsSearchTwin || !OcgDuel.SupportsMidTurn || _turnStart is not { } start || start.Turn != _currentHeader.CurrentTurn ||
                _checkpoints.Count == 0 || _checkpoints[^1].Answer != null || _checkpoints[^1].State != rootState || !IsOwnTurn(_currentHeader))
                return null;
            try
            {
                var checkpoints = _checkpoints.Select(c => c.ToReplay()).ToList();
                checkpoints[^1] = checkpoints[^1] with { View = view };
                var replay = TurnReplay.AtDecision(checkpoints, checkpoints.Count - 1, true, start.Turn, options, start.View);
                var (reached, why) = await Task.Run(() => TurnReplay.ProbeAndAdjust(replay, options, start => ProbeStart(start, rootState, options, rootKey)));
                if (reached > 0)
                {
                    if (replay.Start.Ghosts.Count > 0 || replay.TakenOut.Count > 0 || replay.LetIn.Count > 0)
                        bot.LogNote($"search: {replay.DescribeBuild()}");
                    return replay;
                }
                bot.LogNote($"search: the board built at this {rootState} doesn't reach it ({why}); the plain rebuild");
            }
            catch (Exception ex)
            {
                bot.LogNote($"search: the board couldn't be built at this {rootState} ({ex.Message}); the plain rebuild");
            }
            return null;
        }

        /// <summary>What the turn's checkpoints don't hold of the turn so far (as a main decision's view).</summary>
        private async Task FillTurnFactsAsync(SearchView view)
        {
            int turn = _currentHeader.CurrentTurn;
            view.RealTurn = turn;
            view.FirstTurnOfDuel = turn == 1;
            view.ActivatedThisTurn.Clear();
            view.ActivatedThisTurn.AddRange(_activations.Cards);
            view.LylaEffectUsed = LylaEffectTurn == turn;
            view.OnlyAttackerZone = _siroccoTarget.Turn == turn ? _siroccoTarget.Zone : -1;
            view.Main2Summoned.Clear();
            if (_main2Summons.Turn == turn)
                view.Main2Summoned.AddRange(_main2Summons.Codes);
            view.Record = await BuildTurnRecordAsync();
        }

        private TurnReplay.ProbeResult ProbeStart(TurnReplay replay, BotState rootState, IReadOnlyList<string> options, string rootKey)
        {
            var tree = new MctsTree { Label = "probe" };
            var settings = new SearchSettings(BudgetMs: 700, Threads: 1, MaxIterations: DecisionProbeLines, Horizon: DefaultSearchHorizon);
            var view = replay.Start;
            // Replay can use card and prompt rules on the way to the root. The probe never scores a
            // completed line, so it does not need the opponent's attacker or trap odds.
            var evaluator = new BoardEvaluator(new CardValues(view.OwnGrave, view.EnemyGrave), SearchCardBonus, view, SearchGraveSetup)
            {
                BackrowDoomRule = SearchBackrowDoomRule,
                MstOwnFutureFusion = SearchMstOwnFutureFusion,
                DeckSendPick = SearchDeckSendPick,
                StrongMonsterAttack = StrongMonsterAttack,
            };
            var probe = new Mcts(view, tree, tree.Root, rootState, null, Array.Empty<int>(), settings, evaluator, null)
            {
                MayChoose = PlanMayChoose, Suggestions = PlanSuggestions,
                FromTurnStart = replay, RootKey = rootKey, LiveRootKeys = options, ProbeRootOnly = true,
            };
            var outcome = probe.Run(Interlocked.Increment(ref _searchSeed));
            return new(probe.ProbeArrivals, probe.FirstReplayMiss ?? outcome.FirstFailure ?? "no line",
                probe.RootExtras.Keys.ToList(), probe.RootLacks.Keys.ToList());
        }
    }
}
