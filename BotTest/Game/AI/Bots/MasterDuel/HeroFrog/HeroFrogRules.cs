using BotTest.Game.AI.Brains;
using OmegaBotWrapper.Enum;

namespace BotTest.Game.AI.Bots.MasterDuel.HeroFrog
{
    /// <summary>
    /// HeroFrog rules, by name (from the Rule(...) gates in the code). Each gate fires with the probability tuning
    /// gives it (default 1: as written). See RuleGates and DuelSim's evolve.
    /// </summary>
    [RuleSet(typeof(HeroFrogBotBrain))]
    public static class HeroFrogRules
    {
        internal static bool TreebornDoomsBackrow(bool ourTurn, DuelPhase phase, bool treebornInGrave, bool monarchInHand) =>
            treebornInGrave && (ourTurn ? phase == DuelPhase.Draw : phase == DuelPhase.End && monarchInHand);

        [BrainPick]
        public const string AoiStrip = "herofrog.aoi-strip";
        [BrainPick]
        public const string BattleFader = "herofrog.battle-fader";
        [BrainPick]
        public const string BrainControlTribute = "herofrog.brain-control-tribute";
        [BrainPick]
        public const string EmergencyCall = "herofrog.emergency-call";
        [BrainPick]
        public const string EnemyControllerStandby = "herofrog.enemy-controller-standby";
        [BrainPick]
        public const string EnemyControllerTribute = "herofrog.enemy-controller-tribute";
        [BrainPick]
        public const string JunkSynchron = "herofrog.junk-synchron";
        [BrainPick]
        public const string JunkSynchro = "herofrog.junk-synchro";
        [BrainPick]
        public const string MiracleFusion = "herofrog.miracle-fusion";
        [BreakCost(HoldCosts.Standard)]
        public const string MonarchSummon = "herofrog.monarch-summon";
        [BrainPick]
        public const string OceanReturnsZero = "herofrog.ocean-returns-zero";
        [BrainPick]
        public const string OceanReturnsHero = "herofrog.ocean-returns-hero";
        [BrainPick]
        public const string OneForOneFodder = "herofrog.one-for-one-fodder";
        [BreakCost(HoldCosts.Standard)]
        public const string ProdigyFodder = "herofrog.prodigy-fodder";
        [BrainPick]
        public const string PressureSummon = "herofrog.pressure-summon";
        [FollowBonus(HoldCosts.Standard)]
        public const string SwapBounce = "herofrog.swap-bounce";
        /// <summary>Swap Frog returns a Monarch to the hand only with Treeborn set up, and then in Main Phase 2
        /// after it attacked unless their backrow or a monster is set; MonarchReturnValue rewards the line that
        /// does.</summary>
        [BreakCost(HoldCosts.Strong)]
        public const string MonarchReturnInMain2 = "herofrog.monarch-return-in-main2";
        /// <summary>Swap Frog's trigger sends Treeborn Frog, always.</summary>
        [FollowBonus(HoldCosts.Strong)]
        public const string SwapSendsTreeborn = "herofrog.swap-sends-treeborn";
        /// <summary>With no Treeborn to send, Swap Frog sends Substitoad, then another Swap Frog, Dupe Frog
        /// last.</summary>
        [FollowBonus(HoldCosts.Light)]
        public const string SwapSendOrder = "herofrog.swap-send-order";
        /// <summary>An unplanned special summon from the deck (Substitoad, One for One) goes for Swap Frog while
        /// Treeborn isn't set up: its trigger sends Treeborn to the graveyard.</summary>
        [FollowBonus(HoldCosts.Standard)]
        public const string TreebornSetupFirst = "herofrog.treeborn-setup-first";
        /// <summary>Spiritual Water Art - Aoi is never set without a face-up WATER monster of ours on the
        /// field.</summary>
        [BreakCost(HoldCosts.Strong)]
        public const string AoiSetNeedsWater = "herofrog.aoi-set-needs-water";
        [BreakCost(HoldCosts.Standard)]
        public const string HoldMiracleFusion = "herofrog.hold-miracle-fusion";
        [BrainPick]
        public const string HeroForFusion = "herofrog.hero-for-fusion";
        [BrainPick]
        public const string RaigekiBreak = "herofrog.raigeki-break";
        [BrainPick]
        public const string SubstitoadEngine = "herofrog.substitoad-engine";
        [BrainPick]
        public const string SubstitoadSummon = "herofrog.substitoad-summon";
        [BrainPick]
        public const string SwapFrogSummon = "herofrog.swap-frog-summon";
        /// <summary>Swap Frog's own special summon (discard a WATER) as fodder: for a Monarch, or Substitoad's Dupe lock, when there's no other way.</summary>
        [BrainPick]
        public const string SwapFodder = "herofrog.swap-fodder";
        [BreakCost(HoldCosts.Standard)]
        public const string TreebornHoldsSets = "herofrog.treeborn-holds-sets";
        /// <summary> Frogs don't like redundancy on the backrow: one answer to their monsters (Aoi, Raigeki Break,
        /// Compulsory) set at a time, always. A second one must be used suboptimally just to clear our zone for
        /// Treeborn.
        /// </summary>
        [BreakCost(HoldCosts.Standard)]
        public const string NoRedundantBackrow = "herofrog.no-redundant-backrow";
        /// <summary>A set card of ours their effect targets is gone anyway: use it now if it does anything at all (Compulsory on their best monster that isn't a spent flip, Raigeki Break with a cheap discard).</summary>
        [BrainPick]
        public const string DoomedSetUsed = "herofrog.doomed-set-used";
        /// <summary>Miracle Fusion waits for a turn with a battle ahead (not Main Phase 2), unless holding it loses.</summary>
        [BreakCost(0)]
        public const string FusionWaitsForBattle = "herofrog.fusion-waits-for-battle";
        /// <summary>Normal Summon Dupe Frog from the hand to complete the Dupe lock (a Dupe out already, or Substitoad out with a Dupe left in the deck).</summary>
        [BrainPick]
        public const string DupeLockFromHand = "herofrog.dupe-lock-from-hand";
        /// <summary>Unused since 2026-12-09 (comment 52: Swap Frog is always summoned in defence, CardRuleRegistry.RequiredBoardSummonPosition). Was: Swap Frog in attack position when it can hit something this turn.</summary>
        [BrainPick]
        public const string SwapAttacks = "herofrog.swap-attacks";
        /// <summary>Brain Control / Enemy Controller wait unless the steal clears a second card (a Monarch alone handles one).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string HoldSteal = "herofrog.hold-steal";
        /// <summary> Miracle Fusion is removal more than a monster: Absolute Zero leaving the field wipes their
        /// monsters, so their set cards don't stop it when they have monsters out (killing it kills their board).
        /// With no monster of theirs it is only a 2500 body that eats a trap: held unless it makes lethal, they're
        /// open, or we lose.
        /// </summary>
        [BreakCost(HoldCosts.Standard)]
        public const string FusionIsRemoval = "herofrog.fusion-is-removal";
        /// <summary>Miracle Fusion never banishes Treeborn Frog (the engine) as its WATER material.</summary>
        [BreakCost(HoldCosts.Strong)]
        public const string FusionSparesTreeborn = "herofrog.fusion-spares-treeborn";
        /// <summary>
        /// Losing on board (we lose next turn, or two of their attackers run over a Monarch): the Dupe lock (Substitoad into
        /// two Dupe Frogs) comes before a Monarch; a Monarch that dies next turn doesn't save us, the lock does.
        /// </summary>
        [BreakCost(HoldCosts.Strong)]
        public const string DupeLockFirst = "herofrog.dupe-lock-first";
        /// <summary>A Monarch planned this turn (its fodder or steal on the way) takes the Normal Summon: no other summon.</summary>
        [FollowBonus(HoldCosts.Standard)]
        public const string MonarchTakesSummon = "herofrog.monarch-takes-summon";
        /// <summary>Caius / Raiza's trigger skips their monsters our attackers (the Monarch included) beat in battle this turn: it takes what battle can't (a face-down, a set card).</summary>
        /// <summary>With the Dupe lock up (two Dupe Frogs), Substitoad turns spare fodder (Treeborn) into Des Frog every turn: a clock behind the lock.</summary>
        [BrainPick]
        public const string LockThenClock = "herofrog.lock-then-clock";
        /// <summary>Raigeki Break at their End Phase only to clear our zone for a Treeborn in the graveyard, and never on a monster our board beats.</summary>
        [BrainPick]
        public const string RaigekiClearsForTreeborn = "herofrog.raigeki-clears-for-treeborn";
        /// <summary>Both Dupe Frogs in hand: Swap Frog (special summon), Dupe, Swap Frog's self-bounce for one more summon, the second Dupe.</summary>
        [BrainPick] // no hold uses it (was HoldCosts.Strong)
        public const string DupeLockViaSwap = "herofrog.dupe-lock-via-swap";
        /// <summary>Miracle Fusion lacks a WATER (only Treeborn there) and is wanted: Normal Summon Swap Frog, whose trigger sends a non-Treeborn Frog to the graveyard.</summary>
        [BrainPick]
        public const string FusionWaterViaSwap = "herofrog.fusion-water-via-swap";
        /// <summary>Swap Frog is never set face-down (its summon trigger and bounce are lost); with the summon otherwise unused it is Normal Summoned.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string SwapNeverSet = "herofrog.swap-never-set";
        [BrainPick]
        public const string MonarchTakesWhatBattleCant = "herofrog.monarch-takes-what-battle-cant";
        /// <summary>A search line taking Stratos' destroy over its search (both on offer) pays this: it searches almost always
        /// (a suggestion: PlanSuggestions).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string StratosSearchOverDestroy = "herofrog.stratos-search-over-destroy";
    }
}
