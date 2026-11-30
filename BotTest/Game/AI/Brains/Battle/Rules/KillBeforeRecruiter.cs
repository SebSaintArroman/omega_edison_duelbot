using BotTest.Game.Field;
using BotTest.Utils;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    public abstract partial class DeckBotBrain
    {
        /// <summary>
        /// RULE deck.kill-before-recruiter / deck.attack-into-battle-reward
        /// Apply a small hold to targets that reward the opponent when destroyed in battle, such as recruiters.
        /// Apply a larger hold when the attacker can destroy another target without such a reward.
        /// This accounts for recruiters whose targets the search cannot simulate from the opponent's hidden deck.
        /// </summary>
        private bool RewardsBattleDestruction(DynamicCard target) => IsRecruiter(target) || RewardsDestruction(target);

        /// <summary>Whether this attacker destroys a face-up monster of theirs whose destruction doesn't reward them, among <paramref name="targets"/>.</summary>
        private bool HasPlainKill(DynamicCard attacker, IEnumerable<DynamicCard> targets)
        {
            int atk = attacker.ID > 0 ? attacker.Attack : 0;
            return targets.Any(target => target.ID > 0 && target.IsFaceup() && target.CurrentCoordinates.Controller != 0 &&
                                         !RewardsBattleDestruction(target) && atk > (target.IsAttack() ? target.Attack : target.Defense));
        }

        /// <summary>The attack target prompt: targets whose destruction rewards them are held (more while a plain kill is on offer).</summary>
        private void HoldRecruiterTargets(DecisionContext<SelectCardData> context)
        {
            var offered = context.StateData.SelectableCards ?? Array.Empty<DynamicCard>();
            if (_battle.DeclaredAttacker.ID <= 0)
                return;
            string rule = HasPlainKill(_battle.DeclaredAttacker, offered) ? DeckRules.KillBeforeRecruiter : DeckRules.AttackIntoBattleReward;
            foreach (var target in offered)
                if (target.ID > 0 && target.IsFaceup() && RewardsBattleDestruction(target) && Rule(rule))
                    HoldPick(target.ID, rule);
        }
    }
}
