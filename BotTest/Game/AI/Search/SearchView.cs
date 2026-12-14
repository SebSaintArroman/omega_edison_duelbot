using BotTest.Game.AI.Brains;
using System.Runtime.InteropServices;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Search
{
    /// <summary>A card on the field as the bot sees it. Code 0 = face-down and unknown.</summary>
    internal readonly record struct EffectMark(int Side, bool Monster, int Zone, int Code, int Source, int Text);

    internal readonly record struct SearchHandHunch(int Id, double Chance);

    internal sealed record ViewCard(int Code, int Sequence, uint Position, int Owner, bool Attacked,
        (int Controller, int Location, int Sequence)? EquipTarget,
        List<(int Controller, int Location, int Sequence)> Targets,
        List<(int Type, int Count)> Counters,
        bool Improper = false,
        /// <summary>Ours, this turn: a monster summoned, flipped or repositioned, or that attacked (it can't change position again);
        /// a spell/trap set this turn (a trap or quick-play spell can't be activated until next turn). Omega reports no card status.</summary>
        bool ThisTurn = false,
        /// <summary>Ours: can't attack this turn (Chaos Sorcerer after its banish: "cannot attack the turn you activate this effect").</summary>
        bool NoAttack = false,
        /// <summary>Its base ATK / DEF as Omega shows them (-1: unknown): a Gladiator Beast summoned by a Gladiator's effect has a
        /// flag the rebuild loses (Laquari 2100), restored when these differ from the rebuilt card's.</summary>
        int BaseAttack = -1, int BaseDefense = -1,
        /// <summary>Theirs: one of our monsters attacked it this turn (it battled: a Gladiator Beast tags out at the end of our Battle Phase).</summary>
        bool Battled = false,
        /// <summary>Its current ATK / DEF as Omega shows them (-1: unknown): changes made by resolved effects (Blackwing - Gale the
        /// Whirlwind's halving, a Card Trooper's mill boost) that the rebuild would otherwise lose.</summary>
        int Attack = -1, int Defense = -1,
        /// <summary>Ours but theirs by ownership, taken until the End Phase (Brain Control): rebuilt with its owner and a control effect
        /// that ends with the turn.</summary>
        bool Borrowed = false,
        /// <summary>Ours, revived by Jinzo - Returner: destroyed in our next End Phase by Returner's effect (a
        /// temporary monster).</summary>
        bool DestroyAtOwnersEnd = false,
        /// <summary>Its battle position can't change until the End Phase of this real turn (0: no lock): Lyla,
        /// Lightsworn Sorceress after her effect, "until the end of your next turn".</summary>
        int PositionLockEnds = 0,
        /// <summary>Ours: the effects used this turn, one bit per description index (id*16+index): their count limits are spent in the rebuild.</summary>
        int UsedEffectMask = 0,
        /// <summary>A face-up Future Fusion waiting to summon: its turn counter at the snapshot (the owner's
        /// Standby Phases passed since it was activated, -1 unknown) and the Fusion Monster it picked (0 unknown).
        /// The rebuild restores what its activation set up (the script's rebuild hook); without them its Standby
        /// Phase summon never comes.</summary>
        int FutureFusionCounter = -1, int FutureFusionCode = 0,
        /// <summary>Its effects negated while it stays face-up (a synchro Vayu's graveyard effect summoned): the rebuild re-applies it.</summary>
        bool Negated = false,
        /// <summary>Ours: banished when it leaves the field (Plaguespreader Zombie revived by its own effect): the rebuild re-applies it.</summary>
        bool BanishOnLeave = false,
        /// <summary>A Gladiator Beast a Gladiator Beast effect Special Summoned (its tag-out and the like need it): the rebuild restores the summon type.</summary>
        bool GladiatorSummoned = false,
        /// <summary>Theirs: its once-per-turn Main Phase effect was used this turn (TurnReplay.UsedIgnitions), spent in a board built at the decision.</summary>
        bool IgnitionUsed = false);

    /// <summary>
    /// An effect that resolved earlier this turn (a chain link of ours, from the answers we sent), to ghost-resolve onto a board built
    /// at the decision: the card (official id), its effect (description, id*16+index; 0 = its only effect with an operation), its
    /// targets (official ids, looked up where they are now), the player who activated it (0 us), and a label for reports.
    /// </summary>
    internal sealed record GhostLink(int Code, long Description, IReadOnlyList<int> Targets, int Player, string Label)
    {
        /// <summary>The real turn it resolved in and whose it was, for one of an earlier turn (EffectHistory); 0: this turn.</summary>
        public int Turn { get; init; }
        public int TurnPlayer { get; init; }
        /// <summary>How sure it is that it happened: it's in that share of the lines.</summary>
        public double Chance { get; init; } = 1;
        /// <summary>Alternatives for one activation (PastEffect.Group): at most one per line.</summary>
        public string? Group { get; init; }
    }

    /// <summary>
    /// Everything the bot knows at a decision (only what Omega shows it, plus its own deck list and the deck read), and
    /// how to deal the rest. Player 0 = the bot. Built once per decision; Determinize makes one full position from it.
    /// </summary>
    internal sealed class SearchView
    {
        internal readonly record struct BattleCard(int Code, int Zone);
        internal readonly record struct BattleAttack(int Player, BattleCard Attacker, BattleCard? Target);
        public BattleAttack? AttackInProgress { get; set; }
        /// <summary>The real window is past the attack's declaration (Omega's attack flag is down while the battle is on). The engine
        /// gives fewer windows than Omega, so the search must not take its declaration window for this one.</summary>
        public bool PastAttackDeclaration { get; set; }
        /// <summary>A face-down monster when the deck read can't name one: a plain 1200/1500 body (Beaver Warrior).</summary>
        public const int UnknownSetMonster = BeaverWarrior;

        /// <summary>
        /// Bubble Blaster stands in for unknown opposing sets and draws. It cannot equip to the monsters
        /// in the bot's decks, so it has no effect on simulated lines.
        /// </summary>
        public const int InertCard = BubbleBlaster;

        /// <summary>A scenario's "nothing that stops us" set card of theirs (Mcts.Scenarios): a Ritual Spell for a monster nobody has, so it
        /// can never be activated. Worth what an unknown set card is, but it isn't charged as a possible trap.</summary>
        public const int HarmlessSetCard = BlackLusterRitual;

        /// <summary>One of the stand-ins for cards we don't know (InertCard, HarmlessSetCard).</summary>
        public static bool IsStandIn(int code) => code == InertCard || code == HarmlessSetCard;

        /// <summary>Cards we know are in their hand (seen going back to it, revealed by Trap Dustshoot...): the search plays them.</summary>
        public List<int> EnemyKnownHand { get; } = new();
        public List<SearchHandHunch> EnemyHandHunches { get; } = new();

        /// <summary>Effects other cards gave a face-up card, as Omega shows them on it (EffectHistory): side, whether a monster, zone, the card,
        /// the card that gave it and the number of the text. Not copied to clones: read once, as the board is seen.</summary>
        public List<EffectMark> EffectMarks { get; } = new();

        public int[] LifePoints { get; } = new int[2];
        public List<int> OwnHand { get; } = new();
        /// <summary>Cards in our real hand Omega didn't name yet (just drawn): not in <see cref="OwnHand"/>.</summary>
        public int OwnHandUnnamed { get; set; }
        public List<int> OwnDeck { get; } = new();
        public List<int> OwnGrave { get; } = new();
        public List<int> OwnBanished { get; } = new();
        public List<int> OwnExtra { get; } = new();
        public List<ViewCard> OwnMonsters { get; } = new();
        public List<ViewCard> OwnSpells { get; } = new();

        public int EnemyHandCount { get; set; }
        public int EnemyExtraCount { get; set; }
        public List<int> EnemyGrave { get; } = new();

        /// <summary>Their deck is Gladiator Beasts: one of their cards on the field, in the graveyard, banished or known in their hand or deck
        /// is a Gladiator Beast monster (user, 2026-12-09: against Gladiators, our monsters they can attack are a liability).</summary>
        public bool TheirDeckIsGladiator() =>
            SearchHost.Available && EnemyMonsters.Select(c => c.Code).Concat(EnemyGrave).Concat(EnemyBanished).Concat(EnemyKnownHand)
                .Concat(EnemyDeckKnown).Concat(EnemyDeckTop)
                .Any(code => code > 0 && !IsStandIn(code) && (SearchHost.Type(code) & 0x1) != 0 &&
                             SearchHost.Cards.Get(SearchHost.CanonicalId(code) is > 0 and var official ? official : code)?.SetCodes().Any(set => (set & 0x0fff) == 0x19) == true);
        public List<int> EnemyBanished { get; } = new();
        /// <summary>Graveyard copies that weren't properly summoned (can't be revived), by id: ours, theirs.</summary>
        public Dictionary<int, int> OwnGraveImproper { get; } = new();
        public Dictionary<int, int> EnemyGraveImproper { get; } = new();
        /// <summary>The same among the banished cards.</summary>
        public Dictionary<int, int> OwnBanishedImproper { get; } = new();
        public Dictionary<int, int> EnemyBanishedImproper { get; } = new();
        public List<ViewCard> EnemyMonsters { get; } = new();
        public List<ViewCard> EnemySpells { get; } = new();
        /// <summary>Their unknown face-down monsters, by zone: what the deck read says each likely is (card,
        /// chance). Each line deals one by these odds; none (or no card the engine knows): the plain
        /// UnknownSetMonster body.</summary>
        public Dictionary<int, List<(int Id, double Chance)>> EnemySetMonsterOdds { get; } = new();

        public bool NormalSummonUsed { get; set; }
        /// <summary>Their Normal Summon / Set used this turn (their turn only;
        /// DeckBotBrain.TheirNormalSummonUsed).</summary>
        public bool EnemyNormalSummonUsed { get; set; }
        public bool BattlePhaseDone { get; set; }
        /// <summary>The duel's first turn: no Battle Phase (the rebuilt turn mustn't allow one).</summary>
        public bool FirstTurnOfDuel { get; set; }

        /// <summary>The real turn number at the decision (the rebuilt turn is turn 1; our brain playing the line sees the real one).</summary>
        public int RealTurn { get; set; } = 1;
        public TagRules.BotStrategicState StrategicState { get; init; } = TagRules.BotStrategicState.Base;
        public ThreatenedState ThreatHistory { get; init; } = new();

        /// <summary>The turn on which we observed the opponent summon and attack with a threat.</summary>
        public int OpponentSummonedAndAttackedWithThreatTurn { get; init; } = -1;

        public bool OpponentSummonedAndAttackedWithThreatBefore(int realTurn) =>
            realTurn > 1 && OpponentSummonedAndAttackedWithThreatTurn == realTurn - 1;

        /// <summary>The decision is in the Battle Phase: the rebuilt turn goes straight to it.</summary>
        public bool InBattlePhase { get; set; }

        /// <summary>Our monster zone whose monster alone may attack this turn (-1: no such restriction): Blackwing
        /// - Sirocco the Dawn's effect, "other monsters you control cannot attack this turn", a player effect the
        /// rebuild would lose.</summary>
        public int OnlyAttackerZone { get; set; } = -1;

        /// <summary>Our monsters summoned in this turn's Main Phase 2 so far (by card): they don't count toward our
        /// clock.</summary>
        public List<int> Main2Summoned { get; } = new();

        /// <summary>The cards whose effects we activated this turn so far (DeckBotBrain's record): a deck's next-turn value can depend on
        /// them (Black Whirlwind triggered).</summary>
        public List<int> ActivatedThisTurn { get; } = new();

        /// <summary>Lyla's Main Phase destroy used this turn so far (DeckBotBrain.LylaEffectTurn; her End Phase mill doesn't count): she's
        /// expendable until our next turn.</summary>
        public bool LylaEffectUsed { get; set; }

        /// <summary>The opponent activated Waboku earlier this turn (DeckBotBrain.TheirWabokuThisTurn): RULE deck.no-attack-after-waboku.</summary>
        public bool TheirWabokuThisTurn { get; set; }

        /// <summary>RULE deck.no-attack-after-waboku is on for this brain (off for the Gladiator Beast brain).</summary>
        public bool NoAttackAfterWaboku { get; set; }

        /// <summary>A Cold Wave from the previous turn still locks Spells/Traps (activating and setting) until this turn's end.</summary>
        public bool ColdWaveActive { get; set; }
        /// <summary>Cards drawn from our deck into the hand when a line starts (a projected next turn whose draw we don't know).</summary>
        public int DrawsAtStart { get; set; }

        /// <summary>What our real turn has done so far, for the line penalties (see TurnRecord).</summary>
        public TurnRecord Record { get; set; } = TurnRecord.Empty;

        /// <summary>Our deck's top cards when we know them (first = next draw), dealt in that order.</summary>
        public List<int> KnownTop { get; } = new();

        /// <summary>Cards our draw effects drew since the replay's start, in order (SearchPosition.ForcedDraws).</summary>
        public List<int> ForcedDraws { get; } = new();
        /// <summary>Draws still unnamed at a pick that didn't offer them (Allure of Darkness' banish): how many, and the attributes they
        /// therefore can't be. Each line draws other cards for them.</summary>
        public (int Count, int NotAttribute) UnofferedDraws { get; set; }
        /// <summary>Cards of ours summoned together from the deck, in the order the real game placed them (Gladiator Beast Gyzarus' tag
        /// out). The engine takes them in the order it created the cards, which a dealt deck leaves to chance.</summary>
        public List<int> DeckSummonOrder { get; } = new();
        /// <summary>Cards our mills took since the replay's start, in order (SearchPosition.ForcedMills).</summary>
        public List<int> ForcedMills { get; } = new();
        /// <summary>Cards their mills took since the replay's start (SearchPosition.EnemyForcedMills).</summary>
        public List<int> EnemyForcedMills { get; } = new();
        /// <summary>Cards their draw effects drew since the replay's start, in order (SearchPosition.EnemyForcedDraws).</summary>
        public List<int> EnemyForcedDraws { get; } = new();

        /// <summary>Our hand cards that really left for the graveyard / banished in the replayed turn: a random pick (Thestalos's discard)
        /// takes them first (SearchPosition.RandomPicks).</summary>
        public List<int> RandomPicks { get; } = new();

        /// <summary>Graveyard / banished cards that got there this turn, by id (ours, theirs): scripts' "except the turn it was sent"
        /// conditions (aux.exccon) read the turn id, which a rebuilt card doesn't have (SearchPosition.ThisTurn).</summary>
        public Dictionary<int, int> ArrivedThisTurn { get; } = new();
        public Dictionary<int, int> EnemyArrivedThisTurn { get; } = new();

        /// <summary>Turns skipped before the rebuilt turn (SearchPosition.SkipTurns): a replay from the start of a real turn.</summary>
        public int SkipTurns { get; set; }

        /// <summary>
        /// Built at the decision (2026-12-01, DuelSim/engine-patches/PLAN.md): the engine phase (Ocg.Phase*) the duel starts in, open,
        /// on engine turn 1 + SkipTurns of <see cref="MidTurnPlayer"/>, with this board as it is now (nothing of the turn replayed). 0:
        /// the old start, turn 1's Main Phase (or a replay from the turn's start). Needs the modified engine (OcgDuel.SupportsMidTurn).
        /// </summary>
        public uint MidTurnPhase { get; set; }
        /// <summary>Whose turn it is in a mid-turn start (0 ours, 1 theirs).</summary>
        public int MidTurnPlayer { get; set; }
        /// <summary>Effects that resolved earlier this turn, before the board was taken, to ghost-resolve onto a mid-turn start (point 4).</summary>
        public List<GhostLink> Ghosts { get; } = new();
        /// <summary>Effects of the whole duel that may still be running, both players' (EffectHistory).</summary>
        public List<PastEffect> History { get; } = new();

        /// <summary>A blank (inert) card dealt as our next draw, after the deck cards we know are on top.</summary>
        public bool BlankNextDraw { get; set; }
        /// <summary>Moves of ours (option keys) a rebuilt board offered and the real game doesn't: not possible this turn (TurnReplay.Forbid).</summary>
        public List<string> Forbidden { get; } = new();
        /// <summary>Effects of ours (option keys) the real game offers and a rebuilt board didn't: made available (TurnReplay.Adjust).</summary>
        public List<string> Allowed { get; } = new();

        /// <summary>Their Extra Deck monsters we saw them use this turn (a replay from the turn's start summons them again).</summary>
        public List<int> EnemyKnownExtra { get; } = new();

        /// <summary>Their inferred Extra Deck at this snapshot, estimated from public information and the deck read.</summary>
        public List<int> EnemyInferredExtra { get; } = new();

        /// <summary>Cards on top of their deck, first = next draw (a replay: the card their turn's draw really gave them).</summary>
        public List<int> EnemyDeckTop { get; } = new();

        /// <summary>Cards known to be somewhere in their deck, not on top (a replay: a monster their effect summoned from the deck this turn,
        /// e.g. a Gladiator Beast tag-out). Placed mid-deck: their draws don't take them, their deck picks find them.</summary>
        public List<int> EnemyDeckKnown { get; } = new();

        /// <summary>Their deck's other cards: their likeliest list's unseen main-deck cards (the deck read),
        /// mid-deck with EnemyDeckKnown, for their deck searches and summons from the deck only; their draws stay
        /// inert.</summary>
        public List<int> EnemyDeckRest { get; } = new();

        /// <summary>The DEF a face-down monster of theirs is assumed to have against a piercing attack: the highest-DEF Normal Summon left in
        /// their likeliest list (OpponentDeckPredictor.HighestSetDefense); -1 unknown.</summary>
        public int EnemyLikelySetDefense { get; set; } = -1;

        /// <summary>Honest known or suspected in their hand as the decision was made (DeckBotBrain.HonestSuspected).</summary>
        public bool EnemyHonestSuspected { get; set; }

        /// <summary>One of their face-down monsters is likely their own Ryko as the decision was made (DeckBotBrain.LikelyRyko): a set Raigeki
        /// Break may destroy it in their Draw Phase to keep our set Ryko safe (CardRules, Raigeki Break).</summary>
        public bool EnemyLikelyRykoSet { get; set; }

        /// <summary>
        /// This board as a turn starts (the turn-start snapshot, DeckBotBrain.TurnLog): nothing has happened in the new turn yet, so no
        /// card is marked as attacked, battled or arrived this turn, and nothing of the turn's record carries over.
        /// </summary>
        public SearchView AtTurnStart()
        {
            var v = Clone();
            for (int i = 0; i < v.OwnMonsters.Count; i++)
                v.OwnMonsters[i] = v.OwnMonsters[i] with { Attacked = false, ThisTurn = false, NoAttack = false, Battled = false, UsedEffectMask = 0 };
            // (Nothing used yet in a new turn: the snapshot is taken before the brain's first decision of the turn
            // clears its used-effects record, so it still had last turn's)
            for (int i = 0; i < v.OwnSpells.Count; i++)
                v.OwnSpells[i] = v.OwnSpells[i] with { ThisTurn = false, UsedEffectMask = 0 };
            for (int i = 0; i < v.EnemyMonsters.Count; i++)
                v.EnemyMonsters[i] = v.EnemyMonsters[i] with { Attacked = false, ThisTurn = false, Battled = false };
            v.NormalSummonUsed = v.EnemyNormalSummonUsed = v.BattlePhaseDone = v.InBattlePhase = false;
            v.Record = TurnRecord.Empty;
            v.DrawsAtStart = 0;
            v.ForcedDraws.Clear();
            v.ForcedMills.Clear();
            v.EnemyForcedMills.Clear();
            v.EnemyForcedDraws.Clear();
            v.ArrivedThisTurn.Clear();
            v.EnemyArrivedThisTurn.Clear();
            return v;
        }


        /// <summary>A copy (the deck read is shared): for the turn planner's projections.</summary>
        public SearchView Clone()
        {
            var v = new SearchView
            {
                AttackInProgress = AttackInProgress,
                PastAttackDeclaration = PastAttackDeclaration,
                EnemyHandCount = EnemyHandCount, EnemyExtraCount = EnemyExtraCount, NormalSummonUsed = NormalSummonUsed, EnemyNormalSummonUsed = EnemyNormalSummonUsed,
                BattlePhaseDone = BattlePhaseDone, FirstTurnOfDuel = FirstTurnOfDuel, RealTurn = RealTurn, InBattlePhase = InBattlePhase,
                StrategicState = StrategicState,
                ThreatHistory = ThreatHistory.Copy(),
                OpponentSummonedAndAttackedWithThreatTurn = OpponentSummonedAndAttackedWithThreatTurn,
                ColdWaveActive = ColdWaveActive, DrawsAtStart = DrawsAtStart, OwnHandUnnamed = OwnHandUnnamed, Record = Record, SkipTurns = SkipTurns, BlankNextDraw = BlankNextDraw, OnlyAttackerZone = OnlyAttackerZone,
                LylaEffectUsed = LylaEffectUsed, EnemyLikelySetDefense = EnemyLikelySetDefense, EnemyHonestSuspected = EnemyHonestSuspected, EnemyLikelyRykoSet = EnemyLikelyRykoSet,
                TheirWabokuThisTurn = TheirWabokuThisTurn, NoAttackAfterWaboku = NoAttackAfterWaboku,
                MidTurnPhase = MidTurnPhase, MidTurnPlayer = MidTurnPlayer,
            };
            v.Ghosts.AddRange(Ghosts);
            v.History.AddRange(History);
            v.Forbidden.AddRange(Forbidden);
            v.Allowed.AddRange(Allowed);
            v.EnemyKnownExtra.AddRange(EnemyKnownExtra);
            v.EnemyInferredExtra.AddRange(EnemyInferredExtra);
            v.EnemyDeckTop.AddRange(EnemyDeckTop);
            v.EnemyDeckKnown.AddRange(EnemyDeckKnown);
            v.EnemyDeckRest.AddRange(EnemyDeckRest);
            v.KnownTop.AddRange(KnownTop);
            v.ForcedDraws.AddRange(ForcedDraws);
            v.UnofferedDraws = UnofferedDraws;
            v.DeckSummonOrder.AddRange(DeckSummonOrder);
            v.ForcedMills.AddRange(ForcedMills);
            v.EnemyForcedMills.AddRange(EnemyForcedMills);
            v.EnemyForcedDraws.AddRange(EnemyForcedDraws);
            v.RandomPicks.AddRange(RandomPicks);
            v.Main2Summoned.AddRange(Main2Summoned);
            v.ActivatedThisTurn.AddRange(ActivatedThisTurn);
            v.LifePoints[0] = LifePoints[0];
            v.LifePoints[1] = LifePoints[1];
            v.OwnHand.AddRange(OwnHand); v.OwnDeck.AddRange(OwnDeck); v.OwnGrave.AddRange(OwnGrave);
            v.OwnBanished.AddRange(OwnBanished); v.OwnExtra.AddRange(OwnExtra);
            v.OwnMonsters.AddRange(OwnMonsters); v.OwnSpells.AddRange(OwnSpells);
            v.EnemyGrave.AddRange(EnemyGrave); v.EnemyBanished.AddRange(EnemyBanished); v.EnemyKnownHand.AddRange(EnemyKnownHand);
            v.EnemyHandHunches.AddRange(EnemyHandHunches);
            v.EnemyMonsters.AddRange(EnemyMonsters); v.EnemySpells.AddRange(EnemySpells);
            foreach (var kv in OwnGraveImproper) v.OwnGraveImproper[kv.Key] = kv.Value;
            foreach (var kv in EnemyGraveImproper) v.EnemyGraveImproper[kv.Key] = kv.Value;
            foreach (var kv in OwnBanishedImproper) v.OwnBanishedImproper[kv.Key] = kv.Value;
            foreach (var kv in EnemyBanishedImproper) v.EnemyBanishedImproper[kv.Key] = kv.Value;
            foreach (var kv in ArrivedThisTurn) v.ArrivedThisTurn[kv.Key] = kv.Value;
            foreach (var kv in EnemyArrivedThisTurn) v.EnemyArrivedThisTurn[kv.Key] = kv.Value;
            foreach (var kv in EnemySetMonsterOdds) v.EnemySetMonsterOdds[kv.Key] = kv.Value;
            return v;
        }

        /// <summary>
        /// Our next turn's Main Phase as it would start from this board (seen during their turn) if we draw this card: a
        /// fresh turn (Normal Summon unused, nobody has attacked). Their side as it stands now.
        /// </summary>
        /// <summary>Moves a card of ours from the graveyard to a free monster zone (a Standby Phase revive, for projections).</summary>
        public bool ReviveFromGrave(int code, uint position)
        {
            if (!OwnGrave.Contains(code))
                return false;
            var used = OwnMonsters.Select(m => m.Sequence).ToHashSet();
            int zone = Enumerable.Range(0, 5).FirstOrDefault(z => !used.Contains(z), -1);
            if (zone < 0)
                return false;
            OwnGrave.Remove(code);
            OwnMonsters.Add(new ViewCard(code, zone, position, 0, false, null, new(), new()));
            return true;
        }

        /// <summary>This board with one more face-up attack-position monster of theirs (from their hand): "if they summon X".</summary>
        public SearchView WithEnemyMonster(int code)
        {
            var used = EnemyMonsters.Select(m => m.Sequence).ToHashSet();
            int zone = Enumerable.Range(0, 5).FirstOrDefault(z => !used.Contains(z), -1);
            var v = Clone();
            if (zone < 0)
                return v;
            v.EnemyMonsters.Add(new ViewCard(code, zone, SearchPosition.PosFaceUpAttack, 1, false, null, new(), new()));
            v.EnemyHandCount = Math.Max(0, v.EnemyHandCount - 1);
            return v;
        }

        /// <summary>
        /// Our next turn's Main Phase as it would start from this board, the draw dealt in each line from our deck (the next
        /// card when we know it, see KnownTop): a fresh turn, their side as it stands now.
        /// </summary>
        public SearchView ProjectNextTurn()
        {
            var v = Clone();
            for (int i = 0; i < v.OwnMonsters.Count; i++)
                v.OwnMonsters[i] = v.OwnMonsters[i] with { Attacked = false, ThisTurn = false };
            for (int i = 0; i < v.OwnSpells.Count; i++)
                v.OwnSpells[i] = v.OwnSpells[i] with { ThisTurn = false };
            v.NormalSummonUsed = v.EnemyNormalSummonUsed = v.BattlePhaseDone = v.InBattlePhase = v.FirstTurnOfDuel = false;
            v.Record = TurnRecord.Empty;
            v.RealTurn = RealTurn + 1;
            v.ColdWaveActive = false;
            v.OnlyAttackerZone = -1;
            v.ReturnBorrowed();
            v.DrawsAtStart = v.OwnDeck.Count > 0 ? 1 : 0;
            v.ArrivedThisTurn.Clear();
            v.EnemyArrivedThisTurn.Clear();
            return v;
        }

        public SearchView ProjectNextTurn(int draw)
        {
            var v = Clone();
            v.OwnHand.Add(draw);
            v.OwnDeck.Remove(draw);
            v.ArrivedThisTurn.Clear();
            v.EnemyArrivedThisTurn.Clear();
            for (int i = 0; i < v.OwnMonsters.Count; i++)
                v.OwnMonsters[i] = v.OwnMonsters[i] with { Attacked = false, ThisTurn = false };
            for (int i = 0; i < v.OwnSpells.Count; i++)
                v.OwnSpells[i] = v.OwnSpells[i] with { ThisTurn = false };
            v.NormalSummonUsed = v.EnemyNormalSummonUsed = v.BattlePhaseDone = v.InBattlePhase = v.FirstTurnOfDuel = false;
            v.Record = TurnRecord.Empty;
            v.RealTurn = RealTurn + 1;
            v.ColdWaveActive = false;
            v.OnlyAttackerZone = -1;
            v.ReturnBorrowed();
            return v;
        }

        /// <summary>Borrowed monsters (Brain Control) go back to them at the End Phase: for a projected next turn.</summary>
        private void ReturnBorrowed()
        {
            foreach (var card in OwnMonsters.Where(c => c.Borrowed).ToList())
            {
                OwnMonsters.Remove(card);
                var used = EnemyMonsters.Select(m => m.Sequence).ToHashSet();
                int zone = Enumerable.Range(0, 5).FirstOrDefault(z => !used.Contains(z), -1);
                if (zone >= 0)
                    EnemyMonsters.Add(card with { Sequence = zone, Owner = 1, Borrowed = false, Attacked = false, ThisTurn = false });
            }
        }

        /// <summary>
        /// The board as the turn planner's cache key: our side in full (hand, field, graveyard, banished, life points,
        /// Battle Phase done), their monsters by what's face-up and how many are face-down.
        /// </summary>
        public string PlanKey()
        {
            // Cards and positions, not zones: a card revived in the Standby Phase lands wherever it lands (combo steps then
            // match by card, see DeckBotBrain.ComboKey).
            static string Field(IEnumerable<ViewCard> cards) =>
                string.Join(",", cards.Select(c => $"{c.Code}:{c.Position}").OrderBy(x => x, StringComparer.Ordinal));
            static string Ids(IEnumerable<int> ids) => string.Join(",", ids.OrderBy(x => x));
            static string Theirs(IEnumerable<ViewCard> cards) =>
                Ids(cards.Where(c => c.Code > 0 && (c.Position & 0x5) != 0).Select(c => c.Code)) + $"+{cards.Count(c => c.Code <= 0 || (c.Position & 0x5) == 0)}";
            // (Not the Normal Summon flag: at the first decision of a turn it reads "used" when there's nothing to
            // summon, which changes nothing about the board. Not their spells/traps or life points: they set cards
            // in their End Phase after our last prompt, and our combos are played out against a passing opponent
            // anyway; the play search still weighs the combo's first move against the real board.)
            return $"{Ids(OwnHand)}|{Field(OwnMonsters)}|{Field(OwnSpells)}|{Ids(OwnGrave)}|{Ids(OwnBanished)}|{LifePoints[0]}|{(BattlePhaseDone ? 1 : 0)}" +
                   $"#{Theirs(EnemyMonsters)}";
        }

        public IEnumerable<int> AllKnownIds() =>
            OwnHand.Concat(OwnDeck).Concat(OwnGrave).Concat(OwnBanished).Concat(OwnExtra)
                .Concat(OwnMonsters.Select(c => c.Code)).Concat(OwnSpells.Select(c => c.Code))
                .Concat(EnemyGrave).Concat(EnemyBanished)
                .Concat(EnemyMonsters.Select(c => c.Code)).Concat(EnemySpells.Select(c => c.Code))
                .Concat(EnemyKnownHand).Concat(EnemyKnownExtra).Concat(EnemyInferredExtra).Concat(EnemyDeckTop).Concat(EnemyDeckKnown).Concat(EnemyDeckRest).Concat(EnemySetMonsterOdds.Values.SelectMany(odds => odds.Select(o => o.Id)))
                .Concat(EnemyHandHunches.Select(h => h.Id)).Append(UnknownSetMonster).Append(InertCard).Append(HarmlessSetCard);

        /// <summary>One complete position: our deck shuffled, their hidden cards dealt from the deck read.</summary>
        /// <param name="setCards">A scenario's cards for their unknown set spells/traps, by zone (Mcts.Scenarios); the zones it leaves out
        /// get the harmless stand-in.</param>
        public SearchPosition Determinize(Random rng, IReadOnlyDictionary<int, int>? setCards = null, bool includeAllHandHunches = false)
        {
            bool Known(int id) => SearchHost.Knows(id);

            var position = new SearchPosition();
            position.LifePoints[0] = LifePoints[0];
            position.LifePoints[1] = LifePoints[1];
            position.NormalSummonUsed = NormalSummonUsed;
            position.BattlePhaseDone = BattlePhaseDone;
            position.ColdWaveActive = ColdWaveActive;
            position.ForcedDraws.AddRange(ForcedDraws);
            position.ForcedMills.AddRange(ForcedMills);
            position.EnemyForcedMills.AddRange(EnemyForcedMills);
            position.EnemyForcedDraws.AddRange(EnemyForcedDraws);
            position.RandomPicks.AddRange(RandomPicks);
            position.Forbidden.AddRange(Forbidden);
            position.Allowed.AddRange(Allowed);
            position.SkipTurns = SkipTurns;
            position.OnlyAttackerZone = OnlyAttackerZone;
            // Entries of one group are alternatives: at most one of them per line.
            var rolls = new Dictionary<string, double>();
            bool Drawn(double chance, string? group)
            {
                if (chance >= 1)
                    return true;
                if (group == null)
                    return rng.NextDouble() < chance;
                if (!rolls.TryGetValue(group, out double left))
                    left = rng.NextDouble();
                rolls[group] = left - chance;
                return left >= 0 && left < chance;
            }
            if (MidTurnPhase != 0)
            {
                // Built at the decision: no turns are skipped, the duel starts in this turn (engine turn 1 + SkipTurns, as before).
                position.MidTurnPhase = MidTurnPhase;
                position.MidTurnPlayer = MidTurnPlayer;
                position.StartTurn = 1 + SkipTurns;
                position.SkipTurns = 0;
                position.TurnPlayerNormalSummonUsed = MidTurnPlayer == 0 ? NormalSummonUsed : EnemyNormalSummonUsed;
                position.Ghosts.AddRange(Ghosts.Where(g => Drawn(g.Chance, g.Group)));
            }
            position.RealTurn = RealTurn;
            position.History.AddRange(History.Where(h => Drawn(h.Chance, h.Group)));

            var placed = new Dictionary<(int, int, int), int>();
            var links = new List<(int Index, ViewCard Card, int Controller)>();
            void Field(ViewCard card, int controller, uint location, int code)
            {
                if (!Known(code))
                    return;
                // A monster whose owner isn't its controller (taken by Goyo Guardian, Brain Control...) is placed
                // with its real owner and held by a control effect, so a line that destroys it sends it to the
                // right graveyard. Spells/traps stay with their controller (an equip taken with the monster is
                // rare).
                bool taken = location == SearchPosition.LocMZone && card.Owner is 0 or 1 && card.Owner != controller;
                bool borrowed = card.Borrowed && controller == 0 && location == SearchPosition.LocMZone;
                var p = position.Add(code, controller, location, card.Sequence, card.Position, owner: taken || borrowed ? 1 - controller : controller);
                p.TakenControl = taken || borrowed;
                p.BorrowedUntilEnd = borrowed;
                // Owner = controller: the puzzle places a card on its owner's side, so a stolen monster (Goyo
                // Guardian's, Brain Control's) would move back home. Lost: a stolen card destroyed in a line goes
                // to the wrong GY.
                // (Built at the decision, theirs too: their turn isn't replayed, so their monsters that attacked must not attack again.)
                p.Attacked = card.Attacked && (controller == 0 || MidTurnPhase != 0);
                p.ThisTurn = card.ThisTurn && controller == 0;
                p.NoAttack = card.NoAttack && controller == 0;
                (p.BaseAttack, p.BaseDefense) = (card.BaseAttack, card.BaseDefense);
                (p.Attack, p.Defense) = (card.Attack, card.Defense);
                p.Battled = card.Battled && controller == 1;
                p.DestroyAtOwnersEnd = card.DestroyAtOwnersEnd && controller == 0;
                p.Negated = card.Negated && location is SearchPosition.LocMZone or SearchPosition.LocSZone;
                p.BanishOnLeave = card.BanishOnLeave && location == SearchPosition.LocMZone;
                p.GladiatorSummoned = card.GladiatorSummoned && location == SearchPosition.LocMZone;
                p.UsedEffectMask = controller == 0 ? card.UsedEffectMask : 0;
                p.IgnitionUsed = card.IgnitionUsed;
                (p.FutureFusionCounter, p.FutureFusionCode) = (card.FutureFusionCounter, card.FutureFusionCode);
                p.PositionLockEndPhases = card.PositionLockEnds > 0 ? Math.Max(0, card.PositionLockEnds - RealTurn + 1) : 0;
                p.Proper = !card.Improper;
                p.Counters.AddRange(card.Counters);
                placed[(controller, (int)location, card.Sequence)] = position.Cards.Count - 1;
                links.Add((position.Cards.Count - 1, card, controller));
            }

            foreach (var card in OwnMonsters)
                Field(card, 0, SearchPosition.LocMZone, card.Code);
            foreach (var card in OwnSpells)
                Field(card, 0, SearchPosition.LocSZone, card.Code);
            foreach (var card in EnemyMonsters)
            {
                int code = card.Code;
                if (code <= 0)
                {
                    // Sample the named cards at their estimated probabilities. The plain body
                    // represents the remaining probability for cards the deck read did not name.
                    code = UnknownSetMonster;
                    if (EnemySetMonsterOdds.TryGetValue(card.Sequence, out var odds))
                    {
                        double roll = rng.NextDouble();
                        foreach (var (id, chance) in odds)
                        {
                            if (chance <= 0 || !Known(id))
                                continue;
                            if ((roll -= chance) < 0)
                            {
                                code = id;
                                break;
                            }
                        }
                    }
                }
                Field(card, 1, SearchPosition.LocMZone, code);
            }
            foreach (var card in EnemySpells)
            {
                int code = card.Code;
                if (code <= 0)
                {
                    // Unknown: an inert card holds the zone (removal still has it to hit; it never does anything). In a scenario
                    // (Mcts.Scenarios): its card, or the harmless stand-in, which the evaluator doesn't charge as an unknown set card.
                    code = setCards == null ? InertCard : setCards.TryGetValue(card.Sequence, out int dealt) && Known(dealt) ? dealt : HarmlessSetCard;
                }
                Field(card, 1, SearchPosition.LocSZone, code);
            }

            // Equips and targets: coordinates are relative to the bot, which is player 0 here too.
            foreach (var (index, card, controller) in links)
            {
                if (card.EquipTarget is { } equip && placed.TryGetValue(equip, out int target))
                    position.Cards[index].EquippedTo = target;
                foreach (var t in card.Targets)
                    if (placed.TryGetValue(t, out int targeted))
                        position.Cards[index].Targets.Add(targeted);
            }

            void Pile(IEnumerable<int> ids, int controller, uint location, uint pos, Dictionary<int, int>? improper = null, Dictionary<int, int>? thisTurn = null)
            {
                int seq = 0;
                var left = improper == null ? null : new Dictionary<int, int>(improper);
                var fresh = thisTurn == null ? null : new Dictionary<int, int>(thisTurn);
                foreach (int id in ids)
                    if (Known(id))
                    {
                        var p = position.Add(id, controller, location, seq++, pos);
                        if (fresh != null && fresh.TryGetValue(id, out int t) && t > 0)
                        {
                            p.ThisTurn = true;
                            fresh[id] = t - 1;
                        }
                        if (left != null && left.TryGetValue(id, out int n) && n > 0)
                        {
                            p.Proper = false;
                            left[id] = n - 1;
                        }
                    }
            }
            // Keep the known top in order and sample the order of the remaining real cards.
            var rest = new List<int>(OwnDeck);
            var deck = new List<int>(OwnDeck.Count + (BlankNextDraw ? 1 : 0));
            foreach (int id in KnownTop)
                if (Known(id) && rest.Remove(id))
                    deck.Add(id);
            int knownTopCount = deck.Count;
            // Our next draw unknown and not to be counted on (a search from their turn, plan step 3: "with the bot's draw a blank card").
            if (BlankNextDraw)
                deck.Add(InertCard);
            rng.Shuffle(CollectionsMarshal.AsSpan(rest));
            deck.AddRange(rest);
            if (UnofferedDraws.Count > 0)
            {
                var spoken = new List<int>(ForcedDraws);
                position.ForcedDraws.AddRange(rest.Where(id => Known(id) && !spoken.Remove(id) &&
                    (SearchHost.Attribute(id) & UnofferedDraws.NotAttribute) == 0).Take(UnofferedDraws.Count));
            }
            int draws = Math.Min(DrawsAtStart, deck.Count);
            if (DeckSummonOrder.Count > 1)
            {
                // Cards are created bottom first below: the first summoned goes deepest of the places these cards hold.
                var places = new List<int>();
                foreach (int id in DeckSummonOrder)
                    for (int i = knownTopCount; i < deck.Count; i++)
                        if (deck[i] == id && !places.Contains(i))
                        {
                            places.Add(i);
                            break;
                        }
                if (places.Count == DeckSummonOrder.Count)
                {
                    var deepest = places.OrderByDescending(i => i).ToList();
                    for (int n = 0; n < deepest.Count; n++)
                        deck[deepest[n]] = DeckSummonOrder[n];
                }
            }
            Pile(OwnHand.Concat(deck.Take(draws).Select((code, index) => index < knownTopCount ? code : InertCard)),
                0, SearchPosition.LocHand, SearchPosition.PosFaceDown);
            Pile(OwnGrave, 0, SearchPosition.LocGrave, SearchPosition.PosFaceUp, OwnGraveImproper, ArrivedThisTurn);
            Pile(OwnBanished, 0, SearchPosition.LocRemoved, SearchPosition.PosFaceUp, OwnBanishedImproper, ArrivedThisTurn);
            Pile(OwnExtra, 0, SearchPosition.LocExtra, SearchPosition.PosFaceDown);
            // The deck in order, bottom first, each at sequence 0: the engine puts a sequence-0 card on top (push_back) and
            // shuffles the deck for any sequence of 2 or more, so the old 0,1,2... numbering lost the known top cards. A replay
            // to a chain window needs them (DeckBotBrain.MidChain: Card Trooper's cost mills the three cards it really milled).
            for (int i = deck.Count - 1; i >= draws; i--)
                if (Known(deck[i]))
                    position.Add(deck[i], 0, SearchPosition.LocDeck, 0, SearchPosition.PosFaceDown).KnownDeckTop = i < knownTopCount;
            Pile(EnemyGrave, 1, SearchPosition.LocGrave, SearchPosition.PosFaceUp, EnemyGraveImproper, EnemyArrivedThisTurn);
            Pile(EnemyBanished, 1, SearchPosition.LocRemoved, SearchPosition.PosFaceUp, EnemyBanishedImproper, EnemyArrivedThisTurn);
            var knownHand = EnemyKnownHand.Where(Known).ToList();
            Pile(knownHand, 1, SearchPosition.LocHand, SearchPosition.PosFaceDown);
            // Sample one hunch per unconfirmed slot, independently within each set-card scenario. Leave the
            // rest as inert cards so effects still see the correct hand size.
            int unknownHandCount = Math.Max(0, EnemyHandCount - knownHand.Count);
            var hunchedHand = EnemyHandHunches.Take(unknownHandCount)
                .Select(h => Known(h.Id) && (includeAllHandHunches || h.Chance >= 1 || rng.NextDouble() < h.Chance) ? h.Id : InertCard)
                .ToList();
            Pile(hunchedHand.Concat(Enumerable.Repeat(InertCard, unknownHandCount - hunchedHand.Count)),
                1, SearchPosition.LocHand, SearchPosition.PosFaceDown);
            // Their deck: inert, each at sequence 0 (on top, no shuffle), then the cards we know are on top (EnemyDeckTop), last = top.
            for (int i = 0; i < 10; i++)
                position.Add(InertCard, 1, SearchPosition.LocDeck, 0, SearchPosition.PosFaceDown);
            // The cards known to be in their deck (EnemyDeckKnown), mid-deck: under 10 inert cards, so their draws don't reach them.
            foreach (int id in EnemyDeckKnown.Concat(EnemyDeckRest))
                if (Known(id))
                    position.Add(id, 1, SearchPosition.LocDeck, 0, SearchPosition.PosFaceDown);
            for (int i = 0; i < 10; i++)
                position.Add(InertCard, 1, SearchPosition.LocDeck, 0, SearchPosition.PosFaceDown);
            foreach (int id in Enumerable.Reverse(EnemyDeckTop))
                if (Known(id))
                    position.Add(id, 1, SearchPosition.LocDeck, 0, SearchPosition.PosFaceDown);
            Pile(EnemyExtraForLine(), 1, SearchPosition.LocExtra, SearchPosition.PosFaceDown);
            return position;
        }

        private IEnumerable<int> EnemyExtraForLine()
        {
            if (EnemyInferredExtra.Count == 0)
                return EnemyKnownExtra;
            var known = EnemyKnownExtra.Where(SearchHost.Knows).ToList();
            var inferred = EnemyInferredExtra.Where(SearchHost.Knows).ToList();
            foreach (int id in known)
            {
                int canonical = OpponentDeckPredictor.Normalize(id);
                int duplicate = inferred.FindIndex(card => OpponentDeckPredictor.Normalize(card) == canonical);
                if (duplicate >= 0)
                    inferred.RemoveAt(duplicate);
            }
            return known.Concat(inferred.Take(Math.Max(0, EnemyExtraCount - known.Count)));
        }
    }
}
