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
    /// <summary>
    /// What we activated this turn and what a follow-up prompt belongs to (a search, a discard, a target...).
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        protected enum PendingActionKind
        {
            None,
            Search,
            Reveal,
            Discard,
            SendToGrave,
            Revive,
            MaterialSelection,
            TargetSelection
        }

        protected readonly struct PendingActionContext
        {
            public MainAction? Action { get; init; }

            public int CardId { get; init; }

            public int Description { get; init; }

            public PendingActionKind Kind { get; init; }

            public int ContextCode { get; init; }
        }
        private readonly TurnActivations _activations = new();

        private int UsedEffectMask(DynamicCard card) => _activations.EffectMask(card);

        private void MarkEffectUsed(int cardId, long description) => _activations.MarkEffectUsed(cardId, description);

        private readonly List<int> _chainDescriptions = new();

        protected PendingActionContext PendingAction { get; private set; }

        protected void SetPendingAction(PendingActionKind kind, int cardId = 0, MainAction? action = null, int description = 0, int contextCode = 0)
        {
            PendingAction = new PendingActionContext
            {
                Kind = kind,
                CardId = cardId,
                Action = action,
                Description = description,
                ContextCode = contextCode
            };
        }

        protected void ClearPendingAction() => PendingAction = default;

        protected void MarkCardActivated(int cardId) => _activations.MarkCardActivated(cardId);

        protected bool WasCardActivatedThisTurn(int cardId) => _activations.Cards.Contains(cardId);

        // How often each card's effect was used this turn: a guard against looping on an effect the engine keeps offering.
        private int _activationTurn = -1;
        private readonly Dictionary<int, int> _activationsThisTurn = new();

        protected int ActivationsThisTurn(DecisionContext<IdleCmdData> context, int cardId) =>
            _activationTurn == context.Header.CurrentTurn && _activationsThisTurn.TryGetValue(cardId, out int used) ? used : 0;

        protected void MarkActivated(DecisionContext<IdleCmdData> context, int cardId)
        {
            if (_activationTurn != context.Header.CurrentTurn)
            {
                _activationTurn = context.Header.CurrentTurn;
                _activationsThisTurn.Clear();
            }
            _activationsThisTurn.TryGetValue(cardId, out int used);
            _activationsThisTurn[cardId] = used + 1;
        }

        protected void RegisterChainDescriptions(IEnumerable<int> descriptions)
        {
            _chainDescriptions.Clear();
            _chainDescriptions.AddRange(descriptions);
        }

        protected bool IsFirstTurnOrMain2(BotStateHeader header) =>
            header.CurrentTurn <= 1 || (DuelPhase)header.CurrentPhase == DuelPhase.Main2;

        protected bool PendingContextIs(int contextCode) => PendingAction.ContextCode == contextCode;
    }
}
