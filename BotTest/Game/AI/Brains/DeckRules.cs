namespace BotTest.Game.AI.Brains
{
    /// <summary> DeckRules rules, by name (generated from the Rule(...) gates in the code). Each gate fires with
    /// the probability tuning gives it (FireChance, default 1: as written). See RuleGates and DuelSim's evolve. Every
    /// constant declares its kind (IRuleKind): [BreakCost(w)] for a rule that forbids a move, [FollowBonus(w)] for one
    /// that wants a move, [HardRule] for one the search filters. A weight is what the search charges through the rule's
    /// holds (DeckBotBrain.Hold); a rule that registers no hold has weight 0, written as 0.
    /// </summary>
    [RuleSet(typeof(DeckBotBrain))]
    public static class DeckRules
    {
        [BrainPick]
        public const string AttackRememberedFaceDown = "deck.attack-remembered-face-down";
        [BrainPick]
        public const string BottomlessOverTorrential = "deck.bottomless-over-torrential";
        [BrainPick]
        public const string BottomlessTrapHole = "deck.bottomless-trap-hole";
        [BrainPick]
        public const string ChainBait = "deck.chain-bait";
        /// <summary>Burial from a Different Dimension isn't set while none of our monsters are banished: nothing to
        /// return, so it's neither a play nor bait. With banished monsters: bait while they're not needed yet,
        /// activated when they are.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string NoEmptyBurialSet = "deck.no-empty-burial-set";
        /// <summary>Torrential suspected and more than one monster we could summon: the less important one goes
        /// first when it puts on pressure (it can attack this turn), the more important one waits; if they
        /// Torrential it, the better one comes anyway, if not, it isn't needed yet.</summary>
        [TrapFear]
        [BreakCost(HoldCosts.Light)] // not very important for now
        public const string TestForTorrential = "deck.test-for-torrential";
        /// <summary>A card that only changes ATK/DEF (Skill Successor, Rush Recklessly...) waits for the damage
        /// step, unless doomed.</summary>
        [BreakCost(HoldCosts.Strong)]
        public const string StatBoostInDamageStep = "deck.stat-boost-in-damage-step";
        /// <summary>Waboku in our own turn only when the brain chose it: a Gladiator Beast kept alive attacking
        /// into something bigger so it can tag out (and deal with it after), or a doomed Waboku.</summary>
        [BreakCost(HoldCosts.Strong)]
        public const string WabokuOwnTurn = "deck.waboku-own-turn";
        /// <summary>Our spell/trap removal (MST, Dust Tornado, Heavy Storm) only in our Main Phase 1 before a
        /// summon or an attack, to clear the way for our monsters; not when doomed or at a face-up card of theirs
        /// that matters.</summary>
        [BreakCost(HoldCosts.Strong)]
        public const string BackrowRemovalProtects = "deck.backrow-removal-protects";
        /// <summary>Our spell/trap removal is used before other monster summons (MainPhase/Rules/RemovalBeforeSummon.cs).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string RemovalBeforeSummon = "deck.removal-before-summon";
        /// <summary>Their spell/trap is set: our big monster comes out before Plaguespreader (MainPhase/Rules/BigSummonBeforePlague.cs).</summary>
        // (Strong: after the big monster is out, the same Plaguespreader summon pays deck.hold-spend, which would cancel a standard cost.)
        [BreakCost(HoldCosts.Strong)]
        public const string BigSummonBeforePlague = "deck.big-summon-before-plague";
        /// <summary>XX-Saber Gottoms doesn't tribute itself for a random discard (MainPhase/Rules/GottomsKeepsItself.cs).</summary>
        [BreakCost(HoldCosts.Strong)]
        public const string GottomsKeepsItself = "deck.gottoms-keeps-itself";
        [BrainPick]
        public const string ChargeOfTheLightBrigade = "deck.charge-of-the-light-brigade";
        [BreakCost(HoldCosts.Standard)]
        public const string CheapIntoFaceDown = "deck.cheap-into-face-down";
        [BrainPick]
        public const string CheapestIntoBouncer = "deck.cheapest-into-bouncer";
        [BrainPick]
        public const string ChimeratechSafetyFuse = "deck.chimeratech-safety-fuse";
        [BrainPick]
        public const string CompulsorySavesOwn = "deck.compulsory-saves-own";
        /// <summary>On their turn, Compulsory Evacuation Device prefers to wait for the attack, unless doomed: a
        /// small hold, there are lots of reasons to use it early. Held in the earlier windows
        /// (CompulsoryWaitsForAttack.cs).</summary>
        [BreakCost(HoldCosts.Light)]
        public const string CompulsoryOnAttack = "deck.compulsory-on-attack";
        /// <summary>Bouncing a monster of theirs that Special Summons itself from the hand (Fortress, Faultroll)
        /// outside an attack: a large hold. Selection/Rules/BounceSelfSummoner.cs.</summary>
        [BreakCost(HoldCosts.Strong)]
        public const string BounceSelfSummoner = "deck.bounce-self-summoner";
        [BrainPick]
        public const string CrashForBattlePayoff = "deck.crash-for-battle-payoff";
        /// <summary>A free kill on a monster that doesn't replace itself before one on a recruiter (XX-Saber
        /// Emmersblade): damage and a cleared monster over a kill that gets them a monster from the deck.</summary>
        [BreakCost(HoldCosts.Light)] // user, 2026-11-25: 0.75
        public const string KillBeforeRecruiter = "deck.kill-before-recruiter";
        /// <summary>Attacking a monster whose destruction rewards them (recruit, draw) with no plain kill on offer:
        /// discouraged, not prevented. Battle/Rules/KillBeforeRecruiter.cs.</summary>
        [BreakCost(0.1)] // barely there, so the bot never skips an attack over it; a lever for tuning later
        public const string AttackIntoBattleReward = "deck.attack-into-battle-reward";
        [BrainPick]
        public const string CrashTrades = "deck.crash-trades";
        [BrainPick]
        public const string DDCrowChain = "deck.dd-crow-chain";
        /// <summary>Our face-up Stardust Dragon negates their destruction effect. Chains/Rules/OurStardustNegates.cs.</summary>
        [BrainPick]
        public const string StardustNegates = "deck.stardust-negates";
        /// <summary>Mist Wurm's targets: their best cards, or their monsters and backrow for game. Staples/MistWurm.cs.</summary>
        [BrainPick]
        public const string MistWurmTargets = "deck.mist-wurm-targets";
        /// <summary>Banishing from their graveyard without a planned target: a card with a graveyard effect first,
        /// then a Fairy, then other monsters.</summary>
        [FollowBonus(HoldCosts.Light)]
        public const string GraveBanishTarget = "deck.grave-banish-target";
        /// <summary>Reviving our own monster whose effect works from the graveyard (Call of the Haunted on Shield
        /// Warrior).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string NoReviveGraveEffect = "deck.no-revive-grave-effect";
        /// <summary>Goyo Guardian (any monster that takes what it destroys by battle) into a battle recruiter,
        /// unless it takes a turn off our clock.</summary>
        [BreakCost(HoldCosts.Strong)] // "this should only be done very rarely"
        public const string NoStealRecruiter = "deck.no-steal-recruiter";
        /// <summary>A monster whose effect works from the hand (Battle Fader, Honest, Kalut) isn't set.</summary>
        [BreakCost(HoldCosts.Critical)]
        public const string NoHandTrapSet = "deck.no-hand-trap-set";
        /// <summary>On their turn, a monster we summon goes to defence when one of their attackers can still beat it.</summary>
        [BrainPick]
        public const string DefenceOnTheirTurn = "deck.defence-on-their-turn";
        [BrainPick]
        public const string DimensionalPrison = "deck.dimensional-prison";
        [BrainPick]
        public const string DrawForGorz = "deck.draw-for-gorz";
        [BrainPick]
        public const string DrawWhenNoPlay = "deck.draw-when-no-play";
        [BrainPick]
        public const string ExpendableAttacksOpenField = "deck.expendable-attacks-open-field";
        [BrainPick]
        public const string FlipBeforeSummon = "deck.flip-before-summon";
        [BrainPick]
        public const string FlipForThreat = "deck.flip-for-threat";
        [BrainPick]
        public const string GorzChain = "deck.gorz-chain";
        [BrainPick]
        public const string GorzWaitsForBiggest = "deck.gorz-waits-for-biggest";
        [BreakCost(HoldCosts.Standard)]
        public const string HeavyStorm = "deck.heavy-storm";
        /// <summary>Heavy Storm isn't used to push a big play past one set card when our set Solemn Judgment already can.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string StormNotWithSolemn = "deck.storm-not-with-solemn";
        /// <summary>Attack into a bigger monster when Shield Warrior / Waboku keeps ours alive and battling pays (a tag-out).</summary>
        [BrainPick]
        public const string ProtectedAttack = "deck.protected-attack";
        /// <summary>Shield Warrior from the graveyard / Waboku when our battling monster would die (either turn), Waboku against lethal damage.</summary>
        [BrainPick]
        public const string BattleProtection = "deck.battle-protection";
        [BreakCost(HoldCosts.Standard)]
        public const string AllureOfDarkness = "deck.allure-of-darkness";
        /// <summary>Low on cards with nothing set: spend for a bigger body that their next turn likely can't run over.</summary>
        [BrainPick]
        public const string SpendForSurvivability = "deck.spend-for-survivability";
        /// <summary>Return from the Different Dimension on our turn when the returned monsters make lethal.</summary>
        [BrainPick]
        public const string ReturnDimensionLethal = "deck.return-dimension-lethal";
        /// <summary>Return from the Different Dimension in their Battle Phase, as a last resort: its monsters block a lethal attack.</summary>
        [BrainPick]
        public const string ReturnDimensionBlockLethal = "deck.return-dimension-block-lethal";
        /// <summary>A single-target answer waits for a more dangerous attacker still to come (StapleChains.cs): using it on this one costs
        /// a line this much.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string HoldForBiggerAttacker = "deck.hold-for-bigger-attacker";
        [BrainPick]
        public const string HoldForGorz = "deck.hold-for-gorz";
        [ResourceHold]
        [BrainPick]
        public const string HoldForThreatOrWin = "deck.hold-for-threat-or-win";
        [TrapFear]
        [BreakCost(HoldCosts.Standard)]
        public const string HoldSetForStorm = "deck.hold-set-for-storm";
        [TrapFear]
        [BreakCost(HoldCosts.Standard)]
        public const string HoldSetsForStorm = "deck.hold-sets-for-storm";
        [BrainPick]
        public const string HoldSynchroIntoBouncer = "deck.hold-synchro-into-bouncer";
        [TrapFear]
        [BrainPick]
        public const string HoldWhenAlreadyLethal = "deck.hold-when-already-lethal";
        [BreakCost(HoldCosts.Standard)]
        public const string KeepGorzLive = "deck.keep-gorz-live";
        /// <summary>An attack the brain committed to (a lethal push, a monster summoned to battle): leaving the
        /// Battle Phase instead breaks the plan.</summary>
        [FollowBonus(HoldCosts.Strong)]
        public const string KeepCommittedAttack = "deck.keep-committed-attack";        /// <summary>No valuable attacker into a face-down that likely banishes / bounces what battles it (D.D. Warrior Lady).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string AvoidBattleRemoval = "deck.avoid-battle-removal";
        /// <summary>Lyla attacks first and uses her effect in Main Phase 2 when their spells/traps can't stop her attack.</summary>
        [BreakCost(0)]
        public const string LylaAfterBattle = "deck.lyla-after-battle";
        /// <summary>A defence-position monster switches to attack when our attackers already up clear their monsters and its
        /// direct hit matters.</summary>
        [BrainPick]
        public const string RepositionForDirectHit = "deck.reposition-for-direct-hit";
        /// <summary>The Normal Summon isn't left unused at the end of the turn: the cheapest monster to commit is set.</summary>
        [BrainPick]
        public const string UseNormalSummon = "deck.use-normal-summon";
        /// <summary>Over the hand limit before the End Phase: set spells/traps (traps first), then the deck's last resort.</summary>
        [BrainPick]
        public const string AvoidHandLimitDiscard = "deck.avoid-hand-limit-discard";
        /// <summary>No set spell/trap that can't respond into their face-up attack-position Lyla (her effect takes it).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string NoSetIntoLyla = "deck.no-set-into-lyla";
        /// <summary>A monster summoned on our turn goes in defence when, in attack position, their bigger monster's hit on it would be lethal.</summary>
        [BrainPick]
        public const string DefenceWhenHitIsLethal = "deck.defence-when-hit-is-lethal";
        [BrainPick]
        public const string LylaDestroy = "deck.lyla-destroy";
        [BrainPick]
        public const string MirrorForceMulti = "deck.mirror-force-multi";
        [BrainPick]
        public const string MirrorForceSingle = "deck.mirror-force-single";
        [BrainPick]
        public const string MoleLock = "deck.mole-lock";
        [BrainPick]
        public const string MstForBigPlay = "deck.mst-for-big-play";
        [BrainPick]
        public const string MstIntoContinuous = "deck.mst-into-continuous";
        [BreakCost(HoldCosts.Standard)]
        public const string NoChimeratechExposure = "deck.no-chimeratech-exposure";
        [TrapFear]
        [BrainPick]
        public const string NoChipIntoBackrow = "deck.no-chip-into-backrow";
        [BreakCost(HoldCosts.Standard)]
        public const string NoDestroyIntoNegator = "deck.no-destroy-into-negator";
        [BreakCost(HoldCosts.Standard)]
        public const string NoRedundantSets = "deck.no-redundant-sets";
        [BreakCost(HoldCosts.Standard)]
        public const string NoRykoIntoFaceDown = "deck.no-ryko-into-face-down";
        [BreakCost(HoldCosts.Standard)]
        public const string NoSetIntoBouncer = "deck.no-set-into-bouncer";
        [BreakCost(HoldCosts.Standard)]
        public const string NoSetIntoStealer = "deck.no-set-into-stealer";
        [BrainPick]
        public const string NoTrapIntoNegator = "deck.no-trap-into-negator";
        [BrainPick]
        public const string OnSummonIntoBouncer = "deck.on-summon-into-bouncer";
        /// <summary>An attack already answered by a card in the chain: a second card for it costs a line this much (the search pays it, 2026-12-14).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string OneAnswerPerAttack = "deck.one-answer-per-attack";
        [BrainPick]
        public const string OneAnswerPerSummon = "deck.one-answer-per-summon";
        [BrainPick]
        public const string OneHitLethalFirst = "deck.one-hit-lethal-first";
        [BrainPick]
        public const string PushForClock = "deck.push-for-clock";
        [BrainPick]
        public const string ReinforcementOfTheArmy = "deck.reinforcement-of-the-army";
        [BrainPick]
        public const string RepositionToAttack = "deck.reposition-to-attack";
        [BrainPick]
        public const string RepositionToDefence = "deck.reposition-to-defence";
        [BrainPick] // user, 2026-11-30: "maybe increase its value very slightly. 1.7?" (was 1.7: no hold uses it)
        public const string RykoForBigPlay = "deck.ryko-for-big-play";
        [BrainPick]
        public const string SafeSummon = "deck.safe-summon";
        [BrainPick]
        public const string SaveMoleForBetterAnswer = "deck.save-mole-for-better-answer";
        [BrainPick]
        public const string SetRyko = "deck.set-ryko";
        [BrainPick]
        public const string SetRykoFirstTurn = "deck.set-ryko-first-turn";
        [BrainPick]
        public const string SetTraps = "deck.set-traps";
        [BreakCost(HoldCosts.Standard)]
        public const string SetsAfterBattle = "deck.sets-after-battle";
        [BrainPick]
        public const string SkipEmptyBattlePhase = "deck.skip-empty-battle-phase";
        [BrainPick]
        public const string SkipUnworthyAttacks = "deck.skip-unworthy-attacks";
        [BrainPick]
        public const string SolemnJudgment = "deck.solemn-judgment";
        [BrainPick]
        public const string SolemnWaitsForGorz = "deck.solemn-waits-for-gorz";
        [BrainPick]
        public const string SpareRemovalTrap = "deck.spare-removal-trap";
        [BrainPick]
        public const string SpendForBlockerWhenLow = "deck.spend-for-blocker-when-low";
        [BrainPick]
        public const string SpendForEffectAnswer = "deck.spend-for-effect-answer";
        /// <summary>A synchro (or other spend) whose field materials do nothing where they are, and which runs over what nothing ready can: made, not held.</summary>
        [BrainPick]
        public const string IdleMaterialsSynchro = "deck.idle-materials-synchro";
        /// <summary>Normal Summon a monster that destroys a face-up defence-position effect monster of theirs in battle this turn (Lyla at 200 DEF), even if it doesn't beat their best attacker.</summary>
        [BrainPick]
        public const string SummonToKill = "deck.summon-to-kill";
        /// <summary>A set card of ours about to be removed by their effect is activated if it helps, including Torrential when the wipe is favorable.</summary>
        [BrainPick]
        public const string DoomedCardUsed = "deck.doomed-card-used";
        /// <summary>Passing on a free card of ours about to be removed (the brain chained it, ChainBait.cs): a line that does loses the card,
        /// which the search counts free, so it pays the card's worth: one card (1.0). The search's lines had Waboku wasted to their Mystical
        /// Space Typhoon (2026-12-14, Gladiator Control decision 11).</summary>
        [BreakCost(1.0)]
        public const string PassOnDoomedCard = "deck.pass-on-doomed-card";
        [BrainPick]
        public const string BrionacBounce = "deck.brionac-bounce";
        [BrainPick]
        public const string FieldTunerSynchro = "deck.field-tuner-synchro";
        /// <summary>Plaguespreader Zombie is Normal Summoned only for a synchro straight after (a routine); otherwise it's set.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string PlagueSummonForSynchro = "deck.plague-summon-for-synchro";
        /// <summary>Lyla (Normal Summon + effect) clears a spell/trap before a synchro play, like MST.</summary>
        [BrainPick]
        public const string LylaClearsTheWay = "deck.lyla-clears-the-way";
        [BrainPick]
        public const string SpendForLethal = "deck.spend-for-lethal";
        [BrainPick]
        public const string SpendRemovalOnBouncer = "deck.spend-removal-on-bouncer";
        [BrainPick]
        public const string SpendToAnswerThreat = "deck.spend-to-answer-threat";
        [BrainPick]
        public const string SpendWhenRacing = "deck.spend-when-racing";
        [BrainPick]
        public const string SpendWhenRefunded = "deck.spend-when-refunded";
        [BrainPick]
        public const string StrongestIntoFaceDown = "deck.strongest-into-face-down";
        [TrapFear]
        [BrainPick]
        public const string SummonInDefenceUnderMirror = "deck.summon-in-defence-under-mirror";
        [BrainPick]
        public const string SummonLyla = "deck.summon-lyla";
        [BrainPick]
        public const string SummonTrooper = "deck.summon-trooper";
        [BrainPick]
        public const string TorrentialTribute = "deck.torrential-tribute";
        [BrainPick]
        public const string TrapDustshoot = "deck.trap-dustshoot";
        /// <summary>Trap Dustshoot is set when their hand has 3+ cards: ending the turn with it in hand is
        /// held.</summary>
        [FollowBonus(HoldCosts.Strong)]
        public const string SetTrapDustshoot = "deck.set-trap-dustshoot";
        [BrainPick]
        public const string TrooperDeckGuard = "deck.trooper-deck-guard";
        [BrainPick]
        public const string TrooperDefenceWhenThin = "deck.trooper-defence-when-thin";
        [BrainPick]
        public const string TrooperIntoFaceDown = "deck.trooper-into-face-down";
        [BrainPick]
        public const string TrooperMill = "deck.trooper-mill";
        [BrainPick]
        public const string UpstartGoblin = "deck.upstart-goblin";
        [BrainPick]
        public const string ValueSet = "deck.value-set";
        [BrainPick]
        public const string WeakDontAttackDirectly = "deck.weak-dont-attack-directly";
        /// <summary>A spend (synchro, Vayu, Plaguespreader, a special summon from hand) the spend rules found no reason for: held.</summary>
        [ResourceHold]
        [BreakCost(HoldCosts.Standard)]
        public const string HoldSpend = "deck.hold-spend";
        /// <summary>No blockers: a monster summoned or set only because it can't beat anything (never for survival).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string NoBlockers = "deck.no-blockers";
        /// <summary>No attack when no attack gains anything (no kill, no safe damage, no payoff).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string NoAttackWithoutGain = "deck.no-attack-without-gain";
        /// <summary>A hard rule (user, 2026-12-01): once the opponent activated Waboku this turn, no more attacks (their
        /// monsters survive, no damage, and their battling Gladiator Beast gets a tag-out). Filtered out of the search too
        /// (SearchMoveRules.WabokuStopsAttacks). Off (0) for the Gladiator Beast brain.</summary>
        [HardRule]
        public const string NoAttackAfterWaboku = "deck.no-attack-after-waboku";
        /// <summary>A free extra body the attack doesn't need waits while they have unknown set cards.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string SpareBodyWaits = "deck.spare-body-waits";
        /// <summary>Spare attackers go to defence before battle against a likely Mirror Force.</summary>
        [TrapFear]
        [BrainPick]
        public const string ShelterSparesFromMirror = "deck.shelter-spares-from-mirror";
        /// <summary>Only the answers we expect to need next turn are set.</summary>
        [BrainPick]
        public const string OnlyNeededAnswers = "deck.only-needed-answers";
        /// <summary>At low LP a monster isn't left (or summoned) in attack position where their attacker kills us
        /// through it.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string LowLpNoExposure = "deck.low-lp-no-exposure";
        /// <summary>Last resort: a blocker is set when it (with our other answers) stops their lethal next
        /// turn.</summary>
        [BrainPick]
        public const string LastResortBlocker = "deck.last-resort-blocker";
        /// <summary>Brain Control as a staple: take their monster for a kill, a tribute / synchro, or
        /// lethal.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string BrainControl = "deck.brain-control";
        /// <summary>Smashing Ground on a monster we can't attack over.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string SmashingGround = "deck.smashing-ground";
        /// <summary>A monster that destroys one of theirs in battle this turn is summoned.</summary>
        [BrainPick]
        public const string SummonToTrade = "deck.summon-to-trade";
        /// <summary>A monster whose summon effect is worth a card is summoned for it.</summary>
        [BrainPick]
        public const string SummonForEffect = "deck.summon-for-effect";
        /// <summary>Damage on an empty field two turns running: develop the best monster.</summary>
        [BrainPick]
        public const string DevelopWhenBleeding = "deck.develop-when-bleeding";
        /// <summary>Upstart Goblin waits while their LP are within this turn's reach.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string UpstartWaitsForLethal = "deck.upstart-waits-for-lethal";
        /// <summary>Gamble draws (Allure without a DARK, Upstart, Jar) when we lose next turn anyway.</summary>
        [BrainPick]
        public const string GambleWhenLosing = "deck.gamble-when-losing";
        /// <summary>A tribute summon off an expendable monster.</summary>
        [BrainPick]
        public const string TributeExpendable = "deck.tribute-expendable";
        /// <summary>Set MST fired at a fresh set card before a key monster attacks.</summary>
        [BrainPick]
        public const string MstBeforeKeyAttack = "deck.mst-before-key-attack";
        /// <summary>A synchro made in Main Phase 1 when it hits harder than its materials.</summary>
        [BrainPick]
        public const string SynchroBeforeBattle = "deck.synchro-before-battle";
        /// <summary>A non-expendable summon into a likely Ryko waits for next turn.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string RykoHoldsBigSummon = "deck.ryko-holds-big-summon";
        /// <summary>D.D. Crow banishes a DARK first when exactly 3 would let their DAD out.</summary>
        [BrainPick]
        public const string CrowStopsDad = "deck.crow-stops-dad";
        /// <summary>Dark Armed Dragon: trim the graveyard to exactly 3 DARKs (shared staple).</summary>
        [BrainPick]
        public const string DadTrim = "deck.dad-trim";
        /// <summary>Dark Armed Dragon's effect when it's worth a DARK.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string DadEffect = "deck.dad-effect";
        /// <summary>DAD's effect held when only graveyard play pieces are left to banish.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string HoldDadEffectForPieces = "deck.hold-dad-effect-for-pieces";
        /// <summary>D.D. Crow banishes a self-reviving monster (Fortress) when we have no set answer to
        /// it.</summary>
        [BrainPick]
        public const string CrowStopsReviver = "deck.crow-stops-reviver";
        /// <summary>A search line Special Summoning Dark Grepher from the hand by its own discard pays this (a bad trade: hardly ever
        /// played; user, 2026-12-01). A suggestion (DeckBotBrain.PlanSuggestions).</summary>
        [BreakCost(2)]
        public const string GrepherSpecialSummonBadTrade = "deck.grepher-special-summon-bad-trade";
    }
}
