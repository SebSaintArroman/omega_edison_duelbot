using BotTest.Game.AI.Search;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// The MCTS in dead time (see MctsSession): what it searches between our decisions. During their turn (and from the moment
    /// ours ends), our next turn, the draw dealt in each line; at the start of ours (Draw / Standby), the board as it stands;
    /// after each of our decisions, that decision's node (DeckBotBrain.Search), so the wait for the server or their chains
    /// keeps the tree growing. The decision on the clock finds its node in the same tree (by board and answers on offer).
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        // Between prompts, the lines behind the move just sent are searched on (InTurnSearch). On from 2026-12-14 (off with DUELBOT_INTURN_SEARCH=0); it was off because from
        // v1.12.2 it cancelled itself as it started (AttachToBot), so it never ran live; switching it on gives later decisions lines they
        // haven't had before, which is the user's call (2026-12-11).
        // DUELBOT_DEADTIME_PLAN=1 also plans our next turn during the opponent's.
        public static bool InTurnSearch { get; set; } = Environment.GetEnvironmentVariable("DUELBOT_INTURN_SEARCH") != "0";

        /// <summary>DuelSim: there's no wait for a server or a human, so the in-turn search runs this long after each answer. 0 = off.</summary>
        public static int SimulatedWaitMs { get; set; }

        public static bool DeadTimePlanning { get; set; } = Environment.GetEnvironmentVariable("DUELBOT_DEADTIME_PLAN") == "1";

        /// <summary>Only this deck's brain (by class name: "HeroFrog" for HeroFrogBotBrain) searches in dead time (both DuelSim bots share the process), or null for any.</summary>
        public static string? DeadTimeOnlyFor { get; set; }

        private static MctsSession? _session;
        private static readonly object SessionLock = new();

        /// <summary>The process's one dead-time search (brains come and go per duel; the thread stays), or null when off.</summary>
        private MctsSession? Session
        {
            get
            {
                if (!(DeadTimePlanning || InTurnSearch) || !SearchHost.Available || IsSearchTwin ||
                    DeadTimeOnlyFor != null && !GetType().Name.StartsWith(DeadTimeOnlyFor, StringComparison.OrdinalIgnoreCase))
                    return null;
                lock (SessionLock)
                    return _session ??= new MctsSession();
            }
        }

        private string? _deadTimeFingerprint;

        // The search this prompt's decision ran, to carry on with once its answer is sent.
        private MctsSession.Target? _waiting;

        /// <summary>A decision was searched: this is how to search on from it while we wait for what comes next.</summary>
        private void OfferWaitingSearch(string key, MctsTree tree, MctsNode start, Func<SearchSettings, Mcts> build)
        {
            if (!IsSearchTwin && (InTurnSearch || SimulatedWaitMs > 0))
                _waiting = new MctsSession.Target
                {
                    Key = key, Label = tree.Label, Tree = tree, Start = start, Build = build,
                    Settings = new SearchSettings(Threads: DefaultSearchThreads, Horizon: DefaultSearchHorizon),
                };
        }

        /// <summary>A prompt arrived: the background search waits while we handle it.</summary>
        private void HoldWaitingSearch(DuelBotWrapper bot)
        {
            if (!IsSearchTwin && Session?.Hold() is > 0 and var lines)
                bot.LogNote($"search: {lines} more line(s) played while waiting");
        }

        /// <summary>The answer has gone to Omega and is in the log: the background search may run (it would slow both otherwise).</summary>
        public void AnswerWritten()
        {
            if (!IsSearchTwin)
                Session?.Release();
        }

        /// <summary>The answer is going out: the lines behind it are what's searched on until the next prompt.</summary>
        private void StartWaitingSearch(ReplayStep? step)
        {
            if (IsSearchTwin)
                return;
            var next = _waiting;
            _waiting = null;
            var session = Session;
            if (next != null && step != null)
            {
                next.Settings = next.Settings with { FocusRoots = new[] { step.Exact ?? step.Key, step.Key }, FocusLines = int.MaxValue };
                next.Key = $"{next.Key}>{step.Exact ?? step.Key}";
                if (session != null)
                    session.SetTarget(next);
                else if (SimulatedWaitMs > 0)
                {
                    var outcome = next.Build(next.Settings with { BudgetMs = SimulatedWaitMs }).Run(Interlocked.Increment(ref _searchSeed));
                    _trackedBot?.LogNote($"search: {outcome.Iterations} more line(s) played while waiting (simulated, {SimulatedWaitMs} ms)");
                }
            }
        }

        /// <summary>
        /// At every prompt outside our main and battle decisions: what the dead-time search should grow. During their turn
        /// (or as ours ends), our next turn; at the start of ours (Draw / Standby), the board as it stands. Only when the
        /// board changed since the last prompt (a new tree each time: a changed board is a different game).
        /// </summary>
        /// <summary> DuelSim: there's no human to wait for, so each bot searches its next turn for this long once
        /// per turn, as the turn passes to its opponent, standing in for a human's turn. 0 = live (the background
        /// thread instead).
        /// </summary>
        public static int SimulatedDeadTimeMs { get; set; }

        // The tree the simulated dead time grew, for our next turn.
        private (int Turn, MctsTree Tree)? _deadTree;
        private int _simDeadTurn = -1;

        private async Task RetargetDeadTimeAsync(DuelBotWrapper bot, BotStateHeader header, FieldInfo field, bool endingOurTurn = false)
        {
            var session = DeadTimePlanning ? Session : null;
            bool simulated = session == null && SimulatedDeadTimeMs > 0;
            if (IsSearchTwin || SearchBudgetMs <= 0 || !PlaySearchSupported || session == null && !simulated)
                return;
            var phase = (DuelPhase)header.CurrentPhase;
            // Our next turn is searched from the moment ours ends (our End Phase, or the "end the turn" decision):
            // live, their turn may bring us no prompt at all, and our Draw Phase is too late.
            bool theirTurn = header.CurrentPlayer == 1 || endingOurTurn || phase == DuelPhase.End;
            bool ourStart = !theirTurn && phase is DuelPhase.Draw or DuelPhase.Standby;
            if (!theirTurn && !ourStart)
                return; // our main / battle decisions point the search at their own node (see SearchCoreAsync)
            int nextTurn = header.CurrentPlayer == 0 ? header.CurrentTurn + 2 : header.CurrentTurn + 1;
            if (simulated && (!theirTurn || _simDeadTurn == nextTurn))
                return; // once per turn, as the turn passes to them
            string fingerprint = $"{header.CurrentTurn}|{theirTurn}|{Fingerprint(field.OwnSide)}#{Fingerprint(field.EnemySide)}";
            if (!simulated && fingerprint == _deadTimeFingerprint)
                return;
            _deadTimeFingerprint = fingerprint;
            if (simulated)
                _simDeadTurn = nextTurn;
            SearchView view;
            try
            {
                view = await BuildSearchViewAsync(bot);
            }
            catch
            {
                return;
            }
            view.RealTurn = header.CurrentTurn;
            view.FirstTurnOfDuel = header.CurrentTurn == 1;
            string label;
            if (theirTurn)
            {
                view = view.ProjectNextTurn();
                label = view.KnownTop.Count > 0 ? $"our next turn, drawing {CardNames.Get(view.KnownTop[0])} (known)" : "our next turn, the draw dealt in each line";
            }
            else
                label = "this turn's board";
            await RefreshStopOddsAsync();
            ProjectStandby(view);
            var tree = new MctsTree { Label = label };
            var evaluator = MakeEvaluator(view);
            var brains = SearchBrains(bot);
            Mcts Make(SearchSettings s) => new(view, tree, tree.Root, BotState.SelectIdleCmd, null, Array.Empty<int>(), s, evaluator, brains)
            { MayChoose = PlanMayChoose, Suggestions = PlanSuggestions };
            var settings = new SearchSettings(Threads: DefaultSearchThreads, Horizon: DefaultSearchHorizon);
            if (simulated)
            {
                var search = Make(settings with { BudgetMs = SimulatedDeadTimeMs });
                var outcome = await Task.Run(() => search.Run(Interlocked.Increment(ref _searchSeed)));
                _deadTree = (nextTurn, tree);
                bot.LogNote($"mcts: dead time (simulated, {SimulatedDeadTimeMs} ms): {label}, {outcome.Iterations} lines, depth {outcome.Depth}" +
                            (outcome.BestLine is { Count: > 0 } best ? $"; best line so far: {string.Join(" -> ", best.Select(s => s.Label))}" : ""));
                return;
            }
            session!.SetTarget(new MctsSession.Target { Key = fingerprint, Label = label, Tree = tree, Start = tree.Root, Settings = settings, Build = Make });
            session.Release();
            bot.LogNote($"mcts: searching {label} in dead time [{KeyHash(fingerprint)}]");
        }

        /// <param name="scenarios">The search deals their set cards as scenarios (BuildSetScenarios): those cards' risk is played out in the
        /// lines, so it isn't charged as well.</param>
        private BoardEvaluator MakeEvaluator(SearchView view, bool scenarios = false)
        {
            // Their cards the lines don't play (no guessing): the unknown part of their hand, and their unknown set spells/traps,
            // whose Mirror Force / Torrential / other stopper odds (the brain's backrow read) are charged to the line's board.
            int unknownHand = Math.Max(0, view.EnemyHandCount - view.EnemyKnownHand.Count);
            double explosiveness;
            double[]? attackerOdds;
            // What they could attack with next turn: their unknown hand plus their draw, from the lists they're likely on.
            int unknownForAttack = unknownHand + 1;
            lock (OpponentDeck)
            {
                explosiveness = OpponentDeck.Explosiveness() ?? DefaultExplosiveness;
                attackerOdds = OpponentDeck.AttackerChances(BoardEvaluator.AttackerThresholds, unknownForAttack, AttackerStats);
            }
            attackerOdds ??= BoardEvaluator.GenericAttackerOdds(unknownForAttack);
            // The same with a monster to tribute, and what their unknown hand holds against our monsters (cards that can be played from the
            // hand: removal on our monsters, not traps).
            double[]? tributeOdds;
            double? answers;
            lock (OpponentDeck)
            {
                tributeOdds = OpponentDeck.AttackerChances(BoardEvaluator.AttackerThresholds, unknownForAttack, AttackerStats, 6);
                answers = OpponentDeck.ExpectedInHand(unknownHand, BoardEvaluator.AnswersMonsters);
            }
            // Threats in their unknown cards, for set traps: as attackerOdds, but bouncers and strong effects
            // (IsBigThreatAsync's StrongEffectScore) count at any ATK. Without a deck read: the attacker odds
            // alone.
            var values = new CardValues(view.OwnGrave, view.EnemyGrave);
            // Threat-tagged monsters (Machina Fortress, Archlord Kristya) count at any level: they're special summoned.
            static bool TaggedThreat(int id) => CardRuleRegistry.HasUnconditionalTag(id, TagRules.Tag.Threat);
            var threatByCard = new Dictionary<int, bool>();
            bool EffectThreat(int id)
            {
                if (!threatByCard.TryGetValue(id, out bool threat))
                {
                    threat = BoardAssessment.KnownAttackerBouncers.ContainsKey(id) ||
                        SearchHost.Cards.Get(id) is { } c && values.Get(id, 1).Field + BoardEvaluator.AtkValue(c.Attack) >= StrongEffectScore;
                    threatByCard.Add(id, threat);
                }
                return threat;
            }
            double[]? threatOdds;
            lock (OpponentDeck)
                threatOdds = OpponentDeck.ThreatChances(BoardEvaluator.AttackerThresholds, unknownForAttack, AttackerStats, EffectThreat, TaggedThreat);
            threatOdds ??= attackerOdds;
            // Their hand monsters that stop a lethal battle (a win's chance): known in their hand = 1, else the
            // deck read's chance. Honest only with an attack-position LIGHT monster of theirs out, Kalut only with
            // a Blackwing.
            var knownHand = KnownEnemyHand();
            double InHand(int id)
            {
                if (knownHand.Any(k => k == id || SearchHost.CanonicalId(k) == id))
                    return 1;
                lock (OpponentDeck)
                    return OpponentDeck.HandChance(id, view.EnemyHandCount) ?? 0;
            }
            var theirAttackers = view.EnemyMonsters.Where(c => c.Code > 0 && (c.Position & 0x1) != 0).ToList();
            bool lightOut = theirAttackers.Any(c => (SearchHost.Attribute(c.Code) & 0x10) != 0);
            bool blackwingOut = theirAttackers.Any(c => SearchHost.Available && SearchHost.Cards.Get(c.Code)?.Name?.StartsWith("Blackwing") == true);
            // Their next attacker for the sitting-duck check: the biggest Normal Summon (and tribute summon) left
            // in their deck, plus what their known hand cards add (Kalut's +1400; Honest wins any battle). Without
            // list data: NoListNormalAttack / NoListTributeAttack.
            (int Normal, int Tribute)? biggest;
            lock (OpponentDeck)
                biggest = OpponentDeck.BiggestAttackers(AttackerStats);
            int knownBoost = 0;
            foreach (int code in knownHand)
                if (SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text &&
                    System.Text.RegularExpressions.Regex.Match(text, @"gains? (\d+) ATK", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } gain)
                    knownBoost = Math.Max(knownBoost, int.Parse(gain.Groups[1].Value));
            bool honestKnown = knownHand.Any(k => k == Honest || SearchHost.CanonicalId(k) == Honest);
            return new(values, SearchCardBonus, view, SearchGraveSetup, unknownHand, explosiveness)
            {
                AttackerOdds = attackerOdds,
                TributeAttackerOdds = tributeOdds,
                ExpectedAnswers = answers,
                KnownAttack = KnownHandAttack(knownHand, 4),
                KnownTributeAttack = KnownHandAttack(knownHand, 6),
                ThreatOdds = threatOdds,
                OwnLargestNormalAttack = OwnLargestNormalAttack(_trackedBot),
                RewardGladiatorBattles = RewardGladiatorBattles,
                BackrowDoomRule = SearchBackrowDoomRule,
                MstOwnFutureFusion = SearchMstOwnFutureFusion,
                DeckSendPick = SearchDeckSendPick,
                TheirNormalAttack = biggest?.Normal ?? BoardEvaluator.NoListNormalAttack,
                TheirTributeAttack = biggest?.Tribute ?? BoardEvaluator.NoListTributeAttack,
                TheirKnownBoost = knownBoost,
                TheirHonestKnown = honestKnown,
                LockHosts = _lockHosts,
                UnknownSets = view.EnemySpells.Count(c => c.Code <= 0),
                PricesTheirSetCards = UseSetScenarios == 0,
                SeenSets = view.EnemySpells.Where(c => c.Code > 0 && (c.Position & 0xA) != 0).Select(c => c.Code).ToList(),
                MirrorForceChance = scenarios ? 0 : _unknownMirror,
                MirrorReadResidual = EvidenceResidual,
                TorrentialChance = scenarios ? 0 : _unknownTorrential,
                OtherStopChance = scenarios ? 0 : _otherStopChance,
                QuickPlayStopChance = scenarios ? 0 : _quickStopChance,
                DisruptionStopChance = scenarios ? 0 : _disruptionChance,
                HonestChance = lightOut ? InHand(Honest) : 0,
                KalutChance = blackwingOut ? InHand(BlackwingKalutTheMoonShadow) : 0,
                GorzChance = Math.Max(InHand(GorzTheEmissaryOfDarkness), BrainGorzChance(view)),
                BattleFaderChance = InHand(BattleFader),
                // Herald needs another Fairy in hand to send with it.
                OrangeLightChance = view.EnemyHandCount >= 2 ? InHand(HeraldOfOrangeLight) : 0,
                HeavyStormChance = _heavyChance,
                IcarusChance = scenarios ? 0 : _unknownIcarus,
                // Next-turn threats (NextTurnThreats): each unknown set card's stop chance (none in scenarios: their cards are dealt), and
                // each unknown hand card's chance to answer a monster.
                SetStopPerCard = scenarios || view.EnemySpells.Count(c => c.Code <= 0) == 0 ? 0
                    : 1 - Math.Pow(1 - Math.Clamp(_unknownMirror + _unknownTorrential + _otherStopChance + _unknownIcarus, 0, 0.999), 1.0 / view.EnemySpells.Count(c => c.Code <= 0)),
                HandAnswerPerCard = answers is double expected && unknownHand > 0 ? expected / unknownHand : BoardEvaluator.TypicalAnswerShare,
                ThreatReady = ThreatReady,
                RiskPress = RiskPressNow,
                TheirStartLp = view.LifePoints[1],
                OurStartLp = view.LifePoints[0],
                NextTurnValue = SearchNextTurnValue,
                FieldLostAfterTurn = SearchFieldLostAfterTurn,
                BaitCodes = BaitCardIds.ToArray(),
                StormProofCodes = StormProofSets.ToArray(),
                StormGoneChance = StormGoneChance,
                OversetPressFrom = OversetPressFrom,
                StrongMonsterAttack = StrongMonsterAttack,
                DominantAtStart = (DominantCode(view.OwnMonsters, view.EnemyMonsters), DominantCode(view.EnemyMonsters, view.OwnMonsters)),
            };
        }

        /// <summary>A saved decision's scorer, for DuelSim replay-check: built as live, then given the live one's data.</summary>
        internal BoardEvaluator CapturedEvaluator(SearchView view, DecisionCapture capture)
        {
            var evaluator = MakeEvaluator(view);
            capture.ApplyTo(evaluator);
            return evaluator;
        }

        /// <summary>A card's ATK and level from the card database (for their likely attackers), or null if unknown.</summary>
        /// <summary>The face-up monster on this side that nothing face-up on the other side beats (its card code), or 0.</summary>
        private static int DominantCode(List<ViewCard> side, List<ViewCard> other)
        {
            static bool FaceUp(ViewCard c) => (c.Position & 0x5) != 0; // face-up attack (0x1) or face-up defence (0x4)
            static int Atk(ViewCard c) => SearchHost.Available && SearchHost.Cards.Get(c.Code) is { } r ? r.Attack : 0;
            static int Power(ViewCard c) => SearchHost.Available && SearchHost.Cards.Get(c.Code) is { } r ? ((c.Position & 0x1) != 0 ? r.Attack : r.RealDefense) : 0;
            var top = side.Where(c => c.Code > 0 && FaceUp(c)).OrderByDescending(Atk).FirstOrDefault();
            if (top == null)
                return 0;
            int best = other.Where(c => c.Code > 0 && FaceUp(c)).Select(Power).DefaultIfEmpty(0).Max();
            return Atk(top) > best ? top.Code : 0;
        }

        // The biggest monster we know is in their hand, up to this level (0: none).
        private static int KnownHandAttack(IEnumerable<int> knownHand, int maxLevel) =>
            knownHand.Select(AttackerStats).Where(s => s is { } c && c.Level <= maxLevel && c.Level > 0).Select(s => s!.Value.Attack).DefaultIfEmpty(0).Max();

        private static (int Attack, int Level)? AttackerStats(int id)
        {
            if (!SearchHost.Available || SearchHost.Cards.Get(id) is not { } card || card.IsExtraDeckMonster)
                return null;
            return (card.Attack, card.Level);
        }

        // Their unknown set cards' odds of being Mirror Force, Torrential, or another stopper (Bottomless, D-Prison, ...), for
        // scoring lines. Set cards known for certain (pinned) are in the lines themselves, so they're left out here.
        private double _unknownMirror, _unknownTorrential, _otherStopChance, _quickStopChance;
        // The chance they have Heavy Storm for our set cards (the brain's read of their hand and draws), for the exposure.
        private double _heavyChance;
        // Their unknown set cards' chance of Icarus Attack (Blackwing lists only: no list data, no Icarus), for the exposure.
        private double _unknownIcarus;
        // The part of _otherStopChance that only disrupts (OpponentDeckPredictor.IsDisruption).
        private double _disruptionChance;

        /// <summary>Reads their unknown backrow's stopper odds for the MCTS's scoring (call before building an evaluator).</summary>
        private async Task RefreshStopOddsAsync()
        {
            try { await RiskToleranceAsync(); }
            catch { /* the last value stands */ }
            try { _heavyChance = await OpponentHeavyStormChanceAsync(); }
            catch { _heavyChance = 0; }
            _disruptionChance = 0;
            var unknown = (await GetEnemySpellCardsAsync())
                .Where(card => !card.IsFaceup() && OpponentDeck.SetIdentity(false, card.CurrentCoordinates.Sequence) == null)
                .Select(card => (int)card.CurrentCoordinates.Sequence).ToList();
            if (unknown.Count == 0 || TrapsNegated && !OpponentDeckPredictor.HasListData)
            {
                _unknownMirror = _unknownTorrential = _otherStopChance = _unknownIcarus = 0;
                // Traps negated without list data: their sets can still be quick-play stoppers (a sure win must count them).
                _quickStopChance = unknown.Count == 0 ? 0
                    : 1 - Math.Pow(1 - SetCardStopsPushChance * QuickPlayShareOfStoppers, unknown.Count);
                return;
            }
            double Any(Func<int, double> chance) => 1 - unknown.Aggregate(1.0, (none, zone) => none * (1 - Math.Clamp(chance(zone), 0, 1)));
            // The same clue the brain uses (TheirSetCards): a set card that stayed down when Mirror Force /
            // Torrential would have been used is probably not that card.
            double Cleared(int zone, Func<StapleEvidence, bool> cleared) =>
                _clearedSetZones.TryGetValue(zone, out var e) && cleared(e) ? EvidenceResidual : 1;
            _unknownMirror = Any(zone => (OpponentDeck.SetZoneChance(zone, MirrorForce) ?? (TrapsNegated ? 0 : SetCardIsMirrorForceChance)) *
                                         Cleared(zone, e => e.NotMirror));
            _unknownTorrential = Any(zone => (OpponentDeck.SetZoneChance(zone, TorrentialTribute) ?? (TrapsNegated ? 0 : SetCardIsTorrentialChance)) *
                                             Cleared(zone, e => e.NotTorrential));
            double any = Any(zone => OpponentDeck.StopChance(zone) ?? (TrapsNegated ? SetCardStopsPushChance * QuickPlayShareOfStoppers : SetCardStopsPushChance));
            _unknownIcarus = Any(zone => OpponentDeck.SetZoneChance(zone, IcarusAttack) ?? 0);
            _otherStopChance = Math.Max(0, any - _unknownMirror - _unknownTorrential - _unknownIcarus);
            _disruptionChance = Math.Min(_otherStopChance, Any(zone => OpponentDeck.DisruptionChance(zone) ?? 0));
            // Stoppers that still work while traps are negated (the win's risk under a Jinzo still up when it lands).
            _quickStopChance = Any(zone => OpponentDeck.QuickPlayStopChance(zone) ?? SetCardStopsPushChance * QuickPlayShareOfStoppers);
        }

        private Func<SearchBrain>? SearchBrains(DuelBotWrapper bot) =>
            () => new SearchBrain(this, bot.DeckName ?? "", bot.DeckHash ?? "", PlaySearchWithBrain);

        /// <summary> What one of our cards is worth to this deck where it stands, on top of the generic card values
        /// (card units: a card in hand is about 0.5-1), for scoring the MCTS's lines. Runs on search threads: card
        /// data only, no live state. Default: nothing extra.
        /// </summary>
        internal virtual double SearchCardBonus(int code, CardPlace place) => 0;

        /// <summary>
        /// What our Standby Phase does to the board before the Main Phase, for the dead-time search's boards (a revive in
        /// between would make the tree miss the real board). Deck brains apply their own (HeroFrog: Treeborn comes back while
        /// we control no spells/traps).
        /// </summary>
        internal virtual void ProjectStandby(SearchView view) { }

        /// <summary>A short stable tag for a board key (to match a decision's board with the one searched in the log).</summary>
        private static string KeyHash(string key)
        {
            uint h = 2166136261;
            foreach (char c in key)
                h = (h ^ c) * 16777619;
            return h.ToString("x8")[..6];
        }

        private static string Fingerprint(CardInfo side)
        {
            static string Ids(int[]? ids) => ids == null ? "" : string.Join(",", ids);
            static string Zones(CardArray[]? zones) => zones == null ? "" : string.Join(";", zones.Select(z => Ids(z.Cards)));
            return $"{side.LifePoints}|{Ids(side.Hand)}|{Ids(side.Grave)}|{Ids(side.Banish)}|{Zones(side.MonsterZones)}|{Zones(side.SpellZones)}|{side.Main?.Length}";
        }

        // ---------------------------------------------------------------- does Omega show our deck order?

        private int _deckProbeTurn = -1;
        private (int Turn, int First, int Last, int[] Hand)? _deckProbe;

        /// <summary> Whether Omega's field info shows our deck in order: once per turn of ours, logs what
        /// OwnSide.Main holds; at the next turn, whether the card drawn was its first or last entry. Read from the
        /// logs before relying on it (SearchView.KnownTop).
        /// </summary>
        private void ProbeDeckOrder(DuelBotWrapper bot, BotStateHeader header, FieldInfo field)
        {
            if (IsSearchTwin || header.CurrentPlayer != 0 || header.CurrentTurn == _deckProbeTurn)
                return;
            _deckProbeTurn = header.CurrentTurn;
            var main = field.OwnSide.Main ?? Array.Empty<int>();
            var hand = field.OwnSide.Hand ?? Array.Empty<int>();
            if (_deckProbe is { } last && last.Turn < header.CurrentTurn)
            {
                var drawn = hand.Where(id => id > 0).GroupBy(id => id)
                    .Where(g => g.Count() > last.Hand.Count(id => id == g.Key)).Select(g => g.Key).ToList();
                // Logged only if Omega ever names the deck's cards (it showed none: the draws are in the log's hand
                // changes).
                if (drawn.Contains(last.First) || drawn.Contains(last.Last))
                    bot.LogNote($"deck probe: the {(drawn.Contains(last.First) ? "first" : "last")} entry of Omega's deck list was drawn");
            }
            int named = main.Count(id => id > 0);
            int first = main.FirstOrDefault(), lastId = main.LastOrDefault();
            if (named > 0)
                bot.LogNote($"deck probe: Omega names {named} of {main.Length} deck cards; first {string.Join(", ", main.Take(3).Select(id => id > 0 ? CardNames.Get(id) : "?"))}, " +
                            $"last {string.Join(", ", main.TakeLast(3).Select(id => id > 0 ? CardNames.Get(id) : "?"))}");
            _deckProbe = (header.CurrentTurn, first, lastId, hand.ToArray());
        }
    }
}
