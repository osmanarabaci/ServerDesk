using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace ServerDesk.Infrastructure.Health;

/// <summary>WinRM refused or failed; the message is shown to the user.</summary>
public sealed class WinRmException : Exception
{
    public WinRmException(string message)
        : base(message)
    {
    }

    public WinRmException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public WinRmException()
    {
    }
}

/// <summary>
/// Minimal WS-Management client for WinRM over HTTP (5985), proven in spikes/WinRmSpike. NTLM
/// authenticates the TCP connection and also encrypts every message
/// ("application/HTTP-SPNEGO-session-encrypted"), which WinRM requires on HTTP by default; nothing
/// is ever sent unencrypted or with Basic auth. NTLM does not authenticate the server, so this is
/// only used with servers from the inventory and the profile already assigned to their RDP endpoint.
/// </summary>
/// <remarks>On macOS/Linux the app enables .NET's managed NTLM (System.Net.Security.UseManagedNtlm).</remarks>
public sealed class WinRmClient : IDisposable
{
    private const string Boundary = "Encrypted Boundary";
    private const string ContentType = "multipart/encrypted;protocol=\"application/HTTP-SPNEGO-session-encrypted\";boundary=\"" + Boundary + "\"";
    private const string ShellUri = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/cmd";
    private const int NtlmSignatureLength = 16;
    private static readonly XNamespace S = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace A = "http://schemas.xmlsoap.org/ws/2004/08/addressing";
    private static readonly XNamespace W = "http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd";
    private static readonly XNamespace Rsp = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly NetworkCredential _credential;
    private NegotiateAuthentication? _auth;
    private byte[]? _finalLeg;

