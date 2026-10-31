namespace ServerDesk.Core.Vault;

/// <summary>Everything the vault body holds.</summary>
public sealed record VaultContents(IReadOnlyList<VaultCredential> Credentials, IReadOnlyList<KnownHost> KnownHosts)
{
    public VaultContents(IReadOnlyList<VaultCredential> credentials)
        : this(credentials, [])
    {
    }

    public static VaultContents Empty { get; } = new([], []);
}
