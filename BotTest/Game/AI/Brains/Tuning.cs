using System.Globalization;
using System.Reflection;

namespace BotTest.Game.AI.Brains
{
    /// <summary>The scoring table's groups for the deck brains' numbers (TunableAttribute.Group): what each number feeds.</summary>
    public static class TableGroups
    {
        /// <summary>What a card, a pick or a position is worth (rough card points, tribute and discard rankings).</summary>
        public const string CardEvaluation = "CardEvaluation";
        /// <summary>Reads of their side: chances of their set cards and hand, their likely attackers and threats.</summary>
        public const string OpponentModeling = "OpponentModeling";
        /// <summary>Risk tolerance and push-or-save: how the standing scales the bot's gambles and pressure.</summary>
        public const string StrategicState = "StrategicState";
        /// <summary>How the search thinks (timings, exploration, the brain's hold chance).</summary>
        public const string Search = "Search";
        /// <summary>Costs the search charges a whole line for its shape (not one rule's hold).</summary>
        public const string LineScoring = "LineScoring";
        /// <summary>A rule's own numbers: its thresholds, chances, costs and bonuses for comparing its options.</summary>
        public const string RuleParams = "RuleParams";

        // Number name -> group, from every [Tunable(Group = ...)] in the assembly.
        private static readonly Lazy<Dictionary<string, string>> ByName = new(() =>
        {
            var groups = new Dictionary<string, string>(StringComparer.Ordinal);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (var type in typeof(TableGroups).Assembly.GetTypes())
                foreach (var member in type.GetMembers(flags))
                    if (member.GetCustomAttribute<TunableAttribute>()?.Group is { } group)
                    {
                        if (groups.TryGetValue(member.Name, out var other) && other != group)
                            throw new InvalidOperationException($"Tunable {member.Name} is declared in two groups ({other}, {group}).");
                        groups[member.Name] = group;
                    }
            return groups;
        });

        /// <summary>The group a number declares, or null.</summary>
        public static string? Of(string name) => ByName.Value.GetValueOrDefault(name);
    }

    /// <summary>
    /// Marks a number the user can tweak in the tuning file (bot-tuning.txt): a weight, a bonus, a penalty, a threshold. Static fields
    /// are set once at startup; instance properties of a brain are set when the brain is built (Tuning.ApplyTo).
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TunableAttribute : Attribute
    {
        public TunableAttribute(string description = "") => Description = description;
        public string Description { get; }

        /// <summary>The file section it's listed under, instead of its class: "Search" for how the bot thinks (line
        /// counts, timings, tree limits), as opposed to rules of play.</summary>
        public string? Section { get; init; }

        /// <summary>A brain number's group in the scoring table (TableGroups), what the number feeds: the key reads
        /// <c>&lt;Brain&gt;.&lt;Group&gt;.&lt;Name&gt;</c>. Required on every deck brain's number (ScoringTable refuses one without).</summary>
        public string? Group { get; init; }

        /// <summary>The lowest value self-play tuning may try (NaN: derived from the value, see Tuning.Range).</summary>
        public double Min { get; init; } = double.NaN;

        /// <summary>The highest value self-play tuning may try (NaN: derived from the value).</summary>
        public double Max { get; init; } = double.NaN;

        /// <summary>The size of one tuning step, about the smallest change worth testing (NaN: derived from the value).</summary>
        public double Step { get; init; } = double.NaN;

        /// <summary>Its built-in values for strategic states (StateTuning), written to the tuning file as <c>Key@State</c> lines when missing:
        /// "Desperate=0", "Desperate=true; Conservative=1.5". A state not listed uses its chain (Desperate: Threatened), then the base.</summary>
        public string? StateDefaults { get; init; }

        /// <summary>The built-in per-state values, parsed.</summary>
        internal IEnumerable<(TagRules.BotStrategicState State, string Value)> ParsedStateDefaults() =>
            (StateDefaults ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => part.Split('=', 2, StringSplitOptions.TrimEntries))
                .Where(pair => pair.Length == 2 && Enum.TryParse<TagRules.BotStrategicState>(pair[0], out _))
                .Select(pair => (Enum.Parse<TagRules.BotStrategicState>(pair[0]), pair[1]));
    }

