using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;

namespace OmegaBotWrapper.Heuristics
{
    /// <summary>
    /// Conservative heuristic scorer. It prefers legal actions, avoids optional
    /// chains by default, and leaves rich card-specific logic to future overrides.
    /// </summary>
    public class DefaultActionScorer : IActionScorer
    {
        public enum Weight
        {
            Legal,
            SourceOffenseDivisor,
            BoardValueDivisor,
            Attack,
            LethalAttack,
            DirectAttack,
            SafeAttack,
            MainPhaseTwo,
            BattleEnd,
            Summon,
            SummonOrderStep,
            ReactiveSummonPenalty,
            IdleBattle,
            IdleEnd,
            ForcedChain,
            PassChain,
            OptionalChainPenalty,
            ForcedChainOrderStep,
            OrderBias,
            StableOrderBias
        }

        public static int DefaultWeight(Weight weight) => weight switch
        {
            Weight.Legal => 1000,
            Weight.SourceOffenseDivisor => 100,
            Weight.BoardValueDivisor => 1000,
            Weight.Attack => 200,
            Weight.LethalAttack => 5000,
            Weight.DirectAttack => 500,
            Weight.SafeAttack => 300,
            Weight.MainPhaseTwo => 25,
            Weight.BattleEnd => 10,
            Weight.Summon => 400,
            Weight.SummonOrderStep => 100,
            Weight.ReactiveSummonPenalty => 5000,
            Weight.IdleBattle => 100,
            Weight.IdleEnd => 10,
            Weight.ForcedChain => 5000,
            Weight.PassChain => 200,
            Weight.OptionalChainPenalty => 100,
            Weight.ForcedChainOrderStep => 100,
            Weight.OrderBias => 20,
            Weight.StableOrderBias => 1000,
            _ => throw new ArgumentOutOfRangeException(nameof(weight))
        };

        private readonly Func<Weight, int> _weight;
        private readonly ICardEvaluator _cardEvaluator;
        private readonly IBoardEvaluator _boardEvaluator;

        public DefaultActionScorer(ICardEvaluator cardEvaluator, IBoardEvaluator boardEvaluator, Func<Weight, int>? weight = null)
        {
            _weight = weight ?? DefaultWeight;
            _cardEvaluator = cardEvaluator;
            _boardEvaluator = boardEvaluator;
        }

        public virtual ScoredAction Score<TState>(DecisionContext<TState> context, CandidateAction candidate)
        {
            var reasons = new List<string>();
            int score = 0;

            if (!candidate.IsLegal)
            {
                reasons.Add("illegal");
                return new ScoredAction { Action = candidate, Score = int.MinValue / 2, Reasons = reasons };
            }

            score += _weight(Weight.Legal);
            reasons.Add("legal");

            switch (candidate.State)
            {
                case BotState.SelectBattleCmd:
                    ScoreBattle(context, candidate, reasons, ref score);
                    break;

                case BotState.SelectIdleCmd:
                    ScoreIdle(context, candidate, reasons, ref score);
                    break;

                case BotState.SelectChain:
                    ScoreChain(candidate, reasons, ref score);
                    break;
            }

            if (candidate.SourceCard is DynamicCard source)
            {
                score += _cardEvaluator.EvaluateOffense(source) / Math.Max(1, _weight(Weight.SourceOffenseDivisor));
                foreach (var tag in _cardEvaluator.GetArchetypeTags(source))
                    reasons.Add($"archetype:{tag}");
                foreach (var tag in _cardEvaluator.GetComboTags(source))
                    reasons.Add($"combo:{tag}");
                foreach (var tag in _cardEvaluator.GetKnowledgeTags(source))
                    reasons.Add($"knowledge:{tag}");
                if (_cardEvaluator.IsLikelyHandTrap(source))
                    score += ScoreHandTrapWindow(context, candidate, source, reasons);
            }

            score += _boardEvaluator.EvaluateBoardValue(context.Field) / Math.Max(1, _weight(Weight.BoardValueDivisor));
            score += GetOrderBias(candidate);

            return new ScoredAction
            {
                Action = candidate,
                Score = score,
                Reasons = reasons
            };
        }

