using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using k8s;
using k8s.Autorest;
using k8s.Exceptions;
using k8s.KubeConfigModels;
using k8s.Models;

namespace ServerDesk.Infrastructure.Containers;

/// <summary>A kubeconfig context (credentials stay inside the client; they are never read here).</summary>
public sealed record KubeContext(string Name, string Cluster, string? Namespace);

/// <summary>One pod, summarised like <c>kubectl get pods -o wide</c>.</summary>
public sealed record KubePod(string Name, string Namespace, string Status, string Ready, int Restarts, DateTimeOffset? Created,
    string Node, IReadOnlyList<string> Containers)
{
    public bool IsRunning => Status == "Running";

    public bool IsFailing => Status is "CrashLoopBackOff" or "Error" or "ImagePullBackOff" or "ErrImagePull" or "Failed" or "OOMKilled";
}

/// <summary>Kubernetes failed or is not reachable; the message is shown to the user.</summary>
public sealed class KubeException : Exception
{
    public KubeException(string message)
        : base(message)
    {
    }

    public KubeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public KubeException()
    {
    }
}

/// <summary>
/// One kubeconfig context through the official C# client (no kubectl needed). Reads use the
/// context's own credentials; the app never displays or logs them. Environment variables of pods are
/// listed by name only.
/// </summary>
public sealed class KubeCluster : IDisposable
{
    private readonly Kubernetes _client;

    private KubeCluster(Kubernetes client, KubeContext context)
    {
        _client = client;
        Context = context;
    }

    public KubeContext Context { get; }

    /// <summary>Contexts of the default kubeconfig (KUBECONFIG or ~/.kube/config); empty when there is none.</summary>
    public static (IReadOnlyList<KubeContext> Contexts, string? Current) LoadContexts()
    {
        try
        {
            var config = KubernetesClientConfiguration.LoadKubeConfig();
            var contexts = (config.Contexts ?? []).Select(c => new KubeContext(c.Name, c.ContextDetails?.Cluster ?? "", c.ContextDetails?.Namespace)).ToList();
            return (contexts, config.CurrentContext);
        }
        catch (Exception ex) when (IsConfigFailure(ex))
        {
            return ([], null);
        }
    }

    /// <summary>Missing, unreadable or malformed kubeconfig, or a certificate in it that does not load.</summary>
    private static bool IsConfigFailure(Exception ex) => ex is KubeConfigException or IOException or UnauthorizedAccessException
        or YamlDotNet.Core.YamlException or InvalidOperationException or FormatException or ArgumentException
        or System.Security.Cryptography.CryptographicException;

