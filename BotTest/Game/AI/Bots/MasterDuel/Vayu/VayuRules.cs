using BotTest.Game.AI.Brains;

namespace BotTest.Game.AI.Bots.MasterDuel.Vayu
{
    /// <summary>
    /// VayuRules rules, by name (generated from the Rule(...) gates in the code). Each gate fires with the probability tuning
    /// gives it (default 1: as written). See RuleGates and DuelSim's evolve.
    /// </summary>
    [RuleSet(typeof(VayuBotBrain))]
    public static class VayuRules
    {
        [BrainPick]
        public const string ArmedWingSteppingStone = "vayu.armed-wing-stepping-stone";
        [BrainPick]
        public const string BlackRoseWipe = "vayu.black-rose-wipe";
        [BrainPick]
        public const string ChaosEffect = "vayu.chaos-effect";
        [BreakCost(HoldCosts.Standard)]
        public const string ChaosSummon = "vayu.chaos-summon";
        [BreakCost(HoldCosts.Standard)]
        public const string ComboLethal = "vayu.combo-lethal";
        [BrainPick]
        public const string DadEffect = "vayu.dad-effect";
        [BrainPick]
        public const string DadSummon = "vayu.dad-summon";
        [BrainPick]
        public const string EffectSynchro = "vayu.effect-synchro";
        [BrainPick]
        public const string ExtraDeckSynchro = "vayu.extra-deck-synchro";
        [BrainPick]
        public const string GrepherEffect = "vayu.grepher-effect";
        [BrainPick]
        public const string GrepherSpecialForLethal = "vayu.grepher-special-for-lethal";
        [BreakCost(HoldCosts.Standard)]
        public const string HoldAscendant = "vayu.hold-ascendant";
        [BrainPick]
        public const string HoldGrepherForDad = "vayu.hold-grepher-for-dad";
        [BrainPick]
        public const string HoldKnightForDad = "vayu.hold-knight-for-dad";
        [BrainPick]
        public const string NecroForLastMoment = "vayu.necro-for-last-moment";
        [BrainPick]
        public const string NecroGardna = "vayu.necro-gardna";
        [BrainPick]
        public const string NecroNotOnOwnMonster = "vayu.necro-not-on-own-monster";
        [BrainPick]
        public const string NecroProtectsOnlyClock = "vayu.necro-protects-only-clock";
        [BrainPick]
        public const string PlagueSynchro = "vayu.plague-synchro";
        [BrainPick]
        public const string RecursionForVayu = "vayu.recursion-for-vayu";
        [BrainPick]
        public const string SummonArmageddon = "vayu.summon-armageddon";
        [BrainPick]
        public const string SummonGrepher = "vayu.summon-grepher";
        [BrainPick]
        public const string VayuPlagueLevel8 = "vayu.vayu-plague-level8";
        [BrainPick]
        public const string VayuSynchro = "vayu.vayu-synchro";
    }
}