    public WinRmClient(string host, int port, NetworkCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        _endpoint = new UriBuilder(Uri.UriSchemeHttp, host, port, "wsman").Uri;
        _credential = credential;
        // One connection: NTLM authenticates the connection, not each request.
        _http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 1, UseCookies = false, PreAuthenticate = false })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    /// <summary>"DOMAIN\user" → (DOMAIN, user); "user@domain" and plain names pass as the user name.</summary>
    public static NetworkCredential Credential(string user, string password)
    {
        ArgumentNullException.ThrowIfNull(user);
        var slash = user.IndexOf('\\', StringComparison.Ordinal);
        return slash > 0 ? new NetworkCredential(user[(slash + 1)..], password, user[..slash]) : new NetworkCredential(user, password);
    }

    /// <summary>Runs a program in a remote shell and returns its exit code, stdout and stderr (UTF-8).</summary>
    /// <exception cref="WinRmException">Refused, failed or the reply was not understood.</exception>
    public async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(string command, string arguments, CancellationToken cancellationToken)
    {
        try
        {
            return await RunCoreAsync(command, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new WinRmException($"WinRM bağlantısı kurulamadı: {ex.Message}", ex);
        }
        catch (XmlException ex)
        {
            throw new WinRmException("WinRM yanıtı anlaşılamadı.", ex);
        }
    }

    private async Task<(int, string, string)> RunCoreAsync(string command, string arguments, CancellationToken cancellationToken)
    {
        var created = await SendAsync(Envelope("http://schemas.xmlsoap.org/ws/2004/09/transfer/Create", null,
            new XElement(Rsp + "Shell", new XElement(Rsp + "InputStreams", "stdin"), new XElement(Rsp + "OutputStreams", "stdout stderr")),
            Options(("WINRS_NOPROFILE", "TRUE"), ("WINRS_CODEPAGE", "65001"))), cancellationToken).ConfigureAwait(false);
        var shellId = created.Descendants(W + "Selector").FirstOrDefault(e => (string?)e.Attribute("Name") == "ShellId")?.Value
            ?? throw new WinRmException("WinRM kabuk açmadı.");
        try
        {
            var started = await SendAsync(Envelope("http://schemas.microsoft.com/wbem/wsman/1/windows/shell/Command", shellId,
                new XElement(Rsp + "CommandLine", new XElement(Rsp + "Command", command), new XElement(Rsp + "Arguments", arguments)),
                Options(("WINRS_CONSOLEMODE_STDIN", "TRUE"), ("WINRS_SKIP_CMD_SHELL", "TRUE"))), cancellationToken).ConfigureAwait(false);
            var commandId = started.Descendants(Rsp + "CommandId").FirstOrDefault()?.Value ?? throw new WinRmException("WinRM komutu başlatmadı.");

            using var stdout = new MemoryStream();
            using var stderr = new MemoryStream();
            while (true)
            {
                var received = await SendAsync(Envelope("http://schemas.microsoft.com/wbem/wsman/1/windows/shell/Receive", shellId,
                    new XElement(Rsp + "Receive", new XElement(Rsp + "DesiredStream", new XAttribute("CommandId", commandId), "stdout stderr")), null),
                    cancellationToken).ConfigureAwait(false);
                foreach (var stream in received.Descendants(Rsp + "Stream").Where(s => s.Value.Length > 0))
                    ((string?)stream.Attribute("Name") == "stderr" ? stderr : stdout).Write(Convert.FromBase64String(stream.Value));
                var state = received.Descendants(Rsp + "CommandState").FirstOrDefault();
                if (((string?)state?.Attribute("State"))?.EndsWith("/Done", StringComparison.Ordinal) == true)
                {
                    var exit = int.Parse(state!.Element(Rsp + "ExitCode")?.Value ?? "-1", CultureInfo.InvariantCulture);
                    return (exit, Encoding.UTF8.GetString(stdout.ToArray()), Encoding.UTF8.GetString(stderr.ToArray()));
                }
            }
        }
        finally
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5)); // also after a timeout: do not wait for a hung server again
                await SendAsync(Envelope("http://schemas.xmlsoap.org/ws/2004/09/transfer/Delete", shellId, null, null), limit.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or WinRmException or XmlException or OperationCanceledException)
            {
                // The server drops idle shells on its own.
            }
        }
    }

    private static XElement Options(params (string Name, string Value)[] options) =>
        new(W + "OptionSet", options.Select(o => new XElement(W + "Option", new XAttribute("Name", o.Name), o.Value)));

    private XDocument Envelope(string action, string? shellId, XElement? body, XElement? options) => new(
        new XElement(S + "Envelope",
            new XAttribute(XNamespace.Xmlns + "s", S), new XAttribute(XNamespace.Xmlns + "a", A),
            new XAttribute(XNamespace.Xmlns + "w", W), new XAttribute(XNamespace.Xmlns + "rsp", Rsp),
            new XElement(S + "Header",
                new XElement(A + "To", _endpoint.ToString()),
                new XElement(A + "ReplyTo", new XElement(A + "Address", new XAttribute(S + "mustUnderstand", "true"),
                    "http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous")),
                new XElement(W + "ResourceURI", new XAttribute(S + "mustUnderstand", "true"), ShellUri),
                new XElement(A + "Action", new XAttribute(S + "mustUnderstand", "true"), action),
                new XElement(W + "MaxEnvelopeSize", new XAttribute(S + "mustUnderstand", "true"), "512000"),
                new XElement(A + "MessageID", "uuid:" + Guid.NewGuid().ToString().ToUpperInvariant()),
                new XElement(W + "Locale", new XAttribute(XNamespace.Xml + "lang", "en-US"), new XAttribute(S + "mustUnderstand", "false")),
                new XElement(W + "OperationTimeout", "PT20S"),
                shellId is null ? null : new XElement(W + "SelectorSet", new XElement(W + "Selector", new XAttribute("Name", "ShellId"), shellId)),
                options),
            new XElement(S + "Body", body)));

    private async Task<XDocument> SendAsync(XDocument envelope, CancellationToken cancellationToken)
    {
        var soap = Encoding.UTF8.GetBytes(envelope.ToString(SaveOptions.DisableFormatting));
        if (_auth is null) await AuthenticateAsync(cancellationToken).ConfigureAwait(false);

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        request.Content = new ByteArrayContent(Encrypt(soap));
        request.Content.Headers.TryAddWithoutValidation("Content-Type", ContentType);
        if (_finalLeg is { } final)
        {
            // The NTLM Authenticate message travels with the first encrypted request.
            request.Headers.Authorization = new AuthenticationHeaderValue("Negotiate", Convert.ToBase64String(final));
            _finalLeg = null;
        }
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new WinRmException("WinRM kimlik doğrulamasını reddetti (kullanıcı adı, parola ya da yönetici / Remote Management Users yetkisi).");
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var xml = response.Content.Headers.ContentType?.MediaType == "multipart/encrypted" ? Decrypt(body) : body;
        if (!response.IsSuccessStatusCode)
            throw new WinRmException($"WinRM {(int)response.StatusCode}: {Fault(xml)}");
        return XDocument.Parse(Encoding.UTF8.GetString(xml));
    }

    /// <summary>The fault text of a WS-Management error reply, or a short excerpt.</summary>
    internal static string Fault(byte[] xml)
    {
        var text = Encoding.UTF8.GetString(xml);
        try
        {
            var doc = XDocument.Parse(text);
            return doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value.Trim()
                ?? doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Text")?.Value.Trim() ?? "bilinmeyen hata";
        }
        catch (XmlException)
        {
            return text.Length > 200 ? text[..200] : text;
        }
    }

    /// <summary>NTLM Negotiate → Challenge on the pooled connection; Authenticate goes with the first request.</summary>
    private async Task AuthenticateAsync(CancellationToken cancellationToken)
    {
        var auth = new NegotiateAuthentication(new NegotiateAuthenticationClientOptions
        {
            Package = "NTLM",
            Credential = _credential,
            TargetName = "HTTP/" + _endpoint.Host,
            RequiredProtectionLevel = ProtectionLevel.EncryptAndSign,
        });
        try
        {
            byte[]? incoming = null;
            while (true)
            {
                var outgoing = auth.GetOutgoingBlob(incoming, out var status);
                if (status is not (NegotiateAuthenticationStatusCode.Completed or NegotiateAuthenticationStatusCode.ContinueNeeded))
                    throw new WinRmException($"NTLM kimlik doğrulaması başarısız: {status}");
                if (status == NegotiateAuthenticationStatusCode.Completed)
                {
                    _finalLeg = outgoing;
                    break;
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
                request.Content = new ByteArrayContent([]);
                request.Content.Headers.TryAddWithoutValidation("Content-Type", ContentType);
                request.Headers.Authorization = new AuthenticationHeaderValue("Negotiate", Convert.ToBase64String(outgoing!));
                using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false); // drain so the connection is reused
                var header = response.Headers.WwwAuthenticate.FirstOrDefault(h => h.Scheme is "Negotiate" or "NTLM");
                if (response.StatusCode != HttpStatusCode.Unauthorized || header?.Parameter is not { } challenge)
                    throw new WinRmException($"WinRM NTLM kabul etmedi ({(int)response.StatusCode}).");
                incoming = Convert.FromBase64String(challenge);
            }
            _auth = auth;
        }
        catch
        {
            auth.Dispose();
            throw;
        }
    }

    private byte[] Encrypt(byte[] soap)
    {
        var sealedData = new ArrayBufferWriter<byte>();
        var status = _auth!.Wrap(soap, sealedData, requestEncryption: true, out var encrypted);
        if (status != NegotiateAuthenticationStatusCode.Completed || !encrypted) throw new WinRmException($"WinRM mesajı şifrelenemedi: {status}");

        using var body = new MemoryStream();
        void Text(string s) => body.Write(Encoding.ASCII.GetBytes(s));
        Text($"--{Boundary}\r\n\tContent-Type: application/HTTP-SPNEGO-session-encrypted\r\n");
        Text($"\tOriginalContent: type=application/soap+xml;charset=UTF-8;Length={soap.Length.ToString(CultureInfo.InvariantCulture)}\r\n");
        Text($"--{Boundary}\r\n\tContent-Type: application/octet-stream\r\n");
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, NtlmSignatureLength);
        body.Write(length);
        body.Write(sealedData.WrittenSpan);
        Text($"--{Boundary}--\r\n");
        return body.ToArray();
    }

    private byte[] Decrypt(byte[] body)
    {
        var marker = Encoding.ASCII.GetBytes("Content-Type: application/octet-stream\r\n");
        var start = body.AsSpan().IndexOf(marker);
        if (start < 0) throw new WinRmException("Şifreli WinRM yanıtı beklenen biçimde değil.");
        start += marker.Length;
        var end = body.AsSpan(start).LastIndexOf(Encoding.ASCII.GetBytes($"--{Boundary}"));
        if (end < 4) throw new WinRmException("Şifreli WinRM yanıtı eksik.");
        var payload = body.AsSpan(start, end);
        if (BinaryPrimitives.ReadInt32LittleEndian(payload) != NtlmSignatureLength) throw new WinRmException("Şifreli WinRM yanıtı beklenen biçimde değil.");
        var plain = new ArrayBufferWriter<byte>();
        var status = _auth!.Unwrap(payload[4..], plain, out _);
        if (status != NegotiateAuthenticationStatusCode.Completed) throw new WinRmException($"WinRM yanıtı çözülemedi: {status}");
        return plain.WrittenSpan.ToArray();
    }

    public void Dispose()
    {
        _auth?.Dispose();
        _http.Dispose();
    }
}