    /// <exception cref="KubeException">The kubeconfig or the context is unusable.</exception>
    public static KubeCluster Connect(KubeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            var config = KubernetesClientConfiguration.BuildConfigFromConfigFile(currentContext: context.Name);
            return new KubeCluster(new Kubernetes(config), context);
        }
        catch (Exception ex) when (IsConfigFailure(ex))
        {
            throw new KubeException($"“{context.Name}” context’i kullanılamıyor: {ex.Message}", ex);
        }
    }

    public Task<string> ServerVersionAsync(CancellationToken cancellationToken) =>
        Wrap(async () => (await _client.Version.GetCodeAsync(cancellationToken).ConfigureAwait(false)).GitVersion, "Kümeye ulaşılamadı");

    public Task<IReadOnlyList<string>> NamespacesAsync(CancellationToken cancellationToken) =>
        Wrap(async () => (IReadOnlyList<string>)(await _client.CoreV1.ListNamespaceAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            .Items.Select(n => n.Metadata.Name).Order(StringComparer.Ordinal).ToList(), "Namespace’ler alınamadı");

    public Task<IReadOnlyList<KubePod>> PodsAsync(string ns, CancellationToken cancellationToken) =>
        Wrap(async () => (IReadOnlyList<KubePod>)(await _client.CoreV1.ListNamespacedPodAsync(ns, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Items.Select(Summarise).OrderBy(p => p.Name, StringComparer.Ordinal).ToList(), "Podlar alınamadı");

    internal static KubePod Summarise(V1Pod pod)
    {
        var statuses = pod.Status?.ContainerStatuses ?? [];
        var waiting = statuses.Select(s => s.State?.Waiting?.Reason).FirstOrDefault(r => !string.IsNullOrEmpty(r));
        var terminated = statuses.Select(s => s.State?.Terminated?.Reason).FirstOrDefault(r => !string.IsNullOrEmpty(r));
        var status = pod.Metadata.DeletionTimestamp is not null ? "Terminating" : waiting ?? terminated ?? pod.Status?.Phase ?? "Unknown";
        return new KubePod(pod.Metadata.Name, pod.Metadata.NamespaceProperty, status,
            $"{statuses.Count(s => s.Ready)}/{pod.Spec.Containers.Count}", statuses.Sum(s => s.RestartCount),
            pod.Metadata.CreationTimestamp is { } created ? new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc)) : null,
            pod.Spec.NodeName ?? "—", pod.Spec.Containers.Select(c => c.Name).ToList());
    }

    /// <summary>The last <paramref name="tail"/> lines of a container's log, with timestamps.</summary>
    public Task<string> LogsAsync(string ns, string pod, string? container, int tail, CancellationToken cancellationToken) =>
        Wrap(async () =>
        {
            var stream = await _client.CoreV1.ReadNamespacedPodLogAsync(pod, ns, container: container, tailLines: tail, timestamps: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            }
        }, "Loglar alınamadı");

    /// <summary>Streams new log lines until cancelled.</summary>
    public async Task FollowLogsAsync(string ns, string pod, string? container, Action<string> onText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onText);
        try
        {
            var stream = await _client.CoreV1.ReadNamespacedPodLogAsync(pod, ns, container: container, follow: true, tailLines: 0, timestamps: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var decoder = Encoding.UTF8.GetDecoder();
                var bytes = new byte[8192];
                var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
                int read;
                while ((read = await stream.ReadAsync(bytes, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    var count = decoder.GetChars(bytes, 0, read, chars, 0, flush: false);
                    if (count > 0) onText(new string(chars, 0, count));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is HttpOperationException or HttpRequestException or IOException)
        {
            throw new KubeException($"Log akışı kesildi: {ex.Message}", ex);
        }
    }

    /// <summary>A describe-like summary and the pod's recent events. Environment variable values are not shown.</summary>
    public Task<IReadOnlyList<KeyValuePair<string, string>>> DescribeAsync(string ns, string pod, CancellationToken cancellationToken) =>
        Wrap(async () =>
        {
            var p = await _client.CoreV1.ReadNamespacedPodAsync(pod, ns, cancellationToken: cancellationToken).ConfigureAwait(false);
            var summary = Summarise(p);
            var lines = new List<KeyValuePair<string, string>>
            {
                new("Ad", p.Metadata.Name),
                new("Namespace", ns),
                new("Durum", $"{summary.Status} · hazır {summary.Ready} · {summary.Restarts} yeniden başlatma"),
                new("Node", summary.Node),
                new("Pod IP", p.Status?.PodIP ?? "—"),
                new("Sahibi", string.Join(", ", (p.Metadata.OwnerReferences ?? []).Select(o => $"{o.Kind}/{o.Name}")) is { Length: > 0 } owners ? owners : "—"),
            };
            foreach (var c in p.Spec.Containers)
            {
                var limits = c.Resources?.Limits is { Count: > 0 } l ? string.Join(", ", l.Select(kv => $"{kv.Key} {kv.Value}")) : "sınır yok";
                var env = c.Env is { Count: > 0 } e ? " · ortam: " + string.Join(", ", e.Select(v => v.Name)) + " (değerler gösterilmez)" : "";
                lines.Add(new($"Container {c.Name}", $"{c.Image} · {limits}{env}"));
            }
            var events = await _client.CoreV1.ListNamespacedEventAsync(ns, fieldSelector: $"involvedObject.name={pod}",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var ev in events.Items.OrderByDescending(e => e.LastTimestamp ?? e.EventTime ?? e.Metadata.CreationTimestamp).Take(10))
                lines.Add(new("Olay", $"{ev.Type} {ev.Reason} · {ev.Message}"));
            return (IReadOnlyList<KeyValuePair<string, string>>)lines;
        }, "Ayrıntılar alınamadı");

    public Task DeletePodAsync(string ns, string pod, CancellationToken cancellationToken) =>
        Wrap(async () => await _client.CoreV1.DeleteNamespacedPodAsync(pod, ns, cancellationToken: cancellationToken).ConfigureAwait(false), "Pod silinemedi");

    /// <summary>The Deployment that owns the pod (through its ReplicaSet), or null.</summary>
    public Task<string?> DeploymentOfAsync(string ns, string pod, CancellationToken cancellationToken) =>
        Wrap(async () =>
        {
            var p = await _client.CoreV1.ReadNamespacedPodAsync(pod, ns, cancellationToken: cancellationToken).ConfigureAwait(false);
            if ((p.Metadata.OwnerReferences ?? []).FirstOrDefault(o => o.Kind == "ReplicaSet") is not { } rsRef) return null;
            var rs = await _client.AppsV1.ReadNamespacedReplicaSetAsync(rsRef.Name, ns, cancellationToken: cancellationToken).ConfigureAwait(false);
            return (rs.Metadata.OwnerReferences ?? []).FirstOrDefault(o => o.Kind == "Deployment")?.Name;
        }, "Deployment bulunamadı");

    public Task<int> ReplicasAsync(string ns, string deployment, CancellationToken cancellationToken) =>
        Wrap(async () => (await _client.AppsV1.ReadNamespacedDeploymentAsync(deployment, ns, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Spec.Replicas ?? 1, "Deployment okunamadı");

    /// <summary>Same as <c>kubectl rollout restart</c>: a new restartedAt annotation on the pod template.</summary>
    public Task RolloutRestartAsync(string ns, string deployment, CancellationToken cancellationToken)
    {
        var at = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var patch = new V1Patch("{\"spec\":{\"template\":{\"metadata\":{\"annotations\":{\"kubectl.kubernetes.io/restartedAt\":\"" + at + "\"}}}}}",
            V1Patch.PatchType.StrategicMergePatch);
        return Wrap(async () => await _client.AppsV1.PatchNamespacedDeploymentAsync(patch, deployment, ns, cancellationToken: cancellationToken)
            .ConfigureAwait(false), "Rollout restart yapılamadı");
    }

    public Task ScaleAsync(string ns, string deployment, int replicas, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(replicas);
        var patch = new V1Patch("{\"spec\":{\"replicas\":" + replicas.ToString(CultureInfo.InvariantCulture) + "}}", V1Patch.PatchType.MergePatch);
        return Wrap(async () => await _client.AppsV1.PatchNamespacedDeploymentScaleAsync(patch, deployment, ns, cancellationToken: cancellationToken)
            .ConfigureAwait(false), "Ölçeklenemedi");
    }

    /// <summary>An interactive TTY into a container (bash when present, otherwise sh).</summary>
    public Task<WebSocket> ExecAsync(string ns, string pod, string? container, CancellationToken cancellationToken) =>
        Wrap(() => _client.WebSocketNamespacedPodExecAsync(pod, ns,
            ["sh", "-c", "command -v bash >/dev/null 2>&1 && exec bash || exec sh"], container ?? "",
            stderr: true, stdin: true, stdout: true, tty: true, cancellationToken: cancellationToken), "Pod terminali açılamadı");

    private static async Task<T> Wrap<T>(Func<Task<T>> work, string what)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (HttpOperationException ex)
        {
            var reason = ex.Response?.Content is { Length: > 0 } body && TryStatusMessage(body) is { } message ? message : ex.Message;
            throw new KubeException($"{what}: {reason}", ex);
        }
        catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            throw new KubeException($"{what}: küme zamanında yanıt vermedi.", ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new KubeException($"{what}: bağlantı kapatıldı.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or WebSocketException or IOException or KubeConfigException)
        {
            throw new KubeException($"{what}: {ex.Message}", ex);
        }
    }

    private static async Task Wrap(Func<Task> work, string what) =>
        await Wrap(async () =>
        {
            await work().ConfigureAwait(false);
            return true;
        }, what).ConfigureAwait(false);

    /// <summary>The message of a Kubernetes Status reply (e.g. "pods \"x\" is forbidden: …").</summary>
    private static string? TryStatusMessage(string body)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("message", out var m) ? m.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public void Dispose() => _client.Dispose();
}
