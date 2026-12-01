using System.Text.RegularExpressions;

namespace BotTest.Web;

// The installed build: release.txt (the version name, v1.9.2 (build-26)), else tag.txt (build-<n>, older packages), and
// the commit from version.txt. They sit in the package root, one folder above the bot. A build run from the repo has none
// of them and shows as a dev build. Shown as the terminal's first line and in the AI Room page's corner.
internal static class BuildVersion
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));

    public static string? Details { get; } = ReadFirstLine("version.txt");

    public static string Label { get; } = MakeLabel();

    private static string MakeLabel()
    {
        var name = ReadFirstLine("release.txt") ?? ReadFirstLine("tag.txt");
        var commit = Details is null ? null : Regex.Match(Details, @"commit (\S+)").Groups[1].Value;
        var label = string.IsNullOrEmpty(name) ? "dev build" : name;
        if (!string.IsNullOrEmpty(commit)) label += $" · {commit}";
        return label;
    }

    private static string? ReadFirstLine(string name)
    {
        var path = Path.Combine(Root, name);
        return File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() : null;
    }
}
