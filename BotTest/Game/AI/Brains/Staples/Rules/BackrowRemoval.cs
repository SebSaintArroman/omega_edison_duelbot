using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Removing their backrow in the Main Phase: Heavy Storm, Lyla, MST / Raigeki Break / Heavy Storm / Ryko (RykoForBigPlay.cs) for a big play. RULES deck.heavy-storm,
    /// deck.lyla-after-battle, deck.lyla-destroy, deck.mst-for-big-play.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        private static readonly System.Text.RegularExpressions.Regex StopsAttacksText = new(
            @"cannot (declare an |declare |)attack|negate (the|an|that) attack|end the battle phase|change (all|that|the attacking)[^.]{0,40}position",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary> Why Lyla should attack before using her effect (it turns her to defence), or null: Main Phase
        /// 1 with a battle ahead, Lyla able to attack and with something to hit, and none of their spells/traps
        /// able to stop the attack (all face-up, none that stops attacks: a set card might be Mirror Force, so that
        /// one goes first).
        /// </summary>
        private async Task<string?> LylaAttacksFirstAsync(DecisionContext<IdleCmdData> context, IdleCmdData state, DynamicCard lyla)
        {
            if ((DuelPhase)context.Header.CurrentPhase != DuelPhase.Main1 || !state.CanBattlePhase || context.Header.CurrentTurn <= 1)
                return null;
            if (lyla.CurrentCoordinates.Location != (byte)CardLocation.MonsterZone || !lyla.IsFaceup() || !lyla.IsAttack() || lyla.Attacked)
                return null;
            var spells = await GetEnemySpellCardsAsync();
            var enemy = (await GetEnemyMonsterCardsAsync()).Where(card => card.ID != 0 || !card.IsFaceup()).ToList();
            int Power(DynamicCard card) => !card.IsFaceup() ? OpponentMemory.FaceDownDefense(card) : card.IsAttack() ? card.Attack : card.Defense;
            var prey = enemy.Where(card => lyla.Attack > Power(card)).OrderByDescending(OpponentThreat).FirstOrDefault();
            if (enemy.Count > 0 && prey.CurrentCoordinates.Location == 0)
                return null;
            string hit = enemy.Count == 0 ? "a direct hit" : $"{(prey.IsFaceup() ? CardNames.Get(prey.ID) : "their face-down")}";
            if (spells.Any(card => !card.IsFaceup() || card.ID <= 0))
                return await LylaGambleAsync(context, lyla, enemy, prey, hit);
            foreach (var card in spells)
                if (await CardDatabase.GetAsync(card.ID) is DBCardInfo info && StopsAttacksText.IsMatch(info.CardText ?? ""))
                    return null;
            return $"their spells/traps ({string.Join(", ", spells.Select(card => CardNames.Get(card.ID)))}) can't stop her attack: she hits {hit} first";
        }

        /// <summary>Chance to gamble Lyla's attack into their set card when we don't need it gone much. Tune from logs.</summary>
        [Tunable("Chance to gamble Lyla's attack into their set card when we don't need it gone much. Tune from logs.", Group = TableGroups.RuleParams)]
        public double LylaGambleChance { get; set; } = 0.5;

        private (int Turn, string? Why) _lylaGamble = (-1, null);

        /// <summary> The greedy Lyla line: Lyla our only monster, they have a monster she beats and a set card.
        /// Attack first, then her effect in Main Phase 2: if it works she takes two cards instead of one; if their
        /// trap hits her instead, it's a similar outcome (she's expendable once her effect is used anyway). Rolled
        /// once a turn, weighted by how much we need their backrow gone: never with a big play waiting on it (as
        /// with MST bait), less with each strong summon we could still make.
        /// </summary>
        private async Task<string?> LylaGambleAsync(DecisionContext<IdleCmdData> context, DynamicCard lyla, List<DynamicCard> enemy,
            DynamicCard prey, string hit)
        {
            int turn = context.Header.CurrentTurn;
            if (_lylaGamble.Turn == turn)
                return _lylaGamble.Why;
            _lylaGamble = (turn, null);
            if (enemy.Count == 0 || prey.CurrentCoordinates.Location == 0 ||
                (await GetBotMonsterCardsAsync()).Any(card => card.ID > 0 && !SameZone(card, lyla)))
                return null;
            if (await BigPlayPendingAsync(context) is string bigPlay)
            {
                StapleNote(context, $"no Lyla gamble: their backrow must go for our play ({bigPlay})");
                return null;
            }
            int strong = await StrongSummonsAvailableAsync(context);
            double chance = LylaGambleChance * Math.Max(0, 1 - LylaGambleDropPerStrongSummon * strong);
            double roll = RollAt;
            bool go = roll < chance;
            StapleNote(context, $"Lyla gamble (attack {hit}, effect in Main Phase 2: two cards if their set card doesn't stop her)? chance {chance:P0}" +
                                $"{(strong > 0 ? $" ({strong} strong summon(s) of ours would like their backrow gone)" : "")}, rolled {roll:0.00} -> {(go ? "gamble" : "effect first")}");
            if (go)
                _lylaGamble = (turn, $"a gamble: she hits {hit} first, then takes a spell/trap in Main Phase 2 (their set card may stop her, a similar outcome)");
            return _lylaGamble.Why;
        }

        private readonly Random _lylaRandom = new();

        /// <summary>
        /// Backrow removal: Heavy Storm when it pushes a big play through (see HeavyStormReasonAsync), Lyla on one of their
        /// Spell/Traps, MST to clear the way for a big play (committing to it). Not into a negator (Stardust).
        /// </summary>
        protected async Task<IdleCmdResponse?> TryBackrowRemovalAsync(DecisionContext<IdleCmdData> context, IdleCmdData state, int theirSpells, int ourOtherSpells)
        {
            // Heavy Storm for card advantage first. Clearing the way for a big play goes by preference (user, 2026-11-30): MST,
            // Raigeki Break, Heavy Storm, then a face-down Ryko.
            string? stormWhy = TryGetActivable(state, HeavyStorm, out _) ? await HeavyStormReasonAsync(context, theirSpells, ourOtherSpells) : null;
            bool stormForAdvantage = stormWhy?.StartsWith("card advantage") == true;
            IdleCmdResponse response;
            if (stormForAdvantage &&
                await DestructionNegatedAsync(context, HeavyStorm) == null &&
                TryActivateStaple(context, state, HeavyStorm, stormWhy!, out response, DeckRules.HeavyStorm))
                return response;
            if (theirSpells > 0 && TryGetActivable(state, LylaLightswornSorceress, out var lyla) && await LylaAttacksFirstAsync(context, state, lyla) is string attackFirst &&
                Rule(DeckRules.LylaAfterBattle))
            {
                StapleNote(context, $"Lyla's effect waits for Main Phase 2: {attackFirst}");
                Hold(LylaLightswornSorceress, MainAction.Activate, DeckRules.LylaAfterBattle);
            }
            else if (theirSpells > 0 && TryGetActivable(state, LylaLightswornSorceress, out _) &&
                await DestructionNegatedAsync(context, LylaLightswornSorceress) == null &&
                TryActivateStaple(context, state, LylaLightswornSorceress, "destroy an opponent S/T", out response, DeckRules.LylaDestroy))
                return response;
            if (theirSpells > 0 && TryGetActivable(state, MysticalSpaceTyphoon, out _) &&
                await BigPlayPendingAsync(context) is string mstPlay &&
                await DestructionNegatedAsync(context, MysticalSpaceTyphoon) == null &&
                TryActivateStaple(context, state, MysticalSpaceTyphoon, $"clear a spell/trap for a big play: {mstPlay}", out response, DeckRules.MstForBigPlay))
            {
                CommitToBigPlay(context.Header.CurrentTurn);
                return response;
            }
            if (await TryRaigekiForBigPlayAsync(context, state) is IdleCmdResponse raigeki)
                return raigeki;
            if (stormWhy != null && !stormForAdvantage &&
                await DestructionNegatedAsync(context, HeavyStorm) == null &&
                TryActivateStaple(context, state, HeavyStorm, stormWhy, out response, DeckRules.HeavyStorm))
                return response;
            return await TryRykoForBigPlayAsync(context, state);
        }

        /// <summary>Spend Raigeki Break before a major play when the target is in its way.</summary>
        protected async Task<IdleCmdResponse?> TryRaigekiForBigPlayAsync(DecisionContext<IdleCmdData> context, IdleCmdData state)
        {
            if ((DuelPhase)context.Header.CurrentPhase != DuelPhase.Main1 ||
                !TryGetActivable(state, RaigekiBreak, out var raigeki) ||
                (await GetBotHandCardsAsync()).Count == 0 ||
                await DestructionNegatedAsync(context, RaigekiBreak) != null)
                return null;

            var theirMonsters = await GetEnemyMonsterCardsAsync();
            var setMonster = theirMonsters.FirstOrDefault(card => !card.IsFaceup());
            var setBackrow = (await GetEnemySpellCardsAsync()).FirstOrDefault(card => !card.IsFaceup());
            if (setMonster.CurrentCoordinates.Location == 0 && setBackrow.CurrentCoordinates.Location == 0)
                return null;

            string? push = await BigPlayPendingAsync(context with { StateData = state });
            if (state.CanBattlePhase && context.Header.CurrentTurn > 1 && setMonster.CurrentCoordinates.Location != 0)
            {
                var attackers = (await GetBotMonsterCardsAsync())
                    .Where(card => card.IsFaceup() && card.IsAttack() && !card.Attacked).Select(card => card.Attack).ToArray();
                int life = await CurrentField.GetBotLifePoints(isOwnSide: false);
                var defenders = BoardAssessment.Defenders(theirMonsters, OpponentMemory);
                if (BoardAssessment.TurnsToWin(attackers, defenders, life, maxTurns: 1) != 1)
                {
                    foreach (var candidate in theirMonsters.Where(card => !card.IsFaceup()))
                    {
                        var remaining = BoardAssessment.Defenders(theirMonsters.Where(card => !SameZone(card, candidate)), OpponentMemory);
                        if (BoardAssessment.TurnsToWin(attackers, remaining, life, maxTurns: 1) != 1)
                            continue;
                        PendingBigPlayCards.Clear();
                        return Clear(candidate, "clearing their set monster opens a lethal attack");
                    }
                }
            }

            if (push == null)
                return null;
            if (setBackrow.CurrentCoordinates.Location != 0 && !TryGetActivable(state, MysticalSpaceTyphoon, out _))
                return Clear(setBackrow, push);
            if (state.CanBattlePhase && theirMonsters.Count == 1 && setMonster.CurrentCoordinates.Location != 0)
                return Clear(setMonster, push);
            return null;

            IdleCmdResponse Clear(DynamicCard target, string why)
            {
                PlanTarget(context.Header.CurrentTurn, target, theirs: true);
                CommitToBigPlay(context.Header.CurrentTurn);
                string kind = target.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone ? "set monster" : "set spell/trap";
                StapleNote(context, $"Raigeki Break clears their {kind} for a big play: {why}");
                return raigeki.MainActivateFromIndex();
            }
        }
    }
}
