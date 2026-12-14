using BotTest.Game.AI.Search;
using OmegaBotWrapper;
using DuelSim.Engine;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>An answer the play search may give at a prompt, and why it's forced (null: a free choice).</summary>
    internal sealed record MoveOption(string Key, string Label, byte[] Packet, string? MandatoryReason = null);

    /// <summary>
    /// The card rules as the play search sees them: which of the moves on offer the rules allow, and which they force. The
    /// search lists the moves (Search/Mcts.OptionsFor) without knowing any card; everything card- or board-specific is here:
    /// the tags' meaning (TagRules), the cards' own rules (CardRules.Definitions), and the card-rule context built from a
    /// search position (BaseContext). One instance per search (Mcts).
    /// </summary>
    internal sealed class SearchMoveRules
    {
        private readonly SearchView _view;
        private readonly TagRules.BotStrategicState _state;
        private readonly int _plannedSetCardId;
        private readonly bool _viewTurnActivationsCount;
        private readonly Func<int, long, bool> _effectUsed;
        private readonly int _rootTurn;
        private readonly Func<bool, DuelPhase, SideSummary, bool>? _backrowDoomRule;
        // Machina Jinzo only: MST may target our own Future Fusion in the Draw Phase (DeckBotBrain.SearchMstOwnFutureFusion).
        private readonly bool _mstOwnFutureFusion;
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<DuelHost, ThreatenedState> _threatHistories = new();

        /// <summary>The search's evaluator: each position's LP / card advantage standing (StandingState) by its card advantage scores.
        /// Null: Base.</summary>
        public BoardEvaluator? Evaluator { get; init; }

        /// <summary> Checking the brain's desperate Allure of Darkness routine (clear the hand, then Allure): its
        /// sets may come before its other plays. Only that routine: the Desperate state itself keeps the set
        /// timing.
        /// </summary>
        public bool ClearingHandForAllure { get; init; }

        private TagRules.BotStrategicState Standing(SideSummary own, SideSummary enemy) =>
            Evaluator is { } evaluator ? StandingState.Assess(evaluator, own, enemy) : TagRules.BotStrategicState.Base;

        /// <param name="plannedSetCardId">The card a routine of the brain's plan sets (it's exempt from the set rules), or 0.</param>
        /// <param name="viewTurnActivationsCount">The view's record of this turn's activations still applies (the search didn't replay
        /// the real turn from its start).</param>
        /// <param name="effectUsed">Whether our effect (card, description) was used this turn before the search's root.</param>
        public SearchMoveRules(SearchView view, TagRules.BotStrategicState state, int plannedSetCardId, bool viewTurnActivationsCount,
            Func<int, long, bool> effectUsed, int rootTurn, Func<bool, DuelPhase, SideSummary, bool>? backrowDoomRule,
            bool mstOwnFutureFusion = false)
        {
            _mstOwnFutureFusion = mstOwnFutureFusion;
            _view = view;
            _state = state;
            _plannedSetCardId = plannedSetCardId;
            _viewTurnActivationsCount = viewTurnActivationsCount;
            _effectUsed = effectUsed;
            _rootTurn = rootTurn;
            _backrowDoomRule = backrowDoomRule;
        }

        // ------------------------------------------------------------------ the card-rule context of a search position

        /// <summary>
        /// The card-rule context's base from a search position (or, without one, the decision's view): our deck and hand, their
        /// hand size, both life points. Each prompt adds what its rules read.
        /// </summary>
        private CardRuleRegistry.Context BaseContext(SideSummary? own, SideSummary? theirs, int ownLp, int theirLp) =>
            new(own?.DeckCodes ?? _view.OwnDeck, own?.HandCodes ?? _view.OwnHand, theirs?.Hand ?? 0, ownLp, theirLp, false,
                PlannedSetCardId: _plannedSetCardId,
                OpponentRemovableSpellTraps: theirs?.SpellCodes.Count(s => !s.FaceUp || StaysOnField(s.Code)) ?? -1,
                // Their monsters and our attackers (Sirocco's boost onto an empty field only for a one-attack
                // lethal).
                OpponentMonsterIds: theirs?.Monsters.Select(monster => monster.Code).ToArray(),
                OwnFaceUpAttackers: own?.Monsters.Where(monster => monster.FaceUp && monster.AttackPosition).Select(monster => (monster.Code, monster.Attack)).ToList(),
                OwnFaceUpMonsterIds: own?.Monsters.Where(monster => monster.FaceUp).Select(monster => monster.Code).ToArray(),
                OwnSpellTrapIds: own?.SpellCodes.Select(spell => spell.Code).ToArray(),
                OpponentMonsters: theirs?.Monsters.Select(monster => (monster.Code, monster.Attack, monster.Defense, monster.FaceUp, monster.AttackPosition)).ToList(),
                OpponentSetSpellTraps: theirs?.SpellCodes.Count(s => !s.FaceUp) ?? -1,
                OpponentLikelySetDefense: _view.EnemyLikelySetDefense,
                HonestSuspected: _view.EnemyHonestSuspected,
                OpponentGrave: theirs?.GraveCodes ?? _view.EnemyGrave,
                OpponentHand: theirs?.HandCodes ?? _view.EnemyKnownHand,
                NothingOfTheirsOnField: theirs is { Monsters.Count: 0, SpellCodes.Count: 0 },
                WarChariotReady: theirs != null && KnownWarChariotSet(theirs) &&
                    theirs.Monsters.Any(monster => monster.FaceUp && CardRules.IsGladiatorBeast(monster.Code)));

        // A War Chariot we know of (seen or hunched), still set on this board.
        private bool KnownWarChariotSet(SideSummary theirs) =>
            _view.EnemySpells.Any(card => card.Code > 0 && SearchHost.Is(card.Code, CardId.GladiatorBeastWarChariot)) &&
            theirs.SpellCodes.Any(card => !card.FaceUp && SearchHost.Is(card.Code, CardId.GladiatorBeastWarChariot));

        /// <summary>Gorz in hand and nothing of ours on the field but draw traps, however many: using them all clears the way.</summary>
        internal static bool OnlyDrawTrapsKeepGorzOut(int ourMonsters, IEnumerable<int> ourSpellTraps, IEnumerable<int> ourHand) =>
            ourMonsters == 0 && ourSpellTraps.Any() &&
            ourSpellTraps.All(code => SearchHost.Is(code, JarOfGreed) || SearchHost.Is(code, LegacyOfYataGarasu)) &&
            ourHand.Any(code => SearchHost.Is(code, GorzTheEmissaryOfDarkness));

        // Machina Jinzo only (_mstOwnFutureFusion): our own face-up Future Fusion in the Draw Phase, the one own
        // card MST may target. No other deck, whatever it plays.
        private bool OwnFutureFusionInDrawPhase(DuelHost? host, SideSummary? ours) =>
            _mstOwnFutureFusion && host?.Phase == (int)DuelPhase.Draw && ours != null &&
            ours.SpellCodes.Any(s => s.FaceUp && SearchHost.Is(s.Code, FutureFusion));

        /// <summary> The phase as the real game has it. A direct rebuild (the search didn't replay the real turn
        /// from its start) of a decision after our Battle Phase plays in Main Phase 1 with the Battle Phase blocked
        /// (SearchPosition: EFFECT_CANNOT_BP): that's our Main Phase 2.
        /// </summary>
        internal int RealPhase(DuelHost? host) =>
            host == null ? 0 :
            host.Phase == (int)DuelPhase.Main1 && host.TurnPlayer == 0 && host.Turn == _rootTurn && _view.BattlePhaseDone && _viewTurnActivationsCount
                ? (int)DuelPhase.Main2 : host.Phase;

        // A face-up spell/trap that stays on the field (Continuous, Field, Equip): worth removing, unlike one that is only resolving.
        private static bool StaysOnField(int code) =>
            SearchHost.Cards.Get(code) is { } card && (card.Type & (0x20000 | 0x80000 | 0x40000)) != 0;

        private static bool CanWinThisTurn(DuelHost host)
        {
            var own = host.Summary(0);
            var enemy = host.Summary(1);
            var attackers = own.Monsters.Where(monster => monster.FaceUp && monster.AttackPosition)
                .Select(monster => monster.Attack);
            var defenders = enemy.Monsters.Select(monster => new BoardAssessment.Defender(
                monster.FaceUp ? monster.AttackPosition ? monster.Attack : monster.Defense : BoardAssessment.AssumedFaceDownDefense,
                monster.FaceUp && monster.AttackPosition, !monster.FaceUp, monster.Code));
            return BoardAssessment.TurnsToWin(attackers, defenders, enemy.LifePoints) == 1;
        }

        private static bool CrowToAsk(SideSummary? ours, IReadOnlyList<DynamicCard> offered)
        {
            for (int i = 0; i < offered.Count; i++)
                if (SearchHost.Is(offered[i].ID, DDCrow))
                    return true;
            if (ours != null)
                foreach (int code in ours.HandCodes)
                    if (SearchHost.Is(code, DDCrow))
                        return true;
            return false;
        }

        private static int[] TargetedEnemyGraveCards(DuelHost host, int viewer)
        {
            var field = host.FieldView(viewer);
            var grave = field.EnemySide.Grave ?? Array.Empty<int>();
            var targeted = new HashSet<int>();
            void CheckZones(CardArray[] zones, CardLocation location)
            {
                for (int sequence = 0; sequence < zones.Length; sequence++)
                {
                    if ((zones[sequence].Cards?.Length ?? 0) == 0) continue;
                    if (host.CardAt(viewer, 1, (int)location, sequence) is not { } card) continue;
                    foreach (var target in (card.CurrentChainTargets ?? Array.Empty<CardCoordinate>())
                                 .Concat(card.TargetCards ?? Array.Empty<CardCoordinate>()))
                        if (target.Controller == 1 && target.Location == (byte)CardLocation.Grave && target.Sequence < grave.Length)
                            targeted.Add(grave[target.Sequence]);
                }
            }
            CheckZones(field.EnemySide.MonsterZones ?? Array.Empty<CardArray>(), CardLocation.MonsterZone);
            CheckZones(field.EnemySide.SpellZones ?? Array.Empty<CardArray>(), CardLocation.SpellZone);
            return targeted.ToArray();
        }

        /// <summary>Whether our Dark Grepher's discard effect is still to come this turn (for Reinforcement's Gardna search).</summary>
        private bool GrepherAvailable(DuelHost? host, SideSummary? own)
        {
            const int grepher = DarkGrepher;
            return !(_viewTurnActivationsCount && (_view.ActivatedThisTurn.Any(id => SearchHost.Is(id, grepher)) ||
                    _effectUsed(grepher, grepher * 16L + 1))) &&
                host?.ActivatedInTurn(0, host.Turn).Any(id => SearchHost.Is(id, grepher)) != true &&
                ((own?.HandCodes ?? _view.OwnHand).Any(id => SearchHost.Is(id, grepher)) ||
                 (own?.Monsters.Any(m => SearchHost.Is(m.Code, grepher)) ??
                  _view.OwnMonsters.Any(m => SearchHost.Is(m.Code, grepher))));
        }

        /// <summary>The threats on their board (ThreatenedState), kept per search position so a line's history carries on.</summary>
        public ThreatenedState.Assessment AssessThreats(DuelHost host, SideSummary own, SideSummary enemy, bool canSetPrison = false)
        {
            if (!enemy.Monsters.Any(card => card.FaceUp) && !own.SpellCodes.Any(card => SearchHost.Is(card.Code, BottomlessTrapHole)))
            {
                if (_threatHistories.TryGetValue(host, out var current))
                    current.Clear();
                return new(Array.Empty<StrategicCard>(), 0, PressuringState.Applies(own, enemy), Standing(own, enemy));
            }
            var history = _threatHistories.GetValue(host, _ => _view.ThreatHistory.Copy());
            return history.Evaluate(own.DeckCodes, own.HandCodes, host.StrategicCards(0, false),
                host.StrategicCards(0, true), host.StrategicCards(1, false), enemy.Hand, own.LifePoints, enemy.LifePoints,
                Standing(own, enemy), canSetPrison);
        }

        // ------------------------------------------------------------------ main phase

        /// <summary>The rules for one main-phase prompt: Allowed filters each (card, action), Finish forces what must be done.</summary>
        public MainMoves ForMain(Prompt prompt, IdleCmdData idle, bool ourTurn, DuelHost? host, bool setWindowChosen,
            bool positionWindowChosen = false, bool setPlanDone = false) =>
            new(this, prompt, idle, ourTurn, host, setWindowChosen, positionWindowChosen, setPlanDone);

        internal sealed class MainMoves
        {
            private readonly SearchMoveRules _rules;
            private readonly Prompt _prompt;
            private readonly IdleCmdData _idle;
            private readonly DuelHost? _host;
            private readonly bool _setWindowChosen, _positionWindowChosen, _setPlanDone;
            private readonly SideSummary? _own, _theirs;
            private readonly ThreatenedState.Assessment? _threatAssessment;
            private readonly TagRules.BotStrategicState _strategicState;
            private readonly int _phase;
            private readonly DynamicCard[] _repositionable;
            private readonly DynamicCard[] _summons;
            private readonly int[]? _ownMonsterIds;
            private readonly int _opponentLp;
            private readonly CardRuleRegistry.Context? _baseContext;
            private bool? _plagueMayRevive;
            private CardRuleRegistry.Context[]? _threatContexts;
            private IReadOnlyList<BoardAssessment.Defender>? _threats;
            private Dictionary<(int Id, int Attack), bool>? _threatAnswers;

            public MainMoves(SearchMoveRules rules, Prompt prompt, IdleCmdData idle, bool ourTurn, DuelHost? host, bool setWindowChosen,
                bool positionWindowChosen = false, bool setPlanDone = false)
            {
                _setPlanDone = setPlanDone && ourTurn && prompt.Player == 0;
                _rules = rules;
                _prompt = prompt;
                _idle = idle;
                _host = host;
                // Our own turn's set window only: the line's flag stays up into their turn, where it took their
                // Battle Phase away.
                _setWindowChosen = setWindowChosen && ourTurn && prompt.Player == 0;
                _positionWindowChosen = positionWindowChosen;
                bool checkRules = ourTurn && prompt.Player == 0;
                _own = checkRules ? host?.Summary(0) : null;
                _theirs = checkRules ? host?.Summary(1) : null;
                _threatAssessment = host != null && _own != null && _theirs != null ? rules.AssessThreats(host, _own, _theirs,
                    (idle.SpellSetableCards ?? Array.Empty<DynamicCard>()).Any(card => SearchHost.Is(card.ID, DimensionalPrison))) : null;
                _strategicState = rules._state == TagRules.BotStrategicState.Desperate ? rules._state : _threatAssessment?.State ?? rules._state;
                _phase = rules.RealPhase(host);
                _repositionable = idle.ReposableCards ?? Array.Empty<DynamicCard>();
                _summons = checkRules ? Both(idle.SummonableCards, idle.SpecialSummonableCards) : Array.Empty<DynamicCard>();
                _ownMonsterIds = _own?.Monsters.Select(monster => monster.Code).ToArray();
                _opponentLp = _theirs?.LifePoints ?? rules._view.LifePoints[1];
                int ownLp = host?.LifePoints(0) ?? rules._view.LifePoints[0];
                _baseContext = checkRules ? rules.BaseContext(_own, _theirs, ownLp, _opponentLp) : null;
            }

            private CardRuleRegistry.Context? _situation;

            // One list after the other, only read: no copy when one is empty (a card is a large struct).
            private static DynamicCard[] Both(DynamicCard[]? first, DynamicCard[]? second) =>
                first is not { Length: > 0 } ? second ?? Array.Empty<DynamicCard>() :
                second is not { Length: > 0 } ? first : first.Concat(second).ToArray();

            // The card rules on the Main Phase menu: the shared situation, plus what only this menu knows.
            private bool MayActivateHere(int id, CardRuleRegistry.Context menu)
            {
                var offered = _idle.ActivableCards ?? Array.Empty<DynamicCard>();
                var situation = _situation ??= _rules.Situation(_host, true, offered);
                var context = situation with
                {
                    NoOtherAnswer = menu.NoOtherAnswer, BattleAhead = menu.BattleAhead, OwnBanished = menu.OwnBanished,
                    DrawTrapException = menu.DrawTrapException || situation.DrawTrapException,
                    PlaguespreaderMayRevive = menu.PlaguespreaderMayRevive, NormalSummonUsed = menu.NormalSummonUsed,
                    DarkGrepherAvailable = menu.DarkGrepherAvailable, ReinforcementHasSingleTarget = menu.ReinforcementHasSingleTarget,
                };
                foreach (var card in offered)
                    if (SearchHost.Is(card.ID, id) && _rules.MayActivate(card, context, _host))
                        return true;
                return !offered.Any(card => SearchHost.Is(card.ID, id)) &&
                    (CardRuleRegistry.TagsFor(id, context) & TagRules.Tag.DoNotActivate) == 0;
            }

            private bool AnswersOne(in DynamicCard card)
            {
                var key = (card.ID, card.Attack);
                _threatAnswers ??= new();
                if (_threatAnswers.TryGetValue(key, out bool answers))
                    return answers;
                for (int i = 0; i < _threats!.Count; i++)
                    if ((CardRuleRegistry.TagsFor(card.ID, _threatContexts![i]) & TagRules.Tag.AnswersAnyThreat) != 0 ||
                        (SearchHost.Type(card.ID) & 0x1) != 0 && card.Attack > _threats[i].Power)
                        return _threatAnswers[key] = true;
                return _threatAnswers[key] = false;
            }

            /// <summary>
            /// Whether the rules allow this (card, action):
            ///  - the set window: once the line chose to set, only sets and the end of the turn;
            ///  - timing: Flip Summons in Main Phase 1, face-up position changes only once nothing else is left; sets only in the
            ///    set window (unless it's the routine's planned set);
            ///  - the tags: DoNotActivate, DoNotSummon (but for the survival exception), DoNotSet, NonQuickPlaySpell, SetOnly
            ///    (TagRules.ForbidsNormalSummon); attack boosts wait for the damage step.
            /// </summary>
            public bool Allowed(int id, MainAction action)
            {
                var baseContext = _baseContext;
                if (baseContext == null) return true;
                var own = _own;
                var theirs = _theirs;
                var idle = _idle;
                var strategicState = _strategicState;
                // These are mandatory search windows: reposition face-up monsters in MP1; set cards
                // after battle in MP2, or in MP1 when no Battle Phase is available this turn.
                // The set window: sets, face-up position changes (the end of the turn's positions) and the end of the turn.
                // The Battle Phase stays open: a set made early is no reason to give up the attack (user, 2026-11-13 and 12-11).
                if (!_rules.ClearingHandForAllure && _setWindowChosen &&
                    action is not (MainAction.SetMonster or MainAction.SetSpell or MainAction.Repos or MainAction.ToEndPhase or MainAction.ToBattlePhase))
                    return false;
                // The position window: once the line changed a face-up monster's position it has committed to what
                // comes next: in Main Phase 1 the battle (more position changes, the Battle Phase or the end of the
                // turn), in Main Phase 2 the end of the turn (more position changes, sets, the end of the turn). The sets come next in both.
                // Sirocco's boost belongs to that window too: it's the last step before the battle.
                if (_positionWindowChosen && !(action is MainAction.Repos or MainAction.ToEndPhase or MainAction.SetMonster or MainAction.SetSpell ||
                                               _phase == (int)DuelPhase.Main1 && action == MainAction.ToBattlePhase ||
                                               _phase == (int)DuelPhase.Main1 && action == MainAction.Activate && SearchHost.Is(id, BlackwingSiroccoTheDawn)))
                    return false;
                if (action == MainAction.Repos)
                {
                    // A Flip Summon is a summon, not a position change: before the position and set windows (Finish checks
                    // the exact card, as a face-up copy can share its id). Face-up position changes in either Main Phase; choosing
                    // one opens the position window above (the other plays are declined).
                    var copies = _repositionable.Where(c => SearchHost.Is(c.ID, id)).ToList();
                    if (!copies.Any(c => (c.Position & 0x5) != 0))
                        return copies.Count > 0 && FlipSummonAllowed;
                    if (_phase is not ((int)DuelPhase.Main1 or (int)DuelPhase.Main2)) return false;
                }
                if (action is MainAction.SetMonster or MainAction.SetSpell)
                {
                    bool setWindowPhase = _phase == (int)DuelPhase.Main2 || _phase == (int)DuelPhase.Main1;
                    // The end of the turn is one window: position changes, then sets. Picking a set with position changes still on offer declines
                    // them; it doesn't have to wait for one.
                    if (!_rules.ClearingHandForAllure && !SetsAnytime(id, action) && !setWindowPhase) return false;
                }
                if (action == MainAction.Activate && SearchHost.Is(id, PlaguespreaderZombie) && own != null && theirs != null)
                    _plagueMayRevive ??= CardRules.PlaguespreaderMayRevive(own, theirs, _host!.ExtraDeckCodes(0), idle.CanBattlePhase);
                bool noOtherAnswer = false;
                bool noHandAnswer = false;
                if (_host != null && own != null && theirs != null)
                {
                    if (_threats == null)
                    {
                        var defenders = theirs.Monsters.Where(m => m.FaceUp)
                            .Select(m => new BoardAssessment.Defender(m.AttackPosition ? m.Attack : m.Defense,
                                m.AttackPosition, false, m.Code)).ToList();
                        _threats = BoardAssessment.Threats(own.Monsters.Where(m => m.FaceUp && m.AttackPosition)
                            .Select(m => m.Attack), defenders);
                        bool opponentHasStardust = theirs.Monsters.Any(monster => SearchHost.Is(monster.Code, StardustDragon));
                        _threatContexts = _threats.Select(threat => baseContext with
                        {
                            ThreatCardId = threat.Id,
                            OpponentHasStardustDragon = opponentHasStardust,
                            ThreatAttackPosition = threat.AttackPosition,
                            ThreatTriggersWhenNormalSummoned = CardRules.ThreatTriggersOnNormalSummon(threat.Id)
                        }).ToArray();
                    }
                    if (_threats.Count > 0)
                    {
                        // (Plain loops over the card arrays: this runs for every move on offer, and a card is a big struct to copy.)
                        noOtherAnswer = true;
                        noHandAnswer = true;
                        foreach (ref readonly var card in _summons.AsSpan())
                        {
                            if (SearchHost.Is(card.ID, id))
                                continue;
                            if (noOtherAnswer && AnswersOne(card) && (CardRuleRegistry.TagsFor(card.ID, baseContext) & TagRules.Tag.DoNotSummon) == 0)
                                noOtherAnswer = false;
                            if (noHandAnswer && card.CurrentCoordinates.Location == (byte)CardLocation.Hand && AnswersOne(card))
                                noHandAnswer = false;
                        }
                        foreach (ref readonly var card in (idle.ActivableCards ?? Array.Empty<DynamicCard>()).AsSpan())
                            if (noHandAnswer && card.CurrentCoordinates.Location == (byte)CardLocation.Hand && AnswersOne(card))
                                noHandAnswer = false;
                    }
                }
                var ruleContext = baseContext with
                {
                    NoOtherAnswer = noOtherAnswer,
                    OwnMonsterIds = _ownMonsterIds,
                    BattleAhead = _phase == (int)DuelPhase.Main1 && idle.CanBattlePhase,
                    Phase = _phase,
                    IsOurTurn = true,
                    OwnBanished = action == MainAction.Activate && SearchHost.Is(id, BurialFromADifferentDimension)
                        ? (IReadOnlyCollection<int>?)_host?.BanishedCodes(0) ?? _rules._view.OwnBanished : null,
                    DrawTrapException = noHandAnswer || (idle.SummonableCards?.Length ?? 0) == 0 &&
                        (idle.MonsterSetableCards?.Length ?? 0) == 0,
                    PlaguespreaderMayRevive = _plagueMayRevive == true
                };
                if (action == MainAction.Activate && SearchHost.Is(id, ReinforcementOfTheArmy))
                {
                    bool usedSummon = _host?.SearchNormalSummonOrSetUsed == true || _rules._view.NormalSummonUsed;
                    ruleContext = ruleContext with
                    {
                        NormalSummonUsed = usedSummon,
                        DarkGrepherAvailable = _rules.GrepherAvailable(_host, own),
                        ReinforcementHasSingleTarget = usedSummon && ruleContext.OwnDeck
                            .Select(SearchHost.Cards.Get)
                            .Where(card => card != null && CardRules.ReinforcementCanSearch(card.Type, card.Race, card.Level))
                            .Select(card => card!.Alias > 0 ? card.Alias : card.Id).Distinct().Take(2).Count() == 1,
                    };
                }
                var cardTags = CardRuleRegistry.TagsFor(id, ruleContext);
                if (action == MainAction.Activate && !MayActivateHere(id, ruleContext))
                    return false;
                // An attack boost waits for the damage step (unless the card has another effect on offer).
                if (action == MainAction.Activate && (idle.ActivableCards ?? Array.Empty<DynamicCard>())
                    .Any(card => SearchHost.Is(card.ID, id) && CardRules.IsAttackBoost(card.ID, card.CurrentCoordinates.Location)) &&
                    !(idle.ActivableCards ?? Array.Empty<DynamicCard>()).Any(card => SearchHost.Is(card.ID, id) &&
                        !CardRules.IsAttackBoost(card.ID, card.CurrentCoordinates.Location)))
                    return false;
                if (action is MainAction.Summon or MainAction.SpSummon or MainAction.SetMonster &&
                    (cardTags & TagRules.Tag.DoNotSummon) != 0)
                {
                    bool anotherSummonAvailable = _summons
                        .Where(card => !SearchHost.Is(card.ID, id))
                        .Any(card => (CardRuleRegistry.TagsFor(card.ID, ruleContext) & TagRules.Tag.DoNotSummon) == 0);
                    var enemyAttack = theirs?.Monsters.Where(monster => monster.FaceUp && monster.AttackPosition)
                        .Select(monster => monster.Attack) ?? Enumerable.Empty<int>();
                    bool nextTurnLethal = _host != null && BoardAssessment.TurnsToWin(enemyAttack,
                        Array.Empty<BoardAssessment.Defender>(), _host.LifePoints(0)) == 1;
                    bool survivalException = TagRules.DoNotSummonSurvivalException(anotherSummonAvailable,
                        (own?.Monsters.Count ?? 0) > 0, nextTurnLethal);
                    if (TagRules.ForbidsSummonOrSet(cardTags, survivalException))
                        return false;
                }
                if (action is MainAction.SetMonster or MainAction.SetSpell && (cardTags & TagRules.Tag.NeverSet) != 0)
                    return false;
                if (action is MainAction.SetMonster or MainAction.SetSpell && (cardTags & TagRules.Tag.DoNotSet) != 0)
                {
                    if (action == MainAction.SetSpell || own == null || own.Monsters.Count > 0 || theirs == null || _host == null)
                        return false;
                    var blocker = (idle.MonsterSetableCards ?? Array.Empty<DynamicCard>())
                        .FirstOrDefault(card => SearchHost.Is(card.ID, id));
                    if (blocker.ID <= 0 || !TagRules.SetPreventsLethal(blocker,
                        theirs.Monsters.Where(monster => monster.FaceUp && monster.AttackPosition).Select(monster => monster.Attack),
                        _host.LifePoints(0)))
                        return false;
                }
                if (action == MainAction.SetSpell && (cardTags & TagRules.Tag.NonQuickPlaySpell) != 0)
                    return false;
                if (action == MainAction.Summon && (cardTags & TagRules.Tag.SetOnly) != 0)
                {
                    int monsterAttack = (idle.SummonableCards ?? Array.Empty<DynamicCard>())
                        .FirstOrDefault(card => SearchHost.Is(card.ID, id)).Attack;
                    bool hasTuner = own != null && own.HandCodes.Concat(own.Monsters.Where(m => m.FaceUp).Select(m => m.Code))
                        .Any(code => (SearchHost.Type(code) & 0x1000) != 0);
                    var strategicThreats = _threatAssessment?.Threats ?? Array.Empty<StrategicCard>();
                    bool hasAlternativeSynchro = (idle.SpecialSummonableCards ?? Array.Empty<DynamicCard>())
                        .Any(card => (SearchHost.Type(card.ID) & 0x2000) != 0 && strategicThreats.Any(threat =>
                            card.Attack > (threat.AttackPosition ? threat.Attack : threat.Defense) ||
                            (CardRuleRegistry.TagsFor(card.ID, ruleContext with
                            {
                                ThreatCardId = threat.Code,
                                ThreatAttackPosition = threat.AttackPosition,
                                ThreatTriggersWhenNormalSummoned = CardRules.ThreatTriggersOnNormalSummon(threat.Code),
                                OpponentHasStardustDragon = theirs!.Monsters.Any(monster =>
                                    monster.FaceUp && SearchHost.Is(monster.Code, StardustDragon))
                            }) & TagRules.Tag.AnswersAnyThreat) != 0));
                    int projectedDamage = 0;
                    if (idle.CanBattlePhase && own != null && theirs != null)
                    {
                        var defenders = theirs.Monsters.Select(monster => new BoardAssessment.Defender(
                            monster.FaceUp ? monster.AttackPosition ? monster.Attack : monster.Defense : BoardAssessment.AssumedFaceDownDefense,
                            monster.FaceUp && monster.AttackPosition, !monster.FaceUp, monster.Code));
                        var attackers = own.Monsters.Where(monster => monster.FaceUp && monster.AttackPosition)
                            .Select(monster => monster.Attack).Append(monsterAttack);
                        int damageRequired = Math.Max(1, _opponentLp - 200);
                        if (BoardAssessment.TurnsToWin(attackers, defenders, damageRequired, maxTurns: 1) == 1)
                            projectedDamage = damageRequired;
                    }
                    if (TagRules.ForbidsNormalSummon(cardTags, strategicState, hasTuner, hasAlternativeSynchro, _opponentLp, projectedDamage))
                        return false;
                }
                return true;
            }

            /// <summary>Flip Summons: either Main Phase (Main Phase 2: e.g. Ryko for a monster the battle failed to kill), before the position and set windows (the Allure check's sets don't close it).</summary>
            private bool FlipSummonAllowed => (_phase is (int)DuelPhase.Main1 or (int)DuelPhase.Main2) && !_positionWindowChosen &&
                (!_setWindowChosen || _rules.ClearingHandForAllure);

            /// <summary>
            /// A set the timing rules don't hold back: only the card the brain's routine plans to set.
            /// (Not AlwaysSet cards: Trap Dustshoot waits for the set window like any set)
            /// </summary>
            private bool SetsAnytime(int id, MainAction action) =>
                action == MainAction.SetMonster && _rules._plannedSetCardId > 0 && SearchHost.Is(id, _rules._plannedSetCardId);

            /// <summary>
            /// The allowed moves, finished: no Battle Phase with nothing in attack position, no more spell/trap sets once its
            /// set plan is played out, a must-activate tag limits play to eligible activations, and mandatory moves are marked with
            /// their rule.
            /// </summary>
            public List<(SearchActions.Choice<IdleCmdResponse> Choice, string? Reason)> Finish(List<SearchActions.Choice<IdleCmdResponse>> choices)
            {
                var host = _host;
                var strategicState = _strategicState;
                if (_own != null &&
                    !_own.Monsters.Any(monster => monster.FaceUp && monster.AttackPosition) &&
                    choices.Any(c => c.Response.Action is MainAction.SetSpell or MainAction.ToEndPhase))
                    choices.RemoveAll(c => c.Response.Action == MainAction.ToBattlePhase);
                if (!FlipSummonAllowed)
                    choices.RemoveAll(c => c.Response.Action == MainAction.Repos && SearchActions.IsFlipSummon(_idle, c.Response));
                // Sets stay on offer beside the plays: the search sees the set window as one move
                // (SearchActions.SetWindowKey) next to them, and monster sets next to the Normal Summon. Once the
                // line's set plan is played out, no more spells/traps are set.
                if (_setPlanDone)
                    choices.RemoveAll(c => c.Response.Action == MainAction.SetSpell);
                var ruleContext = _prompt.Player == 0
                    ? _rules.BaseContext(host?.Summary(0), host?.Summary(1), host?.LifePoints(0) ?? _rules._view.LifePoints[0],
                            host?.LifePoints(1) ?? _rules._view.LifePoints[1]) with
                    {
                        CanWinThisTurn = host != null && CanWinThisTurn(host),
                        OwnMonsterIds = host?.Summary(0).Monsters.Select(monster => monster.Code).ToArray(),
                        StrategicState = strategicState,
                        BattleAhead = _phase == (int)DuelPhase.Main1 && _idle.CanBattlePhase,
                    }
                    : null;
                Dictionary<string, string>? mandatoryReasons = null;
                if (ruleContext != null)
                {
                    var mandatorySets = choices.Where(c => c.Response.Action == MainAction.SetSpell &&
                        (CardRuleRegistry.TagsFor(SearchActions.KeyCardId(c.Key), ruleContext) & TagRules.Tag.AlwaysSet) != 0).ToList();
                    var mandatoryActivations = choices.Where(c =>
                    {
                        if (c.Response.Action != MainAction.Activate) return false;
                        int id = SearchActions.KeyCardId(c.Key);
                        var tags = CardRuleRegistry.TagsFor(id, ruleContext);
                        return (tags & TagRules.Tag.ActivateAtFirstOpportunity) != 0 ||
                            (tags & TagRules.Tag.ActivateOnSummon) != 0 && host?.IsSummonWindow(0, id) == true;
                    }).ToList();
                    // A card to use right before the Battle Phase (ActivateBeforeBattle: Sirocco's one-attack
                    // lethal): no Battle Phase, and no ending Main Phase 1 without one, until it's used.
                    if (_phase == (int)DuelPhase.Main1 && choices.Any(c => c.Response.Action == MainAction.Activate &&
                            (CardRuleRegistry.TagsFor(SearchActions.KeyCardId(c.Key), ruleContext) & TagRules.Tag.ActivateBeforeBattle) != 0))
                        choices.RemoveAll(c => c.Response.Action is MainAction.ToBattlePhase or MainAction.ToEndPhase);
                    if (mandatoryActivations.Count > 0)
                    {
                        choices = mandatoryActivations;
                        mandatoryReasons = new();
                        foreach (var choice in mandatoryActivations)
                        {
                            var tags = CardRuleRegistry.TagsFor(SearchActions.KeyCardId(choice.Key), ruleContext);
                            mandatoryReasons[choice.Key] = (tags & TagRules.Tag.ActivateAtFirstOpportunity) != 0
                                ? "activate at the first opportunity" : "activate on summon";
                        }
                    }
                    else if (mandatorySets.Count > 0)
                    {
                        choices.RemoveAll(c => c.Response.Action == MainAction.ToEndPhase);
                        mandatoryReasons = new();
                        foreach (var choice in mandatorySets)
                            mandatoryReasons[choice.Key] = "always set";
                    }
                }
                return choices.Select(c => (c, mandatoryReasons?.GetValueOrDefault(c.Key))).ToList();
            }
        }

        /// <summary>
        /// A step of the brain's plan the rules don't allow in this line: Allure of Darkness, where its last-card use is on (AllureAsLastCard: Desperate), is only the last card
        /// in hand (its tag's own exception).
        /// </summary>
        public bool PlanStepAllowed(string key, DuelHost host) =>
            !(DeckBotBrain.AllureAsLastCard &&
              key.StartsWith($"{(int)MainAction.Activate}:", StringComparison.Ordinal) &&
              SearchHost.Is(SearchActions.KeyCardId(key), AllureOfDarkness) &&
              (host.Summary(0).HandCodes is not { Count: 1 } hand || !SearchHost.Is(hand[0], AllureOfDarkness)));

        // ------------------------------------------------------------------ battle phase

        /// <summary>Ours: no "end the turn" from the Battle Phase while Main Phase 2 is on offer; attack boosts
        /// wait for the damage step.</summary>
        public static bool BattleAllowed(Prompt prompt, BattleCmdData battle, SearchActions.Choice<BattleCmdResponse> c) =>
            prompt.Player != 0 || !(c.Key == "end" && battle.CanMainPhaseTwo) &&
            SearchActions.BattleAttackAllowed(battle, c.Response) &&
            (c.Response.Action != BattleAction.Activate ||
             !(battle.ActivableCards ?? Array.Empty<DynamicCard>()).Any(card =>
                 SearchHost.Is(card.ID, SearchActions.KeyCardId(c.Key)) &&
                 CardRules.IsAttackBoost(card.ID, card.CurrentCoordinates.Location)));

        /// <summary>
        /// RULE deck.no-attack-after-waboku (a hard rule, user 2026-12-01; the brain's side: Battle/Rules/NoAttackAfterWaboku.cs):
        /// once the opponent activated Waboku this turn, our attacks are filtered out. Seen in the line (the engine's record of
        /// their activations this turn) or, when the search starts at the decision, in the real turn before it (the view). Off
        /// for the Gladiator Beast brain (its probability 0: view.NoAttackAfterWaboku false).
        /// </summary>
        public bool WabokuStopsAttacks(Prompt prompt, SearchActions.Choice<BattleCmdResponse> c, DuelHost? host) =>
            prompt.Player == 0 && c.Response.Action == BattleAction.Attack && _view.NoAttackAfterWaboku &&
            (host?.ActivatedInTurn(1, host.Turn).Any(id => SearchHost.Is(id, Waboku)) == true ||
             _viewTurnActivationsCount && _view.TheirWabokuThisTurn && (host == null || host.Turn == _rootTurn));

        /// <summary>An activation on the Battle Phase menu: the card's rules, as everywhere (MayActivate).</summary>
        public bool BattleActivationAllowed(Prompt prompt, BattleCmdData battle, SearchActions.Choice<BattleCmdResponse> c, DuelHost? host)
        {
            if (prompt.Player != 0 || c.Response.Action != BattleAction.Activate ||
                battle.ActivableCards is not { } cards || c.Response.Index >= cards.Length)
                return true;
            return MayActivate(cards[c.Response.Index], Situation(host, ourTurn: host?.TurnPlayer != 1, cards), host);
        }

        // ------------------------------------------------------------------ "may we use this card now?"

        /// <summary>
        /// What the card rules read about the position, the same for every place a card is offered: chain window, Main Phase menu,
        /// Battle Phase menu, "use this effect?". A menu may add facts of its own on top, never leave one of these out.
        /// </summary>
        private CardRuleRegistry.Context Situation(DuelHost? host, bool ourTurn, IReadOnlyList<DynamicCard> offered)
        {
            var ourSide = host?.Summary(0);
            var enemySide = host?.Summary(1);
            var activeLink = host?.CurrentSearchChain(0) ?? new SearchChainLink(-1, 0, Array.Empty<int>(), Array.Empty<ChainFieldTarget>());
            // A D.D. Crow of ours already in this chain answers their graveyard target: the target still reads as
            // targeted until the chain resolves, but it isn't a reason for a second Crow.
            bool ourCrowInChain = host?.PendingChainEffects.Any(effect => effect.Player == 0 && SearchHost.Is(effect.Code, DDCrow)) == true;
            // (Only D.D. Crow's rules read these, and finding them rebuilds the field view: skipped without a Crow of ours to ask about,
            // which was most of this method's time.)
            var activeTargets = host != null && !ourCrowInChain && CrowToAsk(ourSide, offered)
                ? TargetedEnemyGraveCards(host, 0) : Array.Empty<int>();
            bool inDamageStep = host?.InDamageStep == true;
            bool inAttackDeclaration = host is { Attacking: true, InDamageStep: false };
            var battlers = host != null ? host.BattlingCards(0) : default;
            bool gladiatorWouldBeDestroyed = inAttackDeclaration &&
                battlers is { Own: { } ownBattler, Opponent: { } opponentBattler } &&
                CardRules.GladiatorWouldBeDestroyed(ownBattler, opponentBattler);
            bool battleWouldKillUs = inAttackDeclaration && host != null &&
                CardRules.BattleWouldKillUs(battlers.Own, battlers.Opponent, host.TurnPlayer == 0, host.LifePoints(0));
            bool opponentIsAttacking = host?.IsOpponentAttacking(0) == true;
            bool drawTrapException = opponentIsAttacking && ourSide != null && OnlyDrawTrapsKeepGorzOut(
                ourSide.Monsters.Count, ourSide.SpellCodes.Select(spell => spell.Code), ourSide.HandCodes);
            if (host is { TurnPlayer: 0, Phase: (int)DuelPhase.Standby })
            {
                int realTurn = _view.RealTurn + host.Turn - _rootTurn;
                drawTrapException |= _view.OpponentSummonedAndAttackedWithThreatBefore(realTurn) ||
                    host.PreviousTurnSummonedAndAttackedWithThreat;
            }
            return BaseContext(ourSide, enemySide, ourSide?.LifePoints ?? _view.LifePoints[0],
                    enemySide?.LifePoints ?? _view.LifePoints[1]) with
            {
                ActiveChainPlayer = activeLink.Player, ActiveChainCardId = activeLink.CardId,
                ActiveChainTargetIds = activeLink.TargetCardIds,
                TargetedOpponentGraveCards = activeTargets,
                OwnGrave = ourSide?.GraveCodes ?? _view.OwnGrave,
                OpponentGrave = enemySide?.GraveCodes ?? _view.EnemyGrave,
                OpponentMonsterIds = enemySide?.Monsters.Select(monster => monster.Code).ToArray() ?? Array.Empty<int>(),
                OpponentHand = enemySide?.HandCodes ?? _view.EnemyKnownHand,
                UnknownOpponentHandCards = enemySide?.HandCodes.Any(code => SearchHost.Is(code, SearchView.InertCard)) ?? false,
                IsOurTurn = ourTurn,
                OwnBanished = offered.Any(card => SearchHost.Is(card.ID, BurialFromADifferentDimension))
                    ? (IReadOnlyCollection<int>?)host?.BanishedCodes(0) ?? _view.OwnBanished : null,
                OurFaceUpAttackers = ourSide?.Monsters.Count(monster => monster.FaceUp && monster.AttackPosition) ?? 0,
                CanWinThisTurn = host != null && CanWinThisTurn(host),
                OwnMonsterIds = ourSide?.Monsters.Select(monster => monster.Code).ToArray(),
                OpponentIsAttacking = opponentIsAttacking,
                InDamageStep = inDamageStep, InAttackDeclaration = inAttackDeclaration, BattleWouldKillUs = battleWouldKillUs, GladiatorWouldBeDestroyed = gladiatorWouldBeDestroyed,
                ShieldWarriorNeeded = ShieldWarriorNeeded(host, battlers),
                DrawTrapException = drawTrapException,
                RaigekiProtectsRyko = host != null && ourSide != null && CardRules.RaigekiShouldProtectRyko(host.TurnPlayer == 1, host.Phase,
                    ourSide.Monsters.Any(monster => !monster.FaceUp && SearchHost.Is(monster.Code, RykoLightswornHunter)),
                    _view.EnemyLikelyRykoSet && enemySide != null && enemySide.Monsters.Any(monster => !monster.FaceUp), ourSide.HandCodes),
                OwnFutureFusionInDrawPhase = OwnFutureFusionInDrawPhase(host, ourSide),
                BattleAhead = ourTurn && host != null && RealPhase(host) == (int)DuelPhase.Main1,
                Phase = host != null ? RealPhase(host) : -1,
                OpponentSetThisTurn = host?.SetThisTurnSpellTraps(1) ?? -1,
            };
        }

        /// <summary>Our battling Gladiator Beast would be destroyed, or losing our battling monster means certain death this turn; with no
        /// Shield Warrior of ours already on this chain and no Waboku of ours this turn.</summary>
        private bool ShieldWarriorNeeded(DuelHost? host, (DynamicCard? Own, DynamicCard? Opponent) battlers) =>
            host != null && battlers is { Own: { } own, Opponent: { } opponent } &&
            (CardRules.GladiatorWouldBeDestroyed(own, opponent) || NeededToSurvive(host, own, opponent)) &&
            !host.PendingChainEffects.Any(effect => effect.Player == 0 && SearchHost.Is(effect.Code, ShieldWarrior)) &&
            !host.ActivatedInTurn(0, host.Turn).Any(id => SearchHost.Is(id, Waboku)) &&
            !(host.Turn == _rootTurn && _view.ActivatedThisTurn.Any(id => SearchHost.Is(id, Waboku)));

        /// <summary>Their turn, and only keeping the monster they attack stops a certain death (CardRules.KeepingBattlerSurvivesTheTurn).
        /// Not certain while we hold something else that stops an attack.</summary>
        private bool NeededToSurvive(DuelHost host, DynamicCard own, DynamicCard attacker)
        {
            if (host.TurnPlayer != 1)
                return false;
            var ours = host.Summary(0);
            if (ours.GraveCodes.Any(id => SearchHost.Is(id, NecroGardna)) || ours.HandCodes.Any(id => SearchHost.Is(id, BattleFader)) ||
                ours.SpellCodes.Any(card => !card.FaceUp && (SearchHost.Is(card.Code, MirrorForce) || SearchHost.Is(card.Code, DimensionalPrison) ||
                    SearchHost.Is(card.Code, Waboku) || SearchHost.Is(card.Code, CompulsoryEvacuationDevice))))
                return false;
            var toCome = new List<int>();
            var others = new List<(int, int, bool)>();
            for (int zone = 0; zone < 5; zone++)
            {
                if (zone != attacker.CurrentCoordinates.Sequence && host.CardAt(0, 1, (int)CardLocation.MonsterZone, zone) is { Attacked: false } theirs &&
                    (theirs.Position & (byte)CardPosition.FaceUpAttack) != 0)
                    toCome.Add(theirs.Attack);
                if (zone != own.CurrentCoordinates.Sequence && host.CardAt(0, 0, (int)CardLocation.MonsterZone, zone) is { ID: > 0 } mine)
                    others.Add((mine.Attack, mine.Defense, (mine.Position & (byte)CardPosition.FaceUpAttack) != 0));
            }
            return CardRules.KeepingBattlerSurvivesTheTurn(host.LifePoints(0), own, attacker, toCome, others);
        }

        private bool BackrowDoomedByDeck(DuelHost? host) =>
            host != null && host.Summary(0) is { } ours && _backrowDoomRule?.Invoke(host.TurnPlayer == 0, (DuelPhase)host.Phase, ours) == true;

        private bool IsDoomed(DuelHost? host, in DynamicCard card)
        {
            var at = card.CurrentCoordinates;
            return at.Location == (byte)CardLocation.Grave
                ? host?.IsTargetedByOpponent(0, at.Location, at.Sequence) == true
                : host?.Doomed(0, at.Location, at.Sequence) == true ||
                  at.Location == (byte)CardLocation.SpellZone && BackrowDoomedByDeck(host);
        }

        /// <summary>The one card-rule answer to "may we use this card now?" (DoNotActivate and everything that lifts it).</summary>
        private bool MayActivate(in DynamicCard card, CardRuleRegistry.Context situation, DuelHost? host) =>
            !ActivatesNegated(card, host) &&
            (CardRuleRegistry.TagsFor(card.ID, situation with { IsDoomed = IsDoomed(host, card) }) & TagRules.Tag.DoNotActivate) == 0;

        /// <summary>
        /// A face-up card on the field whose effects are negated: using it pays the cost and does nothing (a Junk Synchron's Substitoad,
        /// 2026-12-14: two monsters tributed for nothing). Never activated, but for Card Trooper: its mill is the point, negated or not.
        /// The engine's position says (our rebuilt board negates it as the field showed); the card's own read when there's no position.
        /// </summary>
        private static bool ActivatesNegated(in DynamicCard card, DuelHost? host)
        {
            var at = card.CurrentCoordinates;
            if (at.Location is not ((byte)CardLocation.MonsterZone or (byte)CardLocation.SpellZone) || SearchHost.Is(card.ID, CardTrooper))
                return false;
            if (host?.EffectsNegated(at.Controller, at.Location, at.Sequence) == true)
                return true;
            return card.IsFaceup() && (card.PublicKnown ? (card.PublicStatus & (int)Status.Disabled) != 0 : card.IsDisabled());
        }

        // ------------------------------------------------------------------ card picks

        /// <summary>
        /// Our search pick a card rule fixes (ForcedSearchPick: Reinforcement of the Army takes Necro Gardna when Dark Grepher needs
        /// a discard): the index to take, or null.
        /// </summary>
        public byte? ForcedSearchPick(Prompt prompt, DuelHost host)
        {
            if (prompt.Player != 0 ||
                prompt.Data is not SelectCardData { SelectionHint: var hint, Minimum: 1, Maximum: 1, SelectableCards: { } offered } ||
                host.ResolvingChainEffect is not { Player: 0, Code: var id })
                return null;
            if (hint != (int)DHint.ATOHAND && !(hint == (int)DHint.SPSUMMON && SearchHost.Is(id, BlackwingShuraTheBlueFlame)))
                return null;
            var own = host.Summary(0);
            var context = new CardRuleRegistry.Context(own.DeckCodes, own.HandCodes, 0, 0, 0, false,
                DarkGrepherAvailable: GrepherAvailable(host, own));
            if (CardRuleRegistry.ForcedSearchPickFor(id, context, offered.Select(card => card.ID).ToList()) is not int pick)
                return null;
            int index = Array.FindIndex(offered, card => SearchHost.Is(card.ID, pick));
            return index < 0 ? null : (byte)index;
        }

        /// <summary>
        /// Our discard while a card of ours on the field limits it (DiscardPickTag: Dark Grepher takes a GoodDiscard card when one
        /// is offered): only those picks.
        /// </summary>
        /// <summary>Cards Future Fusion never sends from our deck.</summary>
        public static bool FutureFusionBanned(int id) =>
            SearchHost.Is(id, MachinaGearframe) || SearchHost.Is(id, MachinaGearframePreErrata) || SearchHost.Is(id, MachinaForce);

        /// <summary>Our Future Fusion materials from the deck: never a banned card (FutureFusionBanned); finishing stays on offer.</summary>
        public static List<MoveOption> FutureFusionPicks(Prompt prompt, int hint, DynamicCard[] offered, List<MoveOption> picks)
        {
            if (prompt.Player != 0 || hint != (int)DHint.FMATERIAL || offered.Length == 0 ||
                !offered.All(card => card.CurrentCoordinates.Location == (byte)CardLocation.Deck))
                return picks;
            var allowed = picks.Where(option => !SearchActions.PickCardKeys(new[] { option.Key })
                .Any(key => FutureFusionBanned(SearchActions.KeyCardId(key)))).ToList();
            return allowed.Count > 0 ? allowed : picks; // the engine needs a legal answer
        }

        public static List<MoveOption> DiscardPicks(Prompt prompt, int hint, DynamicCard[] offered, List<MoveOption> picks, DuelHost? host)
        {
            if (prompt.Player != 0 || hint != (int)DHint.DISCARD || host == null)
                return picks;
            foreach (var monster in host.Summary(0).Monsters)
            {
                var tag = CardRuleRegistry.DiscardPickTagFor(monster.Code);
                if (tag == TagRules.Tag.None || !CardRuleRegistry.AnyCardWithTag(offered.Select(card => card.ID), tag))
                    continue;
                return picks.Where(option => CardRuleRegistry.AnyCardWithTag(new[] { SearchActions.KeyCardId(option.Key) }, tag)).ToList();
            }
            return picks;
        }

        /// <summary>
        /// Our picks for our own resolving effect: its card rule's allowed targets (AllowedTargets), its target priority
        /// (TargetPriority), and an attack boost on the monster battling now.
        /// </summary>
        public List<MoveOption> EffectPicks(Prompt prompt, SelectCardData select, List<MoveOption> picks, DuelHost? host, bool ourTurn)
        {
            if (prompt.Player != 0 || host?.CurrentSearchChain(0) is not { Player: 0, CardId: var currentId })
                return picks;
            var previous = host.PreviousSearchChain(0);
            var ownSide = host.Summary(0);
            var enemySide = host.Summary(1);
            var availableTargets = select.SelectableCards!.Select(card => card.ID).ToList();
            var ruleContext = new CardRuleRegistry.Context(ownSide.DeckCodes, ownSide.HandCodes, enemySide.Hand,
                ownSide.LifePoints, enemySide.LifePoints, false,
                ActiveChainPlayer: previous.Player, ActiveChainCardId: previous.CardId,
                ActiveChainTargetIds: previous.TargetCardIds,
                TargetedOpponentGraveCards: SearchHost.Is(currentId, DDCrow) ? TargetedEnemyGraveCards(host, 0) : Array.Empty<int>(),
                OwnGrave: ownSide.GraveCodes, OpponentGrave: enemySide.GraveCodes,
                OpponentMonsterIds: enemySide.Monsters.Select(monster => monster.Code).ToArray(),
                OpponentHand: enemySide.HandCodes,
                UnknownOpponentHandCards: enemySide.HandCodes.Any(code => SearchHost.Is(code, SearchView.InertCard)),
                IsOurTurn: ourTurn,
                OurFaceUpAttackers: ownSide.Monsters.Count(monster => monster.FaceUp && monster.AttackPosition),
                // Sirocco's lethal check, for its Bora target (CardRules SiroccoTargets).
                OwnMonsterIds: ownSide.Monsters.Select(monster => monster.Code).ToArray(),
                OwnFaceUpAttackers: ownSide.Monsters.Where(monster => monster.FaceUp && monster.AttackPosition).Select(monster => (monster.Code, monster.Attack)).ToList(),
                OpponentMonsters: enemySide.Monsters.Select(monster => (monster.Code, monster.Attack, monster.Defense, monster.FaceUp, monster.AttackPosition)).ToList(),
                OpponentSetSpellTraps: enemySide.SpellCodes.Count(s => !s.FaceUp),
                OpponentLikelySetDefense: _view.EnemyLikelySetDefense,
                HonestSuspected: _view.EnemyHonestSuspected);
            // Mystical Space Typhoon never targets our own cards, except our own Future Fusion in the Draw Phase.
            if (SearchHost.Is(currentId, MysticalSpaceTyphoon))
            {
                bool futureFusion = OwnFutureFusionInDrawPhase(host, ownSide);
                var theirsOrAllowed = picks.Where(pick => pick.Packet.Length > 1 && pick.Packet[1] < select.SelectableCards!.Length &&
                    select.SelectableCards![pick.Packet[1]] is var target &&
                    (target.CurrentCoordinates.Controller != 0 || futureFusion && SearchHost.Is(target.ID, FutureFusion))).ToList();
                // The engine needs a legal pick once it resolves: only when nothing else is left does an own card stay (the activation rule
                // keeps MST from being activated then).
                if (theirsOrAllowed.Count > 0)
                    picks = theirsOrAllowed;
            }
            var allowedTargets = CardRuleRegistry.AllowedTargets(currentId, ruleContext, availableTargets);
            // (Gladiator Beast tag-ins are no longer forced to one "preferred" card: the search weighs every tag-in. User, 2026-12-04.)
            if (CardRuleRegistry.RequiresGoodDiscardDeckSend(currentId) &&
                (DHint)select.SelectionHint == DHint.TOGRAVE &&
                select.SelectableCards!.All(card => card.CurrentCoordinates.Location == (byte)CardLocation.Deck))
            {
                var goodDiscards = allowedTargets.Where(CardRules.IsGoodDarkDiscard).ToArray();
                // The deck brain's pick among them (Machina Jinzo: Jinzo - Returner with a Jinzo in our graveyard, else Jinzo).
                if (Evaluator?.DeckSendPick is { } deckSendPick)
                    goodDiscards = deckSendPick(goodDiscards, ruleContext.OwnGrave ?? Array.Empty<int>());
                // Once the effect is resolving, the engine requires a legal selection.
                if (goodDiscards.Length > 0)
                    allowedTargets = goodDiscards;
            }
            if (!availableTargets.All(id => allowedTargets.Any(allowed => SearchHost.Is(id, allowed))))
                picks = picks.Where(option => allowedTargets.Any(id =>
                    SearchHost.Is(SearchActions.KeyCardId(option.Key), id))).ToList();
            if (select.Minimum == 1 && select.Maximum == 1 && picks.Count > 1 &&
                CardRuleRegistry.TargetPriorityFor(currentId) is { } priority)
            {
                bool summonWindow = host.IsSummonWindow(0, currentId);
                int Priority(MoveOption pick) => priority(summonWindow, (DHint)select.SelectionHint,
                    select.SelectableCards![pick.Packet[1]]);
                int best = picks.Max(Priority);
                picks = picks.Where(pick => Priority(pick) == best).ToList();
            }
            if (select.Minimum == 1 && select.Maximum == 1 &&
                (DHint)select.SelectionHint == DHint.FACEUP &&
                host.PendingChainEffects.LastOrDefault() is { Player: 0, Code: var boostId, Location: var source } &&
                CardRules.IsAttackBoost(boostId, source) && host.BattlingCards(0).Own is { } battler)
            {
                var battlingPicks = picks.Where(pick =>
                {
                    var target = select.SelectableCards![pick.Packet[1]].CurrentCoordinates;
                    return target is { Controller: 0, Location: (byte)CardLocation.MonsterZone } &&
                        target.Sequence == battler.CurrentCoordinates.Sequence;
                }).ToList();
                if (battlingPicks.Count > 0)
                    picks = battlingPicks;
            }
            return picks;
        }

        // ------------------------------------------------------------------ chain windows

        /// <summary>
        /// The chain answers the rules allow and force, from every answer on offer ("pass" and one per card):
        ///  - DoNotActivate (unless the game forces a chain);
        ///  - attack boosts: only the smallest set that wins the battle (or a doomed one);
        ///  - the deck treats our backrow as doomed in their End Phase (Treeborn's clear): our set cards go;
        ///  - ActivateAtFirstOpportunity / ActivateOnSummon (in its summon window): only those.
        /// </summary>
        public List<MoveOption> ChainOptions(Prompt prompt, SelectChainData chain, List<MoveOption> list, DuelHost? host, bool ourTurn)
        {
            var cards = chain.SelectableCards ?? Array.Empty<DynamicCard>();
            var ourSide = host?.Summary(0);
            var enemySide = host?.Summary(1);
            var activationContext = Situation(host, ourTurn, cards);
            var activeTargets = activationContext.TargetedOpponentGraveCards;
            bool inDamageStep = activationContext.InDamageStep;
            bool opponentIsAttacking = activationContext.OpponentIsAttacking;
            var battlers = prompt.Player == 0 && host != null ? host.BattlingCards(0) : default;
            bool deckConsidersBackrowDoomed = prompt.Player == 0 && BackrowDoomedByDeck(host);
            int IndexOf(MoveOption option) => BitConverter.ToInt32(option.Packet, 0);
            if (prompt.Player == 0 && !chain.Forced)
                list = list.Where(option => IndexOf(option) < 0 || MayActivate(cards[IndexOf(option)], activationContext, host)).ToList();
            // DeclineEffectOnSummon: not in the card's own summon window (Lyla offered right after her summon), as in EffectAnswer.
            if (prompt.Player == 0 && !chain.Forced && host != null)
                list = list.Where(option => IndexOf(option) < 0 ||
                    cards[IndexOf(option)].CurrentCoordinates.Location != (byte)CardLocation.MonsterZone ||
                    !host.IsSummonWindow(0, cards[IndexOf(option)].ID) ||
                    (CardRuleRegistry.TagsFor(cards[IndexOf(option)].ID, activationContext) & TagRules.Tag.DeclineEffectOnSummon) == 0).ToList();
            if (prompt.Player != 0)
                return list;
            if (!chain.Forced)
            {
                if (host != null && ourSide?.Monsters.Count == 0 &&
                    host.PendingChainEffects.Any(effect => effect.Player == 0 && SearchHost.Is(effect.Code, BattleFader)))
                {
                    list.RemoveAll(option => IndexOf(option) is var index && index >= 0 &&
                        SearchHost.Is(cards[index].ID, CompulsoryEvacuationDevice) && !IsDoomed(host, cards[index]));
                }
                var doomedDraw = list.FirstOrDefault(option => IndexOf(option) is var index && index >= 0 &&
                    (SearchHost.Is(cards[index].ID, JarOfGreed) || SearchHost.Is(cards[index].ID, LegacyOfYataGarasu)) &&
                    IsDoomed(host, cards[index]));
                if (doomedDraw != null)
                    return new() { doomedDraw with { MandatoryReason = "draw before removal" } };
                if (!ourTurn && host != null && battlers.Opponent is { } attacking)
                {
                    if (list.Count == 2 && opponentIsAttacking && !inDamageStep && host.IsDirectAttack && ourSide?.Monsters.Count == 0 &&
                        !host.PendingChainEffects.Any(effect => effect.Player == 0 &&
                            (SearchHost.Is(effect.Code, BattleFader) || SearchHost.Is(effect.Code, DimensionalPrison) ||
                             SearchHost.Is(effect.Code, CompulsoryEvacuationDevice) || SearchHost.Is(effect.Code, MirrorForce))))
                    {
                        var necro = list.FirstOrDefault(option => IndexOf(option) is var index && index >= 0 &&
                            SearchHost.Is(cards[index].ID, NecroGardna));
                        if (necro != null && RemainingAttackPower(host, attacking).Sum is var rest &&
                            rest < activationContext.OwnLifePoints && rest + attacking.Attack >= activationContext.OwnLifePoints)
                            return new() { necro with { MandatoryReason = "negate the direct attack to survive" } };
                    }
                }
                var boosts = list.Select(IndexOf)
                    .Where(index => index >= 0 && CardRules.IsAttackBoost(cards[index].ID, cards[index].CurrentCoordinates.Location)).ToHashSet();
                if (boosts.Count > 0)
                {
                    // The one attack-boost rule (CardRules.AllowedAttackBoosts), on the line's battle.
                    var allowed = host != null && battlers.Own is { } attacker
                        ? CardRules.AllowedAttackBoosts(boosts.Select(index => (index, cards[index].ID, (int)cards[index].CurrentCoordinates.Location)),
                            attacker, battlers.Opponent, host.IsDirectAttack, ourTurn, activationContext.OpponentLifePoints,
                            host.PendingChainEffects.Where(effect => effect.Player == 0)
                                .Sum(effect => CardRules.AttackBoost(effect.Code, effect.Location, attacker, battlers.Opponent)))
                        : new HashSet<int>();
                    list.RemoveAll(option =>
                    {
                        int index = IndexOf(option);
                        return boosts.Contains(index) && !allowed.Contains(index) && !IsDoomed(host, cards[index]);
                    });
                }
            }
            if (deckConsidersBackrowDoomed && !ourTurn && (DuelPhase?)host?.Phase == DuelPhase.End)
            {
                var clearing = list.Where(option => option.Key.StartsWith("chain:", StringComparison.Ordinal))
                    .Where(option =>
                    {
                        var card = cards[IndexOf(option)];
                        return card.CurrentCoordinates is { Controller: 0, Location: (byte)CardLocation.SpellZone } &&
                            (card.Position & ((byte)CardPosition.FaceUpAttack | (byte)CardPosition.FaceUpDefence)) == 0;
                    }).ToList();
                if (clearing.Count > 0)
                    return clearing.Select(option => option with { MandatoryReason = "clear for Treeborn" }).ToList();
            }
            var ruleContext = BaseContext(ourSide, host?.Summary(1), host?.LifePoints(0) ?? _view.LifePoints[0],
                    host?.LifePoints(1) ?? _view.LifePoints[1]) with
            {
                OwnHand = host?.Summary(0).HandCodes ?? _view.OwnHand,
                ActiveChainPlayer = activationContext.ActiveChainPlayer, ActiveChainCardId = activationContext.ActiveChainCardId,
                ActiveChainTargetIds = activationContext.ActiveChainTargetIds, TargetedOpponentGraveCards = activeTargets,
                OwnGrave = activationContext.OwnGrave, OpponentGrave = activationContext.OpponentGrave,
                OpponentMonsterIds = activationContext.OpponentMonsterIds, OpponentHand = activationContext.OpponentHand,
                UnknownOpponentHandCards = activationContext.UnknownOpponentHandCards,
                IsOurTurn = ourTurn, OurFaceUpAttackers = activationContext.OurFaceUpAttackers,
                CanWinThisTurn = activationContext.CanWinThisTurn,
                OwnMonsterIds = activationContext.OwnMonsterIds,
                BattleAhead = activationContext.BattleAhead,
                ShieldWarriorNeeded = activationContext.ShieldWarriorNeeded,
            };
            var mandatory = list.Where(option => option.Key.StartsWith("chain:", StringComparison.Ordinal) &&
                ((CardRuleRegistry.TagsFor(SearchActions.KeyCardId(option.Key), ruleContext) & TagRules.Tag.ActivateAtFirstOpportunity) != 0 ||
                 (CardRuleRegistry.TagsFor(SearchActions.KeyCardId(option.Key), ruleContext) & TagRules.Tag.ActivateOnSummon) != 0 &&
                 cards.Any(card =>
                     option.Key.Contains(SearchActions.CardKey(card), StringComparison.Ordinal) &&
                     card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone &&
                     host?.IsSummonWindow(0, card.ID) == true))).ToList();
            if (mandatory.Count > 0)
                return mandatory.Select(option => option with
                {
                    MandatoryReason = (CardRuleRegistry.TagsFor(SearchActions.KeyCardId(option.Key), ruleContext) &
                        TagRules.Tag.ActivateAtFirstOpportunity) != 0 ? "activate at the first opportunity" : "activate on summon"
                }).ToList();
            return list;
        }

        private static (int Sum, int Max) RemainingAttackPower(DuelHost host, DynamicCard attacker)
        {
            int sum = 0, max = 0;
            for (int zone = 0; zone < 5; zone++)
                if (zone != attacker.CurrentCoordinates.Sequence &&
                    host.CardAt(0, 1, (int)CardLocation.MonsterZone, zone) is { Attacked: false } card &&
                    (card.Position & (byte)CardPosition.FaceUpAttack) != 0)
                {
                    sum += card.Attack;
                    max = Math.Max(max, card.Attack);
                }
            return (sum, max);
        }

        /// <summary>A bigger attacker of theirs is still to come and taking every remaining attack doesn't lose: Gorz now is early
        /// (a cost, LineRules.GorzTooEarlyCost, not a ban: user, 2026-12-02).</summary>
        internal static bool GorzWaits(DuelHost host, DynamicCard attacker)
        {
            var remaining = RemainingAttackPower(host, attacker);
            return remaining.Max > attacker.Attack && remaining.Sum < host.LifePoints(0) &&
                !DeckBotBrain.HandDiscardOnHitText.IsMatch(SearchHost.Cards.Get(attacker.ID)?.Text ?? "");
        }

        // ------------------------------------------------------------------ yes / no and options

        /// <summary>
        /// Our "use this effect?" answer when the tags decide it: DoNotActivate or DeclineEffectOnSummon (in its summon window): no;
        /// ActivateAtFirstOpportunity, or ActivateOnSummon on the field in its summon window: yes. Null: a free choice.
        /// </summary>
        public MoveOption? EffectAnswer(Prompt prompt, SelectEffectYnData effect, DuelHost? host)
        {
            if (prompt.Player != 0)
                return null;
            var ownSide = host?.Summary(0);
            var enemySide = host?.Summary(1);
            var effectContext = BaseContext(ownSide, enemySide, host?.LifePoints(0) ?? _view.LifePoints[0],
                    host?.LifePoints(1) ?? _view.LifePoints[1]) with
            {
                CanWinThisTurn = host != null && CanWinThisTurn(host),
                OwnMonsterIds = ownSide?.Monsters.Select(monster => monster.Code).ToArray(),
            };
            var effectTags = CardRuleRegistry.TagsFor(effect.EffectCard.ID, effectContext);
            if (!MayActivate(effect.EffectCard, Situation(host, host?.TurnPlayer != 1, new[] { effect.EffectCard }), host))
                return new("no", "decline the effect", new byte[] { 0 }, "do not activate");
            if ((effectTags & TagRules.Tag.DeclineEffectOnSummon) != 0 && host?.IsSummonWindow(0, effect.EffectCard.ID) == true)
                return new("no", "decline the effect", new byte[] { 0 }, "decline the effect on summon");
            if ((effectTags & TagRules.Tag.ActivateAtFirstOpportunity) != 0)
                return new("yes", $"activate {OmegaBotWrapper.Logging.CardNames.Get(effect.EffectCard.ID)}",
                    new byte[] { 1 }, "activate at the first opportunity");
            if ((effectTags & TagRules.Tag.ActivateOnSummon) != 0 &&
                effect.EffectCard.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone &&
                host?.IsSummonWindow(0, effect.EffectCard.ID) == true)
                return new("yes", $"activate {OmegaBotWrapper.Logging.CardNames.Get(effect.EffectCard.ID)}",
                    new byte[] { 1 }, "activate on summon");
            return null;
        }

        /// <summary>Our option pick for our own resolving effect when its card rule decides it (SelectOptionIndex), or null.</summary>
        public static int? OptionIndex(Prompt prompt, SelectOptionData option, DuelHost? host)
        {
            if (prompt.Player != 0 || host?.CurrentSearchChain(0) is not { Player: 0, CardId: var effectCardId })
                return null;
            var ownSide = host.Summary(0);
            var enemySide = host.Summary(1);
            var optionContext = new CardRuleRegistry.Context(ownSide.DeckCodes, ownSide.HandCodes,
                enemySide.Hand, ownSide.LifePoints, enemySide.LifePoints, false);
            return CardRuleRegistry.OptionIndexFor(effectCardId, optionContext, option.Options?.Length ?? 0) is int index &&
                   index >= 0 && index < (option.Options?.Length ?? 0) ? index : null;
        }
    }
}
