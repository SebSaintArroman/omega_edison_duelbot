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
        /// <summary> The attack target prompt (after an attack was declared): the target the battle decision
        /// planned (_battle.PlannedDefender), matched by card and zone (a face-down one by zone only). With no
        /// planned target on offer, a deliberate pick: what the attacker beats, the biggest threat first; else what
        /// costs the least damage. Also RULE deck.no-steal-recruiter (target side): Goyo-type attackers hold their
        /// recruiters as targets, so a line that takes one pays for it.
        /// </summary>
        private IList<byte>? AttackTargetPick(DecisionContext<SelectCardData> context)
        {
            if (context.StateData.SelectionHint != (int)DHint.ATTACKTARGET)
                return null;
            ConsoleUtils.PrintColored("OnSelectCard - Selecting Defender");
            if (StealsWhatItDestroys(_battle.DeclaredAttacker))
                foreach (var offeredTarget in context.StateData.SelectableCards ?? Array.Empty<DynamicCard>())
                    if (offeredTarget.ID > 0 && offeredTarget.IsFaceup() && IsRecruiter(offeredTarget) && !StealSpeedsUpClock(_battle.DeclaredAttacker, offeredTarget) &&
                        Rule(DeckRules.NoStealRecruiter))
                        HoldPick(offeredTarget.ID, DeckRules.NoStealRecruiter);
            HoldRecruiterTargets(context); // Battle/Rules/KillBeforeRecruiter.cs

            var offered = context.StateData.SelectableCards ?? Array.Empty<DynamicCard>();
            int atk = _battle.DeclaredAttacker.ID > 0 ? _battle.DeclaredAttacker.Attack : 0;
            int Power(DynamicCard card) => !card.IsFaceup() ? OpponentMemory.FaceDownDefense(card) : card.IsAttack() ? card.Attack : card.Defense;

            var choice = AttackTargetPolicy.Choose(offered, _battle.PlannedDefender, atk, Power, TargetThreat);
            if (choice is not { } target)
                return null;

            int pick = target.Index;
            if (target.Match == AttackTargetMatch.CardAndZone && _battle.PlannedDefender is DynamicCard selected)
            {
                ConsoleUtils.PrintColored($"Selecting defender by card code and sequence: {selected.ID} / {selected.CurrentCoordinates.Sequence}");
                _battle.BattledThisTurn.Add((context.Header.CurrentTurn, selected.CurrentCoordinates.Sequence, selected.ID));
                return new List<byte> { (byte)pick };
            }
            if (target.Match == AttackTargetMatch.FaceDownZone)
            {
                ConsoleUtils.PrintColored($"Selecting defender by zone: {offered[pick].CurrentCoordinates.Sequence}");
                return new List<byte> { (byte)pick };
            }

            var chosen = offered[pick];
            string planned = _battle.PlannedDefender is DynamicCard p ? $"the planned target ({DescribeTarget(p)} in zone {p.CurrentCoordinates.Sequence + 1}) isn't on offer" : "no target was planned";
            AimAt(context.Bot, chosen, AimKind.Fallback, $"attack target: {planned}; " +
                (atk > Power(chosen) ? $"{DescribeTarget(chosen)} is the best one {CardNames.Get(_battle.DeclaredAttacker.ID)} ({atk}) beats"
                                     : $"{DescribeTarget(chosen)} costs the least ({CardNames.Get(_battle.DeclaredAttacker.ID)} {atk} beats none of {offered.Length})"));
            _battle.BattledThisTurn.Add((context.Header.CurrentTurn, chosen.CurrentCoordinates.Sequence, chosen.ID));
            return new List<byte> { (byte)pick };
        }
    }
}
