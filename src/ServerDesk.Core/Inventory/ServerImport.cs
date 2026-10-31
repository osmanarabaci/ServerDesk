using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ServerDesk.Core.Inventory;

/// <summary>
/// A server read from ~/.ssh/config or a CSV file, before it is added to the inventory. Never holds
/// a secret: <see cref="User"/> only picks a matching vault profile.
/// </summary>
public sealed record ImportCandidate(
    int Line,
    string Name,
    string Host,
    ServerEnvironment Environment,
    ServerOs Os,
    IReadOnlyList<string> GroupPath,
    IReadOnlyList<string> Tags,
    IReadOnlyList<(EndpointProtocol Protocol, int Port)> Endpoints,
    string? User,
    string? Notes);

/// <summary>A line the reader could not use, with the reason (shown in the preview).</summary>
public sealed record ImportProblem(int Line, string Message);

public sealed record ImportResult(IReadOnlyList<ImportCandidate> Candidates, IReadOnlyList<ImportProblem> Problems);

public static partial class ImportNames
{
    /// <summary>Environment from the name: prd/prod/production, stg/staging, dev/development, tst/test/qa as a separate part.</summary>
    public static ServerEnvironment GuessEnvironment(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        foreach (var part in NameParts().Split(name.ToLowerInvariant()))
        {
            switch (part)
            {
                case "prd" or "prod" or "production":
                    return ServerEnvironment.Production;
                case "stg" or "stage" or "staging":
                    return ServerEnvironment.Staging;
                case "dev" or "development":
                    return ServerEnvironment.Development;
                case "tst" or "test" or "qa":
                    return ServerEnvironment.Test;
            }
        }
        return ServerEnvironment.Unspecified;
    }

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NameParts();
}

/// <summary>
/// Reads OpenSSH client configuration: each concrete <c>Host</c> alias becomes a server with its
/// HostName, Port and User. Patterns (*, ?, !), Match blocks and Include are skipped;
/// IdentityFile and other options are not imported.
/// </summary>
public static class SshConfigParser
{
    public static ImportResult Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var candidates = new List<ImportCandidate>();
        var problems = new List<ImportProblem>();
        List<(string Alias, int Line)> aliases = [];
        string? hostName = null, user = null;
        int? port = null;
        var inMatch = false;

        void Flush()
        {
            foreach (var (alias, line) in aliases)
            {
                var host = (hostName ?? alias).Replace("%h", alias, StringComparison.Ordinal);
                candidates.Add(new ImportCandidate(line, alias, host, ImportNames.GuessEnvironment(alias), ServerOs.Linux, [], [],
                    [(EndpointProtocol.Ssh, port ?? 22)], user, null));
            }
            aliases = [];
            hostName = user = null;
            port = null;
        }

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var (key, value) = Split(line);
            switch (key)
            {
                case "host":
                    Flush();
                    inMatch = false;
                    foreach (var pattern in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var alias = pattern.Trim('"');
                        if (alias.IndexOfAny(['*', '?', '!']) < 0) aliases.Add((alias, i + 1));
                    }
                    break;
                case "match":
                    Flush();
                    inMatch = true;
                    break;
                case "include":
                    problems.Add(new ImportProblem(i + 1, $"Include atlandı: {value} (dosyayı ayrıca içe aktarın)"));
                    break;
                case "hostname" when !inMatch:
                    hostName = value.Trim('"');
                    break;
                case "user" when !inMatch:
                    user = value.Trim('"');
                    break;
                case "port" when !inMatch:
                    if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536) port = p;
                    else problems.Add(new ImportProblem(i + 1, $"Geçersiz port: {value}"));
                    break;
            }
        }
        Flush();
        return new ImportResult(candidates, problems);
    }

    /// <summary>"Key value" or "Key=value"; keys are case-insensitive.</summary>
    private static (string Key, string Value) Split(string line)
    {
        var end = line.IndexOfAny([' ', '\t', '=']);
        if (end < 0) return (line.ToLowerInvariant(), "");
        var key = line[..end].ToLowerInvariant();
        var value = line[end..].TrimStart(' ', '\t');
        if (value.StartsWith('=')) value = value[1..].TrimStart(' ', '\t');
        return (key, value.Trim());
    }
}

