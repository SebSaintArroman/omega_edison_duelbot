using System.Diagnostics;
using System.Globalization;
using System.Text;
using BotTest.Game.AI.Brains;
using DuelSim.Match;
using Newtonsoft.Json;

namespace DuelSim.Tuning;

public sealed record EvolveOptions(
    string BaseDeck = "Vayu",
    string Name = "vayu-test",
    int Generations = 0,          // 0 = until stopped (Ctrl+C)
    int Duels = 100,
    int Workers = 6,
    int Mutations = 8,
    double Strength = 0.3,
    double Accept = 0.55,
    int BaselineEvery = 5,
    int BaselineDuels = 100,
    int Seed = 1,
    bool KeepDuels = false,
    string Format = "MasterDuel",
    string[]? Opponents = null,
    int SeedsPerOpponent = 3,
    int? SearchMs = null,
    int StageTrials = 100);

/// <summary>
/// Hill-climbs a deck bot's tunable parameters. &lt;name&gt;-existing is the current champion, &lt;name&gt;-challenger the challenger:
/// each generation the challenger is a mutation of the champion (a few parameters changed); they play N duels and the
/// challenger replaces the champion only if it wins at least the --accept share (so noise rarely wins). Every few
/// generations the champion also plays the untouched original deck, to catch overfitting to its own mirror.
/// Everything is written to tuning/ (variants, history.csv, evolve.log), so a stopped run carries on where it left off.
/// </summary>
public sealed class Evolver
{
    private const int StageReplays = 3;
    private const int ValidationDuels = 4;
    private readonly SimPaths _paths;
    private readonly EvolveOptions _o;
    private readonly TextWriter _console;
    private readonly List<Process> _running = new();

    public Evolver(SimPaths paths, EvolveOptions options, TextWriter console)
    {
        _paths = paths;
        _o = options;
        _console = console;
    }