    /// <summary>An object whose [Tunable] properties take a value per strategic state (a deck brain: DeckBotBrain.ApplyStateTuning).</summary>
    internal interface IStateTunable
    {
        void SetStateValue(PropertyInfo property, TagRules.BotStrategicState state, object value);
    }

    /// <summary>What a tunable is, for self-play tuning: a static number (one per process, each DuelSim side may override it through a
    /// TuningProfile), a brain's own (per brain), or a rule's hold cost (per brain).</summary>
    public enum TunableKind { Static, Brain, RuleWeight }

    /// <summary>One tunable number as self-play tuning sees it: its tuning-file key, its value now, and the range and step to try.</summary>
    public sealed record TuningEntry(string Key, TunableKind Kind, string Type, double Value, double Min, double Max, double Step, string Description);

    /// <summary>
    /// Registers scoring slots and built-in defaults before the scoring table is loaded.
    /// Legacy file values are available for explicitly selected imports and experiments.
    /// </summary>
    public static class Tuning
    {
        private static readonly object Gate = new();
        private static Dictionary<string, string>? _values;
        // The values being loaded (EnsureLoaded in progress on this thread, under Gate).
        private static Dictionary<string, string>? _loading;
        private static readonly HashSet<string> Listed = new(StringComparer.Ordinal);
        private static readonly HashSet<Type> AppliedTypes = new();
        // Old keys of numbers moved into a section (dropped by Tidy).
        private static readonly HashSet<string> Legacy = new(StringComparer.Ordinal);

        /// <summary>The tuning file in use (null when none was found and none could be created).</summary>
        public static string? FilePath { get; private set; }

        /// <summary>Numbers the file set at startup (for the log).</summary>
        public static int Overridden { get; private set; }

        /// <summary>Reads the file and sets every static tunable (once per process).</summary>
        public static void EnsureLoaded()
        {
            if (_values != null)
                return;
            lock (Gate)
            {
                if (_values != null)
                    return;
                if (_loading != null)
                    return; // re-entered while loading (a type whose initializer reads a tunable): it uses _loading
                FilePath = TuningFile.Find();
                var values = TuningFile.Read(FilePath);
                _loading = values;
                var missing = new List<string>();
                foreach (var type in typeof(Tuning).Assembly.GetTypes())
                {
                    const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                    foreach (var field in type.GetFields(flags))
                    {
                        if (field.GetCustomAttribute<TunableAttribute>() is not { } tunable || field.IsLiteral)
                            continue;
                        // A Tuned<T> holder: the file sets its Base; each DuelSim side may see its own value (TuningProfile).
                        var fieldValue = field.GetValue(null);
                        if (fieldValue is TunedSeries series)
                        {
                            Array entries = series.Defaults;
                            Apply(type, field.Name, entries.GetType(), () => entries, v => entries = (Array)v, tunable,
                                values, missing, TunableKind.Static);
                            series.Load($"{tunable.Section ?? type.Name}.{field.Name}", entries);
                        }
                        else if (fieldValue is ITuned tuned)
                        {
                            if (tuned.Slot < 0)
                            {
                                tuned.Slot = StaticTuned.Count;
                                StaticTuned[$"{tunable.Section ?? type.Name}.{field.Name}"] = tuned;
                            }
                            Apply(type, field.Name, tuned.ValueType, () => tuned.BaseValue, v => tuned.BaseValue = v, tunable, values, missing, TunableKind.Static);
                            foreach (var (state, value) in StateValues($"{tunable.Section ?? type.Name}.{field.Name}", tuned.ValueType, tunable, values, missing))
                                tuned.SetStateValue(state, value);
                        }
                        else if (!field.IsInitOnly)
                            Apply(type, field.Name, field.FieldType, () => field.GetValue(null), v => field.SetValue(null, v), tunable, values, missing, TunableKind.Static);
                    }
                    foreach (var prop in type.GetProperties(flags))
                        if (prop.GetCustomAttribute<TunableAttribute>() is { } tunable && prop.CanWrite)
                            Apply(type, prop.Name, prop.PropertyType, () => prop.GetValue(null), v => prop.SetValue(null, v), tunable, values, missing, TunableKind.Static);
                }
                DeckExplosiveness.Initialize();
                DefaultActionWeights.Initialize();
                TuningFile.Append(FilePath, missing);
                _values = values;
                _loading = null;
            }
        }

