using System.Text.RegularExpressions;

namespace TacticalDisplay.Core.Services;

public enum ReleaseNotesLineKind { Heading, Bullet, Text }

public sealed record ReleaseNotesRun(string Text, bool IsBold, bool IsCode);

public sealed record ReleaseNotesLine(ReleaseNotesLineKind Kind, IReadOnlyList<ReleaseNotesRun> Runs)
{
    public string PlainText => string.Concat(Runs.Select(run => run.Text));
}

/// <summary>Reads the simple Markdown of a release description. Anything it does not know stays as plain text.</summary>
public static partial class ReleaseNotesText
{
    public static IReadOnlyList<ReleaseNotesLine> Parse(string? markdown)
    {
        var lines = new List<ReleaseNotesLine>();
        var text = Comment().Replace(markdown ?? string.Empty, string.Empty).ReplaceLineEndings("\n");
        foreach (var source in text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0))
        {
            var heading = source.TrimStart('#');
            if (heading.Length < source.Length && heading.StartsWith(' '))
                lines.Add(new(ReleaseNotesLineKind.Heading, Runs(heading.Trim())));
            else if (source.Length > 2 && source[0] is '-' or '*' && source[1] == ' ')
                lines.Add(new(ReleaseNotesLineKind.Bullet, Runs(source[2..].Trim())));
            else
                lines.Add(new(ReleaseNotesLineKind.Text, Runs(source)));
        }

        return lines;
    }

    private static List<ReleaseNotesRun> Runs(string text)
    {
        var runs = new List<ReleaseNotesRun>();
        text = Link().Replace(text, "$1");
        var position = 0;
        foreach (Match match in Marked().Matches(text))
        {
            if (match.Index > position) runs.Add(new(text[position..match.Index], false, false));
            var bold = match.Groups[1].Success;
            runs.Add(new(bold ? match.Groups[1].Value.Replace("`", "") : match.Groups[2].Value, bold, !bold));
            position = match.Index + match.Length;
        }

        if (position < text.Length) runs.Add(new(text[position..], false, false));
        return runs;
    }

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"\[([^\]\n]+)\]\([^)\s]+\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"\*\*(.+?)\*\*|`([^`]+)`")]
    private static partial Regex Marked();
}
