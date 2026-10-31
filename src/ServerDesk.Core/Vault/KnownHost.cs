namespace ServerDesk.Core.Vault;

/// <summary>An SSH host key the user chose to trust (trust on first use).</summary>
public sealed record KnownHost(string Host, int Port, string Algorithm, string Fingerprint, DateTimeOffset TrustedAt);

public enum HostKeyStatus
{
    /// <summary>Same key as trusted before.</summary>
    Trusted,

    /// <summary>No trusted key for this host and port yet.</summary>
    Unknown,

    /// <summary>
    /// The host and port have trusted keys but the offered one is not among them, including a key of
    /// another type: possible man-in-the-middle.
    /// </summary>
    Changed,
}

public sealed record HostKeyVerdict(HostKeyStatus Status, KnownHost? Previous);

public static class KnownHosts
{
    /// <summary>Host names compare case-insensitively; IP literals are kept as typed.</summary>
    public static string Normalize(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Trim().ToLowerInvariant();
    }

    public static HostKeyVerdict Verify(IEnumerable<KnownHost> known, string host, int port, string algorithm, string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(known);
        var key = Normalize(host);
        var entries = known.Where(k => k.Host == key && k.Port == port).ToList();
        if (entries.Count == 0) return new HostKeyVerdict(HostKeyStatus.Unknown, null);

        var match = entries.FirstOrDefault(k => k.Algorithm == algorithm && k.Fingerprint == fingerprint);
        if (match is not null) return new HostKeyVerdict(HostKeyStatus.Trusted, match);

        // Any trusted key for this endpoint makes a different one suspicious: an attacker could
        // otherwise offer another key type and get the milder first-use prompt.
        var previous = entries.FirstOrDefault(k => k.Algorithm == algorithm) ?? entries[0];
        return new HostKeyVerdict(HostKeyStatus.Changed, previous);
    }

    /// <summary>Adds or replaces the entry for the host, port and algorithm.</summary>
    public static IReadOnlyList<KnownHost> Trust(IEnumerable<KnownHost> known, KnownHost host)
    {
        ArgumentNullException.ThrowIfNull(known);
        ArgumentNullException.ThrowIfNull(host);
        var normalized = host with { Host = Normalize(host.Host) };
        return known
            .Where(k => !(k.Host == normalized.Host && k.Port == normalized.Port && k.Algorithm == normalized.Algorithm))
            .Append(normalized)
            .ToList();
    }
}
