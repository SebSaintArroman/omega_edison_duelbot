using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.Field
{
    public partial class GameField
    {
        public Task<List<DynamicCard>> GetBotHandCards() => GetCardsInLocation(CardLocation.Hand);

        public Task<List<DynamicCard>> GetBotGraveyardCards() => GetCardsInLocation(CardLocation.Grave);

        public async Task<List<DynamicCard>> GetBotMonsterCards(bool onlyFaceUp = false)
        {
            var monsters = await GetCardsInLocation(CardLocation.MonsterZone);
            if (onlyFaceUp)
                monsters.RemoveAll(static card => !card.IsFaceup());
            return monsters;
        }

        public async Task<List<DynamicCard>> GetEnemyMonsterCards(bool onlyFaceUp = false)
        {
            var monsters = await GetPlayerCardsInLocation(CardLocation.MonsterZone);
            if (onlyFaceUp)
                monsters.RemoveAll(static card => !card.IsFaceup());
            return monsters;
        }

        public async Task<List<DynamicCard>> GetEnemySpellCards(bool onlyFaceUp = false)
        {
            var spells = await GetPlayerCardsInLocation(CardLocation.SpellZone);
            if (onlyFaceUp)
                spells.RemoveAll(static card => !card.IsFaceup());
            return spells;
        }

        public async Task<bool> HasBotHandCard(params int[] ids)
        {
            var hand = await GetBotHandCards();
            return hand.Any(card => card.IsCode(ids));
        }

        public async Task<bool> HasBotGraveyardCard(params int[] ids)
        {
            var graveyard = await GetBotGraveyardCards();
            return graveyard.Any(card => card.IsCode(ids));
        }

        public async Task<int> CountBotMonsters(Func<DynamicCard, bool> predicate)
        {
            var monsters = await GetBotMonsterCards();
            return monsters.Count(predicate);
        }
    }
}