/// <summary>
/// The server list as CSV: name, host, environment, os, group ("Müşteri A/Prod"), tags (";"),
/// a port column per protocol (empty: no such connection), notes. Never contains secrets.
/// </summary>
public static class ServerCsv
{
    public static IReadOnlyList<string> Columns { get; } = ["name", "host", "environment", "os", "group", "tags", "ssh", "rdp", "mssql", "postgresql", "mysql", "notes"];

    private static readonly (string Column, EndpointProtocol Protocol)[] Ports =
    [
        ("ssh", EndpointProtocol.Ssh), ("rdp", EndpointProtocol.Rdp), ("mssql", EndpointProtocol.Mssql),
        ("postgresql", EndpointProtocol.PostgreSql), ("mysql", EndpointProtocol.MySql),
    ];

    /// <summary>A header and two example rows, for "Örnek CSV".</summary>
    public static string Template =>
        string.Join(",", Columns) + "\r\n" +
        "PRD-WEB-01,10.0.1.10,production,linux,Müşteri A/Prod,web;nginx,22,,,,,Ön yüz\r\n" +
        "TST-SQL-01,10.0.2.20,test,windows,Müşteri A/Test,sql,,3389,1433,,,\r\n";

    public static ImportResult Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var rows = Rows(text.TrimStart('﻿')).ToList();
        if (rows.Count == 0) return new ImportResult([], [new ImportProblem(1, "Dosya boş.")]);

        var header = rows[0].Fields.Select(h => h.Trim().ToLowerInvariant()).ToList();
        int Index(string column) => header.IndexOf(column);
        if (Index("name") < 0 || Index("host") < 0)
            return new ImportResult([], [new ImportProblem(rows[0].Line, "Başlık satırında en az 'name' ve 'host' sütunları olmalı.")]);

        var candidates = new List<ImportCandidate>();
        var problems = new List<ImportProblem>();
        foreach (var (line, fields) in rows.Skip(1))
        {
            string Field(string column) => Index(column) is var i and >= 0 && i < fields.Count ? Unprotect(fields[i].Trim()) : "";
            if (fields.All(f => f.Trim().Length == 0)) continue;

            var name = Field("name");
            var host = Field("host");
            if (name.Length == 0 || host.Length == 0)
            {
                problems.Add(new ImportProblem(line, "Ad ve host gerekli."));
                continue;
            }
            if (!TryEnvironment(Field("environment"), name, out var environment))
            {
                problems.Add(new ImportProblem(line, $"Bilinmeyen ortam: {Field("environment")}"));
                continue;
            }
            if (!TryOs(Field("os"), out var os))
            {
                problems.Add(new ImportProblem(line, $"Bilinmeyen işletim sistemi: {Field("os")}"));
                continue;
            }

            var endpoints = new List<(EndpointProtocol, int)>();
            string? bad = null;
            foreach (var (column, protocol) in Ports)
            {
                var value = Field(column);
                if (value.Length == 0) continue;
                if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536)
                    endpoints.Add((protocol, port));
                else
                    bad = $"Geçersiz {column} portu: {value}";
            }
            if (bad is not null)
            {
                problems.Add(new ImportProblem(line, bad));
                continue;
            }
            if (endpoints.Count == 0) endpoints.Add(os == ServerOs.Windows ? (EndpointProtocol.Rdp, 3389) : (EndpointProtocol.Ssh, 22));

            var group = Field("group").Split(['/', '›'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var tags = Field("tags").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var notes = Field("notes");
            candidates.Add(new ImportCandidate(line, name, host, environment, os, group, tags, endpoints, null, notes.Length == 0 ? null : notes));
        }
        return new ImportResult(candidates, problems);
    }

