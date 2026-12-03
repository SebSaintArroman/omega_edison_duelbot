using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;

namespace OmegaBotWrapper
{
    /// <summary>
    /// Helper functionality to extend the default bot functionality for easier usage
    /// </summary>
    public static class Helpers
    {
        /// <summary>
        /// Declare an attack with this given card
        /// </summary>
        /// <param name="card">Card to attack</param>
        /// <returns>Response to declare attack with this card</returns>
        public static BattleCmdResponse DeclareAttack(this in DynamicCard card) => (BattleAction.Attack, (ushort)card.ActionIndex[(int)BattleAction.Attack]);
        /// <summary>
        /// Activates card effect of given index during battle phase open state
        /// </summary>
        /// <param name="card">Card to be activated</param>
        /// <param name="index">Effect index to be activated</param>
        /// <returns></returns>
        public static BattleCmdResponse BattleActivateFromIndex(this in DynamicCard card, int index = 0) => (BattleAction.Activate, (ushort)card.ActionActivateIndex[index].ActionIndex);
        /// <summary>
        /// Activates card effect of given description during battle phase open state
        /// </summary>
        /// <param name="card">Card to be activated</param>
        /// <param name="description">Description of the effect to be activated</param>
        /// <returns></returns>
        public static BattleCmdResponse BattleActivateFromDescription(this in DynamicCard card, int description = 0) => card.BattleActivateFromIndex(card.GetActivationIndexForDescription(description));
        /// <summary>
        /// Activates card effect of given index during main phase open state
        /// </summary>
        /// <param name="card">Card to be activated</param>
        /// <param name="index">Effect index to be activated</param>
        /// <returns></returns>
        public static IdleCmdResponse MainActivateFromIndex(this in DynamicCard card, int index = 0) => (MainAction.Activate, (ushort)card.ActionActivateIndex[index].ActionIndex);
        /// <summary>
        /// Activates card effect of given description during main phase open state
        /// </summary>
        /// <param name="card">Card to be activated</param>
        /// <param name="description">Description of the effect to be activated</param>
        /// <returns></returns>
        public static IdleCmdResponse MainActivateFromDescription(this in DynamicCard card, int description = 0) => card.MainActivateFromIndex(card.GetActivationIndexForDescription(description));
        /// <summary>
        /// Normal summon this given card
        /// </summary>
        /// <param name="card">Card to be normal summoned</param>
        /// <returns>Response to normal summon this card</returns>
        public static IdleCmdResponse NormalSummon(this in DynamicCard card) => (MainAction.Summon, (ushort)card.ActionIndex[(int)MainAction.Summon]);
        /// <summary>
        /// Special summon this given card
        /// </summary>
        /// <param name="card">Card to be special summoned</param>
        /// <returns>Response to special summon this card</returns>
        public static IdleCmdResponse SpecialSummon(this in DynamicCard card) => (MainAction.SpSummon, (ushort)card.ActionIndex[(int)MainAction.SpSummon]);
        /// <summary>
        /// Change battle position of this given card
        /// </summary>
        /// <param name="card">Card to have battle position changed</param>
        /// <returns>Response to change battle position of this card</returns>
        public static IdleCmdResponse Reposition(this in DynamicCard card) => (MainAction.Repos, (ushort)card.ActionIndex[(int)MainAction.Repos]);
        /// <summary>
        /// Normal SET this monster card
        /// </summary>
        /// <param name="card">Monster card to be normal SET</param>
        /// <returns>Response to normal SET this monster card</returns>
        public static IdleCmdResponse SetMonster(this in DynamicCard card) => (MainAction.SetMonster, (ushort)card.ActionIndex[(int)MainAction.SetMonster]);
        /// <summary>
        /// Set this spell/trap card
        /// </summary>
        /// <param name="card">Spell or Trap card to be set</param>
        /// <returns>Response to set this spell or trap card</returns>
        public static IdleCmdResponse SetSpellTrap(this in DynamicCard card) => (MainAction.SetSpell, (ushort)card.ActionIndex[(int)MainAction.SetSpell]);
        /// <summary>
        /// Try getting a card with given id from a collection of cards
        /// </summary>
        /// <param name="cards">Collection of cards</param>
        /// <param name="id">ID of the card being searched</param>
        /// <param name="card">Card returned if found (default if not)</param>
        /// <returns>True if a card with given ID was found or False otherwise</returns>
        public static bool TryGetByID(this IEnumerable<DynamicCard> cards, int id, out DynamicCard card)
        {
            card = default;
            if (id <= 0) return false;
            cards = cards.Where(c => c.IsCode(id)); // IsCode: the alias, or the card database's (Omega ids)
            if (!cards.Any()) return false;
            card = cards.First();
            return true;
        }
        /// <summary>
        /// Extension methods for card collections.
        /// </summary>
        public static bool TryGetByID(this IEnumerable<DynamicCard> cards, int id, out DynamicCard card, out int index)
        {
            var cardList = cards.ToList();
            index = cardList.FindIndex(c => c.IsCode(id));
            card = index >= 0 ? cardList[index] : default;
            return index >= 0;
        }

