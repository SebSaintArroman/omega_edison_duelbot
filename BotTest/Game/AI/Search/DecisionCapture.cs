using System.Collections;
using System.Reflection;
using System.Text.Json;
using BotTest.Game.AI.Brains;

namespace BotTest.Game.AI.Search
{
    /// <summary>
    /// What a searched decision needs, beyond its replay (ReplayDump), to be searched again as live: the scorer's inputs, the turn
    /// record, the brain's holds and move, how many lines it got and what it answered. Saved for every searched decision to
    /// duel-logs/decisions/; DuelSim replay-check applies it. Not captured: the deck brain's own memory (its read of their cards as it
    /// shapes moves inside the lines).
    /// </summary>
    internal sealed class DecisionCapture
    {
        public Dictionary<string, JsonElement> Evaluator { get; set; } = new();
        public JsonElement? Record { get; set; }
        public List<Hold> Holds { get; set; } = new();
        public string? BrainKey { get; set; }
        public List<string> Activated { get; set; } = new();
        public string Origin { get; set; } = "";
        public int Lines { get; set; }
        public List<Answer> Live { get; set; } = new();

        internal sealed record Hold(string Key, double Cost, string Rule);
        internal sealed record Answer(string Key, string Label, double Score, double StdErr, int Lines);

        // The scorer's data fields: numbers, flags and card lists. Delegates, tables and caches are rebuilt by the scorer itself.
        private static IEnumerable<FieldInfo> DataFields() =>
            typeof(BoardEvaluator).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(f => Data(f.FieldType));

        private static bool Data(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type.IsPrimitive)
                return true;
            if (type.IsArray)
                return type.GetElementType()!.IsPrimitive;
            return type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type) && type.GetGenericArguments() is [var item] && item == typeof(int);
        }

        public static DecisionCapture Of(BoardEvaluator evaluator, TurnRecord record, Dictionary<string, (double Cost, string Rule)> holds,
            string? brainKey, string origin, SearchOutcome outcome)
        {
            var capture = new DecisionCapture
            {
                BrainKey = brainKey, Origin = origin, Lines = outcome.Iterations,
                Record = JsonSerializer.SerializeToElement(record),
                Holds = holds.Select(h => new Hold(h.Key, h.Value.Cost, h.Value.Rule)).ToList(),
                Live = outcome.Root.Select(r => new Answer(r.Key, r.Label, r.Mean, r.StdErr, r.Visits)).ToList(),
            };
            foreach (var field in DataFields())
                if (field.GetValue(evaluator) is { } value)
                    capture.Evaluator[field.Name] = JsonSerializer.SerializeToElement(value, value.GetType());
            return capture;
        }

        public void ApplyTo(BoardEvaluator evaluator)
        {
            foreach (var field in DataFields())
            {
                if (!Evaluator.TryGetValue(field.Name, out var saved))
                    continue;
                var type = Nullable.GetUnderlyingType(field.FieldType) ?? field.FieldType;
                // An interface-typed card list takes a set or an array, whichever it is.
                if (type.IsInterface)
                {
                    var cards = saved.Deserialize<int[]>()!;
                    field.SetValue(evaluator, type.IsAssignableFrom(typeof(int[])) ? cards : cards.ToHashSet());
                }
                else
                    field.SetValue(evaluator, saved.Deserialize(type));
            }
        }

        public TurnRecord TurnRecordOrEmpty() => Record?.Deserialize<TurnRecord>() ?? TurnRecord.Empty;
    }
}
