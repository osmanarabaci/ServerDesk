using System.Text.RegularExpressions;

namespace ServerDesk.Core.Inventory;

/// <summary>Environments of kubeconfig contexts: the user's choice, else a rule on the name.</summary>
public static partial class KubeContexts
{
    /// <summary>"prd", "prod" or "production" as a separate part of the name (prd-ist-01, gke_x_prod, eks-production).</summary>
    public static ServerEnvironment Guess(string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ProductionName().IsMatch(context) ? ServerEnvironment.Production : ServerEnvironment.Unspecified;
    }

    [GeneratedRegex(@"(^|[^a-z0-9])(prd|prod|production)([^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProductionName();
}

public interface IKubeContextRepository
{
    Task<IReadOnlyDictionary<string, ServerEnvironment>> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(string context, ServerEnvironment environment, CancellationToken cancellationToken = default);
}
