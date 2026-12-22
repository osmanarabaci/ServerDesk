using System.Globalization;
using System.Text;
using System.Text.Json;
using Renci.SshNet.Common;
using ServerDesk.Core.Commands;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.Infrastructure.Containers;

/// <summary>One row of <c>docker ps -a</c>.</summary>
public sealed record DockerContainer(string Id, string Name, string Image, string State, string Status, string Ports, string RunningFor)
{
    public string ShortId => Id.Length > 12 ? Id[..12] : Id;

    public bool IsRunning => State is "running" or "restarting" or "paused";
}

public enum DockerAction
{
    Start,
    Stop,
    Restart,
    Remove,
}

/// <summary>Docker on the server failed or is not usable; the message is shown to the user.</summary>
public sealed class DockerException : Exception
{
    public DockerException(string message)
        : base(message)
    {
    }

    public DockerException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public DockerException()
    {
    }

    /// <summary>The login may not use the Docker socket and has no passwordless sudo for docker.</summary>
    public bool PermissionDenied { get; init; }
}

/// <summary>
/// The Docker CLI on a server, driven over SSH exec channels (the Docker API is never exposed on
/// the network). When the login is not allowed to use the Docker socket, passwordless
/// <c>sudo -n docker</c> is tried; nothing ever asks for a password. Container names and ids are
/// always shell-quoted.
/// </summary>
public sealed class DockerHost : IDisposable
{
    private readonly SshConnection _connection;
    private readonly string _docker;

    private DockerHost(SshConnection connection, string docker, string version)
    {
        _connection = connection;
        _docker = docker;
        ServerVersion = version;
    }

    public string ServerVersion { get; }

    /// <summary>Docker is reached through passwordless sudo.</summary>
    public bool UsesSudo => _docker.StartsWith("sudo", StringComparison.Ordinal);

