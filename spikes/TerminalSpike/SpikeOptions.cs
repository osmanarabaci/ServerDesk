namespace TerminalSpike;

/// <summary>Connection target. Defaults point at the docker/compose.yaml test server.</summary>
internal sealed record SpikeOptions(string Host, int Port, string User, string KeyPath)
{
    // Usage: TerminalSpike [host] [port] [user] [keyPath]
    public static SpikeOptions Parse(string[] args) => new(
        args.ElementAtOrDefault(0) ?? "127.0.0.1",
        int.TryParse(args.ElementAtOrDefault(1), out var port) ? port : 2222,
        args.ElementAtOrDefault(2) ?? "dev",
        args.ElementAtOrDefault(3) ?? FindSpikeKey());

    private static string FindSpikeKey()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "docker", ".keys", "id_ed25519");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("Spike SSH key not found. Run docker/setup steps from README.md first.");
    }
}