        private static readonly List<string> Pending = new();

        /// <summary>A named entry that isn't a field (a rule's weight or switch): the file's text for it, else <paramref name="fallback"/>,
        /// listed in the file at the next Flush when it's missing.</summary>
        public static string Entry(string key, string fallback, string description)
        {
            EnsureLoaded();
            lock (Gate)
            {
                if (RuleKeys.IsWeight(key) && HoldCosts.Resolve((_values ?? _loading!).TryGetValue(key, out string? held) ? held : fallback) is double cost)
                    Record(key, TunableKind.RuleWeight, typeof(double), cost, description, null);
                if ((_values ?? _loading!).TryGetValue(key, out string? text))
                    return text;
                if (Listed.Add(key))
                    Pending.Add($"{key} = {fallback}" + (description.Length > 0 ? $"   # {description}" : ""));
                return fallback;
            }
        }

        /// <summary>Rewrites the tuning files grouped by class and sorted.</summary>
        public static void Tidy()
        {
            lock (Gate)
                TuningFile.Tidy(FilePath, Legacy);
        }

        /// <summary>The file's text for a key, or null (no listing).</summary>
        public static string? Existing(string key)
        {
            EnsureLoaded();
            lock (Gate)
                return (_values ?? _loading!).TryGetValue(key, out string? text) ? text : null;
        }

        /// <summary>Writes the entries Entry found missing.</summary>
        public static void Flush()
        {
            lock (Gate)
            {
                TuningFile.Append(FilePath, Pending.ToList());
                Pending.Clear();
            }
        }

        /// <summary>Sets a brain's (or any object's) tunable instance properties from the file; lists the ones the file lacks.</summary>
        /// <param name="sharedDefaults">The shared numbers as they stood before the instance's own constructor ran (Snapshot): a deck brain
        /// that set one of them itself (Blackwing's PushSetTrapFactor) gets it under its own name, in its own file, so the shared line
        /// doesn't overwrite it.</param>
        public static void ApplyTo(object instance, IReadOnlyDictionary<string, object?>? sharedDefaults = null) =>
            ApplyTo(instance, sharedDefaults, null);

