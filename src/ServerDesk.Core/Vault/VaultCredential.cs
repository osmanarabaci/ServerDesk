namespace ServerDesk.Core.Vault;

public enum CredentialKind
{
    Password = 1,
    SshKey = 2,
}

/// <summary>
/// A secret stored in the vault. Inventory records refer to it by <see cref="Id"/> only.
/// </summary>
public sealed record VaultCredential(
    Guid Id,
    CredentialKind Kind,
    string Label,
    string? Username,
    string? Password,
    string? PrivateKey,
    string? Passphrase,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
