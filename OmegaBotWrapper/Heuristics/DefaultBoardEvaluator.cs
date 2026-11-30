using OmegaBotWrapper.Struct;

namespace OmegaBotWrapper.Heuristics
{
    /// <summary>
    /// Lightweight board evaluator using only the data currently exposed by the wrapper.
    /// </summary>
    public class DefaultBoardEvaluator : IBoardEvaluator
    {
        public enum Weight
        {
            MonsterCount,
            InvincibleBattleTarget,
            AttackDelta,
            BattleFloodgate,
            BattleDangerPenalty,
            AttackPositionTarget,
            DefensePositionTarget,
            OtherPositionTarget,
            WinningBattle,
            TiedBattlePenalty,
            LosingBattlePenalty,
            RemovalFloodgate,
            RemovalDanger,
            RemovalInvincibility,
            AvoidRemovalTargetPenalty
        }

        public static int DefaultWeight(Weight weight) => weight switch
        {
            Weight.MonsterCount => 200,
            Weight.InvincibleBattleTarget => -20000,
            Weight.AttackDelta => 10,
            Weight.BattleFloodgate => 8000,
            Weight.BattleDangerPenalty => 2000,
            Weight.AttackPositionTarget => 1500,
            Weight.DefensePositionTarget => 800,
            Weight.OtherPositionTarget => 250,
            Weight.WinningBattle => 5000,
            Weight.TiedBattlePenalty => 500,
            Weight.LosingBattlePenalty => 10000,
            Weight.RemovalFloodgate => 10000,
            Weight.RemovalDanger => 4000,
            Weight.RemovalInvincibility => 2000,
            Weight.AvoidRemovalTargetPenalty => 12000,
            _ => throw new ArgumentOutOfRangeException(nameof(weight))
        };

        private readonly Func<Weight, int> _weight;

        public DefaultBoardEvaluator(Func<Weight, int>? weight = null) => _weight = weight ?? DefaultWeight;

        public virtual int EvaluateBoardValue(FieldInfo? field)
        {
            if (!field.HasValue)
                return 0;

            int ownMonsterCount = field.Value.OwnSide.MonsterZones?.Count(zone => zone.Cards?.Length > 0) ?? 0;
            int enemyMonsterCount = field.Value.EnemySide.MonsterZones?.Count(zone => zone.Cards?.Length > 0) ?? 0;
            int lifeDelta = field.Value.OwnSide.LifePoints - field.Value.EnemySide.LifePoints;
            return lifeDelta + ((ownMonsterCount - enemyMonsterCount) * _weight(Weight.MonsterCount));
        }

        public virtual bool CanDetectLethal(FieldInfo? field, DynamicCard attacker)
        {
            if (!field.HasValue || !attacker.CanDirectAttack)
                return false;

            return HasKnownDirectPath(field) && attacker.Attack >= field.Value.EnemySide.LifePoints;
        }

        public virtual bool HasKnownDirectPath(FieldInfo? field)
        {
            if (!field.HasValue)
                return false;

            return (field.Value.EnemySide.MonsterZones?.All(zone => zone.Cards == null || zone.Cards.Length == 0) ?? true);
        }

        public virtual bool IsSafeAttack(DynamicCard attacker, DynamicCard defender) =>
            attacker.Attack >= defender.GetRealPower();

        public virtual int EvaluateBattleTarget(DynamicCard attacker, DynamicCard defender, ICardEvaluator cardEvaluator)
        {
            if (defender.ID <= 0)
                return int.MinValue / 2;

            if (cardEvaluator.ShouldAvoidTargeting(defender))
                return int.MinValue / 4;

            int defenderPower = defender.GetRealPower();
            int attackDelta = attacker.Attack - defenderPower;

            if (cardEvaluator.IsInvincibleMonster(defender))
                return _weight(Weight.InvincibleBattleTarget);

            int score = attackDelta * _weight(Weight.AttackDelta);

            if (cardEvaluator.IsFloodgate(defender))
                score += _weight(Weight.BattleFloodgate);

            if (cardEvaluator.IsDangerousMonster(defender))
                score -= _weight(Weight.BattleDangerPenalty);

            if (defender.IsFaceup() && defender.IsAttack())
                score += _weight(Weight.AttackPositionTarget);
            else if (defender.IsDefense())
                score += _weight(Weight.DefensePositionTarget);
            else
                score += _weight(Weight.OtherPositionTarget);

            if (attackDelta > 0)
                score += _weight(Weight.WinningBattle);
            else if (attackDelta == 0)
                score -= _weight(Weight.TiedBattlePenalty);
            else
                score -= _weight(Weight.LosingBattlePenalty);

            return score;
        }

        public virtual int EvaluateRemovalTarget(DynamicCard target, ICardEvaluator cardEvaluator)
        {
            if (target.ID <= 0)
                return int.MinValue / 2;

            int score = target.GetRealPower();

            if (cardEvaluator.IsFloodgate(target))
                score += _weight(Weight.RemovalFloodgate);

            if (cardEvaluator.IsDangerousMonster(target))
                score += _weight(Weight.RemovalDanger);

            if (cardEvaluator.IsInvincibleMonster(target))
                score += _weight(Weight.RemovalInvincibility);

            if (cardEvaluator.ShouldAvoidTargeting(target))
                score -= _weight(Weight.AvoidRemovalTargetPenalty);

            return score;
        }
    }
}
