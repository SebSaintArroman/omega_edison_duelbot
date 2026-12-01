using BotTest.Game.AI.Brains;

namespace BotTest.Game.AI.Bots.MasterDuel.Blackwing
{
    /// <summary>
    /// BlackwingRules rules, by name (generated from the Rule(...) gates in the code). Each gate fires with the probability tuning
    /// gives it (default 1: as written). See RuleGates and DuelSim's evolve.
    /// </summary>
    [RuleSet(typeof(BlackwingBotBrain))]
    public static class BlackwingRules
    {
        // The Blackwing deck's own plays (the end of BlackwingBotBrain.cs).
        [BrainPick]
        public const string AggroSummon = "blackwing.aggro-summon";
        /// <summary>Gale is mostly removal: no free-body summon when they have no face-up monster to shrink.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string GaleIsRemoval = "blackwing.gale-is-removal";
        [BrainPick]
        public const string BlackWhirlwind = "blackwing.black-whirlwind";
        /// <summary>Blizzard's revive on its Normal Summon: always (also when it shares a chain prompt with Black Whirlwind).</summary>
        [BrainPick]
        public const string BlizzardRevive = "blackwing.blizzard-revive";
        /// <summary>Set only one Icarus Attack at a time.</summary>
        [BrainPick]
        public const string IcarusOneSet = "blackwing.icarus-one-set";
        /// <summary>Hold Icarus Attack in our Main Phase 2. Search can pay the hold cost when firing it now is worthwhile.</summary>
        [BreakCost(HoldCosts.Strong)] // user, 2026-11-25: "make mp2 icarus a heavy hold"
        public const string IcarusWaitsForTheirTurn = "blackwing.icarus-waits-for-their-turn";
        [BrainPick]
        public const string FreeBody = "blackwing.free-body";
        [BrainPick]
        public const string GaleHalve = "blackwing.gale-halve";
        /// <summary>BlackwingHybrid: Armageddon Knight / Dark Grepher's graveyard setup before a plain Blackwing beater.</summary>
        [BrainPick]
        public const string HybridSetupFirst = "blackwing.hybrid-setup-first";
        [BrainPick]
        public const string IcarusEndPhase = "blackwing.icarus-end-phase";
        [BrainPick]
        public const string IcarusFreeTribute = "blackwing.icarus-free-tribute";
        [BrainPick]
        public const string IcarusPush = "blackwing.icarus-push";
        [BrainPick]
        public const string KalutBoost = "blackwing.kalut-boost";
        [BrainPick]
        public const string SiroccoBoost = "blackwing.sirocco-boost";
        /// <summary>Sirocco's boost with nothing to gain: it's the only Blackwing, or their field has no monster
        /// and the boost isn't a one-attack lethal.</summary>
        [BreakCost(HoldCosts.Strong)]
        public const string SiroccoBoostPointless = "blackwing.sirocco-boost-pointless";
        /// <summary>Sirocco's boost with Honest suspected in their hand and a LIGHT (or face-down) monster of
        /// theirs out.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string SiroccoBoostIntoHonest = "blackwing.sirocco-boost-into-honest";
        /// <summary>Black Whirlwind stays in hand until a Blackwing Normal Summon follows. Also: Whirlwind
        /// activated this turn with the Normal Summon still to come holds every other move before the summon, so a
        /// line pays this cost once per move between them.</summary>
        [FollowBonus(HoldCosts.Standard)]
        public const string WhirlwindWaitsForSummon = "blackwing.whirlwind-waits-for-summon";
        /// <summary>A Blackwing Normal Summoned with Black Whirlwind in hand, also with one face-up (two search
        /// twice): its search is lost.</summary>
        [BreakCost(2)]
        public const string SummonWithWhirlwindInHand = "blackwing.summon-with-whirlwind-in-hand";
        /// <summary>Ending the turn without a Normal Summon while Black Whirlwind is in hand or face-up.</summary>
        [FollowBonus(2)]
        public const string NoSummonWithWhirlwindInHand = "blackwing.no-summon-with-whirlwind-in-hand";
        /// <summary>Bora's free summon only when its attack adds a kill or a direct hit worth making this turn.</summary>
        [BreakCost(0)]
        public const string BodyNeedsPurpose = "blackwing.body-needs-purpose";
        /// <summary>With the Normal Summon still to come, a Blackwing is summoned before Sirocco's boost (it joins the total; after the boost it couldn't attack).</summary>
        [BrainPick]
        public const string SummonBeforeSiroccoBoost = "blackwing.summon-before-sirocco-boost";
        [BreakCost(HoldCosts.Strong)]
        public const string SaveBrainControlForSirocco = "blackwing.save-brain-control-for-sirocco";

