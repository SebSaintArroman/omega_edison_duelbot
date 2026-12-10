using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>Helpers for card rules: Gladiator Beasts.</summary>
    internal static partial class CardRules
    {
        internal static bool IsGladiatorBeast(int id) =>
            (Search.SearchHost.Type(id) & 0x1) != 0 &&
            Search.SearchHost.Cards.Get(id)?.SetCodes().Any(code => (code & 0x0fff) == 0x19) == true;

        /// <summary>The battle in progress would take all our life points. <paramref name="own"/> null: a direct attack on us.</summary>
        internal static bool BattleWouldKillUs(DynamicCard? own, DynamicCard? opponent, bool weAttack, int lifePoints)
        {
            if (opponent is not { ID: > 0 } theirs)
                return false;
            if (own is not { } ours)
                return !weAttack && theirs.Attack >= lifePoints;
            // Our defending monster in Defence Position takes the hit for us.
            if (!weAttack && (ours.Position & (byte)CardPosition.FaceUpAttack) == 0)
                return false;
            int theirPower = weAttack && (theirs.Position & (byte)CardPosition.FaceUpAttack) == 0 ? theirs.Defense : theirs.Attack;
            return theirPower - ours.Attack >= lifePoints;
        }

        /// <summary>
        /// Their attack on our monster, which it won't survive: keeping it (Shield Warrior) is what stands between us and a certain death
        /// this turn. Without it their attackers still to come can take every life point we have left; with it standing, they can't.
        /// </summary>
        internal static bool KeepingBattlerSurvivesTheTurn(int lifePoints, DynamicCard own, DynamicCard attacker,
            IReadOnlyList<int> attackersToCome, IReadOnlyList<(int Attack, int Defense, bool AttackPosition)> otherMonsters)
        {
            bool ownInAttack = (own.Position & (byte)CardPosition.FaceUpAttack) != 0;
            if (ownInAttack ? attacker.Attack < own.Attack : attacker.Attack <= own.Defense)
                return false;
            int left = lifePoints - (ownInAttack ? attacker.Attack - own.Attack : 0);
            return left > 0 && MostDamage(attackersToCome, otherMonsters) >= left &&
                   MostDamage(attackersToCome, otherMonsters.Append((own.Attack, own.Defense, ownInAttack)).ToList()) < left;
        }

        /// <summary>The most battle damage these attack-position attackers can deal, each attacking once: past our monsters they destroy
        /// first, direct once we have none.</summary>
        private static int MostDamage(IReadOnlyList<int> attackers, IReadOnlyList<(int Attack, int Defense, bool AttackPosition)> monsters)
        {
            int most = 0;
            for (int i = 0; i < attackers.Count; i++)
            {
                int attack = attackers[i];
                var rest = attackers.Where((_, k) => k != i).ToList();
                if (monsters.Count == 0)
                    most = Math.Max(most, attack + MostDamage(rest, monsters));
                for (int m = 0; m < monsters.Count; m++)
                {
                    var (atk, def, inAttack) = monsters[m];
                    if (inAttack ? attack < atk : attack <= def)
                        continue;
                    most = Math.Max(most, (inAttack ? attack - atk : 0) + MostDamage(rest, monsters.Where((_, k) => k != m).ToList()));
                }
            }
            return most;
        }

        internal static bool GladiatorWouldBeDestroyed(DynamicCard own, DynamicCard opponent)
        {
            if (!IsGladiatorBeast(own.ID) || (opponent.Position & (byte)CardPosition.FaceUpAttack) == 0)
                return false;
            return (own.Position & (byte)CardPosition.FaceUpAttack) != 0
                ? opponent.Attack >= own.Attack
                : opponent.Attack > own.Defense;
        }

        /// <summary> The AlwaysSet exception for Skill Successor and War Chariot: we have Raigeki Break (in hand or
        /// set) and no other GoodDiscard card in hand than this one, so it stays in hand as the discard.
        /// </summary>
        internal static bool KeptForRaigeki(CardRuleRegistry.Context context, int self)
        {
            bool raigeki = context.OwnHand.Any(id => Search.SearchHost.Is(id, CardId.RaigekiBreak)) ||
                           context.OwnSpellTrapIds?.Any(id => Search.SearchHost.Is(id, CardId.RaigekiBreak)) == true;
            if (!raigeki)
                return false;
            bool skippedSelf = false;
            foreach (int id in context.OwnHand)
            {
                if (!skippedSelf && Search.SearchHost.Is(id, self))
                {
                    skippedSelf = true;
                    continue;
                }
                if (CardRuleRegistry.AnyCardWithTag(new[] { id }, TagRules.Tag.GoodDiscard))
                    return false;
            }
            return true;
        }
    }
}
