namespace ServerDesk.Infrastructure.Vault;

/// <summary>The file is not a vault, or uses a version or parameters this build does not accept.</summary>
public sealed class VaultFormatException : Exception
{
    public VaultFormatException(string message)
        : base(message)
    {
    }

    public VaultFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The content is not a vault at all (overwritten or emptied), as opposed to one this version cannot read.</summary>
    public bool IsUnrecognized { get; init; }

    public VaultFormatException()
    {
    }
}

/// <summary>
/// The master password is wrong, or the header was altered. The two cannot be told apart.
/// </summary>
public sealed class VaultPasswordException : Exception
{
    public VaultPasswordException(string message)
        : base(message)
    {
    }

    public VaultPasswordException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public VaultPasswordException()
    {
    }
}

/// <summary>The vault body is damaged. The backup (<see cref="VaultFile.BackupPath"/>) may still open.</summary>
public sealed class VaultCorruptedException : Exception
{
    public VaultCorruptedException(string message)
        : base(message)
    {
    }

    public VaultCorruptedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public VaultCorruptedException()
    {
    }
}