        internal static void ApplyTo(object instance, IReadOnlyDictionary<string, object?>? sharedDefaults,
            Dictionary<string, double>? snapshot)
        {
            EnsureLoaded();
            lock (Gate)
            {
                var table = TuningProfile.Current is { IsTable: true } selected ? selected : null;
                var missing = new List<string>();
                var own = instance.GetType();
                bool firstOwn = AppliedTypes.Add(own);
                for (var type = own; type != null && type != typeof(object); type = type.BaseType)
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                    bool first = type == own ? firstOwn : AppliedTypes.Add(type);
                    foreach (var prop in type.GetProperties(flags))
                    {
                        if (prop.GetCustomAttribute<TunableAttribute>() is not { } tunable || !prop.CanWrite)
                            continue;
                        string tableKey = $"{tunable.Section ?? type.Name}.{prop.Name}";
                        if (table != null && (prop.PropertyType == typeof(double) || prop.PropertyType == typeof(int) ||
                            prop.PropertyType == typeof(bool)))
                        {
                            object value = ProfileValue(table.Required(tableKey), prop.PropertyType)!;
                            prop.SetValue(instance, value);
                            if (instance is IStateTunable scoped)
                            {
                                var states = StateTuning.States.Select(state => (State: state,
                                    Value: ProfileValue(table.Required(StateTuning.Key(tableKey, state)), prop.PropertyType)!)).ToArray();
                                if (states.Any(entry => !Equals(entry.Value, value)))
                                    foreach (var entry in states)
                                        scoped.SetStateValue(prop, entry.State, entry.Value);
                            }
                            continue;
                        }
                        bool deckOwn = type != own && tunable.Section == null &&
                                       (_values!.ContainsKey($"{own.Name}.{prop.Name}") ||
                                        sharedDefaults != null && sharedDefaults.TryGetValue(prop.Name, out var shared) && !Equals(shared, prop.GetValue(instance)));
                        Apply(deckOwn ? own : type, prop.Name, prop.PropertyType, () => prop.GetValue(instance), v => prop.SetValue(instance, v), tunable,
                            _values!, (deckOwn ? firstOwn : first) ? missing : null, TunableKind.Brain);
                        // This side's own value (DuelSim self-play): under the key the file uses, or the deck's own name for a shared number.
                        string fileKey = $"{tunable.Section ?? (deckOwn ? own : type).Name}.{prop.Name}", ownKey = $"{own.Name}.{prop.Name}";
                        var baseValue = prop.GetValue(instance);
                        if (snapshot != null && baseValue is double or int or bool)
                            snapshot[tableKey] = Convert.ToDouble(baseValue, CultureInfo.InvariantCulture);
                        if (TuningProfile.Current is { } profile &&
                            (profile.Values.TryGetValue(fileKey, out double mine) ||
                             profile.Values.TryGetValue(ownKey, out mine)) && ProfileValue(mine, prop.PropertyType) is { } set)
                            prop.SetValue(instance, set);
                        // Its values per strategic state: the file's (or the built-in ones), then this side's profile over them.
                        if (instance is IStateTunable stateTunable)
                        {
                            var perState = StateValues(fileKey, prop.PropertyType, tunable, _values!, (deckOwn ? firstOwn : first) ? missing : null)
                                .ToDictionary(e => e.State, e => e.Value);
                            if (snapshot != null && baseValue is double or int or bool)
                                foreach (var state in StateTuning.States)
                                {
                                    var effective = baseValue;
                                    foreach (var fallback in StateTuning.Chain(state))
                                        if (perState.TryGetValue(fallback, out var configured))
                                        {
                                            effective = configured;
                                            break;
                                        }
                                    snapshot[StateTuning.Key(tableKey, state)] = Convert.ToDouble(effective, CultureInfo.InvariantCulture);
                                }
                            if (TuningProfile.Current is { } stateProfile)
                                foreach (var state in StateTuning.States)
                                    if ((stateProfile.Values.TryGetValue(StateTuning.Key(fileKey, state), out double v) ||
                                         stateProfile.Values.TryGetValue(StateTuning.Key(ownKey, state), out v)) && ProfileValue(v, prop.PropertyType) is { } stateSet)
                                        perState[state] = stateSet;
                            foreach (var (state, value) in perState)
                                stateTunable.SetStateValue(prop, state, value);
                        }
                    }
                }
                // This side's rule weights and switches (keys <Brain>.<rule>.BreakCost / .FollowBonus / .FireChance / .HardRule / .BrainPick,
                // for this brain or the shared DeckBotBrain).
                if (table != null && instance is DeckBotBrain tableBrain)
                    tableBrain.Rules.UseTable(table.RuleValues);
                else if (TuningProfile.Current is { } side && instance is DeckBotBrain brain)
                    foreach (var (key, number) in side.Values)
                    {
                        // <Brain>.<rule>.<weight>[@State], or <Brain>.<rule>.<switch>[@State] (the rule's probability or on/off).
                        if (RuleKeys.Find(key) is not { } found)
                            continue;
                        bool ours = false;
                        for (var type = own; type != null && type != typeof(object) && !ours; type = type.BaseType)
                            ours = type.Name == found.Brain;
                        if (!ours)
                            continue;
                        if (RuleKeys.Switches.Contains(found.Kind))
                            brain.Rules.Set(found.Rule, number);
                        else
                            brain.Rules.SetCost(found.Rule, number);
                    }
                TuningFile.Append(FilePath, missing);
            }
        }

        private static object? ProfileValue(double value, Type type) =>
            type == typeof(double) ? value : type == typeof(int) ? (int)Math.Round(value) : type == typeof(bool) ? value != 0 : null;

        // The static Tuned<T> holders by key (their Slot indexes a TuningProfile's overrides), and every tunable seen so far.
        private static readonly Dictionary<string, ITuned> StaticTuned = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, TuningEntry> EntriesByKey = new(StringComparer.Ordinal);

        internal static IReadOnlyDictionary<string, ITuned> Statics()
        {
            EnsureLoaded();
            lock (Gate)
                return new Dictionary<string, ITuned>(StaticTuned, StringComparer.Ordinal);
        }