    /// <summary>The servers in the import format. Cells that a spreadsheet would run as a formula are prefixed with an apostrophe.</summary>
    public static string Write(IEnumerable<Server> servers, Func<Guid?, IReadOnlyList<string>> groupPath, Func<Guid, string?> tagName)
    {
        ArgumentNullException.ThrowIfNull(servers);
        ArgumentNullException.ThrowIfNull(groupPath);
        ArgumentNullException.ThrowIfNull(tagName);
        var text = new StringBuilder(string.Join(",", Columns)).Append("\r\n");
        foreach (var server in servers)
        {
            string Port(EndpointProtocol protocol) =>
                server.Endpoints.FirstOrDefault(e => e.Protocol == protocol) is { } e ? e.Port.ToString(CultureInfo.InvariantCulture) : "";
            string[] cells =
            [
                server.Name, server.Host, EnvironmentText(server.Environment), OsText(server.Os), string.Join("/", groupPath(server.GroupId)),
                string.Join(";", server.TagIds.Select(tagName).OfType<string>()),
                .. Ports.Select(p => Port(p.Protocol)), server.Notes ?? "",
            ];
            text.Append(string.Join(",", cells.Select(Quote))).Append("\r\n");
        }
        return text.ToString();
    }

    /// <summary>Undoes the formula guard of <see cref="Quote"/>.</summary>
    private static string Unprotect(string cell) =>
        cell.Length > 1 && cell[0] == '\'' && cell[1] is '=' or '+' or '-' or '@' ? cell[1..] : cell;

    private static string Quote(string cell)
    {
        if (cell.Length > 0 && cell[0] is '=' or '+' or '-' or '@' or '\t' or '\r') cell = "'" + cell;
        return cell.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + cell.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : cell;
    }

    private static string EnvironmentText(ServerEnvironment environment) => environment switch
    {
        ServerEnvironment.Production => "production",
        ServerEnvironment.Staging => "staging",
        ServerEnvironment.Development => "development",
        ServerEnvironment.Test => "test",
        _ => "",
    };

    private static string OsText(ServerOs os) => os switch
    {
        ServerOs.Windows => "windows",
        ServerOs.Linux => "linux",
        _ => "",
    };

    /// <summary>Empty guesses from the name, like ~/.ssh/config.</summary>
    private static bool TryEnvironment(string text, string name, out ServerEnvironment environment)
    {
        environment = text.ToLowerInvariant() switch
        {
            "" => ImportNames.GuessEnvironment(name),
            "production" or "prod" or "prd" => ServerEnvironment.Production,
            "staging" or "stage" or "stg" => ServerEnvironment.Staging,
            "development" or "dev" => ServerEnvironment.Development,
            "test" or "tst" or "qa" => ServerEnvironment.Test,
            "unspecified" or "belirtilmemiş" or "-" => ServerEnvironment.Unspecified,
            _ => (ServerEnvironment)(-1),
        };
        return Enum.IsDefined(environment);
    }

    private static bool TryOs(string text, out ServerOs os)
    {
        os = text.ToLowerInvariant() switch
        {
            "" or "linux" => ServerOs.Linux,
            "windows" => ServerOs.Windows,
            "unknown" or "bilinmiyor" => ServerOs.Unknown,
            _ => (ServerOs)(-1),
        };
        return Enum.IsDefined(os);
    }

    /// <summary>RFC 4180 records with their first line number; quoted fields may span lines.</summary>
    private static IEnumerable<(int Line, List<string> Fields)> Rows(string text)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var line = 1;
        var start = 1;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else
                {
                    if (c == '\n') line++;
                    field.Append(c);
                }
                continue;
            }
            switch (c)
            {
                case '"' when field.Length == 0:
                    quoted = true;
                    break;
                case ',':
                    fields.Add(field.ToString());
                    field.Clear();
                    break;
                case '\r':
                    break;
                case '\n':
                    fields.Add(field.ToString());
                    field.Clear();
                    yield return (start, fields);
                    fields = [];
                    line++;
                    start = line;
                    break;
                default:
                    field.Append(c);
                    break;
            }
        }
        if (field.Length > 0 || fields.Count > 0)
        {
            fields.Add(field.ToString());
            yield return (start, fields);
        }
    }
}
