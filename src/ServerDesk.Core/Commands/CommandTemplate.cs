using System.Text;
using System.Text.RegularExpressions;

namespace ServerDesk.Core.Commands;

/// <summary>
/// Command templates with <c>${name}</c> placeholders (design: "journalctl -u ${servis} -n ${satir}").
/// Values are shell-quoted when rendered, so a value cannot add commands of its own.
/// </summary>
public static partial class CommandTemplate
{
    /// <summary>Placeholder names in order of first use, without duplicates.</summary>
    public static IReadOnlyList<string> Variables(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Placeholder().Matches(command).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Replaces every placeholder with its quoted value.</summary>
    /// <exception cref="ArgumentException">A placeholder has no value.</exception>
    public static string Render(string command, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(values);
        return Placeholder().Replace(command, m =>
        {
            var name = m.Groups[1].Value;
            if (!values.TryGetValue(name, out var value) || value.Length == 0)
                throw new ArgumentException($"“{name}” değişkeni boş.", nameof(values));
            return Quote(value);
        });
    }

    /// <summary>
    /// POSIX shell quoting: plain words stay as they are, anything else is single-quoted with
    /// embedded quotes written as <c>'\''</c>.
    /// </summary>
    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 0 && SafeWord().IsMatch(value)) return value;
        var quoted = new StringBuilder("'");
        foreach (var c in value) quoted.Append(c == '\'' ? @"'\''" : c.ToString());
        return quoted.Append('\'').ToString();
    }

    [GeneratedRegex(@"\$\{([A-Za-z_\p{L}][A-Za-z0-9_\p{L}]*)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^[A-Za-z0-9_./:=@%+,-]+$")]
    private static partial Regex SafeWord();
}
