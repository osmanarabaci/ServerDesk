namespace ServerDesk.Core.Vault;

/// <summary>Everything the vault body holds.</summary>
public sealed record VaultContents(IReadOnlyList<VaultCredential> Credentials)
{
    public static VaultContents Empty { get; } = new([]);
}
