using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Monster zone placement. Omega ignores which attacker we declare and always attacks with the first monster in
    /// AttackableCards (lowest zone first; Omega's developer confirmed 2026-11-24 it can't be fixed on their side). But it
    /// does honour the zone we pick (since the wrapper sends a zone bitmask, BotStateDispatcher.HandleSelectPlaceAsync), so
    /// summon each monster into the zone that puts our board in the order we'd want to attack in:
    ///  - into opponent monsters: monsters with a "destroys a monster by battle" effect first (Goyo takes the biggest
    ///    thing it beats), then largest first, so the smaller ones are left for direct hits;
    ///  - into an empty field: smallest first (a hand trap spends itself on the least valuable attacker), AttackLast
    ///    cards (e.g. Chaos Sorcerer) after the rest;
    ///  - monsters that won't attack (weak, set face-down) at the back, so they never block the order.
    /// The order is judged from the board when the monster is summoned. Whether the server put it where we asked is
    /// checked at the next decision and logged.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        // Text of a monster with an effect when it destroys a monster by battle (Goyo Guardian, ...).
        private static readonly System.Text.RegularExpressions.Regex BattleDestroyEffectText = new(
            @"destroys (an|a|your) (opponent's )?monster by battle",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// ATK a monster will attack with this turn. Card Trooper (any deck) is planned at 1900: it mills in the priority
        /// window right after the summon. Deck brains can adjust further.
        /// </summary>
        protected virtual int PlacementAttack(int cardId, int attack) =>
            cardId == CardId.CardTrooper ? Math.Max(attack, 1900) : attack;

        private (int CardId, int Zone, int Turn)? _pendingPlacement;

        public override async Task<int> OnSelectPlaceAsync(DecisionContext<SelectPlaceData> context, CancellationToken ct = default)
        {
            var state = context.StateData;
            if (state.Player != 0 || state.Location != (short)CardLocation.MonsterZone)
                return await base.OnSelectPlaceAsync(context, ct);
            var free = Enumerable.Range(0, 5).Where(seq => (state.Filter & (1 << seq)) != 0).ToList();
            if (free.Count <= 1 || state.CardID <= 0)
                return BotActionUtilities.BuildZoneResponse(0, (byte)CardLocation.MonsterZone, (byte)DefaultZone(free));

            // Simulated summons use the live placement rule. Their zone fixes their place in the attack order too.
            if (!IsSearchTwin)
                await PrepareContextAsync(context, ct);
            var own = (await GetBotMonsterCardsAsync()).Where(card => card.ID > 0).ToList();
            var enemy = await GetEnemyMonsterCardsAsync();
            int oppLp = await CurrentField.GetBotLifePoints(isOwnSide: false);
            bool intoMonsters = enemy.Count > 0;

            if (await CardDatabase.GetAsync(state.CardID) is not DBCardInfo info)
                return BotActionUtilities.BuildZoneResponse(0, (byte)CardLocation.MonsterZone, (byte)DefaultZone(free));
            bool newBattleEffect = BattleDestroyEffectText.IsMatch(info.CardText ?? "");
            int newKey = PlacementKey(state.CardID, PlacementAttack(state.CardID, info.Attack), attacks: true, newBattleEffect, intoMonsters, oppLp);

            var existing = new List<(int Zone, int Key)>();
            foreach (var card in own.Where(card => card.CurrentCoordinates.Sequence < 5))
            {
                // A face-up defender can be turned to attack before battle. Leave it room in the same order.
                bool attacks = card.IsFaceup();
                bool battleEffect = await TextMatchesAsync(card.ID, BattleDestroyEffectText);
                existing.Add((card.CurrentCoordinates.Sequence, PlacementKey(card.ID, card.Attack, attacks, battleEffect, intoMonsters, oppLp)));
            }

            // User, 2026-11-24: "monsters should be placed in middle first so we can decide what side to place others on relative to
            // them"; "keeping them tight in the middle is more important - it's more likely to want to put one first or last than in the
            // middle". The first monster in the middle. One that should attack first or last: the free zone with the fewest monsters out
            // of order around it, next to the group on its side (room left on both ends). One that belongs between others: the group
            // kept tight and central among zones that preserve its place in the attack order.
            int before = existing.Count(e => e.Key < newKey);
            int after = existing.Count(e => e.Key > newKey);
            int Inversions(int zone) =>
                existing.Count(e => e.Key < newKey && e.Zone > zone) + existing.Count(e => e.Key > newKey && e.Zone < zone);
            int Gap(int zone) => existing.Count == 0 ? 0 : existing.Min(e => Math.Abs(e.Zone - zone));
            int best = existing.Count == 0
                ? free.OrderBy(zone => Math.Abs(zone - 2)).First()
                : before > 0 && after > 0
                    ? free.OrderBy(Inversions).ThenBy(Gap).ThenBy(zone => Math.Abs(zone - 2)).First()
                    : free.OrderBy(Inversions).ThenBy(Gap).ThenBy(zone => after == 0 ? zone : -zone).First();

            if (!IsSearchTwin)
            {
                string order = intoMonsters ? "into their monsters: Goyo-type first, then largest first" : "into an empty field: smallest first";
                context.Bot.LogNote($"deck brain: place {CardNames.Get(state.CardID)} in M{best + 1} so the server's zone-order attacks follow our plan " +
                                    $"({order}; {before} of ours should attack before it, {after} after)");
                _pendingPlacement = (state.CardID, best, context.Header.CurrentTurn);
            }
            return BotActionUtilities.BuildZoneResponse(0, (byte)CardLocation.MonsterZone, (byte)best);
        }

        /// <summary>Omega's own fill order (centre-out: M3, M2, M4, M1, M5), for when the zone doesn't matter.</summary>
        private static int DefaultZone(List<int> free) =>
            new[] { 2, 1, 3, 0, 4 }.FirstOrDefault(free.Contains, free.FirstOrDefault());

        /// <summary>Lower attacks earlier. Monsters that won't attack go last.</summary>
        private int PlacementKey(int cardId, int attack, bool attacks, bool battleEffect, bool intoMonsters, int oppLp)
        {
            bool weak = BoardAssessment.SpeedOf(BoardAssessment.TurnsToWin(new[] { attack }, Array.Empty<BoardAssessment.Defender>(), oppLp))
                        is ClockSpeed.AlmostNone or ClockSpeed.None;
            if (!attacks || weak)
                return 1_000_000 + attack;
            if (intoMonsters)
                return (battleEffect ? 0 : 100_000) - attack;
            return (AttackLast.Contains(cardId) ? 100_000 : 0) + attack;
        }

        /// <summary>Logs whether the server put the last placed monster where we asked.</summary>
        private void CheckPendingPlacement(BotStateHeader header, List<DynamicCard> ownMonsters)
        {
            if (_pendingPlacement is not (int cardId, int zone, int turn))
                return;
            var placed = ownMonsters.Where(card => card.IsCode(cardId)).ToList();
            if (placed.Count == 0 && header.CurrentTurn == turn)
                return; // not on the field yet (still resolving)
            _pendingPlacement = null;
            if (placed.Count == 0)
                return;
            bool honoured = placed.Any(card => card.CurrentCoordinates.Sequence == zone);
            _trackedBot?.LogNote(honoured
                ? $"deck brain: placement check: {CardNames.Get(cardId)} is in M{zone + 1} as asked"
                : $"deck brain: placement check: asked for M{zone + 1} but the server put {CardNames.Get(cardId)} in " +
                  $"{string.Join("/", placed.Select(card => $"M{card.CurrentCoordinates.Sequence + 1}"))}");
        }
    }
}