    /// <exception cref="SshSessionException">SSH failed (including an untrusted host key).</exception>
    /// <exception cref="DockerException">Docker is missing or not allowed for this login.</exception>
    public static async Task<DockerHost> ConnectAsync(SshTarget target, SshAuth auth, Func<SshHostKey, Task<bool>> verifyHostKey,
        CancellationToken cancellationToken)
    {
        var connection = new SshConnection(target, auth, verifyHostKey);
        try
        {
            await connection.ConnectAsync(cancellationToken).ConfigureAwait(false);
            const string Version = " version --format '{{.Server.Version}}'";
            var direct = await RunAsync(connection, "docker" + Version, cancellationToken).ConfigureAwait(false);
            if (direct.Exit == 0) return new DockerHost(connection, "docker", direct.Stdout.Trim());
            if (direct.Exit == 127 || direct.Stderr.Contains("not found", StringComparison.OrdinalIgnoreCase))
                throw new DockerException("Sunucuda docker komutu bulunamadı.");

            var sudo = await RunAsync(connection, "sudo -n docker" + Version, cancellationToken).ConfigureAwait(false);
            if (sudo.Exit == 0) return new DockerHost(connection, "sudo -n docker", sudo.Stdout.Trim());
            if (direct.Stderr.Contains("permission denied", StringComparison.OrdinalIgnoreCase))
                throw new DockerException($"{target.Username} kullanıcısının Docker’a erişim izni yok ve parolasız sudo da tanımlı değil. " +
                                          "Kullanıcıyı docker grubuna ekleyin ya da docker için NOPASSWD sudo tanımlayın.")
                {
                    PermissionDenied = true,
                };
            throw new DockerException($"Docker yanıt vermedi: {FirstLine(direct.Stderr)}");
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public async Task<IReadOnlyList<DockerContainer>> ListAsync(CancellationToken cancellationToken)
    {
        var output = await CheckedAsync($"{_docker} ps -a --no-trunc --format '{{{{json .}}}}'", "Container listesi alınamadı", cancellationToken)
            .ConfigureAwait(false);
        return ParseList(output);
    }

    internal static List<DockerContainer> ParseList(string output)
    {
        var containers = new List<DockerContainer>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var json = JsonDocument.Parse(line);
                var row = json.RootElement;
                string Get(string name) => row.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
                containers.Add(new DockerContainer(Get("ID"), Get("Names").Split(',')[0], Get("Image"), Get("State"), Get("Status"),
                    Get("Ports"), Get("RunningFor")));
            }
            catch (JsonException)
            {
                // Not a container line (a warning on stderr merged by a wrapper script).
            }
        }
        return containers.OrderByDescending(c => c.IsRunning).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The useful parts of <c>docker inspect</c>. Environment variables are listed by name only:
    /// their values often hold passwords and tokens.
    /// </summary>
    public async Task<IReadOnlyList<KeyValuePair<string, string>>> InspectAsync(string container, CancellationToken cancellationToken)
    {
        var output = await CheckedAsync($"{_docker} inspect {CommandTemplate.Quote(container)}", "Ayrıntılar alınamadı", cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return ParseInspect(output);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new DockerException("Ayrıntılar okunamadı: docker inspect çıktısı beklenen biçimde değil.", ex);
        }
    }

    internal static List<KeyValuePair<string, string>> ParseInspect(string output)
    {
        using var json = JsonDocument.Parse(output);
        var root = json.RootElement[0];
        var lines = new List<KeyValuePair<string, string>>();
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) lines.Add(new(key, value));
        }
        JsonElement? Path(params string[] names)
        {
            var current = root;
            foreach (var name in names)
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current)) return null;
            return current;
        }
        string? Text(params string[] names) => Path(names) is { ValueKind: JsonValueKind.String } e ? e.GetString()
            : Path(names) is { ValueKind: JsonValueKind.Number } n ? n.GetRawText() : null;
        string? Words(params string[] names) => Path(names) is { ValueKind: JsonValueKind.Array } a
            ? string.Join(' ', a.EnumerateArray().Select(x => x.GetString())) : null;

        Add("Ad", Text("Name")?.TrimStart('/'));
        Add("ID", Text("Id"));
        Add("İmaj", Text("Config", "Image"));
        Add("Durum", Text("State", "Status"));
        Add("Başladı", Text("State", "StartedAt"));
        Add("Oluşturuldu", Text("Created"));
        Add("Yeniden başlatma", $"{Text("HostConfig", "RestartPolicy", "Name")} · {Text("RestartCount")} kez");
        Add("Komut", string.Join(' ', new[] { Words("Config", "Entrypoint"), Words("Config", "Cmd") }.Where(w => !string.IsNullOrEmpty(w))));
        if (Path("NetworkSettings", "Ports") is { ValueKind: JsonValueKind.Object } ports)
            Add("Portlar", string.Join(", ", ports.EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.Array
                ? string.Join(", ", p.Value.EnumerateArray().Select(b => $"{b.GetProperty("HostIp").GetString()}:{b.GetProperty("HostPort").GetString()}→{p.Name}"))
                : p.Name)));
        if (Path("NetworkSettings", "Networks") is { ValueKind: JsonValueKind.Object } networks)
            Add("Ağlar", string.Join(", ", networks.EnumerateObject().Select(n =>
                n.Value.TryGetProperty("IPAddress", out var ip) && ip.GetString() is { Length: > 0 } address ? $"{n.Name} ({address})" : n.Name)));
        if (Path("Mounts") is { ValueKind: JsonValueKind.Array } mounts)
            Add("Mount’lar", string.Join(", ", mounts.EnumerateArray().Select(m => $"{m.GetProperty("Source").GetString()}→{m.GetProperty("Destination").GetString()}")));
        if (Path("Config", "Env") is { ValueKind: JsonValueKind.Array } env)
            Add("Ortam değişkenleri", string.Join(", ", env.EnumerateArray().Select(e => (e.GetString() ?? "").Split('=', 2)[0])) + " (değerler gösterilmez)");
        return lines;
    }

    /// <summary>The last <paramref name="tail"/> lines (stdout and stderr) with timestamps.</summary>
    public Task<string> LogsAsync(string container, int tail, CancellationToken cancellationToken) =>
        CheckedAsync($"{_docker} logs --tail {tail.ToString(CultureInfo.InvariantCulture)} --timestamps {CommandTemplate.Quote(container)} 2>&1",
            "Loglar alınamadı", cancellationToken);

    /// <summary>Streams new log lines until cancelled.</summary>
    public async Task FollowLogsAsync(string container, Action<string> onText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onText);
        using var command = _connection.Client.CreateCommand($"{_docker} logs --follow --tail 0 --timestamps {CommandTemplate.Quote(container)} 2>&1");
        var running = command.ExecuteAsync(cancellationToken);
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[8192];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        try
        {
            int read;
            while ((read = await command.OutputStream.ReadAsync(bytes, cancellationToken).ConfigureAwait(false)) > 0)
            {
                var count = decoder.GetChars(bytes, 0, read, chars, 0, flush: false);
                if (count > 0) onText(new string(chars, 0, count));
            }
            await running.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException)
        {
            throw new DockerException($"Log akışı kesildi: {ex.Message}", ex);
        }
    }

    public Task ActAsync(string container, DockerAction action, CancellationToken cancellationToken)
    {
        var verb = action switch
        {
            DockerAction.Start => "start",
            DockerAction.Stop => "stop",
            DockerAction.Restart => "restart",
            _ => "rm",
        };
        return CheckedAsync($"{_docker} {verb} {CommandTemplate.Quote(container)}", "İşlem yapılamadı", cancellationToken);
    }

    /// <summary>
    /// What a terminal runs to add the login to the docker group: sudo asks for the password in the
    /// terminal itself, so the app never sees it. Alpine/BusyBox has no usermod, hence addgroup.
    /// </summary>
    public const string GrantAccessCommand =
        "sh -c 'if sudo usermod -aG docker \"$USER\" 2>/dev/null || sudo addgroup \"$USER\" docker; " +
        "then echo; echo \"Tamam: $USER docker grubuna eklendi. ServerDesk Docker ekraninda Yeniden baglan a basin.\"; " +
        "else echo; echo \"Eklenemedi; yukaridaki hataya bakin.\"; fi; echo; printf \"Kapatmak icin Enter...\"; read -r _'";

    /// <summary>The command line an interactive terminal runs to enter the container (bash when present).</summary>
    public string ExecCommand(string container) =>
        $"{_docker} exec -it {CommandTemplate.Quote(container)} sh -c 'command -v bash >/dev/null 2>&1 && exec bash || exec sh'";

    /// <summary>The CLI invocation as shown in history, e.g. "sudo -n docker restart web".</summary>
    public string Describe(DockerAction action, string container) =>
        $"{_docker} {action switch { DockerAction.Start => "start", DockerAction.Stop => "stop", DockerAction.Restart => "restart", _ => "rm" }} {CommandTemplate.Quote(container)}";

    private async Task<string> CheckedAsync(string command, string what, CancellationToken cancellationToken)
    {
        var (exit, stdout, stderr) = await RunAsync(_connection, command, cancellationToken).ConfigureAwait(false);
        if (exit != 0) throw new DockerException($"{what}: {FirstLine(stderr.Length > 0 ? stderr : stdout)}");
        return stdout;
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(SshConnection connection, string command, CancellationToken cancellationToken)
    {
        try
        {
            using var ssh = connection.Client.CreateCommand(command);
            await ssh.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            return (ssh.ExitStatus ?? -1, ssh.Result, ssh.Error);
        }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException)
        {
            throw new DockerException($"Sunucuyla bağlantı koptu: {ex.Message}", ex);
        }
    }

    private static string FirstLine(string text) => text.Trim().Split('\n')[0].Trim() is { Length: > 0 } line ? line : "bilinmeyen hata";

    public void Dispose() => _connection.Dispose();
}