        internal static Tuned<double> RegisterNumber(string key, double fallback, bool listInLegacy = true)
        {
            lock (Gate)
            {
                string? text = listInLegacy ? Entry(key, fallback.ToString(CultureInfo.InvariantCulture), "") : Existing(key);
                var number = new Tuned<double>(text != null && Parse(text, typeof(double)) is double value ? value : fallback)
                    { Slot = StaticTuned.Count };
                StaticTuned.Add(key, number);
                Record(key, TunableKind.Static, typeof(double), number.Base, "", null);
                foreach (var state in StateTuning.States)
                    if ((_values ?? _loading!).TryGetValue(StateTuning.Key(key, state), out string? configured) &&
                        Parse(configured, typeof(double)) is double stateValue)
                        ((ITuned)number).SetStateValue(state, stateValue);
                return number;
            }
        }

        /// <summary>Every tunable seen so far: all static ones once loaded, a brain's once that brain was tuned (DuelSim tuning tunes them all),
        /// the rule weights once a rule's weight was read.</summary>
        public static IReadOnlyList<TuningEntry> Entries()
        {
            EnsureLoaded();
            lock (Gate)
                return EntriesByKey.Values.OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
        }

        public static bool IsKnownKey(string key)
        {
            // A rule's switch (<Brain>.<rule>.FireChance / .HardRule / .BrainPick): every rule has one, listed or not.
            if (RuleKeys.IsSwitch(key))
                return true;
            lock (Gate)
                return EntriesByKey.ContainsKey(key);
        }

        /// <summary>
        /// A tunable's values per strategic state: each state's line in the file (<c>Key@State</c>), else its built-in one
        /// (TunableAttribute.StateDefaults, then listed in the file). States with neither are left out (their chain, then the base, applies).
        /// </summary>
        private static IEnumerable<(TagRules.BotStrategicState State, object Value)> StateValues(string key, Type valueType, TunableAttribute tunable,
            Dictionary<string, string> values, List<string>? missing)
        {
            var defaults = tunable.ParsedStateDefaults().ToDictionary(d => d.State, d => d.Value);
            var found = new List<(TagRules.BotStrategicState, object)>();
            foreach (var state in StateTuning.States)
            {
                string stateKey = StateTuning.Key(key, state);
                string? text = values.TryGetValue(stateKey, out string? inFile) ? inFile : defaults.GetValueOrDefault(state);
                if (text == null || Parse(text, valueType) is not { } parsed)
                    continue;
                if (inFile == null && missing != null && Listed.Add(stateKey))
                    missing.Add($"{stateKey} = {text}   # in the {state} state: {tunable.Description.Replace("\r", " ").Replace("\n", " ").Trim()}");
                found.Add((state, parsed));
            }
            return found;
        }

        private static void Record(string key, TunableKind kind, Type type, double value, string description, TunableAttribute? tunable)
        {
            var (min, max, step) = Range(key, type, value, tunable);
            EntriesByKey[key] = new TuningEntry(key, kind, type == typeof(int) ? "int" : type == typeof(bool) ? "bool" : "double", value, min, max, step,
                description.Replace("\r", " ").Replace("\n", " ").Trim());
        }

        /// <summary>
        /// The range and step self-play tuning tries for a number: the [Tunable] attribute's Min / Max / Step where given, else derived from the
        /// value: a step of 10% of it (at least 1 for whole numbers, 0.05 for a zero), from 0 to twice the value (a negative value: twice it up
        /// to 0), a chance or share in 0-1 kept there.
        /// </summary>
        public static (double Min, double Max, double Step) Range(string key, Type type, double value, TunableAttribute? tunable)
        {
            bool whole = type == typeof(int), flag = type == typeof(bool);
            string name = key[(key.LastIndexOf('.') + 1)..];
            bool share = !whole && value is >= 0 and <= 1 &&
                         new[] { "Chance", "Share", "Odds", "Probability", "Residual", "Floor" }.Any(w => name.Contains(w, StringComparison.Ordinal));
            double step = flag ? 1 : whole ? Math.Max(1, Math.Round(Math.Abs(value) * 0.1)) : value == 0 ? 0.05 : Math.Round(Math.Abs(value) * 0.1, 4);
            double min = flag ? 0 : value >= 0 ? 0 : 2 * value;
            double max = flag ? 1 : share ? 1 : value > 0 ? Math.Max(2 * value, value + step) : value < 0 ? 0 : whole ? 10 : 1;
            if (tunable != null)
            {
                if (!double.IsNaN(tunable.Min)) min = tunable.Min;
                if (!double.IsNaN(tunable.Max)) max = tunable.Max;
                if (!double.IsNaN(tunable.Step)) step = tunable.Step;
            }
            return (min, max, step);
        }

