using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.Field
{
    public partial class GameField
    {
        private enum FieldPerspective
        {
            Bot,
            Player
        }

        private Task<FieldInfo> RefreshFieldAsync(FieldPerspective perspective)
        {
            var read = perspective switch
            {
                FieldPerspective.Bot => _botWrapper.GetBotFieldInfo(),
                FieldPerspective.Player => _botWrapper.GetPlayerFieldForDecision(),
                _ => throw new ArgumentOutOfRangeException(nameof(perspective))
            };
            if (!read.IsCompletedSuccessfully)
                return Waiting(read);
            _fieldInfo = read.Result; // already read this decision (nearly always in the search's lines)
            return read;

            async Task<FieldInfo> Waiting(Task<FieldInfo> pending) => _fieldInfo = await pending;
        }

        private Task<DynamicCard> GetFieldCardAsync(
            FieldPerspective perspective,
            int controller,
            CardLocation location,
            int sequence)
        {
            return perspective switch
            {
                FieldPerspective.Bot => _botWrapper.GetBotFieldCardInfo(controller, (int)location, sequence),
                FieldPerspective.Player => _botWrapper.GetPlayerCardForDecision(controller, (int)location, sequence),
                _ => throw new ArgumentOutOfRangeException(nameof(perspective))
            };
        }

        /// <summary> The opponent's view ("Player") shows their own hidden cards (face-down monsters and
        /// spells/traps, hand, deck) in full: the bot must not see them. Their hidden card keeps its place and
        /// position (a face-down is still there to attack) but loses its identity and stats.
        /// </summary>
        private static DynamicCard MaskHidden(DynamicCard card, FieldPerspective perspective, int controller, CardLocation location)
        {
            if (perspective != FieldPerspective.Player || controller != 0)
                return card;
            bool hidden = location is CardLocation.Hand or CardLocation.Deck or CardLocation.Extra ||
                          location is CardLocation.MonsterZone or CardLocation.SpellZone or CardLocation.PendulumZone or CardLocation.FieldZone &&
                          (card.Position & 0xA) != 0; // face-down (attack or defence)
            if (!hidden)
                return card;
            card.ID = 0;
            card.Alias = 0;
            card.Type = 0;
            card.Level = 0;
            card.Rank = 0;
            card.Attribute = 0;
            card.Race = 0;
            card.Attack = card.Defense = card.BaseAttack = card.BaseDefense = 0;
            return card;
        }

        /// <summary>
        /// A card as the bot may see it. From the opponent's view: its hidden facts removed, and its player numbers turned to ours, so every
        /// card the brain holds counts 0 as the bot whichever view it came from. (<paramref name="controller"/> is the view's own number.)
        /// </summary>
        private static DynamicCard ForBrain(DynamicCard card, FieldPerspective perspective, int controller, CardLocation location) =>
            perspective == FieldPerspective.Player
                ? DuelBotWrapper.InOurNumbering(MaskHidden(card, perspective, controller, location))
                : card;

        private static CardInfo GetSide(FieldInfo field, bool isOwnSide)
        {
            return isOwnSide ? field.OwnSide : field.EnemySide;
        }

        private static bool IsLinearLocation(CardLocation location)
        {
            return location is CardLocation.Hand
                or CardLocation.Grave
                or CardLocation.Removed
                or CardLocation.Deck
                or CardLocation.Extra;
        }

        private static int[] GetLinearZoneCards(CardInfo side, CardLocation location)
        {
            return location switch
            {
                CardLocation.Hand => side.Hand,
                CardLocation.Grave => side.Grave,
                CardLocation.Removed => side.Banish,
                CardLocation.Deck => side.Main,
                CardLocation.Extra => side.Extra,
                _ => Array.Empty<int>()
            };
        }

        private static CardArray[] GetStructuredZones(CardInfo side, CardLocation location)
        {
            return location switch
            {
                CardLocation.MonsterZone => side.MonsterZones,
                CardLocation.SpellZone => side.SpellZones,
                CardLocation.PendulumZone => side.SpellZones,
                CardLocation.FieldZone => side.SpellZones,
                _ => Array.Empty<CardArray>()
            };
        }

        private static bool IsMissingCardException(Exception ex)
        {
            return ex.Message.Contains("404") || ex.Message.Contains("No card found");
        }

        // Each card list built once per decision. A new decision (the wrapper's field generation) starts afresh;
        // callers get their own copy of the list, so changing it can't touch the cached one.
        private readonly Dictionary<(FieldPerspective Perspective, CardLocation Location, int Controller), List<DynamicCard>> _listCache = new();
        private int _listCacheGeneration = -1;
        private readonly object _listCacheLock = new();

        private Task<List<DynamicCard>> GetCardsInLocationAsync(
            FieldPerspective perspective,
            CardLocation location,
            int controller = 0)
        {
            int generation = _botWrapper.FieldGeneration;
            var key = (perspective, location, controller);
            lock (_listCacheLock)
            {
                if (_listCacheGeneration != generation)
                {
                    _listCache.Clear();
                    _listCacheGeneration = generation;
                }
                if (_listCache.TryGetValue(key, out var cached))
                    return Task.FromResult(new List<DynamicCard>(cached));
            }
            return ReadAndKeepAsync(key, generation);
        }

        private async Task<List<DynamicCard>> ReadAndKeepAsync((FieldPerspective Perspective, CardLocation Location, int Controller) key, int generation)
        {
            var cards = await ReadCardsInLocationAsync(key.Perspective, key.Location, key.Controller);
            lock (_listCacheLock)
                if (_listCacheGeneration == generation)
                    _listCache[key] = new List<DynamicCard>(cards);
            return cards;
        }

        private async Task<List<DynamicCard>> ReadCardsInLocationAsync(
            FieldPerspective perspective,
            CardLocation location,
            int controller)
        {
            var field = await RefreshFieldAsync(perspective);
            var side = controller == 0 ? field.OwnSide : field.EnemySide;
            var cards = new List<DynamicCard>();
            bool linear = IsLinearLocation(location);
            var ids = linear ? GetLinearZoneCards(side, location) : Array.Empty<int>();
            var zones = linear ? Array.Empty<CardArray>() : GetStructuredZones(side, location);
            int slots = linear ? ids.Length : zones.Length;
            if (!linear && slots == 0)
                throw new ArgumentException($"Unsupported location: {location}");

            const int parallelReads = 4;
            bool overlap = _botWrapper.CanOverlapCardReads;
            List<Task<DynamicCard>>? pending = null;
            for (int sequence = 0; sequence < slots; sequence++)
            {
                if (linear ? ids[sequence] <= 0 : !Array.Exists(zones[sequence].Cards, static cardId => cardId > 0))
                    continue;
                try
                {
                    var read = GetFieldCardAsync(perspective, controller, location, sequence);
                    if (!overlap || ((pending is null or { Count: 0 }) && read.IsCompletedSuccessfully))
                        Add(cards, await read, perspective, controller, location);
                    else
                    {
                        (pending ??= new(parallelReads)).Add(read);
                        if (pending.Count == parallelReads)
                            await CollectAsync(pending, cards, perspective, controller, location);
                    }
                }
                catch (Exception ex) when (IsMissingCardException(ex)) { }
            }
            if (pending is { Count: > 0 })
                await CollectAsync(pending, cards, perspective, controller, location);
            return cards;

            static void Add(List<DynamicCard> cards, DynamicCard card, FieldPerspective perspective, int controller, CardLocation location)
            {
                if (card.ID > 0)
                    cards.Add(ForBrain(card, perspective, controller, location));
            }

            static async Task CollectAsync(List<Task<DynamicCard>> reads, List<DynamicCard> cards,
                FieldPerspective perspective, int controller, CardLocation location)
            {
                // The answers are returned in zone order even if Omega finishes the reads in another order.
                try { await Task.WhenAll((IEnumerable<Task>)reads); }
                catch { /* handle each result below, in zone order */ }
                foreach (var read in reads)
                {
                    try { Add(cards, await read, perspective, controller, location); }
                    catch (Exception ex) when (IsMissingCardException(ex)) { }
                }
                reads.Clear();
            }
        }

        private Task<List<DynamicCard>> GetCardsInZoneAsync(
            FieldPerspective perspective,
            CardLocation location,
            bool isOwnSide = true)
        {
            var controller = isOwnSide ? 0 : 1;
            return GetCardsInLocationAsync(perspective, location, controller);
        }

        private static int GetZoneCardCount(CardInfo side, CardLocation location)
        {
            return location switch
            {
                CardLocation.MonsterZone => side.MonsterZones.Sum(zone => zone.Cards.Length),
                CardLocation.SpellZone => side.SpellZones.Sum(zone => zone.Cards.Length),
                CardLocation.Hand => side.Hand.Length,
                CardLocation.Grave => side.Grave.Length,
                CardLocation.Removed => side.Banish.Length,
                CardLocation.Deck => side.Main.Length,
                CardLocation.Extra => side.Extra.Length,
                _ => 0
            };
        }

        private async Task<int> GetLifePointsAsync(FieldPerspective perspective, bool isOwnSide = true)
        {
            var field = await RefreshFieldAsync(perspective);
            return GetSide(field, isOwnSide).LifePoints;
        }

        private async Task<bool> IsUnderAttackAsync(FieldPerspective perspective, bool isOwnSide = true)
        {
            var field = await RefreshFieldAsync(perspective);
            return GetSide(field, isOwnSide).UnderAttack;
        }

        private async Task<DynamicCard> GetBattlingMonsterAsync(FieldPerspective perspective, bool isOwnSide = true)
        {
            var field = await RefreshFieldAsync(perspective);
            var side = GetSide(field, isOwnSide);
            return side.HasBattlingMonster ? side.BattlingMonster : default;
        }
    }
}
