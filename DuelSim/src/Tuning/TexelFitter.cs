using System.Globalization;
using System.Text;
using BotTest.Decks;
using Microsoft.Data.Sqlite;

namespace DuelSim.Tuning;

/// <summary>
/// Texel fit on the position dataset (dataset/positions.db): no duels are played. Each turn-start position's score is
/// rebuilt from its stored terms (board parts + card advantage parts, card units, as the search adds them), and the
/// duel's result is predicted as sigmoid(score / K). Stage 1 fits K with today's weights; stage 2 fits one
/// multiplier per term at that K (1 = keep the term as it is), with an L2 pull towards 1 chosen by cross-validation
/// over whole duels. Bootstrap over duels gives each multiplier's 95% range. The output is a proposal: no weight is
/// changed here.
/// </summary>
public static class TexelFitter
{
    /// <summary>The terms, each in card units as the search counts it; together they make the position's score.</summary>
    // The card advantage terms are scaled by PlusOneBonus, and monsters count MonsterCardValue each (CardAdvantageScores).
    private static readonly (string Name, string Sql, string Tunables)[] Terms = BuildTerms();

    private static (string, string, string)[] BuildTerms()
    {
        string plus = ((double)BotTest.Game.AI.Brains.BoardEvaluator.PlusOneBonus).ToString("R", CultureInfo.InvariantCulture);
        string monster = ((double)BotTest.Game.AI.Brains.BoardEvaluator.MonsterCardValue).ToString("R", CultureInfo.InvariantCulture);
        return new (string, string, string)[]
        {
            ("Our board", "our_board", "BoardScore terms (our side)"),
            ("Their board", "their_board", "BoardScore terms (their side)"),
            ("Board dominance", "dominance", "Dominance"),
            ("Their threat to our board", "threat", "Threat"),
            ("Our clock on them", "our_clock", "BoardAssessment.ClockValue"),
            ("Their clock on us", "their_clock", "TheirClockShare / ClockValue"),
            ("Hand cards (count)", $"{plus} * (hand_us - hand_them)", "PlusOneBonus"),
            ("Hand card values", $"{plus} * (hand_value_us - hand_value_them)", "HandCardBase / HandAtkScale / hand values"),
            ("Monsters (count)", $"{plus} * {monster} * (monsters_us - monsters_them)", "MonsterCardValue"),
            ("Spells/traps (count)", $"{plus} * (spells_us - spells_them)", "PlusOneBonus"),
            ("Set trap values", $"{plus} * (set_trap_value_us - set_trap_value_them)", "set trap values"),
            ("Graveyard values", $"{plus} * (grave_value_us - grave_value_them)", "GraveValue"),
            ("Live Vayu pairs", $"{plus} * CASE WHEN p.grave_pairs > 0 THEN COALESCE((SELECT part.value FROM {{parts_table}} part " +
                $"JOIN part_names name ON name.id = part.part_id WHERE part.position_id = p.id AND name.name = '{BotTest.Game.AI.Brains.BoardEvaluator.LiveVayuPairPart}'), p.grave_pairs) ELSE 0 END",
                "grave pairs"),
        };
    }

    /// <summary>Below this many duels the per-term multipliers are flagged as unreliable (13 terms, positions within a duel move together).</summary>
    private const int MinDuelsForTerms = 100;

    private sealed record Row(double[] X, double Y, long Duel, string Deck);