        public static bool TryGetByIDWithZone(this IEnumerable<DynamicCard> cards, int id, int sequence, out DynamicCard card, out int index)
        {
            var cardList = cards.ToList();
            index = cardList.FindIndex(c => c.ID == id && c.CurrentCoordinates.Sequence == sequence);
            card = index >= 0 ? cardList[index] : default;
            return index >= 0;
        }
        /// <summary>
        /// value representing the status this card will use on the battle on its current state
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <returns>The power of the card on battle at its current state</returns>
        public static int GetRealPower(this in DynamicCard card) => card.IsAttack() ? card.Attack : card.Defense;
        /// <summary>
        /// Checks whether card has or not the desired position
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <param name="position">Position to be checked</param>
        /// <returns>True if card has given position, false otherwise</returns>
        public static bool HasPosition(this in DynamicCard card, CardPosition position) => (card.Position & (int)position) != 0;
        /// <summary>
        /// Checks if the card is in attack position
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <returns>True if card is in attack position, false otherwise</returns>
        public static bool IsAttack(this in DynamicCard card) => card.HasPosition(CardPosition.Attack);
        /// <summary>
        /// Checks if the card is in defense position
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <returns>True if card is in defense position, false otherwise</returns>
        public static bool IsDefense(this in DynamicCard card) => card.HasPosition(CardPosition.Defence);
        /// <summary>
        /// Checks if the card is in face up position
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <returns>True if the card is face up, false otherwise</returns>
        public static bool IsFaceup(this in DynamicCard card) => card.HasPosition(CardPosition.FaceUp);
        /// <summary>
        /// Checks if the card is in face down position
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <returns>True if the card is face down, false otherwise</returns>
        public static bool IsFacedown(this in DynamicCard card) => card.HasPosition(CardPosition.FaceDown);
        /// <summary>
        /// Checks whether card has or not the desired status
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <param name="stat">Card status being checked</param>
        /// <returns>True if card has desired status, false otherwise</returns>
        public static bool HasStatus(this in DynamicCard card, Status stat) => (card.Status & (int)stat) != 0;
        /// <summary>
        /// Checks if the card is disabled
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <returns>True if the card is disabled, false otherwise</returns>
        public static bool IsDisabled(this in DynamicCard card) => card.HasStatus(Status.Disabled);
        /// <summary>
        /// Checks whether the card can be revived or not
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <returns>True if the card can undergo the revival procedure, false otherwise</returns>
        public static bool CanRevive(this in DynamicCard card) => card.HasStatus(Status.ProcComplete) || !(card.IsExtraCard() || card.HasType(CardType.Ritual) || card.HasType(CardType.SpSummon));
        /// <summary>
        /// Checks whether card contains given card type
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <param name="type">Card type to check</param>
        /// <returns>True if card has given type, false otherwise</returns>
        public static bool HasType(this in DynamicCard card, CardType type) => (card.Type & (int)type) != 0;
        /// <summary>
        /// Checks if the card belongs to the extra deck
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <returns>True if the card is an extra deck card, false otherwise</returns>
        public static bool IsExtraCard(this in DynamicCard card) => card.HasType(CardType.Fusion) || card.HasType(CardType.Synchro) || card.HasType(CardType.Xyz) || card.HasType(CardType.Link);
        /// <summary>
        /// The card database's alias for an id (Omega sends alternate-art ids, and leaves a card's alias
        /// empty in some prompts, e.g. a search from the deck: Machina Gearframe came as 42940424 with no alias,
        /// and the Peacekeeper search missed it). Set by the host when a card database is loaded; 0 when unknown.
        /// </summary>
        public static Func<int, int>? AliasResolver { get; set; }

