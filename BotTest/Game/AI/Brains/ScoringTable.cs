using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.VisualBasic.FileIO;
using OmegaBotWrapper;

namespace BotTest.Game.AI.Brains;

/// <summary>Loads complete, independently editable tuning columns into per-deck numeric profiles.</summary>
internal static class ScoringTable
{
    private const string FileName = "scoring-table.csv";
    private static readonly ConditionalWeakTable<DuelBotWrapper, TuningProfile> Bots = new();
    private static readonly Lazy<IReadOnlyDictionary<string, TuningProfile>> Profiles = new(Load);
    private static readonly TagRules.BotStrategicState[] States =
        [TagRules.BotStrategicState.Base, .. StateTuning.States];

    internal static DuelBotWrapper Attach(DuelBotWrapper bot, string deck)
    {
        if (ForDeck(deck) is { } profile)
            Attach(bot, profile);
        return bot;
    }

    internal static void Attach(DuelBotWrapper bot, TuningProfile profile)
    {
        Bots.Remove(bot);
        Bots.Add(bot, profile);
    }

    internal static TuningProfile? ForDeck(string deck)
    {
        if (TuningProfile.Current is { IsTable: false })
            return null; // An explicit DuelSim experiment selects its own tuning file.
        var profiles = Profiles.Value;
        if (profiles.Count == 0)
            return null; // Support installations and isolated experiments using the original tuning files.
        return profiles.TryGetValue(deck, out var profile)
            ? profile
            : throw new InvalidDataException($"No scoring table columns for deck '{deck}'.");
    }

    internal static void Start(DuelBotWrapper bot)
    {
        if (TuningProfile.Current is null && Bots.TryGetValue(bot, out var profile))
            TuningProfile.Use(profile);
    }

    /// <summary>Loads the deck's numbers into a throwaway brain: throws when a row this build needs is missing.</summary>
    internal static void Check(string deck, object brain)
    {
        using var scope = Use(deck);
        if (brain is DeckBotBrain deckBrain)
            deckBrain.ApplyTuning();
    }

    internal static void Detach(DuelBotWrapper bot) => Bots.Remove(bot);

    private static IReadOnlyDictionary<string, TuningProfile> Load()
    {
        var path = Find();
        if (path == null && Tuning.FilePath != null)
            return new Dictionary<string, TuningProfile>(StringComparer.OrdinalIgnoreCase);
        if (path == null)
            throw new FileNotFoundException($"Could not locate BotTest/{FileName}: the bot must run from a build inside the repo.");

        return Read(path);
    }

