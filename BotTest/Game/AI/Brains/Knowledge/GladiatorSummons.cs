using BotTest.Game.Field;
using BotTest.Utils;
using OmegaBotWrapper;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Gladiator Beasts on the field that a Gladiator Beast effect Special Summoned (a tag-out, Secutor, Test Tiger): their own
    /// effects (tag-outs, Secutor's two, Laquari's 2100) need that summon, which a rebuilt card lacks (SearchView ViewCard.GladiatorSummoned;
    /// the rebuild restores the summon type). 2026-12-01 replays: their Secutor, summoned the turn before, summoned two more at the end of
    /// the Battle Phase and the rebuilt one didn't.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        // Per side (0 ours, 1 theirs): the zones (zone -> card) holding a Gladiator Beast summoned from the deck by a Gladiator effect, the
        // deck size and Rescue Cats in the graveyard at the last look, and the monster zones then.
        private readonly Dictionary<int, int>[] _gladiatorSummonedZones = { new(), new() };
        private readonly int[] _deckSeen = { -1, -1 };
        private readonly int[] _rescueCatsSeen = { -1, -1 };
        private readonly int[][] _gladiatorZoneIds = { new int[7], new int[7] };

        /// <summary>
        /// At each look at the field: a Gladiator Beast that turned up while its side's deck shrank came from the deck, by a Gladiator
        /// Beast's effect (their tag-outs, Secutor, Test Tiger summon from the deck); not with a new Rescue Cat in the graveyard (its
        /// recruits have a plain Special Summon).
        /// </summary>
        private void TrackGladiatorSummons(FieldInfo field)
        {
            var sides = new[] { field.OwnSide, field.EnemySide };
            for (int side = 0; side < 2; side++)
            {
                var info = sides[side];
                int deck = info.Main?.Length ?? 0;
                int cats = (info.Grave ?? Array.Empty<int>()).Count(id => Search.SearchHost.Is(id, RescueCat));
                bool fromDeck = _deckSeen[side] >= 0 && deck < _deckSeen[side] && !(_rescueCatsSeen[side] >= 0 && cats > _rescueCatsSeen[side]);
                var zones = info.MonsterZones ?? Array.Empty<CardArray>();
                for (int seq = 0; seq < _gladiatorZoneIds[side].Length; seq++)
                {
                    int id = seq < zones.Length && zones[seq].Cards is { Length: > 0 } cards ? cards[0] : 0;
                    if (id == _gladiatorZoneIds[side][seq])
                        continue;
                    _gladiatorZoneIds[side][seq] = id;
                    _gladiatorSummonedZones[side].Remove(seq);
                    if (fromDeck && id > 0 && Search.SearchHost.Available && CardRules.IsGladiatorBeast(id))
                        _gladiatorSummonedZones[side][seq] = id;
                }
                _deckSeen[side] = deck;
                _rescueCatsSeen[side] = cats;
            }
        }

        /// <summary>A face-up Gladiator Beast a Gladiator Beast effect Special Summoned (side 0 ours, 1 theirs).</summary>
        protected bool IsGladiatorSummoned(DynamicCard card, int side) =>
            card.IsFaceup() && _gladiatorSummonedZones[side].TryGetValue(card.CurrentCoordinates.Sequence, out int id) && id == card.ID;
    }
}