        protected virtual int ScoreHandTrapWindow<TState>(
            DecisionContext<TState> context,
            CandidateAction candidate,
            DynamicCard source,
            IList<string> reasons)
        {
            reasons.Add("hand-trap-hook");
            return 0;
        }

        private void ScoreBattle<TState>(DecisionContext<TState> context, CandidateAction candidate, IList<string> reasons, ref int score)
        {
            if (candidate.Kind == CandidateActionKind.Attack)
            {
                score += _weight(Weight.Attack);
                reasons.Add("prefer-attack");

                if (candidate.SourceCard is DynamicCard attacker)
                {
                    if (_boardEvaluator.CanDetectLethal(context.Field, attacker))
                    {
                        score += _weight(Weight.LethalAttack);
                        reasons.Add("detectable-lethal");
                    }
                    else if (attacker.CanDirectAttack && _boardEvaluator.HasKnownDirectPath(context.Field))
                    {
                        score += _weight(Weight.DirectAttack);
                        reasons.Add("direct-path");
                    }
                }

                if (candidate.TargetCard is DynamicCard defender &&
                    candidate.SourceCard is DynamicCard source &&
                    _boardEvaluator.IsSafeAttack(source, defender))
                {
                    score += _weight(Weight.SafeAttack);
                    reasons.Add("safe-attack");
                }

                return;
            }

            if (candidate.Kind == CandidateActionKind.ToMainPhaseTwo)
            {
                score += _weight(Weight.MainPhaseTwo);
                reasons.Add("preserve-main2");
                return;
            }

            if (candidate.Kind == CandidateActionKind.ToEndPhase)
            {
                score += _weight(Weight.BattleEnd);
                reasons.Add("fallback-end");
            }
        }

        private void ScoreIdle<TState>(DecisionContext<TState> context, CandidateAction candidate, IList<string> reasons, ref int score)
        {
            switch (candidate.Kind)
            {
                case CandidateActionKind.Summon:
                    score += _weight(Weight.Summon);
                    reasons.Add("prefer-summon");
                    score += GetStableOrderBias(candidate, _weight(Weight.SummonOrderStep));
                    reasons.Add("preserve-default-summon-order");
                    if (candidate.SourceCard is DynamicCard summon &&
                        _cardEvaluator.ShouldAvoidNormalSummon(summon))
                    {
                        score -= _weight(Weight.ReactiveSummonPenalty);
                        reasons.Add("avoid-normal-summoning-reactive-card");
                    }
                    break;

                case CandidateActionKind.ToBattlePhase:
                    score += _weight(Weight.IdleBattle);
                    reasons.Add("prefer-battle-when-idle");
                    break;

                case CandidateActionKind.ToEndPhase:
                    score += _weight(Weight.IdleEnd);
                    reasons.Add("idle-fallback-end");
                    break;
            }
        }

        private void ScoreChain(CandidateAction candidate, IList<string> reasons, ref int score)
        {
            if (candidate.IsForced)
            {
                score += _weight(Weight.ForcedChain);
                reasons.Add("forced-chain");
            }

            if (candidate.Kind == CandidateActionKind.PassChain)
            {
                score += _weight(Weight.PassChain);
                reasons.Add("avoid-optional-chain");
                return;
            }

            if (candidate.Kind == CandidateActionKind.ActivateChain)
            {
                score -= candidate.IsForced ? 0 : _weight(Weight.OptionalChainPenalty);
                reasons.Add(candidate.IsForced ? "resolve-forced-chain" : "optional-chain-default-low");
                if (candidate.IsForced)
                {
                    score += GetStableOrderBias(candidate, _weight(Weight.ForcedChainOrderStep));
                    reasons.Add("preserve-default-chain-order");
                }
            }
        }

        private int GetOrderBias(CandidateAction candidate)
        {
            if (candidate.Order is not int order)
                return 0;
            return Math.Max(0, _weight(Weight.OrderBias) - order);
        }

        private int GetStableOrderBias(CandidateAction candidate, int multiplier)
        {
            if (candidate.Order is not int order)
                return 0;
            return Math.Max(0, _weight(Weight.StableOrderBias) - (order * multiplier));
        }
    }
}