    private string Champion => $"{_o.Name}-existing";
    private string Challenger => $"{_o.Name}-challenger";
    private string HistoryFile => Path.Combine(_paths.Tuning, $"{_o.Name}-history.csv");
    private string LogFile => Path.Combine(_paths.Tuning, $"{_o.Name}-evolve.log");

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var opponents = (_o.Opponents ?? []).Select(name => MatchRunner.FindDeck(_o.Format, name).DeckId).ToArray();
        if (_o.Duels < 1 || _o.Workers < 1 || _o.Mutations < 1 || _o.SeedsPerOpponent < 1 || _o.StageTrials < 1 ||
            !double.IsFinite(_o.Strength) || _o.Strength <= 0 || _o.SearchMs <= 0)
            throw new ArgumentException("Evolution needs positive duels, workers, mutations, strength, seeds per opponent and stage trials, and a positive search budget (the search is always on).");
        Directory.CreateDirectory(_paths.Tuning);
        var deck = MatchRunner.FindDeck(_o.Format, _o.BaseDeck);
        string schedulePath = Path.Combine(_paths.Tuning, $"{_o.Name}-schedule.json");
        if (opponents.Length > 0 || File.Exists(schedulePath))
        {
            string schedule = JsonConvert.SerializeObject(new
            {
                deck.DeckId, _o.Format, opponents, _o.SeedsPerOpponent, _o.Seed, _o.Duels, _o.Workers, _o.SearchMs, _o.StageTrials
            }, Formatting.Indented);
            if (File.Exists(schedulePath))
            {
                if (File.ReadAllText(schedulePath) != schedule)
                    throw new InvalidOperationException($"Use the original schedule to resume '{_o.Name}', or choose a new run name.");
            }
            else
            {
                if (File.Exists(HistoryFile))
                    throw new InvalidOperationException($"Use a new run name for the opponent schedule.");
                File.WriteAllText(schedulePath, schedule);
            }
        }
        var saved = Variant.LoadTable(_paths, Champion);
        var champion = Variant.TryLoad(_paths, Champion);
        // Existing JSON runs keep their original parameter model.
        var table = saved != null || champion == null ? ScoringTable.ForDeck(deck.DeckId) : null;
        if (saved is { } previous &&
            (table == null || !string.Equals(previous.Key, deck.DeckId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"'{Champion}' cannot resume with base deck '{deck.DeckId}'.");
        var (defaults, types) = Defaults(deck, table);
        bool useTable = table != null;
        void Save(Variant variant, string name)
        {
            if (useTable)
                Variant.SaveTable(_paths, name, deck.DeckId, new(variant.Params, StringComparer.Ordinal));
            else
                variant.Save(_paths, name);
        }

        if (saved is { } existing)
            champion = new Variant { Base = deck.DeckId, Params = new(
                existing.Value.Values.ToDictionary(), StringComparer.Ordinal) };
        if (champion == null)
        {
            champion = new Variant { Base = _o.BaseDeck, Note = "generation 0: the original's defaults",
                Params = new(defaults, StringComparer.Ordinal) };
            Save(champion, Champion);
            Log($"created {Champion} from {_o.BaseDeck}'s defaults ({defaults.Count} parameters)");
        }
        BackUpStartingParameters(useTable);
        // Parameters added to the brain since the champion was made start at their defaults.
        int savedCount = champion.Params.Count;
        foreach (var (name, value) in defaults)
            champion.Params.TryAdd(name, value);
        if (useTable && champion.Params.Count != savedCount)
            Save(champion, Champion);

        int generation = LastGeneration() + 1;
        if (!File.Exists(HistoryFile))
            File.WriteAllText(HistoryFile, "generation,time,kind,duels,champion_wins,challenger_wins,draws,errors,deck_outs,avg_turns,accepted,changes" + Environment.NewLine);

        int stage = 0;
        int stageTrials = 0;
        foreach (string line in File.ReadLines(HistoryFile).Skip(1))
        {
            string[] row = line.Split(',', 12);
            if (row.Length != 12)
                continue;
            if (row[2] == "stage-cleared")
            {
                stage++;
                stageTrials = 0;
            }
            else if (row[2] == "stage-trial")
                stageTrials++;
        }
        int stageDuels = checked(_o.Duels * StageReplays);
        MatchRunner.RunResult? stageChampion = null;
        Log($"evolving {_o.Name} from {_o.BaseDeck}: {_o.Duels} duels/generation on {_o.Workers} workers, {_o.Mutations} mutations " +
            $"(strength {_o.Strength}); starting at generation {generation}");

        for (int done = 0; (_o.Generations == 0 || done < _o.Generations) && !ct.IsCancellationRequested; done++, generation++)
        {
            string? opponent = null;
            int? stageSeed = null;
            if (opponents.Length > 0)
            {
                int opponentIndex = stage / _o.SeedsPerOpponent;
                if (opponentIndex >= opponents.Length)
                {
                    Log("completed the opponent schedule");
                    break;
                }
                opponent = opponents[opponentIndex];
                stageSeed = unchecked(_o.Seed + stage * _o.Duels);
                if (stageTrials >= _o.StageTrials)
                {
                    int validationSeed = unchecked(_o.Seed + opponents.Length * _o.SeedsPerOpponent * _o.Duels + stage * ValidationDuels);
                    Log($"stage {stage + 1}: testing the champion and original against {opponent} on {ValidationDuels} fresh paired seeds");
                    var original = await PlayAsync(generation, "validation-original", deck.DeckId, opponent, ValidationDuels, ct, validationSeed);
                    if (ct.IsCancellationRequested)
                        break;
                    var trained = await PlayAsync(generation, "validation-champion", Champion, opponent, ValidationDuels, ct, validationSeed);
                    if (ct.IsCancellationRequested)
                        break;
                    if (original.Errors != 0 || trained.Errors != 0 || original.Duels != ValidationDuels || trained.Duels != ValidationDuels)
                    {
                        Log("fresh-seed validation did not finish; it will be retried on resume");
                        return 2;
                    }
                    Log($"stage {stage + 1}: fresh-seed points, original {2 * original.WinsA + original.Draws}, champion {2 * trained.WinsA + trained.Draws}; advancing");
                    History(generation, "stage-cleared", trained with { WinsA = original.WinsA, WinsB = trained.WinsA }, false,
                        [$"original draws {original.Draws}"]);
                    stage++;
                    stageTrials = 0;
                    stageChampion = null;
                    continue;
                }
                if (stageChampion == null)
                {
                    Log($"stage {stage + 1}: opponent {opponent}, seed {stageSeed}");
                    stageChampion = await PlayStageAsync(generation, "stage-champion", Champion, opponent, stageSeed.Value, ct);
                    if (ct.IsCancellationRequested)
                        break;
                    if (stageChampion.Errors != 0 || stageChampion.Duels != stageDuels)
                    {
                        Log("champion match failed; the stage will be retried on resume");
                        return 2;
                    }
                }
            }

            // Challenger: a mutation of the champion.
            var candidates = useTable
                ? champion.Params.Where(pair => types.ContainsKey(pair.Key)).ToDictionary()
                : (IReadOnlyDictionary<string, double>)champion.Params;
            var rng = new Random(unchecked(_o.Seed * 7919 + generation));
            var (mutated, changes) = BrainParams.Mutate(candidates, types, _o.Mutations, _o.Strength, rng);
            if (changes.Count == 0)
            {
                Log("could not produce a changed parameter with these mutation settings");
                return 2;
            }
            foreach (var (key, value) in champion.Params)
                mutated.TryAdd(key, value);
            var challenger = new Variant { Base = _o.BaseDeck, Note = $"generation {generation} challenger: {string.Join("; ", changes)}", Params = mutated };
            Save(challenger, Challenger);
            Log($"gen {generation}: challenger = {string.Join("; ", changes)}");

            if (opponent != null && stageChampion != null)
            {
                var trial = await PlayStageAsync(generation, "stage-challenger", Challenger, opponent, stageSeed!.Value, ct);
                if (ct.IsCancellationRequested)
                    break;
                int championWins = stageChampion.WinsA;
                int championScore = 2 * championWins + stageChampion.Draws;
                int trialScore = 2 * trial.WinsA + trial.Draws;
                bool valid = trial.Errors == 0 && trial.Duels == stageDuels;
                bool improved = valid && trialScore > championScore;
                if (valid)
                    stageTrials++;
                if (improved)
                {
                    Save(challenger, Champion);
                    champion = challenger;
                    stageChampion = trial;
                }
                Log($"stage {stage + 1}, {stageTrials} completed challenger trials: champion {championScore}, challenger {trialScore} points" +
                    (valid ? (improved ? "; accepted" : "; rejected") : "; incomplete or failed trial") +
                    (valid && stageTrials == _o.StageTrials ? "; trial budget complete" : "; continuing on the same seeds"));
                History(generation, valid ? "stage-trial" : "stage-error",
                    trial with { WinsA = championWins, WinsB = trial.WinsA }, improved, changes);
                continue;
            }

            var r = await PlayAsync(generation, "match", Champion, Challenger, _o.Duels, ct);
            if (ct.IsCancellationRequested)
                break;
            int decided = r.WinsA + r.WinsB;
            double share = decided == 0 ? 0 : (double)r.WinsB / decided;
            bool accepted = decided > 0 && share >= _o.Accept && r.Errors == 0;
            Log($"gen {generation}: {Champion} {r.WinsA} - {r.WinsB} {Challenger} (challenger {share:P0}; draws {r.Draws}, errors {r.Errors}, deck-outs {r.DeckOuts}) " +
                (accepted ? "-> ACCEPTED, the challenger is the new champion" : "-> rejected"));
            History(generation, "match", r, accepted, changes);
            if (accepted)
            {
                champion = new Variant
                {
                    Base = _o.BaseDeck,
                    Note = $"champion since generation {generation} (beat the previous one {r.WinsB}-{r.WinsA}); changes vs {_o.BaseDeck}: " +
                           string.Join("; ", BrainParams.Diff(defaults, mutated)),
                    Params = mutated
                };
                Save(champion, Champion);
            }

            // Overfitting check: the champion against the untouched original.
            if (_o.BaselineEvery > 0 && generation % _o.BaselineEvery == 0 && !ct.IsCancellationRequested)
            {
                var b = await PlayAsync(generation, "baseline", Champion, _o.BaseDeck, _o.BaselineDuels, ct);
                int bd = b.WinsA + b.WinsB;
                double vsOriginal = bd == 0 ? 0 : (double)b.WinsA / bd;
                string diff = string.Join("; ", BrainParams.Diff(defaults, champion.Params));
                Log($"gen {generation}: baseline {Champion} {b.WinsA} - {b.WinsB} {_o.BaseDeck} (champion {vsOriginal:P0} vs the original); " +
                    $"champion's changes vs the original: {(diff.Length > 0 ? diff : "none")}");
                History(generation, "baseline", b, false, new List<string>());
            }
        }
        Log("stopped");
        return 0;
    }

    private void BackUpStartingParameters(bool useTable)
    {
        string folder = Path.Combine(_paths.Tuning, $"{_o.Name}-backups",
            DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff'Z'", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        if (ScoringTable.Find() is { } source)
            File.Copy(source, Path.Combine(folder, "scoring-table.csv"));
        string champion = useTable ? Variant.CsvPath(_paths, Champion) : Variant.PathFor(_paths, Champion);
        File.Copy(champion, Path.Combine(folder, Path.GetFileName(champion)));
        Log($"backed up starting parameters to {folder}");
    }

    private async Task<MatchRunner.RunResult> PlayStageAsync(int generation, string kind, string candidate, string opponent,
        int seed, CancellationToken ct)
    {
        var results = new List<MatchRunner.RunResult>();
        for (int replay = 1; replay <= StageReplays && !ct.IsCancellationRequested; replay++)
        {
            var result = await PlayAsync(generation, $"{kind}-{replay}", candidate, opponent, _o.Duels, ct, seed);
            results.Add(result);
            if (result.Errors != 0 || result.Duels != _o.Duels)
                break;
        }
        int duels = results.Sum(r => r.Duels);
        return new MatchRunner.RunResult(candidate, opponent, duels, results.Sum(r => r.WinsA), results.Sum(r => r.WinsB),
            results.Sum(r => r.Draws), results.Sum(r => r.Errors), results.Sum(r => r.DeckOuts),
            duels == 0 ? 0 : results.Sum(r => r.AverageTurns * r.Duels) / duels);
    }

    /// <summary>The base deck's parameter defaults (a fresh bot) and their types.</summary>
    private static (SortedDictionary<string, double> Values, Dictionary<string, Type> Types) Defaults(
        BotTest.Decks.DeckDefinition deck, TuningProfile? table)
    {
        var brain = BrainParams.FindBrain(deck.Factory()) ?? throw new InvalidOperationException($"no brain found in the {deck.DeckId} bot");
        var properties = BrainParams.Types(brain);
        if (table == null)
            return (BrainParams.Read(brain), properties);

        // Capture the active brain's keys. The complete CSV also contains rows for other brains.
        var active = new Dictionary<string, double>(StringComparer.Ordinal);
        ((DeckBotBrain)brain).CaptureTuning(active);
        var entries = BotTest.Game.AI.Brains.Tuning.Entries().ToDictionary(entry => entry.Key, StringComparer.Ordinal);
        var brainOwners = new HashSet<string>(StringComparer.Ordinal);
        for (var type = brain.GetType(); type != null; type = type.BaseType)
            brainOwners.Add(type.Name);
        var types = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (string key in table.Values.Keys)
        {
            string baseKey = StateTuning.TrySplit(key, out string name, out _) ? name : key;
            entries.TryGetValue(baseKey, out var entry);
            int separator = baseKey.IndexOf('.');
            string owner = separator < 0 ? baseKey : baseKey[..separator];
            bool activeStatic = entry?.Kind == TunableKind.Static &&
                (!owner.EndsWith("BotBrain", StringComparison.Ordinal) || brainOwners.Contains(owner));
            if (!active.ContainsKey(key) && !activeStatic)
                continue;
            if (entry?.Type == "bool")
                continue;
            types[key] = entry?.Type == "int" ||
                (entry == null && properties.GetValueOrDefault(baseKey[(baseKey.LastIndexOf('.') + 1)..]) == typeof(int))
                ? typeof(int) : typeof(double);
        }
        return (new(table.Values.ToDictionary(), StringComparer.Ordinal), types);
    }

    /// <summary>Plays A vs B over the workers (separate DuelSim processes, each its own share of the duels), combined.</summary>
    private async Task<MatchRunner.RunResult> PlayAsync(int generation, string kind, string a, string b, int duels,
        CancellationToken ct, int? stageSeed = null)
    {
        var folder = Path.Combine(_paths.Output, "evolve", _o.Name, $"gen-{generation:0000}-{kind}");
        Directory.CreateDirectory(folder);
        int workers = Math.Max(1, Math.Min(_o.Workers, duels / 2));
        // Even shares, so each worker alternates who goes first fairly.
        var shares = Enumerable.Range(0, workers).Select(i => duels / 2 / workers * 2).ToArray();
        for (int left = duels - shares.Sum(), i = 0; left > 0; left -= 2, i = (i + 1) % workers)
            shares[i] += Math.Min(2, left);

        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("can't find the DuelSim executable");
        var started = DateTime.Now;
        var tasks = new List<Task<MatchRunner.RunResult?>>();
        int seedOffset = 0;
        for (int i = 0; i < workers; i++)
        {
            if (shares[i] == 0)
                continue;
            int seed = stageSeed is int fixedSeed
                ? unchecked(fixedSeed + seedOffset)
                : unchecked(_o.Seed * 1_000_000 + generation * 1000 + (kind == "baseline" ? 500 : 0) + i * 50);
            seedOffset += shares[i];
            var result = Path.Combine(folder, $"worker-{i}.json");
            File.Delete(result);
            var args = $"run \"{a}\" \"{b}\" --duels {shares[i]} --seed {seed} --format {_o.Format} --no-bot-logs " +
                       $"--timeout-min 10 --out \"{Path.Combine(folder, $"worker-{i}")}\" --result \"{result}\"";
            if (_o.SearchMs is int search)
                args += $" --search {search}";
            if (stageSeed != null)
                args += " --no-replay-audit";
            tasks.Add(RunWorkerAsync(exe, args, Path.Combine(folder, $"worker-{i}.log"), result, ct));
        }
        _console.Write($"  gen {generation} {kind}: {a} vs {b}, {duels} duels on {tasks.Count} workers...");
        var results = (await Task.WhenAll(tasks)).Where(x => x != null).Select(x => x!).ToList();
        _console.WriteLine($" done in {(DateTime.Now - started).TotalMinutes:0.0} min");

        if (!_o.KeepDuels)
            foreach (var dir in Directory.GetDirectories(folder))
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }

        return new MatchRunner.RunResult(a, b, results.Sum(x => x.Duels), results.Sum(x => x.WinsA), results.Sum(x => x.WinsB),
            results.Sum(x => x.Draws), results.Sum(x => x.Errors) + (tasks.Count - results.Count), results.Sum(x => x.DeckOuts),
            results.Count > 0 ? results.Sum(x => x.AverageTurns * x.Duels) / Math.Max(1, results.Sum(x => x.Duels)) : 0);
    }

    private async Task<MatchRunner.RunResult?> RunWorkerAsync(string exe, string args, string logFile, string resultFile, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = _paths.Root
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("couldn't start a worker");
        lock (_running) _running.Add(process);
        await using var log = new StreamWriter(logFile, false, Encoding.UTF8);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
        finally
        {
            lock (_running) _running.Remove(process);
        }
        await log.WriteAsync((await stdout).Replace("\r", "\n"));
        await log.WriteAsync(await stderr);
        return File.Exists(resultFile) ? JsonConvert.DeserializeObject<MatchRunner.RunResult>(await File.ReadAllTextAsync(resultFile)) : null;
    }

    private int LastGeneration()
    {
        if (!File.Exists(HistoryFile))
            return 0;
        return File.ReadLines(HistoryFile).Skip(1)
            .Select(line => int.TryParse(line.Split(',')[0], out int g) ? g : 0)
            .DefaultIfEmpty(0).Max();
    }

    private void History(int generation, string kind, MatchRunner.RunResult r, bool accepted, List<string> changes) =>
        File.AppendAllText(HistoryFile, string.Join(",", generation, DateTime.Now.ToString("s", CultureInfo.InvariantCulture), kind, r.Duels,
            r.WinsA, r.WinsB, r.Draws, r.Errors, r.DeckOuts, r.AverageTurns.ToString("0.0", CultureInfo.InvariantCulture),
            accepted ? "yes" : "no", $"\"{string.Join("; ", changes)}\"") + Environment.NewLine);

    private void Log(string line)
    {
        var stamped = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}";
        _console.WriteLine(stamped);
        File.AppendAllText(LogFile, stamped + Environment.NewLine);
    }
}