        private static int ResolvedAlias(DynamicCard card) => card.ID > 0 && AliasResolver is { } resolve ? resolve(card.ID) : 0;

        /// <summary>
        /// Checks if the card is the one with given card ID
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <param name="id">Card ID to be checked</param>
        /// <returns>True if the card ID is the desired one, false otherwise</returns>
        public static bool IsCode(this in DynamicCard card, int id) => card.ID == id || card.Alias != 0 && card.Alias == id || id != 0 && ResolvedAlias(card) == id;
        /// <summary>
        /// Checks whether the card ID is contained on the given ID list or not
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <param name="id">Card ID list to be checked</param>
        /// <returns>True if the card ID is contained on the ID list, false otherwise</returns>
        public static bool IsCode(this in DynamicCard card, IEnumerable<int> ids) => ids.Contains(card.ID) || card.Alias != 0 && ids.Contains(card.Alias) || ResolvedAlias(card) is int a && a != 0 && ids.Contains(a);
        /// <summary>
        /// Checks whether the card ID is contained on the given ID list or not
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <param name="id">Card ID list to be checked</param>
        /// <returns>True if the card ID is contained on the ID list, false otherwise</returns>
        public static bool IsCode(this in DynamicCard card, params int[] ids) => ids.Contains(card.ID) || card.Alias != 0 && ids.Contains(card.Alias) || ResolvedAlias(card) is int a && a != 0 && ids.Contains(a);
        /// <summary>
        /// Checks if the card has any xyz material
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <returns>True if card has any xyz material, false otherwise</returns>
        public static bool HasXyzMaterial(this in DynamicCard card) => card.Overlays.Any();
        /// <summary>
        /// Checks if the card has at least the given amount of xyz materials
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <param name="count">Minimum amount of xyz materials desired</param>
        /// <returns>True if the card xyz material count is equal or bigger than the desired count, false otherwise</returns>
        public static bool HasXyzMaterial(this in DynamicCard card, int count) => card.Overlays.Length >= count;
        /// <summary>
        /// Checks if the card has at least the given amount of xyz materials and at least one of them has the desired card ID
        /// </summary>
        /// <param name="card">Card reference</param>
        /// <param name="count">Minimum amount of xyz materials desired</param>
        /// <param name="cardid">Card ID being searched for</param>
        /// <returns>True if the card xyz material count is equal or bigger than the desired count and at least one of the desired card ID is found, false otherwise</returns>
        public static bool HasXyzMaterial(this in DynamicCard card, int count, int cardid) => card.HasXyzMaterial(count) && card.Overlays.Contains(cardid);

        public static bool HasAttribute(this in DynamicCard card, CardAttribute attribute) => (card.Attribute & (byte)attribute) != 0;

        public static bool HasRace(this in DynamicCard card, CardRace race) => (card.Race & (int)race) != 0;

        public static IEnumerable<DynamicCard> GetMonsters(this IEnumerable<DynamicCard> cards) =>
            cards.Where(card => card.ID > 0 && card.HasType(CardType.Monster));

        public static DynamicCard GetHighestAttackMonster(this IEnumerable<DynamicCard> cards) =>
            cards.GetMonsters()
                .Where(card => card.IsFaceup())
                .OrderByDescending(card => card.Attack)
                .FirstOrDefault();

        public static DynamicCard GetLowestAttackMonster(this IEnumerable<DynamicCard> cards) =>
            cards.GetMonsters()
                .Where(card => card.IsFaceup())
                .OrderBy(card => card.Attack)
                .FirstOrDefault();

        public static DynamicCard GetHighestPowerMonster(this IEnumerable<DynamicCard> cards) =>
            cards.GetMonsters()
                .OrderByDescending(card => card.GetRealPower())
                .FirstOrDefault();

        public static DynamicCard GetLowestPowerMonster(this IEnumerable<DynamicCard> cards) =>
            cards.GetMonsters()
                .OrderBy(card => card.GetRealPower())
                .FirstOrDefault();

        public static bool ContainsCardWithId(this IEnumerable<DynamicCard> cards, int id) =>
            cards.Any(card => card.ID > 0 && card.IsCode(id));

        public static int GetCardCount(this IEnumerable<DynamicCard> cards, int id) =>
            cards.Count(card => card.ID > 0 && card.IsCode(id));

    }
}
