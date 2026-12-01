using BotTest.Game.AI.Brains;

namespace BotTest.Game.AI.Bots.MasterDuel.Machina
{
    /// <summary>
    /// Machina brain rules, by name (from the Rule(...) gates in the code). Each gate fires with the probability tuning
    /// gives it (default 1: as written). See RuleGates and DuelSim's evolve.
    /// </summary>
    [RuleSet(typeof(MachinaBotBrain))]
    public static class MachinaRules
    {
        [BrainPick]
        public const string AvariceForValue = "machina.avarice-for-value";
        [BrainPick]
        public const string DarkArmedDragon = "machina.dark-armed-dragon";
        /// <summary>Dark Armed Dragon's effect with a spare DARK in the graveyard (main phase and priority window).</summary>
        [BrainPick]
        public const string DadEffect = "machina.dad-effect";
        /// <summary>Normal Summon Jinzo - Returner to crash it into a monster Jinzo then kills (its revival).</summary>
        [BrainPick]
        public const string ReturnerCrash = "machina.returner-crash";
        /// <summary>Set Jinzo - Returner (a weak play: rolled at a low chance, see the constructor).</summary>
        [BrainPick]
        public const string ReturnerSet = "machina.returner-set";
        [BrainPick]
        public const string ArmageddonSend = "machina.armageddon-send";
        [BrainPick]
        public const string FutureFusionFinish = "machina.future-fusion-finish";
        [BrainPick]
        public const string FutureFusionMaterials = "machina.future-fusion-materials";
        [BrainPick]
        public const string AvariceWhenNoPlay = "machina.avarice-when-no-play";
        [BrainPick]
        public const string BrionacBounce = "machina.brionac-bounce";
        [BrainPick]
        public const string CompulsoryGearframe = "machina.compulsory-gearframe";
        [BrainPick]
        public const string CyberDragonPressure = "machina.cyber-dragon-pressure";
        [BrainPick]
        public const string FortressFromGrave = "machina.fortress-from-grave";
        [BrainPick]
        public const string FortressFromHand = "machina.fortress-from-hand";
        [ResourceHold]
        [BreakCost(HoldCosts.Standard)]
        public const string FortressLastResort = "machina.fortress-last-resort";
        /// <summary>A Fortress with a costly discard (Force, Gearframe, several Machines) waits while Armageddon Knight can be Normal Summoned instead.</summary>
        [ResourceHold]
        [BreakCost(HoldCosts.Standard)]
        public const string KnightBeforeCostlyFortress = "machina.knight-before-costly-fortress";
        /// <summary>Fortress waits while a less expensive answer handles their board (a ready monster, Gearframe, a
        /// free summon), in the Conservative strategic state (high LP, cards even): its probability is 0 outside it
        /// (StateTuning: MachinaBotBrain.machina.cheaper-answer-first.FireChance@Conservative = 1).</summary>
        [ResourceHold, InStates("Conservative")]
        [BreakCost(HoldCosts.Standard)]
        public const string CheaperAnswerFirst = "machina.cheaper-answer-first";
        /// <summary>Fortress waits while Gearframe can be Normal Summoned first (it searches; Fortress then discards the search).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string GearframeBeforeFortress = "machina.gearframe-before-fortress";
        /// <summary>The Cyber Dragon safety equip (against Chimeratech) waits for Main Phase 2 when the union can attack first.</summary>
        [BreakCost(0)]
        public const string UnionEquipAfterBattle = "machina.union-equip-after-battle";
        /// <summary>Gearframe searches Fortress; Force only with a Fortress already on the field or in the
        /// graveyard, or two in hand; never Peacekeeper.</summary>
        [FollowBonus(HoldCosts.Strong)] // above the 2.0 Peacekeeper (5.5) outscores Fortress (3.5) by in hand
        public const string GearframeSearch = "machina.gearframe-search";
        /// <summary>Fortress held when a set card of theirs is likely Bottomless Trap Hole (a banished Fortress is gone for good).</summary>
        [TrapFear]
        [BreakCost(HoldCosts.Standard)]
        public const string FortressBanishRisk = "machina.fortress-banish-risk";
        [BrainPick]
        public const string FortressForPressure = "machina.fortress-for-pressure";
        [BrainPick]
        public const string FortressPopsItsKiller = "machina.fortress-pops-its-killer";
        [BrainPick]
        public const string FortressWhenNoBoard = "machina.fortress-when-no-board";
        [BreakCost(HoldCosts.Standard)]
        public const string HoldFodder = "machina.hold-fodder";
        [BreakCost(HoldCosts.Standard)]
        public const string OverloadForLethal = "machina.overload-for-lethal";
        [BrainPick]
        public const string PhoenixAgainstDPrison = "machina.phoenix-against-d-prison";
        [BrainPick]
        public const string PlagueSynchro = "machina.plague-synchro";
        [BrainPick]
        public const string SetFlipEveryTurn = "machina.set-flip-every-turn";
        [BrainPick]
        public const string SummonGearframe = "machina.summon-gearframe";
        [BrainPick]
        public const string UnionEquipFortress = "machina.union-equip-fortress";
        /// <summary>With our Jinzo out, at most one trap is set a turn (it negates them; one waits for when they remove it).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string TrapsUnderJinzo = "machina.traps-under-jinzo";
        [BrainPick]
        public const string UnionEquipForMirror = "machina.union-equip-for-mirror";
        [BrainPick]
        public const string UnionEquipProtect = "machina.union-equip-protect";
        [BrainPick]
        public const string UnionEquipSafety = "machina.union-equip-safety";
        /// <summary>No union equip while our Cyber Phoenix is face-up: it negates the union's effect while
        /// equipped.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string UnionNotWithPhoenix = "machina.union-not-with-phoenix";
        /// <summary>An equipped union comes off (back as a monster) while our Cyber Phoenix negates its effect.</summary>
        [BrainPick]
        public const string UnionUnequipForPhoenix = "machina.union-unequip-for-phoenix";
        /// <summary>A protection equip only when the protection is worth more than the union's own attack this
        /// turn, and only on our one key monster (with others like it unprotected we're no safer).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string UnionEquipWorthIt = "machina.union-equip-worth-it";
        /// <summary>A search line activating Future Fusion outside a finishing push pays this (a suggestion: PlanSuggestions).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string FutureFusionOnlyToFinish = "machina.future-fusion-only-to-finish";
        /// <summary>A search line Special Summoning XX-Saber Gottoms with no Fairy Cheer Girl of theirs face-up pays this (a
        /// suggestion: PlanSuggestions).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string GottomsNeedsCheerGirl = "machina.gottoms-needs-cheer-girl";
        /// <summary>A search line Normal Summoning Jinzo - Returner without crashing it into something later in the line pays
        /// this (a suggestion: PlanSuggestions).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string ReturnerSummonCrashes = "machina.returner-summon-crashes";
        /// <summary>A search line setting Jinzo - Returner pays this ("setting it isn't very strong so don't do that much"; a
        /// suggestion: PlanSuggestions).</summary>
        [BreakCost(HoldCosts.Light)]
        public const string ReturnerNoSet = "machina.returner-no-set";
    }
}
