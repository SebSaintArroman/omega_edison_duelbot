namespace BotTest.Game.AI.Brains;

/// <summary>An ordered scoring curve whose entries each have a numeric slot in the scoring table.</summary>
internal sealed class TunedSeries(Array defaults)
{
    private Tuned<double>[]? _entries;
    internal Array Defaults { get; } = defaults;
    internal int Length => _entries?.Length ?? Defaults.Length;
    internal double this[int index] => _entries is { } entries ? entries[index].Value : Convert.ToDouble(Defaults.GetValue(index));

    internal void Load(string key, Array values)
    {
        var entries = new Tuned<double>[values.Length];
        for (int i = 0; i < values.Length; i++)
            entries[i] = Tuning.RegisterNumber($"{key}.{i:D3}", Convert.ToDouble(values.GetValue(i)), listInLegacy: false);
        _entries = entries;
    }
}