        [FollowBonus(HoldCosts.Strong)]
        public const string DevelopShuraBeforeSetting = "blackwing.develop-shura-before-setting";

        [BrainPick]
        public const string SiroccoFree = "blackwing.sirocco-free";
        [BrainPick]
        public const string ArmedWingSteppingStone = "blackwing.armed-wing-stepping-stone";
        [BrainPick]
        public const string BlackRoseWipe = "blackwing.black-rose-wipe";
        [BrainPick]
        public const string ChaosEffect = "blackwing.chaos-effect";
        [BreakCost(HoldCosts.Standard)]
        public const string ChaosSummon = "blackwing.chaos-summon";
        [BreakCost(HoldCosts.Standard)]
        public const string ComboLethal = "blackwing.combo-lethal";
        [BrainPick]
        public const string DadEffect = "blackwing.dad-effect";
        [BrainPick]
        public const string DadSummon = "blackwing.dad-summon";
        [BrainPick]
        public const string EffectSynchro = "blackwing.effect-synchro";
        [BrainPick]
        public const string ExtraDeckSynchro = "blackwing.extra-deck-synchro";
        [BrainPick]
        public const string GrepherEffect = "blackwing.grepher-effect";
        [BrainPick]
        public const string GrepherSpecialForLethal = "blackwing.grepher-special-for-lethal";
        [BreakCost(HoldCosts.Standard)]
        public const string HoldAscendant = "blackwing.hold-ascendant";
        [BrainPick]
        public const string HoldGrepherForDad = "blackwing.hold-grepher-for-dad";
        [BrainPick]
        public const string HoldKnightForDad = "blackwing.hold-knight-for-dad";
        [BrainPick]
        public const string NecroForLastMoment = "blackwing.necro-for-last-moment";
        [BrainPick]
        public const string NecroGardna = "blackwing.necro-gardna";
        [BrainPick]
        public const string NecroNotOnOwnMonster = "blackwing.necro-not-on-own-monster";
        [BrainPick]
        public const string NecroProtectsOnlyClock = "blackwing.necro-protects-only-clock";
        [BrainPick]
        public const string PlagueSynchro = "blackwing.plague-synchro";
        [BrainPick]
        public const string RecursionForVayu = "blackwing.recursion-for-vayu";
        [BrainPick]
        public const string SummonArmageddon = "blackwing.summon-armageddon";
        /// <summary>No face-up small-Blackwing summon that can't hit anything and starts no play; no Blackwing sets.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string NoPointlessSummon = "blackwing.no-pointless-summon";
        /// <summary>Blizzard is Normal Summoned only with a Level 4 or lower Blackwing in the graveyard to revive.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string BlizzardNeedsTarget = "blackwing.blizzard-needs-target";
        /// <summary>Kalut stays in hand (+1400 in battle) unless summoning it makes a synchro or lethal.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string KalutStaysInHand = "blackwing.kalut-stays-in-hand";
        [BrainPick]
        public const string SummonGrepher = "blackwing.summon-grepher";
        [BrainPick]
        public const string VayuPlagueLevel8 = "blackwing.vayu-plague-level8";
        [BrainPick]
        public const string VayuSynchro = "blackwing.vayu-synchro";
        /// <summary>A search line putting Sirocco's boost on anything but a Bora / Shura on offer pays this (a suggestion:
        /// PlanSuggestions).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string SiroccoBoostOnBoraOrShura = "blackwing.sirocco-boost-on-bora-or-shura";
    }
}
