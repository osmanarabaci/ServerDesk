namespace ServerDesk.Infrastructure.Vault;

/// <summary>Argon2id cost parameters, stored in the vault header.</summary>
public readonly record struct VaultKdfParameters(uint MemoryKiB, uint Iterations, uint Parallelism)
{
    /// <summary>Used for new vaults: 64 MiB, 3 passes.</summary>
    public static VaultKdfParameters Default { get; } = new(64 * 1024, 3, 1);

    /// <summary>Weakest parameters a vault may use (OWASP minimum): 19 MiB, 2 passes.</summary>
    public static VaultKdfParameters Minimum { get; } = new(19 * 1024, 2, 1);

    private const uint MaxMemoryKiB = 4 * 1024 * 1024;
    private const uint MaxIterations = 100;

    /// <summary>
    /// Whether a vault may use these parameters. Rejecting weak ones on read keeps a tampered or
    /// downgraded file from being accepted. libsodium only supports a parallelism of 1.
    /// </summary>
    public bool IsAllowed =>
        MemoryKiB >= Minimum.MemoryKiB && MemoryKiB <= MaxMemoryKiB &&
        Iterations >= Minimum.Iterations && Iterations <= MaxIterations &&
        Parallelism == 1;
}
