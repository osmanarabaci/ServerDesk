using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace ServerDesk.Core.Inventory;

/// <summary>Deterministic demo/test inventory (F1 acceptance: search and edit with 250 servers).</summary>
public static class SampleInventory
{
    private static readonly string[] Customers = ["Müşteri A", "Müşteri B", "İç Sistemler"];
    private static readonly string[] Roles = ["app", "web", "db", "cache", "mq", "dc", "file"];
    private static readonly string[] Regions = ["ist", "ank", "izm"];
    private static readonly string[] TagNames = ["kritik", "linux", "windows", "yedekli", "eski-sürüm", "müşteri-yönetimli"];
    private static readonly (string Name, ServerEnvironment Environment)[] Stages =
        [("Prod", ServerEnvironment.Production), ("Test", ServerEnvironment.Test)];

    [SuppressMessage("Security", "CA5394:Do not use insecure randomness", Justification = "Sample data, seeded for reproducibility.")]
    public static InventorySnapshot Create(int serverCount, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(serverCount);
        var random = new Random(seed);
        var at = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

        var groups = new List<ServerGroup>();
        var leafGroups = new List<(ServerGroup Group, ServerEnvironment Environment)>();
        foreach (var customer in Customers)
        {
            var root = new ServerGroup(NewGuid(random), null, customer, groups.Count);
            groups.Add(root);
            foreach (var (name, env) in Stages)
            {
                var child = new ServerGroup(NewGuid(random), root.Id, name, groups.Count);
                groups.Add(child);
                leafGroups.Add((child, env));
            }
        }

        var tags = TagNames
            .Select(name => new Tag(NewGuid(random), name, null))
            .ToList();

        var servers = new List<Server>(serverCount);
        for (var i = 0; i < serverCount; i++)
        {
            var (group, environment) = leafGroups[random.Next(leafGroups.Count)];
            var role = Roles[random.Next(Roles.Length)];
            var windows = role is "dc" or "file" || (role is "db" && random.Next(3) == 0);
            var prefix = environment == ServerEnvironment.Production ? "PRD" : "TST";
            var name = string.Create(CultureInfo.InvariantCulture, $"{prefix}-{role.ToUpperInvariant()}-{i + 1:D3}");
            var host = string.Create(CultureInfo.InvariantCulture,
                $"10.{random.Next(1, 4)}.{random.Next(0, 255)}.{random.Next(2, 254)}");

            var endpoints = new List<ServerEndpoint>
            {
                windows
                    ? new ServerEndpoint(NewGuid(random), EndpointProtocol.Rdp, 3389, null, null)
                    : new ServerEndpoint(NewGuid(random), EndpointProtocol.Ssh, 22, null, null),
            };
            if (role == "db")
            {
                var protocol = windows ? EndpointProtocol.Mssql : EndpointProtocol.PostgreSql;
                endpoints.Add(new ServerEndpoint(NewGuid(random), protocol, EndpointDefaults.Port(protocol), null, null));
            }

            var tagIds = new List<Guid> { tags[windows ? 2 : 1].Id };
            if (environment == ServerEnvironment.Production && random.Next(3) == 0) tagIds.Add(tags[0].Id);
            if (random.Next(5) == 0) tagIds.Add(tags[3 + random.Next(3)].Id);

            servers.Add(new Server(
                NewGuid(random), name, host, environment, windows ? ServerOs.Windows : ServerOs.Linux, group.Id,
                IsFavorite: random.Next(12) == 0,
                Notes: random.Next(4) == 0 ? $"{Regions[random.Next(Regions.Length)]} veri merkezi" : null,
                tagIds.Distinct().ToList(), endpoints, at, at));
        }

        return new InventorySnapshot(groups, tags, servers);
    }

    [SuppressMessage("Security", "CA5394:Do not use insecure randomness", Justification = "Sample data, seeded for reproducibility.")]
    private static Guid NewGuid(Random random)
    {
        Span<byte> bytes = stackalloc byte[16];
        random.NextBytes(bytes);
        return new Guid(bytes);
    }
}
