using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Reading the field and the prompt: our and their cards by zone, and what a prompt offers.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        protected virtual async Task<List<DynamicCard>> GetPlayerCardsInZoneAsync(CardLocation location, bool isOwnSide = true) =>
            (await CurrentField.GetPlayerCardsInZone(location, isOwnSide)).ToList();

        protected virtual Task<List<DynamicCard>> GetBotHandCardsAsync() =>
            CurrentField.GetBotHandCards();

        protected virtual Task<List<DynamicCard>> GetBotGraveyardCardsAsync() =>
            CurrentField.GetBotGraveyardCards();

        protected virtual async Task<List<DynamicCard>> GetBotMonsterCardsAsync(bool onlyFaceUp = false) =>
            WithoutTempBoosts(await CurrentField.GetBotMonsterCards(onlyFaceUp));

        protected virtual async Task<List<DynamicCard>> GetEnemyMonsterCardsAsync(bool onlyFaceUp = false) =>
            WithoutTempBoosts(await CurrentField.GetEnemyMonsterCards(onlyFaceUp));

        protected virtual Task<List<DynamicCard>> GetEnemySpellCardsAsync(bool onlyFaceUp = false) =>
            CurrentField.GetEnemySpellCards(onlyFaceUp);

        protected static bool TryGetSummonable(IdleCmdData state, int cardId, out DynamicCard card) =>
            (state.SummonableCards ?? Array.Empty<DynamicCard>()).TryGetByID(cardId, out card);

        protected static bool TryGetSpecialSummon(IdleCmdData state, int cardId, out DynamicCard card) =>
            (state.SpecialSummonableCards ?? Array.Empty<DynamicCard>()).TryGetByID(cardId, out card);

        protected static bool TryGetActivable(IdleCmdData state, int cardId, out DynamicCard card) =>
            (state.ActivableCards ?? Array.Empty<DynamicCard>()).TryGetByID(cardId, out card);

        protected static bool TryGetReposable(IdleCmdData state, int cardId, out DynamicCard card) =>
            (state.ReposableCards ?? Array.Empty<DynamicCard>()).TryGetByID(cardId, out card);

    }
}
