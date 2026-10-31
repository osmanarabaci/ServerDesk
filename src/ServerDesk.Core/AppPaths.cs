namespace ServerDesk.Core;

/// <summary>
/// Locations of the files ServerDesk owns on the local machine.
/// </summary>
public sealed record AppPaths(string Root)
{
    /// <summary>Environment variable that overrides the data root (portable runs, tests).</summary>
    public const string RootOverrideVariable = "SERVERDESK_HOME";

    public const string AppFolderName = "ServerDesk";

    public string Logs => Path.Combine(Root, "logs");

    public string Database => Path.Combine(Root, "serverdesk.db");

    public string DefaultVault => Path.Combine(Root, "vault.sdvault");

    /// <summary>
    /// Picks the data root: the override variable when set, otherwise
    /// <c>{localAppData}/ServerDesk</c>.
    /// </summary>
    public static AppPaths Resolve(Func<string, string?> getEnvironmentVariable, string localAppData)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var overrideRoot = getEnvironmentVariable(RootOverrideVariable);
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            return new AppPaths(Path.GetFullPath(overrideRoot));
        }

        if (string.IsNullOrWhiteSpace(localAppData))
        {
            throw new InvalidOperationException(
                $"Could not determine the local application data folder. Set {RootOverrideVariable}.");
        }

        return new AppPaths(Path.Combine(localAppData, AppFolderName));
    }
}
