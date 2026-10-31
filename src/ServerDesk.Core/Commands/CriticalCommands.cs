using System.Text;
using System.Text.RegularExpressions;

namespace ServerDesk.Core.Commands;

/// <summary>A command line matched a critical rule; <see cref="Rule"/> is shown to the user.</summary>
public sealed record CriticalMatch(string Rule, string Segment);

/// <summary>A built-in rule: what it is called and the regex applied to one normalized command.</summary>
public sealed record CriticalRule(string Name, string Example);

/// <summary>
/// Recognizes commands that need confirmation on Production servers (design: "kritik komutlar onay
/// ister"). This is a warning and error-reduction layer, not a security boundary: aliases, scripts,
/// variables and anything assembled at run time get through.
/// </summary>
/// <remarks>
/// A command line is split into simple commands at <c>; &amp;&amp; || | &amp;</c>, newlines, <c>$(</c> and
/// backticks; wrappers like <c>sudo</c>, <c>env A=b</c>, <c>nohup</c> and paths (<c>/bin/rm</c>) are
/// removed before matching. User patterns are globs (<c>*</c> = anything) matched against the start
/// of each simple command, ignoring case.
/// </remarks>
public static partial class CriticalCommands
{
    private static readonly (CriticalRule Rule, Regex Pattern)[] BuiltIn =
    [
        (new("Özyinelemeli silme", "rm -rf"), Rx(@"^rm\s+(?:\S+\s+)*?(?:-[a-zA-Z]*[rR][a-zA-Z]*|--recursive)\b")),
        (new("Yeniden başlatma / kapatma", "reboot, shutdown"), Rx(@"^(?:reboot|shutdown|poweroff|halt)\b|^init\s+[06]\b")),
        (new("Servis durdurma / yeniden başlatma", "systemctl restart"),
            Rx(@"^systemctl\s+(?:\S+\s+)*?(?:stop|restart|kill|disable|mask|isolate|reboot|poweroff|halt)\b|^service\s+\S+\s+(?:stop|restart)\b")),
        (new("Kubernetes silme / boşaltma", "kubectl delete"), Rx(@"^kubectl\s+(?:\S+\s+)*?(?:delete|drain|replace\s+--force)\b")),
        (new("Docker kaldırma / durdurma", "docker rm, docker stop"),
            Rx(@"^docker\s+(?:compose\s+down|(?:container\s+|image\s+|volume\s+|network\s+)?(?:rm|rmi|kill|stop|prune)|system\s+prune)\b")),
        (new("Disk biçimlendirme / ham yazma", "mkfs, dd of="), Rx(@"^(?:mkfs(?:\.\w+)?|wipefs|fdisk|parted|sfdisk)\b|^dd\s+(?:.*\s)?of=")),
        (new("Veritabanı silme", "DROP TABLE, TRUNCATE"), Rx(@"(?<!\w)(?:drop\s+(?:table|database|schema|index|view|user)|truncate\s+(?:table\s+)?\w)")),
        (new("Süreç sonlandırma", "kill -9, killall"), Rx(@"^(?:killall|pkill)\b|^kill\s+(?:-9|-kill|-s\s+kill)\b")),
        (new("Özyinelemeli izin değişikliği", "chmod -R, chown -R"), Rx(@"^(?:chmod|chown|chgrp)\s+(?:\S+\s+)*?-[a-zA-Z]*R")),
        (new("Güvenlik duvarı sıfırlama", "iptables -F"), Rx(@"^(?:iptables|ip6tables)\s+(?:\S+\s+)*?-(?:F|X)\b|^ufw\s+(?:disable|reset)\b|^nft\s+flush\b")),
        (new("Kullanıcı silme", "userdel"), Rx(@"^(?:userdel|deluser|groupdel)\b")),
        (new("Paket kaldırma", "apt remove"), Rx(@"^(?:apt|apt-get|yum|dnf|zypper)\s+(?:\S+\s+)*?(?:remove|purge|erase|autoremove)\b")),
    ];

    /// <summary>The built-in rules; they are always active and cannot be removed.</summary>
    public static IReadOnlyList<CriticalRule> Rules { get; } = BuiltIn.Select(b => b.Rule).ToArray();

