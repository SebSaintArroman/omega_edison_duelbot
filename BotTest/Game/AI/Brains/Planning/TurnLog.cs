using BotTest.Game.AI.Search;
using DuelSim.Engine;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// The turn as it really happened, for the search to replay from its start (plan "the search makes
    /// every decision", step 1): the board as the turn began (taken on the first poll that shows the new turn,
    /// before anything else is answered), then one checkpoint per prompt of ours this turn, whoever's turn it is:
    /// the prompt, the board as we saw it, and the answer we sent. Step 1 only records and logs them (to check
    /// they're complete); the replay comes next.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        /// <summary>The board as a turn began. BeforeDraw: taken before the turn player drew (the header still showed the last turn's
        /// End Phase, or no phase on turn 1); otherwise Phase = the phase it was taken in, and the draw may be in the hand already.
        /// Rejoined: the board as a bot that took over mid-turn found it; only a board built at the decision can start from it.</summary>
        internal sealed record TurnStartSnapshot(int Turn, bool BeforeDraw, int Phase, SearchView View, bool Rejoined = false);

        /// <summary>Whose turn: from the parity our main-phase prompts set (unknown on turn 1 until we get one, or it's theirs).</summary>
        private string TurnOwnerWord(int turn) => _ownTurnParity < 0 ? "whose: not known yet" : turn % 2 == _ownTurnParity ? "ours" : "theirs";

        /// <summary>One prompt of ours this turn: what it was, the board then, and the answer sent (null until it's sent).</summary>
        internal sealed class TurnCheckpoint
        {
            public required BotState State { get; init; }
            public required int Phase { get; init; }
            public required SearchView View { get; init; }
            public required int Generation { get; init; }
            public ReplayStep? Answer { get; set; }
            public IReadOnlyList<string>? ChainOptions { get; set; }
            /// <summary>At a chain window on their link: their card whose chain targets were reported, and its graveyard targets (codes).</summary>
            public int ChainCard { get; set; }
            public IReadOnlyList<int>? ChainTargets { get; init; }
            public IReadOnlyList<ChainFieldTarget>? ChainFieldTargets { get; set; }

            public ReplayCheckpoint ToReplay() => new(State, Phase, View, Answer, ChainOptions, ChainCard, ChainTargets, ChainFieldTargets);
        }

        private void RecordThreatenedSetAtChain(BotStateHeader header, int source, CardCoordinate target)
        {
            if (header.LastChainPlayer == 0 || source <= 0 || _turnStart?.Turn != header.CurrentTurn ||
                _checkpoints.LastOrDefault() is not { State: BotState.SelectChain, Answer: null } checkpoint ||
                checkpoint.Phase != header.CurrentPhase || checkpoint.ChainCard > 0 &&
                !SearchHost.Is(checkpoint.ChainCard, source))
                return;
            var known = new ChainFieldTarget(0, target.Location, target.Sequence);
            if (checkpoint.ChainFieldTargets?.Contains(known) == true)
                return;
            checkpoint.ChainCard = source;
            checkpoint.ChainFieldTargets = (checkpoint.ChainFieldTargets ?? Array.Empty<ChainFieldTarget>())
                .Where(at => (at.Location, at.Sequence) != (known.Location, known.Sequence)).Append(known).ToArray();
        }

        private TurnStartSnapshot? _turnStart;
        private TagRules.BotStrategicState? _lastLoggedStrategicState;
        private readonly ThreatenedState _threatenedState = new();
        private readonly List<TurnCheckpoint> _checkpoints = new();

        /// <summary>The wrapper's new-turn callback (IDecisionRefiner.TurnStartedAsync, from the adapter as soon as the bot exists, so
        /// turn 1 is seen too): logs the last turn's record, then takes this turn's snapshot.</summary>
        public async Task TurnStartedAsync(DuelBotWrapper bot, BotStateHeader header)
        {
            if (IsSearchTwin)
                return;
            ForgetLastDuelIfNew(bot);
            if (_trackedBot != bot || _gameField == null)
                AttachToBot(bot);
            if (_turnStart is { } last && last.Turn < header.CurrentTurn)
            {
                bot.LogNote($"turn log: turn {last.Turn} ({TurnOwnerWord(last.Turn)}): snapshot taken {SnapshotWhen(last)}, " +
                            $"{_checkpoints.Count} prompt(s) of ours recorded ({string.Join(", ", _checkpoints.GroupBy(c => c.State).Select(g => $"{g.Count()} {g.Key}"))}), " +
                            $"{_checkpoints.Count(c => c.Answer != null)} with the answer we sent");
                if (ReplayAudit)
                    AuditTurn(bot, last, _checkpoints.ToList());
            }
            var pastLinks = _turnStart is { } over && over.Turn < header.CurrentTurn && _checkpoints.Count > 0
                ? (over.Turn, Links: TurnReplay.GhostLinks(_checkpoints.Select(c => c.ToReplay()).ToList(), _checkpoints.Count)) : ((int, List<GhostLink> Links)?)null;
            bool rejoined = bot.Rejoined && _rejoinedBot != bot;
            _currentHeader = header;
            if (rejoined)
                RestoreRejoinMemory(bot, header);
            // Our hand / their hand size as last seen (the last snapshot or prompt): what this turn's draw is measured against (UndoDraw).
            var lastHand = _lastSeenOwnHand?.ToList();
            int lastTheirHand = _lastSeenTheirHand;
            _checkpoints.Clear();
            SearchView view;
            try { view = await BuildSearchViewAsync(bot); }
            catch (Exception ex)
            {
                _turnStart = null;
                bot.LogNote($"turn log: no snapshot for turn {header.CurrentTurn} ({ex.Message})");
                return;
            }
            if (pastLinks is { } past)
                _effectHistory.AddOurTurn(past.Item1, _ownTurnParity < 0 || past.Item1 % 2 == _ownTurnParity ? 0 : 1, past.Links, view);
            ObserveEffects(bot, view, header.CurrentTurn, null);
            // The first poll of a new turn still shows the last turn's End Phase (or no phase on turn 1): nothing drawn yet.
            // Turn 1 has no draw at all, so its snapshot is always a "before the draw" one.
            bool beforeDraw = header.CurrentTurn == 1 || header.CurrentPhase == 0 || (DuelPhase)header.CurrentPhase == DuelPhase.End;
            // Taken over mid-turn: whatever the phase says, the turn is underway.
            if (rejoined)
                beforeDraw = false;
            // Live Omega's first view of a turn is usually its Draw Phase, the card already drawn. The draw is
            // taken back out (the plan's late snapshot), so the rebuilt turn draws it again.
            if (!rejoined && !beforeDraw && (DuelPhase)header.CurrentPhase == DuelPhase.Draw)
            {
                bool oursNow = header.CurrentPlayer == 0;
                if (_ownTurnParity < 0)
                    _ownTurnParity = oursNow ? header.CurrentTurn % 2 : 1 - header.CurrentTurn % 2;
                (_lastSeenOwnHand, _lastSeenTheirHand) = (view.OwnHand.ToList(), view.EnemyHandCount);
                bot.LogNote($"turn log: turn {header.CurrentTurn}: snapshot in the Draw Phase; {UndoDraw(view, oursNow, lastHand, lastTheirHand)}");
                beforeDraw = true;
            }
            // Turn 1 too when it reads Draw Phase (no draw on turn 1): the opening hand is what turn 2's draw is measured against.
            if ((DuelPhase)header.CurrentPhase != DuelPhase.Draw || header.CurrentTurn == 1)
                (_lastSeenOwnHand, _lastSeenTheirHand) = (view.OwnHand.ToList(), view.EnemyHandCount);
            _turnStart = new TurnStartSnapshot(header.CurrentTurn, beforeDraw, header.CurrentPhase, view, rejoined);
            if (!rejoined)
                RecordPosition(bot, header, view, beforeDraw);
            bot.LogNote($"turn log: turn {header.CurrentTurn} ({TurnOwnerWord(header.CurrentTurn)}) starts; snapshot {SnapshotWhen(_turnStart)}: " +
                        $"our hand {view.OwnHand.Count}, field {view.OwnMonsters.Count}+{view.OwnSpells.Count}; " +
                        $"their hand {view.EnemyHandCount}, field {view.EnemyMonsters.Count}+{view.EnemySpells.Count}; LP {view.LifePoints[0]} / {view.LifePoints[1]}");
            // How Omega words a card moving (added to a hand, returned to a deck), to read it later (2026-12-10).
            foreach (var (ours, text) in await bot.NewDuelLogLinesAsync())
                bot.LogNote($"omega's duel log line ({(ours ? "bot" : "them")}): " + System.Text.RegularExpressions.Regex.Replace(text, @"\{(\d+)\}",
                    m => CardNames.Get(int.Parse(m.Groups[1].Value))));
        }

        // What Omega says about each face-up card beyond its stats, logged when it changes ("card facts"): the extra effect texts players see,
        // why it is where it is, what caused that, what it negates and targets.
        private readonly Dictionary<(int, int, int), string> _loggedCardFacts = new();

        private async Task LogCardFactsAsync(DuelBotWrapper bot)
        {
            if (bot.DuelLog == null)
                return;
            static string At(CardCoordinate c) => $"{c.Controller}/{c.Location}/{c.Sequence}";
            static string All(CardCoordinate[]? cs) => string.Join(" ", (cs ?? Array.Empty<CardCoordinate>()).Select(At));
            var seen = new HashSet<(int, int, int)>();
            foreach (bool own in new[] { true, false })
                foreach (var zone in new[] { CardLocation.MonsterZone, CardLocation.SpellZone })
                    foreach (var card in await CurrentField.GetBotCardsInZone(zone, own))
                    {
                        if (card.ID <= 0 || !card.IsFaceup())
                            continue;
                        var key = (own ? 0 : 1, (int)zone, (int)card.CurrentCoordinates.Sequence);
                        seen.Add(key);
                        string facts = $"{OmegaBotWrapper.Logging.CardNames.Get(card.ID)} at {At(card.CurrentCoordinates)}: texts [{string.Join(" | ", card.AdditionalTexts ?? Array.Empty<string>())}], " +
                                       $"descs [{string.Join(" ", card.AdditionalDescs ?? Array.Empty<int>())}], reason 0x{card.Reason:x} by {At(card.ReasonCard)}, status 0x{card.Status:x} public 0x{card.PublicStatus:x}, " +
                                       $"negator {At(card.Negator)}, negating {At(card.Negating)}, equips {All(card.EquipCards)}, targets own [{All(card.OwnTargets)}] chain [{All(card.ChainOnlyOwnTargets)}] " +
                                       $"of it [{All(card.TargetCards)}] now [{All(card.CurrentChainTargets)}], special {card.IsSpecialSummoned}";
                        if (_loggedCardFacts.TryGetValue(key, out var had) && had == facts)
                            continue;
                        _loggedCardFacts[key] = facts;
                        bot.LogNote($"card facts: {facts}");
                    }
            foreach (var gone in _loggedCardFacts.Keys.Where(k => !seen.Contains(k)).ToList())
                _loggedCardFacts.Remove(gone);
        }

        // Both players' lasting effects over the whole duel, and how many of this turn's answers it has already read.
        private readonly EffectHistory _effectHistory = new();

        /// <summary>Their monster whose effect is on the chain: the one with reported targets, else the only one that fits the moment.</summary>
        private async Task NoteTheirMonsterEffectAsync(SearchView view, int turn)
        {
            var monsters = (await GetEnemyMonsterCardsAsync()).Where(c => c.ID > 0 && c.IsFaceup()).ToList();
            var aiming = monsters.Where(c => (c.CurrentChainTargets?.Length ?? 0) > 0).ToList();
            var (fits, _) = aiming.Count > 0 ? (aiming, "") : await ActivatedNowAsync();
            fits = fits.Where(c => c.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone).ToList();
            int At(CardCoordinate t)
            {
                bool own = t.Controller == 0;
                var side = t.Location == (byte)CardLocation.MonsterZone ? own ? view.OwnMonsters : view.EnemyMonsters
                    : t.Location == (byte)CardLocation.SpellZone ? own ? view.OwnSpells : view.EnemySpells : new List<ViewCard>();
                return side.FirstOrDefault(c => c.Sequence == t.Sequence)?.Code ?? 0;
            }
            // Several fit the moment: each is an alternative.
            foreach (var card in fits)
                _effectHistory.TheirMonsterEffect(card.ID, card.CurrentCoordinates.Sequence,
                    (card.CurrentChainTargets ?? Array.Empty<CardCoordinate>()).Select(At).Where(id => id > 0).ToList(), turn,
                    _ownTurnParity < 0 ? 1 : turn % 2 == _ownTurnParity ? 0 : 1, fits.Count);
        }

        private void ObserveEffects(DuelBotWrapper bot, SearchView view, int turn, BotState? state)
        {
            try
            {
                int turnPlayer = _ownTurnParity < 0 ? (IsOwnTurn(_currentHeader) ? 0 : 1) : turn % 2 == _ownTurnParity ? 0 : 1;
                // What we activated since the last look: the answer to the last prompt.
                var ours = _checkpoints.Count > 0 && _checkpoints[^1].Answer is { Key: var key } &&
                           (key.StartsWith("chain:", StringComparison.Ordinal) || key.StartsWith($"{(int)MainAction.Activate}:", StringComparison.Ordinal))
                    ? new[] { SearchActions.KeyCardId(key) } : Array.Empty<int>();
                _effectHistory.Observe(view, turn, turnPlayer, state, ours, _currentHeader.CurrentPhase);
                view.History.Clear();
                view.History.AddRange(_effectHistory.Entries);
            }
            catch (Exception ex) { _effectHistory.Notes.Add($"lasting effects not read: {ex.Message}"); }
            foreach (string note in _effectHistory.Notes)
                bot.LogNote($"search: {note}");
            _effectHistory.Notes.Clear();
        }

        /// <summary>The rules engine on the board as it is, earlier lasting effects included: can we Special Summon at all? (Only asked
        /// while an earlier effect could be stopping it; the search's own lines have the engine itself.)</summary>
        private (int Generation, bool Blocked) _specialSummonsBlocked = (-1, false);
        // Their monsters (official ids) that stop our Special Summons, by their own effect or one tied to them.
        private IReadOnlySet<int> _lockHosts = new HashSet<int>();
        private int _lockHostsGeneration = -1;
        internal IReadOnlySet<int> LockHosts { get => _lockHosts; set => _lockHosts = value; }

        /// <summary>Their monster that stops our Special Summons, by its own effect or one tied to it.</summary>
        protected bool StopsOurSpecialSummons(int id) => id > 0 &&
            (BoardEvaluator.TextStopsSpecialSummons(id) || _lockHosts.Contains(SearchHost.CanonicalId(id) is > 0 and var official ? official : id));

        /// <summary>Which of their monsters stop our Special Summons: the engine's own list of the effects on us, and whose they are.</summary>
        private async Task UpdateLockHostsAsync()
        {
            if (_trackedBot is not { } bot || _lockHostsGeneration == bot.FieldGeneration)
                return;
            _lockHostsGeneration = bot.FieldGeneration;
            var hosts = new HashSet<int>();
            try
            {
                var view = await BuildSearchViewAsync(bot);
                var up = view.EnemyMonsters.Where(m => m.Code > 0 && (m.Position & 0x5) != 0).ToList();
                // Nothing of theirs could: no lock in a text, nothing given by a material.
                if (up.Count > 0 && (_effectHistory.Entries.Any(e => e is { Material: true, Player: 1 }) || up.Any(m => BoardEvaluator.TextStopsSpecialSummons(m.Code))))
                {
                    using var engine = new PuzzleEngine(SearchHost.Cards, SearchHost.Scripts, 1);
                    using var host = engine.Load(view.Determinize(new Random(1)).ToLua(DuelHost.PuzzleFlags), out _);
                    if (host != null && !host.LuaCheck("assert(Duel.IsPlayerCanSpecialSummon(0))"))
                        foreach (var m in up)
                            if (host.LuaCheck($"local tc=Duel.GetFieldCard(1,LOCATION_MZONE,{m.Sequence}) local yes=false " +
                                              "for _,te in ipairs({Duel.GetPlayerEffect(0,EFFECT_CANNOT_SPECIAL_SUMMON)}) do if te:GetHandler()==tc then yes=true end end assert(tc and yes)"))
                                hosts.Add(SearchHost.CanonicalId(m.Code) is > 0 and var id ? id : m.Code);
                }
                foreach (int id in hosts.Except(_lockHosts))
                    bot.LogNote($"deck brain: {OmegaBotWrapper.Logging.CardNames.Get(id)} stops our Special Summons: a big threat");
            }
            catch (Exception ex) { bot.LogNote($"deck brain: what stops our Special Summons wasn't worked out ({ex.Message})"); }
            _lockHosts = hosts;
        }

        protected async Task<bool> SpecialSummonsBlockedAsync()
        {
            if (IsSearchTwin || !SearchHost.Available || _effectHistory.Entries.All(e => !e.Material) || _trackedBot is not { } bot)
                return false;
            if (_specialSummonsBlocked.Generation == bot.FieldGeneration)
                return _specialSummonsBlocked.Blocked;
            try
            {
                var view = await BuildSearchViewAsync(bot);
                using var engine = new PuzzleEngine(SearchHost.Cards, SearchHost.Scripts, 1);
                using var host = engine.Load(view.Determinize(new Random(1)).ToLua(DuelHost.PuzzleFlags), out _);
                bool blocked = host != null && !host.LuaCheck("assert(Duel.IsPlayerCanSpecialSummon(0))");
                if (blocked)
                    bot.LogNote("deck brain: the rules engine says we can't Special Summon (an earlier effect)");
                _specialSummonsBlocked = (bot.FieldGeneration, blocked);
                return blocked;
            }
            catch { return false; }
        }

        /// <summary>
        /// A Draw Phase snapshot made into one from before the draw: their hand one card smaller on their turn; on ours, the card our hand
        /// gained since our last prompt (else the newest hand card) back into our deck, where the replay finds it as the turn's draw.
        /// </summary>
        private static string UndoDraw(SearchView view, bool ours, List<int>? lastHand, int lastTheirHand)
        {
            // Omega's first view of the Draw Phase can come before the draw itself: only a hand that grew since we
            // last saw it has drawn.
            if (!ours)
            {
                if (lastTheirHand >= 0 && view.EnemyHandCount <= lastTheirHand)
                    return "their hand hasn't grown since we last saw it: not drawn yet";
                view.EnemyHandCount = Math.Max(0, view.EnemyHandCount - 1);
                return "their draw taken back (their hand one smaller)";
            }
            if (view.OwnHand.Count == 0)
                return "our hand is empty: nothing to take back";
            int drawn = view.OwnHand[^1];
            if (lastHand != null)
            {
                var left = lastHand.ToList();
                var gained = view.OwnHand.Where(id => !left.Remove(id)).ToList();
                if (gained.Count == 0)
                    return "our hand hasn't grown since we last saw it: not drawn yet";
                // No larger, and no single card to call the draw: not drawn yet.
                if (gained.Count != 1 && view.OwnHand.Count <= lastHand.Count)
                    return $"our hand isn't larger than when we last saw it ({view.OwnHand.Count} cards): not drawn yet";
                if (gained.Count == 1)
                    drawn = gained[0];
            }
            view.OwnHand.Remove(drawn);
            view.OwnDeck.Add(drawn);
            return $"our draw ({OmegaBotWrapper.Logging.CardNames.Get(drawn)}) taken back into the deck";
        }

        /// <summary>
        /// At every prompt of ours, before anything answers it (the wrapper's PromptArrived: the brain, a
        /// plan's step, a replay alike): a checkpoint, once per prompt (the wrapper's field generation; a prompt
        /// still unanswered isn't recorded twice).
        /// </summary>
        public async Task PromptArrivedAsync(DuelBotWrapper bot, BotStateHeader header, BotState state)
        {
            if (!IsSearchTwin)
            {
                // Before the board is read: the background search would slow the reads.
                HoldWaitingSearch(bot);
                if (_trackedBot != bot || _gameField == null)
                    AttachToBot(bot);
                (int Threats, int Answers)? coverage = null;
                try { coverage = await AssessStrategicStateAsync(bot, state == BotState.SelectIdleCmd && IsOwnTurn(header)); }
                catch (Exception ex) { bot.LogNote($"strategic state assessment failed: {ex.Message}"); }
                var strategicState = StrategicState;
                string detail = (coverage is { } counts ? $" ({counts.Answers}/{counts.Threats} threats covered)" : "") +
                                (_lastStanding != null ? $" ({_lastStanding})" : "");
                bot.LogNote($"strategic state: {TagRules.DescribeStrategicState(strategicState, _lastLoggedStrategicState)} at {state}{detail}");
                _lastLoggedStrategicState = strategicState;
                ApplyStateTuning();

                try { await LogCardFactsAsync(bot); }
                catch { /* a log only */ }
                try { await TrackTemporaryMonstersAsync(); }
                catch { /* tracking is best effort */ }
                try { await TrackTheirAttackersAsync(header); }
                catch { /* tracking is best effort */ }
                try { await TrackLylasAsync(header.CurrentTurn); }
                catch { /* tracking is best effort */ }
                try { await TrackTheirNormalSummonAsync(bot, header); }
                catch { /* tracking is best effort */ }
                try { await TrackMain2SummonsAsync(header); }
                catch { /* tracking is best effort */ }
                try { await TrackFutureFusionsAsync(header); }
                catch { /* tracking is best effort */ }
            }
            if (IsSearchTwin || _turnStart is not { } start || start.Turn != header.CurrentTurn)
                return;
            int generation = bot.FieldGeneration;
            if (_checkpoints.Count > 0 && (_checkpoints[^1].Generation == generation || _checkpoints[^1].Answer == null && _checkpoints[^1].State == state))
                return;
            _currentHeader = header;
            SearchView view;
            try { view = await BuildSearchViewAsync(bot); }
            catch { return; }
            if (state == BotState.SelectChain && header.LastChainPlayer == 1)
                try { await NoteTheirMonsterEffectAsync(view, header.CurrentTurn); }
                catch { /* best effort */ }
            ObserveEffects(bot, view, header.CurrentTurn, state);
            var (chainCard, chainTargets, fieldTargets) = (0, (IReadOnlyList<int>?)null, (IReadOnlyList<ChainFieldTarget>?)null);
            try
            {
                if (state == BotState.SelectChain && header.LastChainPlayer == 1)
                    (chainCard, chainTargets, fieldTargets) = await TheirChainLinkAsync(view, bot);
            }
            catch { /* best effort: the checkpoint matches on the board alone */ }
            // Omega's duel log names the link outright, targets or none: it stands over what the card reads suggest.
            if (state == BotState.SelectChain && header.LastChainPlayer == 1 &&
                await bot.OpenChainFromLogAsync() is { Count: > 0 } chain && chain[^1] is { Bot: false, Card: > 0 } link)
            {
                bot.LogNote("omega's duel log: chain " + string.Join(" -> ", chain.Select(l => $"{(l.Bot ? "our" : "their")} {CardNames.Get(l.Card)}" +
                    (l.Targets.Count > 0 ? $" (targets {string.Join(", ", l.Targets.Select(t => t.Card > 0 ? CardNames.Get(t.Card) : "a face-down card"))})" : ""))) +
                    (chainCard == 0 ? "; the card reads named none" : Same(chainCard, link.Card) ? "" : $"; the card reads named {CardNames.Get(chainCard)}"));
                var inGrave = link.Targets.Where(t => !t.Bot && t.Card > 0)
                    .Select(t => view.EnemyGrave.FirstOrDefault(code => Same(code, t.Card))).Where(code => code > 0).ToList();
                if (chainCard == 0 || !Same(chainCard, link.Card))
                    (chainCard, chainTargets, fieldTargets) = (link.Card, inGrave.Count > 0 ? inGrave : null, null);
                else if (chainTargets is not { Count: > 0 } && inGrave.Count > 0)
                    chainTargets = inGrave;

                static bool Same(int a, int b) => Search.SearchHost.Is(a, b) || Search.SearchHost.Is(b, a);
            }
            _checkpoints.Add(new TurnCheckpoint { State = state, Phase = header.CurrentPhase, View = view, Generation = generation,
                ChainCard = chainCard, ChainTargets = chainTargets, ChainFieldTargets = fieldTargets });
            (_lastSeenOwnHand, _lastSeenTheirHand) = (view.OwnHand.ToList(), view.EnemyHandCount);
        }

        /// <summary>
        /// Their link with reported targets. Field targets use side and zone so duplicate cards and unidentified sets are distinct.
        /// </summary>
        private async Task<(int Card, IReadOnlyList<int>? Targets, IReadOnlyList<ChainFieldTarget>? FieldTargets)> TheirChainLinkAsync(SearchView view, DuelBotWrapper bot)
        {
            var grave = view.EnemyGrave;
            var theirs = (await GetEnemyMonsterCardsAsync()).Concat(await GetEnemySpellCardsAsync()).Where(card => card.ID > 0).ToList();
            foreach (var card in theirs)
            {
                var targets = (card.CurrentChainTargets ?? Array.Empty<CardCoordinate>())
                    // Their graveyard: a target marked ours counts as ours only when our graveyard has that slot.
                    .Where(t => t.Location == (byte)CardLocation.Grave && t.Sequence < grave.Count &&
                                !(t.Controller == 0 && t.Sequence < view.OwnGrave.Count))
                    .Select(t => grave[t.Sequence]).Where(code => code > 0).ToList();
                var field = FieldTargets(card.CurrentChainTargets);
                if (targets.Count > 0 || field.Length > 0)
                    return (card.ID, targets, field);
            }
            // A live field read can report the targeting link on the threatened card instead of on the link itself.
            var ours = (await GetBotMonsterCardsAsync()).Concat(await CurrentField.GetCardsInSpellZone()).ToList();
            var targeted = theirs.Select(card => (Card: card, Targets: ours.Where(own =>
                (own.ChainOnlyOwnTargets ?? Array.Empty<CardCoordinate>()).Any(by => by.Controller == 1 &&
                    by.Location == card.CurrentCoordinates.Location && by.Sequence == card.CurrentCoordinates.Sequence))
                .Select(own => own.CurrentCoordinates).ToArray())).Where(link => link.Targets.Length > 0).ToList();
            if (targeted.Count == 1)
                return (targeted[0].Card.ID, null, FieldTargets(targeted[0].Targets));

            // Omega can also expose the targets through the active card's public target list.
            if (theirs.Any(card => card.TargetCards is { Length: > 0 }))
            {
                var active = (await ActivatedNowAsync()).Cards;
                if (active.Count == 1)
                {
                    var field = FieldTargets(active[0].TargetCards);
                    if (field.Length > 0)
                        return (active[0].ID, null, field);
                }
            }
            // Nothing on their card: the graveyard cards' own "targeted by" lists, with the card they just
            // activated as the link.
            if ((await TheirGraveTargetsAsync(bot)) is { Count: > 0 } marked)
            {
                var (activated, _) = await ActivatedNowAsync();
                if (activated.FirstOrDefault(card => card.ID > 0) is { ID: > 0 } link)
                    return (link.ID, marked.Where(i => i < grave.Count).Select(i => grave[i]).Where(code => code > 0).ToList(), null);
            }
            return (0, null, null);

            // The reported side; the other only when that zone is empty.
            ChainFieldTarget[] FieldTargets(CardCoordinate[]? coordinates)
            {
                bool Occupied(int controller, CardCoordinate t) => (t.Location == (byte)CardLocation.MonsterZone
                    ? controller == 0 ? view.OwnMonsters : view.EnemyMonsters
                    : controller == 0 ? view.OwnSpells : view.EnemySpells).Any(c => c.Sequence == t.Sequence);
                return (coordinates ?? Array.Empty<CardCoordinate>())
                    .Where(t => t.Controller < 2 && t.Location is (byte)CardLocation.MonsterZone or (byte)CardLocation.SpellZone)
                    .Select(t => (At: t, Side: (int)t.Controller))
                    .Where(t => Occupied(t.Side, t.At) || Occupied(1 - t.Side, t.At))
                    .Select(t => new ChainFieldTarget(Occupied(t.Side, t.At) ? t.Side : 1 - t.Side, t.At.Location, t.At.Sequence))
                    .Distinct().ToArray();
            }
        }

        private async Task<(int Threats, int Answers)> AssessStrategicStateAsync(DuelBotWrapper bot, bool canSetPrison = false)
        {
            var field = await CurrentField.GetBotField();
            var own = field.OwnSide;
            var hand = own.Hand ?? Array.Empty<int>();
            var monsters = await CurrentField.GetBotCardsInZone(CardLocation.MonsterZone, true);
            var spells = await CurrentField.GetBotCardsInZone(CardLocation.SpellZone, true);
            var enemy = await CurrentField.GetBotCardsInZone(CardLocation.MonsterZone, false);
            var seen = hand.Concat(own.Grave ?? Array.Empty<int>()).Concat(own.Banish ?? Array.Empty<int>())
                .Concat(monsters.Concat(spells).Where(card => card.Owner == 0).Select(card => card.ID));
            // The search twin (a line's position) skips the deck read; it has no Bottomless history of its own either (a fresh tracker).
            var deck = !IsSearchTwin && SearchHost.Available && enemy.Count > 0 ? RemainingOwnDeck(bot, seen) : new List<int>();
            StrategicCard Convert(DynamicCard card) => new(card.ID, card.CurrentCoordinates.Sequence,
                card.Attack, card.Defense, card.IsFaceup(), card.IsAttack(), card.IsDisabled());
            var tracker = IsSearchTwin ? new ThreatenedState() : _threatenedState;
            var result = tracker.Evaluate(deck, hand, monsters.Select(Convert).ToArray(),
                spells.Select(Convert).ToArray(), enemy.Select(Convert).ToArray(),
                field.EnemySide.Hand?.Length ?? 0, own.LifePoints, field.EnemySide.LifePoints, await StandingAsync(bot), canSetPrison);
            _assessedStrategicState = result.State;
            return (result.Threats.Count, result.Answers);
        }

        /// <summary>The search twin's standing at its line's position (SearchBrain.Attach sets it), by the search's evaluator. Null: Base.</summary>
        internal Func<TagRules.BotStrategicState>? SearchStanding { get; set; }

        // The last live standing's numbers, for the strategic state log line.
        private string? _lastStanding;

        /// <summary> Our LP / card advantage standing now (StandingState): both sides' whole card advantage scores
        /// as the search counts them. Live: from the decision's view with the search's own evaluator; the search
        /// twin: its line's position (SearchStanding). Base when it can't be worked out.
        /// </summary>
        private async Task<TagRules.BotStrategicState> StandingAsync(DuelBotWrapper bot)
        {
            if (IsSearchTwin)
                return SearchStanding?.Invoke() ?? TagRules.BotStrategicState.Base;
            _lastStanding = null;
            if (!SearchHost.Available)
                return TagRules.BotStrategicState.Base;
            try
            {
                var view = await BuildSearchViewAsync(bot);
                var (ours, theirs) = ViewSummaries(view);
                // Standing uses card advantage alone, so it only needs target values and graveyard setup.
                var evaluator = new BoardEvaluator(new CardValues(view.OwnGrave, view.EnemyGrave), SearchCardBonus, view, SearchGraveSetup);
                var (our, their) = evaluator.CardAdvantageScores(ours, theirs);
                _lastStanding = StandingState.Describe(ours.LifePoints, our, their);
                return StandingState.Assess(ours.LifePoints, our, their);
            }
            catch (Exception ex)
            {
                _lastStanding = $"standing not worked out: {ex.Message}";
                return TagRules.BotStrategicState.Base;
            }
        }

        /// <summary>Both sides of the decision's view as the evaluator reads a search position (DuelHost.Summary): their unknown hand
        /// cards as 0 (worth one card each), their unknown set cards as 0.</summary>
        private static (SideSummary Ours, SideSummary Theirs) ViewSummaries(SearchView view)
        {
            static List<(int Code, int Attack, int Defense, bool FaceUp, bool AttackPosition, int Level, int Type, bool Negated)> Monsters(
                IEnumerable<ViewCard> cards) =>
                cards.Select(c =>
                {
                    var info = c.Code > 0 ? SearchHost.Cards.Get(c.Code) : null;
                    return (c.Code, c.Attack >= 0 ? c.Attack : info?.Attack ?? 0, c.Defense >= 0 ? c.Defense : 0,
                        (c.Position & 0x5) != 0, (c.Position & 0x3) != 0, info?.Level ?? 0, info?.Type ?? 0x1, false);
                }).ToList();
            static List<(int Code, bool FaceUp)> Spells(IEnumerable<ViewCard> cards) =>
                cards.Select(c => (c.Code, (c.Position & 0x5) != 0)).ToList();
            var ourSpells = Spells(view.OwnSpells);
            var theirSpells = Spells(view.EnemySpells);
            var theirHand = view.EnemyKnownHand.Take(view.EnemyHandCount).ToList();
            while (theirHand.Count < view.EnemyHandCount)
                theirHand.Add(0);
            var ours = new SideSummary(view.LifePoints[0], Monsters(view.OwnMonsters), ourSpells.Count(s => !s.FaceUp), ourSpells.Count(s => s.FaceUp),
                view.OwnHand.Count, view.OwnDeck.Count, view.OwnDeck.ToList(), view.OwnGrave.Count, view.OwnExtra.Count, ourSpells,
                view.OwnHand.ToList(), view.OwnGrave.ToList())
            {
                // As DuelHost.Summary: the Extra Deck only matters for a live Vayu pair.
                ExtraCodes = view.OwnGrave.Any(code => SearchHost.Is(code, BlackwingVayuTheEmblemOfHonor)) ? view.OwnExtra.ToArray() : Array.Empty<int>(),
            };
            var theirs = new SideSummary(view.LifePoints[1], Monsters(view.EnemyMonsters), theirSpells.Count(s => !s.FaceUp), theirSpells.Count(s => s.FaceUp),
                view.EnemyHandCount, 0, new List<int>(), view.EnemyGrave.Count, view.EnemyExtraCount, theirSpells,
                theirHand, view.EnemyGrave.ToList());
            return (ours, theirs);
        }

        // ------------------------------------------------------------------ temporary monsters

        // Sirocco the Dawn activated this turn (its target pick still to come), and its target: our monster zone that alone may attack.
        private int _siroccoPending = -1;
        private (int Turn, int Zone) _siroccoTarget = (-1, -1);
        // Our monster zones holding a Jinzo revived by Jinzo - Returner (destroyed in our next End Phase by Returner's effect).
        private readonly HashSet<int> _returnerJinzoZones = new();
        // Returner was just used: our Jinzo zones before it resolved (the new one is Returner's).
        private HashSet<int>? _jinzoZonesBeforeReturner;

        // Our monster zones holding a monster summoned with its effects negated while it stays face-up (Vayu's graveyard effect's synchro,
        // Shura's summon from the deck), by card.
        private readonly Dictionary<int, int> _negatedSummonZones = new();
        // Vayu's graveyard effect / Shura's summon was just used: our face-up monsters (zone -> card) before it resolved (the new one is negated).
        private Dictionary<int, int>? _monstersBeforeNegatedSummon;

        /// <summary>A monster of ours summoned with its effects negated (Vayu's synchro, Shura's summon from the deck): the rebuilt position
        /// re-applies the negation (a negated Vayu can be Synchro Material).</summary>
        protected bool IsSummonNegated(DynamicCard card) =>
            card.CurrentCoordinates.Controller == 0 && card.IsFaceup() &&
            _negatedSummonZones.TryGetValue(card.CurrentCoordinates.Sequence, out int code) && card.ID == code;

        // Our monster zones holding a Plaguespreader Zombie its own graveyard effect revived (banished when it leaves the field), by card.
        private readonly Dictionary<int, int> _banishOnLeaveZones = new();
        // Plaguespreader's graveyard effect was just used: our face-up monsters (zone -> card) before it resolved (the new one is it).
        private Dictionary<int, int>? _monstersBeforePlagueRevive;

        /// <summary>Banished when it leaves the field (the rebuilt position re-applies it): a Plaguespreader Zombie of ours its own effect
        /// revived, and a Battle Fader on either side that was Special Summoned (by its own effect, as far as these decks go).</summary>
        protected bool IsBanishOnLeave(DynamicCard card) =>
            card.IsFaceup() && (card.IsSpecialSummoned && card.IsCode(CardId.BattleFader) ||
                card.CurrentCoordinates.Controller == 0 &&
                _banishOnLeaveZones.TryGetValue(card.CurrentCoordinates.Sequence, out int code) && card.ID == code);

        /// <summary>A Jinzo our Jinzo - Returner revived: it dies in our next End Phase whatever happens (a temporary monster).</summary>
        protected bool IsReturnerJinzo(DynamicCard card) =>
            card.CurrentCoordinates.Controller == 0 && card.IsCode(Jinzo) && _returnerJinzoZones.Contains(card.CurrentCoordinates.Sequence);

        /// <summary> A monster of ours that leaves soon whatever we do: Returner's Jinzo, and the monster our
        /// face-up Darius revived (its card target: back to the deck when Darius leaves). Counted as expendable.
        /// </summary>
        protected bool IsTemporaryMonster(DynamicCard card) =>
            IsReturnerJinzo(card) ||
            // Theirs, borrowed until the End Phase (Brain Control, Change of Heart, Mind Control): expendable.
            card.CurrentCoordinates.Controller == 0 && card.Owner == 1 && _activations.Cards.Overlaps(TemporaryControlIds) ||
            _ownMonsters.Any(darius => darius.IsCode(CardId.GladiatorBeastDarius) && darius.IsFaceup() &&
                                       (darius.TargetCards ?? Array.Empty<CardCoordinate>()).Any(t => t.Location == (byte)CardLocation.MonsterZone &&
                                           t.Controller == 0 && t.Sequence == card.CurrentCoordinates.Sequence));

        // Our hand and their hand size as last seen (a snapshot or a prompt of ours; -1 / null: not yet): UndoDraw's evidence of a draw.
        private List<int>? _lastSeenOwnHand;
        private int _lastSeenTheirHand = -1;

        // Face-up Lylas (controller, zone): in attack position at the last prompt, and the real turn whose End Phase ends her position lock
        // (0: none). Her effect turns her to defence, then "this card cannot change its battle position until the end of your next turn".
        private readonly Dictionary<(int Controller, int Zone), (bool Attack, int LockEnds)> _lylas = new();
        private static readonly int[] LylaIds = { LylaLightswornSorceress, LylaLightswornSorceressPreErrata }; // official, pre-errata

        /// <summary>At each prompt: a Lyla gone from attack to defence used her effect (locked until the end of her controller's next turn).</summary>
        private async Task TrackLylasAsync(int turn)
        {
            var seen = new HashSet<(int, int)>();
            var cards = (await GetBotMonsterCardsAsync(onlyFaceUp: true)).Concat(await GetEnemyMonsterCardsAsync(onlyFaceUp: true));
            foreach (var card in cards.Where(c => c.IsFaceup() && c.IsCode(LylaIds)))
            {
                var key = ((int)card.CurrentCoordinates.Controller, (int)card.CurrentCoordinates.Sequence);
                seen.Add(key);
                bool attack = card.IsAttack();
                int lockEnds = 0;
                if (_lylas.TryGetValue(key, out var was))
                {
                    lockEnds = was.Attack && !attack ? turn + 2 : was.LockEnds;
                    if (lockEnds > 0 && turn > lockEnds)
                        lockEnds = 0;
                }
                _lylas[key] = (attack, lockEnds);
            }
            foreach (var gone in _lylas.Keys.Where(k => !seen.Contains(k)).ToList())
                _lylas.Remove(gone);
        }

        // Our monsters at the last prompt (by card), and those that turned up in this turn's Main Phase 2 (SearchView.Main2Summoned).
        private List<int>? _ownMonsterCodes;
        private (int Turn, List<int> Codes) _main2Summons = (-1, new List<int>());

        /// <summary>At each prompt of our turn: a monster of ours that turned up since the last prompt, in Main Phase 2, is a Main Phase 2 summon.</summary>
        private async Task TrackMain2SummonsAsync(BotStateHeader header)
        {
            if (!IsOwnTurn(header))
            {
                _ownMonsterCodes = null;
                return;
            }
            var now = (await GetBotMonsterCardsAsync(onlyFaceUp: true)).Where(c => c.ID > 0).Select(c => c.ID).ToList();
            if (_main2Summons.Turn != header.CurrentTurn)
                _main2Summons = (header.CurrentTurn, new List<int>());
            // (The duel's first turn counts too: no battle possible)
            if (((DuelPhase)header.CurrentPhase == DuelPhase.Main2 || header.CurrentTurn == 1 && (DuelPhase)header.CurrentPhase == DuelPhase.Main1) &&
                _ownMonsterCodes != null)
            {
                var before = _ownMonsterCodes.ToList();
                _main2Summons.Codes.AddRange(now.Where(c => !before.Remove(c)));
            }
            _ownMonsterCodes = now;
        }

        /// <summary>The real turn whose End Phase ends this monster's position lock (Lyla's), or 0.</summary>
        protected int PositionLockEnds(DynamicCard card) =>
            _lylas.TryGetValue(((int)card.CurrentCoordinates.Controller, (int)card.CurrentCoordinates.Sequence), out var l) && card.IsCode(LylaIds) ? l.LockEnds : 0;

        /// <summary>At each prompt: Returner's Jinzo found after Returner was used, and zones no longer holding a Jinzo forgotten.</summary>
        private async Task TrackTemporaryMonstersAsync()
        {
            // Vayu's synchro / Shura's summon: found after the effect resolved, forgotten once a different card is in its zone.
            if (_negatedSummonZones.Count > 0 || _monstersBeforeNegatedSummon != null)
            {
                var faceUp = (await GetBotMonsterCardsAsync(onlyFaceUp: true)).Where(m => m.ID > 0)
                    .ToDictionary(m => (int)m.CurrentCoordinates.Sequence, m => m.ID);
                foreach (var zone in _negatedSummonZones.Keys.ToList())
                    if (!faceUp.TryGetValue(zone, out int code) || code != _negatedSummonZones[zone])
                        _negatedSummonZones.Remove(zone);
                if (_monstersBeforeNegatedSummon is { } beforeSummon &&
                    faceUp.Where(kv => !beforeSummon.TryGetValue(kv.Key, out int was) || was != kv.Value).ToList() is { Count: > 0 } summoned)
                {
                    foreach (var kv in summoned)
                        _negatedSummonZones[kv.Key] = kv.Value;
                    _monstersBeforeNegatedSummon = null;
                }
            }
            // Plaguespreader revived by its own effect: found after the effect resolved (the Plaguespreader that turned up), forgotten
            // once its zone holds anything else.
            if (_banishOnLeaveZones.Count > 0 || _monstersBeforePlagueRevive != null)
            {
                var faceUp = (await GetBotMonsterCardsAsync(onlyFaceUp: true)).Where(m => m.ID > 0)
                    .ToDictionary(m => (int)m.CurrentCoordinates.Sequence, m => m.ID);
                foreach (var zone in _banishOnLeaveZones.Keys.ToList())
                    if (!faceUp.TryGetValue(zone, out int code) || code != _banishOnLeaveZones[zone])
                        _banishOnLeaveZones.Remove(zone);
                if (_monstersBeforePlagueRevive is { } beforeRevive &&
                    faceUp.Where(kv => (!beforeRevive.TryGetValue(kv.Key, out int was) || was != kv.Value) && SearchHost.Is(kv.Value, PlaguespreaderZombie))
                        .ToList() is { Count: > 0 } plagueRevived)
                {
                    foreach (var kv in plagueRevived)
                        _banishOnLeaveZones[kv.Key] = kv.Value;
                    _monstersBeforePlagueRevive = null;
                }
            }
            if (_returnerJinzoZones.Count == 0 && _jinzoZonesBeforeReturner == null)
                return;
            var jinzos = (await GetBotMonsterCardsAsync(onlyFaceUp: true)).Where(m => m.IsCode(Jinzo)).Select(m => (int)m.CurrentCoordinates.Sequence).ToHashSet();
            _returnerJinzoZones.IntersectWith(jinzos);
            if (_jinzoZonesBeforeReturner is { } before && jinzos.Except(before).ToList() is { Count: > 0 } revived)
            {
                _returnerJinzoZones.UnionWith(revived);
                _jinzoZonesBeforeReturner = null;
            }
        }

        /// <summary>The answer we sent at the current prompt (from ResponseSent): onto its checkpoint.</summary>
        private void RecordCheckpointAnswer(BotState state, object? data, byte[] response, ReplayStep? step)
        {
            // Jinzo - Returner used: the Jinzo that turns up next is its temporary one.
            if (!IsSearchTwin && step != null && step.Key.Contains(JinzoReturner.ToString()) &&
                !step.Key.StartsWith("pick:"))
                _jinzoZonesBeforeReturner = _ownMonsters.Where(m => m.IsCode(Jinzo) && m.IsFaceup()).Select(m => (int)m.CurrentCoordinates.Sequence).ToHashSet();
            // Vayu's graveyard effect used: the monster that turns up next is its negated synchro.
            // (Its activation from the graveyard only, as Plaguespreader's below: a position change or set of a Vayu on the field isn't it.
            // 2026-12-01: a flipped Vayu was marked negated, and the search let it be Synchro Material.)
            if (!IsSearchTwin && step is { } vayuStep && vayuStep.Key.Contains(BlackwingVayuTheEmblemOfHonor.ToString()) &&
                !vayuStep.Key.StartsWith("pick:") && vayuStep.Key.Contains("@0.16."))
                _monstersBeforeNegatedSummon = _ownMonsters.Where(m => m.ID > 0 && m.IsFaceup())
                    .ToDictionary(m => (int)m.CurrentCoordinates.Sequence, m => m.ID);
            // Plaguespreader Zombie's graveyard effect used (its revive, banished when it leaves the field): the Plaguespreader that turns up next.
            if (!IsSearchTwin && step is { } plagueStep && !plagueStep.Key.StartsWith("pick:") &&
                SearchActions.KeyCardId(plagueStep.Key) is var plagueId && SearchHost.Is(plagueId, PlaguespreaderZombie) && plagueStep.Key.Contains("@0.16."))
                _monstersBeforePlagueRevive = _ownMonsters.Where(m => m.ID > 0 && m.IsFaceup())
                    .ToDictionary(m => (int)m.CurrentCoordinates.Sequence, m => m.ID);
            // Shura's summon from the deck (its effects negated): the monster that turns up next.
            if (!IsSearchTwin && data is SelectCardData shuraPick && Bots.MasterDuel.Blackwing.BlackwingBotBrain.IsShuraDeckSummon(shuraPick))
                _monstersBeforeNegatedSummon = _ownMonsters.Where(m => m.ID > 0 && m.IsFaceup())
                    .ToDictionary(m => (int)m.CurrentCoordinates.Sequence, m => m.ID);
            // Sirocco the Dawn used: its target (our next pick of our own monster) alone may attack this turn (SearchView.OnlyAttackerZone).
            if (!IsSearchTwin && _siroccoPending == _currentHeader.CurrentTurn && data is SelectCardData siroccoPick && response.Length >= 2 &&
                siroccoPick.SelectableCards is { } offered && response[1] < offered.Length &&
                offered[response[1]].CurrentCoordinates is { Controller: 0, Location: (byte)CardLocation.MonsterZone } at)
            {
                _siroccoTarget = (_currentHeader.CurrentTurn, at.Sequence);
                _siroccoPending = -1;
            }
            if (!IsSearchTwin)
                RecordFutureFusionPick(state, data, response);
            if (!IsSearchTwin && step is { } siroccoUse && SearchActions.KeyCardId(siroccoUse.Key) == BlackwingSiroccoTheDawn &&
                (siroccoUse.Key.StartsWith($"{(int)MainAction.Activate}:") || siroccoUse.Key.StartsWith("chain:")))
                _siroccoPending = _currentHeader.CurrentTurn;
            // Every activation we send counts as activated this turn, whoever chose it (the search's too: Brain Control's borrow check).
            if (!IsSearchTwin && step is { } sent &&
                (sent.Key.StartsWith($"{(int)MainAction.Activate}:") || sent.Key.StartsWith("chain:")) && SearchActions.KeyCardId(sent.Key) is > 0 and var activated)
            {
                MarkCardActivated(activated);
                RecordActivation(activated);
                // Lyla's effect from a chain window (after her summon), before the Battle Phase: recorded like her idle activation.
                if (sent.Key.StartsWith("chain:"))
                    RecordChainLyla(activated);
            }
            StartWaitingSearch(step);
            if (IsSearchTwin || _checkpoints.Count == 0 || _checkpoints[^1].Answer != null || _checkpoints[^1].State != state)
                return;
            // A window offering only cards Omega doesn't name yet, passed: no checkpoint (a rebuilt board can't open it, and every
            // later decision of the turn would be replayed through it).
            if (response.Length > 0 && data is SelectChainData { Forced: false, SelectableCards: { Length: > 0 } unread } &&
                unread.All(card => card.ID <= 0) && step?.Key is null or "pass")
            {
                _checkpoints.RemoveAt(_checkpoints.Count - 1);
                return;
            }
            var checkpoint = _checkpoints[^1];
            checkpoint.Answer = step;
            if (checkpoint.View.AttackInProgress != null && data is SelectChainData chain)
                checkpoint.ChainOptions = SearchActions.ChainOptionKeys(chain).Where(key => key != "pass").ToList();
        }

        /// <summary>
        /// The replay audit (plan step 2, DuelSim only: MatchRunner turns it on): as each turn ends, that turn is played again from its
        /// snapshot in the engine (TurnReplay), several lines with their hidden cards dealt afresh, and the log says how many reached every
        /// checkpoint and where the others left the real game. The search's replays are built on this, so each miss is a bug to fix.
        /// </summary>
        public bool ReplayAudit { get; set; }

        /// <summary>Lines each turn's replay audit plays.</summary>
        public int ReplayAuditLines { get; set; } = 6;

        private void AuditTurn(DuelBotWrapper bot, TurnStartSnapshot start, List<TurnCheckpoint> checkpoints)
        {
            if (checkpoints.Count == 0 || !SearchHost.Available)
                return;
            if (!start.BeforeDraw)
            {
                bot.LogNote($"replay audit: turn {start.Turn} not replayed (the snapshot was taken after the draw)");
                return;
            }
            if (_ownTurnParity < 0)
                return;
            bool ours = start.Turn % 2 == _ownTurnParity;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var replay = TurnReplay.Prepare(start.View, ours, start.Turn,
                    checkpoints.Select(c => c.ToReplay()).ToList());
                SearchHost.Register(replay.Start.AllKnownIds().Concat(checkpoints.SelectMany(c => c.View.AllKnownIds())));
                var runs = new List<ReplayRun>();
                using (var engine = new PuzzleEngine(SearchHost.Cards, SearchHost.Scripts, start.Turn * 7919))
                {
                    var rng = new Random(start.Turn);
                    for (int i = 0; i < ReplayAuditLines; i++)
                        runs.Add(replay.Play(engine, rng));
                }
                int all = runs.Count(r => r.Miss == null);
                string misses = string.Join("; ", runs.Where(r => r.Miss != null).GroupBy(r => (r.MissAt, r.Miss))
                    .OrderByDescending(g => g.Count())
                    .Select(g => $"{g.Count()}x at checkpoint {g.Key.MissAt + 1}/{checkpoints.Count} ({checkpoints[Math.Min(g.Key.MissAt, checkpoints.Count - 1)].State}): {g.Key.Miss}"));
                string note = $"replay audit: turn {start.Turn} ({(ours ? "ours" : "theirs")}, rebuilt as engine turn {replay.RebuiltTurn}): " +
                              $"{all}/{runs.Count} line(s) reached all {checkpoints.Count} checkpoints in {clock.ElapsedMilliseconds} ms" +
                              (misses.Length > 0 ? $"; misses: {misses}; {replay.DescribeStart()}" : "");
                if (all < runs.Count)
                {
                    string? saved = SaveReplayDump(bot, note, start, ours, checkpoints.Select(c => c.ToReplay()).ToList(), null, null, null);
                    FlagReplayIssue(bot, note.Replace("replay audit:", "replay audit: REPLAY MISS:") + (saved != null ? $" [replay saved: {saved}]" : ""));
                }
                else
                    bot.LogNote(note);
            }
            catch (Exception ex)
            {
                FlagReplayIssue(bot, $"replay audit: REPLAY MISS: turn {start.Turn} failed ({ex.Message})");
            }
        }

        /// <summary>
        /// A chain window of ours in their turn, through the search (plan step 3): every line rebuilds
        /// their turn from its start and replays it as it really went to this window, then plays on to the end of
        /// our next turn (our draw there a blank card). Null: the brain's answer stands (no snapshot, one answer,
        /// or no line reached the window).
        /// </summary>
        private async Task<int?> TurnStartChainAsync(DecisionContext<SelectChainData> context, int brainIndex, CancellationToken ct)
        {
            var chain = context.StateData;
            var options = ChainOptionKeys(chain);
            if (options.Count < 2)
                return null;
            string brainKey = brainIndex >= 0 && brainIndex < (chain.SelectableCards?.Length ?? 0)
                ? $"chain:{SearchActions.CardKey(chain.SelectableCards![brainIndex])}:{(brainIndex < (chain.Descriptions?.Length ?? 0) ? chain.Descriptions![brainIndex] : 0)}"
                : chain.Forced ? options[0] : "pass";
            _theirTurnLine = null;
            var outcome = await TurnStartSearchAsync(context.Bot, BotState.SelectChain, options, brainKey, ct);
            if (outcome == null)
                return null;
            var better = Better(context.Bot, outcome, brainKey, options.ToHashSet(), "chain", context.Header.CurrentTurn);
            CommitTheirTurnLine(context.Bot, better?.Key ?? brainKey);
            return better == null ? null : ChainIndexOf(chain, better.Key) is var index and >= -1 ? index : null;
        }

        /// <summary>
        /// A yes/no or option prompt no plan answered (their turn, ours before any searched decision, or a PLAN GAP): the search from the turn's
        /// start (plan steps 3 and 4). Null: the brain answers.
        /// </summary>
        public async Task<string?> SearchedChoiceAsync(BotState state, IReadOnlyList<string> options, CancellationToken ct = default)
        {
            if (IsSearchTwin || _trackedBot is not { } bot || _ownTurnParity < 0 || options.Count < 2 || !SearchWanted(bot))
                return null;
            try
            {
                var list = options.ToList();
                var outcome = await TurnStartSearchAsync(bot, state, list, list[0], ct);
                var best = outcome == null ? null : BestByScore(outcome, list[0], list.ToHashSet());
                if (best == null)
                    return null;
                bot.LogNote($"search: {best.Key} (score {BoardEvaluator.RawScoreWithError(best.Mean, best.StdErr)} over {best.Visits} lines, from the turn's start)");
                if (state == BotState.SelectPosition && outcome != null)
                    LogBreakdowns(bot, outcome, best.Key, list.ToHashSet());
                return best.Key;
            }
            catch (Exception ex)
            {
                bot.LogNote($"search: {state} search from the turn's start failed, the brain answers: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// A card pick of ours in their turn (a target, a cost, a card to take), through the search from the turn's start (plan step 3). Null:
        /// the brain picks (one answer, or no line reached the pick).
        /// </summary>
        private async Task<IList<byte>?> TurnStartPickAsync(DuelBotWrapper bot, BotState state, object data, CancellationToken ct)
        {
            List<SearchActions.Pick> picks;
            switch (data)
            {
                case SelectCardData select when (select.SelectableCards?.Length ?? 0) > 0:
                    bool attackTarget = select.SelectionHint == (int)DHint.ATTACKTARGET;
                    picks = SearchActions.CardPicks(select.SelectableCards!, attackTarget ? Math.Max(1, select.Minimum) : select.Minimum, select.Maximum, false);
                    break;
                case SelectTributeData tribute when (tribute.SelectableCards?.Length ?? 0) > 0:
                    picks = SearchActions.CardPicks(tribute.SelectableCards!, tribute.Minimum, tribute.Maximum, false);
                    break;
                case SelectUnselectCardData unselect when (unselect.SelectableCards?.Length ?? 0) > 0:
                    picks = SearchActions.CardPicks(unselect.SelectableCards!, Math.Min(unselect.Minimum, 1), 1, unselect.Minimum == 0 || unselect.Cancelable);
                    break;
                default:
                    return null;
            }
            var options = picks.Select(p => p.Key).Distinct().ToList();
            if (options.Count < 2)
                return null;
            var outcome = await TurnStartSearchAsync(bot, state, options, options[0], ct);
            var best = outcome == null ? null : BestByScore(outcome, options[0], options.ToHashSet());
            // Flagged for review; the best of what was searched still decides (never the brain alone).
            if (outcome != null)
                PickNotFullySearched(bot, outcome, picks, "the best searched pick played");
            if (best == null || best.Key == "cancel")
                return null;
            var pick = picks.First(p => p.Key == best.Key);
            bot.LogNote($"search: pick search from the turn's start chose {pick.Label} (score {BoardEvaluator.RawScoreWithError(best.Mean, best.StdErr)} over {best.Visits} lines); score breakdown below");
            LogBreakdowns(bot, outcome!, best.Key, options.ToHashSet());
            return pick.Indexes.Select(i => (byte)i).ToList();
        }

        /// <summary>
        /// The search from the start of the current turn at a prompt of ours (the turn's last checkpoint, not answered yet): the turn's replay
        /// (TurnReplay) is the way to the root. Null when there's no snapshot to start from, or no line reached the decision.
        /// </summary>
        /// <param name="checkBudgetMs">The rule gate's check (RuleGate): one run of this many ms, no stopping loop, no log of the replay.</param>
        private async Task<SearchOutcome?> TurnStartSearchAsync(DuelBotWrapper bot, BotState rootState, List<string> options, string brainKey, CancellationToken ct,
            int? checkBudgetMs = null, bool onlyAtDecision = false)
        {
            if (!SearchHost.Available || _turnStart is not { } start || !(start.BeforeDraw || start.Rejoined) || start.Turn != _currentHeader.CurrentTurn || _ownTurnParity < 0 ||
                _checkpoints.Count == 0 || _checkpoints[^1].Answer != null || !Mcts.SameKind(_checkpoints[^1].State, rootState))
            {
                if (!onlyAtDecision)
                    FlagReplayIssue(bot, $"search: REPLAY MISS: no turn-start replay for this {rootState} (no snapshot from before the draw, or this prompt isn't recorded); the brain answers");
                return null;
            }
            bool ours = start.Turn % 2 == _ownTurnParity;
            var prompt = _checkpoints[^1];
            var checkpoints = _checkpoints.Select(c => c.ToReplay()).ToList();
            // Taken over mid-turn: the turn's start is unknown, so there's nothing to replay from it (and its tree is never kept).
            var replay = start.Rejoined ? null : TurnReplay.Prepare(start.View, ours, start.Turn, checkpoints, options);
            if (replay != null)
                replay.Start.BlankNextDraw = !ours;
            var now = _checkpoints[^1].View;
            string rootKey = DecisionKey.Of(rootState, now, options);
            string dealt = replay?.DescribeStart() ?? $"rejoined, prompt {checkpoints.Count}";
            // The board built at the decision itself (only the chain or attack in progress replayed); none reaches it: from the turn's start.
            var found = await AtDecisionAsync(bot, rootState, options, rootKey, checkpoints, start.View, ours, quiet: checkBudgetMs != null);
            if (found != null)
                replay = found;
            else if (onlyAtDecision || replay == null)
                return null;
            else if (checkBudgetMs == null)
                bot.LogNote($"search: from the turn's start: replaying {checkpoints.Count - 1} prompt(s) of ours this turn to this {rootState}, " +
                        $"lines to the end of {(ours ? "their next turn" : "our next turn (our draw a blank card)")}");
            // The turn's tree, reused while nothing new came out: the cards the replay deals are the same as when
            // the tree was built, so its earlier lines through this decision still hold; the search continues from
            // this decision's node. Something new (their card revealed, our deck's card seen): a fresh tree, as the
            // old lines played on other guesses.
            MctsTree tree;
            MctsNode root;
            // The tree's board keys do not distinguish attack-response windows on the same field.
            if (now.AttackInProgress == null && checkpoints[^1].ChainFieldTargets is not { Count: > 0 } &&
                _turnStartTree is { } kept && kept.Turn == start.Turn &&
                kept.Dealt == dealt && kept.Tree.Find(rootKey) is { } known)
            {
                (tree, root) = (kept.Tree, known);
                bot.LogNote($"search: continuing this turn's tree at this decision ({known.Visits} line(s) already through it, nothing new revealed since)");
            }
            else
            {
                tree = new MctsTree { Label = ours ? "this turn" : "their turn" };
                root = new MctsNode();
                _turnStartTree = (start.Turn, dealt, tree);
            }
            var holds = HoldsFor(options);
            await RefreshStopOddsAsync();
            var evaluator = MakeEvaluator(now);
            int misses = 0;
            string? firstMiss = null;
            SearchOutcome? outcome;
            var session = Session;
            session?.Pause();
            try
            {
                async Task<SearchOutcome?> RunOnce(int? budgetOrNull)
                {
                    // The stopping loop's focus (ThinkUntilSureAsync: moves short of lines get the next run's
                    // lines) applies here too.
                    var settings = new SearchSettings(BudgetMs: budgetOrNull ?? WithinThinkLimit(SearchBudgetMs), Threads: DefaultSearchThreads, Horizon: DefaultSearchHorizon,
                        FocusRoots: _focusRoot?.Keys, FocusLines: _focusRoot?.Lines ?? 0);
                    settings = WithForcedStops(settings, rootState, options.Count);
                    var search = new Mcts(replay.Start, tree, root, rootState, brainKey, Array.Empty<int>(), settings, evaluator, SearchBrains(bot), holds)
                    {
                        MayChoose = PlanMayChoose, Suggestions = PlanSuggestions, FromTurnStart = replay, RootKey = rootKey,
                        LiveRootKeys = options,
                    };
                    int seed = Interlocked.Increment(ref _searchSeed);
                    var more = await Task.Run(() => search.Run(seed, ct), ct);
                    misses += search.ReplayMisses;
                    firstMiss ??= search.FirstReplayMiss;
                    return more;
                }
                if (checkBudgetMs is int checkMs)
                {
                    var settings = new SearchSettings(BudgetMs: checkMs, Threads: DefaultSearchThreads, Horizon: DefaultSearchHorizon,
                        GateKey: brainKey, GateLines: RuleGateLines);
                    var check = new Mcts(replay.Start, tree, root, rootState, brainKey, Array.Empty<int>(), settings, evaluator, SearchBrains(bot), holds)
                    {
                        MayChoose = PlanMayChoose, Suggestions = PlanSuggestions, FromTurnStart = replay, RootKey = rootKey,
                        LiveRootKeys = options,
                    };
                    int checkSeed = Interlocked.Increment(ref _searchSeed);
                    outcome = await Task.Run(() => check.Run(checkSeed, ct), ct);
                    misses += check.ReplayMisses;
                    firstMiss ??= check.FirstReplayMiss;
                    // A check that ended early gives up lines later decisions of this turn would have found in the tree: they're
                    // played once the answer is on its way instead (unless this prompt's own search already waits to go on).
                    if (outcome is { Root.Count: > 0 } && _waiting == null)
                        OfferWaitingSearch($"{rootKey}@{start.Turn}", tree, root, searchSettings =>
                            new Mcts(replay.Start, tree, root, rootState, brainKey, Array.Empty<int>(), searchSettings, evaluator, SearchBrains(bot), holds)
                            {
                                MayChoose = PlanMayChoose, Suggestions = PlanSuggestions, FromTurnStart = replay, RootKey = rootKey, LiveRootKeys = options,
                            });
                }
                else
                    outcome = await ThinkUntilSureAsync(bot, RunOnce, brainKey, options.ToHashSet(), rootState);
            }
            finally
            {
                session?.Resume();
            }
            if (misses > 0)
            {
                string missNote = $"search: REPLAY MISS: {misses} line(s) didn't reach this {rootState} {(found != null ? "from the board built at it" : "from the turn's start")} (first: {firstMiss})" +
                                  (outcome is not { Root.Count: > 0 } ? "; no line reached it, the brain answers" : "");
                string? saved = SaveReplayDump(bot, missNote, start, ours, checkpoints, rootState, rootKey, options);
                FlagReplayIssue(bot, missNote + (saved != null ? $" [replay saved: {saved}]" : ""));
            }
            if (checkBudgetMs == null && outcome is { Root.Count: > 0 })
                SaveDecision(bot, rootState, options, brainKey, evaluator, holds, replay.Start.Record, "from the turn's start", outcome);
            _lastTurnStartSearch = outcome is { Root.Count: > 0 } ? (start.Turn, dealt, root) : null;
            if (checkBudgetMs == null)
                _searchedHere = outcome is { Root.Count: > 0 } ? (prompt, rootState, options.ToHashSet(), outcome) : null;
            if (checkBudgetMs == null && outcome is { Root.Count: > 0 })
                OfferWaitingSearch($"{rootKey}@{start.Turn}", tree, root, searchSettings =>
                    new Mcts(replay.Start, tree, root, rootState, brainKey, Array.Empty<int>(), searchSettings, evaluator, SearchBrains(bot), holds)
                    {
                        MayChoose = PlanMayChoose, Suggestions = PlanSuggestions, FromTurnStart = replay, RootKey = rootKey, LiveRootKeys = options,
                    });
            return outcome is { Root.Count: > 0 } ? outcome with { NeverOffered = NeverOffered(root, options) } : null;
        }

        // The last search from the turn's start: its turn, what the replay dealt, and its root node.
        private (int Turn, string Dealt, MctsNode Root)? _lastTurnStartSearch;

        // The last full search from the turn's start and the prompt it searched: the rule gate reads it back when it checks that same prompt.
        private (TurnCheckpoint Prompt, BotState State, HashSet<string> Options, SearchOutcome Outcome)? _searchedHere;

        /// <summary>This prompt's own search, when it already answers the rule gate's check: the same recorded prompt and answers on offer,
        /// enough lines, and <paramref name="key"/> on offer after the rules in every one of them (what ends the check's own run).</summary>
        private SearchOutcome? SearchedHere(BotState state, List<string> options, string key) =>
            _searchedHere is { } had && had.State == state && _checkpoints.Count > 0 && ReferenceEquals(_checkpoints[^1], had.Prompt) &&
            had.Prompt.Answer == null && had.Options.SetEquals(options) && had.Outcome.RootRuleArrivals >= RuleGateLines &&
            had.Outcome.RootRuleAllowed?.GetValueOrDefault(key) == had.Outcome.RootRuleArrivals ? had.Outcome : null;

        // ------------------------------------------------------------------ the line behind a chain answer, followed (their turn)

        /// <summary> The line behind the last chain answer searched from the turn's start: the tree node after that
        /// answer, and what the replay dealt then. Later chain windows this turn play its steps while nothing new
        /// was revealed.
        /// </summary>
        private (int Turn, string Dealt, MctsNode Node)? _theirTurnLine;

        /// <summary>What the turn's replay deals now (TurnReplay.DescribeStart), or null with no snapshot: it changes when something new is seen.</summary>
        private string? CurrentDealt()
        {
            if (_turnStart is not { BeforeDraw: true } start || start.Turn != _currentHeader.CurrentTurn || _ownTurnParity < 0 || _checkpoints.Count == 0)
                return null;
            bool ours = start.Turn % 2 == _ownTurnParity;
            return TurnReplay.Prepare(start.View, ours, start.Turn, _checkpoints.Select(c => c.ToReplay()).ToList()).DescribeStart();
        }

        /// <summary>Commits the line behind the chain answer just chosen at a search from the turn's start.</summary>
        private void CommitTheirTurnLine(DuelBotWrapper bot, string chosenKey)
        {
            _theirTurnLine = null;
            if (IsSearchTwin || _lastTurnStartSearch is not { } last || last.Turn != _currentHeader.CurrentTurn)
                return;
            MctsNode? child;
            lock (last.Root.Lock)
                child = last.Root.Children.FirstOrDefault(kv => NodeLoose(kv.Key) == NodeLoose(chosenKey)).Value;
            if (child != null)
                _theirTurnLine = (last.Turn, last.Dealt, child);
        }

        /// <summary>
        /// The committed line's step at this chain window: from the node after our last answer, past their passes, to our next chain window;
        /// its best answer there among those on offer (PlanNodeStep). Null (and the line dropped, with the reason logged) when something new
        /// was revealed, they did something else, another prompt of ours came first, the window isn't the one the line reached, or the line's
        /// step there is thin; then the search runs.
        /// </summary>
        private (string Key, MctsNode Child, double Mean, int Visits, double StdErr)? TheirTurnLineStep(DuelBotWrapper bot, IReadOnlyList<string> options)
        {
            if (IsSearchTwin || _theirTurnLine is not { } line)
                return null;
            if (line.Turn != _currentHeader.CurrentTurn)
            {
                _theirTurnLine = null;
                return null;
            }
            string? why = WalkTheirTurnLine(line, options, out var step, out var child);
            if (why == null)
                return (step!.Value.Key, child!, step.Value.Mean, step.Value.Visits, step.Value.StdErr);
            _theirTurnLine = null;
            bot.LogNote($"search: the line behind the last chain answer isn't followed here ({why}); searching");
            return null;
        }

        /// <summary>The walk for TheirTurnLineStep: null when the line's step here was found, else why not.</summary>
        private string? WalkTheirTurnLine((int Turn, string Dealt, MctsNode Node) line, IReadOnlyList<string> options,
            out (string Key, double Mean, int Visits, double StdErr)? step, out MctsNode? child)
        {
            step = null;
            child = null;
            if (CurrentDealt() != line.Dealt)
                return "something new was revealed since";
            var node = line.Node;
            var seen = new HashSet<MctsNode>(ReferenceEqualityComparer.Instance);
            while (true)
            {
                MctsNode? next = null;
                lock (node.Lock)
                {
                    if (node.ChildPlayer == 1)
                    {
                        next = node.Children.GetValueOrDefault("pass");
                        if (next == null || !seen.Add(node))
                            return "their next move in the line isn't a pass";
                    }
                    else if (node.ChildPlayer < 0)
                        return "its lines never got this far";
                    else if (node.ChildState != BotState.SelectChain)
                        return $"its next prompt of ours is a {node.ChildState}, not this chain window";
                }
                if (next == null)
                    break;
                node = next;
            }
            var offered = options.Select(NodeLoose).ToHashSet();
            List<string> explored;
            lock (node.Lock)
                explored = node.Children.Where(kv => !kv.Key.StartsWith('@') && kv.Value.Visits > 0).Select(kv => NodeLoose(kv.Key)).ToList();
            if (explored.Count == 0 || explored.Any(k => !offered.Contains(k)))
                return "its chain window there offers other answers than this one";
            step = PlanNodeStep(node, options);
            if (step is not { } found || found.Visits < StartLines)
                return $"its step here is thin ({step?.Visits ?? 0} lines)";
            lock (node.Lock)
                child = node.Children.FirstOrDefault(kv => NodeLoose(kv.Key) == NodeLoose(found.Key)).Value;
            return child == null ? "its step has no node" : null;
        }

        /// <summary>The committed line's step was played: the line goes on from its node.</summary>
        private void TheirTurnLineStepped(MctsNode child)
        {
            if (_theirTurnLine is { } line)
                _theirTurnLine = line with { Node = child };
        }

        // The tree of this turn's searches from the turn's start, and what the replay dealt when it was built (TurnReplay.DescribeStart).
        private (int Turn, string Dealt, MctsTree Tree)? _turnStartTree;

        private static readonly object ReplayIssuesLock = new();

        /// <summary> A replay issue (a REPLAY MISS: a line that couldn't follow the real game to a decision): noted
        /// in the duel log, and flagged in replay-issues.jsonl beside the duel logs, with the log file and decision
        /// it belongs to.
        /// </summary>
        private void FlagReplayIssue(DuelBotWrapper bot, string note) => FlagForReview(bot, "replay-issues.jsonl", note);

        /// <summary> The missed replay's input, for DuelSim replay-check:
        /// duel-logs/replays/&lt;log&gt;_&lt;decision&gt;.json. Null when it couldn't be written. <paramref
        /// name="rootState"/> null: an end-of-turn audit (every checkpoint answered).
        /// </summary>
        /// <summary>A mid-chain replan's miss (MidChainSearchAsync), saved as SaveReplayDump does: duel-logs/replays/&lt;log&gt;_&lt;decision&gt;_midchain.json.</summary>
        private string? SaveMidChainDump(DuelBotWrapper bot, string note, int turn, BotState rootState, IEnumerable<string> options, ReplayDump.MidChainDto midChain)
        {
            try
            {
                string? log = bot.DuelLog?.CurrentLogPath;
                int decision = (bot.DuelLog?.DecisionCount ?? 0) + 1;
                var dump = new ReplayDump.File
                {
                    Deck = bot.DeckName ?? "", Log = log, Decision = decision, Note = note, Turn = turn, Ours = IsOwnTurn(_currentHeader),
                    RootState = rootState, RootKey = midChain.TargetKey, Options = options.ToList(), MidChain = midChain,
                };
                // The turn's checkpoints too (this window the last, unanswered): replay-check builds the board at the decision from them
                // (TurnReplay.AtDecision), as for any searched decision.
                if (_turnStart is { } start && start.Turn == turn && _checkpoints.Count > 0 && _checkpoints[^1].Answer == null)
                {
                    var full = ReplayDump.Make(dump.Deck, log, decision, note, start.View, dump.Ours, turn, _checkpoints.Select(c => c.ToReplay()).ToList(),
                        !dump.Ours, rootState, midChain.TargetKey, options);
                    dump.Start = full.Start;
                    dump.Checkpoints = full.Checkpoints;
                }
                return ReplayDump.Save(Path.Combine(DuelLogOptions.Directory, "replays"),
                    $"{Path.GetFileNameWithoutExtension(log ?? "live")}_{decision:000}_midchain.json", dump);
            }
            catch
            {
                return null; // the dump must never cost the bot its answer
            }
        }

        /// <summary>Every searched decision, saved to be searched again (DuelSim replay-check): duel-logs/decisions/&lt;log&gt;_&lt;decision&gt;.json.
        /// A decision searched more than once keeps its last run.</summary>
        private void SaveDecision(DuelBotWrapper bot, BotState rootState, List<string> options, string? brainKey, BoardEvaluator evaluator,
            Dictionary<string, (double Cost, string Rule)> holds, TurnRecord record, string origin, SearchOutcome outcome)
        {
            try
            {
                if (IsSearchTwin || _turnStart is not { } start || _checkpoints.Count == 0 || _checkpoints[^1].Answer != null)
                    return;
                string? log = bot.DuelLog?.CurrentLogPath;
                int decision = (bot.DuelLog?.DecisionCount ?? 0) + 1;
                bool ours = start.Turn % 2 == _ownTurnParity;
                var dump = ReplayDump.Make(bot.DeckName ?? "", log, decision, "", start.View, ours, start.Turn, _checkpoints.Select(c => c.ToReplay()).ToList(),
                    !ours, rootState, DecisionKey.Of(rootState, _checkpoints[^1].View, options), options);
                dump.Capture = DecisionCapture.Of(evaluator, record, holds, brainKey, origin, outcome);
                dump.Capture.Activated = _activations.Effects.ToList();
                ReplayDump.Save(Path.Combine(DuelLogOptions.Directory, "decisions"),
                    $"{Path.GetFileNameWithoutExtension(log ?? "live")}_{decision:000}.json", dump);
            }
            catch (Exception ex)
            {
                bot.LogNote($"search: this decision couldn't be saved ({ex.Message})"); // it must never cost the bot its answer
            }
        }

        private string? SaveReplayDump(DuelBotWrapper bot, string note, TurnStartSnapshot start, bool ours, IReadOnlyList<ReplayCheckpoint> checkpoints,
            BotState? rootState, string? rootKey, IEnumerable<string>? options)
        {
            try
            {
                string? log = bot.DuelLog?.CurrentLogPath;
                int decision = (bot.DuelLog?.DecisionCount ?? 0) + 1;
                string name = $"{Path.GetFileNameWithoutExtension(log ?? "live")}_{decision:000}{(rootState == null ? "_audit" : "")}.json";
                var dump = ReplayDump.Make(bot.DeckName ?? "", log, decision, note, start.View, ours, start.Turn, checkpoints, !ours, rootState, rootKey, options);
                return ReplayDump.Save(Path.Combine(DuelLogOptions.Directory, "replays"), name, dump);
            }
            catch
            {
                return null; // the dump must never cost the bot its answer
            }
        }

        /// <summary>A note for the duel log, also written to a review file beside the duel logs (with the log file and decision it belongs to).</summary>
        private void FlagForReview(DuelBotWrapper bot, string file, string note)
        {
            bot.LogNote(note);
            try
            {
                var entry = new Dictionary<string, object?>
                {
                    ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["deck"] = bot.DeckName,
                    ["turn"] = _currentHeader.CurrentTurn,
                    ["log"] = bot.DuelLog?.CurrentLogPath,
                    // The decision being made: the log numbers it when it's answered, one after the last.
                    ["decision"] = bot.DuelLog?.DecisionCount + 1,
                    ["issue"] = note,
                };
                string line = System.Text.Json.JsonSerializer.Serialize(entry) + "\n";
                lock (ReplayIssuesLock)
                {
                    Directory.CreateDirectory(DuelLogOptions.Directory);
                    File.AppendAllText(Path.Combine(DuelLogOptions.Directory, file), line);
                }
            }
            catch { /* the flag file must never cost the bot its answer */ }
        }

        private static string SnapshotWhen(TurnStartSnapshot s) => s.BeforeDraw ? "before the draw" : $"in {PhaseWord(s.Phase)} (the draw may be in the hand)";

        private static string PhaseWord(int phase) => (DuelPhase)phase switch
        {
            DuelPhase.Draw => "the Draw Phase", DuelPhase.Standby => "the Standby Phase", DuelPhase.Main1 => "Main Phase 1",
            DuelPhase.BattleStart or DuelPhase.BattleStep or DuelPhase.Damage or DuelPhase.DamageCal or DuelPhase.Battle => "the Battle Phase",
            DuelPhase.Main2 => "Main Phase 2", DuelPhase.End => "the End Phase", _ => $"phase 0x{phase:X}",
        };
    }
}
