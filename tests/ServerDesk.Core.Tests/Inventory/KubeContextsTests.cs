using ServerDesk.Core.Inventory;

namespace ServerDesk.Core.Tests.Inventory;

public sealed class KubeContextsTests
{
    [Theory]
    [InlineData("prd-ist-01", ServerEnvironment.Production)]
    [InlineData("gke_acme_europe-west1_prod", ServerEnvironment.Production)]
    [InlineData("eks-Production", ServerEnvironment.Production)]
    [InlineData("arn:aws:eks:eu-central-1:1:cluster/prd", ServerEnvironment.Production)]
    [InlineData("kind-serverdesk-test", ServerEnvironment.Unspecified)]
    [InlineData("product-api-dev", ServerEnvironment.Unspecified)]
    [InlineData("docker-desktop", ServerEnvironment.Unspecified)]
    public void Guess_ByNamePart(string context, ServerEnvironment expected) => Assert.Equal(expected, KubeContexts.Guess(context));
}