    public static int Run(string[] args, SimPaths paths, TextWriter console)
    {
        string Option(string name, string fallback)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }
        string db = Option("--db", Path.Combine(paths.Dataset, "positions.db"));
        if (!File.Exists(db))
        {
            console.WriteLine($"no position dataset at {db}");
            return 1;
        }
        var decks = Option("--deck", "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string? since = args.Contains("--since") ? Option("--since", "") : null;
        int folds = int.Parse(Option("--folds", "5"), CultureInfo.InvariantCulture);
        int boots = int.Parse(Option("--bootstrap", "200"), CultureInfo.InvariantCulture);
        int seed = int.Parse(Option("--seed", "1"), CultureInfo.InvariantCulture);
        double scale = BotTest.Game.AI.Brains.BoardEvaluator.Scale;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (rows, skipped) = Load(db, decks, since, args.Contains("--live"), args.Contains("--include-tuned"));
        var report = new StringBuilder();
        void Say(string line = "")
        {
            console.WriteLine(line);
            report.AppendLine(line);
        }
        int duels = rows.Select(r => r.Duel).Distinct().Count();
        Say($"Texel fit on {db}");
        Say($"{rows.Count} positions from {duels} duels ({string.Join(", ", rows.GroupBy(r => r.Deck).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}"))})");
        foreach (var (why, count) in skipped.Where(s => s.Value > 0))
            Say($"  skipped {count}: {why}");
        if (rows.Count < 50 || duels < folds)
        {
            Say("too few positions to fit");
            return 1;
        }

        // Stage 1: K with today's weights.
        var ones = Enumerable.Repeat(1.0, Terms.Length).ToArray();
        double k = GoldenSection(x => LogLoss(rows, ones, x), 0.25, 50);
        Say();
        Say("Stage 1: the score's scale K (card units for a 73% win chance) with today's weights");
        Say($"  fitted K = {k:0.00}  (log-loss {LogLoss(rows, ones, k):0.0000});  baseline K = {scale:0.##} (log-loss {LogLoss(rows, ones, scale):0.0000});  coin flip 0.6931");

        // Stage 2: one multiplier per term at K, the L2 pull towards 1 picked by cross-validation over whole duels.
        var rng = new Random(seed);
        var duelIds = rows.Select(r => r.Duel).Distinct().OrderBy(_ => rng.Next()).ToList();
        var fold = duelIds.Select((d, i) => (d, i % folds)).ToDictionary(p => p.d, p => p.Item2);
        double[] lambdas = { 0, 0.0003, 0.001, 0.003, 0.01, 0.03, 0.1, 0.3 };
        double CrossValidated(double? lambda)
        {
            double total = 0;
            for (int f = 0; f < folds; f++)
            {
                var train = rows.Where(r => fold[r.Duel] != f).ToList();
                var test = rows.Where(r => fold[r.Duel] == f).ToList();
                var w = lambda is double l ? Fit(train, k, l) : ones;
                total += LogLoss(test, w, k) * test.Count;
            }
            return total / rows.Count;
        }
        double today = CrossValidated(null);
        var cv = lambdas.Select(l => (Lambda: l, Loss: CrossValidated(l))).ToList();
        var best = cv.MinBy(c => c.Loss);
        Say();
        Say($"Stage 2: one multiplier per term at K = {k:0.00}; held-out log-loss by duel ({folds} folds)");
        Say($"  today's weights {today:0.0000}");
        foreach (var (l, loss) in cv)
            Say($"  pull {l,-6:0.####} {loss:0.0000}{(l == best.Lambda ? "  <- best" : "")}");
        if (duels < MinDuelsForTerms)
            Say($"  !! only {duels} duels: K is usable, but {Terms.Length} multipliers need about {MinDuelsForTerms}+ duels; below that they chase noise");
        Say(best.Loss < today
            ? $"  the fit beats today's weights on unseen duels by {today - best.Loss:0.0000}"
            : "  the fit does NOT beat today's weights on unseen duels: the multipliers below are noise at this data size");

        var fitted = Fit(rows, k, best.Lambda);
        // Bootstrap over whole duels (positions in one duel move together).
        var byDuel = rows.GroupBy(r => r.Duel).Select(g => g.ToList()).ToList();
        var samples = new List<double[]>();
        for (int b = 0; b < boots; b++)
        {
            var sample = new List<Row>();
            for (int i = 0; i < byDuel.Count; i++)
                sample.AddRange(byDuel[rng.Next(byDuel.Count)]);
            samples.Add(Fit(sample, k, best.Lambda));
        }
        Say();
        Say($"Multipliers (1 = keep the term as it is; 95% range from {boots} bootstraps over duels)");
        Say($"  {"term",-28} {"mult",6} {"95% range",15} {"used in",8}  tunables");
        for (int j = 0; j < Terms.Length; j++)
        {
            var sorted = samples.Select(s => s[j]).OrderBy(v => v).ToList();
            double lo = sorted.Count > 0 ? sorted[(int)(0.025 * (sorted.Count - 1))] : double.NaN;
            double hi = sorted.Count > 0 ? sorted[(int)(0.975 * (sorted.Count - 1))] : double.NaN;
            int used = rows.Count(r => r.X[j] != 0);
            string flag = lo > 1 || hi < 1 ? "  *" : "";
            Say($"  {Terms[j].Name,-28} {fitted[j],6:0.00} {$"{lo:0.00} - {hi:0.00}",15} {used,8}  {Terms[j].Tunables}{flag}");
        }
        Say("  * = the 95% range leaves out 1: the data says this term's weight is off. A proposal only: nothing is changed.");
        Say($"done in {clock.Elapsed.TotalSeconds:0.0} s");

        Directory.CreateDirectory(paths.Tuning);
        string file = Path.Combine(paths.Tuning, $"texel-{DateTime.Now:yyyy-MM-dd_HHmmss}.txt");
        File.WriteAllText(file, report.ToString());
        console.WriteLine($"report: {file}");
        return 0;
    }

    private static (List<Row> Rows, Dictionary<string, int> Skipped) Load(string db, string[] decks, string? since, bool live, bool includeTuned)
    {
        var rows = new List<Row>();
        string tunedKey = includeTuned
            ? "decks without a bot (tuned variants)"
            : "played with a tuning file, or decks without a bot (--include-tuned keeps the tuning-file seats)";
        var skipped = new Dictionary<string, int>
        {
            ["cancelled or errored duels, or no result"] = 0,
            [tunedKey] = 0,
            ["other decks (--deck)"] = 0,
        };
        var known = DeckCatalog.Definitions.Select(d => d.DeckId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string columns = string.Join(", ", Terms.Select(t => $"({t.Sql})"));
        using var connection = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
        connection.Open();

        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"SELECT {columns.Replace("{parts_table}", "sim_parts")}, p.result, p.duel_id, CASE p.seat WHEN 0 THEN d.deck0 ELSE d.deck1 END, " +
                "CASE p.seat WHEN 0 THEN d.tuning0 ELSE d.tuning1 END, d.error, d.reason, d.time " +
                "FROM sim_positions p JOIN sim_duels d ON d.id = p.duel_id";
            using var reader = command.ExecuteReader();
            int n = Terms.Length;
            while (reader.Read())
            {
                // Columns after the terms: result n, duel n+1, deck n+2, tuning n+3, error n+4, reason n+5, time n+6.
                if (since != null && string.CompareOrdinal(reader.GetString(n + 6), since) < 0)
                    continue;
                if (reader.IsDBNull(n) || reader.GetInt32(n + 4) != 0 || reader.GetString(n + 5) == "cancelled")
                {
                    skipped["cancelled or errored duels, or no result"]++;
                    continue;
                }
                string deck = reader.GetString(n + 2);
                if (!known.Contains(deck) || !includeTuned && !reader.IsDBNull(n + 3))
                {
                    skipped[tunedKey]++;
                    continue;
                }
                if (decks.Length > 0 && !decks.Contains(deck, StringComparer.OrdinalIgnoreCase))
                {
                    skipped["other decks (--deck)"]++;
                    continue;
                }
                var x = new double[n];
                for (int j = 0; j < n; j++)
                    x[j] = reader.IsDBNull(j) ? 0 : reader.GetDouble(j);
                rows.Add(new Row(x, reader.GetDouble(n), reader.GetInt64(n + 1), deck));
            }
        }

        if (live)
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT {columns.Replace("{parts_table}", "live_parts")}, p.result, p.duel_id, d.deck, d.started " +
                "FROM live_positions p JOIN live_duels d ON d.id = p.duel_id";
            using var reader = command.ExecuteReader();
            int n = Terms.Length;
            while (reader.Read())
            {
                if (since != null && !reader.IsDBNull(n + 3) && string.CompareOrdinal(reader.GetString(n + 3), since) < 0)
                    continue;
                if (reader.IsDBNull(n))
                {
                    skipped["cancelled or errored duels, or no result"]++;
                    continue;
                }
                string deck = reader.IsDBNull(n + 2) ? "" : reader.GetString(n + 2);
                if (decks.Length > 0 && !decks.Any(d => deck.Contains(d, StringComparison.OrdinalIgnoreCase)))
                {
                    skipped["other decks (--deck)"]++;
                    continue;
                }
                var x = new double[n];
                for (int j = 0; j < n; j++)
                    x[j] = reader.IsDBNull(j) ? 0 : reader.GetDouble(j);
                // Live duel ids kept apart from DuelSim's.
                rows.Add(new Row(x, reader.GetDouble(n), -reader.GetInt64(n + 1), "live " + deck));
            }
        }
        return (rows, skipped);
    }

    private static double Sigmoid(double z) => 1 / (1 + Math.Exp(-z));

    private static double LogLoss(IReadOnlyList<Row> rows, double[] w, double k)
    {
        double total = 0;
        foreach (var r in rows)
        {
            double p = Math.Clamp(Sigmoid(Dot(w, r.X) / k), 1e-9, 1 - 1e-9);
            total -= r.Y * Math.Log(p) + (1 - r.Y) * Math.Log(1 - p);
        }
        return total / Math.Max(1, rows.Count);
    }

    private static double Dot(double[] a, double[] b)
    {
        double s = 0;
        for (int i = 0; i < a.Length; i++)
            s += a[i] * b[i];
        return s;
    }

    /// <summary>Newton's method on the mean log-loss plus lambda * sum (w - 1)^2, from w = 1 (exact in a few steps).</summary>
    private static double[] Fit(IReadOnlyList<Row> rows, double k, double lambda)
    {
        int n = Terms.Length;
        var w = Enumerable.Repeat(1.0, n).ToArray();
        // A tiny pull keeps terms that never appear in these rows at 1 instead of a singular step.
        double l = Math.Max(lambda, 1e-6);
        for (int iteration = 0; iteration < 50; iteration++)
        {
            var g = new double[n];
            var h = new double[n, n];
            foreach (var r in rows)
            {
                double p = Sigmoid(Dot(w, r.X) / k);
                double e = (p - r.Y) / k, c = p * (1 - p) / (k * k);
                for (int i = 0; i < n; i++)
                {
                    if (r.X[i] == 0)
                        continue;
                    g[i] += e * r.X[i];
                    for (int j = 0; j < n; j++)
                        h[i, j] += c * r.X[i] * r.X[j];
                }
            }
            for (int i = 0; i < n; i++)
            {
                g[i] = g[i] / rows.Count + 2 * l * (w[i] - 1);
                for (int j = 0; j < n; j++)
                    h[i, j] = h[i, j] / rows.Count + (i == j ? 2 * l : 0);
            }
            var step = Solve(h, g);
            double size = 0;
            for (int i = 0; i < n; i++)
            {
                w[i] -= step[i];
                size = Math.Max(size, Math.Abs(step[i]));
            }
            if (size < 1e-9)
                break;
        }
        return w;
    }

    /// <summary>Gaussian elimination with partial pivoting (the matrix is small and positive definite).</summary>
    private static double[] Solve(double[,] a, double[] b)
    {
        int n = b.Length;
        var m = (double[,])a.Clone();
        var x = (double[])b.Clone();
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int r = col + 1; r < n; r++)
                if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col]))
                    pivot = r;
            if (pivot != col)
            {
                for (int c = 0; c < n; c++)
                    (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]);
                (x[col], x[pivot]) = (x[pivot], x[col]);
            }
            for (int r = col + 1; r < n; r++)
            {
                double f = m[r, col] / m[col, col];
                for (int c = col; c < n; c++)
                    m[r, c] -= f * m[col, c];
                x[r] -= f * x[col];
            }
        }
        for (int r = n - 1; r >= 0; r--)
        {
            for (int c = r + 1; c < n; c++)
                x[r] -= m[r, c] * x[c];
            x[r] /= m[r, r];
        }
        return x;
    }

    private static double GoldenSection(Func<double, double> f, double lo, double hi)
    {
        double ratio = (Math.Sqrt(5) - 1) / 2;
        double a = lo, b = hi, c = b - ratio * (b - a), d = a + ratio * (b - a);
        for (int i = 0; i < 80; i++)
        {
            if (f(c) < f(d))
                b = d;
            else
                a = c;
            c = b - ratio * (b - a);
            d = a + ratio * (b - a);
        }
        return (a + b) / 2;
    }
}
