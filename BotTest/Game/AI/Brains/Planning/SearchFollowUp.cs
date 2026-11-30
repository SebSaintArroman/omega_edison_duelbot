using BotTest.Game.AI.Search;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Brains
{
    public abstract partial class DeckBotBrain
    {
        // The MCTS's picks for the move it chose over the brain's (see FollowPlan), and how far along we are.
        private (int Turn, List<PlanStep> Steps, int Next)? _plan;

        /// <summary> The picks after a move: when the MCTS replaced the brain's move, the picks along its
        /// most-visited line (a combo needs its exact search, cost and target); otherwise the brain's, and the
        /// MCTS's line is only logged.
        /// </summary>
        private void FollowPlan(DuelBotWrapper bot, SearchOutcome outcome, string chosenKey, int turn, bool overriding)
        {
            _plan = null;
            if (outcome.Plans?.GetValueOrDefault(chosenKey) is not { Count: > 0 } steps)
                return;
            if (overriding)
            {
                _plan = (turn, steps, 0);
                bot.LogNote($"search: following its line: {string.Join(" -> ", steps.Select(s => s.Label))}");
            }
        }

        /// <summary> The search replaced the brain's move. Its later main / battle steps are not committed to:
        /// every decision searches again, continuing the same tree (every line played so far still counts), so no
        /// step is taken on a few lines. Routines, the brain's own sequences, are still followed whole.
        /// </summary>
        private void CommitLineIfOverriding(DuelBotWrapper bot, SearchOutcome outcome, string chosenKey, int turn, bool overriding)
        {
            if (IsSearchTwin)
                return;
            // The line behind the move played (ours or the brain's): our chains in our turn are checked against it.
            _expectedLine = (turn, outcome.RootLines?.GetValueOrDefault(chosenKey) ?? new List<PlanStep>());
            // The move played and the lines behind it: a later decision this turn's tree can't find is a desync only when the
            // tree had explored past this move (DESYNC), not when it barely tried it.
            _lastPlayed = (turn, outcome.Stat(chosenKey)?.Label ?? DescribeKey(chosenKey), outcome.Stat(chosenKey)?.Visits ?? 0);
            if (overriding)
                bot.LogNote("search: the next decision searches again from there (continuing this tree)");
        }

        // The line behind the last move played this turn (its steps, our chains included), for spotting unplanned chains.
        private (int Turn, List<PlanStep> Steps)? _expectedLine;

        // Where our last searched decision sat in its tree: the way from there to the next decision shows their choices.
        private (int Turn, MctsTree Tree, MctsNode Start)? _lastSearchStart;
        private bool _keyMismatchLogged;

        /// <summary>
        /// On the way from our last searched decision this turn to this one (by its decision key), an outcome the plan couldn't
        /// know: their pick among more than one genuinely different card (Fortress destroying one of ours, a revive with
        /// different targets, one from their unknown hand), or chance (a coin, a die, a random selection). Then the memory is
        /// wiped (true). A pick with a single distinct answer was played out by the lines: the plan continues.
        /// </summary>
        private bool OpenChoiceSinceLastSearch(DuelBotWrapper bot, string key)
        {
            if (IsSearchTwin || _wipeTrees || _lastSearchStart is not { } prev || prev.Turn != _currentHeader.CurrentTurn || !IsOwnTurn(_currentHeader))
                return false;
            var (reached, open) = prev.Tree.TheirChoicesOnTheWay(prev.Start, key);
            if (!reached || open <= 1)
                return false;
            WipeTurnRecord(bot, $"an outcome the plan couldn't know since the last decision (their pick among {open} different cards, or chance)");
            return true;
        }

        /// <summary>The same check before a routine's next step (no search runs there): a wipe ends the routine first.</summary>
        internal async Task CheckOpenChoiceBeforeStepAsync(DuelBotWrapper bot, BotState state, IEnumerable<string> offered)
        {
            if (IsSearchTwin || _wipeTrees || _lastSearchStart is not { } prev || prev.Turn != _currentHeader.CurrentTurn || !IsOwnTurn(_currentHeader))
                return;
            try
            {
                var view = await BuildSearchViewAsync(bot);
                OpenChoiceSinceLastSearch(bot, DecisionKey.Of(state, view, offered));
            }
            catch (Exception ex)
            {
                bot.LogNote($"search: couldn't check the way since the last decision ({ex.Message})");
            }
        }

        // The last searched move played (its label and the lines behind it), for telling a desync from a barely-explored move.
        private (int Turn, string Label, int Lines)? _lastPlayed;
        // The previous decision's, kept while this decision searches (the desync check reads it).
        private (int Turn, string Label, int Lines)? _prevPlayed;

        // The next planned step when it answers this kind of prompt (this turn), else null.
        private PlanStep? NextStep(BotState state) =>
            _plan is { } plan && plan.Turn == _currentHeader.CurrentTurn && plan.Next < plan.Steps.Count && SamePrompt(plan.Steps[plan.Next].State, state)
                ? plan.Steps[plan.Next] : null;

        // A tribute is a SelectTribute prompt in the simulator but often a SelectCard with the release hint on
        // Omega.
        private static bool SamePrompt(BotState planned, BotState live) =>
            planned == live || planned is BotState.SelectCard or BotState.SelectTribute && live is BotState.SelectCard or BotState.SelectTribute;

        private void StepDone(PlanStep step, bool followed)
        {
            if (_plan is not { } plan)
                return;
            if (followed)
            {
                _plan = plan with { Next = plan.Next + 1 };
                _trackedBot?.LogNote($"search: next step of its line: {step.Label}");
            }
            else
            {
                _plan = null;
                _trackedBot?.LogNote($"search: its line stops ({step.Label} isn't on offer); the brain picks");
            }
        }

        public IList<byte>? PlannedCards(BotState state, DynamicCard[] cards, int minimum, int maximum, bool cancelable)
        {
            // The plan's own pick at its node (a search's card, a target, a cost): the plan decides, not the brain. Never its "cancel".
            var offeredPicks = SearchActions.CardPicks(cards, minimum, maximum, cancelable);
            if (PlanAnswer(state, offeredPicks.Select(p => p.Key).ToList(), "pick") is string planPick && planPick != "cancel")
            {
                var chosen = offeredPicks.First(p => p.Key == planPick);
                _trackedBot?.LogNote($"search: {chosen.Label} (the plan)");
                return chosen.Indexes.Select(i => (byte)i).ToList();
            }
            if (NextStep(state) is not { } step)
                return null;
            // A planned "cancel" is never followed: cancelling an attack target or a cost the brain chose to pay
            // throws the play away.
            if (step.Key == "cancel")
            {
                StepDone(step, false);
                return null;
            }
            // The brain chose this target itself when it decided the effect (PlanTarget: Sirocco's boost on Bora, a
            // removal target): its pick stands. The plan goes on.
            if (_plannedTarget is { } own && own.Turn == _currentHeader.CurrentTurn &&
                cards.Any(card => card.CurrentCoordinates.Location == own.Location && card.CurrentCoordinates.Sequence == own.Sequence &&
                                  card.CurrentCoordinates.Controller == own.Controller))
            {
                _plan = _plan is { } p ? p with { Next = p.Next + 1 } : null;
                _trackedBot?.LogNote($"search: its line's step {step.Label} skipped, the brain's own target stands");
                return null;
            }
            // A tribute the brain already planned stands.
            if (_tributePlan is { } tributes && tributes.Turn == _currentHeader.CurrentTurn)
            {
                _plan = _plan is { } skip ? skip with { Next = skip.Next + 1 } : null;
                _trackedBot?.LogNote($"search: its line's step {step.Label} left to the brain (its own tribute plan)");
                return null;
            }
            var picks = SearchActions.CardPicks(cards, minimum, maximum, cancelable);
            // The same pick with a card in another zone counts (a line from dead time; see SearchActions.MatchKey).
            var liveKey = SearchActions.MatchKey(step.Key, picks.Select(p => p.Key).ToList());
            var pick = liveKey == null ? null : picks.First(p => p.Key == liveKey);
            StepDone(step, pick != null);
            return pick?.Indexes.Select(i => (byte)i).ToList();
        }

        public bool? PlannedEffectYn(SelectEffectYnData data)
        {
            var planned = PlannedYesNo(BotState.SelectEffectYn);
            // A trigger the deck always uses beats a planned "no".
            if (planned == false && AlwaysTriggers(data.EffectCard))
            {
                _trackedBot?.LogNote($"planned 'no' ignored: {CardNames.Get(data.EffectCard.ID)} always triggers");
                return true;
            }
            return planned;
        }

        /// <summary>The last main-phase move sent: turn, action, and the card's id (0 if none).</summary>
        protected (int Turn, MainAction Action, int CardId) LastMainMove { get; set; }

        /// <summary>The turn number of the decision being made.</summary>
        protected int CurrentTurnNumber => _currentHeader.CurrentTurn;

        public bool AlwaysUses(SelectEffectYnData data) => data.EffectCard is { } card && AlwaysTriggers(card);

        /// <summary>Optional effects the deck always uses when offered (no plan may decline them). Default: none.</summary>
        protected virtual bool AlwaysTriggers(DynamicCard card) => false;

        public bool? PlannedYesNo(BotState state)
        {
            if (PlanAnswer(state, new[] { "yes", "no" }, "yes/no") is string planYn)
                return planYn == "yes";
            if (NextStep(state) is not { } step)
                return null;
            StepDone(step, step.Key is "yes" or "no");
            return step.Key switch { "yes" => true, "no" => false, _ => null };
        }

        /// <summary>The plan's choice at a keyed prompt (a position, plan step 5), or null when no plan covers it.</summary>
        public string? PlannedChoice(BotState state, IReadOnlyList<string> options)
        {
            if (PlanAnswer(state, options, state == BotState.SelectPosition ? "position" : state.ToString()) is string planned)
                return planned;
            if (NextStep(state) is not { } step)
                return null;
            bool offered = options.Contains(step.Key);
            StepDone(step, offered);
            return offered ? step.Key : null;
        }

        public int? PlannedOption(int[] options)
        {
            if (PlanAnswer(BotState.SelectOption, options.Select(o => $"option:{o}").ToList(), "option") is string planOption)
                return Array.FindIndex(options, o => $"option:{o}" == planOption) is var planIndex and >= 0 ? planIndex : null;
            if (NextStep(BotState.SelectOption) is not { } step)
                return null;
            int index = Array.FindIndex(options, o => $"option:{o}" == step.Key);
            StepDone(step, index >= 0);
            return index >= 0 ? index : null;
        }
    }
}
