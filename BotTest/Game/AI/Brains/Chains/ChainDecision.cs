using BotTest.Game.Field;
using BotTest.Game.AI.Search;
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
    /// <summary>
    /// Chain windows: whether to chain, and what. Our Goyo taking control first, then battle protection, then the staples,
    /// then the default scorer. RecordChainHoldsAsync records what the rules hold back so the search pays to break it.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        public override Task<int> OnSelectChainAsync(DecisionContext<SelectChainData> context, CancellationToken ct = default) =>
            OnSelectChainCoreAsync(context, ct);

        /// <summary>
        /// After the deck brain's chain answer (every deck, real and search twin: called from RefineChainAsync, since the deck brains
        /// override OnSelectChainAsync), the holds for this window, so a line that uses a held card pays for it.
        /// </summary>
        private async Task RecordChainHoldsAsync(DecisionContext<SelectChainData> context, int answer)
        {
            _holds.ClearChain();
            // Answers the brain is saving for a bigger attacker (StapleChains.cs).
            foreach (int id in _savedSingles)
                HoldActivation(id, DeckRules.HoldForBiggerAttacker);
            _savedSingles.Clear();
            bool ownMain1 = IsOwnTurn(context.Header) && (DuelPhase)context.Header.CurrentPhase == DuelPhase.Main1;
            await RecordActivationHoldsAsync(context.Bot, context.Header, context.StateData.SelectableCards, ownMain1, answer);
        }

        /// <summary>
        /// The rules that make using an offered card cost points, for every place a card is offered (chain window, Main Phase menu,
        /// Battle Phase menu): stat changes outside the damage step, Waboku on our own turn, backrow removal that clears no way,
        /// Compulsory before the attack, then the deck's own. Add new ones here, never to one menu only.
        /// </summary>
        private async Task RecordActivationHoldsAsync(DuelBotWrapper bot, BotStateHeader header, IReadOnlyList<DynamicCard>? offered,
            bool removalClearsTheWay, int answer = -1)
        {
            if (offered is not { Count: > 0 })
                return;
            var phase = (DuelPhase)header.CurrentPhase;
            await HoldEarlyStatChangesAsync(bot, offered, phase); // Chains/Rules/StatBoostInDamageStep.cs
            await HoldWabokuOnOwnTurnAsync(header, offered, phase); // Chains/Rules/WabokuOwnTurn.cs
            if (!removalClearsTheWay)
                await HoldBackrowRemovalAsync(offered, phase); // Chains/Rules/BackrowRemovalProtects.cs
            await HoldCompulsoryBeforeAttackAsync(header, offered, answer); // Chains/Rules/CompulsoryWaitsForAttack.cs
            await RecordDeckActivationHoldsAsync(header, offered);
        }

        /// <summary>A deck's own holds on using a card (what its rules say not to use). Default: none.</summary>
        protected virtual Task RecordDeckActivationHoldsAsync(BotStateHeader header, IReadOnlyList<DynamicCard> offered) => Task.CompletedTask;

        /// <summary>Our set card is about to be removed anyway: their chain targets it, or they just activated Heavy Storm.</summary>
        protected async Task<bool> DoomedAsync(DynamicCard ours, BotStateHeader? header = null)
        {
            if (ours.CurrentCoordinates.Location != (byte)CardLocation.SpellZone)
                return false;
            var decision = header ?? _currentHeader;
            if (await TreatBackrowAsDoomedAsync(IsOwnTurn(decision), (DuelPhase)decision.CurrentPhase))
                return true;
            if (await OurSetCardTargetedAsync(ours))
                return true;
            // Lakeside Lady has already left the GY to pay its cost. If we have only one set card, it must be the target.
            if (decision.LastChainPlayer == 1 && _checkpoints.Count >= 2 &&
                _checkpoints[^1] is { State: BotState.SelectChain, View: var current } &&
                current.RealTurn == decision.CurrentTurn &&
                current.EnemyBanished.Count(id => SearchHost.Is(id, LavalLakesideLady)) >
                    _checkpoints[^2].View.EnemyBanished.Count(id => SearchHost.Is(id, LavalLakesideLady)) &&
                current.OwnSpells.Count(card => (card.Position & (byte)CardPosition.FaceDown) != 0) == 1 &&
                !ours.IsFaceup())
                return true;
            return _newFaceUpSpellZones.Count > 0 && (await GetEnemySpellCardsAsync())
                .Any(card => card.IsCode(HeavyStorm) && _newFaceUpSpellZones.Contains(card.CurrentCoordinates.Sequence));
        }

        private async Task<int> OnSelectChainCoreAsync(DecisionContext<SelectChainData> context, CancellationToken ct)
        {
            // Our Goyo Guardian taking the monster it destroyed: always.
            if (OwnTakeControlTrigger(context) is int takeControl)
                return takeControl;
            await PrepareContextAsync(context, ct);
            RegisterChainDescriptions(context.StateData.Descriptions ?? Array.Empty<int>());
            // Shield Warrior / Waboku saving our battling monster (either turn).
            if (await TryChainBattleProtectionAsync(context, context.StateData.SelectableCards ?? Array.Empty<DynamicCard>()) is int protect)
                return protect;
            if (!HandlesStapleChains)
            {
                var staple = await TryStapleChainAsync(context);
                if (staple.HasValue)
                    return staple.Value;
            }
            return await base.OnSelectChainAsync(context, ct);
        }

        // Our monsters whose trigger takes the monster they destroyed by battle (Goyo Guardian: official and Omega's pre-errata id).
        protected static readonly int[] TakeControlTriggerIds = { GoyoGuardian, GoyoGuardianPreErrata };

        // Monsters whose destruction by battle destroys the card that did it (Machina Fortress): an answer to Gorz.
        private static readonly int[] MachinaFortressAnswerIds = { MachinaFortress, MachinaFortressPreErrata };

        /// <summary>
        /// Our Goyo Guardian's trigger in a chain prompt (the engine offers it there, not as a yes/no): always use it, a free
        /// monster for us. The engine only offers it when the monster can come back (not, e.g., a Starlight Road Stardust).
        /// </summary>
        protected int? OwnTakeControlTrigger(DecisionContext<SelectChainData> context)
        {
            var cards = context.StateData.SelectableCards ?? Array.Empty<DynamicCard>();
            int index = Array.FindIndex(cards, card => card.CurrentCoordinates.Controller == 0 && card.IsCode(TakeControlTriggerIds) &&
                                                        card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone);
            if (index < 0)
                return null;
            context.Bot.LogNote($"deck brain: use {CardNames.Get(cards[index].ID)}'s effect: take the monster it destroyed");
            return index;
        }
    }
}
