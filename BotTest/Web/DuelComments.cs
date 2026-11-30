using System.Text.Json;
using OmegaBotWrapper.Logging;

namespace BotTest.Web;

internal sealed class DuelComments
{
    private readonly object _sync = new();
    private static string CommentsPath => Path.Combine(DuelLogOptions.Directory, "comments.jsonl");

    internal CommentEntry Save(string text, string deck, string? basePath, int decision)
    {
        int? line = null;
        string? logFile = basePath == null ? null : basePath + ".log";
        try
        {
            if (logFile != null && File.Exists(logFile))
            {
                using var stream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                int count = 0;
                while (reader.ReadLine() != null)
                    count++;
                line = count;
            }
        }
        catch (IOException)
        {
        }
        var entry = new CommentEntry(DateTimeOffset.Now, text, deck,
            logFile == null ? null : Path.GetFileName(logFile), decision > 0 ? decision : null, line);
        lock (_sync)
        {
            Directory.CreateDirectory(DuelLogOptions.Directory);
            File.AppendAllText(CommentsPath, JsonSerializer.Serialize(entry) + Environment.NewLine);
        }
        return entry;
    }

    private static CommentEntry? Parse(string line)
    {
        try { return JsonSerializer.Deserialize<CommentEntry>(line); }
        catch (JsonException) { return null; }
    }

    internal bool Change(DateTimeOffset timestamp, string? text)
    {
        lock (_sync)
        {
            if (!File.Exists(CommentsPath))
                return false;
            var lines = File.ReadAllLines(CommentsPath).ToList();
            int index = lines.FindLastIndex(line => Parse(line)?.Timestamp == timestamp);
            if (index < 0)
                return false;

            if (text == null)
                lines.RemoveAt(index);
            else
                lines[index] = JsonSerializer.Serialize(Parse(lines[index])! with { Text = text });

            string temporary = CommentsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temporary, lines);
                File.Move(temporary, CommentsPath, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
            return true;
        }
    }

    internal IReadOnlyList<CommentEntry> Read(int max)
    {
        lock (_sync)
        {
            if (!File.Exists(CommentsPath))
                return Array.Empty<CommentEntry>();
            return File.ReadAllLines(CommentsPath)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(Parse)
                .Where(c => c != null).Select(c => c!)
                .Reverse().Take(max).ToList();
        }
    }
}
