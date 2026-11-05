using System.Text.RegularExpressions;

namespace Granite.Toolkit.Core.Sql;

/// <summary>
/// SQL carried in markdown files. Granite ships some database changes as
/// documentation rather than .sql files (Custodian.md holds the Custodian
/// token this way). Pure, so the harnesses check it.
/// </summary>
public static class MarkdownSql
{
    /// <summary>The bodies of the ```sql fenced blocks in a markdown file, in order.</summary>
    public static IReadOnlyList<string> ExtractSqlBlocks(string markdown)
    {
        var blocks = new List<string>();
        string text = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (Match m in Regex.Matches(text, @"```[ \t]*sql[ \t]*\n(?<body>.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            blocks.Add(m.Groups["body"].Value);
        return blocks;
    }
}