        /// <summary>An object's tunable instance properties declared on <paramref name="declaredOn"/> and its bases, by name: their values now.</summary>
        public static Dictionary<string, object?> Snapshot(object instance, Type declaredOn)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var type = declaredOn; type != null && type != typeof(object); type = type.BaseType)
                foreach (var prop in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (prop.GetCustomAttribute<TunableAttribute>() != null && prop.CanRead)
                        values[prop.Name] = prop.GetValue(instance);
            return values;
        }

        private static void Apply(Type type, string name, Type valueType, Func<object?> get, Action<object> set, TunableAttribute tunable,
            Dictionary<string, string> values, List<string>? missing, TunableKind kind)
        {
            string key = $"{tunable.Section ?? type.Name}.{name}";
            try
            {
                ApplyValue(key, type, name, valueType, get, set, tunable, values, missing);
            }
            finally
            {
                // Numbers only (the arrays stay shared and untuned).
                bool number = get() is double or int or bool;
                if (number && (kind == TunableKind.Static || !EntriesByKey.ContainsKey(key)))
                    Record(key, kind, valueType, Convert.ToDouble(get(), CultureInfo.InvariantCulture), tunable.Description, tunable);
            }
        }

        private static void ApplyValue(string key, Type type, string name, Type valueType, Func<object?> get, Action<object> set, TunableAttribute tunable,
            Dictionary<string, string> values, List<string>? missing)
        {
            // Moved to a section: a value set under its old key (Class.Name) carries over, and Tidy drops the old line.
            if (tunable.Section != null)
            {
                string legacy = $"{type.Name}.{name}";
                Legacy.Add(legacy);
                if (!values.ContainsKey(key) && values.TryGetValue(legacy, out string? old))
                {
                    values[key] = old;
                    if (missing != null && Listed.Add(key))
                    {
                        string d = tunable.Description.Replace("\r", " ").Replace("\n", " ").Trim();
                        missing.Add($"{key} = {old}" + (d.Length > 0 ? $"   # {d}" : ""));
                    }
                }
            }
            if (values.TryGetValue(key, out string? text))
            {
                if (Parse(text, valueType) is { } parsed)
                {
                    if (!Equals(parsed, get()) && Listed.Add(key))
                        Overridden++;
                    set(parsed);
                }
                return;
            }
            if (missing != null && Listed.Add(key))
            {
                string description = tunable.Description.Replace("\r", " ").Replace("\n", " ").Trim();
                missing.Add($"{key} = {Format(get())}" + (description.Length > 0 ? $"   # {description}" : ""));
            }
        }

        private static object? Parse(string text, Type type)
        {
            text = text.Trim().Replace("_", "");
            try
            {
                if (type == typeof(double))
                    return double.Parse(text, CultureInfo.InvariantCulture);
                if (type == typeof(int))
                    return int.Parse(text, CultureInfo.InvariantCulture);
                if (type == typeof(bool))
                    return bool.Parse(text);
                if (type == typeof(double[]))
                    return text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => double.Parse(p.Trim(), CultureInfo.InvariantCulture)).ToArray();
                if (type == typeof(int[]))
                    return text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => int.Parse(p.Trim(), CultureInfo.InvariantCulture)).ToArray();
            }
            catch (FormatException) { }
            return null;
        }

        private static string Format(object? value) => value switch
        {
            double d => d.ToString("0.#####", CultureInfo.InvariantCulture),
            double[] a => string.Join(", ", a.Select(d => d.ToString("0.#####", CultureInfo.InvariantCulture))),
            int[] a => string.Join(", ", a),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value?.ToString() ?? "",
        };

    }
}
