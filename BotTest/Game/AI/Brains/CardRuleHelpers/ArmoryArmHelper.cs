using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>Helpers for card rules: Armory Arm.</summary>
    internal static partial class CardRules
    {
        /// <summary>
        /// Armory Arm (user, 2026-12-04): equip it onto an attacker of ours when its +1000 lets that attacker destroy a monster of
        /// theirs it couldn't otherwise, or makes our attack lethal; otherwise it stays a monster. Equipped, its activation is the
        /// unequip: the search weighs that. Without the board (the caller doesn't know), no ban.
        /// </summary>
        internal static TagRules.Tag ArmoryArmTagsToDisable(CardRuleRegistry.Context context)
        {
            if (context.OwnFaceUpAttackers is not { } ours || context.OpponentMonsters is not { } theirs ||
                context.OwnFaceUpMonsterIds?.Any(id => Search.SearchHost.Is(id, ArmoryArm)) != true)
                return TagRules.Tag.DoNotActivate;
            var attackers = ours.Where(a => !Search.SearchHost.Is(a.Id, ArmoryArm)).ToList();
            static int Power((int Id, int Attack, int Defense, bool FaceUp, bool AttackPosition) m) => m.AttackPosition ? m.Attack : m.Defense;
            bool newKill = attackers.Any(a => theirs.Any(m => m.FaceUp && a.Attack <= Power(m) && a.Attack + 1000 > Power(m)));
            bool lethal = theirs.Count == 0 && attackers.Count > 0 && context.OpponentLifePoints > 0 &&
                          attackers.Sum(a => a.Attack) + 1000 >= context.OpponentLifePoints;
            return newKill || lethal ? TagRules.Tag.DoNotActivate : TagRules.Tag.None;
        }
    }
}
