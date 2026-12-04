using BotTest.Game.AI.Brains;

namespace BotTest.Game.AI.Bots.MasterDuel.GladiatorBeasts
{
    /// <summary>
    /// Gladiator Beasts brain rules, by name (from the Rule(...) gates in the code). Each gate fires with the probability tuning
    /// gives it (default 1: as written). See RuleGates and DuelSim's evolve.
    /// </summary>
    [RuleSet(typeof(GladiatorBeastsBotBrain))]
    public static class GladRules
    {
        [BrainPick]
        public const string TagOut = "glads.tag-out";
        /// <summary>Shield Warrior stays in hand while Raigeki Break is there: it's the discard (CSV M6).</summary>
        [BreakCost(HoldCosts.Light)]
        public const string ShieldWarriorForRaigeki = "glads.shield-warrior-for-raigeki";
        /// <summary>A Gladiator Beast summoned with no use for its tag-out (it can't attack anything without dying and their biggest attacker
        /// runs it over next turn) loses what the tag-out is worth (CSV M6).</summary>
        [BreakCost(HoldCosts.Light)]
        public const string TagOutUnusable = "glads.tag-out-unusable";
        [FollowBonus(HoldCosts.Strong)]
        public const string DevelopWithSkillSuccessor = "glads.develop-with-skill-successor";
        [BrainPick]
        public const string TagPick = "glads.tag-pick";
        /// <summary>A line where our Bestiari got banished by their Bottomless Trap Hole pays this (Gyzarus material gone). User,
        /// 2026-12-04: a cost on those lines only, 2 cu; the Bottomless chance weighs it in. GladiatorBeastsBotBrain.SearchLineCost.</summary>
        [BreakCost(2)]
        public const string BestiariIntoBottomless = "glads.bestiari-into-bottomless";
        /// <summary>A 1500+ ATK Gladiator Beast came out after their card was set and it stayed down: probably not Bottomless
        /// (its chance cut to NotBottomlessShare). User, 2026-12-04.</summary>
        [BrainPick]
        public const string SummonClearsBottomless = "glads.summon-clears-bottomless";
        [BrainPick]
        public const string Gyzarus = "glads.gyzarus";
        [BrainPick]
        public const string Heraklinos = "glads.heraklinos";
        [BrainPick]
        public const string HeraklinosNegate = "glads.heraklinos-negate";
        [BrainPick]
        public const string BestiariForGyzarus = "glads.bestiari-for-gyzarus";
        [BrainPick]
        public const string WarChariot = "glads.war-chariot";
        [BrainPick]
        public const string IndomitableRecycle = "glads.indomitable-recycle";
        /// <summary>Indomitable's GY effect held while firing it would leave no Gladiator Beast card in the
        /// GY.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string IndomitableKeepOne = "glads.indomitable-keep-one";
        /// <summary>Stack the fewest attack boosts (Skill Successor, Indomitable, its recycles) to get a Glad over their monster.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string BoostOverWall = "glads.boost-over-wall";
        /// <summary>Raigeki Break on a big threat only (worth two cards): their attacker, or the wall our attacker can't get over.</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string RaigekiThreat = "glads.raigeki-threat";
        [BrainPick]
        public const string Discard = "glads.discard";
        /// <summary>Routine: tag out into Bestiari, then Gyzarus destroys their set Ryko unflipped.</summary>
        [BrainPick]
        public const string GyzarusForRyko = "glads.gyzarus-for-ryko";
        /// <summary>A search line using Raigeki Break on a face-up monster not worth the discard (under 1900 ATK/DEF, Level 4 or
        /// lower, not from the Extra Deck) pays this (a suggestion: PlanSuggestions).</summary>
        [BreakCost(HoldCosts.Standard)]
        public const string RaigekiBreakWorthyTarget = "glads.raigeki-break-worthy-target";
    }
}
