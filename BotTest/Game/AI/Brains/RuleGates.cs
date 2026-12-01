using System.Reflection;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Marks a static class whose public const string fields are rule names (e.g. VayuRules, DeckRules). Every rule a
    /// brain can apply is declared there, so tools (DuelSim's evolve) can list them all up front.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class RuleSetAttribute : Attribute
    {
        public RuleSetAttribute(params Type[] appliesTo) => AppliesTo = appliesTo;

        /// <summary>The brain types (and their subclasses) these rules belong to.</summary>
        public Type[] AppliesTo { get; }
    }

    /// <summary>
    /// Every rule constant declares exactly one kind (RuleGates checks it at start-up):
    /// <list type="bullet">
    /// <item>[BreakCost(w)]: the rule forbids a move (it holds that move back, DeckBotBrain.Hold): a search line that makes
    /// it pays w (card units). Table rows <c>&lt;Brain&gt;.&lt;rule&gt;.FireChance</c> and <c>&lt;Brain&gt;.&lt;rule&gt;.BreakCost</c>.</item>
    /// <item>[FollowBonus(w)]: the rule wants a move (it holds back the alternatives: ending the turn, other summons, other
    /// picks): every line that doesn't follow it pays w, the same as a bonus of w for following it. Rows
    /// <c>&lt;Brain&gt;.&lt;rule&gt;.FireChance</c> and <c>&lt;Brain&gt;.&lt;rule&gt;.FollowBonus</c>.</item>
    /// <item>[HardRule]: the search filters the move out, no line can make it: no weight, only the on/off switch
    /// <c>&lt;Brain&gt;.&lt;rule&gt;.HardRule</c> (1 on, 0 off).</item>
    /// <item>[BrainPick]: the rule only picks the brain's own move (the move the search compares its best against, kept on
    /// close calls); it registers no hold, so the search charges nothing for ignoring it. No weight, only the switch
    /// <c>&lt;Brain&gt;.&lt;rule&gt;.BrainPick</c> (1 always, 0 off, between: its chance).</item>
    /// </list>
    /// A weight is only ever what the search charges: a rule that registers no hold is a [BrainPick], not a 0 weight.
    /// Raise a weight when the user says a rule matters more; tiers in HoldCosts.
    /// </summary>
    public interface IRuleKind
    {
        /// <summary>The weight (card units), 0 for a hard rule.</summary>
        double Weight { get; }
    }

    /// <summary>A rule that forbids a move: a line making it pays this (see IRuleKind).</summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class BreakCostAttribute : Attribute, IRuleKind
    {
        public BreakCostAttribute(double weight) => Weight = weight;
        public double Weight { get; }
    }

    /// <summary>A rule that wants a move: a line not following it pays this, a bonus for following it (see IRuleKind).</summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class FollowBonusAttribute : Attribute, IRuleKind
    {
        public FollowBonusAttribute(double weight) => Weight = weight;
        public double Weight { get; }
    }

    /// <summary>A rule the search enforces as a filter: only on/off, no weight (see IRuleKind).</summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class HardRuleAttribute : Attribute, IRuleKind
    {
        public double Weight => 0;
    }

    /// <summary>A rule that only picks the brain's own move: no hold, no weight, only its switch (see IRuleKind).</summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class BrainPickAttribute : Attribute, IRuleKind
    {
        public double Weight => 0;
    }

    /// <summary>The table's rule keys: <c>&lt;Brain&gt;.&lt;rule&gt;.&lt;Kind&gt;</c> (a state's value: <c>...&lt;Kind&gt;@State</c>), the kind
    /// last so a rule's rows sort next to each other: <c>DeckBotBrain.deck.ryko-for-big-play.FireChance</c>, <c>....FollowBonus</c>.</summary>
    public static class RuleKeys
    {
        public const string FireChance = "FireChance";
        public const string HardRule = "HardRule";
        public const string BrainPick = "BrainPick";
        public const string BreakCost = "BreakCost";
        public const string FollowBonus = "FollowBonus";

        /// <summary>The on/off or probability kinds.</summary>
        public static readonly string[] Switches = { FireChance, HardRule, BrainPick };
        /// <summary>The weight kinds.</summary>
        public static readonly string[] Weights = { BreakCost, FollowBonus };

        public static string Key(string brain, string rule, string kind) => $"{brain}.{rule}.{kind}";

        /// <summary>A rule key's kind, its brain and its rule (with the key's "@State", if any), or null.</summary>
        public static (string Kind, string Brain, string Rule)? Find(string key)
        {
            int atState = key.IndexOf(StateTuning.Separator);
            string baseKey = atState < 0 ? key : key[..atState], state = atState < 0 ? "" : key[atState..];
            int dot = baseKey.IndexOf('.');
            if (dot <= 0)
                return null;
            foreach (var kind in Switches.Concat(Weights))
                if (baseKey.EndsWith("." + kind, StringComparison.Ordinal) && baseKey.Length > dot + kind.Length + 2)
                    return (kind, baseKey[..dot], baseKey[(dot + 1)..^(kind.Length + 1)] + state);
            return null;
        }

        public static bool IsWeight(string key) => Find(key) is { } f && Weights.Contains(f.Kind);
        public static bool IsSwitch(string key) => Find(key) is { } f && Switches.Contains(f.Kind);
    }

    /// <summary> A rule that holds a resource back (a spend: Machina Fortress's summon, Vayu, a synchro): its
    /// built-in weight in the Conservative strategic state is ConservativeHoldFactor times its base, written to
    /// the tuning file as its own <c>&lt;Brain&gt;.&lt;rule&gt;.BreakCost@Conservative</c> line (StateTuning).
    /// Declared on the rule's constant in any deck's rule set: <c>[ResourceHold] public const string X =
    /// "...";</c>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class ResourceHoldAttribute : Attribute
    {
    }

    /// <summary> A rule that plays around Heavy Storm or their traps (holding sets for Storm, no chip into backrow,
    /// defence under Mirror Force, the Torrential test, a likely Bottomless): its built-in probability in the
    /// Desperate strategic state is 0, written to the tuning file as <c>&lt;Brain&gt;.&lt;rule&gt;.FireChance@Desperate =
    /// 0</c> (StateTuning). Declared on the rule's constant in any deck's rule set: <c>[TrapFear] public const
    /// string X = "...";</c>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class TrapFearAttribute : Attribute
    {
    }

    /// <summary>
    /// A rule that only fires in these strategic states: its built-in probability is 0, and 1 in each state named (written to the tuning
    /// file as <c>&lt;Brain&gt;.&lt;rule&gt;.FireChance = 0</c> and <c>...@State = 1</c>; StateTuning). <c>[InStates("Conservative")]</c>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class InStatesAttribute : Attribute
    {
        public InStatesAttribute(params string[] states) => States = states;
        public string[] States { get; }
    }

    /// <summary>The tiers of a rule's weight, BreakCost or FollowBonus (card units; a card in hand is about 0.5-1, a 2000 body about 2.2).</summary>
    public static class HoldCosts
    {
        /// <summary>A mild preference: a line breaks it for about a card's worth of gain.</summary>
        public const double Light = 0.75;
        /// <summary>The default: a strong suggestion.</summary>
        public const double Standard = 1.5;
        /// <summary>An important rule: only a clearly better line (a kill, a big swing) breaks it.</summary>
        public const double Strong = 3;
        /// <summary>Nearly a ban: only lethal or avoiding a loss should break it.</summary>
        public const double Critical = 6;

        // The tiers are only a rule's starting cost: in the tuning file every rule has its own number. A tier word
        // left in the file still reads as its value.

        /// <summary>A declared cost as the tuning file writes it.</summary>
        public static string Number(double declared) => declared.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>A number (or a tier word, from older files) from the tuning file, in card units (null when it's neither).</summary>
        public static double? Resolve(string text) => text.Trim() switch
        {
            "Light" => Light,
            "Standard" => Standard,
            "Strong" => Strong,
            "Critical" => Critical,
            var t => double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : null,
        };
    }

    /// <summary>
    /// The probability each rule fires with when its conditions hold (FireChance; a hard rule's HardRule switch is 1 or 0).
    /// Defaults to 1 (always, as written); tuning can lower it, which also makes the bot a little less predictable. A rule at 0
    /// is switched off (candidate rules start there). Also each soft rule's weight for the search (BreakCost or FollowBonus, see
    /// IRuleKind). Both may differ per strategic state (StateTuning: the tuning file's <c>&lt;Brain&gt;.&lt;rule&gt;.FireChance@State</c>
    /// and <c>&lt;Brain&gt;.&lt;rule&gt;.BreakCost@State</c>, or this brain's own Set / SetCost with a "rule@State" name); a state
    /// without its own value uses its chain (Desperate: Threatened), then the base.
    /// </summary>
    public sealed class RuleGates
    {
        // This brain's own values (tuning: a profile, an evolve variant, the twin's copy), by rule or "rule@State".
        private readonly Dictionary<string, double> _probabilities = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _costs = new(StringComparer.Ordinal);

        // CostKey null: a hard rule or a brain pick (no weight); Hard tells them apart.
        private sealed record FileRule(bool Hard, string? CostKey, string ProbabilityKey, string? Cost, string?[] StateCosts, string? Probability, string?[] StateProbabilities);
        internal sealed record TableRule(double[] Costs, double[] Probabilities);
        private IReadOnlyDictionary<string, TableRule>? _table;

        internal void UseTable(IReadOnlyDictionary<string, TableRule> table) => _table = table;

        internal static IReadOnlyDictionary<string, TableRule> CompileTable(TuningProfile profile)
        {
            var result = new Dictionary<string, TableRule>(StringComparer.Ordinal);
            foreach (var (rule, file) in FileRules.Value)
            {
                var costs = new double[StateTuning.StateCount];
                var probabilities = new double[StateTuning.StateCount];
                costs[0] = file.CostKey == null ? 0 : Math.Max(0, profile.Required(file.CostKey));
                probabilities[0] = Math.Clamp(profile.Required(file.ProbabilityKey), 0, 1);
                foreach (var state in StateTuning.States)
                {
                    costs[(int)state] = file.CostKey == null ? 0 : Math.Max(0, profile.Required(StateTuning.Key(file.CostKey, state)));
                    probabilities[(int)state] = Math.Clamp(profile.Required(StateTuning.Key(file.ProbabilityKey, state)), 0, 1);
                }
                result.Add(rule, new TableRule(costs, probabilities));
            }
            return result;
        }

        /// <summary>A rule constant's kind attribute: exactly one of [BreakCost], [FollowBonus], [HardRule], [BrainPick].</summary>
        private static IRuleKind Kind(FieldInfo field)
        {
            var kinds = field.GetCustomAttributes().OfType<IRuleKind>().ToList();
            return kinds.Count == 1 ? kinds[0]
                : throw new InvalidOperationException($"Rule {field.DeclaringType?.Name}.{field.Name} needs exactly one of [BreakCost], [FollowBonus], [HardRule], [BrainPick] (has {kinds.Count}).");
        }

        // Rule name -> the tuning file's weight and probability, base and per state (with the built-in ones: its declared weight;
        // [ResourceHold]'s Conservative weight, [TrapFear]'s Desperate 0, [InStates]). Every weighted rule of the RuleSet classes gets
        // a weight line in the file (<Brain>.<rule>.BreakCost or <Brain>.<rule>.FollowBonus), a hard rule or a brain pick none (only
        // its switch: .HardRule / .BrainPick); per-state lines and probabilities only where they differ from the base.
        private static readonly Lazy<Dictionary<string, FileRule>> FileRules = new(() =>
        {
            var rules = new Dictionary<string, FileRule>(StringComparer.Ordinal);
            double conservativeFactor = Tuning.Existing("StandingState.ConservativeHoldFactor") is { } f &&
                double.TryParse(f, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double factor) ? factor : 1.5;
            foreach (var type in typeof(RuleGates).Assembly.GetTypes().Where(t => t.GetCustomAttribute<RuleSetAttribute>() != null))
            {
                // Filed under the brain the rule set belongs to.
                var appliesTo = type.GetCustomAttribute<RuleSetAttribute>()!.AppliesTo;
                string brain = appliesTo.Length > 0 ? appliesTo[0].Name : nameof(DeckBotBrain);
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string)))
                {
                    string rule = (string)field.GetRawConstantValue()!;
                    var kind = Kind(field);
                    bool hard = kind is HardRuleAttribute;
                    bool brainPick = kind is BrainPickAttribute;
                    string probabilityKey = RuleKeys.Key(brain, rule, hard ? RuleKeys.HardRule : brainPick ? RuleKeys.BrainPick : RuleKeys.FireChance);
                    string? costKey = hard || brainPick ? null : RuleKeys.Key(brain, rule, kind is FollowBonusAttribute ? RuleKeys.FollowBonus : RuleKeys.BreakCost);
                    string? cost = costKey == null ? null : Tuning.Entry(costKey, HoldCosts.Number(kind.Weight), "");
                    var stateCosts = new string?[StateTuning.StateCount];
                    var stateProbabilities = new string?[StateTuning.StateCount];
                    string? probability = Tuning.Existing(probabilityKey);
                    var inStates = field.GetCustomAttribute<InStatesAttribute>()?.States ?? Array.Empty<string>();
                    if (probability == null && inStates.Length > 0)
                        probability = Tuning.Entry(probabilityKey, "0", "the rule's probability outside the states it's for");
                    foreach (var state in StateTuning.States)
                    {
                        string? costDefault = costKey != null && state == TagRules.BotStrategicState.Conservative && field.GetCustomAttribute<ResourceHoldAttribute>() != null &&
                                              HoldCosts.Resolve(cost!) is double baseCost ? HoldCosts.Number(baseCost * conservativeFactor) : null;
                        string? stateCostKey = costKey == null ? null : StateTuning.Key(costKey, state);
                        stateCosts[(int)state] = stateCostKey == null ? null : Tuning.Existing(stateCostKey) ??
                            (costDefault != null ? Tuning.Entry(stateCostKey, costDefault, $"a resource hold, in the {state} state") : null);
                        string? probabilityDefault =
                            state == TagRules.BotStrategicState.Desperate && field.GetCustomAttribute<TrapFearAttribute>() != null ? "0"
                            : inStates.Contains(state.ToString()) ? "1" : null;
                        string stateProbabilityKey = StateTuning.Key(probabilityKey, state);
                        stateProbabilities[(int)state] = Tuning.Existing(stateProbabilityKey) ??
                            (probabilityDefault != null ? Tuning.Entry(stateProbabilityKey, probabilityDefault, $"the rule's probability in the {state} state") : null);
                    }
                    rules[rule] = new FileRule(hard, costKey,probabilityKey, cost, stateCosts, probability, stateProbabilities);
                }
            }
            Tuning.Flush();
            return rules;
        });

        private static double? Number(string? text) => text == null ? null : HoldCosts.Resolve(text);

        internal void CaptureTuning(Type brainType, Dictionary<string, double> snapshot)
        {
            foreach (var rule in Declared(brainType))
            {
                var file = FileRules.Value[rule];
                if (file.CostKey != null)
                    snapshot[file.CostKey] = Cost(rule);
                snapshot[file.ProbabilityKey] = Probability(rule);
                foreach (var state in StateTuning.States)
                {
                    if (file.CostKey != null)
                        snapshot[StateTuning.Key(file.CostKey, state)] = Cost(rule, state);
                    snapshot[StateTuning.Key(file.ProbabilityKey, state)] = Probability(rule, state);
                }
            }
        }

        /// <summary>The rule's weight (BreakCost or FollowBonus: what a search line pays for a move this rule held back, card
        /// units), in the base state. 0 for a hard rule or a brain pick.</summary>
        public double Cost(string rule) => Cost(rule, TagRules.BotStrategicState.Base);

        /// <summary>The rule's weight in this strategic state: this brain's value for the state (along its chain), the file's for
        /// it, this brain's base value, the file's, the declared weight. A hard rule: 0 (the search filters its moves).</summary>
        internal double Cost(string rule, TagRules.BotStrategicState state)
        {
            FileRules.Value.TryGetValue(rule, out var file);
            if (file != null && file.CostKey == null)
                return 0;
            if (_table != null && _table.TryGetValue(rule, out var specified))
                return specified.Costs[(int)state];
            foreach (var s in StateTuning.Chain(state))
            {
                if (_costs.TryGetValue(StateTuning.Key(rule, s), out double own))
                    return own;
                if (Number(file?.StateCosts[(int)s]) is double fromFile)
                    return fromFile;
            }
            return _costs.TryGetValue(rule, out double c) ? c : DefaultCost(rule);
        }

        /// <summary>This brain's own cost for a rule ("rule" or "rule@State").</summary>
        public void SetCost(string rule, double cost) => _costs[rule] = Math.Max(0, cost);

        /// <summary>A rule's weight from the tuning file (a tier or a number), which starts as its declared weight; 0 for a hard
        /// rule or an unknown name.</summary>
        public static double DefaultCost(string rule) =>
            FileRules.Value.TryGetValue(rule, out var file) && Number(file.Cost) is double c ? c : 0;

        /// <summary>Whether the rule is a hard rule (the search filters its moves; only an on/off switch).</summary>
        public static bool IsHard(string rule) => FileRules.Value.TryGetValue(rule, out var file) && file.Hard;

        /// <summary>Rules whose probability isn't 1 by default (candidate rules written switched off).</summary>
        public static readonly Dictionary<string, double> DefaultOverrides = new(StringComparer.Ordinal);

        /// <summary>A rule's probability in the base state.</summary>
        public double Probability(string rule) => Probability(rule, TagRules.BotStrategicState.Base);

        /// <summary>A rule's probability in this strategic state: as Cost, this brain's then the file's for the state, then the base.</summary>
        internal double Probability(string rule, TagRules.BotStrategicState state)
        {
            if (_table != null && _table.TryGetValue(rule, out var specified))
                return specified.Probabilities[(int)state];
            FileRules.Value.TryGetValue(rule, out var file);
            foreach (var s in StateTuning.Chain(state))
            {
                if (_probabilities.TryGetValue(StateTuning.Key(rule, s), out double own))
                    return own;
                if (Number(file?.StateProbabilities[(int)s]) is double fromFile)
                    return Math.Clamp(fromFile, 0, 1);
            }
            return _probabilities.TryGetValue(rule, out double p) ? p : Default(rule);
        }

        /// <summary>This brain's own probability for a rule ("rule" or "rule@State").</summary>
        public void Set(string rule, double probability) => _probabilities[rule] = Math.Clamp(probability, 0, 1);

        /// <summary>Every value this brain set itself (a search twin copies its brain's).</summary>
        public void CopyFrom(RuleGates other)
        {
            _table = other._table;
            foreach (var (rule, p) in other._probabilities)
                _probabilities[rule] = p;
            foreach (var (rule, c) in other._costs)
                _costs[rule] = c;
        }

        /// <summary>Rolls the rule in this strategic state: true when it fires. Rules at 1 never roll.</summary>
        internal bool Roll(string rule, TagRules.BotStrategicState state, out double probability)
        {
            probability = Probability(rule, state);
            return probability >= 0.5; // no roll: a rule set to fire half the time or more fires, below that it does not
        }

        /// <summary>Every rule declared for this brain type (RuleSet classes in its assembly that apply to it).</summary>
        public static List<string> Declared(Type brainType)
        {
            var names = new List<string>();
            foreach (var type in brainType.Assembly.GetTypes())
            {
                if (type.GetCustomAttribute<RuleSetAttribute>() is not { } set || !set.AppliesTo.Any(t => t.IsAssignableFrom(brainType)))
                    continue;
                names.AddRange(type.GetFields(BindingFlags.Public | BindingFlags.Static)
                    .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                    .Select(f => (string)f.GetRawConstantValue()!));
            }
            return names.Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
        }

        /// <summary>The default probability of a rule: the tuning file's base line, else 1 unless it's a switched-off candidate.</summary>
        public static double Default(string rule) =>
            FileRules.Value.TryGetValue(rule, out var file) && Number(file.Probability) is double fromFile ? Math.Clamp(fromFile, 0, 1)
            : DefaultOverrides.TryGetValue(rule, out double d) ? d : 1.0;
    }
}
