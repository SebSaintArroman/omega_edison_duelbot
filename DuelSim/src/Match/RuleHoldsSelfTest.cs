using BotTest.Game.AI.Brains;
using BotTest.Game.AI.Search;
using DuelSim.Data;
using DuelSim.Engine;
using DuelSim.Native;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.States;
using static BotTest.Game.AI.CardId;

namespace DuelSim.Match;

/// <summary>
/// engine-selftest: the holds that make a search line pay for setting before battle, and for summoning before our spell/trap
/// removal (2026-12-11).
/// </summary>
internal static class RuleHoldsSelfTest
{
    public static void Run(CardStore cards, ScriptStore scripts, Action<string, bool, string> check)
    {
        const int Laquari = 78868776, CyberDragon = 70095154;
        using var engine = new PuzzleEngine(cards, scripts, 1);

        SearchPosition Board()
        {
            var p = new SearchPosition { StartTurn = 4, MidTurnPhase = Ocg.PhaseMain1 };
            p.Add(Laquari, 0, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            p.Add(Laquari, 1, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            return p;
        }

        void Holds(string what, SearchPosition p, string method, Action<IReadOnlyList<DeckBotBrain.HeldMove>> test) =>
            ZoneNumberingSelfTest.Play(engine, p, $"{what}: reached", check, (_, _) => null, prompt => prompt.Data is IdleCmdData, seat =>
            {
                var context = new DecisionContext<IdleCmdData>
                {
                    Bot = seat.Bot, Header = seat.Host.Header(0), State = seat.Prompt.State, StateData = (IdleCmdData)seat.Prompt.Data
                };
                // The test bot has no deck code: give the threat bar its number instead of a deck list.
                typeof(DeckBotBrain).GetField("_ownLargestNormalAttack", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!.SetValue(seat.Brain, 1800);
                ((Task)ZoneNumberingSelfTest.Call(seat.Brain, method, context)!).GetAwaiter().GetResult();
                const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var holds = typeof(DeckBotBrain).GetField("_holds", hidden)!.GetValue(seat.Brain)!;
                test(((IReadOnlyList<DeckBotBrain.HeldMove>)holds.GetType().GetProperty("Moves", hidden)!.GetValue(holds)!).ToList());
            });

        // Bestiari's tag-out (effect 1) with nothing of theirs to destroy: its destroy effect (0) is what needs a target.
        {
            var p = Board();
            p.Add(GladiatorBeastBestiari, 0, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
            using var host = engine.Load(p.ToLua(DuelHost.PuzzleFlags), out var error);
            if (host == null)
                check("Bestiari: reached", false, error ?? "board did not load");
            else
            {
                check("Bestiari: tag-out allowed with nothing to destroy",
                    DestructionTargets.CanActivate(host, 0, GladiatorBeastBestiari, false, GladiatorBeastBestiari * 16 + 1), "refused");
                check("Bestiari: a yes/no naming no effect, not just summoned, is the tag-out",
                    DestructionTargets.CanActivate(host, 0, GladiatorBeastBestiari, false), "refused");
                check("Bestiari: destroy effect still needs a target",
                    !DestructionTargets.CanActivate(host, 0, GladiatorBeastBestiari, false, GladiatorBeastBestiari * 16), "allowed");
            }
        }

        foreach (bool attacker in new[] { true, false })
        {
            var p = Board();
            if (attacker)
                p.Add(CyberDragon, 0, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
            p.Add(Laquari, 1, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
            p.Add(DimensionalPrison, 0, Ocg.LocHand, 0, Ocg.PosFaceDown);
            string what = attacker ? "a set with an attack to make" : "a set with nothing to attack with";
            Holds(what, p, "HoldSetsBeforeBattleAsync", holds => check($"{what}: {(attacker ? "held" : "free")}",
                holds.Any(h => h.CardId == DimensionalPrison) == attacker, string.Join(", ", holds.Select(h => h.Rule))));
        }

        foreach (bool theirSet in new[] { true, false })
        {
            var p = Board();
            p.Add(LylaLightswornSorceress, 0, Ocg.LocHand, 0, Ocg.PosFaceDown);
            p.Add(CardTrooper, 0, Ocg.LocHand, 1, Ocg.PosFaceDown);
            if (theirSet)
                p.Add(Waboku, 1, Ocg.LocSZone, 1, Ocg.PosFaceDown);
            string what = theirSet ? "Lyla in hand, their card set" : "Lyla in hand, no card of theirs";
            Holds(what, p, "HoldSummonsBeforeRemovalAsync", holds =>
            {
                check($"{what}: the other summon {(theirSet ? "held" : "free")}", holds.Any(h => h.CardId == CardTrooper) == theirSet,
                    string.Join(", ", holds.Select(h => h.Rule)));
                check($"{what}: Lyla's summon free", holds.All(h => h.CardId != LylaLightswornSorceress), "held");
            });
        }
    }
}
