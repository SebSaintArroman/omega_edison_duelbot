using BotTest.Game.AI.Search;
using DuelSim.Data;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary> The MCTS at our decisions: the brain decides; after it picks its main-phase or battle action, the
    /// MCTS (Search/Mcts.cs) searches the decision, continuing whatever tree dead time and earlier decisions grew
    /// for this board, and replaces the brain's pick only when its own move is clearly better ("Brain, MCTS only
    /// adds combos"). When it does, the picks along its line are followed too, so a combo comes out as found;
    /// otherwise every pick is the brain's. Off when the budget is 0 or the engine isn't available.
    /// </summary>
    public abstract partial class DeckBotBrain : IDecisionRefiner
    {
        /// <summary>Default thinking time per decision (ms): always on, 2000 unless DUELBOT_SEARCH_MS says
        /// otherwise (0 = off).</summary>
        public static int DefaultSearchBudgetMs { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("DUELBOT_SEARCH_MS"), out int ms) ? Math.Max(0, ms) : 2000;

        /// <summary>Search threads per decision, from DUELBOT_SEARCH_THREADS (default: all cores but two).</summary>
        public static int DefaultSearchThreads { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("DUELBOT_SEARCH_THREADS"), out int t) ? Math.Max(1, t) : Math.Max(1, Environment.ProcessorCount - 2);

        /// <summary>Turns each line plays (2 = rest of ours + their whole reply), from
        /// DUELBOT_SEARCH_HORIZON.</summary>
        public static int DefaultSearchHorizon { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("DUELBOT_SEARCH_HORIZON"), out int h) ? Math.Clamp(h, 1, 5) : 2;

        /// <summary>The first decision of each of our turns gets this much extra (ms) by default; DuelSim's --dead-time sets it to stand in for their-turn thinking.</summary>
        // Extra on top of the usual per-decision budget (2 s), for 4 s in total on the turn's first decision.
        public static int DefaultTurnStartMs { get; set; } = 2000;

        /// <summary>This brain's thinking time per decision (ms); 0 = no search.</summary>
        public int SearchBudgetMs { get; set; } = DefaultSearchBudgetMs;

        /// <summary>
        /// Deck-specific setups for the search's position score, on our side of where a line ends (added to the generic
        /// terms: card effects, graveyard cards that work from there, tribute fodder for a hand monster). In card units
        /// (a card in hand is about 0.5-1). Runs on search threads: read only the summary (and SearchHost card data).
        /// </summary>
        internal virtual double SearchSetupValue(DuelSim.Engine.SideSummary own) => 0;

        internal virtual Func<DuelSim.Engine.SideSummary, double> SearchSetupFor(SearchView view) => SearchSetupValue;

        internal virtual bool RewardGladiatorBattles => false;

        internal virtual Func<bool, DuelPhase, DuelSim.Engine.SideSummary, bool>? SearchBackrowDoomRule => null;

        /// <summary> Whether Mystical Space Typhoon may target our own Future Fusion in the Draw Phase: Machina
        /// Jinzo only.
        /// </summary>
        internal virtual bool SearchMstOwnFutureFusion => false;

        /// <summary>
        /// The deck's pick among the good DARK discards a deck send (Armageddon Knight, Dark Grepher) may take, for the search's rules: the
        /// offered ids and our graveyard in, the allowed ids out. Null: any of them.
        /// </summary>
        internal virtual Func<int[], IReadOnlyCollection<int>, int[]>? SearchDeckSendPick => null;

        /// <summary>The deck's value for next turn at the end of a line, given the cards we activated this turn (Black Whirlwind's kept
        /// Normal Summon). Card units; 0 by default.</summary>
        internal virtual double SearchNextTurnValue(DuelSim.Engine.SideSummary own, IReadOnlyCollection<int> activatedThisTurn) => 0;


        /// <summary>Our field cards lost later regardless, read as our turn ends, given the cards we activated this turn (Future Fusion's
        /// Overdragon): which codes are lost (the board scorer costs each at its value), or null for none (the default).</summary>
        internal virtual Func<int, bool>? SearchFieldLostAfterTurn(DuelSim.Engine.SideSummary ownAtTurnEnd, IReadOnlyCollection<int> activatedThisTurn) => null;

        /// <summary>The search plays Master Duel rules (Master Rule 5 field): Speed and Rush brains turn it off.</summary>
        protected virtual bool PlaySearchSupported => true;

        // Rules that fired while the brain made the current main-phase / battle decision (see Rule), in order: the last is
        // usually the one that picked the action. Reported with the search verdict, to show which rules the search overrides.
        private readonly List<string> _decisionRules = new();

        public void BeginDecision()
        {
            _decisionRules.Clear();
            _holds.Clear();
            _plan = null; // a plan covers the picks after one main/battle decision, up to the next
            _planAdoptedThisDecision = false;
            _materialsPicked.Clear();
        }

        /// <summary>A search option key in words ("set Icarus Attack"), for the log.</summary>
        private static string DescribeKey(string key)
        {
            if (key == SearchActions.SetWindowKey)
                return "go to the set window";
            if (key.StartsWith(SearchActions.SetPlanPrefix, StringComparison.Ordinal))
                return "set " + string.Join(", ", SearchActions.SetPlanCards(key).Select(k => OmegaBotWrapper.Logging.CardNames.Get(SearchActions.KeyCardId(k))));
            string verb = key.Split(':')[0] switch
            {
                "attack" => "attack with",
                var n when int.TryParse(n, out int a) => (MainAction)a switch
                {
                    MainAction.Summon => "summon", MainAction.SpSummon => "special summon", MainAction.Repos => "change position of",
                    MainAction.SetMonster or MainAction.SetSpell => "set", MainAction.Activate => "activate", _ => n
                },
                var other => other
            };
            return $"{verb} {OmegaBotWrapper.Logging.CardNames.Get(SearchActions.KeyCardId(key))}";
        }

        private static bool _searchProblemLogged;
        private DeckList? _ownDeckList;

        private int? _ownLargestNormalAttack;

        /// <summary> The biggest ATK among the Level 4-or-lower main-deck monsters of our deck list (what we can
        /// Normal Summon), or null without a list. The threat bar starts here.
        /// </summary>
        protected int? OwnLargestNormalAttack(DuelBotWrapper? bot)
        {
            if (_ownLargestNormalAttack is { } known)
                return known;
            if (bot == null || !SearchHost.Available)
                return null;
            _ownDeckList ??= string.IsNullOrEmpty(bot.DeckHash) ? null :
                DeckCode.Decode(bot.DeckName ?? "own", bot.DeckHash, SearchHost.Cards, SearchHost.Scripts);
            if (_ownDeckList == null)
                return null;
            int best = 0;
            foreach (int id in _ownDeckList.Main.Distinct())
                if (SearchHost.Cards.Get(id) is { } card && (card.Type & 0x1) != 0 && !card.IsExtraDeckMonster && card.Level <= 4)
                    best = Math.Max(best, card.Attack);
            _ownLargestNormalAttack = best;
            return best;
        }

        // The copies of each card in our deck list, counted once per list.
        private DeckList? _ownDeckCountsOf;
        private Dictionary<int, int> _ownDeckCounts = new();

        private List<int> RemainingOwnDeck(DuelBotWrapper bot, IEnumerable<int> seen)
        {
            _ownDeckList ??= string.IsNullOrEmpty(bot.DeckHash) ? null :
                DeckCode.Decode(bot.DeckName ?? "own", bot.DeckHash, SearchHost.Cards, SearchHost.Scripts);
            if (_ownDeckList == null)
                return new List<int>();
            if (!ReferenceEquals(_ownDeckCountsOf, _ownDeckList))
            {
                _ownDeckCounts = _ownDeckList.Main.GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
                _ownDeckCountsOf = _ownDeckList;
            }
            var left = new Dictionary<int, int>(_ownDeckCounts);
            foreach (int id in seen)
            {
                if (left.TryGetValue(id, out int copies) && copies > 0)
                    left[id] = copies - 1;
                else
                {
                    static int Canonical(int code) => SearchHost.CanonicalId(code) is > 0 and var alias ? alias : code;
                    int canonical = Canonical(id);
                    int match = _ownDeckList.Main.FirstOrDefault(code => left[code] > 0 &&
                        Canonical(code) == canonical);
                    if (match > 0)
                        left[match]--;
                }
            }
            return left.SelectMany(entry => Enumerable.Repeat(entry.Key, entry.Value)).ToList();
        }
        private int _searchSeed = Environment.TickCount;
        private Random? _simulationRandom;

        // This decision's scenarios for their set cards (BuildSetScenarios), null when none.
        private List<SetScenario>? _scenarios;

        internal void SetSimulationSeed(int seed)
        {
            _searchSeed = seed;
            _hunchRandom = new Random(unchecked(seed * 17 + 3));
            _simulationRandom = new Random(seed);
        }
        // Whether our Normal Summon looked used at this turn's last main-phase decision (for battle decisions).
        private (int Turn, bool Used) _normalSummonSeen = (-1, false);
        // This brain's own tree for the turn when there's no dead-time search (DuelSim): decisions of the turn still share it.
        private (int Turn, MctsTree Tree)? _turnTree;

        public async Task<IdleCmdResponse> RefineIdleAsync(DecisionContext<IdleCmdData> context, IdleCmdResponse brainChoice, CancellationToken ct = default)
        {
            if (!IsSearchTwin)
                _expectedLine = null; // only this decision's own search says what the chains after it should be
            if (!IsSearchTwin)
                { _prevPlayed = _lastPlayed; _lastPlayed = null; }
            var chosen = await RefineIdleCoreAsync(context, brainChoice, ct);
            if (!await SharedIdleMoveAllowedAsync(context, chosen))
            {
                if (await SharedIdleMoveAllowedAsync(context, brainChoice))
                    chosen = brainChoice;
                else if (context.StateData.CanEndPhase)
                    chosen = MainAction.ToEndPhase;
                else if (context.StateData.CanBattlePhase)
                    chosen = MainAction.ToBattlePhase;
            }
            chosen = await SetDustshootBeforeEndingAsync(context, chosen);
            // The move is final: commitments made for it take effect, the rest are dropped; tracking (DeckBotBrain.TurnPlan).
            await AfterMainMoveAsync(context, chosen, brainChoice);
            return chosen;
        }

        private async Task<IdleCmdResponse> RefineIdleCoreAsync(DecisionContext<IdleCmdData> context, IdleCmdResponse brainChoice, CancellationToken ct)
        {
            // Pot of Greed at the first chance, always: a fixed rule ahead of the deck's own choice and the search.
            // Its two cards change the hand so much that the next decision is thought through afresh, like the
            // first decision of a turn: a new tree and the turn-start budget (4 s in total).
            if (TryGetActivable(context.StateData, PotOfGreed, out var pot))
            {
                context.Bot.LogNote("mandatory action: activate Pot of Greed at the first opportunity");
                if (!IsSearchTwin)
                {
                    _turnStartTurn = -1;
                    _turnStartWarm = (-1, 0);
                    _turnTree = null;
                }
                return pot.MainActivateFromIndex();
            }
            if (await MandatoryAllureAsync(context.StateData) is IdleCmdResponse allure)
            {
                context.Bot.LogNote("mandatory action: activate Allure of Darkness at the first opportunity with a DARK monster in hand");
                return allure;
            }
            try
            {
                // whichever rule chose the Battle Phase, spare attackers go to defence first against a likely
                // Mirror Force (the next decision comes back here for the next one, then the Battle Phase). Ending
                // the turn over the hand limit (more than 6: the End Phase discards down to 6): set spells/traps
                // first, traps before spells, rather than discard them for nothing; then the deck's own last resort
                // (Machina: a Fortress summon).
                if (brainChoice.Action == MainAction.ToEndPhase && !IsSearchTwin &&
                    ((DuelPhase)context.Header.CurrentPhase == DuelPhase.Main2 ||
                     (DuelPhase)context.Header.CurrentPhase == DuelPhase.Main1 && !context.StateData.CanBattlePhase) &&
                    await HandLimitPlayAsync(context) is IdleCmdResponse handLimit)
                    brainChoice = handLimit;
                if (brainChoice.Action == MainAction.ToBattlePhase && await ShelterBeforeBattleAsync(context) is IdleCmdResponse shelter)
                    brainChoice = shelter;
                // our set MST at a fresh set card before a key monster attacks.
                else if (brainChoice.Action == MainAction.ToBattlePhase && await MstBeforeKeyAttackAsync(context) is IdleCmdResponse mstFirst)
                    brainChoice = mstFirst;
                // a non-expendable summon into a likely Ryko waits for next turn (a medium-weight roll): the brain
                // is asked again without it.
                if (brainChoice.Action is MainAction.Summon or MainAction.SpSummon)
                {
                    var list = (brainChoice.Action == MainAction.Summon ? context.StateData.SummonableCards : context.StateData.SpecialSummonableCards) ?? Array.Empty<DynamicCard>();
                    var summon = list.FirstOrDefault(c => c.ActionIndex != null && c.ActionIndex.Length > (int)brainChoice.Action &&
                                                          c.ActionIndex[(int)brainChoice.Action] == brainChoice.Index);
                    if (await RykoBeforeSummonAsync(context, summon) is string rykoHold && Rule(DeckRules.RykoHoldsBigSummon))
                    {
                        context.Bot.LogNote($"deck brain: {rykoHold}: the brain picks again without it");
                        Hold(summon.ID, brainChoice.Action, DeckRules.RykoHoldsBigSummon);
                        if (_planAdoptedThisDecision)
                            DropPlan(context.Bot, $"its first move ({CardNames.Get(summon.ID)}) waits for next turn (likely Ryko)");
                        var without = context.StateData;
                        without.SummonableCards = (without.SummonableCards ?? Array.Empty<DynamicCard>()).Where(c => !c.IsCode(summon.ID)).ToArray();
                        without.SpecialSummonableCards = (without.SpecialSummonableCards ?? Array.Empty<DynamicCard>()).Where(c => !c.IsCode(summon.ID)).ToArray();
                        context = context with { StateData = without };
                        brainChoice = await OnIdleCmdAsync(context, ct);
                    }
                }
                await HoldEmptyBurialSetAsync(context);
                await HoldForTorrentialTestAsync(context);
                await HoldSmashingGroundAsync(context);
                var idle = context.StateData;
                await RecordActivationHoldsAsync(context.Bot, context.Header, idle.ActivableCards,
                    (DuelPhase)context.Header.CurrentPhase == DuelPhase.Main1 &&
                    (idle.CanBattlePhase || (idle.SummonableCards?.Length ?? 0) > 0 || (idle.SpecialSummonableCards?.Length ?? 0) > 0));
                HoldHandTrapSets(context);
                await HoldSetsBeforeBattleAsync(context);
                await HoldSummonsBeforeRemovalAsync(context);
                await HoldPlagueBeforeBigSummonAsync(context);
                await HoldGottomsTributingItselfAsync(context);
                await HoldTrapDustshootUnsetAsync(context);
                await DeckHoldsAsync(context);
                return await SearchIdleAsync(context, brainChoice, ct);
            }
            catch (Exception ex)
            {
                // The search must never cost the bot its answer.
                context.Bot.LogNote($"search failed, keeping the brain's choice: {ex.Message}");
                return brainChoice;
            }
        }

        private async Task<IdleCmdResponse> SearchIdleAsync(DecisionContext<IdleCmdData> context, IdleCmdResponse brainChoice, CancellationToken ct)
        {
            var data = context.StateData;
            bool summonUsed = NormalSummonUsed(context.Header);
            _normalSummonSeen = (context.Header.CurrentTurn, summonUsed);
            // The line the search committed to when it replaced the brain's move: its next step, while it's on offer.
            bool searchWanted = SearchWanted(context.Bot);
            if (!searchWanted && _searchLine == null)
                return brainChoice;
            var all = SearchActions.Idle(data);
            var blocked = await BlockedIdleMovesAsync(context, all.Select(choice => choice.Response));
            bool Allowed(SearchActions.Choice<IdleCmdResponse> choice) => !blocked.Contains((choice.Response.Action, choice.Response.Index));
            var idleChoices = all.Where(Allowed).ToList();
            if (!IsSearchTwin && NextSearchLineKey(context.Bot, BotState.SelectIdleCmd, idleChoices.Select(c => c.Key).ToList()) is string lineKey)
                return idleChoices.First(c => c.Key == lineKey).Response;
            if (!searchWanted)
                return brainChoice;
            // Options the deck rules out entirely (e.g. Blackwing's Blizzard without a revive target) are left out of what the search may pick.
            var choices = SearchActions.Idle(WithoutRuledOut(data)).Where(Allowed).ToList();
            // In the set window (we set a card this Main Phase) only sets, position changes, the Battle Phase and the end
            // of the turn; no more spell/trap sets once its set plan is played out.
            bool inSetWindow = !IsSearchTwin && InSetWindow(context.Header), setPlanDone = inSetWindow && SetPlanDone(context.Header);
            if (inSetWindow)
                choices = choices.Where(c => c.Response.Action is MainAction.SetMonster or MainAction.ToEndPhase or MainAction.ToBattlePhase ||
                                             c.Response.Action == MainAction.Repos && !SearchActions.IsFlipSummon(data, c.Response) ||
                                             c.Response.Action == MainAction.SetSpell && !setPlanDone).ToList();
            var brainKey = choices.FirstOrDefault(c => c.Response.Action == brainChoice.Action && c.Response.Index == brainChoice.Index)?.Key;
            // The spell/trap sets are one move, the set window (SearchActions.SetWindowKey). A brain's set means "go to the set window", whichever
            // card it names (even a forbidden one); the card is only the backup when the search has no result or no set plan.
            var spellSets = choices.Where(c => c.Response.Action == MainAction.SetSpell).ToList();
            var keys = choices.Where(c => c.Response.Action != MainAction.SetSpell).Select(c => c.Key).ToHashSet();
            if (spellSets.Count > 0)
                keys.Add(SearchActions.SetWindowKey);
            string? searchBrainKey = spellSets.Count > 0 && brainChoice.Action == MainAction.SetSpell
                ? SearchActions.SetWindowKey : brainKey;
            if (searchBrainKey == null && inSetWindow && keys.Contains("end"))
            {
                context.Bot.LogNote("search: in the set window: the brain's move isn't a set, a position change, the Battle Phase or the end of the turn; ending the turn stands in for it");
                searchBrainKey = "end";
            }
            // The brain's move is forbidden (a blocked or ruled-out one): every allowed move is still searched, with the Battle Phase or the end
            // of the turn standing in for it.
            if (searchBrainKey == null && keys.Count > 0)
            {
                searchBrainKey = keys.Contains("battle") ? "battle" : keys.Contains("end") ? "end" : keys.First();
                context.Bot.LogNote($"search: the brain's move isn't allowed here; {searchBrainKey} stands in for it and every allowed move is searched");
            }
            IdleCmdResponse ResponseFor(string key) => key == brainKey ? brainChoice : choices.First(c => c.Key == key).Response;
            if (searchBrainKey == null)
                return brainChoice;
            if (keys.Count < 2 && searchBrainKey != SearchActions.SetWindowKey)
                return ResponseFor(searchBrainKey);
            int turn = context.Header.CurrentTurn;
            var phase = (DuelPhase)context.Header.CurrentPhase;
            string? firstDefensiveSet = searchBrainKey == SearchActions.SetWindowKey &&
                spellSets.FirstOrDefault(c => c.Response.Action == brainChoice.Action && c.Response.Index == brainChoice.Index) is { } brainSet &&
                IsDefensiveTrap(SearchActions.KeyCardId(brainSet.Key)) &&
                !(await CurrentField.GetCardsInSpellZone()).Any(card => !card.IsFaceup() && IsDefensiveTrap(card.ID))
                    ? brainSet.Key : null;
            var outcome = await SearchUntilSureAsync(context.Bot, BotState.SelectIdleCmd, searchBrainKey, all.Select(c => c.Key).ToList(), keys, summonUsed,
                battleDone: phase == DuelPhase.Main2, inBattle: false, ct, firstDefensiveSet);
            if (outcome == null)
                return searchBrainKey == SearchActions.SetWindowKey ? (brainKey != null ? brainChoice : spellSets[0].Response) : ResponseFor(searchBrainKey);
            var better = Better(context.Bot, outcome, searchBrainKey, keys, "main", turn, firstDefensiveSet);
            string chosenKey = better?.Key ?? searchBrainKey;
            if (chosenKey == SearchActions.SetWindowKey)
                return StartSetPlan(context.Bot, context.Header, outcome, spellSets, brainChoice, overriding: better != null);
            FollowPlan(context.Bot, outcome, chosenKey, turn, overriding: better != null);
            CommitLineIfOverriding(context.Bot, outcome, chosenKey, turn, overriding: better != null);
            return ResponseFor(chosenKey);
        }

        private static bool IsDefensiveTrap(int code) => SearchHost.Cards.Get(code) is { } card &&
            (card.Type & (int)CardType.Trap) != 0 &&
            (CardValues.Protection(card.Type, card.Text) > 0 || (CardValues.Removal(card.Type, card.Text) & Removes.Monster) != 0);

        // ------------------------------------------------------------------ the set window

        /// <summary>The plan source of a set plan being played out (TurnPlan.AdoptPlan).</summary>
        private const string SetPlanSource = "set window";

        // The Main Phase (turn, phase) in which the real turn set a card (the set window is open), and the one whose set plan was played out.
        private (int Turn, int Phase) _setWindowAt = (-1, -1);
        private (int Turn, int Phase) _setPlanDoneAt = (-1, -1);

        private bool InSetWindow(BotStateHeader header) => _setWindowAt == (header.CurrentTurn, header.CurrentPhase);

        private bool SetPlanDone(BotStateHeader header) => _setPlanDoneAt == (header.CurrentTurn, header.CurrentPhase);

        /// <summary>A set made in a Main Phase opens the real turn's set window (DeckBotBrain.TurnPlan.AfterMainMoveAsync).</summary>
        private void NoteSetWindow(BotStateHeader header, MainAction action)
        {
            if (!IsSearchTwin && action is MainAction.SetSpell or MainAction.SetMonster &&
                (DuelPhase)header.CurrentPhase is DuelPhase.Main1 or DuelPhase.Main2)
                _setWindowAt = (header.CurrentTurn, header.CurrentPhase);
        }

        /// <summary> The set window was chosen: the search's set plan (every spell/trap it sets) is played in a
        /// random order. Its first set now, the rest as a plan followed whole; anything the plan didn't expect
        /// (their chain: a new card revealed) drops it, and the next decision plans the set window afresh from the
        /// cards left.
        /// </summary>
        private IdleCmdResponse StartSetPlan(DuelBotWrapper bot, BotStateHeader header, SearchOutcome outcome,
            List<SearchActions.Choice<IdleCmdResponse>> spellSets, IdleCmdResponse brainChoice, bool overriding)
        {
            CommitLineIfOverriding(bot, outcome, SearchActions.SetWindowKey, header.CurrentTurn, overriding);
            var offered = spellSets.Select(c => c.Key).ToList();
            var plan = outcome.Plans?.GetValueOrDefault(SearchActions.SetWindowKey)?.FirstOrDefault();
            var cards = plan == null ? new List<string>()
                : SearchActions.SetPlanCards(plan.Key).Select(k => SearchActions.MatchKey(k, offered)).OfType<string>().ToList();
            if (cards.Count == 0)
            {
                var fallback = spellSets.FirstOrDefault(c => c.Response.Action == brainChoice.Action && c.Response.Index == brainChoice.Index) ?? spellSets[0];
                bot.LogNote($"search: set window without an explored set plan: {fallback.Label} (the next decision plans the rest)");
                return fallback.Response;
            }
            var random = _simulationRandom ?? Random.Shared;
            var order = cards.OrderBy(_ => random.Next()).ToList();
            string Label(string key) => spellSets.First(c => c.Key == key).Label;
            bot.LogNote($"search: set window: {plan!.Label}; in a random order: {string.Join(" -> ", order.Select(Label))}");
            var rest = order.Skip(1).Select(k => new PlanStep(BotState.SelectIdleCmd, k, Label(k))).ToList();
            if (rest.Count > 0)
                AdoptPlan(bot, SetPlanSource, "the set plan, in a random order", rest);
            else
                _setPlanDoneAt = (header.CurrentTurn, header.CurrentPhase);
            return spellSets.First(c => c.Key == order[0]).Response;
        }

        public async Task<BattleCmdResponse> RefineBattleAsync(DecisionContext<BattleCmdData> context, BattleCmdResponse brainChoice, CancellationToken ct = default)
        {
            var chosen = brainChoice;
            try
            {
                // No "end the turn" from the Battle Phase: Main Phase 2 comes first, as the rules say.
                if (brainChoice.Action == BattleAction.ToEndPhase && context.StateData.CanMainPhaseTwo)
                    chosen = brainChoice = BattleAction.ToMainPhaseTwo;
                if (!IsSearchTwin)
                {
                    _expectedLine = null;
                    _prevPlayed = _lastPlayed; _lastPlayed = null;
                }
                await RecordActivationHoldsAsync(context.Bot, context.Header, context.StateData.ActivableCards, removalClearsTheWay: false);
                chosen = await SearchBattleAsync(context, brainChoice, ct);
                if (chosen.Action == BattleAction.ToEndPhase && !IsSearchTwin)
                    await RetargetDeadTimeAsync(context.Bot, context.Header, await CurrentField.GetBotField(), endingOurTurn: true);
            }
            catch (Exception ex)
            {
                context.Bot.LogNote($"battle search failed: {ex.Message}");
            }
            await RecordBattleChoiceAsync(context, chosen);
            return chosen;
        }

        private async Task<BattleCmdResponse> SearchBattleAsync(DecisionContext<BattleCmdData> context, BattleCmdResponse brainChoice, CancellationToken ct)
        {
            var offered = SearchActions.Battle(context.StateData);
            var choices = offered.Where(c => !(c.Key == "end" && context.StateData.CanMainPhaseTwo) &&
                SearchActions.BattleAttackAllowed(context.StateData, c.Response)).ToList();
            bool changedAttacker = !SearchActions.BattleAttackAllowed(context.StateData, brainChoice);
            if (changedAttacker)
            {
                ClearAim();
                brainChoice = choices.FirstOrDefault(c => c.Response.Action == BattleAction.Attack)?.Response ?? brainChoice;
            }
            // The line the search committed to when it replaced the brain's move: its next step, while it's on offer.
            if (!IsSearchTwin && NextSearchLineKey(context.Bot, BotState.SelectBattleCmd, choices.Select(c => c.Key).ToList()) is string lineKey)
            {
                var step = choices.First(c => c.Key == lineKey);
                if (lineKey.StartsWith("attack:"))
                    ClearAim(); // its target comes from the line's own pick (set by NextSearchLineKey)
                return step.Response;
            }
            if (!SearchWanted(context.Bot))
                return brainChoice;
            var brainKey = choices.FirstOrDefault(c => c.Response.Action == brainChoice.Action && c.Response.Index == brainChoice.Index)?.Key;
            if (choices.Count < 2 || brainKey == null)
                return brainChoice;

            bool summonUsed = _normalSummonSeen.Turn == context.Header.CurrentTurn && _normalSummonSeen.Used;
            var outcome = await SearchUntilSureAsync(context.Bot, BotState.SelectBattleCmd, brainKey, offered.Select(c => c.Key).ToList(),
                choices.Select(c => c.Key).ToHashSet(), summonUsed, battleDone: false, inBattle: true, ct);
            if (outcome == null)
                return brainChoice;
            var better = Better(context.Bot, outcome, brainKey, choices.Select(c => c.Key).ToHashSet(), "battle", context.Header.CurrentTurn);
            var chosen = better?.Key ?? brainKey;
            FollowPlan(context.Bot, outcome, chosen, context.Header.CurrentTurn, overriding: better != null);
            CommitLineIfOverriding(context.Bot, outcome, chosen, context.Header.CurrentTurn, overriding: better != null);
            // An attack's target is the aimed one (the brain's, or the MCTS's best by its statistics when it replaced the
            // attacker), not the line's pick.
            if (chosen.StartsWith("attack:") && _plan is { } attackPlan && attackPlan.Next < attackPlan.Steps.Count &&
                attackPlan.Steps[attackPlan.Next].State == BotState.SelectCard)
                _plan = attackPlan with { Next = attackPlan.Next + 1 };
            if (chosen.StartsWith("attack:") && (better != null || brainChoice.Action == BattleAction.Attack))
                AimAttack(context.Bot, outcome, chosen, overriding: better != null || changedAttacker);
            return better == null ? brainChoice : choices.First(c => c.Key == better.Key).Response;
        }

        private int _warmedTurn = -1;
        // The warm-up time spent at the start of this turn (ours), deducted from the turn-start step's extra thinking.
        private (int Turn, long Ms) _turnStartWarm = (-1, 0);

        /// <summary> The warm-up at the first prompt of every turn, both players': scores our deck's cards and the
        /// cards of the lists they're likely on, and loads their scripts into the search's engine duels, so
        /// searches spend their budget on lines. On their turn it runs in the background (our answers aren't
        /// delayed); on ours it runs right away, before our first decision.
        /// </summary>
        private void WarmUpAtTurnStart(DuelBotWrapper bot, BotStateHeader header)
        {
            if (header.CurrentTurn == _warmedTurn || SearchBudgetMs <= 0 || !PlaySearchSupported || !SearchHost.Available)
                return;
            _warmedTurn = header.CurrentTurn;
            try
            {
                var ids = SearchCardIds(bot);
                if (header.CurrentPlayer == 1)
                {
                    Mcts.WarmUpInBackground(ids, DefaultSearchThreads);
                    return;
                }
                long ms = Mcts.WarmUp(ids, DefaultSearchThreads);
                _turnStartWarm = (header.CurrentTurn, ms);
                // (warm-up time is not logged)
            }
            catch
            {
                // Warming is only an optimisation.
            }
        }

        /// <summary>The cards our searches can meet: our deck list, and the cards of the lists they're likely on.</summary>
        private HashSet<int> SearchCardIds(DuelBotWrapper bot)
        {
            _ownDeckList ??= string.IsNullOrEmpty(bot.DeckHash) ? null : DeckCode.Decode(bot.DeckName ?? "own", bot.DeckHash, SearchHost.Cards, SearchHost.Scripts);
            var ids = new HashSet<int>();
            if (_ownDeckList != null)
                ids.UnionWith(_ownDeckList.Main.Concat(_ownDeckList.Extra));
            lock (OpponentDeck)
                ids.UnionWith(OpponentDeck.LikelyCards());
            return ids;
        }

        /// <summary> The turn-start step: the warm-up at the turn's first prompt, then the rest of this time as
        /// extra thinking for our first decision of the turn, which usually sets the turn's plan.
        /// </summary>
        public int TurnStartMs { get; set; } = DefaultTurnStartMs;

        private int _turnStartTurn = -1;

        /// <summary>Extra budget (ms) for this search: the turn-start step's remainder on our first search of the turn, else 0.</summary>
        private int TurnStartStep(DuelBotWrapper bot)
        {
            int turn = _currentHeader.CurrentTurn;
            if (TurnStartMs <= 0 || _turnStartTurn == turn)
                return 0;
            _turnStartTurn = turn;
            long warmMs = _turnStartWarm.Turn == turn ? _turnStartWarm.Ms : 0;
            int extra = (int)Math.Max(0, TurnStartMs - warmMs);
            bot.LogNote($"search: first decision of the turn, thinking {WithinThinkLimit(SearchBudgetMs + extra) / 1000.0:0.#} s");
            return extra;
        }

        /// <summary>A brain playing our side of the search's imagined lines: it skips real-duel bookkeeping (deck read, summon tracking, matchups, warm-ups).</summary>
        public bool IsSearchTwin { get; private set; }

        /// <summary>
        /// A fresh brain of the same deck for playing our side of the search's lines (one per search thread): built like
        /// DeckCatalog builds it, with its own search off (no search inside the search) and the same rule probabilities and list.
        /// </summary>
        internal DeckBotBrain CreateSearchTwin()
        {
            var twin = (DeckBotBrain)Activator.CreateInstance(GetType(),
                new DefaultCardEvaluator(), new DefaultBoardEvaluator(DefaultActionWeights.GetBoardWeight), null)!;
            twin.SearchBudgetMs = 0;
            twin.IsSearchTwin = true;
            twin.TurnStartMs = 0;
            twin.Variant = Variant;
            if (_deckReadForTwins is { } read)
                twin.OpponentDeck.CopyReadFrom(read); // it knows what we know of their deck (it used to know nothing)
            twin.OpponentDeck.Frozen = true; // a search copy observes nothing: its deck read's chances can be cached
            // The brain's own rule values (base and per state); the rest the twin reads from the tuning file as the brain does.
            twin.Rules.CopyFrom(Rules);
            return twin;
        }

        /// <summary>Whether our side of the search's lines is played by our own brain (else the quick policy). From DUELBOT_SEARCH_BRAIN (default on).</summary>
        public static bool PlaySearchWithBrain { get; set; } = Environment.GetEnvironmentVariable("DUELBOT_SEARCH_BRAIN") != "0";

        /// <summary>
        /// Whether the brain's choice, made by these rules, is a deck engine play the MCTS must not replace. Default: none.
        /// </summary>
        protected virtual bool SearchMustKeep(IReadOnlyList<string> decisionRules) => false;

        /// <summary>Whether the MCTS may pick this action with this card at the decision (a deck rules some out entirely). Default: yes.</summary>
        protected virtual bool SearchMayChoose(DynamicCard card, MainAction action) => PlanMayChoose(card.ID, action);

        /// <summary> Moves no line may contain, anywhere in the tree. For very specific cases only.
        /// </summary>
        protected internal virtual bool PlanMayChoose(int code, MainAction action) =>
            action is not (MainAction.SetMonster or MainAction.SetSpell) || !CardRuleRegistry.NeverSets(code);

        /// <summary>A line step going against this rule's suggestion (PlanSuggestions): the rule's own BreakCost, in our strategic
        /// state, when its FireChance has it fire; else 0. Each suggestion is its own rule with its own number (user, 2026-12-01: "I
        /// don't want them to share numbers").</summary>
        protected double SuggestionCost(string rule) => Rules.Probability(rule, StrategicState) >= 0.5 ? HoldCost(rule) : 0;

        /// <summary> The deck's strong suggestions: the cost when our step at this index of an MCTS line goes against one, given
        /// the keys on offer there and their field (each suggestion a rule: SuggestionCost(rule)). The line's score pays it, so
        /// such a line must be that much better. The brain's own holds (Hold / HoldAttack: sets before battle,
        /// spends it wouldn't justify, pointless summons...) are charged separately, at every decision of a line;
        /// this is for suggestions about picks and combinations that no single hold expresses.
        /// </summary>
        internal virtual double PlanSuggestions(IReadOnlyList<PlanStep> steps, int index, IReadOnlyList<string> offered, DuelSim.Engine.SideSummary theirs) =>
            GrepherSpecialSummonPlanCost(steps, index);

        /// <summary>RULE deck.grepher-special-summon-bad-trade: Dark Grepher's Special Summon from the hand (discarding a Level 5+
        /// DARK) is a bad trade: a line only plays it when it's clearly better (user, 2026-12-01: "it's such a bad effect, the bot
        /// should hardly ever be using it").</summary>
        private double GrepherSpecialSummonPlanCost(IReadOnlyList<PlanStep> steps, int index) =>
            index >= 0 && index < steps.Count && steps[index].Key is var key &&
            key.StartsWith($"{(int)MainAction.SpSummon}:", StringComparison.Ordinal) && key.Contains("@hand", StringComparison.Ordinal) &&
            SearchActions.KeyCardId(key) == CardId.DarkGrepher ? SuggestionCost(DeckRules.GrepherSpecialSummonBadTrade) : 0;

        /// <summary>The card id in a search key ("{action}:{id}@..." or "card:{id}@..."), official id, or 0.</summary>
        protected static int KeyCardId(string key) => SearchActions.KeyCardId(key);

        private IdleCmdData WithoutRuledOut(IdleCmdData data)
        {
            DynamicCard[] Keep(DynamicCard[]? cards, MainAction action) =>
                (cards ?? Array.Empty<DynamicCard>()).Where(card => SearchMayChoose(card, action)).ToArray();
            var kept = data;
            kept.SummonableCards = Keep(data.SummonableCards, MainAction.Summon);
            kept.SpecialSummonableCards = Keep(data.SpecialSummonableCards, MainAction.SpSummon);
            kept.MonsterSetableCards = Keep(data.MonsterSetableCards, MainAction.SetMonster);
            kept.SpellSetableCards = Keep(data.SpellSetableCards, MainAction.SetSpell);
            kept.ActivableCards = Keep(data.ActivableCards, MainAction.Activate);
            return kept;
        }

        private bool SearchWanted(DuelBotWrapper bot)
        {
            if (SearchBudgetMs <= 0 || !PlaySearchSupported)
                return false;
            if (SearchHost.Available)
                return true;
            if (!_searchProblemLogged)
            {
                _searchProblemLogged = true;
                bot.LogNote($"search off: {SearchHost.Problem}");
            }
            return false;
        }

        /// <summary>
        /// The move the search plays: the best score among the legal moves with at least MinPlayLines
        /// lines behind them (no bias to the brain's move: it needs its lines like any other).
        /// </summary>
        /// <summary> Whether a move has the lines behind it to count: the line count (MinPlayLines), or a score
        /// settled under SettledError after the ScreenLines fair look. One rule for stopping, for the move played
        /// and for replacing the brain's.
        /// </summary>
        private bool HasItsLines(RootStat s) => (s.Visits >= MinPlayLines || s.Visits >= ScreenLines && s.StdErr <= SettledError && ScoreBacked(s)) &&
            s.ScenarioLines >= ScenarioMinLines; // every scenario of their set cards (BuildSetScenarios) played enough

        /// <summary>
        /// Whether every line that reached the root left this move out by a rule (a search rule or the brain twin's block), never because
        /// the line's game didn't offer it (a replay mismatch stays missing). No record (picks, other prompts): not filtered.
        /// </summary>
        private static bool RuleFiltered(SearchOutcome outcome, string key) =>
            outcome.RootArrivals > 0 && outcome.RootMissing != null && outcome.RootMissing.TryGetValue(key, out var why) &&
            why.Engine == 0 && why.Brain + why.Rule >= outcome.RootArrivals;

        /// <summary> Whether a move's score is backed by its lines: within 2 standard errors of its lines average.
        /// The error bar is the average's, so it only settles a score that is the average; a score read through a
        /// few of its follow-ups, far above the average, isn't settled by it.
        /// </summary>
        private static bool ScoreBacked(RootStat s) => double.IsNaN(s.Average) || s.Mean - s.Average <= 2 * s.StdErr;

        /// <summary>The real pick options with a card no line of a replaying search found selectable at its root (MctsNode.Offered). None
        /// when the root isn't a card pick (nothing recorded).</summary>
        private static IReadOnlyList<string> NeverOffered(MctsNode root, IEnumerable<string> options)
        {
            lock (root.Lock)
                return root.Offered is not { } offered ? Array.Empty<string>()
                    : options.Where(k => SearchActions.PickCardKeys(new[] { k }).Any(c => !offered.Contains(c))).ToList();
        }

        /// <summary> A pick whose real options weren't all searched (SearchOutcome.NeverOffered): the scores of the
        /// others may miss a better one. Logged loudly and flagged for review. True when something went unsearched.
        /// </summary>
        private bool PickNotFullySearched(DuelBotWrapper bot, SearchOutcome outcome, IReadOnlyList<SearchActions.Pick> picks, string fallback)
        {
            if (outcome.NeverOffered.Count == 0)
                return false;
            string names = string.Join(", ", outcome.NeverOffered.Select(k => picks.FirstOrDefault(p => p.Key == k)?.Label ?? k));
            FlagReplayIssue(bot, $"search: !!! UNSEARCHED OPTION(S) at a pick: {names} never came up in the replayed lines " +
                                 $"(searched: {string.Join(", ", outcome.Root.Select(s => $"{s.Label} n={s.Visits}"))}); {fallback}");
            return true;
        }

        /// <summary>Fewest lines behind a move before its score can make it the move played (so a lucky few lines can't). Tune from logs.</summary>
        public int MinPlayLines { get; set; } = DefaultMinPlayLines; // was 20

        /// <summary>The starting line requirement: 200, or DUELBOT_MIN_PLAY_LINES. It tapers with time
        /// (ThinkUntilSureAsync).</summary>
        [Tunable("Lines the best move needs at the start of a decision (both moves of a replacement need them); tapers to TaperFloorLines with time.", Section = "Search")]
        public static int DefaultMinPlayLines { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("DUELBOT_MIN_PLAY_LINES"), out int minLines) && minLines > 0 ? minLines : 200;

        /// <summary>The search, then more of it while it's unsure (see Unsure).</summary>
        private async Task<SearchOutcome?> SearchUntilSureAsync(DuelBotWrapper bot, BotState rootState, string brainKey, IReadOnlyList<string> offered,
            IReadOnlySet<string> legal, bool summonUsed, bool battleDone, bool inBattle, CancellationToken ct, string? firstDefensiveSet = null)
        {
            return await ThinkUntilSureAsync(bot, async budget =>
            {
                _extraBudgetMs = budget;
                try { return await SearchAsync(bot, rootState, brainKey, offered, summonUsed, battleDone, inBattle, ct); }
                finally { _extraBudgetMs = null; }
            }, brainKey, legal, rootState, firstDefensiveSet);
        }

        // The decision being searched (its key, turn, tree and node): its extra runs continue it.
        private (string Key, int Turn, MctsTree Tree, MctsNode Start)? _thisDecision;

        // The plan check read the kept lines and the decision searches on: its first extra run clears them first (SearchAsync).
        private bool _clearPending;
        // This run cleared the kept lines: its line count isn't comparable with the run before (ThinkUntilSureAsync's no-progress check).
        private bool _clearedThisRun;

        // Set while an extra run fills the lines of the two moves being compared (see ThinkUntilSureAsync).
        private (List<string> Keys, int Lines)? _focusRoot;

        // The setup of the decision being searched (its board view, evaluator and root holds), reused by its extra runs.
        private (int Turn, BotState RootState, SearchView View, BoardEvaluator Evaluator,
            Dictionary<string, (double Cost, string Rule)> RootHolds, TurnReplay? AtDecision, bool ProbePending)? _prepared;

        /// <summary>The budget of each extra run while the search thinks longer (ms). The taper itself counts elapsed time, not runs.</summary>
        [Tunable("The budget of each extra run while the search thinks longer (ms). The taper itself counts elapsed time, not runs.", Section = "Search")]
        public static readonly Tuned<int> ExtraRunMs = new(2000);

        // Set while the search thinks longer: the budget of that extra run (instead of the per-decision budget).
        private int? _extraBudgetMs;

        /// <summary>Lines the best move needs at the start of a decision (DUELBOT_MIN_PLAY_LINES
        /// overrides).</summary>
        public static int StartLines => DefaultMinPlayLines;
        /// <summary>From this point on the line requirement tapers, and "significantly ahead" is no longer required.</summary>
        [Tunable("From this point on the line requirement tapers, and \"significantly ahead\" is no longer required.", Section = "Search")]
        public static readonly Tuned<int> TaperAfterMs = new(6000);
        /// <summary>The requirement drops by TaperLines every TaperStepMs.</summary>
        [Tunable("The requirement drops by TaperLines every TaperStepMs (user, 2026-11-15: \"after 6s drop it by 10 every half a second\").", Section = "Search")]
        public static readonly Tuned<int> TaperStepMs = new(500), TaperLines = new(10);
        /// <summary>The progress note's interval while a decision takes longer than that (S9: "log every 5s").</summary>
        [Tunable("The progress note's interval while a decision takes longer than that (S9: \"log every 5s\").", Section = "Search")]
        public static readonly Tuned<int> ProgressNoteMs = new(5000);

        /// <summary>Lines the best move needs after thinking this long: StartLines, then down by TaperLines every TaperStepMs after TaperAfterMs.</summary>
        private static int RequiredLines(long elapsedMs) =>
            elapsedMs <= TaperAfterMs ? StartLines : Math.Max(Math.Min(TaperFloorLines, StartLines), StartLines - TaperLines * (int)((elapsedMs - TaperAfterMs) / TaperStepMs));

        /// <summary>The taper never goes below this.</summary>
        [Tunable("The taper never goes below this (user, 2026-11-16: \"lets even keep it up at 100 lines\"; a slow good bot over a fast bad one).", Section = "Search")]
        public static readonly Tuned<int> TaperFloorLines = new(100);

        /// <summary> The lines' stale-board checks that failed since the last report (DuelHost.CheckBoardVersion:
        /// the engine changed the board without a message the host counts, so the brain twin and the search read an
        /// old board): logged red and flagged in stale-boards.jsonl, to be raised at the next comments review.
        /// </summary>
        private void ReportStaleBoards(DuelBotWrapper bot)
        {
            if (IsSearchTwin)
                return;
            long stale = Interlocked.Exchange(ref DuelSim.Engine.SearchTimings.StaleBoards, 0);
            string? first = Interlocked.Exchange(ref DuelSim.Engine.SearchTimings.FirstStaleBoard, null);
            if (stale > 0)
                FlagForReview(bot, "stale-boards.jsonl", $"search: STALE BOARD in {stale} sampled check(s) of the lines (first: {first})");
        }

        // The cards the prompt now up offers that a link on the open chain already targets (SearchActions.CardKey).
        private HashSet<string>? _chainTargetedPicks;

        private static HashSet<string>? ChainTargetedPicks(object? data)
        {
            var offered = data switch
            {
                SelectCardData pick => pick.SelectableCards,
                SelectUnselectCardData pick => pick.SelectableCards,
                _ => null
            };
            return offered?.Where(card => card.ChainOnlyOwnTargets is { Length: > 0 }).Select(card => Search.SearchActions.CardKey(card)).ToHashSet();
        }

        private static readonly System.Text.RegularExpressions.Regex PileCopy = new(@"(\d+)@([01])\.(16|32)\.\d+",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// Two answers that differ only in which copy of a card in a graveyard or banished pile they take. Copies of an Extra Deck,
        /// Ritual or Special-Summon-only monster don't count: one may have been properly summoned and the other not. Nor does a copy
        /// a link on the open chain already targets (<paramref name="targeted"/>): a second Jinzo - Returner takes the other Jinzo.
        /// </summary>
        internal static bool SameButTheCopy(string a, string b, IReadOnlySet<string>? targeted = null)
        {
            const int Restricted = (int)(CardType.Fusion | CardType.Synchro | CardType.Ritual | CardType.SpSummon);
            string Bare(string key) => PileCopy.Replace(key, m =>
                (Search.SearchHost.Type(int.Parse(m.Groups[1].Value)) & Restricted) != 0 || targeted?.Contains(m.Value) == true ? m.Value : $"{m.Groups[1].Value}@{m.Groups[2].Value}.{m.Groups[3].Value}");
            return a != b && a.Contains('@') && Bare(a) == Bare(b);
        }

        /// <summary> The search, then more of it until its best-scoring move has enough lines behind it. Before
        /// TaperAfterMs the best move also has to be significantly ahead (not Unsure); after it, the tapering line
        /// count alone decides, so even a true tie ends (by about TaperAfterMs + 10 s at 200 lines). Each extra run
        /// continues the same tree. <paramref name="run"/> runs one search with the given budget (null: the
        /// decision's own budget). While it takes longer than ProgressNoteMs, a small progress note every
        /// ProgressNoteMs.
        /// </summary>
        private async Task<SearchOutcome?> ThinkUntilSureAsync(DuelBotWrapper bot, Func<int?, Task<SearchOutcome?>> run, string brainKey,
            IReadOnlySet<string> legal, BotState rootState, string? firstDefensiveSet = null)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // The time limit: the table's, or the AI Room's when lower. The least thinking time never exceeds it.
            int maxMs = MaxThinkMs;
            bool lowered = ThinkLimitOverrideMs is int roomMs && roomMs < maxMs;
            if (lowered)
                maxMs = ThinkLimitOverrideMs ?? maxMs;
            int floorMs = Math.Min(MinThinkMs, maxMs);
            MinPlayLines = StartLines;
            _noProgressRuns = 0;
            _clearedThisRun = false;
            string decidedBy = "first run";
            (long Ms, string Move, int TreeVisits, bool ClearlyAhead, int MissingMoves, int FilteredMoves)? early = null;
            int runs = 0;
            TimeSpan runElapsed = TimeSpan.Zero, workerElapsed = TimeSpan.Zero, reportElapsed = TimeSpan.Zero;
            var outcome = await TimedRunAsync(null);
            long nextNote = ProgressNoteMs;
            while (outcome != null && !IsSearchTwin && outcome.Root.Count > 0)
            {
                long elapsed = clock.ElapsedMilliseconds;
                int need = RequiredLines(elapsed);
                MinPlayLines = need;
                var top = outcome.Root.Where(s => legal.Contains(s.Key)).OrderByDescending(s => s.Mean).FirstOrDefault();
                if (top == null)
                {
                    FlagReplayIssue(bot, $"search: no root move is a legal answer (root: {string.Join(", ", outcome.Root.Take(6).Select(s => s.Key))}; legal: {string.Join(", ", legal.Take(6))})");
                    break;
                }
                // A chain window where the rules (DoNotActivate and the like) leave only "pass" of the game's
                // options: nothing to choose, so no floor and no line requirement. The root only grows children for
                // allowed moves, so once a few lines are in, a lone "pass" child means every activation was
                // filtered out.
                if (rootState == BotState.SelectChain && legal.Count > 1 && outcome.TreeVisits >= ScreenLines &&
                    outcome.Root.All(s => s.Key == "pass"))
                {
                    decidedBy = "only pass allowed by the rules";
                    break;
                }
                // The same for a yes/no a rule answers (Mcts.YesNoLegalKeys: EffectAnswer's forced answer): one answer in the lines.
                if (rootState is BotState.SelectEffectYn or BotState.SelectYesNo && legal.Count > 1 && outcome.TreeVisits >= ScreenLines &&
                    outcome.Root.Select(s => s.Key).Distinct().Count() == 1)
                {
                    decidedBy = $"only {outcome.Root[0].Key} allowed by the rules";
                    break;
                }
                // Every move gets a fair look first: no decision until each legal move has ScreenLines lines.
                var unscreened = outcome.Root.Where(s => legal.Contains(s.Key) && s.Visits < ScreenLines).Select(s => s.Key).ToList();
                // A move has its lines when it has the count, or when its score has settled (its margin of error is
                // under SettledError): more lines wouldn't move it, so they're better spent elsewhere.
                bool Met(RootStat s) => HasItsLines(s);
                // Moves within error of the best (the close-call margin: 2 x sqrt(se1^2 + se2^2)) need their lines
                // too, and get a share of the focus until they have them. Two orders of the same play aren't a
                // doubt.
                // Nor are two copies of one card in a graveyard or banished pile (2026-12-10: 10 s choosing between two Jinzos).
                var transposed = (outcome.Transposed ?? Array.Empty<(string A, string B)>())
                    .Concat(outcome.Root.Where(s => s.Key != top.Key && SameButTheCopy(s.Key, top.Key, _chainTargetedPicks)).Select(s => (A: top.Key, B: s.Key)))
                    .ToList();
                var challengers = outcome.Root.Where(s => legal.Contains(s.Key) && s.Key != top.Key &&
                        (top.Mean - s.Mean <= 2 * Math.Sqrt(top.StdErr * top.StdErr + s.StdErr * s.StdErr) ||
                         // Still scored on the average of all its follow-ups, while one of them already looks as
                         // good as the best: it needs its lines too.
                         !double.IsNaN(s.Unexplored) && s.Unexplored >= top.Mean - 2 * Math.Sqrt(top.StdErr * top.StdErr + s.StdErr * s.StdErr)) &&
                        !transposed.Any(p => p.A == top.Key && p.B == s.Key || p.A == s.Key && p.B == top.Key))
                    .ToList();
                // The brain's move is a move like any other (user, 2026-12-04): it needs its lines only as a challenger.
                bool hasEvidence = Met(top) && unscreened.Count == 0 && challengers.All(Met);
                bool enough = elapsed >= floorMs && hasEvidence;
                // The time limit.
                if (!enough && elapsed >= maxMs)
                {
                    bot.LogNote($"search: !!! TIME LIMIT ({maxMs / 1000} s) - deciding on what it has, NOT sure !!! {outcome.TreeVisits} lines in the tree; " +
                                $"needed {need} lines on the best move and on the brain's, and {ScreenLines} on every move");
                    foreach (var s in outcome.Root.Where(s => legal.Contains(s.Key)).OrderByDescending(s => s.Mean))
                        bot.LogNote($"search: !!! {s.Label}: score {BoardEvaluator.RawScoreWithError(s.Mean, s.StdErr)} over {s.Visits} lines" +
                                    (double.IsNaN(s.Average) ? "" : $" (lines average {BoardEvaluator.RawScoreWithError(s.Average, s.StdErr)})") +
                                    (s.Key == brainKey ? " [the brain's move]" : "") + (s.Visits < ScreenLines ? " [never got a fair look]" : "") +
                                    outcome.OfferNote(s.Key));
                    decidedBy = "time limit";
                    break;
                }
                // After TaperAfterMs: no stopping inside the uncertainty. The best move must be clearly ahead of
                // the runner-up (more than 2 standard errors of the difference), or the uncertainty itself be down
                // to the tie bar (TieBar: TieCardUnits, rising to TieCardUnitsAtLimit by MaxThinkMs; a real tie: the best score is played, no bias), or MaxThinkMs be reached.
                var runnerUp = outcome.Root.Where(s => legal.Contains(s.Key) && s.Key != top.Key &&
                        !transposed.Any(p => p.A == top.Key && p.B == s.Key || p.A == s.Key && p.B == top.Key))
                    .OrderByDescending(s => s.Mean).FirstOrDefault();
                double tieMargin = runnerUp == null ? 0 : 2 * Math.Sqrt(top.StdErr * top.StdErr + runnerUp.StdErr * runnerUp.StdErr);
                bool clearlyAhead = runnerUp == null || top.Mean - runnerUp.Mean > tieMargin;
                bool tieSettled = runnerUp != null && tieMargin <= TieBar(elapsed, maxMs);
                bool resolved = clearlyAhead || tieSettled;
                bool canStop = hasEvidence &&
                    // Before TaperAfterMs: the best clearly ahead of the runner-up; after it, a settled tie also ends it.
                    (elapsed >= maxMs || (elapsed < TaperAfterMs ? clearlyAhead : resolved));
                // Legal moves with no lines, less those every line's rules left out (a search rule or the brain
                // twin, in each line that reached the root): they never get lines, so waiting on them can't change
                // the decision.
                var unsearched = legal.Where(k => !outcome.Root.Any(s => s.Key == k)).ToList();
                int filteredMoves = unsearched.Count(k => RuleFiltered(outcome, k));
                int missingMoves = unsearched.Count - filteredMoves;
                if (canStop && elapsed < floorMs)
                    early ??= (elapsed, VerdictKey(outcome), outcome.TreeVisits, clearlyAhead, missingMoves, filteredMoves);
                // The early exit needs actual samples for every legal move the rules allow, a clear winner, and no
                // promising follow-up that could reverse the ranking. Battle prompts too.
                bool stopEarly = elapsed < floorMs && canStop && missingMoves == 0 && runnerUp != null &&
                    clearlyAhead &&
                    double.IsNaN(top.Unexplored) &&
                    !outcome.Root.Any(s => legal.Contains(s.Key) && s.Key != top.Key &&
                        s.Unexplored >= top.Mean - 2 * Math.Sqrt(top.StdErr * top.StdErr + s.StdErr * s.StdErr));
                if (stopEarly || (enough && canStop))
                {
                    decidedBy = stopEarly ? "clear winner before the floor"
                        : elapsed >= Math.Min(TaperAfterMs, maxMs) && !resolved ? "time limit (still a close call)"
                        : elapsed >= TaperAfterMs && !clearlyAhead ? "a settled tie"
                        : top.Visits >= need ? "line count" : "settled score";
                    if (!resolved && runnerUp != null)
                        bot.LogNote($"search: time limit ({maxMs / 1000} s) on a close call: {top.Label} {BoardEvaluator.RawScoreWithError(top.Mean, top.StdErr)} " +
                                    $"over {top.Visits} lines vs {runnerUp.Label} {BoardEvaluator.RawScoreWithError(runnerUp.Mean, runnerUp.StdErr)} over {runnerUp.Visits}");
                    break;
                }
                if (elapsed >= nextNote)
                {
                    nextNote += ProgressNoteMs;
                    string progress = $"search: still thinking ({elapsed / 1000.0:0} s): {outcome.TreeVisits} lines; best so far {top.Label} " +
                                      $"(score {BoardEvaluator.RawScoreWithError(top.Mean, top.StdErr)} over {top.Visits} lines)" +
                                      $"; each needs {need} lines" + (unscreened.Count > 0 ? $", {unscreened.Count} move(s) still under {ScreenLines}" : "") +
                                      (challengers.Count(s => !Met(s)) is > 0 and var close ? $", {close} move(s) within error of the best still short" : "");
                    bot.LogNote(progress);
                    // Live too: notes reach the log only when the decision is made.
                    Console.WriteLine($"[thinking] {progress}");
                }
                // The two moves being compared are short of lines: the next run sends its lines to them (the fewer
                // first) until each has them, instead of spreading them over every root move.
                var short_ = new List<string>();
                if (!Met(top)) short_.Add(top.Key);
                short_.AddRange(challengers.Where(s => !Met(s)).Select(s => s.Key));
                // The unscreened moves first, up to ScreenLines each; then the two being compared, up to the requirement.
                _focusRoot = unscreened.Count > 0 ? (unscreened, ScreenLines) : short_.Count > 0 ? (short_, need)
                    // All have their lines but the best isn't clearly ahead (past TaperAfterMs): the two being compared get the next run's lines.
                    : elapsed >= TaperAfterMs && !resolved && runnerUp != null ? (new List<string> { top.Key, runnerUp.Key }, Math.Max(top.Visits, runnerUp.Visits) + need)
                    : null;
                SearchOutcome? more;
                // When the floor alone holds up a decision, check again at the floor instead of running a full extra batch.
                int budget = canStop && elapsed < floorMs
                    ? (int)Math.Min(ExtraRunMs, Math.Max(1, floorMs - clock.ElapsedMilliseconds))
                    : ExtraRunMs;
                // The last run ends at the lowered limit, not past it.
                if (lowered)
                    budget = (int)Math.Min(budget, Math.Max(1, maxMs - clock.ElapsedMilliseconds));
                try { more = await TimedRunAsync(budget); }
                finally { _focusRoot = null; }
                if (more == null)
                    break;
                // No new lines reach this decision (a chain window the replayed lines miss): thinking longer can't
                // help, so it decides on what it has.
                int linesBefore = outcome.Root.Where(s => legal.Contains(s.Key)).Sum(s => s.Visits);
                int linesAfter = more.Root.Where(s => legal.Contains(s.Key)).Sum(s => s.Visits);
                bool cleared = _clearedThisRun;
                _clearedThisRun = false;
                if (cleared)
                    _noProgressRuns = 0; // the kept lines were cleared: fewer lines than before is not a stall
                else if (linesAfter <= linesBefore)
                {
                    if (budget == ExtraRunMs && ++_noProgressRuns >= NoProgressRunsToStop)
                    {
                        bot.LogNote($"search: no new lines reach this decision ({more.Iterations} played, {more.Failures} failed); deciding on the " +
                                    $"{linesAfter} it has");
                        outcome = more;
                        break;
                    }
                }
                else
                    _noProgressRuns = 0;
                outcome = more with
                {
                    // The decision's totals, not the last extra run's.
                    Iterations = outcome.Iterations + more.Iterations,
                    Failures = outcome.Failures + more.Failures,
                    Elapsed = outcome.Elapsed + more.Elapsed,
                    Details = MergeDetails(outcome.Details, more.Details),
                };
            }
            // A lowered limit ran out before the usual line counts: the best score still decides, among the moves that
            // had their fair look (ScreenLines), or the most-searched move's count when none had.
            if (lowered && outcome != null && clock.ElapsedMilliseconds >= maxMs)
                MinPlayLines = Math.Min(MinPlayLines, Math.Max(1, Math.Min(ScreenLines,
                    outcome.Root.Where(s => legal.Contains(s.Key)).Select(s => s.Visits).DefaultIfEmpty(0).Max())));
            _prepared = null; // the next decision reads its own board
            ReportStaleBoards(bot);
            if (outcome != null && !IsSearchTwin)
            {
                string finalMove = VerdictKey(outcome);
                string earlyStats = early is { } candidate
                    ? $"early_ms={candidate.Ms}|early_move={candidate.Move}|early_tree_visits={candidate.TreeVisits}|" +
                      $"clearly_ahead={candidate.ClearlyAhead}|missing_moves={candidate.MissingMoves}|filtered_moves={candidate.FilteredMoves}|" +
                      $"same_move={candidate.Move == finalMove}"
                    : "early_ms=none";
                // The pipe prefix keeps this note out of the duel narration.
                bot.LogNote($"search-floor|prompt={rootState}|legal_moves={legal.Count}|floor_ms={floorMs}|" +
                            $"final_ms={clock.ElapsedMilliseconds}|final_move={finalMove}|final_tree_visits={outcome.TreeVisits}|" +
                            $"stop={decidedBy}|{earlyStats}");
                bot.LogNote(FormattableString.Invariant(
                    $"search-timing|prompt={rootState}|runs={runs}|workers_ms={workerElapsed.TotalMilliseconds:0.0}|report_ms={reportElapsed.TotalMilliseconds:0.0}|run_overhead_ms={(runElapsed - workerElapsed - reportElapsed).TotalMilliseconds:0.0}|between_runs_ms={(clock.Elapsed - runElapsed).TotalMilliseconds:0.0}"));
            }
            // How settled each move's score was: one line per decision.
            if (outcome != null && !IsSearchTwin)
                bot.LogNote($"search: settle stats: decided by {decidedBy} after {clock.ElapsedMilliseconds / 1000.0:0.0} s; " +
                            string.Join("; ", outcome.Root.Where(s => legal.Contains(s.Key)).OrderByDescending(s => s.Mean)
                                .Select(s => $"{s.Label}{(s.Key == brainKey ? " [brain]" : "")} {BoardEvaluator.RawScoreWithError(s.Mean, s.StdErr)} n={s.Visits}")));
            // The search's engine and the real game must label every move alike: a root move the lines filed under
            // a key the real decision doesn't offer, while the same action on the same card is offered under
            // another, is a mismatch (an id variant, an effect description, a zone): its lines count for nothing
            // and the real move can't be chosen.
            if (outcome != null && !IsSearchTwin)
            {
                static string Action(string k) => k.IndexOf(':') is int c and > 0 ? k[..c] : k;
                // Not a card the real decision offers more than once (three Jinzo in the GY): its copies can't be
                // told apart, and the lines' slot for one copy is only another copy.
                foreach (var stray in outcome.Root.Where(s => s.Visits > 0 && !legal.Contains(s.Key) && SearchActions.KeyCardId(s.Key) > 0))
                    if (legal.Where(k => Action(k) == Action(stray.Key) && SearchActions.KeyCardId(k) == SearchActions.KeyCardId(stray.Key)).Take(2).ToList()
                        is [string real])
                        bot.LogNote($"search: KEY MISMATCH: the lines filed {stray.Label} as {stray.Key} ({stray.Visits} lines), the real decision offers it as {real}");
            }
            if (clock.ElapsedMilliseconds > SearchBudgetMs + 1000)
                bot.LogNote($"search: thought {clock.ElapsedMilliseconds / 1000.0:0.#} s in all (best move needed {MinPlayLines} lines)");
            return outcome;

            async Task<SearchOutcome?> TimedRunAsync(int? budget)
            {
                var start = clock.Elapsed;
                var result = await run(budget);
                runElapsed += clock.Elapsed - start;
                runs++;
                if (result != null)
                {
                    workerElapsed += result.Elapsed;
                    reportElapsed += result.ReportElapsed;
                }
                return result;
            }

            string VerdictKey(SearchOutcome snapshot)
            {
                var best = SearchVerdictCandidate(snapshot, brainKey, legal);
                var mine = snapshot.Stat(brainKey);
                return best != null && mine != null && SearchOverrides(best, mine, brainKey,
                    SearchMustKeep(_decisionRules) || KeepFirstDefensiveSetInTie(snapshot, best, mine, firstDefensiveSet))
                    ? best.Key : brainKey;
            }
        }

        /// <summary>Lines a run plays before it may end early because the rules left the root one answer (Mcts.RootForced): about ten times
        /// ScreenLines, so an answer only some lines allow still shows up.</summary>
        private const int ForcedRootLines = 400;

        /// <summary>Lines before a lone answer (only "pass", one yes/no) ends the run and is sent; the waiting search carries on from it
        /// (user, 2026-12-10: forced passes answered straight away). A second legal answer shows by the second line (163 saved windows,
        /// two seeds, 2026-12-10: never later).</summary>
        private const int ForcedAnswerLines = 64;

        /// <summary>The settings that end a run early once its lines show the stopping loop's verdict is already fixed (a forced answer, or a root no line reaches).</summary>
        private SearchSettings WithForcedStops(SearchSettings settings, BotState rootState, int legalMoves) =>
            IsSearchTwin ? settings : settings with
            {
                ForcedRootLines = ForcedRootLines, StopWhenNoRoot = true, ForcedAnswerLines = ForcedAnswerLines,
                ForcedAnswers = legalMoves > 1 && rootState is BotState.SelectChain or BotState.SelectEffectYn or BotState.SelectYesNo,
            };

        [Tunable("Every legal move needs this many lines before a decision is made (a fair look at each), however far ahead another is.", Section = "Search")]
        public static readonly Tuned<int> ScreenLines = new(40);

        [Tunable("A move counts as settled when its standard error in card units is at most this; it meets the line requirement below the count.", Section = "Search")]
        public static readonly Tuned<double> SettledError = new(0.13333333333333333);

        [Tunable("The most a decision thinks (ms): past it the best move so far is played and the log flags it loudly with every move's lines and scores.", Section = "Search")]
        public static readonly Tuned<int> MaxThinkMs = new(30000);

        /// <summary>The AI Room's max thinking time (ms), when set below MaxThinkMs; null = MaxThinkMs alone. Never set in DuelSim.</summary>
        public static int? ThinkLimitOverrideMs
        {
            get => _thinkLimitOverrideMs is > 0 and var ms ? ms : null;
            set => _thinkLimitOverrideMs = value ?? 0;
        }
        private static volatile int _thinkLimitOverrideMs;

        /// <summary>A search run's budget, held to the AI Room's max thinking time.</summary>
        private static int WithinThinkLimit(int budgetMs) => ThinkLimitOverrideMs is int limit ? Math.Min(budgetMs, limit) : budgetMs;

        [Tunable("The least a decision with a real choice thinks (ms), however settled its scores look: early stops left moves with many follow-ups (the Battle Phase) scored on their average. User, 2026-11-19: \"seems like a lot of these bugs are from early stopping\".", Section = "Search")]
        public static readonly Tuned<int> MinThinkMs = new(0);

        [Tunable("Past TaperAfterMs a decision thinks on until the best move is clearly ahead of the runner-up (2 standard errors of the difference), or that uncertainty is down to this many card units (a real tie), or MaxThinkMs. User, 2026-11-19 (option 2).", Section = "Search")]
        public static readonly Tuned<double> TieCardUnits = new(0.2); // user, 2026-12-04: 0.15 -> 0.2

        [Tunable("The settled-tie bar at the time limit (card units): from TieCardUnits at TaperAfterMs it rises in a straight line to this at MaxThinkMs. User, 2026-12-04 (option 3): the longer two moves stay close, the less picking either can matter (close calls past 6 s that flipped leaders ended at most 0.08 cu apart).", Section = "Search")]
        public static readonly Tuned<double> TieCardUnitsAtLimit = new(0.4);

        /// <summary>The settled-tie bar now (card units): TieCardUnits at TaperAfterMs, rising to TieCardUnitsAtLimit at the time limit.</summary>
        private static double TieBar(long elapsedMs, int maxMs)
        {
            double t = maxMs <= TaperAfterMs ? 1 : Math.Clamp((elapsedMs - (double)TaperAfterMs) / (maxMs - TaperAfterMs), 0, 1);
            return TieCardUnits + t * (TieCardUnitsAtLimit - TieCardUnits);
        }

        // Extra runs in a row that added no lines to this decision's moves.
        private int _noProgressRuns;

        [Tunable("Extra runs in a row that add no lines to a decision before the search stops thinking and decides on what it has.", Section = "Search")]
        public static readonly Tuned<int> NoProgressRunsToStop = new(2);

        /// <summary>Cards that take a monster of theirs until the End Phase: Brain Control, Mind Control, Change of Heart.</summary>
        private static readonly int[] TemporaryControlIds = { BrainControl, MindControl, ChangeOfHeart };

        /// <summary>The breakdown's confidence intervals: this many standard errors either side (95%).</summary>
        private const double BreakdownZ = 1.96;

        /// <summary> The score breakdown of every move on offer, the played one first, then the others by score.
        /// One note per move, which the logger turns into a table (positive parts, negative parts, net) and the
        /// move's best line, each step with a 95% interval, in the.log and the AI Room. Format: "score
        /// breakdown|move|score|lines|loss rate|lethal exposure|name=value;...|role|score interval|step^step...", a
        /// step "label~us/them~now/next~score~interval~lines~tree/rollout" (a rollout step's numbers empty); a part
        /// named "part:: category" is a sub-row splitting that part (BoardEvaluator.SubPart); invariant numbers,
        /// card units.
        /// </summary>
        private static void LogBreakdowns(DuelBotWrapper bot, SearchOutcome outcome, string playedKey, IReadOnlySet<string> legal, string? brainKey = null)
        {
            var moves = outcome.Root.Where(s => legal.Contains(s.Key) || s.Key == playedKey)
                .OrderByDescending(s => s.Key == playedKey).ThenByDescending(s => s.Key == brainKey).ThenByDescending(s => s.Mean).ToList();
            foreach (var move in moves)
            {
                if (outcome.Continuations == null || !outcome.Continuations.TryGetValue(move.Key, out var continuations))
                    continue;
                for (int i = 0; i < continuations.Count; i++)
                    LogBreakdown(bot, move.Label, continuations[i], move.Key == playedKey && i == 0);
            }
        }

        private static void LogBreakdown(DuelBotWrapper bot, string move, ScoredContinuation continuation, bool played)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            static string Clean(string s) => s.Replace('|', '/').Replace(';', ',').Replace('=', '-').Replace('~', '-').Replace('^', ' ');
            string Num(double v) => v.ToString("0.###", inv);
            // Card moves (Mcts.RecordMoves) split into the steps shown and later in the lines.
            var parts = new Dictionary<string, double>();
            foreach (var (name, value) in continuation.Parts)
            {
                string key = name;
                if (name.StartsWith(OmegaBotWrapper.Logging.ScoreBreakdown.Moves, StringComparison.Ordinal))
                {
                    var row = name.Substring(OmegaBotWrapper.Logging.ScoreBreakdown.Moves.Length).Split(BoardEvaluator.SubPart, 2);
                    key = OmegaBotWrapper.Logging.ScoreBreakdown.Moves + (int.Parse(row[0]) <= continuation.Steps.Count ? "shown" : "later") +
                          BoardEvaluator.SubPart + row[1];
                }
                parts[key] = parts.GetValueOrDefault(key) + value;
            }
            static bool IsCardChange(string name) => name.Contains(OmegaBotWrapper.Logging.ScoreBreakdown.CardChanges);
            var rows = parts.Where(p => p.Key != BoardEvaluator.LethalPart &&
                (Math.Abs(p.Value) >= 0.005 || IsCardChange(p.Key) || p.Key is BoardEvaluator.OurBoardDelta or BoardEvaluator.TheirBoardDelta
                    or BoardEvaluator.OurAdvantageDelta or BoardEvaluator.TheirAdvantageDelta))
                .Select(p => $"{Clean(p.Key)}={(IsCardChange(p.Key) ? p.Value.ToString("G", inv) : Num(p.Value))}");
            double lethal = parts.TryGetValue(BoardEvaluator.LethalPart, out var l) ? l : 0;
            var steps = continuation.Steps.Select(s => string.Join('~', Clean(s.Label), s.Ours ? "us" : "them",
                s.TheirTurn ? "next" : "now", BoardEvaluator.RawScore(s.Value),
                BoardEvaluator.RawScore(BreakdownZ * s.StdErr), s.Visits.ToString(inv), "tree"));
            bot.LogNote(string.Join('|', "score breakdown", Clean(move),
                BoardEvaluator.RawScore(continuation.Value), continuation.ScoredLines.ToString(inv),
                Num(continuation.LossRate), Num(lethal), string.Join(';', rows),
                played ? "played" : "alternative", BoardEvaluator.RawScore(BreakdownZ * continuation.StdErr),
                string.Join('^', steps), Clean(continuation.Divergence ?? ""),
                continuation.SharedPosition ? "shared" : "branch", "raw", BoardEvaluator.RawScore(-BoardEvaluator.TerminalScore)));
        }

        /// <summary>Two runs' line totals per move, combined (weighted by lines).</summary>
        private static IReadOnlyDictionary<string, RootDetail>? MergeDetails(IReadOnlyDictionary<string, RootDetail>? a, IReadOnlyDictionary<string, RootDetail>? b)
        {
            if (a == null || b == null)
                return a ?? b;
            var merged = new Dictionary<string, RootDetail>(a);
            foreach (var (key, y) in b)
            {
                if (!merged.TryGetValue(key, out var x))
                {
                    merged[key] = y;
                    continue;
                }
                int n = x.Lines + y.Lines;
                double W(double p, double q) => n == 0 ? 0 : (p * x.Lines + q * y.Lines) / n;
                merged[key] = new RootDetail(n, W(x.WinRate, y.WinRate), W(x.LossRate, y.LossRate), W(x.OurLp, y.OurLp), W(x.TheirLp, y.TheirLp),
                    W(x.OurBoard, y.OurBoard), W(x.TheirBoard, y.TheirBoard), W(x.Penalty, y.Penalty));
            }
            return merged;
        }

        /// <summary>A target pick key ("card:&lt;id&gt;@1.4.&lt;zone&gt;") as a card of theirs, or null.</summary>
        private static DynamicCard? TargetFromKey(string? key)
        {
            if (key == null || !key.StartsWith("card:"))
                return null;
            var parts = key.Substring(5).Split('@');
            var zone = parts.Length == 2 ? parts[1].Split('.') : Array.Empty<string>();
            if (zone.Length != 3 || !int.TryParse(parts[0], out int id) || !byte.TryParse(zone[0], out byte controller) ||
                !byte.TryParse(zone[1], out byte location) || !byte.TryParse(zone[2], out byte sequence) || controller == 0)
                return null;
            return new DynamicCard
            {
                ID = id,
                CurrentCoordinates = new CardCoordinate { Controller = controller, Location = location, Sequence = sequence },
            };
        }

        /// <summary>
        /// Points the coming attack-target selection, for the attack move actually played (<paramref name="chosenKey"/>):
        ///  - the search replaced the attacker: its target;
        ///  - the brain's target was committed earlier this turn: it stands;
        ///  - otherwise (a fallback or a rule's deliberate pick) the brain's target is one target among the others:
        ///  the search's replaces it by the same rule as a whole move.
        /// </summary>
        private void AimAttack(DuelBotWrapper bot, SearchOutcome outcome, string chosenKey, bool overriding)
        {
            var picks = outcome.FollowUps?.GetValueOrDefault(chosenKey);
            // Chosen like a whole move (SearchVerdictCandidate): the best score among the targets with their lines, else the top pick.
            var best = picks?.Where(p => TargetFromKey(p.Key) != null && HasItsLines(p)).OrderByDescending(p => p.Mean).FirstOrDefault()
                       ?? picks?.FirstOrDefault(p => TargetFromKey(p.Key) != null);
            string? bestKey = best?.Key ?? (chosenKey == outcome.Root.FirstOrDefault()?.Key ? outcome.FollowUpKey : null);
            if (TargetFromKey(bestKey) is not DynamicCard target)
            {
                if (overriding)
                    ClearAim();
                return;
            }
            byte sequence = target.CurrentCoordinates.Sequence;
            string name = target.ID > 0 ? CardNames.Get(target.ID) : "the face-down monster";
            if (_battle.PlannedDefender is DynamicCard current && current.CurrentCoordinates.Sequence == sequence)
                return;
            if (overriding || _battle.PlannedDefender is not DynamicCard brainTarget)
            {
                AimAt(bot, target, AimKind.Search, $"attack target {name} in zone {sequence + 1}: the search's line");
                return;
            }
            string brainZone = $"zone {brainTarget.CurrentCoordinates.Sequence + 1}";
            // A commitment made earlier this turn is honoured (as a protected engine play is for a whole move).
            if (_aimKind == AimKind.Committed)
            {
                bot.LogNote($"search: it would attack {name} in zone {sequence + 1}; the brain's target in {brainZone} stands (committed)");
                return;
            }
            // The brain's target is a target like any other (user, 2026-12-04), whether a fallback or a rule's deliberate
            // pick: the same rule as a whole move (SearchOverrides): a better score wins, and a target with its lines beats
            // one without them.
            string kind = _aimKind.ToString().ToLowerInvariant();
            var mine = picks?.FirstOrDefault(p => TargetFromKey(p.Key) is DynamicCard t && t.CurrentCoordinates.Sequence == brainTarget.CurrentCoordinates.Sequence);
            if (best == null)
                return;
            if (mine == null ? HasItsLines(best) : best.Mean > mine.Mean || HasItsLines(best) && !HasItsLines(mine))
            {
                string against = mine == null ? "no lines" : $"score {BoardEvaluator.RawScoreWithError(mine.Mean, mine.StdErr)} over {mine.Visits} lines";
                AimAt(bot, target, AimKind.Search, $"attack target {name} in zone {sequence + 1}: the search's lines beat the brain's {kind} target in {brainZone} " +
                                                   $"(score {BoardEvaluator.RawScoreWithError(best.Mean, best.StdErr)} over {best.Visits} lines vs {against})");
                return;
            }
            bot.LogNote($"search: it would attack {name} in zone {sequence + 1} (score {BoardEvaluator.RawScoreWithError(best.Mean, best.StdErr)}, {best.Visits} lines); the brain's {kind} target in {brainZone} " +
                        (mine == null ? "stands (no lines behind either)" :
                            $"(score {BoardEvaluator.RawScoreWithError(mine.Mean, mine.StdErr)}, {mine.Visits} lines) stands: not better"));
        }

        private async Task<SearchOutcome?> SearchAsync(DuelBotWrapper bot, BotState rootState, string brainKey, IReadOnlyList<string> offered,
            bool summonUsed, bool battleDone, bool inBattle, CancellationToken ct)
        {
            // The decision has the cores: the dead-time search waits.
            var session = Session;
            session?.Pause();
            try
            {
                return await SearchCoreAsync(bot, session, rootState, brainKey, offered, summonUsed, battleDone, inBattle, ct);
            }
            finally
            {
                session?.Resume();
            }
        }

        private async Task<SearchOutcome?> SearchCoreAsync(DuelBotWrapper bot, MctsSession? session, BotState rootState, string brainKey,
            IReadOnlyList<string> offered, bool summonUsed, bool battleDone, bool inBattle, CancellationToken ct)
        {
            SearchView view;
            int turn = _currentHeader.CurrentTurn;
            // An extra run of the same decision (ThinkUntilSureAsync) plays the same board: the view, the evaluator
            // and the holds built for its first run are reused; reading the board again from the server cost about
            // a second per run.
            bool reused = _extraBudgetMs != null && _prepared is { } prep && prep.Turn == turn && prep.RootState == rootState;
            if (reused)
                view = _prepared!.Value.View;
            else
            {
                try
                {
                    view = await BuildSearchViewAsync(bot);
                }
                catch (Exception ex)
                {
                    bot.LogNote($"search: couldn't read the board ({ex.Message})");
                    return null;
                }
                view.NormalSummonUsed = summonUsed;
                view.BattlePhaseDone = battleDone;
                view.InBattlePhase = inBattle;
                view.FirstTurnOfDuel = turn == 1;
                view.RealTurn = turn;
                view.OnlyAttackerZone = _siroccoTarget.Turn == turn ? _siroccoTarget.Zone : -1;
                if (_main2Summons.Turn == turn)
                    view.Main2Summoned.AddRange(_main2Summons.Codes);
                view.ActivatedThisTurn.AddRange(_activations.Cards);
                view.LylaEffectUsed = LylaEffectTurn == turn;
                view.Record = await BuildTurnRecordAsync();
                // The board a mid-chain replay rebuilds (DeckBotBrain.MidChain): this decision, and our answers from here on.
                if (IsOwnTurn(_currentHeader))
                    SetMidChainAnchor(turn, view, rootState);
            }

            // This decision's node in the tree grown so far (dead time, earlier decisions this turn), found by board and answers.
            string key = DecisionKey.Of(rootState, view, offered);
            MctsTree tree;
            MctsNode start;
            string origin;
            // A memory wipe (their activation, our draw: DeckBotBrain.TurnRecord) throws the reused trees away: their lines were
            // played on outdated information and counted commitments that no longer hold.
            // Since our last searched decision this turn, did they pick among more than one genuinely different card (Fortress
            // destroying one of our cards, a revive with different targets)? Then what they chose was unknown to the plan: wipe.
            // A pick with a single distinct answer was played out by its lines: the plan continues (the tree reaching this
            // decision through it is the check that it did).
            if (!reused && OpenChoiceSinceLastSearch(bot, key))
                view.Record = await BuildTurnRecordAsync();
            bool wiped = _wipeTrees;
            _wipeTrees = false;
            if (wiped)
            {
                _turnTree = null;
                _deadTree = null;
            }
            // The same decision searching on (the taper's extra runs): the tree and node it started with, whatever
            // the key says.
            if (!wiped && _thisDecision is { } same && same.Key == key && same.Turn == turn)
                (tree, start, origin) = (same.Tree, same.Start, "continuing this decision's own search");
            else if (!wiped && session?.Tree is { } grown && grown.Find(key) is { } found)
                (tree, start, origin) = (grown, found, $"continuing {grown.Label}'s tree");
            else if (_deadTree is { } dead && dead.Turn == turn && dead.Tree.Find(key) is { } deadFound)
                (tree, start, origin) = (dead.Tree, deadFound, $"continuing the dead-time tree ({dead.Tree.Label})");
            else if (_turnTree is { } own && own.Turn == turn && own.Tree.Find(key) is { } ownFound)
                (tree, start, origin) = (own.Tree, ownFound, "continuing this turn's tree");
            else
            {
                tree = new MctsTree { Label = "this turn" };
                start = tree.Root;
                origin = session?.Tree != null ? $"new tree (the dead-time tree, {session.Tree.Label}, never reached this decision)" : "new tree";
                // De-synced: this turn's tree was kept (no memory wipe), yet none of its lines reached this board
                // with these options. Something happened that its lines never played out, so its commitments were
                // built on a game we're not in.
                if (!wiped && _turnTree is { } kept0 && kept0.Turn == turn)
                {
                    var last = _prevPlayed is { } lp && lp.Turn == turn ? lp : ((int, string, int)?)null;
                    string after = last is { } l ? $"{l.Item2} ({l.Item3} lines behind it)" : "a move that wasn't searched";
                    // Their activation would have wiped the memory, so a War Chariot its lines counted on was held back.
                    if (kept0.Tree.ExpectedChariot)
                        bot.LogNote($"search: unexpected reaction: they didn't use War Chariot, which its lines expected (after {after}). Starting a new tree");
                    else if (last is { } explored && explored.Item3 >= MinPlayLines)
                    {
                        bot.LogNote($"search: DESYNC: this turn's tree has no node for this decision (board and options), though no memory " +
                                    $"wipe was called and its lines explored the last move, {after}: something happened that they never played out. Starting a new tree");
                        // What the lines reached instead: the nearest board they filed, and how it differs from the real one.
                        if (kept0.Tree.Closest(key) is { } near)
                            bot.LogNote($"search: DESYNC detail: the nearest board the lines reached differs in {near.Differences}");
                    }
                    else
                        bot.LogNote($"search: new tree: this turn's tree never reached this decision (the last move, {after}, was barely explored); not a desync");
                }
            }
            _turnTree = (turn, tree);
            _thisDecision = (key, turn, tree, start);
            _lastSearchStart = (turn, tree, start);
            if (!IsSearchTwin && IsOwnTurn(_currentHeader))
                SetPlanStart(turn, tree, start);
            int kept;
            lock (start.Lock)
                kept = start.Visits;

            var used = _activations.Cards.ToArray();
            // The plan's own next step, already well explored: read first, not searched again. This first run plays
            // no lines; the think loop stops on it when the kept lines already settle the move (the clear-winner
            // check: every move with its lines, the best clearly ahead), and otherwise searches on from the same
            // tree as before.
            int bestKept = 0;
            lock (start.Lock)
                foreach (var (childKey, child) in start.Children)
                    if (!childKey.StartsWith('@') && child.Visits > bestKept)
                        bestKept = child.Visits;
            // A later decision of our turn reached through the tree kept from an earlier one (not the turn's first: its dead-time lines stay).
            bool continuingPlan = _extraBudgetMs == null && !wiped && !IsSearchTwin && IsOwnTurn(_currentHeader) &&
                                  rootState is BotState.SelectIdleCmd or BotState.SelectBattleCmd &&
                                  origin.StartsWith("continuing", StringComparison.Ordinal) && origin != "continuing this decision's own search" &&
                                  _prevPlayed is { } played && played.Turn == turn;
            bool planCheck = continuingPlan && rootState == BotState.SelectIdleCmd && bestKept >= StartLines;
            if (planCheck)
                bot.LogNote($"search: the plan reached this decision ({origin}; {bestKept} lines behind its best move): reading its lines before searching on");
            // When it does search, its moves are compared on this decision's own lines only (ClearLines): the kept ones were measured from
            // an earlier decision. Right away when the plan check doesn't apply; after it, at the first extra run.
            bool clear = continuingPlan && !planCheck && kept > 0 || _clearPending && reused;
            _clearPending = planCheck;
            _clearedThisRun = clear;
            if (clear)
            {
                start.ClearLines();
                bot.LogNote($"search: searching this decision afresh ({kept} kept line(s) set aside: measured from an earlier decision, they don't compare with its own)");
            }
            int budget = planCheck ? 1 : _extraBudgetMs ?? WithinThinkLimit(SearchBudgetMs + TurnStartStep(bot));
            var settings = new SearchSettings(BudgetMs: budget, Threads: DefaultSearchThreads, Horizon: DefaultSearchHorizon,
                MaxIterations: planCheck ? 0 : int.MaxValue, FocusRoots: _focusRoot?.Keys, FocusLines: _focusRoot?.Lines ?? 0);
            if (!planCheck)
                settings = WithForcedStops(settings, rootState, offered.Count);
            bool deferProbe = planCheck && session == null;
            BoardEvaluator evaluator;
            Dictionary<string, (double Cost, string Rule)> rootHolds;
            if (reused)
            {
                var prepared = _prepared!.Value;
                (evaluator, rootHolds) = (prepared.Evaluator, prepared.RootHolds);
                if (prepared.ProbePending)
                {
                    prepared.AtDecision = await AtMainDecisionAsync(bot, rootState, offered, key, view);
                    prepared.ProbePending = false;
                    _prepared = prepared;
                    // Keep the same seed order when the kept plan needs a fresh search.
                    Interlocked.Increment(ref _searchSeed);
                }
            }
            else
            {
                await RefreshStopOddsAsync();
                _scenarios = BuildSetScenarios(view);
                if (_scenarios != null)
                    bot.LogNote($"search: their set cards as {_scenarios.Count} scenario(s), each played out: " +
                                string.Join("; ", _scenarios.Select(s => $"{s.Label} {s.Weight:P0}")));
                evaluator = MakeEvaluator(view, _scenarios != null);
                // The brain's holds at this decision: what its lines pay for the moves it held back (the twin records the same at
                // every later decision of a line).
                rootHolds = HoldsFor(offered.Append(SearchActions.SetWindowKey));
                if (rootHolds.Count > 0)
                    bot.LogNote($"search: moves the brain's rules hold back here (a line that makes one pays the cost in the scoring): {string.Join(", ", rootHolds.Select(kv => $"{DescribeKey(kv.Key)} ({kv.Value.Rule}, {kv.Value.Cost:0.#})"))}");
                // This turn's earlier effects recreated, and the turn's real phase: the board built at the decision (DecisionStart.cs).
                // Reading kept scores plays no lines. Rebuild only when a worker will use the board.
                var replay = deferProbe ? null : await AtMainDecisionAsync(bot, rootState, offered, key, view);
                _prepared = (turn, rootState, view, evaluator, rootHolds, replay, deferProbe);
            }
            var atDecision = _prepared!.Value.AtDecision;
            var usedEffects = _activations.Effects.ToArray();
            var scenarios = _scenarios;
            bool inSetWindow = !IsSearchTwin && rootState == BotState.SelectIdleCmd && InSetWindow(_currentHeader);
            bool setPlanDone = !IsSearchTwin && rootState == BotState.SelectIdleCmd && SetPlanDone(_currentHeader);
            // A routine the brain's move starts here: lines through that move follow it, so the routine is scored on the engine.
            (string, IReadOnlyList<PlanStep>, Func<PlanStep, IReadOnlyCollection<string>, string?>)? routine = null;
            if (_planAdoptedThisDecision && _searchLine is { } routineLine && _planInfo?.Source.StartsWith("routine") == true)
                routine = (brainKey, routineLine.Steps.Skip(routineLine.Next).Where(IsMainOrBattle).ToList(), RoutineMatch);
            Mcts Make(SearchSettings searchSettings) => new(atDecision?.Start ?? view, tree, start, rootState, brainKey, used, searchSettings, evaluator, SearchBrains(bot), rootHolds)
            {
                MayChoose = PlanMayChoose, Suggestions = PlanSuggestions, UsedEffects = usedEffects,
                // The root's moves under the real decision's keys (as MidChain): Omega's pre-errata ids give some
                // activations another effect description than the engine's (Lyla 22624393*16 live, 22624373*16 in
                // the engine), and a card the lines put in another zone another zone. Without this the search's own
                // child never matched the real option.
                LiveRootKeys = offered,
                FromTurnStart = atDecision,
                RootKey = atDecision == null ? null : key,
                Scenarios = scenarios,
                ScenarioMinLines = ScenarioMinLines,
                // A settled root move gets no more lines while another isn't: it has its lines and its score is backed by them.
                RootSettled = IsSearchTwin ? null : (visits, score, average, err) =>
                {
                    var stat = new RootStat("", "", visits, score, average, err);
                    return HasItsLines(stat) && ScoreBacked(stat);
                },
                StartInSetWindow = inSetWindow,
                StartSetPlanDone = setPlanDone,
                Routine = routine,
            };
            var search = Make(settings);
            int seed = deferProbe ? 0 : Interlocked.Increment(ref _searchSeed);
            try
            {
                var outcome = await Task.Run(() => search.Run(seed, ct), ct);
                if (!IsSearchTwin && search.ScenarioReport() is { } scenarioReport)
                    bot.LogNote($"search: scenarios played: {scenarioReport}");
                // Diagnostic: the decision's own node must be filed under the key the bot looks it up by, or no
                // tree is ever reused (the next search of this very decision started a new tree). Logged once per
                // duel when they differ.
                if (!IsSearchTwin && origin.StartsWith("new tree") && start.Key is string filed && filed != key && !_keyMismatchLogged)
                {
                    _keyMismatchLogged = true;
                    bot.LogNote($"search: KEY MISMATCH: the bot looks up [{key}] but the tree filed [{filed}]");
                }
                // (The search's own statistics, threads and tree reuse, are left out of the log)
                if (outcome.Failures > 0)
                    bot.LogNote($"search: {outcome.Failures} of its lines failed ({outcome.FirstFailure})");
                if (outcome.Root.Count > 0)
                    SaveDecision(bot, rootState, offered.ToList(), brainKey, evaluator, rootHolds, (atDecision?.Start ?? view).Record, origin, outcome);
                // While we wait for the server (and their chains), the lines behind the move we send are searched on.
                if (outcome.Root.Count > 0)
                    OfferWaitingSearch($"{key}@{turn}", tree, start, Make);
                return outcome;
            }
            catch (Exception ex)
            {
                bot.LogNote($"search failed: {ex.Message}");
                return null;
            }
        }

        private const int ParallelFieldReads = 4;

        /// <summary>Omega can report 0 for both a set card and an empty slot. The card query tells them apart.</summary>
        private async Task<(bool[] Monsters, bool[] Spells)> ReadEnemyZonesAsync(CardInfo enemy)
        {
            var monsters = enemy.MonsterZones ?? Array.Empty<CardArray>();
            var spells = enemy.SpellZones ?? Array.Empty<CardArray>();
            var occupiedMonsters = new bool[monsters.Length];
            var occupiedSpells = new bool[spells.Length];
            // Omega waits for the answer while we read the board. Overlap independent unknown-slot reads,
            // with a small cap so the requests don't crowd the server on a mostly empty board.
            var reads = new List<Task>(ParallelFieldReads);
            foreach (var (zones, location, occupied) in new[] {
                (monsters, CardLocation.MonsterZone, occupiedMonsters), (spells, CardLocation.SpellZone, occupiedSpells) })
            {
                for (int i = 0; i < zones.Length; i++)
                {
                    var ids = zones[i].Cards ?? Array.Empty<int>();
                    if (ids.Length == 0 || ids.Any(id => id > 0))
                    {
                        occupied[i] = ids.Length > 0;
                        continue;
                    }
                    var read = ReadAsync(location, occupied, i);
                    if (read.IsCompletedSuccessfully)
                        continue;
                    reads.Add(read);
                    if (reads.Count == ParallelFieldReads)
                    {
                        await Task.WhenAll(reads);
                        reads.Clear();
                    }
                }
            }
            if (reads.Count > 0)
                await Task.WhenAll(reads);
            return (occupiedMonsters, occupiedSpells);

            async Task ReadAsync(CardLocation location, bool[] occupied, int zone)
            {
                try
                {
                    var card = await CurrentField.GetBotFieldCard(1, (int)location, zone);
                    occupied[zone] = card.Position != 0 || card.ID != 0;
                }
                catch { /* no card visible through this query */ }
            }
        }

        /// <summary>What we know right now, for the search: the board as Omega shows it, our deck list, and the deck read.</summary>
        // Only a negation that lasts while the card is up. "Negate its effects" on a revived monster (Junk Synchron, Vayu, Shura) is
        // done once: the monster stays negated after the card leaves, and the rebuilt board has to carry it (2026-12-14: Junk Synchron
        // up hid that its Substitoad was negated, and the bot paid two monsters for activations that did nothing).
        private static readonly System.Text.RegularExpressions.Regex ContinuousNegationText = new(
            @"effects of [^.]*monsters?[^.]*are negated|negate the effects of",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>Its effects stay negated on the rebuilt board: as the field says, or (not answered) as we remember its summon.</summary>
        private bool NegatedInRebuild(DynamicCard card, bool negatorUp) =>
            !card.PublicKnown ? IsSummonNegated(card) :
            card.IsFaceup() && (card.PublicStatus & (int)Status.Disabled) != 0 && (!negatorUp || IsSummonNegated(card));

        // Which Ritual / Fusion / Synchro Monsters were properly summoned, as Omega remembers it (field, graveyards, banished cards): instead
        // of what SummonTracker worked out, wherever Omega says.
        private async Task ReadProperSummonsAsync(DuelBotWrapper bot, SearchView view)
        {
            if (IsSearchTwin)
                return;
            static bool Needs(int id) => id > 0 && CardDatabase.TryGetCached(id, out var info) &&
                (info.Type & ((int)CardType.Ritual | (int)CardType.Fusion | (int)CardType.Synchro)) != 0;
            async IAsyncEnumerable<(int Index, bool? Proper)> Read(
                IEnumerable<(int Index, int Sequence, int Code)> candidates, int side, CardLocation location)
            {
                foreach (var batch in candidates.Chunk(ParallelFieldReads))
                {
                    var answers = await Task.WhenAll(batch.Select(card =>
                        bot.ProperlySummonedAsync(side, (int)location, card.Sequence, card.Code)));
                    for (int i = 0; i < batch.Length; i++)
                        yield return (batch[i].Index, answers[i]);
                }
            }
            async Task Field(List<ViewCard> cards, int side)
            {
                var candidates = cards.Select((card, i) => (card, i))
                    .Where(x => Needs(x.card.Code) && (x.card.Position & 0x5) != 0)
                    .Select(x => (x.i, x.card.Sequence, x.card.Code)).ToArray();
                await foreach (var (i, known) in Read(candidates, side, CardLocation.MonsterZone))
                    if (known is { } proper)
                    {
                        if (cards[i].Improper == proper)
                            bot.LogNote($"deck brain: {OmegaBotWrapper.Logging.CardNames.Get(cards[i].Code)} was {(proper ? "" : "not ")}properly summoned (Omega; our own tracking said otherwise)");
                        cards[i] = cards[i] with { Improper = !proper };
                    }
            }
            // (The sequence is the one in Omega's own list; a hole in it, 0, was left out of the view's.)
            async Task Pile(int[]? codes, CardLocation location, int side, Dictionary<int, int> improper)
            {
                if (codes == null)
                    return;
                var read = new Dictionary<int, (int Improper, bool All)>();
                var candidates = codes.Select((code, i) => (Index: i, Sequence: i, Code: code)).Where(card => Needs(card.Code));
                await foreach (var (i, proper) in Read(candidates, side, location))
                {
                    var had = read.GetValueOrDefault(codes[i], (0, true));
                    read[codes[i]] = (had.Item1 + (proper == false ? 1 : 0), had.Item2 && proper != null);
                }
                foreach (var (id, (count, all)) in read.Where(x => x.Value.All))
                {
                    if (improper.GetValueOrDefault(id) != count)
                        bot.LogNote($"deck brain: {OmegaBotWrapper.Logging.CardNames.Get(id)} ({location}): {count} not properly summoned (Omega; our own tracking said {improper.GetValueOrDefault(id)})");
                    improper.Remove(id);
                    if (count > 0)
                        improper[id] = count;
                }
            }
            try
            {
                var field = await CurrentField.GetBotField();
                await Field(view.OwnMonsters, 0);
                await Field(view.EnemyMonsters, 1);
                await Pile(field.OwnSide.Grave, CardLocation.Grave, 0, view.OwnGraveImproper);
                await Pile(field.EnemySide.Grave, CardLocation.Grave, 1, view.EnemyGraveImproper);
                await Pile(field.OwnSide.Banish, CardLocation.Removed, 0, view.OwnBanishedImproper);
                await Pile(field.EnemySide.Banish, CardLocation.Removed, 1, view.EnemyBanishedImproper);
            }
            catch { /* best effort: our own tracking stands */ }
        }

        private async Task<SearchView> BuildSearchViewAsync(DuelBotWrapper bot)
        {
            var field = await CurrentField.GetBotField();
            var own = field.OwnSide;
            var enemy = field.EnemySide;
            // The view carries the hunches as they stand now: a turn's first snapshot can be built before the prompt that would have
            // read them (2026-12-10: our turn's snapshot kept the hand seen during theirs, cards that had left it since).
            if (!IsSearchTwin)
                await RefreshHunchesAsync(bot, _currentHeader.CurrentTurn, TheirTurnNow, enemy);
            var occupied = await ReadEnemyZonesAsync(enemy);
            SearchView.BattleCard? Battler(CardInfo side) =>
                side.HasBattlingMonster && side.BattlingMonster.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone
                    ? new(side.BattlingMonster.ID, side.BattlingMonster.CurrentCoordinates.Sequence) : null;
            bool ourAttack = IsOwnTurn(_currentHeader);
            var attacker = Battler(ourAttack ? own : enemy);
            var target = Battler(ourAttack ? enemy : own);
            var view = new SearchView
            {
                AttackInProgress = attacker is { } active ? new(ourAttack ? 0 : 1, active, target) : null,
                RealTurn = _currentHeader.CurrentTurn,
                // Last turn's Cold Wave still locks Spells/Traps this turn (the rebuilt position re-applies it).
                ColdWaveActive = ColdWaveLocksThisTurn(_currentHeader.CurrentTurn),
                EnemyNormalSummonUsed = TheirNormalSummonUsed(_currentHeader),
                StrategicState = StrategicState,
                ThreatHistory = _threatenedState.Copy(),
                OpponentSummonedAndAttackedWithThreatTurn = _opponentSummonedAndAttackedWithThreat,
                // RULE deck.no-attack-after-waboku (Battle/Rules/NoAttackAfterWaboku.cs; the search's filter: SearchMoveRules.WabokuStopsAttacks).
                TheirWabokuThisTurn = TheirWabokuThisTurn,
                NoAttackAfterWaboku = Rules.Probability(DeckRules.NoAttackAfterWaboku, StrategicState) > 0,
            };
            if (attacker != null && IsBattlePhase((DuelPhase)_currentHeader.CurrentPhase) &&
                !await CurrentField.IsBotUnderAttack(!ourAttack))
            {
                view.PastAttackDeclaration = true;
                bot.LogNote("search: this window is past the attack's declaration (Omega's attack flag is down)");
            }
            view.LifePoints[0] = own.LifePoints;
            view.LifePoints[1] = enemy.LifePoints;

            static (int, int, int)? Coord(CardCoordinate c) =>
                c.Location == 0 ? null : (c.Controller, c.Location, c.Sequence);
            static ViewCard ToView(DynamicCard card, int code) => new(
                code, card.CurrentCoordinates.Sequence, card.Position == 0 ? SearchPosition.PosFaceUpAttack : card.Position, card.Owner, card.Attacked,
                Coord(card.EquipTarget),
                (card.TargetCards ?? Array.Empty<CardCoordinate>()).Select(Coord).Where(c => c != null).Select(c => c!.Value).ToList(),
                (card.Counters ?? Array.Empty<ushort[]>()).Where(c => c.Length >= 2).Select(c => ((int)c[0], (int)c[1])).ToList(),
                BaseAttack: card.ID > 0 && (card.Position & 0x5) != 0 ? card.BaseAttack : -1, BaseDefense: card.ID > 0 && (card.Position & 0x5) != 0 ? card.BaseDefense : -1,
                Attack: card.ID > 0 && (card.Position & 0x5) != 0 ? card.Attack : -1, Defense: card.ID > 0 && (card.Position & 0x5) != 0 ? card.Defense : -1);

            var ownMonsters = await CurrentField.GetBotCardsInZone(CardLocation.MonsterZone, true);
            var ownSpells = await CurrentField.GetBotCardsInZone(CardLocation.SpellZone, true);
            var enemyMonsters = await CurrentField.GetBotCardsInZone(CardLocation.MonsterZone, false);
            var enemySpells = await CurrentField.GetBotCardsInZone(CardLocation.SpellZone, false);
            var fieldCards = new[] { (0, CardLocation.MonsterZone, ownMonsters), (0, CardLocation.SpellZone, ownSpells),
                                     (1, CardLocation.MonsterZone, enemyMonsters), (1, CardLocation.SpellZone, enemySpells) };
            // Carry continuous negation into the rebuilt board while its source is still face-up.
            bool negatorUp = false;
            foreach (var (_, _, cards) in fieldCards)
                foreach (var card in cards)
                    negatorUp |= card.ID > 0 && card.IsFaceup() && !IsEffectNegated(card) && CardDatabase.TryGetCached(card.ID, out var text) &&
                                 ContinuousNegationText.IsMatch(text.CardText ?? "");
            foreach (var card in ownMonsters)
                view.OwnMonsters.Add(ToView(card, card.ID) with { Improper = Summons.ImproperOnField(0, card.CurrentCoordinates.Sequence), ThisTurn = OwnCardThisTurn(true, card), NoAttack = await CannotAttackAfterOwnEffectAsync(card),
                    // Theirs, taken until the End Phase (Brain Control / Mind Control / Change of Heart activated
                    // this turn): it goes back in the rebuilt turn too and doesn't count toward our exposure (C1).
                    // Taken for good (Goyo): ours.
                    Borrowed = card.Owner == 1 && _activations.Cards.Overlaps(TemporaryControlIds),
                    DestroyAtOwnersEnd = IsReturnerJinzo(card), PositionLockEnds = PositionLockEnds(card), Negated = NegatedInRebuild(card, negatorUp), BanishOnLeave = IsBanishOnLeave(card), GladiatorSummoned = IsGladiatorSummoned(card, 0),
                    UsedEffectMask = UsedEffectMask(card) });
            foreach (var card in ownSpells)
                view.OwnSpells.Add(WithFutureFusion(ToView(card, card.ID) with { ThisTurn = OwnCardThisTurn(false, card), Negated = NegatedInRebuild(card, negatorUp),
                    UsedEffectMask = (card.Position & 0x5) != 0 ? UsedEffectMask(card) : 0 }, 0));

            // Their side: face-up cards in full; face-down ones by zone, named only when we remember them.
            var faceUpMonsters = enemyMonsters.ToDictionary(c => (int)c.CurrentCoordinates.Sequence);
            for (int z = 0; z < occupied.Monsters.Length; z++)
            {
                if (!occupied.Monsters[z] && !faceUpMonsters.ContainsKey(z))
                    continue;
                if (faceUpMonsters.TryGetValue(z, out var up) && up.ID > 0)
                {
                    view.EnemyMonsters.Add(ToView(up, up.ID) with { Improper = Summons.ImproperOnField(1, z), Battled = _battle.BattledThisTurn.Contains((_currentHeader.CurrentTurn, z, up.ID)),
                        PositionLockEnds = PositionLockEnds(up), Negated = NegatedInRebuild(up, negatorUp), BanishOnLeave = IsBanishOnLeave(up), GladiatorSummoned = IsGladiatorSummoned(up, 1) });
                    continue;
                }
                var faceDown = new DynamicCard { CurrentCoordinates = new CardCoordinate { Controller = 1, Location = (byte)CardLocation.MonsterZone, Sequence = (byte)z } };
                int known = OpponentDeck.SetIdentity(true, z) ?? (OpponentMemory.TryRecall(faceDown, out var recalled) ? recalled.Id : 0);
                view.EnemyMonsters.Add(new ViewCard(known, z, SearchPosition.PosFaceDownDefense, 1, false, null, new(), new()));
                // Unknown: each line deals one from the deck read's likely sets for this zone (B1), not one fixed
                // body.
                if (known <= 0)
                    view.EnemySetMonsterOdds[z] = OpponentDeck.LikelyMonsterZone(z);
            }
            // A face-down monster of theirs against Bora's pierce (Sirocco's lethal check): the highest-DEF Normal Summon in their list.
            lock (OpponentDeck)
            {
                view.EnemyLikelySetDefense = OpponentDeck.HighestSetDefense() ?? -1;
                // Their deck's real cards (their likeliest list, unseen), for deck searches and summons in the
                // lines.
                view.EnemyDeckRest.AddRange(OpponentDeck.RemainingDeck());
            }
            var faceUpSpells = enemySpells.ToDictionary(c => (int)c.CurrentCoordinates.Sequence);
            for (int z = 0; z < occupied.Spells.Length; z++)
            {
                if (!occupied.Spells[z] && !faceUpSpells.ContainsKey(z))
                    continue;
                if (faceUpSpells.TryGetValue(z, out var up) && up.ID > 0)
                    view.EnemySpells.Add(WithFutureFusion(ToView(up, up.ID) with { Negated = NegatedInRebuild(up, negatorUp) }, 1));
                else
                    view.EnemySpells.Add(new ViewCard(OpponentDeck.SetIdentity(false, z) ?? 0, z, SearchPosition.PosFaceDown, 1, false, null, new(), new()));
            }

            view.OwnHand.AddRange((own.Hand ?? Array.Empty<int>()).Where(id => id > 0));
            view.OwnHandUnnamed = own.Hand?.Count(id => id <= 0) ?? 0;
            view.OwnGrave.AddRange((own.Grave ?? Array.Empty<int>()).Where(id => id > 0));
            view.OwnBanished.AddRange((own.Banish ?? Array.Empty<int>()).Where(id => id > 0));
            view.OwnExtra.AddRange((own.Extra ?? Array.Empty<int>()).Where(id => id > 0));
            view.EnemyGrave.AddRange((enemy.Grave ?? Array.Empty<int>()).Where(id => id > 0));
            view.EnemyBanished.AddRange((enemy.Banish ?? Array.Empty<int>()).Where(id => id > 0));
            foreach (int id in view.OwnGrave.Distinct())
                if (Summons.ImproperInGrave(0, id) is > 0 and var n)
                    view.OwnGraveImproper[id] = n;
            foreach (int id in view.EnemyGrave.Distinct())
                if (Summons.ImproperInGrave(1, id) is > 0 and var n)
                    view.EnemyGraveImproper[id] = n;
            await ReadProperSummonsAsync(bot, view);
            view.EnemyHandCount = enemy.Hand?.Length ?? 0;
            // Honest known or suspected in their hand (Sirocco's lethal check).
            lock (OpponentDeck)
                view.EnemyHonestSuspected = HonestSuspected(view.EnemyHandCount);
            view.EnemyLikelyRykoSet = enemyMonsters.Any(card => !card.IsFaceup() && card.CurrentCoordinates.Location != 0 && LikelyRyko(card));
            view.EnemyExtraCount = enemy.Extra?.Length ?? 0;
            if (view.EnemyExtraCount > 0)
            {
                var outsideExtra = view.OwnMonsters.Concat(view.OwnSpells).Concat(view.EnemyMonsters).Concat(view.EnemySpells)
                    .Where(card => card.Owner == 1).Select(card => card.Code)
                    .Concat(view.EnemyGrave).Concat(view.EnemyBanished);
                lock (OpponentDeck)
                    view.EnemyInferredExtra.AddRange(OpponentDeck.RemainingExtraDeck(outsideExtra));
            }

            // Our deck: the list minus every main-deck card of ours we can see.
            var seen = view.OwnHand.Concat(view.OwnGrave).Concat(view.OwnBanished)
                .Concat(view.OwnMonsters.Where(c => c.Owner == 0).Select(c => c.Code))
                .Concat(view.OwnSpells.Where(c => c.Owner == 0).Select(c => c.Code));
            var deck = RemainingOwnDeck(bot, seen);
            int deckCount = own.Main?.Length ?? deck.Count;
            var rng = new Random(_searchSeed);
            view.OwnDeck.AddRange(deck.OrderBy(_ => rng.Next()).Take(Math.Max(0, deckCount)));

            view.EnemyKnownHand.AddRange(KnownEnemyHand().Take(view.EnemyHandCount));
            FillArrivedThisTurn(view);
            FlagMissingCards(bot, view);
            view.History.AddRange(_effectHistory.Entries);
            // The graveyard watch dates a Cold Wave from when we first saw it there, which can be a turn late (no prompt of ours after it
            // resolved: their turn-15 Cold Wave still locked turn 17). The effect history has the turn it was played.
            if (view.History.LastOrDefault(h => SearchHost.Is(h.Code, ColdWave)) is { } wave)
                view.ColdWaveActive = _currentHeader.CurrentTurn == wave.Turn + 1;
            if (!IsSearchTwin)
                foreach (var (player, zone, cards) in fieldCards)
                    foreach (var card in cards)
                        if (card.IsFaceup() && card.AdditionalDescs is { } descriptions)
                            foreach (int desc in descriptions)
                                if (desc > 0)
                                    view.EffectMarks.Add(new(player, zone == CardLocation.MonsterZone, card.CurrentCoordinates.Sequence, card.ID, desc >> 4, desc & 0xF));
            return view;
        }
    }
}
