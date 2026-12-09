using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OmegaBotWrapper.Logging
{
    /// <summary> The score breakdown of one move on offer at a decision, from the search's note "score
    /// breakdown|move|score|lines|loss rate|lethal exposure|name=value;...|role|score interval|step^step..." with
    /// each step "label~us/them~now/next~score~interval~lines" (card units, 95% intervals, invariant numbers). The
    /// played move comes first, then the others by score. The.log gets text tables; the AI Room page draws its own
    /// from the terminal's "breakdown:" lines.
    /// </summary>
    public sealed class ScoreBreakdown
    {
        public const string Prefix = "score breakdown|";

        /// <param name="Rollout">Past the search tree's end: the brain's own play in a line (no score of its own).</param>
        public sealed record Step(string Label, bool Ours, bool TheirTurn, double Score, double Interval, int Lines, bool Rollout = false);

        /// <summary>Joins a part and its sub-row in a part's name ("Our cards (hand, field, graveyard) :: Hand"): sub-rows split a part
        /// (how the two sides' cards are worked out) and aren't counted again in the totals.</summary>
        public const string SubPart = " :: ";
        public const string CardChanges = SubPart + "Cards changed" + SubPart;
        /// <summary>Starts the card-move rows: "@moves :: shown|later :: what", valued at copies per scored line.</summary>
        public const string Moves = "@moves" + SubPart;

        public string Move { get; private init; } = "";
        public double Score { get; private init; }
        public double Interval { get; private init; }
        public int Lines { get; private init; }
        public double LossRate { get; private init; }
        public double Lethal { get; private init; }
        public bool Played { get; private init; }
        public string Divergence { get; private init; } = "";
        public string Basis { get; private init; } = "";
        public bool UsesRawScores { get; private init; }
        public double? TerminalLossScore { get; private init; }
        public List<(string Name, double Value)> Parts { get; } = new();
        public List<Step> Line { get; } = new();

        private IEnumerable<(string Name, double Value)> TopLevel => Parts.Where(p => !p.Name.Contains(SubPart));
        public IEnumerable<(string Name, double Value)> Positive => TopLevel.Where(p => p.Value > 0).OrderByDescending(p => p.Value);
        public IEnumerable<(string Name, double Value)> Negative => TopLevel.Where(p => p.Value < 0).OrderBy(p => p.Value);
        public double Net => TopLevel.Sum(p => p.Value);

        /// <summary>A part's sub-rows (its name before SubPart), largest first, by their own names.</summary>
        public IEnumerable<(string Name, double Value)> SubRows(string part)
        {
            var rows = Parts.Where(p => p.Name.StartsWith(part + SubPart, StringComparison.Ordinal) && !p.Name.Contains(CardChanges))
                .Select(p => (Name: p.Name.Substring(part.Length + SubPart.Length), p.Value));
            const string byCard = "By card" + SubPart;
            if (part is "CardAdvantageDelta (ours)" or "CardAdvantageDelta (opponent)" &&
                rows.Any(row => row.Name.StartsWith(byCard, StringComparison.Ordinal)))
                rows = rows.Where(row => row.Name.StartsWith(byCard, StringComparison.Ordinal));

            return rows.Select(row => (Name: row.Name.StartsWith(byCard, StringComparison.Ordinal)
                    ? DescribeContribution(part, row.Name.Substring(byCard.Length)) : WithoutCardId(row.Name), row.Value))
                .OrderByDescending(row => Math.Abs(row.Value));
        }

        private static readonly Regex CardId = new(@" \((\d{6,9})\)", RegexOptions.Compiled);
        private static readonly Regex CardChange = new(@"^([^:]+): (Added|Removed) (.*)$", RegexOptions.Compiled);

        private static string WithoutCardId(string text) => CardId.Replace(text, "", 1);

        private string DescribeContribution(string part, string label)
        {
            int separator = label.IndexOf(SubPart, StringComparison.Ordinal);
            string zone = separator < 0 ? "" : label.Substring(0, separator);
            string card = separator < 0 ? label : label.Substring(separator + SubPart.Length);
            string name = WithoutCardId(card);
            if (zone == "Normal draws excluded")
                return $"Excluded normal draw: {name}";
            if (name == "Live Vayu pairs")
                return name;

            string id = CardId.Match(card).Groups[1].Value;
            string prefix = part + CardChanges;
            double count = 0;
            foreach (var (key, value) in Parts.Where(row => row.Name.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var change = CardChange.Match(key.Substring(prefix.Length));
                if (!change.Success || (zone.Length > 0 && change.Groups[1].Value != zone))
                    continue;
                string changed = change.Groups[3].Value;
                bool sameCard = id.Length > 0
                    ? CardId.Match(changed).Groups[1].Value == id
                    : string.Equals(WithoutCardId(changed).Split(new[] { " (" }, StringSplitOptions.None)[0], name, StringComparison.OrdinalIgnoreCase);
                if (sameCard)
                    count += change.Groups[2].Value == "Added" ? value : -value;
            }

            string location = zone.ToLowerInvariant();
            if (Math.Abs(count) < 0.000001)
                return zone.Length == 0 ? $"Value changed for {name}" : $"Value changed for {name} ({location})";
            return count < 0
                ? "Removed " + name + (zone.Length == 0 ? "" : $" from {location}")
                : "Added " + name + (zone.Length == 0 ? "" : $" to {location}");
        }

        private static double Num(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

        public static ScoreBreakdown? Parse(string note)
        {
            if (!note.StartsWith(Prefix, StringComparison.Ordinal))
                return null;
            var fields = note.Substring(Prefix.Length).Split('|');
            if (fields.Length < 6)
                return null;
            var breakdown = new ScoreBreakdown
            {
                Move = fields[0],
                Score = Num(fields[1]),
                Lines = (int)Num(fields[2]),
                LossRate = Num(fields[3]),
                Lethal = Num(fields[4]),
                Played = fields.Length < 7 || fields[6] == "played",
                Interval = fields.Length > 7 ? Num(fields[7]) : 0,
                Divergence = fields.Length > 9 ? fields[9] : "",
                Basis = fields.Length > 10 ? fields[10] : "",
                UsesRawScores = fields.Length > 11 && fields[11] == "raw",
                TerminalLossScore = fields.Length > 12 ? Num(fields[12]) : null,
            };
            foreach (var row in fields[5].Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int at = row.LastIndexOf('=');
                if (at > 0)
                    breakdown.Parts.Add((row.Substring(0, at), Num(row.Substring(at + 1))));
            }
            if (fields.Length > 8)
                foreach (var step in fields[8].Split('^', StringSplitOptions.RemoveEmptyEntries))
                {
                    var f = step.Split('~');
                    if (f.Length >= 6)
                        breakdown.Line.Add(new Step(f[0], f[1] == "us", f[2] == "next", Num(f[3]), Num(f[4]), (int)Num(f[5]), f.Length > 6 && f[6] == "rollout"));
                }
            return breakdown;
        }

        private static string Signed(double v) => v.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture);
        private static string Plain(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        private string ScoreText(double value) => UsesRawScores ? value.ToString("R", CultureInfo.InvariantCulture) : Signed(value);
        private string IntervalText(double value) => UsesRawScores ? value.ToString("R", CultureInfo.InvariantCulture) : Plain(value);

        private string MoveTitle => Divergence.Length == 0 ? Move : $"{Move}, continuation via {Divergence}";

        /// <summary>A one-line summary: the move, its score with its interval, the net of its parts, its line.</summary>
        public string ToShortText(string first) =>
            $"{first}{(Played ? "played" : "alternative")}: {MoveTitle} ({(UsesRawScores ? "raw score" : "score")} {ScoreText(Score)} ±{IntervalText(Interval)}, net {Signed(Net)}{(UsesRawScores ? " cu" : "")}, {Lines} line(s))" +
            (Line.Count > 1 ? $"; line: {string.Join(" -> ", Line.Select(s => s.Label))}" : "") + Environment.NewLine;

        /// <summary>The breakdown as an aligned text table and its line: a heading line (after <paramref name="first"/>), then rows indented by <paramref name="indent"/>.</summary>
        public string ToText(string first, string indent)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{first}score breakdown, {(Played ? "played" : "alternative")}: {MoveTitle} ({(UsesRawScores ? "raw score" : "score")} {ScoreText(Score)} ±{IntervalText(Interval)} at 95%; " +
                          $"parts averaged over {Lines} line(s), card units against the tree's starting position)");
            if (Basis.Length > 0)
                sb.AppendLine(indent + (Basis == "shared"
                    ? "Scores use simulations from the final shown position, shared across move orders."
                    : "Scores use the simulations that reached the last shown step."));
            int width = Math.Max(36, TopLevel.Select(p => p.Name.Length).DefaultIfEmpty(0).Max()) + 2;
            void Section(string title, IEnumerable<(string Name, double Value)> rows)
            {
                var list = rows.ToList();
                sb.AppendLine($"{indent}{title.PadRight(width + 2)}{Signed(list.Sum(r => r.Value)),8}");
                if (list.Count == 0)
                    sb.AppendLine($"{indent}  (none)");
                foreach (var (name, value) in list)
                {
                    sb.AppendLine($"{indent}  {name.PadRight(width)}{Signed(value),8}");
                    foreach (var (sub, subValue) in SubRows(name).Where(r => Math.Abs(r.Value) >= 0.005))
                        sb.AppendLine($"{indent}      - {sub.PadRight(Math.Max(0, width - 6))}{Signed(subValue),8}");
                    string cardPrefix = name + CardChanges;
                    var changes = Parts.Where(p => p.Name.StartsWith(cardPrefix, StringComparison.Ordinal))
                        .OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
                    if (changes.Count > 0)
                        sb.AppendLine($"{indent}      Cards changed (average copies per scored line)");
                    foreach (var (card, copies) in changes)
                    {
                        string count = copies < 0.001 ? "<0.001" : copies.ToString("0.###", CultureInfo.InvariantCulture);
                        sb.AppendLine($"{indent}        - {WithoutCardId(card.Substring(cardPrefix.Length))} ({count})");
                    }
                }
            }
            foreach (var (when, title) in new[] { ("shown", "Cards moved in the steps shown"), ("later", "Cards moved later in the lines") })
            {
                string prefix = Moves + when + SubPart;
                var moved = Parts.Where(p => p.Name.StartsWith(prefix, StringComparison.Ordinal) && p.Value >= 0.05)
                    .OrderByDescending(p => p.Value).ToList();
                if (moved.Count == 0)
                    continue;
                sb.AppendLine($"{indent}{title} (times per line)");
                foreach (var (name, times) in moved)
                    sb.AppendLine($"{indent}  - {name.Substring(prefix.Length)} ({times.ToString("0.##", CultureInfo.InvariantCulture)})");
            }
            Section("Positive contributions", Positive);
            Section("Negative contributions", Negative);
            var neutral = TopLevel.Where(p => p.Value == 0).ToList();
            if (neutral.Count > 0)
                Section("No net contribution", neutral);
            sb.AppendLine($"{indent}{(UsesRawScores ? "Net contribution (card units)" : "Net contribution").PadRight(width + 2)}{Signed(Net),8}");
            if (LossRate > 0 || Lethal > 0)
                sb.AppendLine($"{indent}({LossRate:P0} of its lines lost outright, scored {ScoreText(TerminalLossScore ?? 0)}" +
                              (Lethal > 0 ? $"; lethal risk from the board left {Lethal:P0} on average, which scales a line's score down" : "") + ")");
            if (Line.Count > 0)
            {
                string title = Basis.Length == 0 ? "Best line" : "Scored continuation";
                sb.AppendLine($"{indent}{title} ({(UsesRawScores ? "raw score" : "score")} ±95% interval and lines per step):");
                int labelWidth = Math.Min(60, Line.Max(s => s.Label.Length)) + 2;
                for (int i = 0; i < Line.Count; i++)
                {
                    var s = Line[i];
                    string who = (s.Ours ? "us" : "them") + (s.TheirTurn ? ", their turn" : "");
                    sb.AppendLine(s.Rollout
                        ? $"{indent}  {i + 1,2}. {s.Label.PadRight(labelWidth)}{"",7}  {"",-6} {"",6}        ({who}; past the tree: the brain's play in its line, no score)"
                        : $"{indent}  {i + 1,2}. {s.Label.PadRight(labelWidth)}{ScoreText(s.Score),7} ±{IntervalText(s.Interval),-6} {s.Lines,6} lines  ({who})");
                }
            }
            return sb.ToString();
        }
    }
}