    /// <summary>The first critical rule the command line matches, or null.</summary>
    public static CriticalMatch? Check(string commandLine, IEnumerable<string>? userPatterns = null)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var globs = (userPatterns ?? []).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        foreach (var segment in Segments(commandLine))
        {
            foreach (var (rule, pattern) in BuiltIn)
                if (Matches(pattern, segment)) return new CriticalMatch(rule.Name, segment);
            foreach (var glob in globs)
                if (Matches(GlobRegex(glob), segment)) return new CriticalMatch($"Kullanıcı kuralı: {glob}", segment);
        }
        return null;
    }

    /// <summary>A match that runs out of time counts as critical: the user confirms instead of the check failing.</summary>
    private static bool Matches(Regex pattern, string segment)
    {
        try
        {
            return pattern.IsMatch(segment);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    /// <summary>A user pattern is usable when it is not blank and not just wildcards.</summary>
    public static bool IsValidPattern(string pattern) => pattern.Trim().Trim('*').Trim().Length > 0;

    /// <summary>Simple commands in the line, with wrappers and paths removed.</summary>
    internal static IEnumerable<string> Segments(string commandLine)
    {
        foreach (var raw in Separator().Split(commandLine))
        {
            var words = raw.Trim().Trim('(', ')', '{', '}').Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
            StripWrappers(words);
            if (words.Count == 0) continue;
            words[0] = words[0].Trim('\'', '"', '\\');
            var slash = words[0].LastIndexOf('/');
            if (slash >= 0 && slash < words[0].Length - 1) words[0] = words[0][(slash + 1)..];
            yield return string.Join(' ', words);
        }
    }

    private static void StripWrappers(List<string> words)
    {
        while (words.Count > 0)
        {
            var word = words[0];
            if (word is "sudo" or "doas")
            {
                words.RemoveAt(0);
                // sudo options; -u/-g/-C/-D/-h/-p/-r/-t/-U take a value.
                while (words.Count > 0 && words[0].StartsWith('-'))
                {
                    var option = words[0];
                    words.RemoveAt(0);
                    if (option == "--") break;
                    if (option.Length == 2 && "ugCDhprtU".Contains(option[1], StringComparison.Ordinal) && words.Count > 0) words.RemoveAt(0);
                }
            }
            else if (word is "env" or "nohup" or "time" or "exec" or "command" or "builtin" or "nice" or "ionice" or "stdbuf" or "!")
            {
                words.RemoveAt(0);
                while (words.Count > 0 && words[0].StartsWith('-')) words.RemoveAt(0);
            }
            else if (Assignment().IsMatch(word))
            {
                words.RemoveAt(0);
            }
            else if (word is "bash" or "sh" or "zsh" && words.Count > 2 && words[1] == "-c")
            {
                // bash -c 'rm -rf x': check the quoted command itself.
                var inner = string.Join(' ', words.Skip(2)).Trim('\'', '"');
                words.Clear();
                words.AddRange(inner.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            }
            else
            {
                return;
            }
        }
    }

    private static Regex GlobRegex(string glob)
    {
        // Prefix match: '*' is anything, a run of spaces is any whitespace, the rest is literal.
        var pattern = new StringBuilder("^");
        var lastWasSpace = false;
        foreach (var c in glob)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace) pattern.Append(@"\s+");
                lastWasSpace = true;
                continue;
            }
            lastWasSpace = false;
            pattern.Append(c == '*' ? ".*" : Regex.Escape(c.ToString()));
        }
        // Non-backtracking: a pattern like "a*a*a*b" cannot blow up on a long line.
        return new Regex(pattern.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, MatchTimeout);
    }

    /// <summary>
    /// <c>\b</c> in a rule means "end of word" where a hyphen or dot does not count as one, so
    /// <c>restart</c> does not match <c>restart-x</c>.
    /// </summary>
    private static Regex Rx(string pattern) =>
        new(pattern.Replace(@"\b", @"(?![\w.-])", StringComparison.Ordinal), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, MatchTimeout);

    /// <summary>A safety net only; a slow machine's first match must not hit it.</summary>
    private static TimeSpan MatchTimeout => TimeSpan.FromSeconds(1);

    [GeneratedRegex(@"\|\||&&|[;|&\n\r`]|\$\(")]
    private static partial Regex Separator();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex Assignment();
}
