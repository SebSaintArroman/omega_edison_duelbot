using DuelSim.Engine;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Search
{
    /// <summary>One prompt of ours in the real turn (DeckBotBrain.TurnLog): its kind, the phase, the board as we saw it, the answer we sent.</summary>
    /// <param name="ChainCard">At a chain window: their card on the chain whose targets the real game reported (0: none reported).</param>
    /// <param name="ChainTargets">That link's targets in their graveyard (card codes): what D.D. Crow's rule reads.</param>
    /// <param name="ChainFieldTargets">That link's known field targets, relative to the bot.</param>
    internal sealed record ReplayCheckpoint(BotState State, int Phase, SearchView View, ReplayStep? Answer,
        IReadOnlyList<string>? ChainOptions = null, int ChainCard = 0, IReadOnlyList<int>? ChainTargets = null,
        IReadOnlyList<ChainFieldTarget>? ChainFieldTargets = null);

    /// <summary>How far one replayed line got: checkpoints reached in order, and where and why it left the real game (null: it reached all).</summary>
    internal sealed record ReplayRun(int Reached, string? Miss, int MissAt);

    /// <summary>
    /// The real turn played again from its start (plan "the search makes every decision", step 2). The
    /// turn-start snapshot is rebuilt with the turns before it skipped (SearchPosition.SkipTurns), so the turn
    /// begins with its own Draw Phase: no restarted turn, no second Normal Summon, nothing "this turn" lost. Then:
    ///  1. our prompts take the answers we really sent, each once the line's board is the board we saw at it (checkpoint);
    ///  2. their prompts take the move that brings the line's board to the next checkpoint's: what appears face-up is summoned or
    ///     activated, sets are set, monsters that attacked attack, the phase moves on when nothing else is left; their picks take
    ///     the cards that really moved;
    ///  3. prompts the real game didn't give us are declined (a few per checkpoint).
    /// A line whose board differs from a checkpoint is a miss, with the first difference: each one is something to fix.
    /// </summary>
    internal sealed class TurnReplay
    {
        private const int MaxPrompts = 3000;
        private const int MaxExtraPerGap = 8;

        public SearchView Start { get; }
        public bool Ours { get; }
        public IReadOnlyList<ReplayCheckpoint> Checkpoints { get; }
        /// <summary>The engine turn the real turn is played on.</summary>
        public int RebuiltTurn => 1 + Start.SkipTurns;

        /// <summary>
        /// Built at a decision (AtDecision), not at the turn's start: the board is the view at checkpoint <see cref="StartedAt"/> of the turn
        /// (Checkpoints are the turn's from there on, the root last), started inside the turn by the modified engine. Only those checkpoints
        /// are replayed: the current chain, the attack or event that opened the root's window.
        /// </summary>
        public bool BuiltAtDecision => Start.MidTurnPhase != 0;
        /// <summary>A board built at a decision: the index, in the turn's checkpoints, of the one it was built at; -1 otherwise.</summary>
        public int StartedAt { get; private set; } = -1;
        /// <summary>A board built at a decision: how many of the turn's checkpoints came before it.</summary>
        public int TurnCheckpoints { get; private set; }

        public bool DeckBeforeGraveForReturn { get; }
        private bool StartsAfterTheirChain { get; set; }

        /// <summary>
        /// The root is a later card of a pick Omega asks one card at a time (select / unselect: Machina Fortress's discard) that the engine
        /// asks all at once (a sum): the cards our earlier answers of that pick took (loose keys, "77585513@hand"). The engine's sum prompt
        /// is then the root, with these cards in every answer (Mcts.OptionsFor). Empty otherwise.
        /// </summary>
        public IReadOnlyList<string> RootSumPrePicks { get; }

        private TurnReplay(SearchView start, bool ours, IReadOnlyList<ReplayCheckpoint> checkpoints)
        {
            Start = start;
            Ours = ours;
            Checkpoints = checkpoints;
            DeckBeforeGraveForReturn = FirstReturnSummonWasFromDeck(start, checkpoints);
            RootSumPrePicks = SumPrePicks(checkpoints);
        }

        private static List<string> SumPrePicks(IReadOnlyList<ReplayCheckpoint> checkpoints)
        {
            var picks = new List<string>();
            if (checkpoints.Count < 2 || checkpoints[^1] is not { State: BotState.SelectUnselectCard, Answer: null })
                return picks;
            for (int i = checkpoints.Count - 2; i >= 0 && checkpoints[i] is { State: BotState.SelectUnselectCard, Answer.Key: var key } &&
                 key.StartsWith("pick:", StringComparison.Ordinal) && key.Length > 5; i--)
                picks.InsertRange(0, key[5..].Split('+'));
            return picks;
        }

        private static bool FirstReturnSummonWasFromDeck(SearchView start, IReadOnlyList<ReplayCheckpoint> checkpoints)
        {
            // Return summons the selected group in engine card creation order. When the first
            // recorded monster started in the deck and the other in the graveyard, preserve
            // that ordering in the rebuild without changing either pile's order.
            for (int i = 0; i + 2 < checkpoints.Count; i++)
            {
                if (checkpoints[i].Answer is not { Key: var chain } || !chain.StartsWith("chain:") ||
                    SearchActions.KeyCardId(chain) != CardId.ReturnFromTheDifferentDimension ||
                    checkpoints[i + 1].Answer is not { Key: var pick } || !pick.StartsWith("pick:"))
                    continue;
                var selected = pick[5..].Split('+').Select(key => SearchActions.KeyCardId("pick:" + key)).ToArray();
                if (selected.Length != 2 || selected[0] == selected[1] ||
                    !selected.All(code => checkpoints[i + 1].View.OwnBanished.Any(id => Canon(id) == code)))
                    continue;
                for (int k = i + 2; k < checkpoints.Count && checkpoints[k].State is BotState.SelectPlace or BotState.SelectPosition; k++)
                {
                    var field = checkpoints[k].View.OwnMonsters;
                    var summoned = selected.Where(code => field.Any(card => Canon(card.Code) == code) &&
                        checkpoints[k].View.OwnBanished.All(id => Canon(id) != code)).ToArray();
                    if (summoned.Length != 1)
                        continue;
                    int first = summoned[0];
                    int other = selected.First(code => code != first);
                    return start.OwnDeck.Any(id => Canon(id) == first) &&
                        !start.OwnGrave.Concat(start.OwnHand).Concat(start.OwnBanished).Any(id => Canon(id) == first) &&
                        start.OwnGrave.Any(id => Canon(id) == other);
                }
            }
            return false;
        }

        private static int Canon(int id) => SearchHost.CanonicalId(id) is > 0 and var c ? c : id;

        private static Dictionary<int, int> Count(IEnumerable<int> ids)
        {
            var d = new Dictionary<int, int>();
            foreach (int id in ids)
                if (id > 0)
                    d[Canon(id)] = d.GetValueOrDefault(Canon(id)) + 1;
            return d;
        }

        private static bool FaceUp(uint position) => (position & 0x5) != 0;
        private static bool ExtraDeckMonster(int code) => (SearchHost.Type(code) & (0x40 | 0x2000 | 0x800000 | 0x4000000)) != 0;
        private static bool Token(int code) => (SearchHost.Type(code) & 0x4000) != 0;

        /// <summary>The card's text says it Special Summons itself (Swap Frog, Gorz): its activation is how it
        /// turns up face-up. Not D.D. Crow, whose hand effect only banishes.</summary>
        private static bool SummonsItself(int code) =>
            SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text &&
            System.Text.RegularExpressions.Regex.IsMatch(text, @"Special Summon this card", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>The card's text sends a card from its owner's deck to the graveyard (Armageddon Knight).</summary>
        private static bool DeckToGrave(int code) =>
            SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text &&
            System.Text.RegularExpressions.Regex.IsMatch(text, @"send [^.]*from your Deck( or face-up field)? to the (Graveyard|GY)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>The card's effect changes itself to Defense Position (Lyla, Lightsworn Sorceress).</summary>
        /// <summary>How many cards the card's text sends off the top of its owner's deck (Charge of the Light Brigade: 3).</summary>
        private static int MillsOffTop(int code) =>
            SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text &&
            System.Text.RegularExpressions.Regex.Match(text, @"[Ss]end the top (\d) cards of your Deck to the (GY|Graveyard)") is { Success: true } mill
                ? mill.Groups[1].Value[0] - '0'
                : 0;

        private static HashSet<int> VayuPair(DynamicCard[] cards, SearchView target, SideSummary line)
        {
            var pair = new HashSet<int>();
            int vayu = Enumerable.Range(0, cards.Length).Where(i => cards[i].CurrentCoordinates.Location == (byte)CardLocation.Removed &&
                Canon(cards[i].ID) == CardId.BlackwingVayuTheEmblemOfHonor).DefaultIfEmpty(-1).First();
            if (vayu < 0 || !SearchHost.Available)
                return pair;
            foreach (var wanted in target.EnemyMonsters.Where(m => m.Code > 0 && ExtraDeckMonster(Canon(m.Code)) &&
                         !line.Monsters.Any(have => Canon(have.Code) == Canon(m.Code))))
            {
                int level = (SearchHost.Cards.Get(Canon(wanted.Code))?.Level ?? 0) - 1;
                int partner = Enumerable.Range(0, cards.Length).Where(i => i != vayu && cards[i].CurrentCoordinates.Location == (byte)CardLocation.Removed &&
                    !ExtraDeckMonster(Canon(cards[i].ID)) && (SearchHost.Type(Canon(cards[i].ID)) & 0x1000) == 0 &&
                    SearchHost.Cards.Get(Canon(cards[i].ID))?.Level == level).DefaultIfEmpty(-1).First();
                if (partner >= 0)
                {
                    pair.Add(vayu);
                    pair.Add(partner);
                    break;
                }
            }
            return pair;
        }

        private static bool WholeHandSeen(SearchView snapshot, IReadOnlyList<ReplayCheckpoint> checkpoints) =>
            snapshot.EnemyHandCount > 0 && snapshot.EnemyKnownHand.Count == snapshot.EnemyHandCount &&
            checkpoints.All(c => c.View.EnemyKnownHand.Count == c.View.EnemyHandCount);

        /// <summary>Their cards that left the deck between two looks, in order: those new in the hand (drawn or searched), then those
        /// new on the field, in the graveyard or banished that didn't come from the hand (milled, or summoned from the deck).</summary>
        private static List<int> CameFromDeck(SearchView snapshot, IReadOnlyList<ReplayCheckpoint> checkpoints)
        {
            static List<int> Placed(SearchView view) => view.EnemyMonsters.Concat(view.EnemySpells).Where(c => c.Code > 0).Select(c => c.Code)
                .Concat(view.EnemyGrave).Concat(view.EnemyBanished).ToList();
            // The cards of a beyond those of b, one for one.
            static List<int> Beyond(IEnumerable<int> a, IEnumerable<int> b)
            {
                var left = b.Select(Canon).ToList();
                return a.Where(id => !left.Remove(Canon(id))).ToList();
            }
            var deck = new List<int>();
            var before = snapshot;
            foreach (var cp in checkpoints)
            {
                var now = cp.View;
                var toHand = Beyond(now.EnemyKnownHand, before.EnemyKnownHand);
                var fromHand = Beyond(before.EnemyKnownHand, now.EnemyKnownHand);
                var arrived = Beyond(Placed(now), Placed(before));
                var gone = Beyond(Placed(before), Placed(now));
                var played = Beyond(arrived, fromHand).Where(id => !Token(Canon(id)) && !ExtraDeckMonster(Canon(id))).ToList();
                // (A draw spell drawn and played between the same two looks was drawn before what it drew; a search spell before what it
                // fetched: 2026-12-11, Armageddon Knight was dealt above the Reinforcement of the Army that searched it.)
                bool Draws(int id) => (SearchHost.Type(Canon(id)) & 0x2) != 0 && (DrawCount(Canon(id)) > 0 || SearchesDeck(Canon(id)));
                deck.AddRange(played.Where(Draws));
                deck.AddRange(Beyond(toHand, gone));
                deck.AddRange(played.Where(id => !Draws(id)));
                // Their turn's draw left the hand again before the first look: the monster their Normal Summon put there is it, ahead of
                // what an effect milled (2026-12-04: Equeste drawn and summoned, then Card Trooper's three).
                // (Not with a draw or search spell among them: that was the draw, and it fetched the monster.)
                if (ReferenceEquals(before, snapshot) && toHand.Count == 0 && now.EnemyNormalSummonUsed && !played.Any(Draws) &&
                    snapshot.EnemyHandCount + 1 - now.EnemyHandCount > fromHand.Count &&
                    Beyond(now.EnemyMonsters.Where(m => (m.Position & 0x1) != 0).Select(m => m.Code), before.EnemyMonsters.Select(m => m.Code))
                        .FirstOrDefault(id => played.Any(p => Canon(p) == Canon(id)) &&
                            // (Not one another monster of theirs could have brought out of the deck: Shura's Vayu.)
                            !now.EnemyMonsters.Any(by => Canon(by.Code) != Canon(id) && SummonsFromDeck(Canon(by.Code), Canon(id)))) is > 0 and var summoned)
                {
                    deck.Remove(summoned);
                    deck.Insert(0, summoned);
                }
                before = now;
            }
            return deck;
        }

        private static bool SearchesDeck(int code) =>
            SearchHost.Available && (SearchHost.Cards.Get(code)?.Text ?? "").Contains("from your Deck to your hand", StringComparison.OrdinalIgnoreCase);

        private static bool SearchesOnSummon(int code) =>
            SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text &&
            System.Text.RegularExpressions.Regex.IsMatch(text, @"Summoned[^.]*add [^.]*from your Deck");

        private static bool AsksWhenDestroyed(int code) =>
            SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text &&
            System.Text.RegularExpressions.Regex.IsMatch(text, @"this card[^.;:]{0,60}destroyed[^.;:]{0,60}[:,][^.]{0,20}[Yy]ou can");

        private static bool TurnsItselfToDefence(int code) =>
            SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text &&
            System.Text.RegularExpressions.Regex.IsMatch(text, @"change this (face-up )?card[^.;:]{0,60}to (face-up )?Defense Position", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>The card's text Special Summons a monster from the graveyard (XX-Saber Faultroll: "target 1 ... in your Graveyard;
        /// Special Summon it").</summary>
        private static bool RevivesFromGrave(int code) =>
            SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text &&
            System.Text.RegularExpressions.Regex.IsMatch(text, @"(Graveyard|GY)[^.]*Special Summon|Special Summon[^.]*from (your|either player's) (Graveyard|GY)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private const int BlazeAccelerator = 69537999;
        private const int VolcanicRocket = 76459806;
        private const int ColdWave = 60682203;
        private const int FlamvellArcher = 54326448;
        private const int RescueCat = 14878871;
        private const int XsaberAirbellum = 90508760;
        private const int TestTiger = 92373006;
        private const int Prisma = 89312388;
        private const int Bonfire = 85106525;
        private const int VolcanicEmission = 58143766;
        private const int BlackIllusionRitual = 41426869;
        private const int Relinquished = 64631466;

        /// <summary>The unseen cards using this card adds to its owner's hand: a search from the Deck (Machina Gearframe) 1, a draw its count
        /// (Pot of Greed 2). 0 for anything else.</summary>
        /// <summary>A card whose draw comes when it leaves the field ("If this face-up card on the field is destroyed and sent to the GY:
        /// Draw 1 card"): still on the field, it drew nothing (2026-12-01: Card Trooper summoned, its mill dealt into their hand).</summary>
        private static bool DrawsOnLeavingField(int code) =>
            SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text &&
            System.Text.RegularExpressions.Regex.IsMatch(text, @"(destroyed|sent to the (GY|Graveyard))[^.:]*:\s*Draw", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>The cards a card's effect draws from the deck's top (0 for none; searches aren't draws).</summary>
        private static int DrawCount(int code)
        {
            if (!SearchHost.Available || SearchHost.Cards.Get(code)?.Text is not { } text)
                return 0;
            var draw = System.Text.RegularExpressions.Regex.Match(text, @"\bdraw (\d+|one|two|three) cards?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return !draw.Success ? 0 : draw.Groups[1].Value.ToLowerInvariant() switch { "one" => 1, "two" => 2, "three" => 3, var d => int.TryParse(d, out int n) ? n : 1 };
        }

        private static int HandGain(int code)
        {
            if (!SearchHost.Available || SearchHost.Cards.Get(code)?.Text is not { } text)
                return 0;
            if (DrawCount(code) is > 0 and var drawn)
                return drawn;
            return System.Text.RegularExpressions.Regex.IsMatch(text, @"from your Deck(?: or (?:your )?(?:Graveyard|GY))? to your hand", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? 1 : 0;
        }

        /// <summary>
        /// The replay of a real turn from its snapshot (taken before the draw) and its checkpoints. Their cards we saw this turn are dealt
        /// where they came from: a set card of theirs from the start that turned face-up in its zone is that card; an Extra Deck monster
        /// goes to their Extra Deck; the rest to their hand (beyond the hand's size: on top of their deck, their draw or a search).
        /// Monsters they set that stayed unknown are plain set bodies in their hand. Our own draw is the card our hand really gained.
        /// </summary>
        public static TurnReplay Prepare(SearchView snapshot, bool ours, int realTurn, IReadOnlyList<ReplayCheckpoint> checkpoints,
            IReadOnlyList<string>? rootOptions = null, bool atDecision = false)
        {
            // Every id the real game showed is playable before dealing: a card is dealt under the id it showed (an Omega
            // pre-errata id plays its own script) only once it's registered. Registered after the deal, the same turn dealt
            // the official card or the Omega one depending on what earlier searches had seen (Rescue Cat, Prisma: 2026-11-30).
            SearchHost.Register(snapshot.AllKnownIds().Concat(checkpoints.SelectMany(c => c.View.AllKnownIds())));
            // (Built at a decision: the board as it is then, this turn's state and all; no draw of the turn to come.)
            var v = atDecision ? snapshot.Clone() : snapshot.AtTurnStart();
            // Their deck as we guess it by the last checkpoint, when the guess changed during the turn (2026-12-01: a Blackwing list
            // guessed at the turn's start, Gladiator Beasts once Rescue Cat's recruits showed; Test Tiger then had no Gladiator Beast
            // in the line's deck to summon). Most of the two lists differing: the later read wins.
            if (checkpoints.Count > 0 && checkpoints[^1].View.EnemyDeckRest is { Count: > 0 } latestRest)
            {
                var before = Count(v.EnemyDeckRest);
                int shared = Count(latestRest).Sum(kv => Math.Min(kv.Value, before.GetValueOrDefault(kv.Key)));
                if (shared * 2 < Math.Max(latestRest.Count, v.EnemyDeckRest.Count))
                {
                    v.EnemyDeckRest.Clear();
                    v.EnemyDeckRest.AddRange(latestRest);
                }
            }
            // Our deck at the turn's start holds at least what our first prompt's deck does (only draws leave it before then): a copy
            // the snapshot counted elsewhere comes back (2026-11-30: an Armageddon Knight missing from the deck, so a deck search
            // never offered it).
            if (ours && checkpoints.Count > 0)
            {
                var startDeck = Count(v.OwnDeck);
                foreach (var (code, n) in Count(checkpoints[0].View.OwnDeck))
                    for (int i = startDeck.GetValueOrDefault(code); i < n; i++)
                        v.OwnDeck.Add(code);
            }
            // A face-up Future Fusion whose Fusion Monster turned up on its side this turn: this is its summoning
            // turn, so at the turn's start its counter stood at 1 and the monster is its pick (the rebuild's hook
            // restores them).
            static bool FutureFusion(int code) => SearchHost.Is(code, 77565204);
            void PinFutureFusion(List<ViewCard> spells, Func<SearchView, IEnumerable<ViewCard>> monsters, IEnumerable<ViewCard> startMonsters)
            {
                int at = spells.FindIndex(s => s.Code > 0 && FutureFusion(s.Code) && FaceUp(s.Position) && s.FutureFusionCode <= 0);
                if (at < 0)
                    return;
                var before = startMonsters.Where(m => m.Code > 0).Select(m => Canon(m.Code)).ToList();
                int fusion = checkpoints.SelectMany(cp => monsters(cp.View)).Where(m => m.Code > 0 && FaceUp(m.Position) && ExtraDeckMonster(m.Code))
                    .Select(m => Canon(m.Code)).FirstOrDefault(code => !before.Contains(code));
                // Ours, before it lands: our pick of it in the Standby Phase (Future Fusion's summon asks which one).
                if (fusion <= 0 && ReferenceEquals(spells, v.OwnSpells))
                    fusion = checkpoints.Where(cp => cp.Phase == (int)DuelPhase.Standby && cp.Answer is { Key: var k } && k.StartsWith("pick:"))
                        .Select(cp => Canon(SearchActions.KeyCardId(cp.Answer!.Key))).FirstOrDefault(ExtraDeckMonster);
                if (fusion > 0)
                    spells[at] = spells[at] with { FutureFusionCounter = 1, FutureFusionCode = fusion };
            }
            PinFutureFusion(v.OwnSpells, view => view.OwnMonsters, snapshot.OwnMonsters);
            PinFutureFusion(v.EnemySpells, view => view.EnemyMonsters, snapshot.EnemyMonsters);
            // More known hand cards than their hand holds: the extra are stale (a card we knew of went back to
            // their deck unseen, e.g. a Gladiator Beast's tag-out), so they're dropped; else the replay put them on
            // top of their deck as the turn's draw.
            if (v.EnemyKnownHand.Count > v.EnemyHandCount)
                v.EnemyKnownHand.RemoveRange(v.EnemyHandCount, v.EnemyKnownHand.Count - v.EnemyHandCount);
            v.RealTurn = realTurn;
            // Our turn: engine turn 3 (2 skipped, with its draw), or turn 1 for the duel's first turn (no attacks there). Theirs: engine turn 2.
            v.SkipTurns = !ours ? 1 : realTurn == 1 ? 0 : 2;
            v.FirstTurnOfDuel = ours && realTurn == 1;
            // Find the draw in the opening snapshots. Omega can hide it until Standby,
            // so look past passes while our hand still has no newly identified card.
            int drawn = 0;
            ReplayCheckpoint? drawCheckpoint = null;
            if (ours && !atDecision)
            {
                for (int i = 0; i < checkpoints.Count; i++)
                {
                    var cp = checkpoints[i];
                    if (i > 0 && cp.Phase is not ((int)DuelPhase.Draw or (int)DuelPhase.Standby or (int)DuelPhase.Main1))
                        break;
                    var handBefore = Count(snapshot.OwnHand);
                    var gained = cp.View.OwnHand.Where(id => handBefore.TryGetValue(Canon(id), out int n)
                        ? (handBefore[Canon(id)] = n - 1) < 0 : true).ToList();
                    drawn = gained.FirstOrDefault();
                    // A turn-start poll can predate the final hand update from the prior turn.
                    // Main Phase 1 can open with more cards than one normal draw explains.
                    if (i == 0 && cp.State == BotState.SelectIdleCmd && cp.Phase == (int)DuelPhase.Main1 &&
                        gained.Count > 1 && gained.Count == cp.View.OwnHand.Count - v.OwnHand.Count &&
                        gained.All(v.OwnDeck.Contains))
                    {
                        // Cold Wave resolved late in the previous turn's observed history.
                        if (snapshot.EnemyGrave.TakeLast(2).Any(id => Canon(id) == ColdWave))
                            v.ColdWaveActive = true;
                        foreach (int alreadyHeld in gained.Skip(1))
                        {
                            v.OwnDeck.Remove(alreadyHeld);
                            v.OwnHand.Add(alreadyHeld);
                        }
                    }
                    if (drawn > 0)
                        drawCheckpoint = cp;
                    if (drawn > 0 || !Declined(cp))
                        break;
                }
            }
            if (ours && !atDecision && drawn == 0 && checkpoints.LastOrDefault() is { State: BotState.SelectChain, Phase: (int)DuelPhase.Draw } &&
                rootOptions?.Any(option => SearchActions.DecisionOptionKey(option) == "chain:0@hand") == true &&
                v.OwnDeck.Where(id => (SearchHost.Type(id) & (int)CardType.QuickPlay) != 0).Distinct().Take(2).ToList() is [var quickPlay])
            {
                // The drawn card is concealed, but Omega offers its hand activation.
                // If there is only one Quick-Play Spell in the deck, the prompt identifies it.
                drawn = quickPlay;
            }
            if (drawn > 0)
            {
                if (v.OwnDeck.Contains(drawn) && (v.KnownTop.Count == 0 || v.KnownTop[0] != drawn))
                    v.KnownTop.Insert(0, drawn);
                // Turn 1 draws for real (Omega's rules) but never in the engine's rebuilt turn 1: dealt into the hand as the line starts.
                if (realTurn == 1)
                    v.DrawsAtStart = 1;
            }
            // The rest of our deck's cards that left it this turn, checkpoint by checkpoint: those that went to the graveyard or banished (a mill:
            // Card Trooper, Ryko) next on top in that order; those that went to the hand (a draw effect) as forced draws (the engine moves each
            // to the top just before one of our draws). Searches are picked by what moved (OutcomePick), wherever they are in the deck.
            {
                static Dictionary<int, int> Raw(IEnumerable<int> ids) => ids.Where(id => id > 0).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
                var deck = Raw(snapshot.OwnDeck);
                var hand = Raw(snapshot.OwnHand);
                var gone = Raw(snapshot.OwnGrave.Concat(snapshot.OwnBanished));
                int turnDraw = drawn; // Only skip it at the checkpoint where the opening draw was first observed.
                var mills = new List<int>();
                var unseenFromDeck = new Dictionary<int, int>(); // left the deck, not (yet) seen in the hand, graveyard or banished
                ReplayStep? before = null; // our answer just before this checkpoint
                bool drawPending = false;  // a draw card of ours played whose draw hasn't shown yet
                int playedFromHand = 0;    // a card our answer played from the hand, until it reaches the graveyard
                foreach (var cp in checkpoints)
                {
                    var deckNow = Raw(cp.View.OwnDeck);
                    var handNow = Raw(cp.View.OwnHand);
                    var goneNow = Raw(cp.View.OwnGrave.Concat(cp.View.OwnBanished));
                    // A copy our last answer played from the hand left it: one drawn in its place keeps the count
                    // level. (Counted once the played card has reached the graveyard, not at the very next
                    // checkpoint: that can be its zone prompt, before its draw)
                    if (before is { Key: var played } && played.Contains("@hand") && SearchActions.KeyCardId(played) is > 0 and var playedId)
                        playedFromHand = Canon(playedId);
                    if (playedFromHand > 0 && goneNow.Where(kv => Canon(kv.Key) == playedFromHand).Sum(kv => kv.Value) >
                                              gone.Where(kv => Canon(kv.Key) == playedFromHand).Sum(kv => kv.Value))
                    {
                        foreach (int id in hand.Keys.Where(id => Canon(id) == playedFromHand && hand[id] > 0).Take(1).ToList())
                            hand[id]--;
                        playedFromHand = 0;
                    }
                    // The last draw card of ours played (its draw may come a pick or two later: Pot of Avarice's targets first).
                    if (before?.Key is { } playedKey && !playedKey.StartsWith("card") && SearchActions.KeyCardId(playedKey) is > 0 and var playedCard &&
                        Brains.LineTally.Draws(playedCard))
                        drawPending = true;
                    var answered = before;
                    before = cp.Answer;
                    var forcedNow = new Dictionary<int, int>();
                    // Cards that left the deck at an earlier checkpoint while our hand still showed them hidden (Omega
                    // names a draw a prompt later: Allure of Darkness' two draws, 2026-12-01): drawn once they show in the hand.
                    // (One the deck lists again was never drawn: the view's deck guessed a hidden hand card.)
                    foreach (var (id, n) in unseenFromDeck.ToList())
                        if (deckNow.GetValueOrDefault(id) > deck.GetValueOrDefault(id) &&
                            (unseenFromDeck[id] = n - Math.Min(n, deckNow.GetValueOrDefault(id) - deck.GetValueOrDefault(id))) == 0)
                            unseenFromDeck.Remove(id);
                    foreach (var (id, n) in unseenFromDeck.ToList())
                        for (int left = n; left > 0 && handNow.GetValueOrDefault(id) > hand.GetValueOrDefault(id) + forcedNow.GetValueOrDefault(id); left--)
                        {
                            v.ForcedDraws.Add(id);
                            forcedNow[id] = forcedNow.GetValueOrDefault(id) + 1;
                            if (--unseenFromDeck[id] == 0)
                                unseenFromDeck.Remove(id);
                        }
                    foreach (var (id, n) in deck)
                        for (int left = n - deckNow.GetValueOrDefault(id); left > 0; left--)
                        {
                            if (ReferenceEquals(cp, drawCheckpoint) && turnDraw > 0 && Canon(id) == Canon(turnDraw))
                            {
                                turnDraw = 0;
                                continue;
                            }
                            // (Our own pick of it from the deck is a search, not a draw: counted as one, a later draw effect took it
                            // again (2026-12-10: Gearframe's Machina Force drawn by Pot of Avarice instead of the typhoon).)
                            bool picked = answered?.Key is { } chosen && chosen.StartsWith("pick:") &&
                                chosen[5..].Split('+').Any(k => k.EndsWith(".deck") && k.Split('@')[0] == id.ToString());
                            if (picked && handNow.GetValueOrDefault(id) > hand.GetValueOrDefault(id) + forcedNow.GetValueOrDefault(id))
                                forcedNow[id] = forcedNow.GetValueOrDefault(id) + 1;
                            else if (handNow.GetValueOrDefault(id) > hand.GetValueOrDefault(id) + forcedNow.GetValueOrDefault(id))
                            {
                                v.ForcedDraws.Add(id);
                                forcedNow[id] = forcedNow.GetValueOrDefault(id) + 1;
                            }
                            else if (goneNow.GetValueOrDefault(id) > gone.GetValueOrDefault(id))
                            {
                                mills.Add(id);
                                // (Not one our own pick sent from the deck: Armageddon Knight's choice isn't a mill.)
                                if (answered?.Key is not { } picks || !picks.StartsWith("pick:") ||
                                    !picks[5..].Split('+').Any(k => k.EndsWith(".deck") && k.Split('@')[0] == id.ToString()))
                                    v.ForcedMills.Add(id);
                            }
                            else
                                unseenFromDeck[id] = unseenFromDeck.GetValueOrDefault(id) + 1;
                        }
                    // A draw card that shuffles first (Pot of Avarice: five monsters from the graveyard back into
                    // the deck, then two drawn): the cards drawn may be ones that were in the graveyard a
                    // checkpoint ago, never in the deck we compared.
                    if (drawPending)
                        foreach (var (id, n) in handNow)
                            for (int more = n - hand.GetValueOrDefault(id) - forcedNow.GetValueOrDefault(id);
                                 more > 0 && goneNow.GetValueOrDefault(id) < gone.GetValueOrDefault(id); more--)
                            {
                                v.ForcedDraws.Add(id);
                                drawPending = false;
                            }
                    if (forcedNow.Count > 0)
                        drawPending = false;
                    (deck, hand, gone) = (deckNow, handNow, goneNow);
                }
                // A draw still hidden at the last checkpoint (the root is the draw card's own prompt: Allure of Darkness' banish, its two
                // draws not named yet): the cards that left the deck unseen are the draw.
                if (drawPending)
                    foreach (var (id, n) in unseenFromDeck)
                        for (int i = 0; i < n; i++)
                            v.ForcedDraws.Add(id);
                // Allure of Darkness' banish prompt with a draw Omega never named (2026-12-11): the pick didn't offer it, so it is no
                // DARK monster. A line drawing one offered a third card and missed the decision.
                if (checkpoints.Count > 0 && checkpoints[^1] is { State: BotState.SelectCard, View.OwnHandUnnamed: > 0 and var unoffered } &&
                    checkpoints.Any(c => c.Answer?.Key is { } played && !played.StartsWith("card") &&
                                         SearchActions.KeyCardId(played) is > 0 and var activated && Canon(activated) == CardId.AllureOfDarkness))
                    v.UnofferedDraws = (unoffered, 0x20);
                // Two picked from the deck and summoned one by one: the one the board shows first was summoned first.
                for (int at = 0; at < checkpoints.Count && v.DeckSummonOrder.Count == 0; at++)
                {
                    if (checkpoints[at].Answer?.Key is not { } pick || !pick.StartsWith("pick:"))
                        continue;
                    var both = pick[5..].Split('+').Where(k => k.EndsWith(".deck"))
                        .Select(k => int.TryParse(k.Split('@')[0], out int code) ? code : 0).Where(code => code > 0).Distinct().ToList();
                    if (both.Count != 2)
                        continue;
                    int had(int code, SearchView view) => view.OwnMonsters.Count(m => m.Code == code);
                    var start = checkpoints[at].View;
                    for (int after = at + 1; after < checkpoints.Count; after++)
                    {
                        var arrived = both.Where(code => had(code, checkpoints[after].View) > had(code, start)).ToList();
                        if (arrived.Count == 0)
                            continue;
                        if (arrived.Count == 1)
                            v.DeckSummonOrder.AddRange(new[] { arrived[0], both.First(code => code != arrived[0]) });
                        break;
                    }
                }
                if (mills.Count > 0)
                {
                    // (The turn's draw on top stays, even when a mill took another copy of it: 2026-12-01, Pot of Greed drawn and a second
                    // one milled by Card Trooper; removing both put the mills first and the draw took the milled copy.)
                    int keep = ours && drawn > 0 && v.KnownTop.Count > 0 && Canon(v.KnownTop[0]) == Canon(drawn) ? 1 : 0;
                    foreach (int mill in mills)
                        if (v.KnownTop.FindIndex(keep, id => id == mill) is var at and >= 0)
                            v.KnownTop.RemoveAt(at);
                    v.KnownTop.InsertRange(keep, mills);
                }
            }

            // Our hand cards that went to our graveyard / banished this turn (a discard, Thestalos's random one included): a random pick in the
            // line takes them first (SearchView.RandomPicks), so the replay's random outcomes come out as the real game's did.
            if (checkpoints.Count > 0)
            {
                var handLeft = Count(snapshot.OwnHand);
                var last = checkpoints[^1].View;
                foreach (int id in last.OwnHand)
                    if (handLeft.TryGetValue(Canon(id), out int n) && n > 0)
                        handLeft[Canon(id)] = n - 1;
                var goneBefore = Count(snapshot.OwnGrave.Concat(snapshot.OwnBanished));
                var goneNow = Count(last.OwnGrave.Concat(last.OwnBanished));
                foreach (var (code, n) in handLeft)
                    for (int i = 0; i < Math.Min(n, goneNow.GetValueOrDefault(code) - goneBefore.GetValueOrDefault(code)); i++)
                        v.RandomPicks.Add(code);
                // Their known hand card that went to their graveyard in our turn: our random discard of theirs (Thestalos) took it, not
                // an unseen one (2026-12-04: D.D. Crow, 100 damage; the line discarded a stand-in).
                if (ours)
                {
                    var theirLeft = Count(snapshot.EnemyKnownHand);
                    foreach (int id in last.EnemyKnownHand)
                        if (theirLeft.TryGetValue(Canon(id), out int n) && n > 0)
                            theirLeft[Canon(id)] = n - 1;
                    var theirBefore = Count(snapshot.EnemyGrave.Concat(snapshot.EnemyBanished));
                    var theirNow = Count(last.EnemyGrave.Concat(last.EnemyBanished));
                    foreach (var (code, n) in theirLeft)
                        for (int i = 0; i < Math.Min(n, theirNow.GetValueOrDefault(code) - theirBefore.GetValueOrDefault(code)); i++)
                            v.RandomPicks.Add(code);
                }
            }

            // Their cards seen this turn, beyond what the snapshot already showed, in the order they turned up.
            var known = Count(snapshot.EnemyMonsters.Select(m => m.Code).Concat(snapshot.EnemySpells.Select(s => s.Code))
                .Concat(snapshot.EnemyGrave).Concat(snapshot.EnemyBanished).Concat(snapshot.EnemyKnownHand));
            var setMonsterZones = snapshot.EnemyMonsters.Where(m => m.Code <= 0).Select(m => m.Sequence).ToHashSet();
            var setSpellZones = snapshot.EnemySpells.Where(s => s.Code <= 0).Select(s => s.Sequence).ToHashSet();
            // Their set Ryko we already know: the checkpoint it leaves its zone is its flip, so what turns up then was milled.
            var setRyko = snapshot.EnemyMonsters.Where(m => Canon(m.Code) == CardId.RykoLightswornHunter && !FaceUp(m.Position))
                .Select(m => m.Sequence).ToHashSet();
            int faceDownBefore = snapshot.EnemyMonsters.Count(m => m.Code <= 0 || !FaceUp(m.Position));
            int setSpellsBefore = snapshot.EnemySpells.Count(s => s.Code <= 0 || !FaceUp(s.Position));
            int theirHandBefore = snapshot.EnemyHandCount + (ours || atDecision ? 0 : 1); // their turn: their draw (not at a decision: drawn already)
            var fromHand = new List<int>(); // their cards that came from the hand or a draw / search, in order
            var milled = new List<int>();   // their cards that went from the deck to the graveyard (Ryko's mill), in order
            var spellMilled = new HashSet<int>(); // of those, the ones a mill spell of theirs certainly took (millSet below)
            static int TrooperMills(SearchView view) => view.EnemyMonsters.Where(m => Canon(m.Code) == CardId.CardTrooper && FaceUp(m.Position) &&
                m.Attack is > 400 and <= 1900 && (m.Attack - 400) % 500 == 0).Sum(m => (m.Attack - 400) / 500);
            int trooperMills = TrooperMills(snapshot);
            int kingSearches = 0;
            int kingsSeen = snapshot.EnemyGrave.Count(id => Canon(id) == CardId.KingOfTheSwamp);
            int previousHand = theirHandBefore;
            int previousEnemyLp = snapshot.LifePoints[1];
            // Rescue Cat's two recruits still to turn up: its cost puts it in the graveyard a checkpoint before they arrive.
            int catRecruits = 0;
            // Cards their draw effects drew at earlier checkpoints (Upstart Goblin), before their first mill: the mill takes the cards
            // below those draws (2026-12-01: two Upstarts, then Card Trooper; the Upstarts drew the milled cards).
            int drawsSoFar = 0, drawsLastCheckpoint = 0, drawsBeforeMill = 0;
            int alluresSeen = snapshot.EnemyGrave.Count(id => Canon(id) == CardId.AllureOfDarkness);
            var deckSummoned = new HashSet<int>(); // their monsters that summoned from the deck after coming out of it themselves
            bool rykoFlipped = false; // their set Ryko turned face-up, its mill not seen yet
            var ourMonsters = snapshot.OwnMonsters.Concat(checkpoints.SelectMany(c => c.View.OwnMonsters)).Where(m => m.Code > 0 && m.Owner == 0)
                .Select(m => Canon(m.Code)).ToHashSet();
            foreach (var cp in checkpoints)
            {
                drawsSoFar += drawsLastCheckpoint;
                drawsLastCheckpoint = 0;
                var view = cp.View;
                if (view.EnemyHandCount > previousHand &&
                    view.EnemyGrave.Count(id => Canon(id) == CardId.KingOfTheSwamp) is var kingsInGrave && kingsInGrave > kingsSeen)
                {
                    kingSearches++;
                    kingsSeen = kingsInGrave;
                }
                // Volcanic Shell pays 500 LP before the chain prompt and adds a copy from the deck on resolution.
                if (previousEnemyLp - view.LifePoints[1] == 500 &&
                    view.EnemyGrave.Any(id => Canon(id) == CardId.VolcanicShell) &&
                    !v.EnemyDeckRest.Concat(v.EnemyDeckKnown).Concat(v.EnemyDeckTop).Any(id => Canon(id) == CardId.VolcanicShell))
                    v.EnemyDeckRest.Add(CardId.VolcanicShell);
                previousEnemyLp = view.LifePoints[1];
                previousHand = view.EnemyHandCount;
                int alluresNow = view.EnemyGrave.Count(id => Canon(id) == CardId.AllureOfDarkness);
                bool allureResolved = alluresNow > alluresSeen;
                alluresSeen = alluresNow;
                // Cards they set that we never saw: stand-ins (a plain set body, an inert set card) in their hand, at the point they were set.
                int faceDown = view.EnemyMonsters.Count(m => m.Code <= 0 || !FaceUp(m.Position));
                for (int i = faceDownBefore; i < faceDown; i++)
                    fromHand.Add(SearchView.UnknownSetMonster);
                faceDownBefore = faceDown;
                int setSpells = view.EnemySpells.Count(s => s.Code <= 0 || !FaceUp(s.Position));
                for (int i = setSpellsBefore; i < setSpells; i++)
                    fromHand.Add(SearchView.InertCard);
                setSpellsBefore = setSpells;
                // Cards that left their hand by this checkpoint: what turned up beyond that came from the deck (a mill).
                int handLeft = Math.Max(0, theirHandBefore - view.EnemyHandCount);
                theirHandBefore = view.EnemyHandCount;
                // (Their hand cards we know count too) (Their known hand only as the last checkpoint has it: an
                // earlier one can be stale, a card we thought in their hand that had gone back to their deck
                // unseen)
                // (Not a monster of ours they have taken control of: it isn't one of their cards. 2026-12-10: our Kalut under their Brain
                // Control was dealt into their hand, and the line summoned that copy.)
                var seen = Count(view.EnemyMonsters.Where(m => !(m.Owner == 0 && ourMonsters.Contains(Canon(m.Code)))).Select(m => m.Code)
                    .Concat(view.EnemySpells.Select(s => s.Code)).Concat(view.EnemyGrave)
                    .Concat(view.EnemyBanished).Concat(ReferenceEquals(cp, checkpoints[^1]) ? view.EnemyKnownHand : Enumerable.Empty<int>()));
                // Cards on the field first: they took the cards that left the hand, so what else turned up came
                // from the deck.
                var onField = view.EnemyMonsters.Concat(view.EnemySpells).Where(c => c.Code > 0).Select(c => Canon(c.Code)).ToHashSet();
                // On the field only as the copies that were there as the replay starts: another copy turning up in the graveyard didn't
                // come off the field (2026-12-11: Charge's third mill, a second Gladiator Beast Samnite beside the one standing).
                bool FieldCopiesOnlyOld(int code) =>
                    view.EnemyMonsters.Concat(view.EnemySpells).Count(c => c.Code > 0 && Canon(c.Code) == code) <=
                    snapshot.EnemyMonsters.Concat(snapshot.EnemySpells).Count(c => c.Code > 0 && Canon(c.Code) == code);
                // A searcher or draw card that turned up added unseen cards to their hand, so more cards left it
                // than the count shows. (A monster only counts when it's on the field: its search came with its
                // summon. One that went straight to the graveyard was milled)
                bool bonfireResolved = !ours && seen.GetValueOrDefault(Bonfire) > known.GetValueOrDefault(Bonfire) &&
                    view.EnemyGrave.Any(id => Canon(id) == Bonfire);
                bool battleRecruit = IsBattle(cp.Phase) && handLeft == 0 && !bonfireResolved;
                bool bonfireTargetFound = false;
                if (!ours && seen.GetValueOrDefault(RescueCat) > known.GetValueOrDefault(RescueCat) &&
                    view.EnemyGrave.Any(id => Canon(id) == RescueCat))
                    catRecruits += 2 * (seen[RescueCat] - known.GetValueOrDefault(RescueCat));
                bool rykoMilled = battleRecruit && setMonsterZones.Any(zone =>
                        !view.EnemyMonsters.Any(card => card.Sequence == zone && !FaceUp(card.Position))) &&
                    view.EnemyGrave.Any(id => Canon(id) == CardId.RykoLightswornHunter) &&
                    seen.GetValueOrDefault(CardId.RykoLightswornHunter) > known.GetValueOrDefault(CardId.RykoLightswornHunter);
                if (setRyko.RemoveWhere(zone => !view.EnemyMonsters.Any(card => card.Sequence == zone && !FaceUp(card.Position))) > 0 &&
                    view.EnemyGrave.Any(id => Canon(id) == CardId.RykoLightswornHunter))
                    rykoMilled = true;
                // (Flipped by our attack and shown face-up first: the mill is the next checkpoint with more than one new card of theirs,
                // the same one or a later one. 2026-12-10: a milled Reinforcement of the Army and a milled Pot of Greed counted as a search
                // and a draw, and the cards milled with them were dealt to their hand.)
                rykoFlipped |= view.EnemyMonsters.Any(card => setMonsterZones.Contains(card.Sequence) && FaceUp(card.Position) &&
                    Canon(card.Code) == CardId.RykoLightswornHunter);
                if (rykoFlipped && IsBattle(cp.Phase) && handLeft == 0 && seen.Sum(kv => Math.Max(0, kv.Value - known.GetValueOrDefault(kv.Key))) > 1)
                    (rykoMilled, rykoFlipped) = (true, false);
                foreach (var (code, n) in seen)
                    if (!rykoMilled && n > known.GetValueOrDefault(code) &&
                        ((SearchHost.Type(code) & 0x1) == 0 || onField.Contains(code) && !battleRecruit))
                    {
                        bool leavesToDraw = onField.Contains(code) && DrawsOnLeavingField(code);
                        handLeft += (n - known.GetValueOrDefault(code)) * (leavesToDraw ? 0 : HandGain(code));
                        if (!leavesToDraw)
                            drawsLastCheckpoint += (n - known.GetValueOrDefault(code)) * DrawCount(code);
                    }
                // A new spell of theirs that mills a set number off the top, with exactly that many other cards newly in the graveyard:
                // those are its mill, whatever their hand did (2026-12-10: Charge of the Light Brigade milled the last card it could
                // search, so their hand shrank by one more than expected and two mills were dealt as hand cards).
                var millSet = new HashSet<int>();
                int millSize = seen.Where(kv => (SearchHost.Type(kv.Key) & 0x2) != 0 && kv.Value > known.GetValueOrDefault(kv.Key))
                    .Sum(kv => (kv.Value - known.GetValueOrDefault(kv.Key)) * MillsOffTop(kv.Key));
                // Card Trooper's mill shows on it: 500 ATK over its 400 for each card (2026-12-04: its three were dealt into their hand, so
                // the line drew the wrong card).
                int trooper = TrooperMills(view);
                millSize += Math.Max(0, trooper - trooperMills);
                trooperMills = trooper;
                if (!ours && millSize > 0)
                {
                    var others = seen.Where(kv => !((SearchHost.Type(kv.Key) & 0x2) != 0 && MillsOffTop(kv.Key) > 0) && kv.Value > known.GetValueOrDefault(kv.Key) &&
                                                  (!onField.Contains(kv.Key) || FieldCopiesOnlyOld(kv.Key)) && view.EnemyGrave.Any(id => Canon(id) == kv.Key)).ToList();
                    if (others.Sum(kv => kv.Value - known.GetValueOrDefault(kv.Key)) == millSize)
                    {
                        millSet.UnionWith(others.Select(kv => kv.Key));
                        spellMilled.UnionWith(millSet);
                    }
                }
                // Then a Spell/Trap whose text discards first: it's the one activated, so it claims a vanished set zone
                // before the card it discarded. (Not a monster whose text says "discard": 2026-12-11, a milled Machina Fortress
                // was dealt as the set monster our attack flipped, which was Ryko.)
                foreach (var (code, n) in seen.OrderBy(kv => onField.Contains(kv.Key) ? 0 : 1)
                             .ThenBy(kv => SearchHost.Available && SearchHost.Cards.Get(kv.Key)?.Text is { } text && (SearchHost.Type(kv.Key) & 0x1) == 0 &&
                                           text.Contains("discard", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                             // ...and a Flip monster before other monsters: the set one destroyed face-down is the one whose flip milled
                             // the rest (2026-12-01: Ryko flipped by our attack, Vayu among its mills was dealt as the set card).
                             .ThenBy(kv => (SearchHost.Type(kv.Key) & 0x200000) != 0 ? 0 : 1))
                    for (int extra = n - known.GetValueOrDefault(code); extra > 0; extra--)
                    {
                        known[code] = known.GetValueOrDefault(code) + 1;
                        // Dealt as the id the real game showed, not the official one: a pre-errata card plays its
                        // own script.
                        int dealt = view.EnemyMonsters.Select(m => m.Code).Concat(view.EnemySpells.Select(s => s.Code)).Concat(view.EnemyGrave)
                            .Concat(view.EnemyBanished).Concat(view.EnemyKnownHand).FirstOrDefault(id => id > 0 && Canon(id) == code) is > 0 and var shown &&
                            // ...only an id the card data has: Omega's +20 ids aren't in it.
                            (shown == code || SearchHost.Cards.Get(shown) != null) ? shown : code;
                        if (Token(code))
                            continue;
                        if (ExtraDeckMonster(code))
                        {
                            v.EnemyKnownExtra.Add(dealt);
                            continue;
                        }
                        // (Not a monster that needs a Tribute, face-up in a start set zone while a monster we never saw turned up in their
                        // graveyard: it was Tribute Summoned from the hand over that set monster, the one in the graveyard. 2026-12-01: Caius
                        // over a set Treeborn Frog, dealt as the set Caius.)
                        bool tributedOver = SearchHost.Cards.Get(code) is { Level: >= 5 } &&
                            view.EnemyGrave.Any(id => Canon(id) != code && (SearchHost.Type(Canon(id)) & 0x1) != 0 && SearchHost.Cards.Get(Canon(id)) is { Level: <= 4 } &&
                                Count(view.EnemyGrave).GetValueOrDefault(Canon(id)) > known.GetValueOrDefault(Canon(id)));
                        var monster = tributedOver ? null
                            : view.EnemyMonsters.FirstOrDefault(m => m.Code > 0 && Canon(m.Code) == code && setMonsterZones.Contains(m.Sequence));
                        if (monster != null)
                        {
                            setMonsterZones.Remove(monster.Sequence);
                            int at = v.EnemyMonsters.FindIndex(m => m.Sequence == monster.Sequence);
                            if (at >= 0)
                                v.EnemyMonsters[at] = v.EnemyMonsters[at] with { Code = monster.Code };
                            continue;
                        }
                        var spell = view.EnemySpells.FirstOrDefault(s => s.Code > 0 && Canon(s.Code) == code && setSpellZones.Contains(s.Sequence));
                        if (spell != null)
                        {
                            setSpellZones.Remove(spell.Sequence);
                            int at = v.EnemySpells.FindIndex(s => s.Sequence == spell.Sequence);
                            if (at >= 0)
                                v.EnemySpells[at] = v.EnemySpells[at] with { Code = spell.Code };
                            continue;
                        }
                        // A monster that turned up in their graveyard (or banished), never seen on the field, while
                        // one of their set monsters from the start left its zone: that set monster, destroyed
                        // face-down.
                        if ((SearchHost.Type(code) & 0x1) != 0 && view.EnemyGrave.Concat(view.EnemyBanished).Any(id => Canon(id) == code) &&
                            !view.EnemyMonsters.Any(m => m.Code > 0 && Canon(m.Code) == code) &&
                            setMonsterZones.Where(z => !view.EnemyMonsters.Any(m => m.Sequence == z && (m.Code <= 0 || !FaceUp(m.Position))))
                                .DefaultIfEmpty(-1).First() is var lostZone and >= 0)
                        {
                            setMonsterZones.Remove(lostZone);
                            int at = v.EnemyMonsters.FindIndex(m => m.Sequence == lostZone);
                            if (at >= 0)
                            {
                                v.EnemyMonsters[at] = v.EnemyMonsters[at] with { Code = dealt };
                                continue;
                            }
                        }
                        // A spell/trap that turned up in their graveyard (or banished) while one of their set cards
                        // from the start left its zone: that set card.
                        int vanished = (SearchHost.Type(code) & 0x6) == 0 ? -1
                            : setSpellZones.Where(z => !view.EnemySpells.Any(s => s.Sequence == z && (s.Code <= 0 || !FaceUp(s.Position)))).DefaultIfEmpty(-1).First();
                        if (vanished >= 0 && !view.EnemySpells.Any(s => s.Code > 0 && Canon(s.Code) == code))
                        {
                            setSpellZones.Remove(vanished);
                            int at = v.EnemySpells.FindIndex(s => s.Sequence == vanished);
                            if (at >= 0)
                            {
                                v.EnemySpells[at] = v.EnemySpells[at] with { Code = dealt };
                                continue;
                            }
                        }
                        // Their Allure of Darkness resolving now banished a DARK monster from their hand, maybe one it just drew (the card
                        // itself turned up checkpoints earlier, so its draws aren't counted here).
                        if (allureResolved && (SearchHost.Type(code) & 0x1) != 0 && (SearchHost.Attribute(code) & 0x20) != 0 &&
                            view.EnemyBanished.Any(id => Canon(id) == code))
                        {
                            allureResolved = false;
                            fromHand.Add(dealt);
                            continue;
                        }
                        // In the graveyard or banished with their hand no smaller for it: from the deck.
                        bool gone = view.EnemyGrave.Concat(view.EnemyBanished).Any(id => Canon(id) == code) &&
                                    (!view.EnemyMonsters.Concat(view.EnemySpells).Any(c => c.Code > 0 && Canon(c.Code) == code) ||
                                     millSet.Contains(code)) &&
                                    !view.EnemyKnownHand.Any(id => Canon(id) == code);
                        if (code == CardId.Polymerization && kingSearches > 0 && onField.Contains(code))
                        {
                            kingSearches--;
                            if (!v.EnemyDeckRest.Any(id => Canon(id) == code))
                                v.EnemyDeckRest.Add(dealt);
                            if (handLeft > 0)
                                handLeft--;
                            continue;
                        }
                        // The observed Pyro can be searched and Normal Summoned between checkpoints.
                        if (bonfireResolved && !bonfireTargetFound && onField.Contains(code) &&
                            SearchHost.Cards.Get(code) is { Level: <= 4, Race: (int)CardRace.Pyro })
                        {
                            bonfireTargetFound = true;
                            handLeft = Math.Max(0, handLeft - 1);
                            int rest = v.EnemyDeckRest.FindIndex(id => Canon(id) == code);
                            if (rest >= 0)
                                v.EnemyDeckRest.RemoveAt(rest);
                            v.EnemyDeckKnown.Add(dealt);
                            // The extra card in hand after the draw, Bonfire and Normal Summon
                            // came from Rocket's optional search. Use an eligible hidden target.
                            if (code == VolcanicRocket && view.EnemyHandCount >= snapshot.EnemyHandCount + 1 &&
                                !view.EnemyGrave.Any(id => Canon(id) == BlazeAccelerator) &&
                                !v.EnemyDeckRest.Concat(v.EnemyDeckKnown).Any(id => Canon(id) == BlazeAccelerator))
                                v.EnemyDeckRest.Add(BlazeAccelerator);
                            continue;
                        }
                        if (catRecruits > 0 && onField.Contains(code) &&
                            SearchHost.Cards.Get(code) is { Level: <= 3, Race: (int)CardRace.Beast })
                        {
                            catRecruits--;
                            int rest = v.EnemyDeckRest.FindIndex(id => Canon(id) == code);
                            if (rest >= 0)
                                v.EnemyDeckRest.RemoveAt(rest);
                            v.EnemyDeckKnown.Add(dealt);
                            continue;
                        }
                        if (gone && (handLeft == 0 || millSet.Contains(code)))
                        {
                            if (milled.Count == 0)
                                drawsBeforeMill = drawsSoFar;
                            milled.Add(dealt);
                            continue;
                        }
                        // A monster face-up in Defense Position can't have been Normal Summoned: when a card of theirs in the
                        // graveyard could have summoned it from the deck, it did (2026-12-10: Substitoad into Treeborn Frog,
                        // dealt to their hand, so the line's Substitoad found no Frog).
                        bool defenceFromDeck = (SearchHost.Type(code) & 0x1) != 0 &&
                            view.EnemyMonsters.Any(m => Canon(m.Code) == code && (m.Position & 0x4) != 0) &&
                            view.EnemyGrave.Any(id => SummonsFromDeck(Canon(id), code));
                        // (The monster that summoned it, itself brought out of the deck by another card in the graveyard: One for One
                        // into Substitoad, which then tributed itself.)
                        if (defenceFromDeck)
                            foreach (int summoner in view.EnemyGrave.Select(Canon).Where(id => (SearchHost.Type(id) & 0x1) != 0 && SummonsFromDeck(id, code)))
                                if (view.EnemyGrave.Select(Canon).Any(other => other != summoner && SummonsFromDeck(other, summoner)))
                                    deckSummoned.Add(summoner);
                        if (defenceFromDeck || deckSummoned.Remove(code))
                        {
                            int rest = v.EnemyDeckRest.FindIndex(id => Canon(id) == code);
                            if (rest >= 0)
                                v.EnemyDeckRest.RemoveAt(rest);
                            v.EnemyDeckKnown.Add(dealt);
                            continue;
                        }
                        // A monster face-up now with no card left their hand for it: their effect summoned it from
                        // the deck (a Gladiator Beast tag-out, a recruit). It stays in their deck for that pick.
                        if (handLeft == 0 && (SearchHost.Type(code) & 0x1) != 0 && onField.Contains(code))
                        {
                            // (Already in their deck's rest, from the deck read: that copy is it.)
                            int rest = v.EnemyDeckRest.FindIndex(id => Canon(id) == code);
                            if (rest >= 0)
                                v.EnemyDeckRest.RemoveAt(rest);
                            v.EnemyDeckKnown.Add(dealt);
                            continue;
                        }
                        if (handLeft > 0)
                            handLeft--;
                        fromHand.Add(dealt);
                    }
            }
            // A card they set this turn whose identity we came to know: it was dealt as itself above, so its blank stand-in goes
            // (2026-12-10: their set Icarus Attack and Jar of Greed dealt beside two blanks; the line set all four).
            void DropStandIns(Func<SearchView, IEnumerable<ViewCard>> zone, int standIn)
            {
                var before = zone(snapshot).Select(c => c.Sequence).ToHashSet();
                int identified = checkpoints.SelectMany(cp => zone(cp.View)).Where(c => c.Code > 0 && !FaceUp(c.Position) && !before.Contains(c.Sequence))
                    .Select(c => c.Sequence).Distinct().Count();
                for (; identified > 0 && fromHand.Remove(standIn); identified--) { }
            }
            DropStandIns(view => view.EnemySpells, SearchView.InertCard);
            DropStandIns(view => view.EnemyMonsters, SearchView.UnknownSetMonster);
            // (Dealt cards carry the id the real game showed, an Omega pre-errata id included: compared by card, not id. A raw
            // comparison missed Prisma once an earlier search had registered Omega's Prisma id: no Gyzarus dealt, no Prisma effect.)
            static int TakeOut(List<int> cards, int code)
            {
                int at = cards.FindIndex(id => Canon(id) == code);
                if (at < 0)
                    return 0;
                int id = cards[at];
                cards.RemoveAt(at);
                return id;
            }
            // Cold Wave had to be played before any Main Phase action. If the anonymous
            // draw was left on top ahead of it, the replay could never activate it.
            int coldWave = ours ? 0 : TakeOut(fromHand, ColdWave);
            if (!ours && coldWave == 0)
                coldWave = TakeOut(milled, ColdWave);
            if (coldWave > 0)
            {
                fromHand.Insert(0, coldWave);
                var final = checkpoints[^1].View;
                if (v.EnemyKnownHand.Count + fromHand.Count + milled.Count > v.EnemyHandCount + 1)
                    v.EnemyKnownHand.RemoveAll(id => !final.EnemyKnownHand.Any(card => Canon(card) == Canon(id)));
                if (milled.Count > 0 && v.EnemyKnownHand.Count + fromHand.Count < v.EnemyHandCount + 1)
                {
                    fromHand.Add(milled[0]);
                    milled.RemoveAt(0);
                }
            }
            // A draw spell they played this turn goes ahead of the other cards dealt: it can't be one of the cards it drew
            // (2026-12-10: Allure of Darkness dealt under the Blizzard it drew, so the line never had it to play).
            if (!ours)
            {
                var drawSpells = fromHand.Where(id => (SearchHost.Type(Canon(id)) & 0x2) != 0 && DrawCount(Canon(id)) > 0).ToList();
                foreach (int id in Enumerable.Reverse(drawSpells))
                {
                    fromHand.Remove(id);
                    fromHand.Insert(0, id);
                }
            }
            if (!ours && milled.Any(id => Canon(id) == CardId.GladiatorBeastBestiari) && fromHand.Any(id => Canon(id) == Prisma))
            {
                if (!v.EnemyKnownExtra.Any(id => Canon(id) == CardId.GladiatorBeastGyzarus))
                    v.EnemyKnownExtra.Add(CardId.GladiatorBeastGyzarus);
                if (fromHand.Any(id => Canon(id) == TestTiger) && !v.EnemyDeckKnown.Concat(v.EnemyDeckRest).Any(id => Canon(id) == CardId.GladiatorBeastDarius))
                    v.EnemyDeckRest.Add(CardId.GladiatorBeastDarius);
            }
            if (fromHand.Any(id => Canon(id) == RescueCat))
            {
                int recruitCount = v.EnemyDeckKnown.Concat(v.EnemyDeckRest)
                    .Count(id => SearchHost.Cards.Get(id) is { Level: <= 3, Race: (int)CardRace.Beast });
                for (int i = recruitCount; i < 2; i++)
                    v.EnemyDeckRest.Add(XsaberAirbellum);
            }
            // Their face-up Gladiator Beast gone with no trace (not to the graveyard, banished or the hand): its tag-out shuffled it into
            // the deck and summons another Gladiator Beast from it. The deck dealt from a guessed list (early in the duel: another
            // deck's) may have none, and then the tag-out is never offered (2026-11-30: Samnite's). One stands in.
            if (!ours && GladiatorTagOut(snapshot, checkpoints) is int taggedOut &&
                !v.EnemyDeckRest.Concat(v.EnemyDeckKnown).Concat(v.EnemyDeckTop).Any(id => GladiatorBeast(id) && Canon(id) != taggedOut))
                v.EnemyDeckRest.Add(taggedOut == CardId.GladiatorBeastBestiari ? CardId.GladiatorBeastLaquari : CardId.GladiatorBeastBestiari);
            if (checkpoints.Any(cp => cp.View.EnemySpells.Any(c => Canon(c.Code) == VolcanicEmission && FaceUp(c.Position))) &&
                !v.EnemyDeckRest.Concat(v.EnemyDeckKnown).Any(code => SearchHost.Cards.Get(code)?.Name.StartsWith("Volcanic ", StringComparison.Ordinal) == true))
                v.EnemyDeckRest.Add(CardId.VolcanicShell);
            // Once Black Illusion Ritual is activated, its required monster must be available in hand.
            if (!ours && !v.EnemyKnownHand.Concat(fromHand).Any(id => Canon(id) == Relinquished) &&
                checkpoints.Any(cp => cp.View.EnemySpells.Any(c => Canon(c.Code) == BlackIllusionRitual && FaceUp(c.Position))))
                v.EnemyKnownHand.Add(Relinquished);
            // Their whole hand seen at every look: nothing to guess. They start with that hand, and their deck's top is what turned up
            // since, in order (2026-12-10, the peek on their turn: Pot of Greed's draws and Charge's mills were dealt out of order).
            if (!ours && !atDecision && WholeHandSeen(snapshot, checkpoints))
            {
                v.EnemyKnownHand.Clear();
                v.EnemyKnownHand.AddRange(snapshot.EnemyKnownHand);
                v.EnemyDeckTop.InsertRange(0, CameFromDeck(snapshot, checkpoints));
                return new TurnReplay(v, ours, checkpoints);
            }
            v.EnemyKnownHand.AddRange(fromHand);
            // More cards than their hand holds as the turn starts: the rest came later (their draw, a draw effect, a search), from their deck's
            // top; their turn's draw first (an unknown one when we never saw it), then what was milled, then the rest.
            var later = new List<int>();
            int over = v.EnemyKnownHand.Count - v.EnemyHandCount;
            if (over > 0)
            {
                later.AddRange(v.EnemyKnownHand.Skip(v.EnemyHandCount));
                v.EnemyKnownHand.RemoveRange(v.EnemyHandCount, over);
                // A search spell of theirs used this turn came first, what it fetched after (2026-12-11: Armageddon Knight was dealt as
                // the draw and Reinforcement of the Army below it, so nothing could search).
                var usedBefore = Count(snapshot.EnemyGrave);
                var usedNow = Count(checkpoints[^1].View.EnemyGrave);
                later = later.OrderBy(id => usedNow.GetValueOrDefault(Canon(id)) > usedBefore.GetValueOrDefault(Canon(id)) &&
                    (SearchHost.Type(Canon(id)) & 0x2) != 0 && SearchesDeck(Canon(id)) ? 0 : 1).ToList();
                // (Built at a decision, their turn: those came by their draw effects or searches. Put back on top for a draw, should
                // the deck be shuffled in between: 2026-12-11, Trap Dustshoot's return, then Pot of Greed into the Brain Control.)
                if (!ours && atDecision)
                    v.EnemyForcedDraws.AddRange(later);
            }
            if (milled.Count > 0)
            {
                int afterDraw = ours || atDecision ? 0 : 1;
                if (later.Count < afterDraw)
                    later.Add(SearchView.InertCard);
                // (Below the cards their draw effects drew first: stand-ins where those draws aren't known.)
                int millAt = Math.Max(afterDraw, Math.Min(later.Count, afterDraw + drawsBeforeMill));
                while (millAt < afterDraw + drawsBeforeMill)
                {
                    later.Insert(millAt, SearchView.InertCard);
                    millAt++;
                }
                // A mill spell's cards go in the order the graveyard took them (2026-12-11: Charge's three).
                if (spellMilled.Count > 0)
                {
                    var graveNow = checkpoints[^1].View.EnemyGrave.Select(Canon).ToList();
                    var inOrder = new Queue<int>(milled.Where(id => spellMilled.Contains(Canon(id))).OrderBy(id => graveNow.LastIndexOf(Canon(id))));
                    for (int i = 0; i < milled.Count; i++)
                        if (spellMilled.Contains(Canon(milled[i])))
                            milled[i] = inOrder.Dequeue();
                }
                later.InsertRange(millAt, milled);
                // (Not one a card in their graveyard could have summoned from the deck: Hamster's Ryko came and went between two
                // checkpoints, and it only looks milled.)
                var summoners = checkpoints[^1].View.EnemyGrave.Select(Canon).ToHashSet();
                v.EnemyForcedMills.AddRange(milled.Where(id => spellMilled.Contains(Canon(id)) ||
                    !summoners.Any(from => from != Canon(id) && SummonsFromDeck(from, Canon(id)))));
            }
            v.EnemyDeckTop.InsertRange(0, later);
            // Our picks of their unseen hand cards (Trap Dustshoot's): the stand-ins for their unknown hand are
            // inert spells, so the pick had nothing to take and never came. A plain monster stands in for each card
            // we picked.
            int handPicks = checkpoints.Count(cp => cp.Answer is { Key: var key } && key.StartsWith("pick:") && key[5..].Split('+').Contains("0@hand"));
            for (int i = 0; i < handPicks && v.EnemyKnownHand.Count < v.EnemyHandCount; i++)
                v.EnemyKnownHand.Add(SearchView.UnknownSetMonster);
            return new TurnReplay(v, ours, checkpoints);
        }

        /// <summary>
        /// The search's board built at a decision (2026-12-01, DuelSim/engine-patches/PLAN.md) instead of at the turn's start: the view at
        /// checkpoint <paramref name="from"/> of the turn (<paramref name="turn"/>: every checkpoint so far, the root last) as it is, this
        /// turn's state included, started inside the turn in that checkpoint's phase; only the checkpoints from there on are replayed. The
        /// effects our earlier answers resolved this turn are ghost-resolved onto it (point 4). Needs the modified engine
        /// (OcgDuel.SupportsMidTurn); <see cref="StartCandidates"/> says which checkpoints can be a start.
        /// </summary>
        public static TurnReplay AtDecision(IReadOnlyList<ReplayCheckpoint> turn, int from, bool ours, int realTurn, IReadOnlyList<string>? rootOptions = null,
            SearchView? turnStart = null, AttackUndo undoAttack = AttackUndo.None, int undoSummon = 0, int undoDiscard = 0)
        {
            var at = turn[from];
            var board = at.View.Clone();
            string? undone = null;
            if (undoAttack != AttackUndo.None && (undone = UndoAttack(board, turnStart, undoAttack)) == null)
                throw new InvalidOperationException("no attack in progress to undo");
            if (undoSummon > 0 && (undone = UndoSummon(board, undoSummon, turnStart)) == null)
                throw new InvalidOperationException("no summon to undo");
            if (undoDiscard > 0)
            {
                board.EnemyGrave.RemoveAt(board.EnemyGrave.LastIndexOf(undoDiscard));
                board.EnemyKnownHand.Add(undoDiscard);
                board.EnemyHandCount++;
            }
            var root = turn[^1].View;
            // An attack under way on this board (declared before it, not at a battle command): replayed, so its attacker may attack again.
            // (Omega keeps naming the last attacker to the end of the Battle Phase: a start after that attack ended misses, and the probe
            // goes on to an earlier one.)
            if (at.State != BotState.SelectBattleCmd && board.AttackInProgress is { } a)
            {
                var side = a.Player == 0 ? board.OwnMonsters : board.EnemyMonsters;
                int i = side.FindIndex(m => m.Sequence == a.Attacker.Zone);
                if (i >= 0)
                    side[i] = side[i] with { Attacked = false };
            }
            // Our monsters the decision itself lets attack (a battle command offering their attack) can still attack, whatever the view's
            // flag says (2026-12-01: a multi-attacker's extra attacks come from its summon, which a rebuild can't know).
            if (turn[^1].State == BotState.SelectBattleCmd && rootOptions != null)
            {
                // (As many of a card as offered beyond its copies that haven't attacked: two Gearframes, one attacked, one attack offered.)
                var offered = Count(rootOptions.Where(o => o.StartsWith("attack:", StringComparison.Ordinal)).Select(SearchActions.KeyCardId));
                foreach (var m in board.OwnMonsters.Where(m => m is { Attacked: false, Code: > 0 }))
                    offered[Canon(m.Code)] = offered.GetValueOrDefault(Canon(m.Code)) - 1;
                for (int i = 0; i < board.OwnMonsters.Count; i++)
                    if (board.OwnMonsters[i] is { Attacked: true, Code: > 0 } m && offered.GetValueOrDefault(Canon(m.Code)) > 0)
                    {
                        offered[Canon(m.Code)]--;
                        board.OwnMonsters[i] = m with { Attacked = false };
                    }
            }
            // Our Normal Summon / Set answered earlier this turn: used (the view's flag can lag: 2026-12-01, a Tribute Summon of Thestalos
            // read as unused at the next Main Phase prompt).
            if (ours && turn.Take(from).Any(cp => cp is { State: BotState.SelectIdleCmd, Answer.Key: var k } &&
                    (k.StartsWith($"{(int)MainAction.Summon}:", StringComparison.Ordinal) || k.StartsWith($"{(int)MainAction.SetMonster}:", StringComparison.Ordinal))))
                board.NormalSummonUsed = true;
            if (rootOptions != null)
                AllowOffered(board, from == turn.Count - 1 ? turn[^1].State : BotState.SelectChain, rootOptions, marks: from == turn.Count - 1);
            var tail = turn.Skip(from).ToList();
            // Our attack under way on this board: the battle command that declared it is replayed first (its attacker attacks again).
            if (at.State != BotState.SelectBattleCmd && board.AttackInProgress is { Player: 0 } ours0)
                for (int k = from - 1; k >= 0; k--)
                    if (turn[k] is { State: BotState.SelectBattleCmd, Answer.Key: var attack } && attack.StartsWith("attack:", StringComparison.Ordinal))
                    {
                        if (SearchActions.KeyCardId(attack) == Canon(ours0.Attacker.Code))
                            tail.Insert(0, turn[k]);
                        break;
                    }
            var replay = Prepare(board, ours, realTurn, tail, rootOptions, atDecision: true);
            var v = replay.Start;
            v.MidTurnPhase = EnginePhase(at);
            v.MidTurnPlayer = ours ? 0 : 1;
            v.DrawsAtStart = 0;
            // What the real turn did so far, as of the decision (the line's penalties and rules read it): the root's.
            v.Record = root.Record;
            v.ActivatedThisTurn.Clear();
            v.ActivatedThisTurn.AddRange(root.ActivatedThisTurn);
            v.LylaEffectUsed = root.LylaEffectUsed;
            v.Ghosts.Clear();
            // Earlier turns' first (their order), then this turn's: theirs as far as their cards' moves show them, and ours.
            v.Ghosts.AddRange(board.History.Where(h => !h.Material).OrderBy(h => h.Turn)
                .Select(h => new GhostLink(h.Code, h.Description, h.Targets, h.Player, h.Label)
                    { Turn = h.Turn < realTurn ? h.Turn : 0, TurnPlayer = h.TurnPlayer, Chance = h.Chance, Group = h.Group }));
            v.Ghosts.AddRange(GhostLinks(turn, from));
            // The once-per-turn effects our answers used this turn, on our cards still on the field: spent (the view's mask can lag, as the
            // Normal Summon flag: 2026-12-01, Gearframe's union effect offered again in Main Phase 2).
            foreach (var ghost in v.Ghosts.Where(g => g.Player == 0 && g.Turn == 0 && g.Description >= 16))
                foreach (var side in new[] { v.OwnMonsters, v.OwnSpells })
                {
                    int slot = side.FindIndex(c => c.Code > 0 && Canon(c.Code) == ghost.Code);
                    if (slot >= 0)
                        side[slot] = side[slot] with { UsedEffectMask = side[slot].UsedEffectMask | 1 << (int)(ghost.Description & 15) };
                }
            // (Not the ones the decision offers: AllowOffered.)
            if (from == turn.Count - 1 && rootOptions != null)
                AllowOffered(v, turn[^1].State, rootOptions, marks: true);
            // Their once-per-turn effects used earlier this turn, as far as the windows show.
            foreach (int code in ours ? new HashSet<int>() : UsedIgnitions(turn, from))
                foreach (var side in new[] { v.EnemyMonsters, v.EnemySpells })
                    for (int i = 0; i < side.Count; i++)
                        if (side[i].Code > 0 && Canon(side[i].Code) == code)
                            side[i] = side[i] with { IgnitionUsed = true };
            // Their spells/traps dealt into their hand that the replayed checkpoints show them activating: probed (CorrectHiddenCards).
            var graveAtStart = Count(board.EnemyGrave);
            foreach (int id in v.EnemyKnownHand.Distinct())
                if (id > 0 && (SearchHost.Type(Canon(id)) & 0x6) != 0 && (SearchHost.Type(Canon(id)) & 0x1) == 0 &&
                    tail.Any(cp => cp.View.EnemySpells.Any(s => s.Code > 0 && FaceUp(s.Position) && Canon(s.Code) == Canon(id)) ||
                                   Count(cp.View.EnemyGrave).GetValueOrDefault(Canon(id)) > graveAtStart.GetValueOrDefault(Canon(id))))
                    replay.TheirActivations.Add(id);
            replay.StartedAt = from;
            replay.TurnCheckpoints = turn.Count;
            replay.StartsAfterTheirChain = !ours && from > 0 && FollowsTheirChain(turn[from - 1], at);
            replay.UndoneAttack = undone;
            replay.UndoneTargetZone = undone != null && undoSummon == 0 ? board.AttackInProgress?.Target?.Zone ?? -1 : -1;
            replay.UndoneAttacker = undone != null && undoSummon == 0 ? board.AttackInProgress?.Attacker : null;
            return replay;
        }

        /// <summary>A board built at a decision: their spells/traps in their hand at the start that the replayed checkpoints show them activating
        /// (face-up in a spell/trap zone, or newly in their graveyard), by the id they were dealt as.</summary>
        public List<int> TheirActivations { get; } = new();

        /// <summary>Hidden cards corrected for this build (CorrectHiddenCards), for reports.</summary>
        public List<string> Corrections { get; } = new();

        private const int MaxCorrectionCandidates = 300;

        /// <summary>
        /// Point 3, hidden-card correction (2026-12-02): a card of theirs the replay must activate whose activation can't find what it needs
        /// in the deck we dealt them (their Reinforcement of the Army with no Warrior in the guessed deck). An engine probe on the built board
        /// runs the card's own activation check (its target function, chk 0); when it fails, candidate cards (their possible lists' main-deck
        /// cards, the most played first) go into their deck one at a time until it passes, and the first that does is kept as a card known to
        /// be in their deck. Generic: the card's own script decides what qualifies. Needs the modified engine (silent removal).
        /// </summary>
        public void CorrectHiddenCards(int seed)
        {
            if (!BuiltAtDecision || TheirActivations.Count == 0 || !DuelSim.Engine.OcgDuel.SupportsMidTurn)
                return;
            var pool = Brains.OpponentDeckPredictor.MainDeckPool().Where(SearchHost.Knows).Take(MaxCorrectionCandidates).ToList();
            SearchHost.Register(pool);
            using var engine = new PuzzleEngine(SearchHost.Cards, SearchHost.Scripts, seed);
            foreach (int code in TheirActivations.Distinct())
            {
                var position = Start.Determinize(new Random(seed));
                using var host = engine.Load(engine.PositionLua(position, DuelHost.PuzzleFlags), out var error);
                if (host == null)
                {
                    Corrections.Add($"{OmegaBotWrapper.Logging.CardNames.Get(code)}: probe board rejected ({error})");
                    return;
                }
                int canon = Canon(code);
                if (Environment.GetEnvironmentVariable("DUELSIM_PROBE_TRACE") == "1")
                    Console.Error.WriteLine($"probe: {code} {OmegaBotWrapper.Logging.CardNames.Get(code)}");
                // The engine's own activation check (Effect.IsActivatable: the effect set up as the activating one, then its condition, cost
                // and target; the hand / turn-player rule neglected, since the duel hasn't started). Calling the target function raw crashed the
                // engine (MST's IsExistingTarget reads the activating effect).
                string passes = $"local tc=Duel.GetMatchingGroup(function(c) return c:GetCode()=={code} or c:IsCode({canon}) end,1,LOCATION_HAND,0,nil):GetFirst() " +
                                "assert(tc) local te=tc:GetActivateEffect() assert(te and te:IsActivatable(1,true))";
                // Passes as dealt: nothing to correct.
                if (host.LuaCheck(passes))
                    continue;
                int found = 0;
                foreach (int candidate in pool)
                {
                    host.AddDeckCard(1, candidate);
                    if (host.LuaCheck(passes))
                    {
                        found = candidate;
                        break;
                    }
                    if (!host.RemoveDeckTop(1))
                        break;
                }
                if (found > 0)
                {
                    Start.EnemyDeckKnown.Add(found);
                    Corrections.Add($"{OmegaBotWrapper.Logging.CardNames.Get(code)} needed {OmegaBotWrapper.Logging.CardNames.Get(found)} in their deck");
                }
                else
                    Corrections.Add($"{OmegaBotWrapper.Logging.CardNames.Get(code)}: no card of their lists lets it activate");
                engine.Discard(); // the probe's added cards aren't for the lines
            }
        }

        /// <summary>A board built at a decision with its attack in progress undone (UndoAttack): what was undone, for reports; null otherwise.</summary>
        public string? UndoneAttack { get; private set; }
        /// <summary>The attacker of the undone attack (their attack: the guide declares it again first).</summary>
        public SearchView.BattleCard? UndoneAttacker { get; private set; }
        /// <summary>The zone of the undone attack's restored target, or -1.</summary>
        public int UndoneTargetZone { get; private set; } = -1;

        /// <summary>How an attack in progress is undone: its target restored (a monster that was on the field as the turn began), or as a
        /// direct attack (only its damage back). Omega names no target once it has left, so either can be right: both are probed.</summary>
        public enum AttackUndo { None, RestoreTarget, Direct }

        /// <summary>
        /// Their monsters a checkpoint's window may answer the summon of (their turn, a chain window, no attack in progress): face-up on their
        /// side and not there as the turn began (2026-12-02: their Normal Summon's Torrential Tribute window, with no checkpoint of ours before
        /// the summon). Each is a start variant: that summon undone (UndoSummon), the guide summons it again.
        /// </summary>
        public static List<int> SummonUndos(ReplayCheckpoint cp, SearchView? turnStart, bool ours)
        {
            if (ours || turnStart == null || cp.State != BotState.SelectChain || cp.View.AttackInProgress != null && IsBattle(cp.Phase))
                return new();
            var before = turnStart.EnemyMonsters.Where(m => m.Code > 0).Select(m => (Canon(m.Code), m.Sequence)).ToHashSet();
            return cp.View.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position) && !Token(Canon(m.Code)) && !before.Contains((Canon(m.Code), m.Sequence)))
                .Select(m => m.Code).Distinct().ToList();
        }

        /// <summary>
        /// A window in their turn can open on an effect of theirs that has paid its discard and not resolved, with nothing naming the card
        /// (2026-12-10: Dark Grepher's, Vayu discarded). Start variants with the newest graveyard card back in their hand, beside a monster
        /// of theirs that discards, as it is and with that monster's summon undone too.
        /// </summary>
        private static IEnumerable<(int Summon, int Discard)> DiscardUndos(ReplayCheckpoint cp, SearchView? turnStart, bool ours)
        {
            if (ours || turnStart == null || cp.State != BotState.SelectChain || cp.View.EnemyGrave.Count == 0)
                yield break;
            int last = cp.View.EnemyGrave[^1];
            if (last <= 0 || cp.View.EnemyGrave.Count(id => id == last) <= turnStart.EnemyGrave.Count(id => id == last))
                yield break;
            foreach (var m in cp.View.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position) &&
                         (SearchHost.Cards.Get(Canon(m.Code))?.Text ?? "").Contains("discard 1", StringComparison.OrdinalIgnoreCase)).DistinctBy(m => m.Code))
            {
                yield return (0, last);
                if (SummonUndos(cp, turnStart, ours).Contains(m.Code))
                    yield return (m.Code, last);
            }
        }

        /// <summary>Their summon of this monster undone: back to their hand (an Extra Deck monster to their Extra Deck), their Normal Summon
        /// free again; one summoned by shuffling its materials back has them back on their field. Null: no such monster.</summary>
        private static string? UndoSummon(SearchView board, int code, SearchView? turnStart)
        {
            int at = board.EnemyMonsters.FindIndex(m => m.Code == code && FaceUp(m.Position));
            if (at < 0)
                return null;
            board.EnemyMonsters.RemoveAt(at);
            if (ExtraDeckMonster(Canon(code)))
            {
                board.EnemyKnownExtra.Add(code);
                RestoreShuffledMaterials(board, Canon(code), turnStart);
            }
            else
            {
                board.EnemyKnownHand.Add(code);
                board.EnemyHandCount++;
                board.EnemyNormalSummonUsed = false;
            }
            return $"summon of {OmegaBotWrapper.Logging.CardNames.Get(code)} undone";
        }

        private static readonly System.Text.RegularExpressions.Regex ShuffledMaterials = new(
            @"by (shuffling|returning) the above cards you control (in)?to the Deck", System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly System.Text.RegularExpressions.Regex MaterialPart = new(
            @"^\s*(?:(\d+)\+? )?""([^""]+)""( monsters?)?\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// A Fusion Monster summoned by shuffling its materials into the Deck (Gladiator Beast Gyzarus, Heraklinos): they leave no trace on
        /// the board, so undoing its summon puts them back on their field, as its card text lists them. A monster there at the turn's start
        /// and gone without reaching their graveyard or banished cards is used first, else a card of their dealt deck or hand.
        /// </summary>
        private static void RestoreShuffledMaterials(SearchView board, int fusion, SearchView? turnStart)
        {
            if (SearchHost.Cards.Get(fusion)?.Text is not { } text || !ShuffledMaterials.IsMatch(text))
                return;
            var gone = (turnStart?.EnemyMonsters ?? new()).Where(m => m.Code > 0 && !board.EnemyMonsters.Any(now => Canon(now.Code) == Canon(m.Code)) &&
                    !board.EnemyGrave.Concat(board.EnemyBanished).Any(id => Canon(id) == Canon(m.Code)))
                .Select(m => m.Code).ToList();
            foreach (string part in text.Split((char)10)[0].Split('+'))
            {
                if (MaterialPart.Match(part.Trim()) is not { Success: true } m)
                    return;
                bool archetype = m.Groups[3].Success;
                string name = m.Groups[2].Value;
                bool Fits(int id) => id > 0 && !ExtraDeckMonster(Canon(id)) && (SearchHost.Type(Canon(id)) & 0x1) != 0 &&
                    SearchHost.Cards.Get(Canon(id))?.Name is { } n && (archetype ? n.Contains(name, StringComparison.Ordinal) : n == name);
                for (int count = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 1; count > 0; count--)
                {
                    int zone = Enumerable.Range(0, 5).FirstOrDefault(z => !board.EnemyMonsters.Any(c => c.Sequence == z), -1);
                    if (zone < 0)
                        return;
                    int id = gone.FirstOrDefault(Fits);
                    if (id > 0)
                        gone.Remove(id);
                    else if ((id = board.EnemyDeckRest.FirstOrDefault(Fits)) > 0)
                        board.EnemyDeckRest.Remove(id);
                    else if ((id = board.EnemyDeckKnown.FirstOrDefault(Fits)) > 0)
                        board.EnemyDeckKnown.Remove(id);
                    else
                        return;
                    board.EnemyMonsters.Add(new ViewCard(id, zone, 0x1, 1, false, null, new(), new()));
                }
            }
        }

        /// <summary>The ways a checkpoint's attack in progress can be undone (AtDecision's undoAttack), the target restored first.</summary>
        public static List<AttackUndo> AttackUndos(ReplayCheckpoint cp, SearchView? turnStart) =>
            cp.State == BotState.SelectBattleCmd || cp.View.AttackInProgress == null ? new()
                : new[] { AttackUndo.RestoreTarget, AttackUndo.Direct }.Where(u => UndoAttack(cp.View.Clone(), turnStart, u) != null).ToList();

        /// <summary>
        /// The attack in progress on this board undone, so the replay plays it out again (2026-12-02: their attack's damage, or the destruction
        /// of our monster, already on the board at every checkpoint of ours, while the decision is a trigger of that battle: Gorz, Dupe Frog).
        /// A defending monster that was on the field as the turn began, in the graveyard now and its zone empty, goes back to its zone (the
        /// attack's target); the defender gets back the damage the attack dealt (the attacker's ATK when direct, the difference against a
        /// restored attack-position monster). Null: nothing to undo.
        /// </summary>
        private static string? UndoAttack(SearchView board, SearchView? turnStart, AttackUndo how)
        {
            if (board.AttackInProgress is not { } attack)
                return null;
            var attackers = attack.Player == 0 ? board.OwnMonsters : board.EnemyMonsters;
            var defenders = attack.Player == 0 ? board.EnemyMonsters : board.OwnMonsters;
            var grave = attack.Player == 0 ? board.EnemyGrave : board.OwnGrave;
            var attacker = attackers.FirstOrDefault(m => m.Sequence == attack.Attacker.Zone && m.Code > 0 && Canon(m.Code) == Canon(attack.Attacker.Code));
            if (attacker == null)
                return null;
            int atk = attacker.Attack >= 0 ? attacker.Attack : SearchHost.Available ? SearchHost.Cards.Get(Canon(attacker.Code))?.Attack ?? 0 : 0;
            ViewCard? restored = null;
            if (how == AttackUndo.RestoreTarget && attack.Target == null && turnStart != null)
                foreach (var m in attack.Player == 0 ? turnStart.EnemyMonsters : turnStart.OwnMonsters)
                {
                    if (m.Code <= 0 || defenders.Any(d => d.Sequence == m.Sequence))
                        continue;
                    int at = grave.FindLastIndex(id => Canon(id) == Canon(m.Code));
                    if (at < 0)
                        continue;
                    grave.RemoveAt(at);
                    restored = m with { Attacked = false, ThisTurn = false, Battled = false };
                    defenders.Add(restored);
                    board.AttackInProgress = attack with { Target = new SearchView.BattleCard(m.Code, m.Sequence) };
                    break;
                }
            int damage = restored == null ? (attack.Target == null ? atk : 0)
                : (restored.Position & 0x1) != 0 ? Math.Max(0, atk - (restored.Attack >= 0 ? restored.Attack : SearchHost.Cards.Get(Canon(restored.Code))?.Attack ?? 0)) : 0;
            int defender = attack.Player == 0 ? 1 : 0;
            board.LifePoints[defender] += damage;
            // A face-down Flip monster the attack flipped and left standing: face-down again, so the attack flips it and its effect asks
            // (2026-12-11: Thestalos into our set Super-Nimble Mega Hamster).
            int flipped = -1;
            if (how == AttackUndo.RestoreTarget && restored == null && attack.Target is { } hit && turnStart != null &&
                (SearchHost.Type(Canon(hit.Code)) & (int)CardType.Flip) != 0 &&
                (attack.Player == 0 ? turnStart.EnemyMonsters : turnStart.OwnMonsters).Any(m => m.Sequence == hit.Zone && (m.Position & 0xA) != 0 &&
                    (m.Code <= 0 || Canon(m.Code) == Canon(hit.Code))))
                flipped = defenders.FindIndex(d => d.Sequence == hit.Zone && Canon(d.Code) == Canon(hit.Code) && d.Position == 0x4);
            int recoil = 0;
            if (flipped >= 0)
            {
                // ...and what the attacker's player took against its DEF goes back too (2026-12-11: Armageddon Knight into the Hamster).
                recoil = Math.Max(0, (SearchHost.Cards.Get(Canon(defenders[flipped].Code))?.RealDefense ?? 0) - atk);
                board.LifePoints[attack.Player] += recoil;
                defenders[flipped] = defenders[flipped] with { Position = 0x8 }; // face-down Defense
            }
            else if (restored == null && (damage == 0 || how == AttackUndo.RestoreTarget))
                return null;
            return $"attack of {OmegaBotWrapper.Logging.CardNames.Get(attack.Attacker.Code)} undone" +
                   (restored != null ? $", {OmegaBotWrapper.Logging.CardNames.Get(restored.Code)} back in zone {restored.Sequence}" : "") +
                   (flipped >= 0 ? $", {OmegaBotWrapper.Logging.CardNames.Get(defenders[flipped].Code)} face-down again" : "") +
                   (recoil > 0 ? $", {recoil} recoil back" : "") +
                   (damage > 0 ? $", {damage} damage back" : "");
        }

        /// <summary>
        /// What the real decision offers is allowed on its built board (user, 2026-12-02: when the real game allows an option the simulation
        /// doesn't, the simulation is adjusted): our marks that would rule out a position change, a Normal Summon or Set, or a field effect on
        /// offer are cleared. (Attacks: above, by how many copies are offered.)
        /// </summary>
        private static void AllowOffered(SearchView board, BotState state, IReadOnlyList<string> offered, bool marks)
        {
            // A set card that can be activated wasn't set this turn; a field effect on offer isn't used.
            foreach (string key in offered.Where(o => (o.StartsWith("chain:", StringComparison.Ordinal) || o.StartsWith("bact:", StringComparison.Ordinal)) &&
                                                      (o.Contains("@0.4.") || o.Contains("@0.8."))))
            {
                int code = SearchActions.KeyCardId(key);
                long desc = DescInKey.Match(key) is { Success: true } d && long.TryParse(d.Groups[1].Value, out long parsed) ? parsed : 0;
                for (int i = 0; i < board.OwnSpells.Count; i++)
                    if (board.OwnSpells[i].Code > 0 && Canon(board.OwnSpells[i].Code) == code && !FaceUp(board.OwnSpells[i].Position) && key.Contains($"@0.8.{board.OwnSpells[i].Sequence}"))
                        board.OwnSpells[i] = board.OwnSpells[i] with { ThisTurn = false };
                if (desc >= 16 && marks) // (an earlier start: the set cards only; the rest may change on the way)
                    foreach (var side in new[] { board.OwnMonsters, board.OwnSpells })
                        for (int i = 0; i < side.Count; i++)
                            if (side[i].Code > 0 && Canon(side[i].Code) == code)
                                side[i] = side[i] with { UsedEffectMask = side[i].UsedEffectMask & ~(1 << (int)(desc & 15)) };
            }
            if (state != BotState.SelectIdleCmd)
                return;
            string summon = $"{(int)MainAction.Summon}:", set = $"{(int)MainAction.SetMonster}:", repos = $"{(int)MainAction.Repos}:", activate = $"{(int)MainAction.Activate}:";
            if (offered.Any(o => o.StartsWith(summon, StringComparison.Ordinal) || o.StartsWith(set, StringComparison.Ordinal)))
                board.NormalSummonUsed = false;
            // As many position changes of a card as offered beyond its copies nothing rules out.
            var changes = Count(offered.Where(o => o.StartsWith(repos, StringComparison.Ordinal)).Select(SearchActions.KeyCardId));
            static bool Free(ViewCard m) => m is { Attacked: false, ThisTurn: false, PositionLockEnds: 0 };
            foreach (var m in board.OwnMonsters.Where(m => m.Code > 0 && Free(m)))
                changes[Canon(m.Code)] = changes.GetValueOrDefault(Canon(m.Code)) - 1;
            for (int i = 0; i < board.OwnMonsters.Count; i++)
                if (board.OwnMonsters[i] is { Code: > 0 } m && !Free(m) && changes.GetValueOrDefault(Canon(m.Code)) > 0)
                {
                    changes[Canon(m.Code)]--;
                    board.OwnMonsters[i] = m with { Attacked = false, ThisTurn = false, PositionLockEnds = 0 };
                }
            foreach (string key in offered.Where(o => o.StartsWith(activate, StringComparison.Ordinal) && (o.Contains("@0.4.") || o.Contains("@0.8."))))
                if (DescInKey.Match(key) is { Success: true } m && long.TryParse(m.Groups[1].Value, out long desc) && desc >= 16)
                    foreach (var side in new[] { board.OwnMonsters, board.OwnSpells })
                        for (int i = 0; i < side.Count; i++)
                            if (side[i].Code > 0 && Canon(side[i].Code) == SearchActions.KeyCardId(key))
                                side[i] = side[i] with { UsedEffectMask = side[i].UsedEffectMask & ~(1 << (int)(desc & 15)) };
        }

        private static readonly System.Text.RegularExpressions.Regex IgnitionOncePerTurnText = new(
            @"once per turn(?!, (during either|when|if))[^.]{0,40}?(you can|:)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// Their cards whose once-per-turn effect was used before checkpoint <paramref name="before"/> of their turn. Omega doesn't show their
        /// chain links: a chain window of ours in their Main Phase on an unchanged board was opened by an effect that shows nothing, and when one
        /// face-up card of theirs alone has a once-per-turn effect it's that one (Gale's halving, its target chained to: 2026-12-02, used a
        /// second time in the rebuilt turn).
        /// </summary>
        internal static HashSet<int> UsedIgnitions(IReadOnlyList<ReplayCheckpoint> turn, int before)
        {
            var used = new HashSet<int>();
            for (int i = 1; i < before && i < turn.Count; i++)
            {
                if (turn[i] is not { State: BotState.SelectChain } window || turn[i - 1] is not { State: BotState.SelectChain, Answer.Key: "pass" } previous ||
                    window.Phase != previous.Phase || window.Phase is not ((int)DuelPhase.Main1 or (int)DuelPhase.Main2) || !SearchHost.Available ||
                    Key(BotState.SelectChain, window.View) != Key(BotState.SelectChain, previous.View))
                    continue;
                var could = window.View.EnemyMonsters.Concat(window.View.EnemySpells).Where(c => c.Code > 0 && FaceUp(c.Position)).Select(c => Canon(c.Code)).Distinct()
                    .Where(code => SearchHost.Cards.Get(code)?.Text is { } text && IgnitionOncePerTurnText.IsMatch(text)).ToList();
                if (could.Count == 1)
                    used.Add(could[0]);
            }
            return used;
        }

        /// <summary>
        /// The latest start whose lines reach the decision (StartCandidates; per start the board as it is, then its attack in progress undone,
        /// then each summon of theirs undone), as live and replay-check both choose it. <paramref name="probe"/> plays a few lines and says how
        /// many reached the decision and why the others didn't. Null: none (Tried says why).
        /// </summary>
        public static (TurnReplay? Replay, List<string> Tried, int Candidates) FindStart(IReadOnlyList<ReplayCheckpoint> turn, SearchView turnStart, bool ours, int realTurn,
            IReadOnlyList<string>? options, bool blankNextDraw, int maxBack, Func<TurnReplay, ProbeResult> probe)
        {
            var tried = new List<string>();
            var candidates = StartCandidates(turn, maxBack);
            // A chain window no start reaches with its exact answers: again, its board adjusted to what the real game offers.
            foreach (bool tolerant in turn[^1].State == BotState.SelectChain ? new[] { false, true } : new[] { false })
            foreach (int from in candidates)
            {
                var variants = AttackUndos(turn[from], turnStart).Prepend(AttackUndo.None).Select(u => (Attack: u, Summon: 0, Discard: 0))
                    .Concat(SummonUndos(turn[from], turnStart, ours).Select(code => (Attack: AttackUndo.None, Summon: code, Discard: 0)))
                    .Concat(DiscardUndos(turn[from], turnStart, ours).Select(d => (Attack: AttackUndo.None, d.Summon, d.Discard)));
                foreach (var (undo, summon, discard) in variants)
                {
                    var replay = AtDecision(turn, from, ours, realTurn, options, turnStart, undo, summon, discard);
                    replay.Start.BlankNextDraw = blankNextDraw;
                    replay.Tolerant = tolerant;
                    replay.CorrectHiddenCards(from + 1);
                    var (reached, why) = ProbeAndAdjust(replay, options, probe);
                    if (reached > 0)
                        return (replay, tried, candidates.Count);
                    tried.Add($"checkpoint {from + 1}/{turn.Count} ({turn[from].State}, phase 0x{turn[from].Phase:x}" +
                              $"{(undo != AttackUndo.None ? $", attack undone ({undo})" : "")}{(summon > 0 ? $", summon of {summon} undone" : "")}{(discard > 0 ? $", discard of {discard} undone" : "")}{(tolerant ? ", options adjusted" : "")}): {why}");
                }
            }
            return (null, tried, candidates.Count);
        }

        /// <summary>A start's probe: the lines that reached the decision (why the others didn't), the moves it offered that the real game doesn't
        /// (Extras) and those it lacks (Lacks).</summary>
        public sealed record ProbeResult(int Reached, string Why, IReadOnlyCollection<string> Extras, IReadOnlyCollection<string> Lacks);

        /// <summary>The decision counts as reached on its board whatever its chain answers, which are then adjusted (FindStart's second pass).</summary>
        public bool Tolerant { get; private set; }

        /// <summary>Plays the probe lines and adjusts the board to the real decision's moves, up to three times: what it lacks is allowed, what it
        /// has beyond them is taken out. A chain window must end up with every real answer.</summary>
        public static (int Reached, string Why) ProbeAndAdjust(TurnReplay replay, IReadOnlyList<string>? options, Func<TurnReplay, ProbeResult> probe)
        {
            var result = probe(replay);
            for (int round = 0; round < 3 && result.Reached > 0 && options != null && result.Extras.Count + result.Lacks.Count > 0; round++)
            {
                int before = replay.Start.Forbidden.Count + replay.Start.Allowed.Count;
                bool summonUsed = replay.Start.NormalSummonUsed;
                replay.Forbid(result.Extras, options);
                foreach (string key in result.Lacks)
                    if ((key.StartsWith("chain:", StringComparison.Ordinal) || key.StartsWith("bact:", StringComparison.Ordinal) ||
                         key.StartsWith($"{(int)MainAction.Activate}:", StringComparison.Ordinal)) && !replay.Start.Allowed.Contains(key))
                    {
                        replay.Start.Allowed.Add(key);
                        replay.LetIn.Add(key);
                    }
                if (replay.Start.Forbidden.Count + replay.Start.Allowed.Count == before && replay.Start.NormalSummonUsed == summonUsed)
                    break; // nothing more to adjust: extras are still never answers of the decision itself
                result = probe(replay);
            }
            if (result.Reached > 0 && replay.Checkpoints[^1].State == BotState.SelectChain && result.Lacks.Count > 0)
                return (0, $"the window lacks {string.Join(", ", result.Lacks)}");
            return (result.Reached, result.Why);
        }

        /// <summary>What was made available on the rebuilt board because the real game offers it, for reports.</summary>
        public List<string> LetIn { get; } = new();

        /// <summary>What was taken off the rebuilt board because the real game doesn't offer it, for reports.</summary>
        public List<string> TakenOut { get; } = new();

        /// <summary>
        /// Moves the rebuilt decision offers and the real one doesn't (user, 2026-12-02: fix the simulation without that being possible and plan
        /// again): no Normal Summon or Set on offer at all while the board has one = it's used; any other is ruled out for the turn. (An
        /// effect in the Battle Phase isn't: its moment may come later in it.)
        /// </summary>
        private void Forbid(IReadOnlyCollection<string> extras, IReadOnlyList<string> options)
        {
            static bool Summons(string key) => key.StartsWith($"{(int)MainAction.Summon}:", StringComparison.Ordinal) ||
                                               key.StartsWith($"{(int)MainAction.SetMonster}:", StringComparison.Ordinal);
            bool used = !options.Any(Summons) && Start.MidTurnPlayer == 0 && extras.Any(Summons) && Checkpoints[^1].State == BotState.SelectIdleCmd;
            foreach (string key in extras)
            {
                string loose = SearchActions.LooseKey(key);
                if (used && !Start.NormalSummonUsed && Summons(key))
                {
                    TakenOut.Add("the Normal Summon");
                    continue;
                }
                if (key.StartsWith("bact:", StringComparison.Ordinal) || key.StartsWith("chain:", StringComparison.Ordinal) || key is "end" or "pass" || Start.Forbidden.Any(f => SearchActions.LooseKey(f) == loose))
                    continue;
                Start.Forbidden.Add(key);
                TakenOut.Add(key);
            }
            if (used)
                Start.NormalSummonUsed = true;
        }

        /// <summary>The checkpoints a board can be built at, latest first (the root itself first), at most <paramref name="max"/>: those in a phase
        /// the engine can start in, with no chain open on the board (NotAStart). Prompts only asked while something resolves (a card, zone,
        /// position or option pick) come after all the others: a built board can't open on one, and a long run of them (Future Fusion's
        /// materials one at a time) used up every try before the command that began it.</summary>
        public static List<int> StartCandidates(IReadOnlyList<ReplayCheckpoint> turn, int max = 8)
        {
            var open = new List<int>();
            var resolving = new List<int>();
            for (int j = turn.Count - 1; j >= 0 && open.Count < max; j--)
                if (EnginePhase(turn[j]) != 0 && NotAStart(turn[j]) == null)
                    (turn[j].State is BotState.SelectCard or BotState.SelectUnselectCard or BotState.SelectTribute or BotState.SelectSum or
                         BotState.SelectPlace or BotState.SelectDisfield or BotState.SelectPosition or BotState.SelectOption
                        ? resolving : open).Add(j);
            return open.Concat(resolving.Take(max - open.Count)).ToList();
        }

        /// <summary>Why a checkpoint's board can't be a start, or null: a chain is open on it (their link reported, or a Normal or Quick-Play
        /// Spell, a Normal or Counter Trap face-up in a spell/trap zone: such a card is there only while it's on a chain).</summary>
        public static string? NotAStart(ReplayCheckpoint cp)
        {
            if (cp.ChainCard > 0)
                return $"their {OmegaBotWrapper.Logging.CardNames.Get(cp.ChainCard)} is on a chain";
            foreach (var s in cp.View.OwnSpells.Concat(cp.View.EnemySpells))
                if (s.Code > 0 && FaceUp(s.Position) && SearchHost.Type(Canon(s.Code)) is var type && (type & 0x6) != 0 && (type & 0x1) == 0 &&
                    (type & (0x20000 | 0x40000 | 0x80000 | 0x1000000)) == 0)
                    return $"{OmegaBotWrapper.Logging.CardNames.Get(s.Code)} is face-up on a chain";
            return null;
        }

        /// <summary>The engine phase a checkpoint's board starts in (open): its own; Omega's Battle Phase (any step) as the Battle Step. 0: none.</summary>
        public static uint EnginePhase(ReplayCheckpoint cp) => cp.Phase switch
        {
            (int)DuelPhase.Draw => 0x01,
            (int)DuelPhase.Standby => 0x02,
            (int)DuelPhase.Main1 => 0x04,
            (int)DuelPhase.Main2 => 0x100,
            (int)DuelPhase.End => 0x200,
            _ when IsBattle(cp.Phase) || cp.Phase is (int)DuelPhase.Damage or (int)DuelPhase.DamageCal => 0x10,
            _ => 0,
        };

        private static readonly System.Text.RegularExpressions.Regex DescInKey = new(@":(\d+)$");
        private static readonly System.Text.RegularExpressions.Regex FieldPick = new(@"^(\d+)@\d+\.(4|8)\.\d+$");

        /// <summary>
        /// Our chain links that resolved before checkpoint <paramref name="before"/> (the answers that activated a card: a chain answer, a
        /// Main Phase activation), each with its effect (the answer's description) and its targets (the field cards our picks right after
        /// it took). Their links aren't known: Omega doesn't say which card a chain link of theirs is, nor its effect.
        /// </summary>
        public static List<GhostLink> GhostLinks(IReadOnlyList<ReplayCheckpoint> turn, int before)
        {
            var links = new List<GhostLink>();
            for (int i = 0; i < before && i < turn.Count; i++)
            {
                if (turn[i].Answer is not { Key: var key } ||
                    !(key.StartsWith("chain:", StringComparison.Ordinal) || key.StartsWith($"{(int)MainAction.Activate}:", StringComparison.Ordinal)))
                    continue;
                int code = SearchActions.KeyCardId(key);
                if (code <= 0)
                    continue;
                long desc = DescInKey.Match(key) is { Success: true } m && long.TryParse(m.Groups[1].Value, out long d) ? d : 0;
                var targets = new List<int>();
                for (int k = i + 1; k < before; k++)
                {
                    if (turn[k].State is BotState.SelectPlace or BotState.SelectPosition or BotState.SelectDisfield)
                        continue;
                    // The exact key: Key has no zones ("pick:75498415@*"), and the targets are read from the zone.
                    if (turn[k].Answer is not { } picked || (picked.Exact ?? picked.Key) is not { } pick || !pick.StartsWith("pick:", StringComparison.Ordinal))
                        break;
                    foreach (var part in pick[5..].Split('+'))
                        if (FieldPick.Match(part) is { Success: true } p && int.TryParse(p.Groups[1].Value, out int target))
                            targets.Add(Canon(target));
                }
                links.Add(new GhostLink(code, desc, targets, 0, $"{OmegaBotWrapper.Logging.CardNames.Get(code)} ({key})"));
            }
            return links;
        }

        /// <summary>Where the board was built, for reports: at the decision, or n checkpoints before it.</summary>
        public string DescribeBuild() =>
            !BuiltAtDecision ? DescribeStart()
            : (StartedAt == TurnCheckpoints - 1 ? "built at the decision" : $"built {TurnCheckpoints - 1 - StartedAt} checkpoint(s) before the decision") +
              $" (checkpoint {StartedAt + 1} of {TurnCheckpoints}, {Checkpoints[0].State} in phase 0x{Checkpoints[0].Phase:x}; engine phase 0x{Start.MidTurnPhase:x}" +
              $"{(Start.Ghosts.Count > 0 ? $"; ghosts: {string.Join(", ", Start.Ghosts.Select(g => g.Label))}" : "")}" +
              $"{(Corrections.Count > 0 ? $"; hidden cards: {string.Join(", ", Corrections)}" : "")}" +
              $"{(TakenOut.Count > 0 ? $"; not possible in the real game, taken out: {string.Join(", ", TakenOut.Distinct())}" : "")}" +
              $"{(LetIn.Count > 0 ? $"; possible in the real game, allowed: {string.Join(", ", LetIn.Distinct())}" : "")}" +
              $"{(UndoneAttack != null ? $"; {UndoneAttack}" : "")})";

        /// <summary>One line: rebuild, replay to the last checkpoint. The engine duel is dropped after it (the line stops mid-turn).</summary>
        /// <summary>DuelSim replay-check --trace on an audit: the line's card moves and every prompt with its answer.</summary>
        public Action<string>? Trace { get; set; }

        public ReplayRun Play(PuzzleEngine engine, Random rng)
        {
            var position = Start.Determinize(rng);
            var host = engine.Load(engine.PositionLua(position, Start.FirstTurnOfDuel ? DuelHost.PuzzleFlags & ~0x02UL : DuelHost.PuzzleFlags, DeckBeforeGraveForReturn), out var error);
            if (host == null)
                return new ReplayRun(0, $"the engine rejected the position: {error}", 0);
            try
            {
                host.SetLifePoints(position.LifePoints[0], position.LifePoints[1]);
                if (Trace != null)
                    host.Event += Trace;
                return Run(host, rng);
            }
            catch (Exception ex)
            {
                return new ReplayRun(0, $"replay failed: {ex.Message}", 0);
            }
            finally
            {
                host.Dispose();
                engine.Discard();
            }
        }

        private static ReplayRun Miss(int at, string why) => new(at, why, at);

        private ReplayRun Run(DuelHost host, Random rng)
        {
            var cursor = new Cursor(this);
            int prompts = 0;
            Prompt? prompt;
            while ((prompt = host.NextPrompt(RebuiltTurn + 1)) != null)
            {
                if (++prompts > MaxPrompts)
                    return Miss(cursor.Next, "over 3000 prompts (a loop)");
                if (prompt.Attempts > 0)
                {
                    int fallback = prompt.Attempts - 1;
                    if (fallback >= prompt.Fallbacks.Count)
                        return Miss(cursor.Next, $"no valid answer to {prompt.State}");
                    host.Respond(prompt, prompt.Fallbacks[fallback]);
                    continue;
                }
                int before = cursor.Next;
                var (packet, _, miss) = cursor.Step(prompt, host, rng);
                if (miss != null)
                    return Miss(cursor.Next, miss);
                Trace?.Invoke($"    [p{prompt.Player} {prompt.State} 0x{host.Phase:x} cp{before + 1}->{cursor.Next + 1}] answer {BitConverter.ToString(packet!)}" +
                              (prompt.Data is IdleCmdData idle ? $" of {string.Join(" ", SearchActions.Idle(idle).Select(o => $"{o.Key}={BitConverter.ToString(SearchActions.Packet(o.Response))}"))}" :
                               prompt.Data is SelectChainData chain ? $" of {string.Join(" ", SearchActions.ChainOptionKeys(chain))}" :
                               prompt.Data is SelectCardData pick ? $" of {string.Join(" ", (pick.SelectableCards ?? Array.Empty<DynamicCard>()).Select(c => c.ID))}" : ""));
                Mcts.Answer(host, prompt, packet!);
                if (cursor.Done)
                    return new ReplayRun(Checkpoints.Count, null, -1);
            }
            return cursor.TurnEnded(host) is { } why ? Miss(cursor.Next, why) : new ReplayRun(Checkpoints.Count, null, -1);
        }

        /// <summary>
        /// Where a replayed line is (which checkpoint comes next) and the answer to each prompt on the way: the audit's lines and the search's
        /// lines from the turn's start (Mcts.FromTurnStart) alike. With <see cref="IsRoot"/>, the last checkpoint is the decision being
        /// searched (no answer recorded yet): reaching it is the root.
        /// </summary>
        internal sealed class Cursor
        {
            private readonly TurnReplay _r;
            private int _next, _extra;
            private readonly MctsPolicy.LineState _line = new();
            private readonly Dictionary<int, int> _attacked = new();
            private SearchView.BattleAttack? _lastAttack;
            private SearchView.BattleCard? _declaredAttacker;
            private readonly List<string> _moves = new();

            public Cursor(TurnReplay replay)
            {
                _r = replay;
                TheirSummoning = null;
            }

            /// <summary>The next checkpoint to reach (index).</summary>
            public int Next => _next;
            /// <summary>Every recorded answer replayed.</summary>
            public bool Done => _next >= _r.Checkpoints.Count;
            /// <summary>The searched decision (a prompt of ours whose board is the last checkpoint's): also its options must be the real ones.</summary>
            public Func<Prompt, DuelHost, bool>? IsRoot { get; init; }
            /// <summary>Why this prompt isn't the root (its key against the root's), for the miss message.</summary>
            public Func<Prompt, DuelHost, string?>? RootMismatch { get; init; }

            /// <summary>The line's turn ended: null when every checkpoint left only declined (the engine gave no window), else why it's a miss.</summary>
            public string? TurnEnded(DuelHost host) =>
                host.Result == null && IsRoot == null && _r.Checkpoints.Skip(_next).All(Declined) ? null
                    : (host.Result is { } r ? $"the duel ended ({r.Reason})" : $"turn {_r.RebuiltTurn} ended before checkpoint {_next + 1}") + _r.TheirTrail(host, _moves, _next);

            /// <summary>This prompt's answer (Packet), or the root reached (Root), or why the line left the real game (Miss).</summary>
            public (byte[]? Packet, bool Root, string? Miss) Step(Prompt prompt, DuelHost host, Random rng)
            {
                var checkpoints = _r.Checkpoints;
                if (host.Turn != _r.RebuiltTurn)
                    return (Mcts.Passive(prompt) ?? MctsPolicy.Answer(prompt, rng, _line, host), false, null);
                var activeAttack = CurrentAttack(host);
                if (activeAttack != null)
                    _lastAttack = activeAttack;
                // Their declared attack whose target is already gone (destroyed by the battle, its triggers asking now): no target to name, but
                // it's still that attack.
                else if (host.Attacking && host.IsOpponentAttacking(0) && _declaredAttacker is { } declaredBy && _lastAttack?.Attacker != declaredBy)
                    _lastAttack = new(1, declaredBy, null);
                if (prompt.Player == 0)
                {
                    // Omega gives us more windows on one board than the engine does (2026-12-02: three windows in our attack, the root the
                    // third; the engine gave fewer): when everything left before the root is a pass on the root's own board, a window that
                    // is the root is the root.
                    if (IsRoot != null && prompt.Data is SelectChainData && _next <= checkpoints.Count - 1 &&
                        checkpoints[^1] is { State: BotState.SelectChain, Answer: null } rootWindow)
                    {
                        string rootBoard = Key(BotState.SelectChain, rootWindow.View);
                        bool samePasses = true;
                        for (int i = _next; i < checkpoints.Count - 1 && samePasses; i++)
                            samePasses = checkpoints[i] is { State: BotState.SelectChain, Answer.Key: "pass" } pass &&
                                         _r.SameCheckpointBoard(Key(BotState.SelectChain, pass.View), rootBoard, rootWindow.Phase);
                        // The same when their monster has since left in the line (a tag-out's own window): the passes still unmatched are on
                        // the board before it, which can't come again. Only once the line has made every attack they show.
                        if (!samePasses && rootWindow.View.AttackInProgress == null && IsBattle(rootWindow.Phase) && IsBattle(host.Phase))
                        {
                            var left = checkpoints.Skip(_next).Take(checkpoints.Count - 1 - _next).ToList();
                            samePasses = left.All(c => c is { State: BotState.SelectChain, Answer.Key: "pass", ChainCard: <= 0 }) &&
                                         left.Where(c => c.View.AttackInProgress is { Player: 1 })
                                             .Select(c => c.View.AttackInProgress!.Value.Attacker).Distinct()
                                             .GroupBy(a => Canon(a.Code)).All(g => _attacked.GetValueOrDefault(g.Key) >= g.Count());
                        }
                        // The root is in an attack the line is making, and everything unmatched is a pass from before it that the engine
                        // never offered (2026-12-10: Omega's Battle Start window, then their attack and Skill Successor).
                        if (!samePasses && rootWindow.View.AttackInProgress != null && SameAttack(rootWindow.View, activeAttack))
                            samePasses = checkpoints.Skip(_next).Take(checkpoints.Count - 1 - _next)
                                .All(c => c is { State: BotState.SelectChain, Answer.Key: "pass", ChainCard: <= 0 } && c.View.AttackInProgress == null);
if (samePasses && SameChainLink(rootWindow, host) && IsRoot(prompt, host))
                        {
                            _next = checkpoints.Count - 1;
                            return (null, true, null);
                        }
                    }
                    if (prompt.Data is IdleCmdData)
                    {
                        while (_next < checkpoints.Count - 1 &&
                               checkpoints[_next] is { State: BotState.SelectChain, Answer.Key: "pass" } passed &&
                               passed.View.AttackInProgress == null &&
                               passed.Phase <= host.Phase && _r.SameCheckpointBoard(Key(BotState.SelectChain, host),
                                   Key(BotState.SelectChain, passed.View), passed.Phase))
                        {
                            _next++;
                            _extra = 0;
                        }
                        // Omega's chain window after a chain resolved in our turn, the engine's Main Phase prompt in its place
                        // (2026-12-01: Jar of Greed chainable after Allure of Darkness): the root itself (Mcts.ChainWindowFromIdle),
                        // or a window the real game chained a card in: that card's activation here.
                        if (checkpoints[_next] is { State: BotState.SelectChain, ChainCard: <= 0 } window && window.View.AttackInProgress == null &&
                            window.Phase == host.Phase && host.TurnPlayer == 0)
                        {
                            if (_next == checkpoints.Count - 1 && window.Answer == null && IsRoot != null && IsRoot(prompt, host))
                                return (null, true, null);
                            if (window.Answer is { Key: var chained } && chained.StartsWith("chain:", StringComparison.Ordinal) &&
                                _r.SameCheckpointBoard(Key(BotState.SelectChain, host), Key(BotState.SelectChain, window.View), window.Phase) &&
                                SearchActions.Idle((IdleCmdData)prompt.Data).FirstOrDefault(o => o.Response.Action == MainAction.Activate &&
                                    SearchHost.Is(SearchActions.KeyCardId(o.Key), SearchActions.KeyCardId(chained))) is { } activation)
                            {
                                _next++;
                                _extra = 0;
                                return (SearchActions.Packet(activation.Response), false, null);
                            }
                        }
                    }
                    int k = _r.Match(prompt, host, _next, activeAttack, _lastAttack);
                    if (k >= 0)
                    {
                        var cp = checkpoints[k];
                        if (cp.Answer == null)
                        {
                            if (IsRoot != null && k == checkpoints.Count - 1 && IsRoot(prompt, host))
                            {
                                _next = k;
                                return (null, true, null);
                            }
                            if (IsRoot != null && Mcts.Passive(prompt) is { } notYet && _extra++ < MaxExtraPerGap)
                                return (notYet, false, null);
                            return (null, false, k == checkpoints.Count - 1 && RootMismatch?.Invoke(prompt, host) is string why
                                ? $"the decision's own prompt, but not the root: {why}" : "no recorded answer");
                        }
                        if (ReplayKeys.Packet(prompt.Data, cp.Answer) is not { } packet)
                        {
                            // A pick Omega asked one card at a time (select/unselect) and the engine all at once (a
                            // sum: Machina Fortress's discard, fusion materials): the cards that really moved, and
                            // Omega's other prompts of that pick are passed.
                            if (Mcts.IsPick(prompt.State) && prompt.State != cp.State)
                            {
                                int after = k;
                                while (after < checkpoints.Count && checkpoints[after].State == cp.State)
                                    after++;
                                // The root itself is a later card of this pick: the engine's sum prompt is the root, our earlier
                                // cards in every answer (RootSumPrePicks).
                                if (after >= checkpoints.Count && prompt.Data is SelectSumData && _r.RootSumPrePicks.Count > 0 &&
                                    IsRoot != null && IsRoot(prompt, host))
                                {
                                    _next = checkpoints.Count - 1;
                                    return (null, true, null);
                                }
                                if (_r.OutcomePick(prompt.Data, host, Math.Min(after, checkpoints.Count - 1), 0) is { } whole)
                                {
                                    _next = after;
                                    _extra = 0;
                                    return (whole, false, null);
                                }
                            }
                            // The same board, but not the window the real game answered: declined, and the
                            // checkpoint waits for the next one.
                            if (Mcts.Passive(prompt) is { } wait && _extra++ < MaxExtraPerGap)
                                return (wait, false, null);
                            return (null, false, $"our answer ({cp.Answer.Label}) not on offer at {prompt.State}{(prompt.Data is SelectOptionData { Options: { } offered } ? $" (offered: {string.Join(',', offered)})" : "")}");
                        }
                        if (prompt.Data is BattleCmdData ourBattle && cp.Answer.Key.StartsWith("attack:", StringComparison.Ordinal))
                        {
                            // The sent answer can name a different attacker from the one Omega used. Prefer
                            // the following attack window's observation over the rebuilt zone order.
                            // (The next battle command too: Omega's battle header still names the attacker it used there, the only
                            // record when no window came in between: 2026-11-30, a 1700 attacker used for our Armageddon Knight.)
                            var following = checkpoints.Skip(k + 1).TakeWhile(next => next.State != BotState.SelectBattleCmd).ToList();
                            if (checkpoints.Skip(k + 1 + following.Count).FirstOrDefault() is { State: BotState.SelectBattleCmd } nextCommand)
                                following.Add(nextCommand);
                            // (Not the header this checkpoint already showed: the previous attack, still named until a new one.)
                            var shown = checkpoints[k].View.AttackInProgress;
                            var nextAttack = following.Select(next => next.View.AttackInProgress)
                                .FirstOrDefault(attack => attack is { Player: 0 } fresh && !(shown is { Player: 0 } old &&
                                    Canon(old.Attacker.Code) == Canon(fresh.Attacker.Code) && old.Attacker.Zone == fresh.Attacker.Zone));
                            var attacker = nextAttack is { } observed
                                ? (ourBattle.AttackableCards ?? Array.Empty<DynamicCard>())
                                    .Where(card => Canon(card.ID) == Canon(observed.Attacker.Code) &&
                                        card.ActionIndex is { Length: > (int)BattleAction.Attack })
                                    .OrderByDescending(card => card.CurrentCoordinates.Sequence == observed.Attacker.Zone)
                                    .FirstOrDefault()
                                : SearchActions.FirstAttacker(ourBattle);
                            if (attacker.ID > 0)
                                packet = SearchActions.Packet((int)BattleAction.Attack, attacker.ActionIndex![(int)BattleAction.Attack]);
                            else if (nextAttack is { } missing)
                                return (null, false, $"our recorded attacker {missing.Attacker.Code} is unavailable");
                        }
                        // Our recorded sum is list positions, and the line's hand can be in another order: the cards that left by the next
                        // checkpoint (2026-12-10: Fortress paid with Peacekeeper instead of Mechanicalchaser).
                        if (prompt.Data is SelectSumData && cp.Answer.Key.StartsWith("raw:", StringComparison.Ordinal) && k + 1 < checkpoints.Count &&
                            _r.OutcomePick(prompt.Data, host, k + 1, 0) is { } paid)
                            packet = paid;
                        // Our hidden pick of a card in their hand back to their deck (Trap Dustshoot): not one a later checkpoint shows
                        // them playing (2026-12-10: the line returned the Machina Force that then paid for their Fortress).
                        if (prompt.Data is SelectCardData { SelectionHint: (int)DHint.TODECK, Minimum: <= 1, SelectableCards: { } hidden } &&
                            cp.Answer.Key == "pick:0@hand")
                        {
                            var held = Count(host.Summary(1).HandCodes);
                            int spare = Enumerable.Range(0, hidden.Length).FirstOrDefault(i =>
                                host.CardAt(1, 0, (int)CardLocation.Hand, hidden[i].CurrentCoordinates.Sequence) is { ID: > 0 } real &&
                                !_r.PlayedLater(Canon(real.ID), held.GetValueOrDefault(Canon(real.ID)), k + 1, host), -1);
                            if (spare >= 0)
                                packet = new byte[] { 1, (byte)spare };
                        }
                        _next = k + 1;
                        _extra = 0;
                        return (packet, false, null);
                    }
                    // When the opponent chained to a recorded phase transition, the
                    // core may return to the open command menu and require it again.
                    if (_next > 0 && prompt.Data is IdleCmdData idle &&
                        checkpoints[_next - 1].Answer is { Key: "battle" } transition &&
                        IsBattle(checkpoints[_next].Phase) && host.Phase == (int)DuelPhase.Main1 &&
                        ReplayKeys.Packet(idle, transition) is { } retry && _extra++ < MaxExtraPerGap)
                        return (retry, false, null);
                    // Omega omits mandatory activations such as Lyla's End Phase mill. A forced
                    // chain with one answer must play out before matching the next recorded board.
                    if (prompt.Data is SelectChainData { Forced: true, SelectableCards.Length: 1 } && _extra++ < MaxExtraPerGap)
                        return (BitConverter.GetBytes(0), false, null);
                    // An optional "do you want to...?" of ours that Omega never asked (it went straight to the pick: Dust Tornado's "set 1
                    // Spell/Trap from your hand?" then the SET pick) is answered yes when the real game's next checkpoint is that pick.
                    if (prompt.Data is SelectYesNoData && checkpoints[_next] is { State: BotState.SelectCard or BotState.SelectUnselectCard or BotState.SelectTribute } &&
                        _extra++ < MaxExtraPerGap)
                    {
                        _moves.Add($"(we accepted a {prompt.State} #{((SelectYesNoData)prompt.Data).Description}: the real game's next checkpoint is a {checkpoints[_next].State})");
                        return (new byte[] { 1 }, false, null);
                    }
                    if (Mcts.Passive(prompt) is { } skip && _extra++ < MaxExtraPerGap)
                    {
                        _moves.Add($"(we declined a {prompt.State}{(prompt.Data is SelectYesNoData yesNo ? $" #{yesNo.Description}" : prompt.Data is SelectChainData declinedChain ? $" offering {string.Join('/', SearchActions.ChainOptionKeys(declinedChain))}, wanted {string.Join('/', checkpoints[_next].ChainOptions ?? new List<string>())} at {checkpoints[_next].State}" : "")}: the line has {Difference(Key(prompt.State, host), Key(prompt.State, checkpoints[_next].View))})");
                        return (skip, false, null);
                    }
                    // Our attack under way, declared again by the line: the same monster of theirs, by its zone (it may be face-down). A
                    // board built at the decision has no checkpoint for the pick (2026-12-11: the line attacked Shield Warrior, set, for
                    // Bestiari, and every window of that battle was searched on the wrong fight).
                    if (prompt.Data is SelectCardData mine && mine.SelectionHint == (int)DHint.ATTACKTARGET &&
                        checkpoints[_next].View.AttackInProgress is { Player: 0, Target: { } aimed } &&
                        Array.FindIndex(mine.SelectableCards ?? Array.Empty<DynamicCard>(), card => card.CurrentCoordinates.Sequence == aimed.Zone) is var at0 and >= 0 &&
                        _extra++ < MaxExtraPerGap)
                        return (new[] { (byte)1, (byte)at0 }, false, null);
                    // A pick the real game made for us (a lone tribute): what really moved.
                    if (Mcts.IsPick(prompt.State) && _extra++ < MaxExtraPerGap && _r.OutcomePick(prompt.Data, host, _next, 0) is { } picked)
                        return (picked, false, null);
                    // Prompts the real game answers for us without asking (a zone, an order: Omega and DuelSim never show them): any answer.
                    if (prompt.State is BotState.SelectPlace or BotState.SelectDisfield or BotState.SortCard)
                        return (MctsPolicy.Answer(prompt, rng, _line, host), false, null);
                    var want = checkpoints[_next];
                    return (null, false, $"at our {prompt.State} (phase 0x{host.Phase:x}) the line has {Difference(Key(prompt.State, host), Key(prompt.State, want.View))}; " +
                                         $"checkpoint {_next + 1} is {want.State} in phase 0x{want.Phase:x}{_r.TheirTrail(host, _moves, _next)}");
                }
                if (prompt.Data is IdleCmdData)
                {
                    // At an open Main Phase command, a recorded pass on this board may have had no
                    // equivalent window in the engine. Guide toward the next checkpoint instead of
                    // activating an unrelated ignition effect to manufacture that window.
                    string board = Key(BotState.SelectChain, host);
                    while (_next < checkpoints.Count - 1 &&
                           checkpoints[_next] is { State: BotState.SelectChain, Answer.Key: "pass", ChainCard: <= 0 } skipped &&
                           skipped.View.AttackInProgress == null &&
                           skipped.Phase == host.Phase && board == Key(BotState.SelectChain, skipped.View))
                    {
                        _next++;
                        _extra = 0;
                    }
                }
                // At the next open battle command, the previous attack's optional prompts can no longer occur....but Omega keeps the
                // last attacker in its battle header to the end of the Battle Phase, so windows after it (a tag-out at the end of the
                // battle) look the same: skip only up to the last one whose board is the line's board now (2026-12-01: Retiari's
                // tag-out windows were skipped and Secutor's summon came first).
                if (prompt.Data is BattleCmdData)
                {
                    string now = Key(BotState.SelectChain, host);
                    int run = _next, lastSame = -1;
                    while (run < checkpoints.Count - 1 &&
                           checkpoints[run] is { State: BotState.SelectChain, Answer.Key: "pass" } passed &&
                           passed.View.AttackInProgress != null && SameCompletedAttack(passed.View, _lastAttack))
                    {
                        if (_r.SameCheckpointBoard(now, Key(BotState.SelectChain, passed.View), passed.Phase))
                            lastSame = run;
                        run++;
                    }
                    int skipTo = lastSame >= 0 ? lastSame + 1 : run;
                    if (skipTo != _next)
                    {
                        _next = skipTo;
                        _extra = 0;
                    }
                }
                var (guided, stuck) = _r.Guide(prompt, host, _next, _attacked, _declaredAttacker);
                if (prompt.Data is BattleCmdData && stuck != null)
                {
                    string board = Key(BotState.SelectChain, host);
                    while (_next < checkpoints.Count - 1 &&
                           checkpoints[_next] is { State: BotState.SelectChain, Answer.Key: "pass" } passed &&
                           passed.View.AttackInProgress == null &&
                           IsBattle(passed.Phase) && board == Key(BotState.SelectChain, passed.View))
                    {
                        _next++;
                        _extra = 0;
                        (guided, stuck) = _r.Guide(prompt, host, _next, _attacked, _declaredAttacker);
                        if (stuck == null)
                            break;
                    }
                }
                if (stuck != null)
                    return (null, false, $"their {prompt.State} (phase 0x{host.Phase:x}): {stuck}{_r.TheirTrail(host, _moves, _next)}");
                if (prompt.Data is BattleCmdData battle)
                {
                    _declaredAttacker = null;
                    if (guided != null && BitConverter.ToUInt16(guided, 0) == (ushort)BattleAction.Attack)
                    {
                        var card = SearchActions.AttackerFor(battle, BitConverter.ToUInt16(guided, 2));
                        _declaredAttacker = new(card.ID, card.CurrentCoordinates.Sequence);
                    }
                }
                // Their Special Summon by its own procedure (Machina Fortress): the card, so their discard sum takes that copy itself when
                // the real game shows none in the graveyard (OutcomePick; 2026-12-01: a second, dealt Fortress was discarded instead).
                if (guided != null && prompt.Data is IdleCmdData theirIdle && BitConverter.ToUInt16(guided, 0) == (ushort)MainAction.SpSummon &&
                    BitConverter.ToUInt16(guided, 2) is var spIndex && spIndex < (theirIdle.SpecialSummonableCards?.Length ?? 0))
                {
                    var summoning = theirIdle.SpecialSummonableCards![spIndex];
                    TheirSummoning = (Canon(summoning.ID), summoning.CurrentCoordinates.Location, summoning.CurrentCoordinates.Sequence);
                }
                if (guided != null && prompt.Data is IdleCmdData or BattleCmdData)
                    _moves.Add(MoveLabel(prompt.Data, guided));
                else if (guided != null && prompt.Data is SelectChainData theirChain)
                    _moves.Add(BitConverter.ToInt32(guided, 0) is int c && c >= 0 && c < (theirChain.SelectableCards?.Length ?? 0)
                        ? $"chain {OmegaBotWrapper.Logging.CardNames.Get(theirChain.SelectableCards![c].ID)}" : "pass");
                else if (guided != null && prompt.Data is SelectEffectYnData)
                    _moves.Add(guided[0] == 1 ? "yes" : "no");
                return (guided ?? MctsPolicy.Answer(prompt, rng, _line, host), false, null);
            }
        }


        /// <summary>Their last Special Summon by a card's own procedure in this line (its card and where it was), per thread: each line
        /// plays on one thread.</summary>
        [ThreadStatic] private static (int Code, byte Location, byte Sequence)? TheirSummoning;

        /// <summary>Whether this card's text can Special Summon that monster from the Deck: by its Level 1, or by the archetype it names.</summary>
        private static bool SummonsFromDeck(int summoner, int monster)
        {
            if (!SearchHost.Available || SearchHost.Cards.Get(summoner)?.Text is not { } text || SearchHost.Cards.Get(monster) is not { } card ||
                !text.Contains("Special Summon", StringComparison.OrdinalIgnoreCase) ||
                !(text.Contains("from your Deck", StringComparison.OrdinalIgnoreCase) || text.Contains("or Deck", StringComparison.OrdinalIgnoreCase)))
                return false;
            return card.Level == 1 && text.Contains("Level 1 monster", StringComparison.OrdinalIgnoreCase) ||
                   // "1 Level 3 or lower Beast-Type monster from your Deck" (Super-Nimble Mega Hamster).
                   System.Text.RegularExpressions.Regex.Match(text, @"Level (\d) or lower (\w+)(-Type)? monsters? from your Deck") is { Success: true } kind &&
                   card.Level <= kind.Groups[1].Value[0] - '0' && Enum.TryParse(kind.Groups[2].Value, out CardRace race) && card.Race == (int)race ||
                   System.Text.RegularExpressions.Regex.Matches(text, "\"([^\"]+)\" monster").Any(named =>
                       card.Name?.Contains(named.Groups[1].Value, StringComparison.OrdinalIgnoreCase) == true);
        }

        private static bool GladiatorBeast(int code) =>
            SearchHost.Available && (SearchHost.Type(code) & 0x1) != 0 &&
            SearchHost.Cards.Get(Canon(code))?.SetCodes().Any(set => (set & 0x0fff) == 0x19) == true;

        /// <summary>A face-up Gladiator Beast of theirs that left between two of the turn's boards with no trace (not to the graveyard,
        /// banished, or their hand: a tag-out into the deck), or null.</summary>
        private static int? GladiatorTagOut(SearchView snapshot, IReadOnlyList<ReplayCheckpoint> checkpoints)
        {
            var before = snapshot;
            foreach (var cp in checkpoints)
            {
                var now = cp.View;
                var upBefore = Count(before.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position)).Select(m => m.Code));
                var upNow = Count(now.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position)).Select(m => m.Code));
                var seenBefore = Count(before.EnemyGrave.Concat(before.EnemyBanished));
                var seenNow = Count(now.EnemyGrave.Concat(now.EnemyBanished));
                foreach (var (code, n) in upBefore)
                    if (GladiatorBeast(code) && upNow.GetValueOrDefault(code) < n && seenNow.GetValueOrDefault(code) <= seenBefore.GetValueOrDefault(code) &&
                        now.EnemyHandCount <= before.EnemyHandCount &&
                        // (Not turned face-down: Book of Moon)
                        now.EnemyMonsters.Count(m => m.Code <= 0 || !FaceUp(m.Position)) <= before.EnemyMonsters.Count(m => m.Code <= 0 || !FaceUp(m.Position)))
                        return code;
                before = now;
            }
            return null;
        }

        private static bool AnswersTargeting(int code) =>
            SearchHost.Cards.Get(code)?.Text is { } text &&
            (text.Contains("monster effect that targets this", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("targeted by the effect of an opponent", StringComparison.OrdinalIgnoreCase));

        private static readonly System.Text.RegularExpressions.Regex HitsCardsText = new(@"destroy|banish|remove from play|return [^.]{0,40}to the (hand|deck)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex TributeThisCardText = new(@"tribute this card",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>A monster whose effect's cost tributes itself (Test Tiger).</summary>
        private static bool TributesItself(int code) =>
            SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text && TributeThisCardText.IsMatch(text);

        /// <summary>Whether the checkpoint has this monster (by zone and card) face-down where the line has it face-up, or the reverse.</summary>
        private static bool ChangesPosition(int code) =>
            (SearchHost.Cards.Get(code)?.Text ?? "").Contains("battle position", StringComparison.OrdinalIgnoreCase);

        private static bool TurnedBy(SearchView t, int side, int zone, int code, int linePosition) =>
            (side == 0 ? t.OwnMonsters : t.EnemyMonsters).FirstOrDefault(c => c.Sequence == zone && (c.Code <= 0 || Canon(c.Code) == code)) is { } real &&
            (real.Position & 0x3) != 0 != ((linePosition & 0x3) != 0);

        private static bool FlippedBy(SearchView t, int side, int zone, int code, int linePosition)
        {
            var field = side == 0 ? t.OwnMonsters : t.EnemyMonsters;
            return field.FirstOrDefault(c => c.Sequence == zone && (c.Code <= 0 || Canon(c.Code) == code)) is { } real &&
                   FaceUp((uint)real.Position) != FaceUp((uint)linePosition);
        }

        /// <summary>The zone, free in the line (the prompt's filter), where the next checkpoint having this card of theirs on the field has it,
        /// or null. The prompt names the card whose effect summons when it isn't the summoned one (Rescue Cat for its recruits): then the
        /// next checkpoint's free zone holding any monster of theirs.</summary>
        private int? RealZone(SelectPlaceData place, int next)
        {
            int code = Canon(place.CardID);
            static bool Free(SelectPlaceData p, int zone) => zone is >= 0 and < 7 && (p.Filter & (1 << zone)) != 0;
            if (code > 0)
                for (int k = next; k < Checkpoints.Count; k++)
                {
                    var zones = Checkpoints[k].View.EnemyMonsters.Where(m => m.Code > 0 && Canon(m.Code) == code).Select(m => m.Sequence).ToList();
                    if (zones.Count == 0)
                        continue;
                    return zones.Where(zone => Free(place, zone)).Select(zone => (int?)zone).FirstOrDefault();
                }
            for (int k = next; k < Checkpoints.Count; k++)
            {
                var zones = Checkpoints[k].View.EnemyMonsters.Select(m => m.Sequence).ToList();
                if (zones.Count == 0)
                    continue;
                return zones.Where(zone => Free(place, zone)).Select(zone => (int?)zone).FirstOrDefault();
            }
            return null;
        }

        /// <summary>For a miss: their hand in the line and the guide's last main / battle moves for them.</summary>
        private string TheirTrail(DuelHost host, List<string> moves, int next) =>
            $" [their hand in the line: {string.Join(", ", host.Summary(1).HandCodes.Select(c => c == SearchView.InertCard ? "?" : OmegaBotWrapper.Logging.CardNames.Get(c)))}; " +
            $"their moves: {(moves.Count == 0 ? "none" : string.Join(" > ", moves.TakeLast(8)))}; " +
            $"next checkpoints: {string.Join(", ", Checkpoints.Skip(next).Take(3).Select((c, i) => $"{next + i + 1} {c.State} in 0x{c.Phase:x}: {c.Answer?.Label ?? "?"}"))}]";

        private static string MoveLabel(object data, byte[] packet)
        {
            string? label = data switch
            {
                IdleCmdData idle => SearchActions.Idle(idle).FirstOrDefault(c => SearchActions.Packet(c.Response).AsSpan().SequenceEqual(packet))?.Label,
                BattleCmdData battle => SearchActions.Battle(battle).FirstOrDefault(c => SearchActions.Packet(c.Response).AsSpan().SequenceEqual(packet))?.Label,
                _ => null,
            };
            return label ?? "?";
        }

        private static string Key(BotState state, DuelHost host) => DecisionKey.Of(state, host.Summary(0), host.Summary(1), Array.Empty<string>());
        private static string Key(BotState state, SearchView view) => DecisionKey.Of(state, view, Array.Empty<string>());

        /// <summary>A recorded answer that only declined (no chain, no effect): the line may not get that prompt at all.</summary>
        // (A zone prompt counts too: Omega asks where a monster goes, the engine often places it itself)
        private static bool Declined(ReplayCheckpoint cp) =>
            cp.State == BotState.SelectPlace ||
            cp.Answer is { } a && (a.Key == "pass" || cp.State is BotState.SelectEffectYn or BotState.SelectYesNo && a.Key == "raw:00");

        private static SearchView.BattleAttack? CurrentAttack(DuelHost host)
        {
            if (!host.Attacking)
                return null;
            var (ours, theirs) = host.BattlingCards(0);
            static SearchView.BattleCard? Card(DynamicCard? card) =>
                card is { } c ? new(c.ID, c.CurrentCoordinates.Sequence) : null;
            bool theirAttack = host.IsOpponentAttacking(0);
            var target = Card(theirAttack ? ours : theirs);
            return Card(theirAttack ? theirs : ours) is { } attacker && (target != null || host.IsDirectAttack)
                ? new(theirAttack ? 1 : 0, attacker, target) : null;
        }

        // A card the chooser can't see (our face-down monster at their attack-target pick: id 0 in their view)
        // matches by zone.
        private static bool SameBattler(SearchView.BattleCard expected, SearchView.BattleCard actual, List<ViewCard> field) =>
            expected.Code <= 0 || actual.Code <= 0 ? expected.Zone == actual.Zone :
            Canon(expected.Code) == Canon(actual.Code) &&
            (expected.Zone == actual.Zone || field.Count(c => Canon(c.Code) == Canon(expected.Code)) == 1);

        private static bool SameAttack(SearchView view, SearchView.BattleAttack? actual)
        {
            if (view.AttackInProgress is not { } expected)
                return actual == null;
            if (actual is not { } attack || attack.Player != expected.Player)
                return false;
            var attackers = attack.Player == 0 ? view.OwnMonsters : view.EnemyMonsters;
            var defenders = attack.Player == 0 ? view.EnemyMonsters : view.OwnMonsters;
            return SameBattler(expected.Attacker, attack.Attacker, attackers) &&
                (expected.Target is { } target
                    ? attack.Target is { } actualTarget && SameBattler(target, actualTarget, defenders)
                    : attack.Target == null);
        }

        /// <summary>No attack named at the checkpoint, and the line's attacker has left the board: the engine still has the battle under way
        /// where Omega names none (2026-12-11: their token crashed into Sirocco and both left).</summary>
        private static bool AttackerGone(SearchView view, SearchView.BattleAttack? actual) =>
            view.AttackInProgress == null && actual is { } attack &&
            !(attack.Player == 0 ? view.OwnMonsters : view.EnemyMonsters).Any(m => m.Sequence == attack.Attacker.Zone && Canon(m.Code) == Canon(attack.Attacker.Code));

        private static bool SameCompletedAttack(SearchView view, SearchView.BattleAttack? lastAttack)
        {
            if (SameAttack(view, lastAttack))
                return true;
            if (view.AttackInProgress is not { Target: null } expected ||
                lastAttack is not { Target: { } target } previous || expected.Player != previous.Player)
                return false;
            var attackers = expected.Player == 0 ? view.OwnMonsters : view.EnemyMonsters;
            var defenders = expected.Player == 0 ? view.EnemyMonsters : view.OwnMonsters;
            return SameBattler(expected.Attacker, previous.Attacker, attackers) &&
                !defenders.Any(card => SameBattler(target, new(card.Code, card.Sequence), defenders));
        }

        /// <summary>Omega keeps naming the zone our attack came from after the attacker has left it: a monster summoned there since
        /// reads as battling (2026-12-11: Bestiari, tagged in for Darius). It never declared an attack, by our own answers.</summary>
        private bool LeftoverAttack(int checkpoint, SearchView.BattleAttack? lastAttack)
        {
            if (Checkpoints[checkpoint].View.AttackInProgress is not { Player: 0, Target: null } ghost ||
                lastAttack is not { Player: 0 } last || last.Attacker.Zone != ghost.Attacker.Zone ||
                Canon(last.Attacker.Code) == Canon(ghost.Attacker.Code))
                return false;
            for (int i = 0; i < checkpoint; i++)
                if (Checkpoints[i].Answer?.Key is { } played && played.StartsWith("attack:") &&
                    Canon(SearchActions.KeyCardId(played)) == Canon(ghost.Attacker.Code))
                    return false;
            return true;
        }

        /// <summary>The checkpoint this prompt of ours is (the next one, or a later one past checkpoints that only declined), or -1.</summary>
        private int Match(Prompt prompt, DuelHost host, int next, SearchView.BattleAttack? activeAttack, SearchView.BattleAttack? lastAttack)
        {
            string line = Key(prompt.State, host);
            List<string>? offered = null;
            for (int k = next; k < Checkpoints.Count; k++)
            {
                var cp = Checkpoints[k];
                if (Mcts.SameKind(prompt.State, cp.State) &&
                    (host.Phase == cp.Phase || IsBattle(host.Phase) && IsBattle(cp.Phase)) &&
                    // (A window we passed with nothing to chain and no attack named, in the damage step: the line's engine may not ask there at
                    // all, so a later window on the same board stands for it, attack under way or not. 2026-12-11.)
                    (cp.State != BotState.SelectChain || !IsBattle(cp.Phase) || SameAttack(cp.View, activeAttack) || AttackerGone(cp.View, activeAttack) ||
                        cp.View.AttackInProgress == null && cp.ChainOptions is not { Count: > 0 } && Declined(cp) ||
                        activeAttack == null && cp.View.AttackInProgress != null &&
                        (SameCompletedAttack(cp.View, lastAttack) || LeftoverAttack(k, lastAttack))) &&
                    SameCheckpointBoard(line, Key(prompt.State, cp.View), cp.Phase) &&
                    (cp.ChainOptions is not { Count: > 0 } || prompt.Data is SelectChainData chain &&
                        cp.ChainOptions.Any(key => SearchActions.MatchKey(key, offered ??= SearchActions.ChainOptionKeys(chain)) != null)) &&
                    SameChainLink(cp, host))
                    return k;
                if (!Declined(cp) || cp.View.AttackInProgress != null &&
                    !SameAttack(cp.View, activeAttack) && !SameAttack(cp.View, lastAttack))
                    break;
            }
            return -1;
        }

        /// <summary> A chain window whose real chain had their card on it (ChainCard): the line's window must have
        /// that card as its last link too, or a link with the same targets: the card is a guess when the chain's real one is in their
        /// graveyard (Vayu's effect, read as the Armageddon Knight just used).
        /// </summary>
        internal static bool SameChainLink(ReplayCheckpoint cp, DuelHost host) =>
            cp.State != BotState.SelectChain || cp.ChainCard <= 0 || SameOpponentChainLink(cp, host.CurrentSearchChain(0));

        private static bool SameOpponentChainLink(ReplayCheckpoint cp, SearchChainLink link)
        {
            if (link.Player != 1)
                return false;
            // A link that names no field targets can't be told apart by them (Omega marks a target for Ryko, whose script destroys without targeting).
            if (cp.ChainFieldTargets is { Count: > 0 } fieldTargets)
                return Canon(link.CardId) == Canon(cp.ChainCard) && (!link.FieldTargets.Any() || fieldTargets.All(link.FieldTargets.Contains));
            return Canon(link.CardId) == Canon(cp.ChainCard) ||
                   cp.ChainTargets is { Count: > 0 } targets && link.TargetCardIds.Any(id => targets.Any(t => Canon(t) == Canon(id)));
        }

        private static bool FollowsTheirChain(ReplayCheckpoint before, ReplayCheckpoint after) =>
            before is { State: BotState.SelectChain, ChainCard: > 0, Answer.Key: "pass" } &&
            after is { State: BotState.SelectChain, ChainCard: <= 0 } && before.Phase == after.Phase &&
            Key(BotState.SelectChain, before.View) != Key(BotState.SelectChain, after.View);

        internal bool SameCheckpointBoard(string line, string real, int phase)
        {
            if (line == real)
                return true;
            if (Ours && phase != (int)DuelPhase.Draw && SameBoardButHiddenDraws(line, real))
                return true;
            if (!Ours || phase != (int)DuelPhase.Draw)
                return false;
            // Omega's early draw windows can hide the drawn card. Require the rest
            // of the position and every known hand card to match.
            var actual = line.Split('|');
            var expected = real.Split('|');
            var hand = actual[3].Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
            var known = expected[3].Split(',', StringSplitOptions.RemoveEmptyEntries);
            // The hidden card is the draw: every known card was in the hand as the turn started (not necessarily
            // all of that hand).
            var startHand = Start.OwnHand.Select(Canon).ToList();
            if (hand.Count != known.Length + 1 ||
                !known.All(id => int.TryParse(id, out int code) && startHand.Remove(Canon(code))) ||
                !known.All(hand.Remove))
                return false;
            actual[3] = expected[3];
            // The options (a root's key has them, after the last '#'): the hidden card's own leave the real list,
            // and the line's drawn card's leave the line's, unless a known copy in hand offers the same.
            string Without(string key, Func<string, bool> drop)
            {
                int hash = key.LastIndexOf('#');
                return hash < 0 ? key : key[..(hash + 1)] + string.Join(";", key[(hash + 1)..].Split(';').Where(o => !drop(o)));
            }
            string drawn = hand[0];
            bool drawnIsKnownCopy = known.Contains(drawn);
            actual[^1] = Without(actual[^1], o => !drawnIsKnownCopy && o.Contains($":{drawn}@hand", StringComparison.Ordinal));
            expected[^1] = Without(expected[^1], o => o.Contains(":0@hand", StringComparison.Ordinal));
            return actual.SequenceEqual(expected);
        }

        /// <summary>
        /// Our draw effect's cards still hidden at the real prompt (Omega names them a prompt later: Allure of Darkness' banish prompt
        /// shows its two draws as "?"): the line's hand may hold, beyond the real game's known cards, cards this turn really drew
        /// (Start.ForcedDraws) and as many others as the real hand had unnamed (never named by this prompt, the line's own draw stands
        /// in: 2026-12-10, Allure's Heavy Storm), and their own options leave the line's list. Everything else must match.
        /// </summary>
        private bool SameBoardButHiddenDraws(string line, string real)
        {
            var actual = line.Split('|');
            var expected = real.Split('|');
            int unnamed = Checkpoints.Count == 0 ? 0 : Checkpoints.Max(c => c.View.OwnHandUnnamed);
            if (actual.Length != expected.Length || actual.Length <= 3 || Start.ForcedDraws.Count == 0 && unnamed == 0)
                return false;
            var hand = actual[3].Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
            var known = expected[3].Split(',', StringSplitOptions.RemoveEmptyEntries);
            foreach (string id in known)
                if (!hand.Remove(id))
                    return false;
            var hidden = Start.ForcedDraws.Select(Canon).ToList();
            var standIns = hand.Where(id => !(int.TryParse(id, out int code) && hidden.Remove(Canon(code)))).ToList();
            if (hand.Count == 0 || standIns.Count > unnamed)
                return false;
            actual[3] = expected[3];
            string Without(string key, Func<string, bool> drop)
            {
                int hash = key.LastIndexOf('#');
                return hash < 0 ? key : key[..(hash + 1)] + string.Join(";", key[(hash + 1)..].Split(';').Where(o => !drop(o)));
            }
            // At a card pick, a stand-in's own option stays: the real list would have offered the card were it eligible (Allure's banish).
            var extra = hand.Where(id => !known.Contains(id) && !(actual[0] == nameof(BotState.SelectCard) && standIns.Contains(id))).ToList();
            actual[^1] = Without(actual[^1], o => extra.Any(id => o.Contains($":{id}@hand", StringComparison.Ordinal)));
            expected[^1] = Without(expected[^1], o => o.Contains(":0@hand", StringComparison.Ordinal));
            return actual.SequenceEqual(expected);
        }

        private static readonly System.Text.RegularExpressions.Regex BanishFromGraveCost = new(@"banish\w* 1 [^.;]*from your (GY|Graveyard)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        private static readonly System.Text.RegularExpressions.Regex DiscardCostText = new(@"\bdiscard (1|one) card\b[^.]*;",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly string[] KeyParts = { "prompt", "our LP", "their LP", "our hand", "our monsters", "our spells/traps", "our graveyard",
            "their monsters", "their spells/traps", "their graveyard", "options" };

        /// <summary>The first part of two decision keys that differs, named.</summary>
        private static string Difference(string line, string real)
        {
            var a = line.Split('|', '#');
            var b = real.Split('|', '#');
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
                if (a[i] != b[i])
                    return $"{(i < KeyParts.Length ? KeyParts[i] : $"part {i}")} [{a[i]}], the real game had [{b[i]}]";
            return "the same board (a prompt the real game didn't give us)";
        }

        // ------------------------------------------------------------------ their moves

        /// <summary>What their side still has to do to look like the target board.</summary>
        private sealed class Needs
        {
            public Dictionary<int, int> UpMonsters = new(), UpSpells = new(), Grave = new(), Defense = new(), Attack = new();
            /// <summary>Their cards out of the hand by the checkpoint (on the field, in the graveyard or banished) beyond the line's: played
            /// on the way, even when they're gone again by then (Treeborn Frog set, then banished for Miracle Fusion).</summary>
            public Dictionary<int, int> Placed = new();
            public int SetMonsters, SetSpells;
            public bool Any(int code) => UpMonsters.GetValueOrDefault(code) > 0 || UpSpells.GetValueOrDefault(code) > 0 || Grave.GetValueOrDefault(code) > 0;
        }

        private static Needs NeedsFor(SideSummary line, SearchView target, IEnumerable<int> banished)
        {
            static Dictionary<int, int> Minus(Dictionary<int, int> a, Dictionary<int, int> b) =>
                a.Where(kv => kv.Value > b.GetValueOrDefault(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value - b.GetValueOrDefault(kv.Key));
            var t = target;
            var n = new Needs
            {
                UpMonsters = Minus(Count(t.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position)).Select(m => m.Code)),
                                   Count(line.Monsters.Where(m => m.FaceUp).Select(m => m.Code))),
                UpSpells = Minus(Count(t.EnemySpells.Where(s => s.Code > 0 && FaceUp(s.Position)).Select(s => s.Code)),
                                 Count(line.SpellCodes.Where(s => s.FaceUp).Select(s => s.Code))),
                Grave = Minus(Count(t.EnemyGrave), Count(line.GraveCodes)),
                Defense = Minus(Count(t.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position) && (m.Position & 0x3) == 0).Select(m => m.Code)),
                                Count(line.Monsters.Where(m => m.FaceUp && !m.AttackPosition).Select(m => m.Code))),
                Attack = Minus(Count(t.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position) && (m.Position & 0x3) != 0).Select(m => m.Code)),
                               Count(line.Monsters.Where(m => m.FaceUp && m.AttackPosition).Select(m => m.Code))),
                SetMonsters = t.EnemyMonsters.Count(m => m.Code <= 0 || !FaceUp(m.Position)) - line.Monsters.Count(m => !m.FaceUp),
                SetSpells = t.EnemySpells.Count(s => s.Code <= 0 || !FaceUp(s.Position)) - line.SpellCodes.Count(s => !s.FaceUp),
                Placed = Minus(Count(t.EnemyMonsters.Select(m => m.Code).Concat(t.EnemySpells.Select(s => s.Code)).Concat(t.EnemyGrave).Concat(t.EnemyBanished)),
                               // (Banished on both sides: counted only on the checkpoint's, every card banished earlier read as just played.)
                               Count(line.Monsters.Select(m => m.Code).Concat(line.SpellCodes.Select(s => s.Code)).Concat(line.GraveCodes).Concat(banished))),
            };
            return n;
        }

        private static bool IsBattle(int phase) => phase is >= (int)DuelPhase.BattleStart and <= (int)DuelPhase.Battle;

        /// <summary>Their side needs nothing new but graveyard copies of monsters they have face-up now (destroyed in a battle still to come).</summary>
        private static bool TheirSideAwaitsBattle(Needs needs, SideSummary enemy) =>
            needs.UpMonsters.Count == 0 && needs.UpSpells.Count == 0 && needs.SetMonsters <= 0 && needs.SetSpells <= 0 &&
            needs.Grave.All(kv => enemy.Monsters.Count(m => m.FaceUp && Canon(m.Code) == kv.Key) >= kv.Value);

        /// <summary>Their Gladiator Beasts still have to battle: the checkpoint has different ones up, which come from tagging out after the
        /// attack, and nothing else of theirs is missing (2026-12-10: two Samnites into Bestiari and Retiari; the line never attacked).</summary>
        private bool TagOutPending(Needs needs, SideSummary enemy, SearchView view) =>
            needs.UpSpells.Count == 0 && needs.SetMonsters <= 0 && needs.SetSpells <= 0 &&
            needs.UpMonsters.Count > 0 && needs.UpMonsters.Keys.All(GladiatorBeast) &&
            enemy.Monsters.Any(m => m.FaceUp && Canon(m.Code) is var code && GladiatorBeast(code) &&
                enemy.Monsters.Count(o => o.FaceUp && Canon(o.Code) == code) > view.EnemyMonsters.Count(o => Canon(o.Code) == code));

        /// <summary>
        /// Their answer toward the next checkpoint: (packet, null), or (null, null) to let the quick policy answer, or (null, why) when a
        /// main / battle prompt of theirs has no move that gets there (the line can't follow the real game).
        /// </summary>
        private (byte[]? Packet, string? Stuck) Guide(Prompt prompt, DuelHost host, int next, Dictionary<int, int> attacked,
            SearchView.BattleCard? declaredAttacker)
        {
            var enemy = host.Summary(1);
            // A chain window we only passed, their side already the same: the line may never offer it (the engine
            // gives no window with nothing to chain), and Match skips it anyway; their moves aim at the checkpoint
            // after it.
            // (Not a window with their card on the chain: its activation is still to be made, though no board shows it. 2026-12-10:
            // Sirocco and then Gale were both skipped and their Synchro Summon came before either effect.)
            while (next < Checkpoints.Count - 1 && Checkpoints[next] is { State: BotState.SelectChain, ChainCard: <= 0 } passed && Declined(passed) && passed.View.AttackInProgress == null &&
                   NeedsFor(enemy, passed.View, host.BanishedCodes(1)) is var passedNeeds && passedNeeds.UpMonsters.Count == 0 && passedNeeds.UpSpells.Count == 0 &&
                   passedNeeds.SetMonsters <= 0 && passedNeeds.SetSpells <= 0 && passedNeeds.Grave.Count == 0 &&
                   passedNeeds.Defense.Count == 0 && passedNeeds.Attack.Count == 0 &&
                   passed.View.LifePoints[1] == enemy.LifePoints &&
                   // ...and our side as the line has it: a window whose change is on our side (their Gyzarus destroying our monsters,
                   // 2026-11-30) still has to come.
                   passed.View.LifePoints[0] == host.Summary(0).LifePoints &&
                   passed.View.OwnMonsters.Count + passed.View.OwnSpells.Count == host.Summary(0).Monsters.Count + host.Summary(0).SpellCodes.Count &&
                   // ...and not a Battle Phase window seen from their Main Phase 1: they went to battle before whatever came after it
                   // (2026-12-10: their cards were set before the battle the real game had).
                   !(prompt.Data is IdleCmdData && host.Phase == (int)DuelPhase.Main1 && IsBattle(passed.Phase)))
                next++;
            var cp = Checkpoints[next];
            var needs = NeedsFor(enemy, cp.View, host.BanishedCodes(1));
            // Tragoedia appeared after taking battle damage. Normal Summoning it here would
            // consume the monsters that the observed battle needs.
            // (Any attacker of theirs, not only for the Tragoedia it brings out: 2026-12-10, Machina Fortress attacked into Goyo for
            // its own destruction trigger, and the line attacked the weaker monster instead.)
            // (Also while their battle runs and our next prompt comes after it: the attack gave us no window.)
            int battleDamage = IsBattle(cp.Phase) || host.TurnPlayer == 1 && IsBattle(host.Phase) ? enemy.LifePoints - cp.View.LifePoints[1] : 0;

            bool LostBattle(DynamicCard attacker, int defenderAttack) =>
                battleDamage > 0 && needs.Grave.ContainsKey(Canon(attacker.ID)) &&
                defenderAttack - attacker.Attack == battleDamage;

            switch (prompt.Data)
            {
                // Their monster's zone: the one the real game put it in (a coming checkpoint has it there), free in the line. Copies of a
                // card in other zones than the real game's broke attack matching (2026-11-30: the second Samnite's direct attack).
                case SelectPlaceData place when place.Player == 0 && place.Location == (short)CardLocation.MonsterZone &&
                                                RealZone(place, next) is int zone:
                    return (BitConverter.GetBytes(0 | ((int)CardLocation.MonsterZone << 8) | (zone << 16)), null);
                case IdleCmdData idle:
                {
                    // Their activations that wait for a later phase are off the list: a set card the real chain had on it only then
                    // (Icarus Attack's End Phase), or a spell from hand on it only in Main Phase 2 with attacks still to come (Miracle Dig).
                    bool KeptForLater(SearchActions.Choice<IdleCmdResponse> o) =>
                        o.Response.Action == MainAction.SetSpell && host.Phase == (int)DuelPhase.Main1 &&
                        InMainPhase2Only(SearchActions.KeyCardId(o.Key), next, host.Summary(0).LifePoints) ||
                        o.Response.Action == MainAction.Activate &&
                        (o.Key.IndexOf("@0.8.", StringComparison.Ordinal) is >= 0 and var zone &&
                         int.TryParse(o.Key[(zone + 5)..].Split(':')[0], out int sequence) &&
                         SetForALaterPhase(SearchActions.KeyCardId(o.Key), sequence, next, host.Phase) ||
                         o.Key.Contains("@hand", StringComparison.Ordinal) && host.Phase == (int)DuelPhase.Main1 &&
                         InMainPhase2Only(SearchActions.KeyCardId(o.Key), next, host.Summary(0).LifePoints));
                    var options = SearchActions.Idle(idle).Where(o => !KeptForLater(o)).ToList();
                    // Their crash is lined up (the monster that makes it is out): no field monster's effect first, Sirocco's own ATK boost
                    // would spoil the sum.
                    bool crashReady = enemy.LifePoints > cp.View.LifePoints[1] && enemy.Monsters.Any(own => own.FaceUp && own.AttackPosition &&
                        needs.Grave.ContainsKey(Canon(own.Code)) && host.Summary(0).Monsters.Any(m => m.FaceUp && m.AttackPosition &&
                            m.Attack - own.Attack == enemy.LifePoints - cp.View.LifePoints[1]));
                    byte[]? Pick(MainAction action, Func<int, bool> card)
                    {
                        string prefix = $"{(int)action}:";
                        var o = options.FirstOrDefault(c => c.Key.StartsWith(prefix) &&
                            !(crashReady && action == MainAction.Activate && c.Key.Contains("@0.4.")) &&
                            Canon(SearchActions.KeyCardId(c.Key)) is var code &&
                            !(action is MainAction.Summon or MainAction.SetMonster && battleDamage > 0 && code == CardId.Tragoedia) && card(code));
                        return o == null ? null : SearchActions.Packet(o.Response);
                    }
                    // A card that can summon itself is special summoned (keeping the Normal Summon, as a player
                    // would). A plain spell already resolved into their graveyard by the checkpoint was played
                    // before its window, so first. (Not a spell that summons: a Fusion's materials come first)
                    static bool PlainSpell(int c) => (SearchHost.Type(c) & 0x2) != 0 && (SearchHost.Type(c) & (0x20000 | 0x40000 | 0x80000)) == 0 &&
                        !(SearchHost.Cards.Get(c)?.Text ?? "").Contains("Summon", StringComparison.OrdinalIgnoreCase);
                    static bool UsesMaterials(int c) => (SearchHost.Cards.Get(c)?.Text ?? "").Contains("material", StringComparison.OrdinalIgnoreCase);
                    bool NeededSummonSpell(int c) => (SearchHost.Type(c) & 0x2) != 0 &&
                        (SearchHost.Cards.Get(c)?.Text ?? "").Contains("Summon", StringComparison.OrdinalIgnoreCase) &&
                        (needs.UpSpells.GetValueOrDefault(c) > 0 || needs.Grave.GetValueOrDefault(c) > 0);
                    if (cp.State == BotState.SelectChain && cp.Phase == host.Phase &&
                        enemy.LifePoints - cp.View.LifePoints[1] == 500 &&
                        Pick(MainAction.Activate, c => c == CardId.VolcanicShell) is { } shell)
                        return (shell, null);
                    // The Lakeside Lady activation already banished itself to pay its cost at this chain window.
                    if (cp.State == BotState.SelectChain && cp.Phase == host.Phase &&
                        Count(cp.View.EnemyBanished).GetValueOrDefault(CardId.LavalLakesideLady) >
                        Count(host.BanishedCodes(1)).GetValueOrDefault(CardId.LavalLakesideLady) &&
                        Pick(MainAction.Activate, c => c == CardId.LavalLakesideLady) is { } lakeside)
                        return (lakeside, null);
                    // A monster of theirs the checkpoint has in the graveyard or banished beyond every copy the line holds: it came from the
                    // deck, and this card's text sends from there.
                    bool SendsFromDeckNeeded(int c) => (SearchHost.Cards.Get(c)?.Text ?? "").Contains("from your Deck to the G", StringComparison.OrdinalIgnoreCase) &&
                        cp.View.EnemyGrave.Concat(cp.View.EnemyBanished).Select(Canon).GroupBy(code => code).Any(copies =>
                            (SearchHost.Type(copies.Key) & 0x1) != 0 && SearchHost.Attribute(copies.Key) == SearchHost.Attribute(c) &&
                            copies.Count() > enemy.HandCodes.Concat(enemy.Monsters.Select(m => m.Code)).Concat(enemy.GraveCodes)
                                .Concat(host.BanishedCodes(1)).Count(have => Canon(have) == copies.Key));
                    // A monster that can summon itself by discarding, also on offer as the Normal Summon, whose own effect then discards:
                    // the discard the checkpoint shows was its effect's cost when a later window of this phase has another card of theirs
                    // in the graveyard with no further discard (2026-12-01: Dark Grepher Normal Summoned, Dark Armed Dragon discarded for its
                    // send of Vayu; the line Special Summoned it with that discard, then had no DARK left for the effect).
                    // (Not when the checkpoint has it face-up in Defense Position: a Normal Summon can't put it there, so it was the
                    // Special Summon. 2026-12-01: Dark Grepher special summoned in defence, the line Normal Summoned it in attack.)
                    bool NormalSummonedForItsDiscard(int c) =>
                        needs.Defense.GetValueOrDefault(c) <= 0 &&
                        options.Any(o => o.Key.StartsWith($"{(int)MainAction.Summon}:") && Canon(SearchActions.KeyCardId(o.Key)) == c) &&
                        (SearchHost.Cards.Get(c)?.Text ?? "").Contains("by discarding", StringComparison.OrdinalIgnoreCase) &&
                        (SearchHost.Cards.Get(c)?.Text ?? "").Contains("discard 1", StringComparison.OrdinalIgnoreCase) &&
                        // (...or the real game says their Normal Summon is used and this is the only monster still missing: 2026-12-11, the
                        // line Special Summoned Grepher and then had paid one card more than they did.)
                        (cp.View.EnemyNormalSummonUsed && needs.SetMonsters <= 0 && needs.UpMonsters.Count == 1 && needs.UpMonsters.ContainsKey(c) ||
                         // (...or its own effect is the only way a card the checkpoint shows left their deck, and Special Summoning it would
                         // leave nothing to discard for that.)
                         SendsFromDeckNeeded(c) && enemy.HandCodes.Select(Canon).Count(h => h != c && (SearchHost.Type(h) & 0x1) != 0 &&
                             SearchHost.Attribute(h) == SearchHost.Attribute(c)) == 1 ||
                         Checkpoints.Skip(next + 1).TakeWhile(later => later.Phase == cp.Phase)
                             .Any(later => later.View.EnemyGrave.Count > cp.View.EnemyGrave.Count && later.View.EnemyHandCount == cp.View.EnemyHandCount));
                    // (A Normal Summon never leaves a monster face-up in Defense Position: one needed there came another way
                    // (2026-12-10: Treeborn summoned from the deck by an effect; the line Normal Summoned it and lost the tribute summon).)
                    bool NormalSummonShows(int c) => needs.Defense.GetValueOrDefault(c) <= 0 || TurnsItselfToDefence(c);
                    // A monster that can also special summon itself by discarding or sending a card, when the checkpoint shows nothing paid for it
                    // (their hand down only by this card, every monster still there): it was Normal Summoned (2026-12-10: Swap Frog
                    // sent away the Treeborn Frog the real board still has).
                    bool NothingPaid(int c) =>
                        needs.Defense.GetValueOrDefault(c) <= 0 && SearchHost.Cards.Get(c)?.Text is { } summonCost &&
                        (summonCost.Contains("by sending", StringComparison.OrdinalIgnoreCase) || summonCost.Contains("discarding 1 other WATER", StringComparison.OrdinalIgnoreCase)) &&
                        options.Any(o => o.Key.StartsWith($"{(int)MainAction.Summon}:") && Canon(SearchActions.KeyCardId(o.Key)) == c) &&
                        enemy.Hand - cp.View.EnemyHandCount <= 1 &&
                        enemy.Monsters.All(m => cp.View.EnemyMonsters.Any(real => real.Code <= 0 || Canon(real.Code) == Canon(m.Code)));
                    // A flip summon is a face-down monster's: a position change of a face-up copy isn't one (2026-12-10: their standing
                    // Caius went to defence while a second one was still to be summoned).
                    var faceDownRepos = (idle.ReposableCards ?? Array.Empty<DynamicCard>()).Where(c => !FaceUp(c.Position))
                        .Select(c => Canon(c.ID)).ToHashSet();
                    // A needed monster that is still ours on our side: their spell that takes control of it comes first, before a summon
                    // that would use the zone or tribute (2026-12-10: Brain Control on our Kalut before their Caius).
                    bool takesOurs = needs.UpMonsters.Keys.Any(m => host.Summary(0).Monsters.Any(o => Canon(o.Code) == m) &&
                        !enemy.HandCodes.Any(h => Canon(h) == m));
                    // A monster of theirs still to reach the graveyard whose attack into one of ours costs them exactly the life points
                    // they are short of: Normal Summoned to crash, not set (2026-12-10: Sirocco into Jinzo, for Dark Armed Dragon).
                    bool Crashes(int c) => enemy.LifePoints > cp.View.LifePoints[1] && host.Phase == (int)DuelPhase.Main1 && needs.Grave.ContainsKey(c) &&
                        SearchHost.Cards.Get(c) is { } crasher && host.Summary(0).Monsters.Any(m => m.FaceUp && m.AttackPosition &&
                            m.Attack - crasher.Attack == enemy.LifePoints - cp.View.LifePoints[1]);
                    // A monster of theirs gone from the field to their hand (their hand bigger, it in neither graveyard nor banished):
                    // their effect that returns one of their own (Swap Frog taking Treeborn Frog back).
                    bool returned = enemy.Monsters.Any(m => m.FaceUp &&
                        // (Their hand bigger at the checkpoint, or the checkpoint knows this very card to be in it.)
                        (cp.View.EnemyHandCount > enemy.Hand || cp.View.EnemyKnownHand.Count(id => Canon(id) == Canon(m.Code)) >
                         enemy.HandCodes.Count(id => Canon(id) == Canon(m.Code))) &&
                        enemy.Monsters.Count(o => Canon(o.Code) == Canon(m.Code)) > cp.View.EnemyMonsters.Count(o => Canon(o.Code) == Canon(m.Code)) &&
                        cp.View.EnemyGrave.Concat(cp.View.EnemyBanished).Count(id => Canon(id) == Canon(m.Code)) <=
                        enemy.GraveCodes.Concat(host.BanishedCodes(1)).Count(id => Canon(id) == Canon(m.Code)));
                    // A card of theirs still to leave the hand for the graveyard, whether it stays there or is banished again by the checkpoint.
                    bool ToGrave(int c) => needs.Grave.ContainsKey(c) ||
                        cp.View.EnemyBanished.Count(id => Canon(id) == c) > host.BanishedCodes(1).Count(id => Canon(id) == c);
                    // A needed Synchro Monster one Normal Summon away: the hand card that pairs with a monster they have up is Summoned
                    // (2026-12-10: Ocean with our Blizzard under their control for Goyo; the line discarded it for Swap Frog).
                    bool CompletesSynchro(int c) => needs.Grave.ContainsKey(c) && SearchHost.Cards.Get(c) is { } material &&
                        needs.UpMonsters.Keys.Any(m => (SearchHost.Type(m) & 0x2000) != 0 && enemy.Monsters.Any(f => f.FaceUp &&
                            SearchHost.Cards.Get(Canon(f.Code)) is { } partner && ((SearchHost.Type(Canon(f.Code)) ^ SearchHost.Type(c)) & 0x1000) != 0 &&
                            partner.Level + material.Level == SearchHost.Cards.Get(m)?.Level));
                    // (A Fusion spell waits while that is so: it would banish the Synchro Summon's material.)
                    bool synchroFirst = options.Any(o => o.Key.StartsWith($"{(int)MainAction.Summon}:") && CompletesSynchro(Canon(SearchActions.KeyCardId(o.Key))));
                    // Their effect that halves our monster's ATK (Gale), used when the damage to us at the checkpoint is exactly their attackers'
                    // there less half of our one destroyed monster (2026-12-10: Gale then went into Black Rose Dragon).
                    bool halves = enemy.Monsters.Any(m => m.FaceUp) && host.Summary(0).Monsters.Where(m => m.FaceUp && m.AttackPosition &&
                            cp.View.OwnMonsters.All(left => Canon(left.Code) != Canon(m.Code))).Take(2).ToList() is [{ } victim] &&
                        host.Summary(0).LifePoints - cp.View.LifePoints[0] ==
                        cp.View.EnemyMonsters.Where(m => FaceUp(m.Position) && (m.Position & 0x3) != 0).Sum(m => m.Attack) - (victim.Attack + 1) / 2;
                    // A face-up monster in the wrong position: only the copy that needs it.
                    byte[]? WrongPosition()
                    {
                        foreach (var card in idle.ReposableCards ?? Array.Empty<DynamicCard>())
                        {
                            if (!FaceUp(card.Position))
                                continue;
                            int c = Canon(card.ID);
                            if (!((card.Position & 0x3) != 0 ? needs.Defense.GetValueOrDefault(c) > 0 : needs.Attack.GetValueOrDefault(c) > 0))
                                continue;
                            // Not wrong when the checkpoint has as many copies of it standing this way as the line does: the one it
                            // wants the other way is a set copy still to be flipped (2026-12-11: two Rykos, the standing one turned
                            // instead of the set one).
                            bool attacking = (card.Position & 0x3) != 0;
                            if (faceDownRepos.Contains(c) &&
                                cp.View.EnemyMonsters.Count(m => Canon(m.Code) == c && FaceUp(m.Position) && (m.Position & 0x3) != 0 == attacking) >=
                                enemy.Monsters.Count(m => Canon(m.Code) == c && m.FaceUp && m.AttackPosition == attacking))
                                continue;
                            string at = $"{(int)MainAction.Repos}:{SearchActions.CardKey(card)}";
                            if (options.FirstOrDefault(o => o.Key == at) is { } o)
                                return SearchActions.Packet(o.Response);
                        }
                        return null;
                    }
                    // The set copy itself: a standing copy of the same card has a position change of its own under the same name
                    // (2026-12-11: two Rykos).
                    byte[]? FlipSummon()
                    {
                        foreach (var card in idle.ReposableCards ?? Array.Empty<DynamicCard>())
                        {
                            if (FaceUp(card.Position) || needs.UpMonsters.GetValueOrDefault(Canon(card.ID)) <= 0)
                                continue;
                            string at = $"{(int)MainAction.Repos}:{SearchActions.CardKey(card)}";
                            if (options.FirstOrDefault(o => o.Key == at) is { } o)
                                return SearchActions.Packet(o.Response);
                        }
                        return Pick(MainAction.Repos, c => needs.UpMonsters.GetValueOrDefault(c) > 0 && faceDownRepos.Contains(c));
                    }
                    // A position change a coming chain window's board needs comes before their card on that chain: none can be made with a
                    // chain open (2026-12-11: Mystical Space Typhoon first, then Dark Grepher stayed in attack and our window never matched).
                    // Their set card that wipes the field on a summon, used by the checkpoint, and a set monster of theirs gone by then: the
                    // flip set it off, ahead of the monster that stands afterwards (Murmillo flipped into Torrential Tribute, then Laquari).
                    bool wipesFirst = needs.UpMonsters.Count > 0 && enemy.SpellCodes.Any(s => !s.FaceUp && needs.Grave.ContainsKey(Canon(s.Code)) &&
                        (SearchHost.Cards.Get(Canon(s.Code))?.Text ?? "").Contains("Summoned: Destroy all monsters", StringComparison.OrdinalIgnoreCase));
                    var found = (cp is { State: BotState.SelectChain, ChainCard: > 0 } && cp.Phase == host.Phase ? WrongPosition() : null)
                                ?? (wipesFirst ? Pick(MainAction.Repos, c => faceDownRepos.Contains(c) && needs.Grave.ContainsKey(c)) : null)
                                ?? (halves ? Pick(MainAction.Activate, c => (SearchHost.Cards.Get(c)?.Text ?? "").Contains("become half", StringComparison.OrdinalIgnoreCase)) : null)
                                // A needed face-up spell that answers a Normal Summon goes down before the summon it answers: our window shows both on
                                // the chain (2026-12-10: Black Whirlwind, then Blizzard; the line summoned first).
                                ?? Pick(MainAction.Activate, c => needs.UpSpells.GetValueOrDefault(c) > 0 && needs.UpMonsters.Count > 0 && (SearchHost.Type(c) & 0x2) != 0 &&
                                    enemy.HandCodes.Any(h => Canon(h) == c) &&
                                    (SearchHost.Cards.Get(c)?.Text ?? "").Contains("is Normal Summoned", StringComparison.OrdinalIgnoreCase))
                                // A Union monster of theirs on the field that the checkpoint has equipped (face-up in a spell zone): it equips now
                                // (2026-12-10: Machina Peacekeeper; the line attacked with it out and never equipped).
                                ?? Pick(MainAction.Activate, c => needs.UpSpells.GetValueOrDefault(c) > 0 && (SearchHost.Type(c) & 0x400) != 0 &&
                                    enemy.Monsters.Any(m => m.FaceUp && Canon(m.Code) == c))
                                // ...and one still in hand is Summoned face-up to do it, not set (the line set it).
                                ?? Pick(MainAction.Summon, c => needs.UpSpells.GetValueOrDefault(c) > 0 && (SearchHost.Type(c) & 0x400) != 0)
                                ?? (returned ? Pick(MainAction.Activate, c => System.Text.RegularExpressions.Regex.IsMatch(SearchHost.Cards.Get(c)?.Text ?? "",
                                    @"return 1 (face-up )?monster you control to (the|your) hand")) : null)
                                ?? Pick(MainAction.Summon, Crashes)
                                ?? (takesOurs ? Pick(MainAction.Activate, c => (SearchHost.Type(c) & 0x2) != 0 && needs.Grave.GetValueOrDefault(c) > 0 &&
                                    (SearchHost.Cards.Get(c)?.Text ?? "").Contains("control", StringComparison.OrdinalIgnoreCase)) : null)
                                // A used draw spell before their other used spells: what it drew is in the checkpoint's hand, and a window the
                                // other opens must show it (2026-12-11: Heavy Storm first, so our Peacekeeper's trigger came with their hand a card short).
                                ?? Pick(MainAction.Activate, c => PlainSpell(c) && needs.Grave.GetValueOrDefault(c) > 0 && needs.UpSpells.GetValueOrDefault(c) <= 0 &&
                                    (SearchHost.Cards.Get(c)?.Text ?? "").StartsWith("Draw ", StringComparison.Ordinal))
                                ?? Pick(MainAction.Activate, c => PlainSpell(c) && needs.Grave.GetValueOrDefault(c) > 0 && needs.UpSpells.GetValueOrDefault(c) <= 0 &&
                                    !(synchroFirst && NeededSummonSpell(c)))
                                // A needed card that searches when a monster is summoned, while a needed monster isn't in their hand: it
                                // goes down before the summon whose search fetched it (2026-12-10: Black Whirlwind before Sirocco).
                                ?? (needs.UpMonsters.Keys.Any(m => !enemy.HandCodes.Any(h => Canon(h) == m))
                                    ? Pick(MainAction.Activate, c => needs.UpSpells.GetValueOrDefault(c) > 0 && SearchesOnSummon(c)) : null)
                                ?? Pick(MainAction.SpSummon, c => needs.UpMonsters.GetValueOrDefault(c) > 0 && !NormalSummonedForItsDiscard(c) && !NothingPaid(c))
                                ?? Pick(MainAction.Activate, c => needs.UpMonsters.GetValueOrDefault(c) > 0 && SummonsItself(c)) // an effect that summons itself
                                // A flip summon before a Normal Summon: it keeps the Normal Summon too, and their
                                // set copy is the one that turns up....but a Normal Summon of another needed card
                                // goes first: a flip opens its effect's window, the checkpoint.
                                ?? Pick(MainAction.Summon, c => needs.UpMonsters.GetValueOrDefault(c) > 0 && NormalSummonShows(c) &&
                                    !options.Any(o => o.Key.StartsWith($"{(int)MainAction.Repos}:") && Canon(SearchActions.KeyCardId(o.Key)) == c) &&
                                    faceDownRepos.Any(code => needs.UpMonsters.GetValueOrDefault(code) > 0))
                                ?? FlipSummon()
                                // (A needed monster no Normal Summon could have put there: the summoning spell, or the monster's effect, that
                                // did comes before the Normal Summon, which may tribute what it brings.)
                                ?? (needs.UpMonsters.Keys.Any(c => !NormalSummonShows(c))
                                    ? Pick(MainAction.Activate, c => !synchroFirst && NeededSummonSpell(c) ||
                                        needs.UpMonsters.Keys.Any(m => !NormalSummonShows(m) && SummonsFromDeck(c, m)))
                                    : null)
                                // (Of two needed monsters, the one whose effect can bring the other from the deck takes the Normal Summon:
                                // 2026-12-10, Kalut summoned instead of Shura, whose battle brought it.)
                                ?? Pick(MainAction.Summon, c => needs.UpMonsters.GetValueOrDefault(c) > 0 && NormalSummonShows(c) &&
                                    needs.UpMonsters.Keys.Any(m => m != c && SummonsFromDeck(c, m)))
                                // ...and likewise the one that brings another back from their graveyard (Blizzard before Bora, for Vayu).
                                ?? Pick(MainAction.Summon, c => needs.UpMonsters.GetValueOrDefault(c) > 0 && NormalSummonShows(c) && RevivesFromGrave(c) &&
                                    needs.UpMonsters.Keys.Any(m => m != c &&
                                        Count(cp.View.EnemyGrave).GetValueOrDefault(m) < Count(enemy.GraveCodes).GetValueOrDefault(m)))
                                ?? Pick(MainAction.Summon, c => needs.UpMonsters.GetValueOrDefault(c) > 0 && NormalSummonShows(c))
                                ?? Pick(MainAction.Summon, CompletesSynchro)
                                // A Gladiator Beast fusion to appear with none of theirs out, and one of our monsters gone by then: the
                                // Gladiator in hand that beats it is Summoned to attack and tag out (2026-12-10: Laquari over Lyla, into
                                // Gyzarus; the line summoned nothing).
                                ?? (needs.UpMonsters.Keys.Any(m => GladiatorBeast(m) && ExtraDeckMonster(m)) &&
                                    !enemy.Monsters.Any(m => m.FaceUp && GladiatorBeast(Canon(m.Code)))
                                    // (The strongest of them: it is the one that can win the battle that tags it out.)
                                    ? Pick(MainAction.Summon, c => GladiatorBeast(c) &&
                                        enemy.HandCodes.Select(Canon).Where(GladiatorBeast).All(o => SearchHost.Cards.Get(o)?.Attack <= SearchHost.Cards.Get(c)?.Attack) &&
                                        host.Summary(0).Monsters.Any(m => m.FaceUp &&
                                        cp.View.OwnMonsters.All(left => Canon(left.Code) != Canon(m.Code)) &&
                                        SearchHost.Cards.Get(c)?.Attack > (m.AttackPosition ? m.Attack : m.Defense)))
                                    : null)
                                // A Machine still to reach their graveyard from the hand, and a monster that summons itself by discarding
                                // Machines: that was the discard, though the monster is gone again by the checkpoint (2026-12-10: Machina
                                // Fortress revived with Machina Force, then destroyed attacking Goyo).
                                ?? Pick(MainAction.SpSummon, c => (SearchHost.Cards.Get(c)?.Text ?? "").Contains("discard Machine", StringComparison.OrdinalIgnoreCase) &&
                                    enemy.HandCodes.Select(Canon).Any(g => g != c && ToGrave(g) &&
                                        SearchHost.Cards.Get(g)?.Race == (int)CardRace.Machine))
                                // ...and one that summons itself by discarding a WATER monster (Swap Frog), the one discarded still to reach the
                                // graveyard from the hand: its window comes before it is on the field.
                                ?? Pick(MainAction.SpSummon, c => (SearchHost.Cards.Get(c)?.Text ?? "").Contains("discarding 1 other WATER", StringComparison.OrdinalIgnoreCase) &&
                                    enemy.HandCodes.Select(Canon).Any(g => g != c && ToGrave(g) && (SearchHost.Attribute(g) & 0x2) != 0))
                                // A face-up monster whose effect discards a monster (Dark Grepher's), and one in their hand still to reach the
                                // graveyard that it can take: the discard was the cost of that effect, not a set.
                                ?? (options.FirstOrDefault(o => o.Key.StartsWith($"{(int)MainAction.Activate}:") && o.Key.Contains("@0.4.") &&
                                        System.Text.RegularExpressions.Regex.Match(SearchHost.Cards.Get(Canon(SearchActions.KeyCardId(o.Key)))?.Text ?? "",
                                            @"[Dd]iscard 1 (DARK|LIGHT|WATER|FIRE|EARTH|WIND)? ?monster") is { Success: true } discards &&
                                        enemy.HandCodes.Select(Canon).Any(g => ToGrave(g) && (SearchHost.Type(g) & 0x1) != 0 &&
                                            (discards.Groups[1].Value switch { "DARK" => 0x20, "LIGHT" => 0x10, "WATER" => 0x2, "FIRE" => 0x4, "EARTH" => 0x1, "WIND" => 0x8, _ => 0 }) is var attribute &&
                                            (attribute == 0 || (SearchHost.Attribute(g) & attribute) != 0))) is { } discarding
                                    ? SearchActions.Packet(discarding.Response) : null)
                                // A card still to be played that Special Summons itself only onto an empty field goes before the Normal Summons
                                // below, which would shut it out (2026-12-10: Infernal Prodigy before Junk Synchron).
                                ?? Pick(MainAction.SpSummon, c => Played(c) &&
                                    (SearchHost.Cards.Get(c)?.Text ?? "").Contains("If you control no monsters", StringComparison.OrdinalIgnoreCase))
                                // A needed spell that summons (a Fusion spell) on offer: the cards known to have
                                // left their hand go to the field first as its materials, then the spell; before
                                // any graveyard effect below.
                                ?? (options.Any(o => o.Key.StartsWith($"{(int)MainAction.Activate}:") && NeededSummonSpell(Canon(SearchActions.KeyCardId(o.Key))))
                                    ? (UsesMaterials(options.Where(o => o.Key.StartsWith($"{(int)MainAction.Activate}:")).Select(o => Canon(SearchActions.KeyCardId(o.Key))).First(NeededSummonSpell))
                                        ? Pick(MainAction.Summon, c => Played(c) && !SummonsItself(c)) ?? Pick(MainAction.Summon, Played) ??
                                          Pick(MainAction.SpSummon, Played) ?? Pick(MainAction.SetMonster, Played) : null)
                                      ?? Pick(MainAction.Activate, NeededSummonSpell)
                                    : null)
                                // A face-up monster's send from their deck, while a card the checkpoint shows has to have come from there: before
                                // any graveyard effect spends the card it discards (Dark Grepher's, ahead of Plaguespreader's).
                                ?? Pick(MainAction.Activate, c => SendsFromDeckNeeded(c) && enemy.Monsters.Any(m => m.FaceUp && Canon(m.Code) == c))
                                // An Extra Deck monster to appear that nothing summons directly: a graveyard effect
                                // that brings it out (Vayu's).
                                // (The one the checkpoint has banished first: Vayu's pays with itself, and Plaguespreader's, listed before
                                // it, put a hand card back for nothing: 2026-12-11.)
                                ?? (needs.UpMonsters.Keys.Any(ExtraDeckMonster) && options.Where(o => o.Key.StartsWith($"{(int)MainAction.Activate}:") && o.Key.Contains("@0.16."))
                                        .OrderBy(o => cp.View.EnemyBanished.Count(b => Canon(b) == Canon(SearchActions.KeyCardId(o.Key))) >
                                            host.BanishedCodes(1).Count(b => Canon(b) == Canon(SearchActions.KeyCardId(o.Key))) ? 0 : 1)
                                        .FirstOrDefault() is { } fromGrave
                                    ? SearchActions.Packet(fromGrave.Response) : null)
                                // A monster to appear that sits in their graveyard: a face-up monster's effect that
                                // revives from the graveyard.
                                ?? (needs.UpMonsters.Keys.Any(c => enemy.GraveCodes.Any(g => Canon(g) == c)) &&
                                    options.FirstOrDefault(o => o.Key.StartsWith($"{(int)MainAction.Activate}:") && o.Key.Contains("@0.4.") &&
                                                                RevivesFromGrave(Canon(SearchActions.KeyCardId(o.Key)))) is { } revive
                                    ? SearchActions.Packet(revive.Response) : null)
                                ?? Pick(MainAction.Activate, c => c == Prisma && needs.Grave.ContainsKey(CardId.GladiatorBeastBestiari))
                                // Relinquished's equip comes from our field, so it isn't a spell they can activate.
                                ?? Pick(MainAction.Activate, c => c == Relinquished && cp.View.EnemySpells.Any(spell =>
                                    spell is { Owner: 0, EquipTarget: (1, (int)CardLocation.MonsterZone, var zone) } &&
                                    needs.UpSpells.ContainsKey(Canon(spell.Code)) &&
                                    cp.View.EnemyMonsters.Any(monster => monster.Sequence == zone && Canon(monster.Code) == Relinquished)))
                                // Sets the window shows go down before the spell/trap that opens it: once it's activated, the window is up
                                // (2026-12-06: they set a card, then activated their set Smashing Ground).
                                // (A set copy of the card about to be activated doesn't count as one of the window's sets.)
                                ?? (cp.State == BotState.SelectChain &&
                                    // (More face-down cards at the window than the line has left once the needed ones flip; a second set
                                    // copy of the card, two Jars of Greed, doesn't flip.)
                                    cp.View.EnemySpells.Count(s => !FaceUp(s.Position)) > enemy.SpellCodes.Count(s => !s.FaceUp) -
                                        needs.UpSpells.Sum(kv => Math.Min(kv.Value, enemy.SpellCodes.Count(s => !s.FaceUp && Canon(s.Code) == kv.Key))) &&
                                    options.Any(o => o.Key.StartsWith($"{(int)MainAction.Activate}:") && needs.UpSpells.GetValueOrDefault(Canon(SearchActions.KeyCardId(o.Key))) > 0)
                                    ? Pick(MainAction.SetSpell, c => c == SearchView.InertCard) ?? Pick(MainAction.SetSpell, c => !needs.Any(c)) : null)
                                ?? Pick(MainAction.Activate, c => needs.UpSpells.GetValueOrDefault(c) > 0 || needs.Grave.GetValueOrDefault(c) > 0)
                                ?? (needs.SetMonsters > 0 ? Pick(MainAction.SetMonster, c => !needs.Any(c)) ?? Pick(MainAction.SetMonster, _ => true) : null)
                                // (A card a coming checkpoint knows to be face-down there is the one they set.)
                                ?? (needs.SetSpells > 0 ? Pick(MainAction.SetSpell, c => Checkpoints.Skip(next).Any(later =>
                                            later.View.EnemySpells.Any(s => s.Code > 0 && !FaceUp(s.Position) && Canon(s.Code) == c))) ??
                                        Pick(MainAction.SetSpell, c => c == SearchView.InertCard) ?? Pick(MainAction.SetSpell, c => !needs.Any(c)) : null)
                                // A monster to go to defence by its own effect (Lyla, Lightsworn Sorceress
                                // destroying a spell/trap of ours): the effect, not a plain position change.
                                ?? Pick(MainAction.Activate, c => needs.Defense.GetValueOrDefault(c) > 0 && TurnsItselfToDefence(c))
                                ?? BanishingEffect()
                                ?? WrongPosition()
                                ?? RaisingEffect();
                    // Their monster stronger at the checkpoint than in the line, with everything needed out: the field effect that
                    // raises ATK, before the attack (2026-12-10: Sirocco giving Bora its ATK).
                    byte[]? RaisingEffect()
                    {
                        if (needs.UpMonsters.Count > 0 || !cp.View.EnemyMonsters.Any(real => real.Code > 0 && FaceUp(real.Position) && real.Attack > 0 &&
                                enemy.Monsters.Any(m => m.FaceUp && Canon(m.Code) == Canon(real.Code) && m.Attack < real.Attack)))
                            return null;
                        var o = options.FirstOrDefault(c => FieldEffect(c) && SearchHost.Cards.Get(Canon(SearchActions.KeyCardId(c.Key)))?.Text is { } text &&
                            text.Contains("ATK", StringComparison.Ordinal));
                        return o == null ? null : SearchActions.Packet(o.Response);
                    }
                    // A card in their graveyard the checkpoint has banished: their field effect whose cost banishes it (Dark Armed Dragon
                    // used again before moving on).
                    byte[]? BanishingEffect()
                    {
                        var gone = Count(host.BanishedCodes(1));
                        if (!Count(cp.View.EnemyBanished).Any(kv => kv.Value > gone.GetValueOrDefault(kv.Key) && enemy.GraveCodes.Any(g => Canon(g) == kv.Key)))
                            return null;
                        var o = options.FirstOrDefault(c => FieldEffect(c) && SearchHost.Cards.Get(Canon(SearchActions.KeyCardId(c.Key)))?.Text is { } text &&
                            BanishFromGraveCost.IsMatch(text));
                        return o == null ? null : SearchActions.Packet(o.Response);
                    }
                    // Nothing visible left to do, but a known card of theirs left the hand by the checkpoint: it was played on the way (a material
                    // gone again by then). Set first: a summoned one would have shown face-up at a window.
                    bool Played(int c) => needs.Placed.GetValueOrDefault(c) > 0 && c != SearchView.InertCard && c != SearchView.UnknownSetMonster;
                    // ...unless an Extra Deck monster still has to appear: the played card was its material,
                    // summoned face-up first.
                    found ??= Pick(MainAction.Summon, c => (c is FlamvellArcher or RescueCat) && needs.Grave.ContainsKey(c))
                              // A played card that ends in the graveyard by tributing itself for its effect, and summons itself: Test Tiger
                              // (its own Special Summon, then its effect; 2026-11-30 Miracle Vayu: the line set it instead).
                              ?? Pick(MainAction.SpSummon, c => Played(c) && needs.Grave.GetValueOrDefault(c) > 0 && TributesItself(c))
                              // (Of two materials the one that can't Special Summon itself takes the Normal Summon: 2026-12-10, Gale was Normal
                              // Summoned and Kalut had no way down.)
                              ?? (needs.UpMonsters.Keys.Any(ExtraDeckMonster)
                                  ? Pick(MainAction.Summon, c => Played(c) && !SummonsItself(c)) ?? Pick(MainAction.Summon, Played) : null)
                              ?? Pick(MainAction.SetMonster, c => Played(c) && NormalSummonShows(c)) ?? Pick(MainAction.Summon, c => Played(c) && NormalSummonShows(c))
                              ?? Pick(MainAction.SpSummon, Played)
                              ?? (options.FirstOrDefault(o => !crashReady && o.Key.StartsWith($"{(int)MainAction.Activate}:") && Played(Canon(SearchActions.KeyCardId(o.Key))) &&
                                      !StaysAMonster(o)) is { } playedEffect ? SearchActions.Packet(playedEffect.Response) : null)
                              ?? Pick(MainAction.SetSpell, Played);
                    if (found != null)
                        return (found, null);
                    // (The next checkpoint's phase; a later one's only once the boards match: the line mustn't jump past windows of the real Main Phase.)
                    bool same = Key(BotState.SelectChain, host) == Key(BotState.SelectChain, cp.View);
                    int phase = same ? PhaseAhead(next, host.Phase) : cp.Phase;
                    var phaseKey = (DuelPhase)phase switch
                    {
                        _ when IsBattle(phase) => "battle",
                        DuelPhase.Main2 => options.Any(o => o.Key == "battle") ? "battle" : "end",
                        DuelPhase.End => "end",
                        _ => null,
                    };
                    // The line's board is the checkpoint's already and nothing is left to do: the real game's next
                    // prompt of ours came as the turn moved on....unless that prompt is a chain window in this
                    // phase: they used an effect whose result isn't on the board yet (an ignition effect of a card
                    // on their field): its activation. The card the real chain had on it first (ChainCard:
                    // Faultroll's revive, not another monster's effect).
                    bool FieldEffect(SearchActions.Choice<IdleCmdResponse> o) =>
                        o.Key.StartsWith($"{(int)MainAction.Activate}:") && (o.Key.Contains("@0.4.") || o.Key.Contains("@0.8."));
                    // (Not a Union monster that a later checkpoint still shows standing: it didn't equip itself. Machina Gearframe, after its
                    // search.)
                    bool StaysAMonster(SearchActions.Choice<IdleCmdResponse> o) =>
                        o.Key.Contains("@0.4.") && Canon(SearchActions.KeyCardId(o.Key)) is var union && (SearchHost.Type(union) & 0x400) != 0 &&
                        Checkpoints.Skip(next + 1).FirstOrDefault() is { } later && later.View.EnemyMonsters.Any(m => Canon(m.Code) == union);
                    // ...also when all the line still lacks is graveyard cards out of their deck, their hand no
                    // smaller: the effect's cost milled them.
                    bool onlyMilled = !same && needs.Grave.Count > 0 && needs.UpMonsters.Count == 0 && needs.UpSpells.Count == 0 &&
                        needs.Defense.Count == 0 && needs.Attack.Count == 0 && needs.SetMonsters <= 0 && needs.SetSpells <= 0 &&
                        needs.Placed.Keys.All(needs.Grave.ContainsKey) && enemy.Hand == cp.View.EnemyHandCount;
                    // At a response window with no active link and the right board, pass turn-player priority
                    // before the phase advances. A sampled hand can otherwise enable unrelated ignition effects.
                    bool afterTheirChain = next == 0 ? StartsAfterTheirChain : FollowsTheirChain(Checkpoints[next - 1], cp);
                    // The searched window itself, nothing of theirs on its chain: a quiet one (their summon, say). Pass priority to open
                    // it; making them use an effect first would show our cards a threat that isn't there (2026-12-10: Lyla's destroy
                    // invented, and Jar of Greed read as doomed).
                    bool quietSearched = next == Checkpoints.Count - 1 && cp is { State: BotState.SelectChain, Answer: null, ChainCard: <= 0 } &&
                        cp.ChainTargets is not { Count: > 0 } && cp.ChainFieldTargets is not { Count: > 0 };
                    if (same && (afterTheirChain || quietSearched) && cp.Phase == host.Phase &&
                        host.OpenChain.Count == 0 && options.FirstOrDefault(o => o.Key == "end") is { } passPriority)
                        return (SearchActions.Packet(passPriority.Response), null);
                    // Their graveyard card on the real chain, nothing of theirs still to appear: its cost took cards out of the graveyard,
                    // so the boards can't match until it is activated (2026-12-11: Indomitable returned two Gladiator Beasts).
                    if (!same && cp.State == BotState.SelectChain && cp.Phase == host.Phase && cp.ChainCard > 0 && needs.UpMonsters.Count == 0 &&
                        needs.UpSpells.Count == 0 && needs.Grave.Count == 0 && needs.SetMonsters <= 0 && needs.SetSpells <= 0 &&
                        options.FirstOrDefault(o => o.Response.Action == MainAction.Activate && o.Key.Contains("@0.16.") &&
                            Canon(SearchActions.KeyCardId(o.Key)) == Canon(cp.ChainCard)) is { } fromGraveyard)
                        return (SearchActions.Packet(fromGraveyard.Response), null);
                    if ((same || onlyMilled) && cp.State == BotState.SelectChain && (IsBattle(cp.Phase) ? IsBattle(host.Phase) : cp.Phase == host.Phase) &&
                        // (...or in their graveyard: 2026-12-11, Indomitable Gladiator Beast's recycle.)
                        (options.FirstOrDefault(o => cp.ChainCard > 0 && (FieldEffect(o) || o.Response.Action == MainAction.Activate && o.Key.Contains("@0.16.")) &&
                             Canon(SearchActions.KeyCardId(o.Key)) == Canon(cp.ChainCard))
                         ?? (cp.ChainTargets is { Count: > 0 }
                             ? options.FirstOrDefault(o => o.Key.StartsWith($"{(int)MainAction.Activate}:") && o.Key.Contains("@0.16.")) : null)
                         // (Not one whose cost takes a monster of theirs off a board that already matches: Swap Frog's bounce.)
                         ?? options.FirstOrDefault(o => !crashReady && FieldEffect(o) && !StaysAMonster(o) &&
                                !(SearchHost.Cards.Get(Canon(SearchActions.KeyCardId(o.Key)))?.Text is { } bounce &&
                                  System.Text.RegularExpressions.Regex.IsMatch(bounce, @"return 1 (face-up )?monster you control to (the|your) hand")))) is { } effect)
                        return (SearchActions.Packet(effect.Response), null);
                    // A graveyard card still in their hand, our window next, and a monster of theirs that discards: that effect's cost put
                    // it there, and nothing else shows yet (2026-12-10: Dark Grepher's send, Vayu discarded for it).
                    if (!same && cp.State == BotState.SelectChain && cp.Phase == host.Phase && needs.UpMonsters.Count == 0 &&
                        enemy.HandCodes.Any(c => needs.Grave.ContainsKey(Canon(c))) &&
                        options.FirstOrDefault(o => FieldEffect(o) && o.Key.Contains("@0.4.") &&
                            (SearchHost.Cards.Get(Canon(SearchActions.KeyCardId(o.Key)))?.Text ?? "").Contains("discard 1", StringComparison.OrdinalIgnoreCase)) is { } paying)
                        return (SearchActions.Packet(paying.Response), null);
                    if (phaseKey == null && same)
                        phaseKey = "end";
                    if (phaseKey != null && options.FirstOrDefault(o => o.Key == phaseKey) is { } move)
                        return (SearchActions.Packet(move.Response), null);
                    return (null, $"no move toward checkpoint {next + 1} ({cp.State} in phase 0x{cp.Phase:x}): {Describe(needs)} [on offer: {string.Join(' ', options.Select(o => o.Key))}]");
                }
                case BattleCmdData battle:
                {
                    var options = SearchActions.Battle(battle);
                    // The attack undone on the built board (UndoAttack): declared again first.
                    if (UndoneAttacker is { } undoneBy && attacked.GetValueOrDefault(Canon(undoneBy.Code)) == 0 &&
                        options.FirstOrDefault(o => o.Key.StartsWith("attack:") && Canon(SearchActions.KeyCardId(o.Key)) == Canon(undoneBy.Code)) is { } again)
                    {
                        attacked[Canon(undoneBy.Code)] = 1;
                        return (SearchActions.Packet(again.Response), null);
                    }
                    // A monster of ours the checkpoint has on their side, and an attacker of theirs it has in the graveyard that revives
                    // a monster when destroyed by battle: that attack goes first (2026-12-11: Colossal Fighter into Goyo Guardian, then
                    // revived it; the other attackers went in and died for nothing).
                    if (SearchHost.Available && cp.View.EnemyMonsters.Any(m => m.Code > 0 && Canon(m.Code) is var taken &&
                            host.Summary(0).Monsters.Any(o => Canon(o.Code) == taken) && !enemy.Monsters.Any(o => Canon(o.Code) == taken)) &&
                        options.FirstOrDefault(o => o.Key.StartsWith("attack:") && Canon(SearchActions.KeyCardId(o.Key)) is var reviver &&
                            needs.Grave.ContainsKey(reviver) && SearchHost.Cards.Get(reviver)?.Text is { } revives &&
                            revives.Contains("destroyed by battle", StringComparison.OrdinalIgnoreCase) &&
                            revives.Contains("Special Summon", StringComparison.OrdinalIgnoreCase)) is { } first)
                        return (SearchActions.Packet(first.Response), null);
                    bool matched = Key(BotState.SelectChain, host) == Key(BotState.SelectChain, cp.View);
                    // (Not a header naming a face-down attacker: Book of Moon turned it face-down mid-attack, and Omega's header still names it.)
                    if ((matched || cp.State is BotState.SelectEffectYn or BotState.SelectCard && TheirSideAwaitsBattle(needs, enemy)) &&
                        cp.View.AttackInProgress is { Player: 1 } observed && observed.Attacker.Code > 0)
                    {
                        var attackMove = options.FirstOrDefault(o => o.Key.StartsWith("attack:") &&
                            SearchActions.AttackerFor(battle, o.Response.Index) is var card &&
                            SameBattler(observed.Attacker, new(card.ID, card.CurrentCoordinates.Sequence), cp.View.EnemyMonsters));
                        // Copies of one card sit in other zones in the line than in the real game (the rebuild places them): a new attack
                        // by another copy of that card that can still attack is the same attack. (Not a repeat of an earlier checkpoint's
                        // attack: that's Omega keeping the last attacker in its battle header, below.) 2026-11-30: the second Samnite's
                        // direct attack went to Main Phase 2 instead.
                        bool repeated = Checkpoints.Take(next).Any(earlier => earlier.View.AttackInProgress is { Player: 1 } before &&
                            before.Attacker.Zone == observed.Attacker.Zone && Canon(before.Attacker.Code) == Canon(observed.Attacker.Code) &&
                            before.Target?.Zone == observed.Target?.Zone);
                        if (attackMove == null && !repeated)
                            attackMove = options.FirstOrDefault(o => o.Key.StartsWith("attack:") &&
                                Canon(SearchActions.KeyCardId(o.Key)) == Canon(observed.Attacker.Code));
                        // Two or more of our monsters still to go and another of theirs marked as having attacked: that one's attack
                        // came first, the recorded one is the last (2026-12-10: Machina Fortress cleared Lyla before Gorz hit Cyber Phoenix).
                        if (attackMove != null && host.Summary(0).Monsters.Count - cp.View.OwnMonsters.Count >= 2)
                        {
                            var marked = Count(cp.View.EnemyMonsters.Where(m => m.Attacked && m.Code > 0).Select(m => m.Code));
                            if (options.FirstOrDefault(o => o.Key.StartsWith("attack:") && Canon(SearchActions.KeyCardId(o.Key)) is var by &&
                                    by != Canon(observed.Attacker.Code) && marked.GetValueOrDefault(by) > attacked.GetValueOrDefault(by)) is { } earlierAttack)
                            {
                                int by = Canon(SearchActions.KeyCardId(earlierAttack.Key));
                                attacked[by] = attacked.GetValueOrDefault(by) + 1;
                                return (SearchActions.Packet(earlierAttack.Response), null);
                            }
                        }
                        if (attackMove == null)
                        {
                            // After damage, Omega can retain the previous attacker in its
                            // battle header. Advancing opens the phase transition chain window.
                            if (cp.State == BotState.SelectChain && attacked.GetValueOrDefault(Canon(observed.Attacker.Code)) > 0 &&
                                options.FirstOrDefault(o => o.Key == "main2") is { } finishBattle)
                                return (SearchActions.Packet(finishBattle.Response), null);
                            return (null, $"recorded attacker {observed.Attacker.Code} is unavailable");
                        }
                        int code = Canon(observed.Attacker.Code);
                        attacked[code] = attacked.GetValueOrDefault(code) + 1;
                        return (SearchActions.Packet(attackMove.Response), null);
                    }
                    // A Gladiator Beast of theirs that attacked is gone at the checkpoint, and nothing is left for another attack to do
                    // (LP and our monsters as there): they end the battle, for its tag-out. A further attack would be one that never happened.
                    if (cp.State == BotState.SelectChain && IsBattle(cp.Phase) && cp.View.AttackInProgress == null && IsBattle(host.Phase) &&
                        enemy.LifePoints == cp.View.LifePoints[1] && host.Summary(0) is var mine && mine.LifePoints == cp.View.LifePoints[0] &&
                        mine.Monsters.Count == cp.View.OwnMonsters.Count &&
                        Count(enemy.Monsters.Where(m => m.FaceUp).Select(m => m.Code)).Any(kv => GladiatorBeast(kv.Key) &&
                            attacked.GetValueOrDefault(Canon(kv.Key)) > 0 &&
                            kv.Value > cp.View.EnemyMonsters.Count(m => m.Code > 0 && FaceUp(m.Position) && Canon(m.Code) == Canon(kv.Key))) &&
                        (options.FirstOrDefault(o => o.Key == "main2") ?? options.FirstOrDefault(o => o.Key == "end")) is { } tagOut)
                        return (SearchActions.Packet(tagOut.Response), null);
                    // Our yes/no comes next with the boards already alike and their attack made: our Gladiator Beast's tag-out at the end
                    // of the battle, so they end it (2026-12-10: Murmillo's, after Waboku stopped the attack).
                    if (cp.State == BotState.SelectEffectYn && IsBattle(cp.Phase) && cp.View.AttackInProgress == null && IsBattle(host.Phase) &&
                        matched && attacked.Count > 0 && host.Summary(0).Monsters.Any(m => m.FaceUp && GladiatorBeast(m.Code)) &&
                        (options.FirstOrDefault(o => o.Key == "main2") ?? options.FirstOrDefault(o => o.Key == "end")) is { } ourTagOut)
                        return (SearchActions.Packet(ourTagOut.Response), null);
                    var done = Count(cp.View.EnemyMonsters.Where(m => m.Attacked && m.Code > 0).Select(m => m.Code));
                    // A damage-triggered window such as Gorz can be the first prompt
                    // after a direct attack, with the attacker unmarked by Omega.
                    int directDamage = 0;
                    if (cp.State == BotState.SelectChain && IsBattle(cp.Phase) && cp.View.OwnMonsters.Count == 0)
                    {
                        var own = host.Summary(0);
                        if (own.Monsters.Count == 0 && enemy.LifePoints == cp.View.LifePoints[1])
                            directDamage = own.LifePoints - cp.View.LifePoints[0];
                    }
                    var attack = options.FirstOrDefault(o => o.Key.StartsWith("attack:") &&
                        done.GetValueOrDefault(Canon(SearchActions.KeyCardId(o.Key))) > attacked.GetValueOrDefault(Canon(SearchActions.KeyCardId(o.Key))));
                    if (attack == null && directDamage > 0)
                    {
                        attack = options.FirstOrDefault(o => o.Key.StartsWith("attack:") &&
                            enemy.Monsters.Any(m => m.FaceUp && m.AttackPosition && m.Attack == directDamage &&
                                Canon(m.Code) == Canon(SearchActions.KeyCardId(o.Key))));
                        // ...or several direct attacks adding up to it (2026-11-30: Retiari 1200 + Secutor 400 for 1600): the first of them.
                        if (attack == null)
                        {
                            var attackers = options.Where(o => o.Key.StartsWith("attack:"))
                                .Select(o => (Option: o, Atk: SearchActions.AttackerFor(battle, o.Response.Index).Attack)).Where(x => x.Atk > 0).ToList();
                            for (int mask = 1; mask < (1 << Math.Min(attackers.Count, 7)) && attack == null; mask++)
                                if (Enumerable.Range(0, attackers.Count).Where(i => (mask & (1 << i)) != 0).Sum(i => attackers[i].Atk) == directDamage)
                                    attack = attackers[System.Numerics.BitOperations.TrailingZeroCount(mask)].Option;
                        }
                    }
                    if (attack == null && battleDamage > 0)
                        attack = options.FirstOrDefault(o => o.Key.StartsWith("attack:") &&
                            // (Our monster as it stands in the line: it may be destroyed too by the checkpoint.)
                            (cp.View.OwnMonsters.Any(m => (m.Position & 0x1) != 0 &&
                                 LostBattle(SearchActions.AttackerFor(battle, o.Response.Index), m.Attack)) ||
                             host.Summary(0).Monsters.Any(m => m.FaceUp && m.AttackPosition &&
                                 LostBattle(SearchActions.AttackerFor(battle, o.Response.Index), m.Attack))));
                    if (attack != null)
                    {
                        int code = Canon(SearchActions.KeyCardId(attack.Key));
                        attacked[code] = attacked.GetValueOrDefault(code) + 1;
                        return (SearchActions.Packet(attack.Response), null);
                    }
                    var activate = options.FirstOrDefault(o => o.Key.StartsWith("bact:") && needs.Any(Canon(SearchActions.KeyCardId(o.Key))));
                    if (activate != null)
                        return (SearchActions.Packet(activate.Response), null);
                    // Our window in their Battle Phase with nothing on the board to show for it: their attack
                    // declaration (live Omega never marks their attackers). With no attacker recorded, try an
                    // eligible attacker. OutcomePick reconstructs its target.
                    if (matched && cp.State == BotState.SelectChain && IsBattle(cp.Phase) &&
                        options.FirstOrDefault(o => o.Key.StartsWith("attack:") &&
                            attacked.GetValueOrDefault(Canon(SearchActions.KeyCardId(o.Key))) == 0) is { } declared)
                    {
                        int code = Canon(SearchActions.KeyCardId(declared.Key));
                        attacked[code] = attacked.GetValueOrDefault(code) + 1;
                        return (SearchActions.Packet(declared.Response), null);
                    }
                    // Their side is the checkpoint's (bar monsters of theirs the battle sends to the graveyard) but
                    // ours isn't yet, and our next prompt is in this Battle Phase: what's left is an attack's
                    // outcome on our side. Their biggest attacker that hasn't attacked yet declares it.
                    // (A tag-out happens at the end of the battle, so a Main Phase 2 prompt can be the first to show it: 2026-12-10, Laquari
                    // into Darius, then Gyzarus.)
                    if (!matched && cp.State is BotState.SelectChain or BotState.SelectCard && IsBattle(host.Phase) &&
                        (IsBattle(cp.Phase) || (DuelPhase)cp.Phase == DuelPhase.Main2 && TagOutPending(needs, enemy, cp.View)) &&
                        (TheirSideAwaitsBattle(needs, enemy) || TagOutPending(needs, enemy, cp.View)) &&
                        // (One attack per copy on their field: two Samnites attack once each.)
                        options.Where(o => o.Key.StartsWith("attack:") && Canon(SearchActions.KeyCardId(o.Key)) is var by &&
                                attacked.GetValueOrDefault(by) < Math.Max(1, enemy.Monsters.Count(m => m.FaceUp && Canon(m.Code) == by)) &&
                                // (With only a tag-out left to show, it is a Gladiator Beast that battles.)
                                (TheirSideAwaitsBattle(needs, enemy) || GladiatorBeast(by)))
                               // (Not the attacker the checkpoint records attacking directly: its attack comes later, this one clears the way.)
                               .OrderBy(o => cp.View.AttackInProgress is { Player: 1, Target: null } direct &&
                                   SearchActions.AttackerFor(battle, o.Response.Index) is var a &&
                                   SameBattler(direct.Attacker, new(a.ID, a.CurrentCoordinates.Sequence), cp.View.EnemyMonsters) ? 1 : 0)
                               .ThenByDescending(o => SearchActions.AttackerFor(battle, o.Response.Index).Attack).FirstOrDefault() is { } outcome)
                    {
                        int code = Canon(SearchActions.KeyCardId(outcome.Key));
                        attacked[code] = attacked.GetValueOrDefault(code) + 1;
                        return (SearchActions.Packet(outcome.Response), null);
                    }
                    // Our next prompt is still in the Battle Phase and nothing of theirs is left to attack: they
                    // ended the battle; its end step gives the window, and what it still needs comes from
                    // end-of-battle effects.
                    if (cp.State is BotState.SelectChain or BotState.SelectCard or BotState.SelectEffectYn && IsBattle(cp.Phase) && IsBattle(host.Phase) &&
                        !options.Any(o => o.Key.StartsWith("attack:")) &&
                        (options.FirstOrDefault(o => o.Key == "main2") ?? options.FirstOrDefault(o => o.Key == "end")) is { } leave)
                        return (SearchActions.Packet(leave.Response), null);
                    string? phaseKey =(DuelPhase)(matched ? PhaseAhead(next, host.Phase) : cp.Phase) switch
                    {
                        DuelPhase.Main2 => "main2",
                        DuelPhase.End => options.Any(o => o.Key == "end") ? "end" : "main2",
                        _ => null,
                    };
                    if (phaseKey != null && options.FirstOrDefault(o => o.Key == phaseKey) is { } move)
                        return (SearchActions.Packet(move.Response), null);
                    return (null, $"no attack or move toward checkpoint {next + 1} ({cp.State} in phase 0x{cp.Phase:x}): {Describe(needs)}");
                }
                case SelectCardData pick when pick.SelectionHint == (int)DHint.ATTACKTARGET &&
                    cp.View.AttackInProgress is { Player: 1 } observed && declaredAttacker is { } declared &&
                    SameBattler(observed.Attacker, declared, cp.View.EnemyMonsters):
                {
                    var cards = pick.SelectableCards ?? Array.Empty<DynamicCard>();
                    int index = observed.Target is { } target ? Array.FindIndex(cards, card =>
                        SameBattler(target, new(card.ID, card.CurrentCoordinates.Sequence), cp.View.OwnMonsters)) : -1;
                    // The undone attack's target, by its zone (it can be face-down: they can't see which card it is).
                    if (index < 0 && UndoneTargetZone >= 0 && UndoneAttacker is { } by && Canon(by.Code) == Canon(declared.Code))
                        index = Array.FindIndex(cards, card => card.CurrentCoordinates.Sequence == UndoneTargetZone);
                    // A direct attack recorded, our monster still on the line's field but gone by the checkpoint: an earlier attack with no
                    // window of ours destroyed it (2026-11-30: one Samnite into Swap Frog, the other Samnite direct): this attack is that one.
                    if (index < 0 && observed.Target == null)
                    {
                        var stillThere = Count(cp.View.OwnMonsters.Where(m => m.Code > 0).Select(m => m.Code));
                        index = Array.FindIndex(cards, card => card.ID > 0 &&
                            (stillThere[Canon(card.ID)] = stillThere.GetValueOrDefault(Canon(card.ID)) - 1) < 0);
                    }
                    return index >= 0 ? (new[] { (byte)1, (byte)index }, null)
                        : (null, $"recorded attack target {observed.Target?.Code.ToString() ?? "direct"} is unavailable (our field: {string.Join(", ", host.Summary(0).Monsters.Select(m => $"{m.Code} {m.Attack}/{m.Defense} negated={m.Negated}"))}; their field: {string.Join(", ", host.Summary(1).Monsters.Select(m => $"{m.Code} {m.Attack}/{m.Defense}"))})");
                }
                // Another attacker while the checkpoint records a later attack on one of our monsters: that one is left for it, and this
                // attack takes a monster of ours that is gone by then (2026-12-10: Shura into Jinzo - Returner, then Kalut into Ryko;
                // the line sent Shura into Ryko).
                case SelectCardData other when other.SelectionHint == (int)DHint.ATTACKTARGET &&
                    cp.View.AttackInProgress is { Player: 1, Target: { } later } named && declaredAttacker is { } mover &&
                    !SameBattler(named.Attacker, mover, cp.View.EnemyMonsters) &&
                    Array.FindIndex(other.SelectableCards ?? Array.Empty<DynamicCard>(), card => card.ID > 0 &&
                        card.CurrentCoordinates.Sequence != later.Zone && cp.View.OwnMonsters.All(left => Canon(left.Code) != Canon(card.ID))) is var gone and >= 0:
                    return (new[] { (byte)1, (byte)gone }, null);
                case SelectCardData damageTarget when damageTarget.SelectionHint == (int)DHint.ATTACKTARGET &&
                    battleDamage > 0 && declaredAttacker is { } prior &&
                    host.CardAt(1, 0, (int)CardLocation.MonsterZone, prior.Zone) is { } battleLoser:
                {
                    var cards = damageTarget.SelectableCards ?? Array.Empty<DynamicCard>();
                    int index = Array.FindIndex(cards, card => (card.Position & 0x1) != 0 && LostBattle(battleLoser, card.Attack));
                    if (index >= 0)
                        return (new[] { (byte)1, (byte)index }, null);
                    break;
                }
                case SelectCardData cost when cost.SelectionHint == (int)DHint.REMOVE &&
                    (cost.SelectableCards ?? Array.Empty<DynamicCard>()).All(card =>
                        card.CurrentCoordinates.Location == (byte)CardLocation.Grave && card.CurrentCoordinates.Controller == 0) &&
                    cp.View.EnemyBanished.Any(id => Canon(id) == CardId.LavalLakesideLady):
                {
                    var cards = cost.SelectableCards ?? Array.Empty<DynamicCard>();
                    var alreadyBanished = Count(host.BanishedCodes(1));
                    var target = Count(cp.View.EnemyBanished);
                    int index = Array.FindIndex(cards, card => target.GetValueOrDefault(Canon(card.ID)) >
                        alreadyBanished.GetValueOrDefault(Canon(card.ID)));
                    if (index >= 0 && cost.Minimum == 1)
                        return (new[] { (byte)1, (byte)index }, null);
                    break;
                }
                // (The window naming the target can come a few passed windows later, on this same board: Dark Armed Dragon's second use.)
                case SelectCardData fieldPick when Checkpoints.Skip(next).TakeWhile(c => c.Phase == host.Phase || IsBattle(c.Phase) && IsBattle(host.Phase))
                                                       .FirstOrDefault(c => c.ChainFieldTargets is { Count: > 0 } &&
                                                                            Key(BotState.SelectChain, host) == Key(BotState.SelectChain, c.View))
                                                       is { ChainFieldTargets: { } fieldTargets } &&
                                                  SelectChainFieldTargets(fieldPick, fieldTargets) is { } packet:
                    return (packet, null);
                // The target of their effect the real chain reported (ChainTargets: Faultroll's revive targeting X-Saber Airbellum in their
                // graveyard), not what the quick policy would pick: the window's target is what D.D. Crow answers.
                case SelectCardData targetPick when ChainTargetIndex(targetPick, cp) is int target and >= 0 &&
                                                    Key(BotState.SelectChain, host) == Key(BotState.SelectChain, cp.View):
                    return (new[] { (byte)1, (byte)target }, null);
                case SelectChainData chain:
                {
                    var cards = chain.SelectableCards ?? Array.Empty<DynamicCard>();
                    // Mandatory triggers of theirs together, one of them the card the window has on the real chain: that is the last
                    // link, so another goes on first (2026-12-11: Absolute Zero then Raiza; the line chained Raiza first).
                    if (chain.Forced && cards.Length > 1 && cp.ChainCard > 0 && cards.Any(card => Canon(card.ID) == Canon(cp.ChainCard)) &&
                        // (Not a hand card: the engine lists their quick effects beside a mandatory trigger, and D.D. Crow went under
                        // Lyla's, banishing a card the real game kept: 2026-12-11.)
                        Array.FindIndex(cards, card => Canon(card.ID) != Canon(cp.ChainCard) &&
                            card.CurrentCoordinates.Location != (byte)CardLocation.Hand) is >= 0 and var under)
                        return (BitConverter.GetBytes(under), null);
                    // Only a monster's effect that returns one of their own monsters to the hand (Swap Frog's, offered as summon
                    // priority), and the checkpoint still has that monster out: not used (2026-12-10: summoned and returned over and over).
                    if (!chain.Forced && cards.Length > 0 && cards.All(card => card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone &&
                            SearchHost.Available && SearchHost.Cards.Get(Canon(card.ID))?.Text is { } returns &&
                            System.Text.RegularExpressions.Regex.IsMatch(returns, @"return 1 (face-up )?monster you control to (the|your) hand") &&
                            cp.View.EnemyMonsters.Count(m => Canon(m.Code) == Canon(card.ID)) >= enemy.Monsters.Count(m => Canon(m.Code) == Canon(card.ID))))
                        return (BitConverter.GetBytes(-1), null);
                    // Their set card with a discard cost, while nothing but their field cards still has to reach the graveyard: no card was
                    // discarded for it, so it wasn't activated, only destroyed (Raigeki Break under our Heavy Storm).
                    bool UnpaidDiscard(DynamicCard card) =>
                        card.CurrentCoordinates.Location == (byte)CardLocation.SpellZone && (card.Position & 0xA) != 0 &&
                        SearchHost.Cards.Get(Canon(card.ID))?.Text is { } cost && DiscardCostText.IsMatch(cost) &&
                        needs.Grave.Keys.All(code => enemy.Monsters.Any(m => Canon(m.Code) == code) || enemy.SpellCodes.Any(s => Canon(s.Code) == code));
                    // Their set card whose zone is still face-down at the checkpoint: not activated yet (it ends in the graveyard later; the
                    // line fired Dimensional Prison on the wrong attack).
                    bool StillDown(DynamicCard card) =>
                        card.CurrentCoordinates.Location == (byte)CardLocation.SpellZone && (card.Position & 0xA) != 0 &&
                        cp.View.EnemySpells.Any(s => s.Sequence == card.CurrentCoordinates.Sequence && !FaceUp(s.Position));
                    // Their spell or trap on the chain now is already in the graveyard at that window: this chain had resolved, so the
                    // card there started a new one (2026-12-10: Mystical Space Typhoon chained to their own Pot of Greed).
                    bool ChainOverBy(ReplayCheckpoint window) => host.OpenChain.Any(link => link.Player == 1 &&
                        (SearchHost.Type(Canon(link.Code)) & 0x6) != 0 && (SearchHost.Type(Canon(link.Code)) & 0xE0000) == 0 &&
                        window.View.EnemyGrave.Count(id => Canon(id) == Canon(link.Code)) > enemy.GraveCodes.Count(id => Canon(id) == Canon(link.Code)));
                    bool fieldNeeds = needs.UpMonsters.Count > 0 || needs.UpSpells.Count > 0 || needs.SetMonsters > 0 || needs.SetSpells > 0;
                    // Their wipe on a summon, while every monster of theirs face-up now is one the checkpoint has in the graveyard instead:
                    // used on this summon, however early (Murmillo flipped into Torrential Tribute before Laquari was summoned).
                    bool WipesNow(DynamicCard card) =>
                        (SearchHost.Cards.Get(Canon(card.ID))?.Text ?? "").Contains("Summoned: Destroy all monsters", StringComparison.OrdinalIgnoreCase) &&
                        enemy.Monsters.Any(m => m.FaceUp) && enemy.Monsters.Where(m => m.FaceUp).All(m => needs.Grave.ContainsKey(Canon(m.Code)) &&
                            cp.View.EnemyMonsters.All(left => Canon(left.Code) != Canon(m.Code)));
                    // Their banishing card goes on the chain last (it resolves first) when a card of ours is banished at the checkpoint:
                    // with Mirror Force under it, Dimensional Prison got the attacker before the destruction did (2026-12-10).
                    var ourGone = Count(host.BanishedCodes(0));
                    bool banishedOurs = Count(cp.View.OwnBanished).Any(kv => kv.Value > ourGone.GetValueOrDefault(kv.Key));
                    foreach (int i in Enumerable.Range(0, cards.Length).OrderBy(i => banishedOurs &&
                                 (SearchHost.Cards.Get(Canon(cards[i].ID))?.Text ?? "").Contains("banish", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
                        if (needs.Any(Canon(cards[i].ID)) && !(Canon(cp.ChainCard) == Canon(cards[i].ID) && ChainOverBy(cp)) && !DestroyedByUs(cards[i], needs, next) && !SummonedInstead(cards[i], needs, host) &&
                            !AlreadyUp(cards[i], needs) && !(fieldNeeds && host.Phase < cp.Phase && !WipesNow(cards[i]) &&
                                (SetForGraveOnly(cards[i], needs) || needs.UpSpells.ContainsKey(Canon(cards[i].ID)))) &&
                            !FieldMonsterOnlyToGrave(cards[i], needs) && !UnpaidDiscard(cards[i]) && !StillDown(cards[i]) &&
                            // (Not a hand card the real game discarded at random, while no window of this turn has it on a chain: it went by
                            // that discard, not its own effect. 2026-12-04: D.D. Crow under Thestalos.)
                            !(cards[i].CurrentCoordinates.Location == (byte)CardLocation.Hand && Start.RandomPicks.Contains(Canon(cards[i].ID)) &&
                              !Checkpoints.Skip(next).Any(c => c.ChainCard > 0 && Canon(c.ChainCard) == Canon(cards[i].ID))) &&
                            // (A graveyard card wanted only in the graveyard: another copy is on its way there, and using this one puts
                            // nothing there. 2026-12-10: Shield Warrior banished from the graveyard as a second one was destroyed.)
                            !(cards[i].CurrentCoordinates.Location == (byte)CardLocation.Grave && needs.Grave.ContainsKey(Canon(cards[i].ID)) &&
                              !needs.UpMonsters.ContainsKey(Canon(cards[i].ID)) && !needs.UpSpells.ContainsKey(Canon(cards[i].ID))))
                            return (BitConverter.GetBytes(i), null);
                    // Their face-up monster the checkpoint no longer has (nowhere it shows: back in the deck): its own effect takes it away
                    // (a Gladiator Beast's tag-out), so it goes first among their triggers (2026-12-01: Retiari's tag-out before Secutor's
                    // summon, as the real game resolved them).
                    var lineUp = Count(enemy.Monsters.Where(m => m.FaceUp).Select(m => m.Code));
                    // Their battle trigger that takes the monster it destroyed, when the checkpoint has our destroyed monster on their
                    // side (2026-12-10: Goyo Guardian took Machina Fortress, then Fortress's trigger destroyed Goyo, so Goyo itself was
                    // only wanted in the graveyard and the line passed it).
                    if (SearchHost.Available && cp.View.EnemyMonsters.Any(m => m.Code > 0 && Canon(m.Code) is var taken &&
                            host.Summary(0).GraveCodes.Any(g => Canon(g) == taken) && !enemy.Monsters.Any(own => Canon(own.Code) == taken) &&
                            !enemy.HandCodes.Concat(enemy.GraveCodes).Any(own => Canon(own) == taken)))
                        for (int i = 0; i < cards.Length; i++)
                            if (cards[i].CurrentCoordinates.Location is (byte)CardLocation.MonsterZone or (byte)CardLocation.Grave &&
                                SearchHost.Cards.Get(Canon(cards[i].ID))?.Text is { } steals && steals.Contains("by battle", StringComparison.OrdinalIgnoreCase) &&
                                steals.Contains("Special Summon that", StringComparison.OrdinalIgnoreCase))
                                return (BitConverter.GetBytes(i), null);
                    // The real activation's window shows a monster of theirs the line hasn't summoned yet, one this effect can't bring:
                    // it was used after that summon, not at this earlier one (2026-12-10: Sirocco's priority taken before Gale was out).
                    bool AnotherArrivesFirst(DynamicCard card, ReplayCheckpoint window) =>
                        card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone && SearchHost.Available &&
                        SearchHost.Cards.Get(Canon(card.ID))?.Text is { } own && !own.Contains("Special Summon", StringComparison.OrdinalIgnoreCase) &&
                        Count(window.View.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position)).Select(m => m.Code))
                            .Any(kv => kv.Value > lineUp.GetValueOrDefault(kv.Key) && enemy.HandCodes.Any(h => Canon(h) == kv.Key));
                    // The window before the one with its effect already shows the monster with nothing on the chain: it was used after we
                    // passed there, not as the summon's priority (2026-12-10: Lyla's effect taken at once, so our pass let it resolve).
                    bool UsedAfterOurPass(DynamicCard card, ReplayCheckpoint window)
                    {
                        if (card.CurrentCoordinates.Location != (byte)CardLocation.MonsterZone || host.OpenChain.Count > 0)
                            return false;
                        int at = 0;
                        while (at < Checkpoints.Count && !ReferenceEquals(Checkpoints[at], window))
                            at++;
                        return at > 0 && at < Checkpoints.Count && Checkpoints[at - 1] is { State: BotState.SelectChain, ChainCard: <= 0, Answer.Key: "pass" } before &&
                            before.Phase == host.Phase && before.View.EnemyMonsters.Any(m => Canon(m.Code) == Canon(card.ID)) &&
                            !ArrivedSince(before.View, window.View);
                    }
                    // ...unless another monster of theirs arrived between the two windows, and is out in the line: then it is that
                    // summon's priority (2026-12-11: Sirocco's effect as the second Armed Wing arrived, our Bottomless chained to it).
                    bool ArrivedSince(SearchView before, SearchView window)
                    {
                        var had = Count(before.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position)).Select(m => m.Code));
                        var arrived = Count(window.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position)).Select(m => m.Code))
                            .Where(kv => kv.Value > had.GetValueOrDefault(kv.Key)).ToList();
                        return arrived.Count > 0 && arrived.All(kv => lineUp.GetValueOrDefault(kv.Key) >= kv.Value);
                    }
                    var realUp = Count(cp.View.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position)).Select(m => m.Code));
                    var realSeen = Count(cp.View.EnemyGrave.Concat(cp.View.EnemyBanished));
                    var lineSeen = Count(enemy.GraveCodes.Concat(host.BanishedCodes(1)));
                    for (int i = 0; i < cards.Length; i++)
                        if (cards[i].CurrentCoordinates.Location == (byte)CardLocation.MonsterZone && Canon(cards[i].ID) is var leaving &&
                            lineUp.GetValueOrDefault(leaving) > realUp.GetValueOrDefault(leaving) &&
                            realSeen.GetValueOrDefault(leaving) <= lineSeen.GetValueOrDefault(leaving))
                            return (BitConverter.GetBytes(i), null);
                    // A face-down monster still to appear on their side: their monster's effect that summons from
                    // the deck brings it.
                    if (needs.SetMonsters > 0)
                        for (int i = 0; i < cards.Length; i++)
                            if (cards[i].CurrentCoordinates.Location == (byte)CardLocation.MonsterZone &&
                                (SearchHost.Cards.Get(cards[i].ID)?.Text ?? "").Contains("from your Deck", StringComparison.OrdinalIgnoreCase) &&
                                (SearchHost.Cards.Get(cards[i].ID)?.Text ?? "").Contains("Special Summon", StringComparison.OrdinalIgnoreCase))
                                return (BitConverter.GetBytes(i), null);
                    // A monster still to appear on their side is in their graveyard now: their monster's own revival brings it (Blizzard's
                    // trigger reviving Kalut, offered on a window before the one that shows it).
                    if (needs.UpMonsters.Keys.Any(code => enemy.GraveCodes.Any(g => Canon(g) == code)))
                        for (int i = 0; i < cards.Length; i++)
                            if (cards[i].CurrentCoordinates.Location == (byte)CardLocation.MonsterZone && RevivesFromGrave(Canon(cards[i].ID)))
                                return (BitConverter.GetBytes(i), null);
                    // A card of theirs in the graveyard the checkpoint has banished: its graveyard effect banishes
                    // it. Not yet while that checkpoint is a later phase and one before it, from this phase on, still shows it in the
                    // graveyard (a quick effect keeps; 2026-12-10: Skill Successor used in the Main Phase, before our pass window; then
                    // in the Draw Phase, the identical passes skipped up to the attack's window). Nor before the attack that window shows.
                    var lineBanished = Count(host.BanishedCodes(1));
                    var banishedNeed = Count(cp.View.EnemyBanished).Where(kv => kv.Value > lineBanished.GetValueOrDefault(kv.Key)).Select(kv => kv.Key).ToHashSet();
                    if (cp.Phase > host.Phase)
                        foreach (var shown in Checkpoints.TakeWhile(c => !ReferenceEquals(c, cp)).Where(c => c.Phase >= host.Phase))
                            banishedNeed.ExceptWith(shown.View.EnemyGrave);
                    bool BeforeItsAttack(DynamicCard card, ReplayCheckpoint window) =>
                        card.CurrentCoordinates.Location == (byte)CardLocation.Grave && window.View.AttackInProgress != null && !host.Attacking;
                    for (int i = 0; i < cards.Length; i++)
                        if (cards[i].CurrentCoordinates.Location == (byte)CardLocation.Grave && banishedNeed.Contains(Canon(cards[i].ID)) &&
                            !BeforeItsAttack(cards[i], cp))
                            return (BitConverter.GetBytes(i), null);
                    // Their hand smaller at the checkpoint and the graveyard still missing a card: an effect whose cost discards (2026-11-30:
                    // Gladiator Beast Heraklinos discarding Sangan to negate our Miracle Dig; the line let Dig resolve).
                    if (enemy.Hand > cp.View.EnemyHandCount && SearchHost.Available &&
                        (host.Phase == cp.Phase || IsBattle(host.Phase) && IsBattle(cp.Phase)) &&
                        needs.Grave.Keys.Any(code => !enemy.Monsters.Any(m => Canon(m.Code) == code) && !enemy.SpellCodes.Any(sp => Canon(sp.Code) == code)))
                        for (int i = 0; i < cards.Length; i++)
                            if (cards[i].CurrentCoordinates.Location != (byte)CardLocation.Hand &&
                                SearchHost.Cards.Get(Canon(cards[i].ID))?.Text is { } discardText && DiscardCostText.IsMatch(discardText))
                                return (BitConverter.GetBytes(i), null);
                    // Our window before that one had nothing of theirs on its chain and we activated there: their card answered ours, so it
                    // waits for our link (2026-12-11: Mystical Space Typhoon chained to our Trap Dustshoot in their Draw Phase was played
                    // first, and the Dustshoot window never came).
                    bool AnswersOurs(ReplayCheckpoint window) => host.OpenChain.Count == 0 &&
                        Checkpoints.Skip(next).TakeWhile(c => !ReferenceEquals(c, window))
                            .Any(c => c is { State: BotState.SelectChain, ChainCard: <= 0, Answer: not null } && !Declined(c));
                    // The card a coming chain window of this phase has on the real chain (ChainCard): its activation (2026-12-01: Retiari's
                    // banish trigger beside Bestiari's, summoned together by Secutor's tag-out; the line passed it).
                    for (int i = 0; i < cards.Length; i++)
                        if (!StillDown(cards[i]) && Checkpoints.Skip(next).TakeWhile(c => c.Phase == host.Phase || IsBattle(c.Phase) && IsBattle(host.Phase))
                                .FirstOrDefault(c => c.ChainCard > 0 && Canon(c.ChainCard) == Canon(cards[i].ID)) is { } window &&
                            !AnotherArrivesFirst(cards[i], window) && !UsedAfterOurPass(cards[i], window) && !AnswersOurs(window) && !ChainOverBy(window) &&
                            !BeforeItsAttack(cards[i], window))
                            return (BitConverter.GetBytes(i), null);
                    // Their trigger that changes only our side (Raiza's bounce): a face-up card of theirs on the
                    // field, not a card from their hand or a set one.
                    if (TheirEffectOnUs(host, cp, needs))
                        for (int i = 0; i < cards.Length; i++)
                            if (cards[i].CurrentCoordinates.Location == (byte)CardLocation.MonsterZone && (cards[i].Position & 0x5) != 0)
                                return (BitConverter.GetBytes(i), null);
                    return (chain.Forced ? BitConverter.GetBytes(0) : BitConverter.GetBytes(-1), null);
                }
                case SelectOptionData { Options: { } options } when
                    needs.UpSpells.ContainsKey(VolcanicEmission) ||
                    needs.UpMonsters.Keys.Any(code => SearchHost.Cards.Get(code)?.Name.StartsWith("Volcanic ", StringComparison.Ordinal) == true):
                {
                    // A newly visible Volcanic monster accounts for the trap's summon branch.
                    int choice = Array.IndexOf(options, VolcanicEmission * 16 + 1);
                    if (choice < 0 && host.ResolvingChainEffect is { Player: 1, Code: VolcanicEmission })
                        choice = Array.IndexOf(options, VolcanicEmission * 16 + 4);
                    return (choice >= 0 ? BitConverter.GetBytes(choice) : null, null);
                }
                // Their Enemy Controller's mode: a battle position change while a coming checkpoint still has all our monsters as ours, else
                // the control mode (2026-11-30: it turned our attacker to defence; the line took control of it instead).
                case SelectOptionData { Options: { } ecOptions } when
                    Array.IndexOf(ecOptions, CardId.EnemyController * 16 + 1) is var positionMode and >= 0 &&
                    Array.IndexOf(ecOptions, CardId.EnemyController * 16 + 2) is var controlMode and >= 0:
                {
                    int ours = host.Summary(0).Monsters.Count;
                    // A window with it still on the chain shows no change to our side yet, but the control mode's tribute is already paid.
                    bool tributed = cp.ChainCard > 0 && Canon(cp.ChainCard) == Canon(CardId.EnemyController) &&
                        cp.View.EnemyMonsters.Count < enemy.Monsters.Count;
                    bool kept = !tributed && Checkpoints.Skip(next).Take(3).Any(c => c.View.OwnMonsters.Count >= ours);
                    return (BitConverter.GetBytes(kept ? positionMode : controlMode), null);
                }
                // "Set 1 Spell/Trap from your hand?" (Dust Tornado): only when the checkpoint has a set card the line doesn't
                // (2026-12-10: the line set one the real game kept).
                case SelectYesNoData { Description: > 16 } set when SearchHost.Available &&
                    (SearchHost.Cards.Get(set.Description >> 4)?.Text ?? "").Contains("Set 1 Spell/Trap from your hand", StringComparison.OrdinalIgnoreCase):
                    return (new[] { (byte)(cp.View.EnemySpells.Count(s => !FaceUp(s.Position)) > enemy.SpellCodes.Count(s => !s.FaceUp) ? 1 : 0) }, null);
                case SelectYesNoData { Description: CardId.RykoLightswornHunter * 16 + 1 }:
                {
                    // The current Ryko script asks whether to destroy before offering a target.
                    var own = host.Summary(0);
                    bool destroyed = cp.View.OwnMonsters.Count < own.Monsters.Count ||
                        cp.View.OwnSpells.Count < own.SpellCodes.Count;
                    return (new[] { (byte)(destroyed ? 1 : 0) }, null);
                }
                case SelectEffectYnData yn:
                {
                    // A trigger that sends a card from their deck to the graveyard: only when the checkpoint's
                    // graveyard has a card their field in the line can't account for.
                    // (A checkpoint with more of a monster in their graveyard than their side and hand hold between them: the send put it
                    // there, though windows between may hide it (2026-12-10: Swap Frog's Substitoad showed only at the attack).)
                    bool sendsLater = DeckToGrave(Canon(yn.EffectCard.ID)) &&
                        Checkpoints.Skip(next).Any(later => later.View.EnemyGrave.Select(Canon).GroupBy(code => code).Any(copies =>
                            // (A copy of it standing on the field in that checkpoint too counts: the one in the graveyard is another, sent from the
                            // deck. 2026-12-04: Armageddon Knight's send of Vayu beside a set Vayu.)
                            (SearchHost.Type(copies.Key) & 0x1) != 0 && copies.Count() + later.View.EnemyMonsters.Count(m => m.Code > 0 && Canon(m.Code) == copies.Key) >
                                enemy.HandCodes.Concat(enemy.Monsters.Select(m => m.Code))
                                    .Concat(enemy.GraveCodes).Concat(host.BanishedCodes(1)).Count(have => Canon(have) == copies.Key)));
                    // (Not when a coming window of this phase has this card on the real chain: nothing is sent yet while it waits there
                    // (2026-12-11: Armageddon Knight's effect declined, and our window on it never came).)
                    if (DeckToGrave(Canon(yn.EffectCard.ID)) && !sendsLater &&
                        !Checkpoints.Skip(next).TakeWhile(c => c.Phase == host.Phase)
                            .Any(c => c.ChainCard > 0 && Canon(c.ChainCard) == Canon(yn.EffectCard.ID)) &&
                        !needs.Grave.Keys.Any(code => !enemy.Monsters.Any(m => Canon(m.Code) == code) && !enemy.SpellCodes.Any(s => Canon(s.Code) == code)))
                        return (new byte[] { 0 }, null);
                    // A trigger that wipes the whole field (Black Rose Dragon), while the checkpoint still has cards of theirs that are out now:
                    // not used (2026-12-10: their two Black Whirlwinds went with it).
                    if ((SearchHost.Cards.Get(Canon(yn.EffectCard.ID))?.Text ?? "").Contains("destroy all cards on the field", StringComparison.OrdinalIgnoreCase) &&
                        enemy.SpellCodes.Any(s => cp.View.EnemySpells.Any(kept => Canon(kept.Code) == Canon(s.Code))))
                        return (new byte[] { 0 }, null);
                    // ...also in our turn, when a monster still has to appear on their side: their trigger brings
                    // it....and in their turn, a reviving trigger in an earlier phase than the checkpoint's while a
                    // monster still has to appear.
                    // Not when the card is in the graveyard at the checkpoint too and the line already holds a monster that has gone by then:
                    // that one was the tribute, and this card stayed down (Treeborn Frog declined, the token tributed for Caius).
                    int reviver = Canon(yn.EffectCard.ID);
                    bool earlierRevive = host.TurnPlayer == 1 && host.Phase < cp.Phase && needs.UpMonsters.Count > 0 &&
                                         RevivesFromGrave(reviver) &&
                                         // It left the graveyard by then, or is out, or a monster still to appear needs a Tribute: otherwise
                                         // it stayed down (2026-12-10: Treeborn Frog revived beside a Swap Frog that was Normal Summoned).
                                         (needs.UpMonsters.ContainsKey(reviver) ||
                                          Count(cp.View.EnemyGrave).GetValueOrDefault(reviver) < Count(enemy.GraveCodes).GetValueOrDefault(reviver) ||
                                          needs.UpMonsters.Keys.Any(m => SearchHost.Cards.Get(m) is { Level: >= 5 })) &&
                                         // (An effect in the graveyard only: Junk Synchron or Blizzard on the field is not "a reviver that stayed down".)
                                         !((yn.EffectCard.CurrentCoordinates.Location & (int)CardLocation.Grave) != 0 &&
                                           Count(cp.View.EnemyGrave).GetValueOrDefault(reviver) is var staysDown and > 0 &&
                                           staysDown >= Count(enemy.GraveCodes).GetValueOrDefault(reviver) &&
                                           enemy.Monsters.Any(m => m.FaceUp && cp.View.EnemyMonsters.All(left => Canon(left.Code) != Canon(m.Code))));
                    // Their monster on the field reviving another, and one the checkpoint shows has left their graveyard for it (Blizzard's
                    // Shura on its Normal Summon).
                    bool revivesNeeded = host.TurnPlayer == 1 && (yn.EffectCard.CurrentCoordinates.Location & (int)CardLocation.Grave) == 0 &&
                        RevivesFromGrave(reviver) &&
                        needs.UpMonsters.Keys.Any(m => Count(cp.View.EnemyGrave).GetValueOrDefault(m) < Count(enemy.GraveCodes).GetValueOrDefault(m));
                    bool addsToHand = HandGain(Canon(yn.EffectCard.ID)) > 0 && enemy.Hand < cp.View.EnemyHandCount;
                    // Their search trigger while a monster the checkpoint shows is nowhere on their side or in their hand: it fetched it
                    // (Black Whirlwind for the Gale that made Goyo), though their hand is no smaller for it by then.
                    bool fetches = HandGain(Canon(yn.EffectCard.ID)) > 0 &&
                        SearchHost.Cards.Get(Canon(yn.EffectCard.ID))?.Text is { } search && search.Contains("from your Deck", StringComparison.OrdinalIgnoreCase) &&
                        needs.Grave.Keys.Concat(needs.UpMonsters.Keys).Any(code => (SearchHost.Type(code) & 0x1) != 0 && !ExtraDeckMonster(code) &&
                            !enemy.HandCodes.Concat(enemy.Monsters.Select(m => m.Code)).Concat(enemy.GraveCodes).Any(have => Canon(have) == code));
                    // (The chain card of a coming window in this phase, not only the next checkpoint's: passed windows can come first
                    // (2026-12-01: Retiari's banish, summoned by Secutor's tag-out, two passed windows before the real chain).)
                    bool observedTrigger = Checkpoints.Skip(next).TakeWhile(c => c.Phase == host.Phase || IsBattle(c.Phase) && IsBattle(host.Phase))
                        .Any(c => c.ChainCard > 0 && Canon(c.ChainCard) == Canon(yn.EffectCard.ID));
                    // Their trigger that destroys, banishes or returns cards, and a coming checkpoint in this phase has fewer of our cards on the
                    // field or more of ours banished than the line: it's that effect (2026-11-30/12-01: Gyzarus destroying our two monsters,
                    // Retiari summoned by Secutor banishing our Vayu from the graveyard). Its window comes before the change shows.
                    var ourBanished = Count(host.BanishedCodes(0));
                    var ourSide = host.Summary(0);
                    int ourField = ourSide.Monsters.Count + ourSide.SpellCodes.Count;
                    // (In our turn too when it's our banished pile that grows; our field shrinks for many reasons of our own.)
                    bool banishesOurs = SearchHost.Available &&
                        SearchHost.Cards.Get(Canon(yn.EffectCard.ID))?.Text is { } ynText &&
                        HitsCardsText.IsMatch(ynText) &&
                        // (And the first checkpoint after this phase: a trigger at the end of their battle shows first in Main Phase 2,
                        // 2026-12-10: Retiari's banish declined.)
                        Checkpoints.Skip(next).TakeWhile(c => c.Phase == host.Phase || IsBattle(c.Phase) && IsBattle(host.Phase))
                            .Concat(Checkpoints.Skip(next).SkipWhile(c => c.Phase == host.Phase || IsBattle(c.Phase) && IsBattle(host.Phase)).Take(1))
                            .Any(c => Count(c.View.OwnBanished).Any(kv => kv.Value > ourBanished.GetValueOrDefault(kv.Key)) ||
                                      host.TurnPlayer == 1 && c.View.OwnMonsters.Count + c.View.OwnSpells.Count < ourField);
                    // Their monster's targeting trigger, our next prompt a pick, and a monster of ours that answers being targeted by one:
                    // that pick is its answer, before anything is destroyed (2026-12-10: Gyzarus targeting Machina Fortress).
                    bool targetsAnswerer = host.TurnPlayer == 1 && cp.State == BotState.SelectCard && cp.Phase == host.Phase && SearchHost.Available &&
                        (yn.EffectCard.CurrentCoordinates.Location & (int)CardLocation.MonsterZone) != 0 &&
                        SearchHost.Cards.Get(Canon(yn.EffectCard.ID))?.Text is { } targetText && HitsCardsText.IsMatch(targetText) &&
                        ourSide.Monsters.Any(m => m.FaceUp && AnswersTargeting(Canon(m.Code)));
                    // Their face-up monster's own trigger, the checkpoint without it (and not in their graveyard or banished: back in the deck):
                    // its tag-out (2026-11-30: Samnite's at the end of the battle).
                    int leaving = Canon(yn.EffectCard.ID);
                    bool tagsOut = host.TurnPlayer == 1 && yn.EffectCard.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone &&
                        Count(enemy.Monsters.Where(m => m.FaceUp).Select(m => m.Code)).GetValueOrDefault(leaving) >
                        Count(cp.View.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position)).Select(m => m.Code)).GetValueOrDefault(leaving) &&
                        Count(cp.View.EnemyGrave.Concat(cp.View.EnemyBanished)).GetValueOrDefault(leaving) <=
                        Count(enemy.GraveCodes.Concat(host.BanishedCodes(1))).GetValueOrDefault(leaving);
                    // The board is already our next chain window's and that window hasn't come: something of theirs opens it, and activating
                    // a trigger changes no board until it resolves (2026-12-02: Shura's trigger after its battle; our Dupe Frog was chain link 2).
                    bool opensWindow = host.TurnPlayer == 1 && cp.State == BotState.SelectChain &&
                        SameCheckpointBoard(Key(BotState.SelectChain, host), Key(BotState.SelectChain, cp.View), cp.Phase);
                    return (new[] { (byte)(targetsAnswerer || sendsLater || opensWindow || TheirEffectOnUs(host, cp, needs) || OwnTrigger(host, cp) || earlierRevive || addsToHand || fetches || observedTrigger || banishesOurs || tagsOut || revivesNeeded ||
                                           host.TurnPlayer == 0 && (needs.UpMonsters.Count > 0 || needs.SetMonsters > 0) ? 1 : 0) }, null);
                }
                // Their number for a mill cost (Card Trooper's 1-3): as many as the graveyard cards the checkpoint still needs.
                case AnnounceNumberData announce when needs.Grave.Values.Sum() is int milling and > 0 &&
                                                      Array.IndexOf(announce.SelectableOptions ?? Array.Empty<int>(), milling) is int at and >= 0:
                    return (BitConverter.GetBytes(at), null);
                case SelectPositionData position:
                {
                    int code = Canon(position.CardID);
                    byte want = needs.Defense.GetValueOrDefault(code) > 0 ? (byte)CardPosition.FaceUpDefence
                        : needs.Attack.GetValueOrDefault(code) > 0 ? (byte)CardPosition.FaceUpAttack
                        : needs.SetMonsters > 0 ? (byte)CardPosition.FaceDownDefence
                        // (Gone again by a Battle Phase checkpoint: it fought, so it came out in attack (2026-12-10: Machina Fortress in
                        // defence could not make the attack that destroyed it).)
                        : IsBattle(cp.Phase) && cp.View.EnemyMonsters.All(m => Canon(m.Code) != code) ? (byte)CardPosition.FaceUpAttack : (byte)0;
                    return want != 0 && (position.Positions ?? Array.Empty<byte>()).Contains(want) ? (new[] { want }, null) : (null, null);
                }
            }
            // Their revive from their graveyard (Call of the Haunted) while two Level 3 or lower Beasts still have to appear that
            // aren't in their graveyard: Rescue Cat, which goes straight back as its cost and brings them from the deck (2026-11-30:
            // Call of the Haunted on Rescue Cat for two Samnites; the checkpoint's graveyard has the Cat again, so the outcome
            // pick never saw it move).
            if (prompt.Data is SelectCardData { SelectionHint: (int)DHint.SPSUMMON, Minimum: 1, Maximum: 1, SelectableCards: { Length: > 0 } catPick } &&
                catPick.All(c => c.CurrentCoordinates is { Controller: 0, Location: (byte)CardLocation.Grave }) &&
                Array.FindIndex(catPick, c => Canon(c.ID) == RescueCat) is var cat and >= 0 &&
                needs.UpMonsters.Where(kv => !enemy.GraveCodes.Any(g => Canon(g) == kv.Key) &&
                                             SearchHost.Cards.Get(kv.Key) is { Level: <= 3, Race: (int)CardRace.Beast })
                    .Sum(kv => kv.Value) >= 2)
                return (new[] { (byte)1, (byte)cat }, null);
            if (prompt.Data is SelectCardData { SelectionHint: (int)DHint.SPSUMMON, Minimum: 1, Maximum: 1, SelectableCards.Length: > 0 } revivePick &&
                enemy.Monsters.Any(m => Canon(m.Code) == CardId.KinkaByo && m.FaceUp) &&
                revivePick.SelectableCards.All(c => c.CurrentCoordinates is { Controller: 0, Location: (byte)CardLocation.Grave }))
            {
                // The revived card can return to the same graveyard before the next checkpoint.
                // Prefer Moja for King's tribute, or a tuner for the observed Synchro.
                var cards = revivePick.SelectableCards;
                int material = -1;
                if (needs.UpMonsters.ContainsKey(CardId.KingOfTheBeasts) &&
                    enemy.GraveCodes.Any(code => Canon(code) == CardId.KingOfTheBeasts))
                    material = Array.FindIndex(cards, c => Canon(c.ID) == CardId.Moja);
                else if (needs.UpMonsters.Keys.Any(code => (SearchHost.Type(code) & (int)CardType.Synchro) != 0) &&
                    !enemy.Monsters.Any(m => m.FaceUp && (m.Type & (int)CardType.Tuner) != 0 && needs.Grave.ContainsKey(Canon(m.Code))))
                    material = Array.FindIndex(cards, c => (SearchHost.Type(Canon(c.ID)) & (int)CardType.Tuner) != 0);
                if (material >= 0)
                    return (new[] { (byte)1, (byte)material }, null);
            }
            return (OutcomePick(prompt.Data, host, next, 1), null);
        }

        /// <summary>Their one-card pick of a card in their own graveyard the checkpoint's chain link targets (ChainTargets), or -1.
        /// (The pick is theirs: controller 0 is their side.)</summary>
        private static int ChainTargetIndex(SelectCardData pick, ReplayCheckpoint cp)
        {
            if (cp.ChainTargets is not { Count: > 0 } targets || pick.Minimum > 1)
                return -1;
            var cards = pick.SelectableCards ?? Array.Empty<DynamicCard>();
            return Array.FindIndex(cards, card => card.CurrentCoordinates is { Controller: 0, Location: (byte)CardLocation.Grave } &&
                targets.Any(t => Canon(t) == Canon(card.ID)));
        }

        /// <summary>Their set card that the real chain had on it only in a later phase, face-down at every window until then: not yet
        /// (2026-12-11: Icarus Attack of their End Phase fired in the Main Phase, onto other targets).</summary>
        private bool SetForALaterPhase(int code, int sequence, int next, int phase)
        {
            foreach (var window in Checkpoints.Skip(next))
            {
                if (window.ChainCard > 0 && Canon(window.ChainCard) == Canon(code))
                    return window.Phase > phase && !(IsBattle(window.Phase) && IsBattle(phase));
                if (!window.View.EnemySpells.Any(s => s.Sequence == sequence && !FaceUp(s.Position)))
                    return false;
            }
            return false;
        }

        /// <summary>Their card the real chain first had on it in Main Phase 2, face-up in no window until then, while damage to us is
        /// still to come by that window: played after the attacks.</summary>
        private bool InMainPhase2Only(int code, int next, int ourLife)
        {
            int canon = Canon(code);
            foreach (var window in Checkpoints.Skip(next))
            {
                if (window.ChainCard > 0 && Canon(window.ChainCard) == canon)
                    return window.Phase == (int)DuelPhase.Main2 && window.View.LifePoints[0] < ourLife;
                if (window.View.EnemySpells.Any(s => s.Code > 0 && FaceUp(s.Position) && Canon(s.Code) == canon))
                    return false;
            }
            return false;
        }

        internal static byte[]? SelectChainFieldTargets(SelectCardData pick, IReadOnlyList<ChainFieldTarget> targets)
        {
            var cards = pick.SelectableCards ?? Array.Empty<DynamicCard>();
            var known = Enumerable.Range(0, cards.Length).Where(i =>
            {
                var at = cards[i].CurrentCoordinates;
                return targets.Contains(new ChainFieldTarget(1 - at.Controller, at.Location, at.Sequence));
            }).ToList();
            return known.Count == targets.Count && known.Count >= pick.Minimum && known.Count <= pick.Maximum
                ? [(byte)known.Count, .. known.Select(i => (byte)i)] : null;
        }

        /// <summary>A face-up monster of theirs whose only need is another face-up copy: it's already there, so its
        /// effect makes nothing the checkpoint wants.</summary>
        private static bool AlreadyUp(DynamicCard card, Needs needs)
        {
            int code = Canon(card.ID);
            return card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone && FaceUp(card.Position) &&
                   needs.Grave.GetValueOrDefault(code) <= 0 && needs.UpSpells.GetValueOrDefault(code) <= 0;
        }

        /// <summary> A face-up monster of theirs whose only need is the graveyard, its effect not one that sends
        /// itself there (a tribute or send of "this card"): using the effect doesn't get it there, a destruction
        /// does.
        /// </summary>
        private static bool FieldMonsterOnlyToGrave(DynamicCard card, Needs needs)
        {
            int code = Canon(card.ID);
            return card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone && FaceUp(card.Position) &&
                   needs.Grave.GetValueOrDefault(code) > 0 && needs.UpMonsters.GetValueOrDefault(code) <= 0 && needs.UpSpells.GetValueOrDefault(code) <= 0 &&
                   !(SearchHost.Available && SearchHost.Cards.Get(code)?.Text is { } text &&
                     System.Text.RegularExpressions.Regex.IsMatch(text, @"(tribute|send) this card", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        }

        /// <summary>A set spell/trap of theirs the checkpoint only has in the graveyard: before an earlier phase's
        /// summons and sets are made, it waits.</summary>
        private static bool SetForGraveOnly(DynamicCard card, Needs needs)
        {
            int code = Canon(card.ID);
            return card.CurrentCoordinates.Location == (byte)CardLocation.SpellZone && !FaceUp(card.Position) &&
                   needs.Grave.GetValueOrDefault(code) > 0 && needs.UpSpells.GetValueOrDefault(code) <= 0;
        }

        /// <summary> Their effect on offer (a trigger) is the one the real game used: in their own turn, in the
        /// checkpoint's phase, with their side as the checkpoint has it but ours not.
        /// </summary>
        private static bool TheirEffectOnUs(DuelHost host, ReplayCheckpoint cp, Needs needs) =>
            host.TurnPlayer == 1 && host.Phase == cp.Phase &&
            // (Their graveyard may still differ: a trigger can fill it)
            needs.UpMonsters.Count == 0 && needs.UpSpells.Count == 0 && needs.SetMonsters <= 0 && needs.SetSpells <= 0 &&
            Key(BotState.SelectChain, host) != Key(BotState.SelectChain, cp.View);

        /// <summary> A monster in their hand the checkpoint has face-up (and nowhere else new), at a chain window
        /// in their own Main Phase: they summon it at their main prompt instead. Outside their Main Phase a hand
        /// monster that turns up face-up summoned itself (Gorz, Battle Fader).
        /// </summary>
        private static bool SummonedInstead(DynamicCard card, Needs needs, DuelHost host)
        {
            int code = Canon(card.ID);
            return card.CurrentCoordinates.Location == (byte)CardLocation.Hand && host.TurnPlayer == 1 &&
                   !IsBattle(host.Phase) &&
                   needs.UpMonsters.GetValueOrDefault(code) > 0 && needs.Grave.GetValueOrDefault(code) == 0;
        }

        /// <summary>Their own turn, the checkpoint in the line's phase, and the board not yet the checkpoint's: their triggers are used.</summary>
        // (An end-of-battle trigger is asked as the game moves on to Main Phase 2, the window it opens still read
        // as the Battle Phase)
        private static bool OwnTrigger(DuelHost host, ReplayCheckpoint cp) =>
            host.TurnPlayer == 1 && (IsBattle(cp.Phase) ? IsBattle(host.Phase) || host.Phase == (int)DuelPhase.Main2 : cp.Phase == host.Phase) &&
            Key(BotState.SelectChain, host) != Key(BotState.SelectChain, cp.View);

        /// <summary> A set card of theirs the checkpoint has in their graveyard, which our own answers on the way
        /// there destroy: one of our recorded picks up to that checkpoint takes a face-down card. Not activated
        /// then.
        /// </summary>
        private bool DestroyedByUs(DynamicCard card, Needs needs, int next)
        {
            int code = Canon(card.ID);
            if (card.CurrentCoordinates.Location != (byte)CardLocation.SpellZone || (card.Position & 0x5) != 0 ||
                needs.Grave.GetValueOrDefault(code) <= 0 || needs.UpSpells.GetValueOrDefault(code) > 0)
                return false;
            // (The picked zone, when recorded: a pick of their face-down monster destroys no set spell/trap (2026-12-10: Raiza returned
            // the face-down Vayu, and the line kept their Bottomless down).)
            int zone = card.CurrentCoordinates.Sequence;
            bool PicksFaceDown(ReplayCheckpoint c) => c.Answer is { } a && a.Key.StartsWith("pick:") &&
                (a.Exact ?? a.Key).Split(':', '+').Any(part => part.StartsWith("0@") &&
                    (part[2..].Split('.') is not [_, var location, var sequence] ||
                     location == ((int)CardLocation.SpellZone).ToString() && sequence == zone.ToString()));
            // ...or already picked by the activation now on the chain, before their window opened (2026-12-01: our Mystical Space
            // Typhoon's target picked, then their window: the line chained the set Solemn Judgment, paying half their LP).
            for (int k = Math.Min(next, Checkpoints.Count) - 1; k >= 0 && Checkpoints[k].State is not (BotState.SelectIdleCmd or BotState.SelectBattleCmd); k--)
                if (PicksFaceDown(Checkpoints[k]))
                    return true;
            for (int k = next; k < Checkpoints.Count; k++)
            {
                if (PicksFaceDown(Checkpoints[k]))
                    return true;
                if (Count(Checkpoints[k].View.EnemyGrave).GetValueOrDefault(code) > 0 && k > next)
                    break;
            }
            return false;
        }

        /// <summary>
        /// The phase their main / battle moves head for: the next checkpoint's, or when it's still in the line's phase (nothing left to do
        /// there: Omega's header can show the phase a step late), the first later checkpoint's that is in another phase.
        /// </summary>
        private int PhaseAhead(int next, int linePhase)
        {
            static int Stage(int p) => IsBattle(p) ? (int)DuelPhase.BattleStart : p;
            for (int k = next; k < Checkpoints.Count; k++)
                if (Stage(Checkpoints[k].Phase) != Stage(linePhase))
                    return Checkpoints[k].Phase;
            return Checkpoints[next].Phase;
        }

        /// <summary>What the rebuild dealt them (for a miss): their known hand, deck top, Extra Deck and named set cards.</summary>
        public string DescribeStart()
        {
            static string Names(IEnumerable<int> ids) => string.Join(", ", ids.Select(OmegaBotWrapper.Logging.CardNames.Get));
            return $"dealt them: hand [{Names(Start.EnemyKnownHand)}] + {Math.Max(0, Start.EnemyHandCount - Start.EnemyKnownHand.Count)} unknown; " +
                   $"deck top [{Names(Start.EnemyDeckTop)}]; Extra Deck [{Names(Start.EnemyKnownExtra)}]; named sets [{Names(Start.EnemyMonsters.Concat(Start.EnemySpells).Where(c => c.Code > 0 && !FaceUp(c.Position)).Select(c => c.Code))}]; " +
                   $"our deck top [{Names(Start.KnownTop.Take(5))}], forced draws [{Names(Start.ForcedDraws)}], mills [{Names(Start.ForcedMills)}], their mills [{Names(Start.EnemyForcedMills)}]";
        }

        private static string Describe(Needs n)
        {
            var parts = new List<string>();
            static string Names(Dictionary<int, int> d) => string.Join(", ", d.Select(kv => $"{OmegaBotWrapper.Logging.CardNames.Get(kv.Key)}{(kv.Value > 1 ? $" x{kv.Value}" : "")}"));
            if (n.UpMonsters.Count > 0) parts.Add($"face-up monsters {Names(n.UpMonsters)}");
            if (n.UpSpells.Count > 0) parts.Add($"face-up spells/traps {Names(n.UpSpells)}");
            if (n.Grave.Count > 0) parts.Add($"graveyard {Names(n.Grave)}");
            if (n.SetMonsters > 0) parts.Add($"{n.SetMonsters} more set monster(s)");
            if (n.SetSpells > 0) parts.Add($"{n.SetSpells} more set spell/trap(s)");
            return parts.Count == 0 ? "their side already matches; the real game's next step isn't visible on their side" : "still missing " + string.Join("; ", parts);
        }

        /// <summary>
        /// A card pick, as the real game came out (their picks, and ours the real game never asked us: a lone tribute it took for us): the
        /// picking player's cards that moved by the next checkpoint (a hand card that turned up on the field or in the graveyard, a field card
        /// that left, a graveyard card that left, a known card from the deck), the other player's cards that are gone there. Looks further
        /// ahead when nothing fits the next checkpoint (an attack target that only goes at the damage). Null: the quick policy picks.
        /// </summary>
        // This card and a monster they have face-up make the Levels of a Synchro monster the target shows and the line hasn't.
        private static bool MakesSynchro(int code, SearchView target, SideSummary enemy) =>
            SearchHost.Cards.Get(code) is { } material && target.EnemyMonsters.Any(m => m.Code > 0 && (SearchHost.Type(Canon(m.Code)) & 0x2000) != 0 &&
                !enemy.Monsters.Any(o => Canon(o.Code) == Canon(m.Code)) && enemy.Monsters.Any(f => f.FaceUp &&
                    SearchHost.Cards.Get(Canon(f.Code)) is { } partner && ((SearchHost.Type(Canon(f.Code)) ^ SearchHost.Type(code)) & 0x1000) != 0 &&
                    partner.Level + material.Level == SearchHost.Cards.Get(Canon(m.Code))?.Level));

        // A later checkpoint has more of their card out of the hand than the line, by more than the other copies they hold can give.
        private bool PlayedLater(int code, int copiesHeld, int from, DuelHost host)
        {
            var enemy = host.Summary(1);
            int now = enemy.Monsters.Select(m => m.Code).Concat(enemy.SpellCodes.Select(s => s.Code)).Concat(enemy.GraveCodes)
                .Concat(host.BanishedCodes(1)).Count(id => Canon(id) == code);
            return Checkpoints.Skip(from).Any(cp => cp.View.EnemyMonsters.Select(m => m.Code).Concat(cp.View.EnemySpells.Select(s => s.Code))
                .Concat(cp.View.EnemyGrave).Concat(cp.View.EnemyBanished).Count(id => Canon(id) == code) - now >= copiesHeld);
        }

        private byte[]? OutcomePick(object data, DuelHost host, int next, int player)
        {
            var (cards, min, max) = data switch
            {
                SelectCardData d => (d.SelectableCards, d.Minimum, d.Maximum),
                SelectTributeData d => (d.SelectableCards, d.Minimum, d.Maximum),
                SelectUnselectCardData d => (d.SelectableCards, Math.Max(1, d.Minimum), d.Maximum),
                SelectSumData d => (d.SelectableCards, Math.Max(1, d.Minimum), Math.Max(d.Maximum, d.SelectableCards?.Length ?? 0)),
                _ => (null, 0, 0),
            };
            if (cards == null || cards.Length == 0)
                return null;
            var lines = new[] { host.Summary(0), host.Summary(1) };
            for (int k = next; k < Checkpoints.Count; k++)
            {
                var t = Checkpoints[k].View;
                // Per engine side (0 = us, 1 = them): the checkpoint's cards, and the line's.
                var tField = new[] { t.OwnMonsters.Concat(t.OwnSpells), t.EnemyMonsters.Concat(t.EnemySpells) };
                var tPlaced = new[] { Count(t.OwnMonsters.Select(m => m.Code).Concat(t.OwnSpells.Select(s => s.Code)).Concat(t.OwnGrave).Concat(t.OwnBanished)),
                                      Count(t.EnemyMonsters.Select(m => m.Code).Concat(t.EnemySpells.Select(s => s.Code)).Concat(t.EnemyGrave).Concat(t.EnemyBanished)) };
                var tGrave = new[] { Count(t.OwnGrave), Count(t.EnemyGrave) };
                // (Banished too, as the checkpoint's count has them: 2026-12-01, their banished Sirocco counted as still to come from the deck.)
                var lPlaced = lines.Select((l, side) => Count(l.Monsters.Select(m => m.Code).Concat(l.SpellCodes.Select(s => s.Code)).Concat(l.GraveCodes)
                    .Concat(host.BanishedCodes(side)))).ToArray();
                var lGrave = lines.Select(l => Count(l.GraveCodes)).ToArray();
                // Two links of one chain (their two Equestes) must not take back the same card.
                foreach (var (side, targeted) in host.GraveCardsAlreadyTargeted())
                    lGrave[side][Canon(targeted)] = lGrave[side].GetValueOrDefault(Canon(targeted)) - 1;
                var tOurHand = Count(t.OwnHand);
                var lOurHand = Count(lines[0].HandCodes);
                var chosen = new List<byte>();
                // Their hand cards the checkpoint has in their graveyard first: a cost or discard sends one there,
                // not the card they still play. Their deck cards the checkpoint has placed: one per copy still
                // missing (Rescue Cat's two recruits, Samnite + Test Tiger, not the first two Test Tigers offered).
                var deckNeed = new Dictionary<int, int>();
                bool TakeDeckNeed(int code)
                {
                    int left = deckNeed.TryGetValue(code, out int n) ? n : tPlaced[1].GetValueOrDefault(code) - lPlaced[1].GetValueOrDefault(code) -
                        // (Picked already, one card to a prompt: they haven't left the deck yet.)
                        (data is SelectUnselectCardData ? host.UnselectPicked.Count(id => Canon(id) == code) : 0);
                    deckNeed[code] = left - 1;
                    return left > 0;
                }
                var rank = Enumerable.Range(0, cards.Length).Select(i =>
                {
                    var at = cards[i].CurrentCoordinates;
                    int side = at.Controller == 0 ? player : 1 - player;
                    if (player == 1 && data is SelectCardData { SelectionHint: (int)DHint.DESTROY })
                        return side == 0 ? 0 : 1;
                    if (side != 1)
                        return 1;
                    int code = Canon(cards[i].ID);
                    // Our pick of their hand card back to the deck (Trap Dustshoot; the real pick hidden, "pick:0@hand"): not a card the
                    // checkpoint has them play later (2026-12-01: the line shuffled their Sirocco, which the real game then summoned).
                    if (player == 0 && at.Location == (byte)CardLocation.Hand && data is SelectCardData { SelectionHint: (int)DHint.TODECK } &&
                        tPlaced[1].GetValueOrDefault(code) > lPlaced[1].GetValueOrDefault(code))
                        return 2;
                    // Their summoning card itself in its own discard sum (it goes to the graveyard and is summoned from there): first,
                    // when the checkpoint has no more copies of it in their graveyard than the line.
                    if (data is SelectSumData && TheirSummoning is { } summoning && summoning.Code == code &&
                        summoning.Location == at.Location && summoning.Sequence == at.Sequence &&
                        tGrave[1].GetValueOrDefault(code) <= lGrave[1].GetValueOrDefault(code))
                        return -1;
                    return at.Location switch
                    {
                        (byte)CardLocation.Hand when tGrave[1].GetValueOrDefault(code) > lGrave[1].GetValueOrDefault(code) => 0,
                        // ...and for a banish, the one the checkpoint has banished (Allure of Darkness taking Sirocco, not the Blizzard
                        // they summon next).
                        (byte)CardLocation.Hand when data is SelectCardData { SelectionHint: (int)DHint.REMOVE } &&
                            t.EnemyBanished.Count(id => Canon(id) == code) > host.BanishedCodes(1).Count(id => Canon(id) == code) => 0,
                        (byte)CardLocation.Deck when TakeDeckNeed(code) => 0,
                        // A Gladiator Beast Fusion still to appear and its named material in their graveyard: the one brought out of the deck
                        // is the one that revives it (2026-12-10: Darius for Bestiari, then Gyzarus).
                        (byte)CardLocation.Deck when player == 1 && code == CardId.GladiatorBeastDarius &&
                            lines[1].GraveCodes.Any(g => Canon(g) == CardId.GladiatorBeastBestiari) &&
                            t.EnemyMonsters.Any(m => m.Code > 0 && GladiatorBeast(Canon(m.Code)) && ExtraDeckMonster(Canon(m.Code)) &&
                                !lines[1].Monsters.Any(o => Canon(o.Code) == Canon(m.Code))) => 0,
                        _ => 1,
                    };
                }).ToArray(); // (in card order: each needed copy is taken once)
                // (Of two they bring out of the deck, the one whose effect is on the real chain at that checkpoint comes last: its window
                // already shows the other (2026-12-10: Retiari tagged in before Bestiari).)
                var order = Enumerable.Range(0, cards.Length).OrderBy(i => rank[i])
                    .ThenBy(i => cards[i].CurrentCoordinates.Location == (byte)CardLocation.Deck && Checkpoints[k].ChainCard > 0 &&
                                 Canon(cards[i].ID) == Canon(Checkpoints[k].ChainCard) ? 1 : 0)
                    // Our yes/no is next: the card whose own destruction would ask it goes after the others (Cyber Phoenix's draw).
                    .ThenBy(i => Checkpoints[k].State == BotState.SelectEffectYn && cards[i].CurrentCoordinates.Location == (byte)CardLocation.MonsterZone &&
                                 AsksWhenDestroyed(cards[i].ID) ? 1 : 0).ToList();
                // Their pick from their own deck that no card of this checkpoint needs: a later checkpoint shows it (2026-12-01: Dark
                // Grepher's send, its Vayu in the graveyard only a window later; the line sent Sirocco).
                if (player == 1 && k < Checkpoints.Count - 1 && !rank.Contains(0) &&
                    cards.All(c => c.CurrentCoordinates.Location == (byte)CardLocation.Deck && c.CurrentCoordinates.Controller == 0))
                    continue;
                // Their materials from their deck, picked one at a time (Future Fusion): only cards the checkpoint is still short of, then
                // done (2026-12-10: every Machine in the deck was sent).
                bool theirDeckByOnes = player == 1 && data is SelectUnselectCardData && host.UnselectPicked.Count > 0 &&
                    cards.All(c => c.CurrentCoordinates.Location == (byte)CardLocation.Deck && c.CurrentCoordinates.Controller == 0);
                if (theirDeckByOnes && !rank.Contains(0) && data is SelectUnselectCardData { Cancelable: true, Minimum: 0 })
                    return new byte[] { 0 };
                // Their cards brought back from banished while a Synchro monster still has to appear, Vayu among the choices: Vayu and a
                // partner whose Levels add up go too, though both are banished again by the checkpoint (2026-12-10: Burial returned only
                // the monster the board shows).
                var vayuPair = player == 1 ? VayuPair(cards, t, lines[1]) : new HashSet<int>();
                foreach (int i in order)
                {
                    if (chosen.Count >= Math.Max(1, max))
                        break;
                    var at = cards[i].CurrentCoordinates;
                    int side = at.Controller == 0 ? player : 1 - player; // the prompt sees the board from the picking player's side
                    // Our hand card in their pick is hidden from them (Trap Dustshoot's pick): the engine knows it,
                    // from our side.
                    int id = cards[i].ID > 0 || side != 0 ? cards[i].ID
                        : host.CardAt(0, 0, at.Location, at.Sequence)?.ID ?? 0;
                    int code = Canon(id);
                    bool StillThere(bool monsters)
                    {
                        var field = side == 0 ? (monsters ? t.OwnMonsters : t.OwnSpells) : (monsters ? t.EnemyMonsters : t.EnemySpells);
                        if (field.Any(c => c.Sequence == at.Sequence && (c.Code <= 0 || Canon(c.Code) == code)))
                            return true;
                        // Known cards can occupy a different zone in the rebuild. A unique
                        // copy still on the recorded field did not leave it.
                        if (code <= 0 || !field.Any(c => Canon(c.Code) == code))
                            return false;
                        var current = monsters ? lines[side].Monsters.Select(c => c.Code) : lines[side].SpellCodes.Select(c => c.Code);
                        return current.Count(c => Canon(c) == code) <= field.Count(c => Canon(c.Code) == code);
                    }
                    bool moved = at.Location switch
                    {
                        // Their own hand card back to the deck (Plaguespreader's cost): one the checkpoint doesn't have them play
                        // (2026-12-11: Miracle Dig went back, then never came).
                        (byte)CardLocation.Hand when player == 1 && side == 1 && data is SelectCardData { SelectionHint: (int)DHint.TODECK } =>
                            tPlaced[1].GetValueOrDefault(code) <= lPlaced[1].GetValueOrDefault(code),
                        (byte)CardLocation.Hand => side == 0 ? tOurHand.GetValueOrDefault(code) < lOurHand.GetValueOrDefault(code)
                                                             : tPlaced[1].GetValueOrDefault(code) > lPlaced[1].GetValueOrDefault(code),
                        // ...or turned face-down / face-up by the checkpoint (Book of Moon on their own monster, dodging our banish:
                        // 2026-11-30 Miracle Vayu).
                        // (Our monster that answers being targeted, our next prompt its answer: still on the field, and targeted.)
                        (byte)CardLocation.MonsterZone => player == 1 && side == 0 && data is SelectCardData && Checkpoints[k].State == BotState.SelectCard &&
                            AnswersTargeting(code) || !StillThere(true) ||
                            // (A battle position effect, resolving or just activated: the monster the checkpoint has turned, attack to defence or back
                            // (2026-12-10: Enemy Controller turned Vayu up; the line turned Blizzard down).)
                            (host.ResolvingChainEffect ?? (host.PendingChainEffects.Count > 0 ? host.PendingChainEffects[^1] : null)) is { Code: var turning } &&
                                ChangesPosition(Canon(turning)) &&
                                TurnedBy(t, side, at.Sequence, code, cards[i].Position) ||
                            FlippedBy(t, side, at.Sequence, code, cards[i].Position) ||
                            // ...or their monster stronger there than here: the target of an ATK boost (Sirocco giving Bora its ATK).
                            player == 1 && side == 1 && cards[i].Attack >= 0 && t.EnemyMonsters.Any(m => Canon(m.Code) == code && m.Attack > cards[i].Attack),
                        (byte)CardLocation.SpellZone => !StillThere(false),
                        (byte)CardLocation.Grave => tGrave[side].GetValueOrDefault(code) < lGrave[side].GetValueOrDefault(code),
                        (byte)CardLocation.Deck => side == 0 ? tOurHand.GetValueOrDefault(code) > lOurHand.GetValueOrDefault(code) ||
                                                               tPlaced[0].GetValueOrDefault(code) > lPlaced[0].GetValueOrDefault(code)
                                                             : code != SearchView.InertCard,
                        // From the Extra Deck: the monster that turned up (a synchro by Vayu, a fusion).
                        (byte)CardLocation.Extra => tPlaced[side].GetValueOrDefault(code) > lPlaced[side].GetValueOrDefault(code),
                        // (Ours too: their Burial from a Different Dimension can return our banished cards, 2026-12-10.)
                        (byte)CardLocation.Removed => side == 1 && vayuPair.Contains(i) ||
                                                      tGrave[side].GetValueOrDefault(code) > lGrave[side].GetValueOrDefault(code),
                        _ => false,
                    };
                    if (!moved || theirDeckByOnes && rank[i] != 0)
                        continue;
                    chosen.Add((byte)i);
                    // One copy per card that really moved.
                    switch (at.Location)
                    {
                        case (byte)CardLocation.Hand when side == 0: lOurHand[code] = lOurHand.GetValueOrDefault(code) - 1; break;
                        case (byte)CardLocation.Hand: lPlaced[1][code] = lPlaced[1].GetValueOrDefault(code) + 1; break;
                        case (byte)CardLocation.Grave: lGrave[side][code] = lGrave[side].GetValueOrDefault(code) - 1; break;
                        case (byte)CardLocation.Removed: lGrave[side][code] = lGrave[side].GetValueOrDefault(code) + 1; break;
                        case (byte)CardLocation.Deck when side == 0: lOurHand[code] = lOurHand.GetValueOrDefault(code) + 1; break;
                    }
                }
                // Nothing of theirs the graveyard count shows leaving it, a Synchro monster still to appear: the revival takes the material for
                // it, which is back in the graveyard by the checkpoint (2026-12-10: Blizzard brought back Kalut, not the Gale of Black Rose).
                if (chosen.Count == 0 && player == 1 && data is SelectCardData)
                    for (int i = 0; i < cards.Length && chosen.Count == 0; i++)
                        if (cards[i].CurrentCoordinates is { Controller: 0, Location: (byte)CardLocation.Grave } && MakesSynchro(Canon(cards[i].ID), t, lines[1]))
                            chosen.Add((byte)i);
                // An "at least" sum takes no card it can do without: the engine refuses it and the host's fallback picks any
                // legal set instead (2026-12-10: Fortress + Machina Force refused, two Fortresses discarded). The cards the
                // checkpoint's graveyard doesn't call for go first; then, of those it does, the biggest, which can pay a later summon
                // alone (2026-12-10: Machina Force paid the first Fortress, leaving Jinzo too small for the second).
                if (data is SelectSumData { MustBeExactValue: false } atLeast)
                {
                    int Value(DynamicCard c) => (int)c.OpParam1;
                    int total = chosen.Sum(i => Value(cards[i])) + (atLeast.MandatoryCards?.Sum(Value) ?? 0);
                    // (Only as many copies of a card are called for as the graveyard is short of: the second Jinzo is a spare.)
                    var shortOf = new Dictionary<int, int>();
                    var wanted = chosen.Where(i =>
                    {
                        int code = Canon(cards[i].ID);
                        if (rank[i] != 0)
                            return false;
                        int left = shortOf.TryGetValue(code, out int n) ? n : tGrave[1].GetValueOrDefault(code) - lGrave[1].GetValueOrDefault(code);
                        shortOf[code] = left - 1;
                        return left > 0;
                    }).ToHashSet();
                    foreach (byte i in chosen.OrderBy(i => wanted.Contains(i) ? 1 : rank[i] < 0 ? 2 : 0).ThenByDescending(i => Value(cards[i])).ToList())
                        if (total - Value(cards[i]) >= atLeast.Sum)
                        {
                            total -= Value(cards[i]);
                            chosen.Remove(i);
                        }
                }
                if (chosen.Count >= Math.Max(1, min))
                    return new[] { (byte)chosen.Count }.Concat(chosen).ToArray();
            }
            return null;
        }
    }
}
