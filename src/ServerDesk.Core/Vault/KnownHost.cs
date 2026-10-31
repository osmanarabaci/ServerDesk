namespace ServerDesk.Core.Vault;

/// <summary>An SSH host key the user chose to trust (trust on first use).</summary>
public sealed record KnownHost(string Host, int Port, string Algorithm, string Fingerprint, DateTimeOffset TrustedAt);

public enum HostKeyStatus
{
    /// <summary>Same key as trusted before.</summary>
    Trusted,

    /// <summary>No trusted key for this host, port and algorithm yet.</summary>
    Unknown,

    /// <summary>A different key than the trusted one: possible man-in-the-middle.</summary>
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
        var entry = known.FirstOrDefault(k => k.Host == key && k.Port == port && k.Algorithm == algorithm);
        if (entry is null) return new HostKeyVerdict(HostKeyStatus.Unknown, null);
        return entry.Fingerprint == fingerprint
            ? new HostKeyVerdict(HostKeyStatus.Trusted, entry)
            : new HostKeyVerdict(HostKeyStatus.Changed, entry);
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
