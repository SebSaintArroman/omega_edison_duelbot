using BotTest.Game.AI.Brains;
using DuelSim.Engine;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Search
{
    /// <summary>
    /// The MCTS rollout policy for the opponent's side (our side is played by our own brain twin when there is one): plays
    /// like a loose but sensible player. Plays cards more often than not, attacks only into what it beats (or directly),
    /// aims removal at the strongest card, pays costs with the weakest, revives and searches the strongest, puts beaters in
    /// attack position, and springs traps mostly when an attack comes. Random among what's left, so lines still vary.
    /// </summary>
    internal static class MctsPolicy
    {
        /// <summary>What the policy remembers within one line.</summary>
        internal sealed class LineState
        {
            public readonly int[] IdleActions = new int[2];
            /// <summary>ATK of the monster attacking now (the selected attacker from the last battle prompt).</summary>
            public int AttackerAtk;
            /// <summary>ATK of the other monsters that could still attack this Battle Phase (from the same battle prompt).</summary>
            public List<int> OtherAttackers = new();
        }

        /// <summary>A face-down monster's assumed strength (unknown: an average set monster).</summary>
        [Tunable("A face-down monster's assumed strength (unknown: an average set monster).", Section = "Search")]
        private static readonly Tuned<int> UnknownStrength = new(1500);

        // The engine offers legal chains, even if paying for removal can only hit our own cards.
        internal static bool CanActivateRemoval(DuelHost host, int player, DynamicCard card)
        {
            int id = card.ID;
            bool destroyCard = SearchHost.Is(id, RaigekiBreak);
            bool bounceMonster = SearchHost.Is(id, CompulsoryEvacuationDevice);
            bool destroyBackrow = SearchHost.Is(id, MysticalSpaceTyphoon) || SearchHost.Is(id, DustTornado);
            if (!destroyCard && !bounceMonster && !destroyBackrow)
                return true;

            var at = card.CurrentCoordinates;
            if (destroyCard && !CardRules.ReactiveTrapMayActivate(RaigekiBreak, host.TurnPlayer == player,
                    (DuelPhase)host.Phase, host.Doomed(player, at.Location, at.Sequence), host.IsOpponentAttacking(player)))
                return false;

            var other = host.Summary(1 - player);
            if (!destroyBackrow && other.Monsters.Count > 0)
                return true;
            if (!bounceMonster && other.SpellCodes.Any(spell => !spell.FaceUp ||
                    (SearchHost.Type(spell.Code) & (int)(CardType.Continuous | CardType.Field | CardType.Equip)) != 0))
                return true;

            // Compulsory can save its controller's monster from an effect or a losing battle.
            if (!bounceMonster)
                return false;
            if (EndangeredBattler(host, player) != null)
                return true;
            for (int zone = 0; zone < 7; zone++)
                if (host.Doomed(player, (int)CardLocation.MonsterZone, zone) &&
                    host.CardAt(player, 0, (int)CardLocation.MonsterZone, zone) != null)
                    return true;
            return false;
        }

        internal static HashSet<int> BlockedRemovalActivations(DuelHost? host, int player, DynamicCard[]? activable, bool futureFusion = false)
        {
            var blocked = new HashSet<int>();
            if (host != null && activable != null)
                foreach (var card in activable)
                    if (!CanUseRemoval(host, player, card, futureFusion) && card.ActionActivateIndex is { } activations)
                        foreach (var activation in activations)
                            blocked.Add(activation.ActionIndex);
            return blocked;
        }

        // Their face-down traps and quick-plays aren't played in the lines (user, 2026-12-08): they're priced (BoardEvaluator).
        private static bool StaysDown(DuelHost host, int player, DynamicCard card) =>
            player == 1 && host.TheirSetCardsStayDown && card.CurrentCoordinates.Location == (byte)CardLocation.SpellZone &&
            (card.Position & 0xA) != 0 && (card.Type & 0x10004) != 0;

        private static bool CanUseRemoval(DuelHost host, int player, DynamicCard card, bool futureFusion, int description = 0) =>
            !StaysDown(host, player, card) &&
            DestructionTargets.CanActivate(host, player, card.ID, futureFusion, description) &&
            (player == 0 || CanActivateRemoval(host, player, card));

        internal static List<int> ChainChoices(DuelHost? host, int player, DynamicCard[] offered, bool forced, bool futureFusion = false,
            int[]? descriptions = null)
        {
            var indices = Enumerable.Range(0, offered.Length);
            if (host == null)
                return indices.ToList();
            var choices = indices.Where(i => CanUseRemoval(host, player, offered[i], futureFusion,
                descriptions != null && i < descriptions.Length ? descriptions[i] : 0)).ToList();
            if (player == 1 && host.InDamageStep && host.BattlingCards(player) is { Own: { } battler, Opponent: var other })
            {
                var boosts = choices.Where(i => IsHandBattleBoost(offered[i])).ToList();
                if (boosts.Count > 0)
                {
                    var useful = UsefulHandBoosts(host, player, offered, boosts, battler, other);
                    choices.RemoveAll(i => boosts.Contains(i) && !useful.Contains(i));
                }
            }
            // A forced prompt can include optional quick effects alongside a mandatory effect.
            // Keep legal responses available if the engine requires a choice and every card was filtered.
            return forced && choices.Count == 0 ? indices.ToList() : choices;
        }

        internal static bool IsUsefulRemovalTarget(DuelHost host, int player, int hint, DynamicCard target)
        {
            var at = target.CurrentCoordinates; // Controllers in a prompt are already relative to the chooser.
            if (at.Location is not ((byte)CardLocation.MonsterZone or (byte)CardLocation.SpellZone))
                return false;
            if (at.Controller != 0)
                return true;
            if (hint != (int)DHint.RTOHAND || at.Location != (byte)CardLocation.MonsterZone)
                return false;
            return host.Doomed(player, at.Location, at.Sequence) ||
                EndangeredBattler(host, player)?.CurrentCoordinates.Sequence == at.Sequence;
        }

        private static DynamicCard? EndangeredBattler(DuelHost host, int player)
        {
            if (!host.IsOpponentAttacking(player) ||
                host.BattlingCards(player) is not { Own: { } defender, Opponent: { } attacker })
                return null;
            bool wouldBeDestroyed = (defender.Position & 0x1) != 0
                ? attacker.Attack > 0 && attacker.Attack >= defender.Attack
                : attacker.Attack > defender.Defense;
            return wouldBeDestroyed ? defender : null;
        }

        internal const string ChariotReason = "War Chariot negates our monster's effect";

        // Cheap tactical checks at the engine's actual prompts, shared by tree and rollout play.
        internal static (byte[] Packet, string Reason)? OpponentTactic(Prompt prompt, DuelHost host, LineState line,
            BoardEvaluator evaluator)
        {
            if (prompt.Player != 1)
                return null;
            const int player = 1;
            int opponentLp = host.LifePoints(0);
            switch (prompt.Data)
            {
                case IdleCmdData { CanBattlePhase: true } idle:
                {
                    var defending = host.Summary(0);
                    if (defending.Monsters.Any(m => !m.FaceUp))
                        break;
                    var own = host.Summary(player);
                    var attackers = own.Monsters.Where(m => m.FaceUp && m.AttackPosition && m.Attack > 0)
                        .Select(m => m.Attack).ToList();
                    var defenders = VisibleDefenders(defending);
                    if (LethalPlan(attackers, defenders, opponentLp, fixedFirst: false) != null)
                        return (SearchActions.Packet((int)MainAction.ToBattlePhase, 0), "enter battle for lethal");
                    // On an open Main Phase prompt, a legal change from defence can itself complete lethal.
                    foreach (var card in idle.ReposableCards ?? Array.Empty<DynamicCard>())
                    {
                        if ((card.Position & 0x4) == 0 || card.Attack <= 0 ||
                            card.ActionIndex is not { Length: > (int)MainAction.Repos } indices)
                            continue;
                        attackers.Add(card.Attack);
                        bool lethal = LethalPlan(attackers, defenders, opponentLp, fixedFirst: false) != null;
                        attackers.RemoveAt(attackers.Count - 1);
                        if (lethal)
                            return (SearchActions.Packet((int)MainAction.Repos, indices[(int)MainAction.Repos]), "switch to attack for lethal");
                    }
                    foreach (var card in idle.SummonableCards ?? Array.Empty<DynamicCard>())
                        if (card.Level is > 0 and <= 4 && card.Attack > 0 &&
                            card.ActionIndex is { Length: > (int)MainAction.Summon } indices && LethalWith(card.Attack))
                            return (SearchActions.Packet((int)MainAction.Summon, indices[(int)MainAction.Summon]), "Normal Summon for lethal");
                    foreach (var card in idle.ActivableCards ?? Array.Empty<DynamicCard>())
                        if (card.CurrentCoordinates.Location == (byte)CardLocation.Grave &&
                            SearchHost.Is(card.ID, BlackwingVayuTheEmblemOfHonor) &&
                            card.ActionActivateIndex is { Length: > 0 } activations &&
                            VayuAttacks(own.GraveCodes, host.ExtraDeckCodes(player)).Any(LethalWith))
                            return (SearchActions.Packet((int)MainAction.Activate, activations[0].ActionIndex), "use Vayu to complete lethal");
                    break;

                    bool LethalWith(int attack)
                    {
                        attackers.Add(attack);
                        bool lethal = LethalPlan(attackers, defenders, opponentLp, fixedFirst: false) != null;
                        attackers.RemoveAt(attackers.Count - 1);
                        return lethal;
                    }
                }
                case BattleCmdData battle:
                {
                    var defending = host.Summary(0);
                    if (defending.Monsters.All(m => m.FaceUp) && LethalAttack(battle, defending, line) is { } attack)
                        return (attack, "attack for lethal");
                    break;
                }
                case SelectCardData { SelectionHint: (int)DHint.ATTACKTARGET, SelectableCards: { Length: > 0 } cards }
                    when cards.All(c => (c.Position & 0x5) != 0) && LethalTarget(cards, line, opponentLp) is { } lethal:
                    return (new byte[] { 1, (byte)lethal[0] }, "choose the lethal attack target");
                case SelectPositionData position when position.Positions?.Contains((byte)CardPosition.FaceUpAttack) == true:
                {
                    int atk = SearchHost.Cards.Get(position.CardID)?.Attack ?? 0;
                    // Gorz's token has variable printed ATK. In its summon window it copies the direct hit.
                    if (position.CardID == EmissaryOfDarknessToken && host.BattlingCards(player).Opponent is { } gorzAttacker)
                        atk = gorzAttacker.Attack;
                    var attackers = host.Summary(player).Monsters.Where(m => m.FaceUp && m.AttackPosition && m.Attack > 0)
                        .Select(m => m.Attack).ToList();
                    if (atk > 0)
                    {
                        attackers.Add(atk);
                        if (LethalPlan(attackers, VisibleDefenders(host.Summary(0)), opponentLp, fixedFirst: false) != null)
                            return (new byte[] { (byte)CardPosition.FaceUpAttack }, "summon in attack for lethal");
                    }
                    break;
                }
                // The one set card of theirs that fires in the lines (user, 2026-12-08): a War Chariot we know negates our first
                // monster effect worth negating. A price can't undo what the line would go on to do with the effect (Black Rose).
                case SelectChainData { Forced: false, SelectableCards: { } offered } when host.TheirSetCardsStayDown &&
                    host.PendingChainEffects is { Count: > 0 } links && links[^1] is { Player: 0 } link &&
                    (SearchHost.Type(link.Code) & 0x1) != 0 && evaluator.WorthTheirNegation(link.Code) &&
                    Array.FindIndex(offered, card => SearchHost.Is(card.ID, GladiatorBeastWarChariot)) is var chariot and >= 0:
                    return (BitConverter.GetBytes(chariot), ChariotReason);
                case SelectChainData { Forced: false, SelectableCards: { } offered } when host.InDamageStep:
                {
                    var (own, other) = host.BattlingCards(player);
                    if (GorzThreatensLethal(host, other, opponentLp))
                    {
                        int gorz = Array.FindIndex(offered, card => SearchHost.Is(card.ID, GorzTheEmissaryOfDarkness));
                        if (gorz >= 0)
                            return (BitConverter.GetBytes(gorz), "summon Gorz for a lethal counterattack");
                    }
                    if (own is not { } battler)
                        break;
                    var boosts = Enumerable.Range(0, offered.Length).Where(i => IsHandBattleBoost(offered[i])).ToList();
                    if (boosts.Count == 0)
                        break;
                    var useful = UsefulHandBoosts(host, player, offered, boosts, battler, other);
                    if (useful.Count > 0)
                        return (BitConverter.GetBytes(useful.Min()), "use the hand boost that wins combat");
                    break;
                }
                case SelectEffectYnData effect when SearchHost.Is(effect.EffectCard.ID, GorzTheEmissaryOfDarkness) &&
                    GorzThreatensLethal(host, host.BattlingCards(player).Opponent, opponentLp):
                    return (new byte[] { 1 }, "summon Gorz for a lethal counterattack");
                // Holding back doesn't protect us from a face-down Ryko: they Flip Summon it themselves and take a card
                // (user, 2026-12-11). Their idle moves are too many for the tree to find this reliably.
                case SelectYesNoData when host.ResolvingChainEffect is { Player: 1 } resolving &&
                    DeckBotBrain.FlipHitsACard(resolving.Code) && WeHaveACard():
                    return (new byte[] { 1 }, "use the flip effect on our card");
            }
            // Their Gladiator Beasts' Battle Phase effects (the tag-out, and what the tag-in brings) are always used
            // (user, 2026-12-11: "I will 100% always tag out"). Left to chance they fired a quarter of the time. Not
            // responses to a card: only with nothing on the chain.
            if (host.Phase is >= (int)DuelPhase.BattleStart and <= (int)DuelPhase.Battle && host.PendingChainEffects.Count == 0)
            {
                if (prompt.Data is SelectChainData { SelectableCards: { } ready } &&
                    Array.FindIndex(ready, TheirGladiatorOnField) is var tag and >= 0)
                    return (BitConverter.GetBytes(tag), "use the Gladiator Beast's effect");
                if (prompt.Data is SelectEffectYnData asked && TheirGladiatorOnField(asked.EffectCard))
                    return (new byte[] { 1 }, "use the Gladiator Beast's effect");

                static bool TheirGladiatorOnField(DynamicCard card) =>
                    card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone && CardRules.IsGladiatorBeast(card.ID);
            }
            if (prompt.Data is IdleCmdData flips && WeHaveACard())
                foreach (var card in flips.ReposableCards ?? Array.Empty<DynamicCard>())
                    if (card.ID > 0 && (card.Position & 0xA) != 0 && card.ActionIndex is { Length: > (int)MainAction.Repos } at &&
                        DeckBotBrain.FlipHitsACard(card.ID))
                        return (SearchActions.Packet((int)MainAction.Repos, at[(int)MainAction.Repos]), "Flip Summon to hit our card");
            return null;

            bool WeHaveACard()
            {
                var us = host.Summary(0);
                return us.Monsters.Count > 0 || us.SetSpells + us.FaceUpSpells > 0;
            }
        }

        private static bool GorzThreatensLethal(DuelHost host, DynamicCard? attacker, int lp) =>
            host.IsDirectAttack && attacker is { Attack: > 0 } card &&
            LethalPlan(new List<int> { 2700, card.Attack }, VisibleDefenders(host.Summary(0)), lp, fixedFirst: false) != null;

        private static bool IsHandBattleBoost(DynamicCard card) =>
            card.CurrentCoordinates.Location == (byte)CardLocation.Hand &&
            (SearchHost.Is(card.ID, Honest) || SearchHost.Is(card.ID, BlackwingKalutTheMoonShadow));

        private static IEnumerable<int> VayuAttacks(IEnumerable<int> grave, IEnumerable<int> extra)
        {
            var levels = grave.Select(SearchHost.Cards.Get).Where(c => c != null &&
                (c.Type & (int)(CardType.Monster | CardType.Tuner)) == (int)CardType.Monster &&
                c.SetCodes().Any(code => (code & 0xfff) == 0x33)).Select(c => c!.Level + 1).ToHashSet();
            return extra.Select(SearchHost.Cards.Get).Where(c => c != null && levels.Contains(c.Level) &&
                (c.Type & (int)CardType.Synchro) != 0 && c.SetCodes().Any(code => (code & 0xfff) == 0x33)).Select(c => c!.Attack);
        }

        private static HashSet<int> UsefulHandBoosts(DuelHost host, int player, DynamicCard[] offered, List<int> boosts,
            DynamicCard battler, DynamicCard? other)
        {
            int pending = host.PendingChainEffects.Where(effect => effect.Player == player)
                .Sum(effect => CardRules.AttackBoost(effect.Code, effect.Location, battler, other));
            var effects = boosts.Select(i => (Index: i, offered[i].ID, Location: (int)offered[i].CurrentCoordinates.Location));
            var useful = CardRules.AllowedAttackBoosts(effects, battler, other, host.IsDirectAttack, host.TurnPlayer == player,
                host.LifePoints(1 - player), pending);
            if (useful.Count == 0 && other is { } target && (battler.Position & 0x1) != 0 &&
                (target.Position & 0x1) != 0 && !host.Doomed(player, battler.CurrentCoordinates.Location, battler.CurrentCoordinates.Sequence))
                useful = CardRules.MinimumAttackBoosts(effects.Select(e =>
                    (e.Index, CardRules.AttackBoost(e.ID, e.Location, battler, other))),
                    target.Attack - battler.Attack - pending - host.LifePoints(player) + 1);
            return useful;
        }

        public static byte[] Answer(Prompt prompt, Random rng, LineState line, DuelHost host, bool futureFusion = false)
        {
            switch (prompt.Data)
            {
                case IdleCmdData idle:
                {
                    var choices = SearchActions.Idle(idle);
                    var blocked = BlockedRemovalActivations(host, prompt.Player, idle.ActivableCards, futureFusion);
                    var plays = new List<(SearchActions.Choice<IdleCmdResponse> Choice, double Weight)>();
                    bool canSummon = (idle.SummonableCards?.Length ?? 0) > 0;
                    // Played sensibly, cheaply: summons that beat the other side's board first, no pointless
                    // position changes, summons before battle. The other side's board: its strongest face-up
                    // attack-position monster and its weakest defender.
                    var other = host.Summary(1 - prompt.Player).Monsters;
                    int theirBest = other.Where(m => m.FaceUp && m.AttackPosition).Select(m => m.Attack).DefaultIfEmpty(0).Max();
                    int theirWeakest = other.Count == 0 ? -1
                        : other.Select(m => Strength(m.FaceUp, m.AttackPosition, m.Attack, m.Defense)).Min();
                    DynamicCard CardFor(DynamicCard[]? cards, MainAction action, ushort index) =>
                        (cards ?? Array.Empty<DynamicCard>()).FirstOrDefault(card => card.ActionIndex is { } ix && ix.Length > (int)action && ix[(int)action] == index);
                    double SummonWeight(DynamicCard card) =>
                        card.ID > 0 && (theirWeakest < 0 || card.Attack > theirWeakest) ? 5 : 3; // it can attack something (or directly)
                    double ReposWeight(DynamicCard card)
                    {
                        if ((card.Position & 0xA) != 0)
                            return 1; // face-down: a Flip Summon
                        bool attacking = (card.Position & 0x1) != 0;
                        if (!attacking)
                            return theirWeakest < 0 || card.Attack > theirWeakest ||
                                prompt.Player != 0 && other.Any(m => m.FaceUp && m.AttackPosition && card.Attack == m.Attack) ? 1 : 0;
                        return card.Attack < theirBest && card.Defense > card.Attack ? 0.5 : 0; // to defence: only when it would lose and DEF is better
                    }
                    bool summonOnOffer = false;
                    if (line.IdleActions[prompt.Player]++ < 12)
                    {
                        foreach (var c in choices)
                        {
                            double w = c.Response.Action switch
                            {
                                MainAction.Summon => SummonWeight(CardFor(idle.SummonableCards, MainAction.Summon, c.Response.Index)),
                                MainAction.SpSummon => SummonWeight(CardFor(idle.SpecialSummonableCards, MainAction.SpSummon, c.Response.Index)),
                                MainAction.Activate => blocked.Contains(c.Response.Index) ? 0 : 3,
                                MainAction.SetMonster => canSummon ? 0.3 : 1,
                                // Our sets share one weight: the set window is one move, however many cards could be set.
                                MainAction.SetSpell => 0.8 / (prompt.Player == 0 ? Math.Max(1, choices.Count(o => o.Response.Action == MainAction.SetSpell)) : 1),
                                MainAction.Repos => ReposWeight(CardFor(idle.ReposableCards, MainAction.Repos, c.Response.Index)),
                                _ => 0,
                            };
                            if (w > 0)
                                plays.Add((c, w));
                            summonOnOffer |= w > 0 && c.Response.Action is MainAction.Summon or MainAction.SpSummon;
                        }
                    }
                    // Summons come before battle: going to battle with a summon still on offer is rare.
                    if (idle.CanBattlePhase)
                        plays.Add((choices.First(c => c.Key == "battle"), summonOnOffer ? 0.3 : 2));
                    else if (idle.CanEndPhase)
                        plays.Add((choices.First(c => c.Key == "end"), 1));
                    if (plays.Count == 0)
                        return prompt.Fallbacks.FirstOrDefault() ?? SearchActions.Packet((int)MainAction.ToEndPhase, 0);
                    double r = rng.NextDouble() * plays.Sum(p => p.Weight);
                    foreach (var (choice, weight) in plays)
                        if ((r -= weight) <= 0)
                            return SearchActions.Packet(choice.Response);
                    return SearchActions.Packet(plays[^1].Choice.Response);
                }
                case BattleCmdData battle:
                {
                    var choices = SearchActions.Battle(battle);
                    var attackers = (battle.AttackableCards ?? Array.Empty<DynamicCard>())
                        .Where(card => card.ActionIndex is { Length: > (int)BattleAction.Attack }).ToList();
                    if (attackers.Count > 0)
                    {
                        var defending = host.Summary(1 - prompt.Player);
                        var defenders = defending.Monsters.Select(m => new Defender(Strength(m.FaceUp, m.AttackPosition, m.Attack, m.Defense), m.AttackPosition)).ToList();
                        if (LethalAttack(battle, defending, line) is { } lethal)
                            return lethal;
                        // Use a smaller attacker to probe a lone set monster and save the biggest to beat
                        // anything it brings out. Against a visible board, lead with the strongest useful attack.
                        var worth = attackers.Where(a => defenders.Count == 0 || defenders.Any(d => a.Attack > d.Strength))
                            .OrderByDescending(a => a.Attack).ToList();
                        bool probe = defending.Monsters is [{ FaceUp: false }];
                        var chosen = worth.Count == 0 ? attackers[0] : probe ? worth[^1] : worth[0];
                        if (rng.NextDouble() < (worth.Count > 0 ? 0.95 : 0.1))
                            return Attack(line, battle, chosen);
                    }
                    var blocked = BlockedRemovalActivations(host, prompt.Player, battle.ActivableCards, futureFusion);
                    var activate = choices.Where(c => c.Response.Action == BattleAction.Activate && !blocked.Contains(c.Response.Index)).ToList();
                    if (activate.Count > 0 && rng.NextDouble() < 0.2)
                        return SearchActions.Packet(activate[rng.Next(activate.Count)].Response);
                    var leave = choices.FirstOrDefault(c => c.Key == "main2") ?? choices.FirstOrDefault(c => c.Key == "end");
                    return leave != null ? SearchActions.Packet(leave.Response) : SearchActions.Packet((int)BattleAction.ToEndPhase, 0);
                }
                case SelectChainData chain:
                {
                    var offered = chain.SelectableCards ?? Array.Empty<DynamicCard>();
                    var choices = ChainChoices(host, prompt.Player, offered, chain.Forced, futureFusion, chain.Descriptions);
                    // A hand effect during an attack (Honest, Kalut): the reason they hold it, so nearly always.
                    if (host.AttackPending && !chain.Forced)
                    {
                        int handPick = choices.FindIndex(i => offered[i].CurrentCoordinates.Location == (byte)CardLocation.Hand);
                        if (handPick >= 0 && rng.NextDouble() < 0.9)
                            return BitConverter.GetBytes(choices[handPick]);
                    }
                    double chance = host.AttackPending ? 0.6 : 0.25;
                    if (choices.Count > 0 && (chain.Forced || rng.NextDouble() < chance))
                        return BitConverter.GetBytes(choices[rng.Next(choices.Count)]);
                    return BitConverter.GetBytes(chain.Forced ? 0 : -1);
                }
                case SelectEffectYnData effect when !DestructionTargets.CanActivate(host, prompt.Player, effect.EffectCard.ID, futureFusion,
                    effect.Description):
                    return new byte[] { 0 };
                case SelectEffectYnData:
                    return new byte[] { (byte)(rng.NextDouble() < 0.8 ? 1 : 0) };
                case SelectYesNoData:
                    return new byte[] { (byte)rng.Next(2) };
                case SelectOptionData option:
                    return BitConverter.GetBytes(rng.Next(Math.Max(1, option.Options?.Length ?? 1)));
                case SelectPositionData position:
                {
                    var options = position.Positions ?? Array.Empty<byte>();
                    if (options.Length == 0)
                        break;
                    var record = SearchHost.Cards.Get(position.CardID);
                    bool beater = record == null || record.Attack >= 1600 || record.Attack >= record.RealDefense;
                    byte wanted = beater ? (byte)0x1 : (byte)0x4;
                    byte pick = options.Contains(wanted) && rng.NextDouble() < 0.9 ? wanted : options[rng.Next(options.Length)];
                    return new[] { pick };
                }
                case SelectCardData select:
                {
                    var cards = select.SelectableCards ?? Array.Empty<DynamicCard>();
                    if (select.SelectionHint == (int)DHint.ATTACKTARGET)
                        return AttackTarget(cards, line, host.LifePoints(1 - prompt.Player), rng);
                    if (prompt.Player != 0 && select.Minimum == 1 && select.Maximum == 1 &&
                        select.SelectionHint is (int)DHint.DESTROY or (int)DHint.RTOHAND)
                    {
                        var useful = Enumerable.Range(0, cards.Length)
                            .Where(i => IsUsefulRemovalTarget(host, prompt.Player, select.SelectionHint, cards[i])).ToList();
                        if (useful.Count > 0)
                        {
                            byte chosen = Picks(useful.Select(i => cards[i]).ToArray(), 1, 1, rng)[1];
                            return new byte[] { 1, (byte)useful[chosen] };
                        }
                    }
                    return Picks(cards, select.Minimum, select.Maximum, rng);
                }
                case SelectTributeData tribute:
                    // Tributes: the weakest of ours (Picks orders our field cards weakest first).
                    return Picks(tribute.SelectableCards ?? Array.Empty<DynamicCard>(), tribute.Minimum, tribute.Minimum, rng);
                case SelectUnselectCardData unselect:
                {
                    var cards = unselect.SelectableCards ?? Array.Empty<DynamicCard>();
                    if (cards.Length == 0 || (unselect.Minimum == 0 && rng.NextDouble() < 0.5))
                        return new byte[] { 0 };
                    return new byte[] { 1, Picks(cards, 1, 1, rng)[1] };
                }
            }
            // Sums, zones, counters, sorting, announcements: the safe default answer.
            return prompt.Fallbacks.FirstOrDefault() ?? Array.Empty<byte>();
        }

        /// <summary>What a monster takes to beat in battle (a face-down one: an average set monster).</summary>
        private static int Strength(bool faceUp, bool attackPosition, int attack, int defense) =>
            !faceUp ? UnknownStrength : attackPosition ? attack : defense;

        private static int Strength(DynamicCard card) =>
            Strength((card.Position & 0x5) != 0, (card.Position & 0x3) != 0, card.Attack, card.Defense);

        private readonly record struct Defender(int Strength, bool AttackPosition, bool BouncesAttacker = false);

        private static List<Defender> VisibleDefenders(SideSummary defending) =>
            defending.Monsters.Select(m => new Defender(Strength(m.FaceUp, m.AttackPosition, m.Attack, m.Defense),
                m.FaceUp && m.AttackPosition, m.FaceUp && !m.Negated && BoardAssessment.KnownAttackerBouncers.ContainsKey(m.Code))).ToList();

        private const int Direct = -1, Idle = -2;

        internal static bool CanDealLethal(List<int> attackers, List<BoardAssessment.Defender> defenders, int lp) =>
            LethalPlan(attackers, defenders.Select(d => new Defender(d.Power, d.AttackPosition, d.BouncesAttacker)).ToList(),
                lp, fixedFirst: false) != null;

        /// <summary>The attack declared now: its ATK, and the other attackers still to come (for the lethal check at the target pick).</summary>
        internal static void NoteAttacker(LineState line, BattleCmdData battle, DynamicCard attacker)
        {
            line.AttackerAtk = attacker.Attack;
            line.OtherAttackers = (battle.AttackableCards ?? Array.Empty<DynamicCard>())
                .Where(card => !(card.CurrentCoordinates.Sequence == attacker.CurrentCoordinates.Sequence &&
                                 card.CurrentCoordinates.Location == attacker.CurrentCoordinates.Location))
                .Select(card => card.Attack).ToList();
        }

        private static byte[] Attack(LineState line, BattleCmdData battle, DynamicCard attacker)
        {
            NoteAttacker(line, battle, attacker);
            BattleCmdResponse response = (BattleAction.Attack, (ushort)attacker.ActionIndex![(int)BattleAction.Attack]);
            return SearchActions.Packet(response);
        }

        private static byte[]? LethalAttack(BattleCmdData battle, SideSummary defending, LineState line)
        {
            var attackers = (battle.AttackableCards ?? Array.Empty<DynamicCard>())
                .Where(card => card.ActionIndex is { Length: > (int)BattleAction.Attack } &&
                    (defending.Monsters.Count > 0 || card.CanDirectAttack)).ToList();
            if (LethalPlan(attackers.Select(a => a.Attack).ToList(), VisibleDefenders(defending), defending.LifePoints,
                    fixedFirst: false) is not { } plan)
                return null;
            int pick = Array.FindIndex(plan, i => i >= 0);
            if (pick < 0)
                pick = Array.FindIndex(plan, i => i == Direct);
            return pick >= 0 && (plan[pick] != Direct || attackers[pick].CanDirectAttack)
                ? Attack(line, battle, attackers[pick]) : null;
        }

        private static int[]? LethalTarget(DynamicCard[] cards, LineState line, int lp) =>
            LethalPlan(new[] { line.AttackerAtk }.Concat(line.OtherAttackers).ToList(),
                cards.Select(card => new Defender(Strength(card), (card.Position & 0x1) != 0,
                    (card.Position & 0x5) != 0 && BoardAssessment.KnownAttackerBouncers.ContainsKey(card.ID))).ToList(),
                lp, fixedFirst: true);

        /// <summary>
        /// A way for these attackers to deal at least <paramref name="lp"/> this Battle Phase: for each attacker the defender
        /// it attacks (an index), <see cref="Direct"/> or <see cref="Idle"/>; null when there's none. Direct hits need every
        /// defender cleared by the others; a clear needs the attacker to beat it (a tie with an attack-position monster clears
        /// both); attack-position monsters it beats take the difference as damage. With <paramref name="fixedFirst"/> the first
        /// attacker is attacking now and must take a defender. Face-down monsters count as an average set monster (the
        /// attacker doesn't know them).
        /// </summary>
        private static int[]? LethalPlan(List<int> atks, List<Defender> defenders, int lp, bool fixedFirst)
        {
            if (atks.Sum() < lp || atks.Count > 6 || defenders.Count > 7)
                return null;
            var plan = new int[atks.Count];
            var taken = new bool[defenders.Count];
            bool Try(int i, int damage, int cleared)
            {
                if (i == atks.Count)
                {
                    int direct = 0;
                    for (int k = 0; k < atks.Count; k++)
                        if (plan[k] == Direct)
                            direct += atks[k];
                    return (direct == 0 || cleared == defenders.Count) && damage + direct >= lp;
                }
                for (int d = 0; d < defenders.Count; d++)
                {
                    if (taken[d])
                        continue;
                    var def = defenders[d];
                    bool beats = def.BouncesAttacker || atks[i] > def.Strength || def.AttackPosition && atks[i] == def.Strength;
                    if (!beats)
                        continue;
                    taken[d] = true;
                    plan[i] = d;
                    if (Try(i + 1, damage + (def.AttackPosition && !def.BouncesAttacker ? atks[i] - def.Strength : 0), cleared + 1))
                        return true;
                    taken[d] = false;
                }
                if (i == 0 && fixedFirst)
                    return false;
                plan[i] = Direct;
                if (Try(i + 1, damage, cleared))
                    return true;
                plan[i] = Idle;
                return Try(i + 1, damage, cleared);
            }
            return Try(0, 0, 0) ? plan : null;
        }

        /// <summary>
        /// The attack target: the one that keeps a lethal line going when there is one, else the most valuable monster the
        /// attacker beats, else the one that hurts least.
        /// </summary>
        private static byte[] AttackTarget(DynamicCard[] cards, LineState line, int lp, Random rng)
        {
            if (cards.Length == 0)
                return new byte[] { 0 };
            int attackerAtk = line.AttackerAtk;
            var lethal = LethalTarget(cards, line, lp);
            if (lethal != null)
                return new byte[] { 1, (byte)lethal[0] };
            int best = 0;
            double bestValue = double.NegativeInfinity;
            for (int i = 0; i < cards.Length; i++)
            {
                int strength = Strength(cards[i]);
                bool faceUp = (cards[i].Position & 0x5) != 0;
                double value = attackerAtk > strength ? 1000 + (faceUp ? cards[i].Attack : 500) : -(strength - attackerAtk);
                value += rng.NextDouble() * 50; // ties at random
                if (value > bestValue)
                {
                    bestValue = value;
                    best = i;
                }
            }
            return new byte[] { 1, (byte)best };
        }

        /// <summary>
        /// Card picks for effects: their cards strongest first (removal), our field cards weakest first (costs,
        /// tributes), our cards elsewhere strongest first (revive, search). Mostly the top of that order, sometimes random.
        /// </summary>
        private static byte[] Picks(DynamicCard[] cards, int min, int max, Random rng)
        {
            int count = cards.Length;
            if (count == 0)
                return new byte[] { 0 };
            min = Math.Clamp(min, 0, count);
            max = Math.Clamp(Math.Max(min, max), 1, count);
            int take = min == max ? min : min == 0 ? (rng.NextDouble() < 0.7 ? 1 : 0) : min;
            if (take == 0)
                return new byte[] { 0 };
            double Order(DynamicCard c)
            {
                var at = c.CurrentCoordinates;
                bool onField = at.Location is (byte)CardLocation.MonsterZone or (byte)CardLocation.SpellZone;
                double strength = (c.Position & 0x5) != 0 || !onField ? c.Attack : UnknownStrength;
                if (at.Controller != 0)
                    return -strength - (onField ? 500 : 0);
                return onField ? strength : -strength;
            }
            var order = Enumerable.Range(0, count).ToList();
            if (rng.NextDouble() < 0.8)
                order = order.OrderBy(i => Order(cards[i]) + rng.NextDouble()).ToList();
            else
                order = order.OrderBy(_ => rng.Next()).ToList();
            var picks = order.Take(take).Select(i => (byte)i).ToList();
            picks.Insert(0, (byte)picks.Count);
            return picks.ToArray();
        }
    }
}