    internal static IReadOnlyDictionary<string, TuningProfile> Read(string path)
    {
        var profiles = new Dictionary<string, TuningProfile>(StringComparer.OrdinalIgnoreCase);
        using var reader = new TextFieldParser(path) { TrimWhiteSpace = false };
        reader.SetDelimiters(",");
        string[] header = reader.ReadFields() ?? [];
        const int valueStart = 1;
        if (header.Length <= valueStart || header[0] != "Key")
            throw new InvalidDataException("The scoring table requires a Key column and Deck@State columns.");
        var columns = new (string Deck, TagRules.BotStrategicState State)[header.Length - valueStart];
        var rows = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
        var seenColumns = new HashSet<(string, TagRules.BotStrategicState)>();
        for (int i = 0; i < columns.Length; i++)
        {
            string[] parts = header[i + valueStart].Split('@');
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) ||
                !Enum.TryParse(parts[1], out TagRules.BotStrategicState state) || !States.Contains(state) ||
                !seenColumns.Add((parts[0].ToUpperInvariant(), state)))
                throw new InvalidDataException($"Invalid or duplicate scoring column '{header[i + valueStart]}'.");
            columns[i] = (parts[0], state);
            rows.TryAdd(parts[0], new(StringComparer.Ordinal));
        }
        foreach (string deck in rows.Keys)
            if (States.Any(state => !seenColumns.Contains((deck.ToUpperInvariant(), state))))
                throw new InvalidDataException($"Scoring columns for '{deck}' must include every strategic state.");

        while (!reader.EndOfData)
        {
            long line = reader.LineNumber;
            string[] cells = reader.ReadFields() ?? [];
            if (cells.Length != header.Length || string.IsNullOrWhiteSpace(cells[0]) || cells[0].Contains('@'))
                throw new InvalidDataException($"Invalid scoring row {line}.");
            string tuningKey = TuningKey(cells[0]);
            for (int i = 0; i < columns.Length; i++)
            {
                var (deck, state) = columns[i];
                string key = state == TagRules.BotStrategicState.Base ? tuningKey : StateTuning.Key(tuningKey, state);
                if (!double.TryParse(cells[i + valueStart], NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                    !double.IsFinite(value) || !rows[deck].TryAdd(key, value))
                    throw new InvalidDataException($"Invalid or duplicate value in scoring row {line}, column '{header[i + valueStart]}'.");
            }
        }
        var staticKeys = Tuning.Statics().Keys;
        foreach (var (deck, values) in rows)
        {
            foreach (string key in staticKeys)
                if (!values.ContainsKey(key))
                    throw new InvalidDataException($"Missing scoring row '{key}' for '{deck}'.");
            profiles.Add(deck, new TuningProfile($"{Path.GetFileName(path)} ({deck})", values, isTable: true));
        }
        return profiles;
    }

    internal static string? Find()
    {
        if (Tuning.FilePath is { } legacy)
        {
            string adjacent = Path.Combine(Path.GetDirectoryName(legacy)!, FileName);
            return File.Exists(adjacent) ? adjacent : null;
        }

        // The one table: BotTest/scoring-table.csv in the repo the exe was built in (builds and publishes never copy it).
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string project = File.Exists(Path.Combine(directory.FullName, "BotTest.csproj"))
                ? directory.FullName : Path.Combine(directory.FullName, "BotTest");
            string source = Path.Combine(project, FileName);
            if (File.Exists(Path.Combine(project, "BotTest.csproj")) && File.Exists(source))
                return source;
        }

        // An installed package has no repo: Package-DuelBot.ps1 puts the release's copy in the package root, next to bot\.
        string packaged = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", FileName));
        return File.Exists(packaged) ? packaged : null;
    }

    internal static DeckScope Use(string deck)
    {
        var previous = TuningProfile.Current;
        TuningProfile.Use(ForDeck(deck) ?? previous);
        return new DeckScope(previous);
    }

    internal readonly struct DeckScope(TuningProfile? previous) : IDisposable
    {
        public void Dispose() => TuningProfile.Use(previous);
    }

    internal static void Write(TextWriter writer, IReadOnlyDictionary<string, Dictionary<string, double>> snapshots)
    {
        // Sorted as the table shows them, so a group's rows (and a rule's FireChance/weight rows) sit together.
        var keys = snapshots.Values.SelectMany(values => values.Keys).Where(key => !key.Contains('@'))
            .Distinct(StringComparer.Ordinal).OrderBy(TableKey, StringComparer.Ordinal);
        writer.Write("Key");
        foreach (string deck in snapshots.Keys)
            foreach (var state in States)
                writer.Write($",{deck}@{state}");
        writer.WriteLine();
        foreach (string key in keys)
        {
            // A deck that cannot use a deck-specific key still gets a populated cell.
            double seed = snapshots.Values.First(values => values.ContainsKey(key))[key];
            writer.Write(TableKey(key));
            foreach (var values in snapshots.Values)
                foreach (var state in States)
                {
                    string stateKey = state == TagRules.BotStrategicState.Base ? key : StateTuning.Key(key, state);
                    double value = values.GetValueOrDefault(stateKey, values.GetValueOrDefault(key, seed));
                    writer.Write(',');
                    writer.Write(value.ToString("R", CultureInfo.InvariantCulture));
                }
            writer.WriteLine();
        }
    }

    private static string TableKey(string key)
    {
        if (RuleKeys.Find(key) != null)
            return key;

        int dot = key.IndexOf('.');
        return dot < 0 ? key : key.Insert(dot + 1, Category(key[..dot], key[(dot + 1)..]) + ".");
    }

    private static string TuningKey(string key)
    {
        if (RuleKeys.Find(key) != null)
            return key;
        int dot = key.IndexOf('.');
        if (dot < 0)
            return key;
        int next = key.IndexOf('.', dot + 1);
        if (next < 0)
            return key;
        string name = key[(next + 1)..];
        return key.AsSpan(dot + 1, next - dot - 1).SequenceEqual(Category(key[..dot], name))
            ? key.Remove(dot + 1, next - dot)
            : key;
    }

    private static string Category(string owner, string name) => owner switch
        {
            "BoardAssessment" or "BoardEvaluator" => "BoardEvaluation",
            "CardRules" or "CardValues" or "EffectEvaluator" => "CardEvaluation",
            "DefaultActionScorer" or "DefaultBoardEvaluator" => "Heuristics",
            "DeckExplosiveness" or "OpponentDeckPredictor" => "OpponentModeling",
            "LineRules" => "LineScoring",
            "Mcts" or "Search" => "Search",
            "StandingState" or "TagRules" => "StrategicState",
            _ when owner.EndsWith("BotBrain", StringComparison.Ordinal) &&
                name is "NormalSummonPlayCost" or "RecursionPlayCost" => "PlayCost",
            // A deck brain's number: the group it declares (TableGroups: what it feeds).
            _ when owner.EndsWith("BotBrain", StringComparison.Ordinal) => TableGroups.Of(name)
                ?? throw new InvalidDataException($"{owner}.{name} needs a group: [Tunable(..., Group = TableGroups.X)]."),
            _ => "Parameter"
        };
}
