using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Text;
using System.Xml.Linq;

namespace WinRmSpike;

/// <summary>
/// Minimal WS-Management client for WinRM over HTTP with NTLM authentication and NTLM message
/// encryption ("application/HTTP-SPNEGO-session-encrypted"), which WinRM requires on HTTP by default.
/// NTLM authenticates the TCP connection, so a single pooled connection is used for the session.
/// </summary>
public sealed class WinRmClient : IDisposable
{
    private const string Boundary = "Encrypted Boundary";
    private static readonly XNamespace S = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace A = "http://schemas.xmlsoap.org/ws/2004/08/addressing";
    private static readonly XNamespace W = "http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd";
    private static readonly XNamespace Rsp = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell";
    private const string ShellUri = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/cmd";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly NetworkCredential _credential;
    private NegotiateAuthentication? _auth;
    private byte[]? _finalLeg; // NTLM Authenticate message, sent with the first encrypted request

    public WinRmClient(string host, int port, NetworkCredential credential)
    {
        _endpoint = new Uri($"http://{host}:{port}/wsman");
        _credential = credential;
        _http = new HttpClient(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
        })
        { Timeout = TimeSpan.FromSeconds(60) };
    }

    public async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(string command, string arguments, CancellationToken cancellationToken)
    {
        var created = await SendAsync(Envelope("http://schemas.xmlsoap.org/ws/2004/09/transfer/Create", null,
            new XElement(Rsp + "Shell", new XElement(Rsp + "InputStreams", "stdin"), new XElement(Rsp + "OutputStreams", "stdout stderr")),
            new XElement(W + "OptionSet",
                new XElement(W + "Option", new XAttribute("Name", "WINRS_NOPROFILE"), "TRUE"),
                new XElement(W + "Option", new XAttribute("Name", "WINRS_CODEPAGE"), "65001"))), cancellationToken);
        var shellId = created.Descendants(W + "Selector").First(e => (string?)e.Attribute("Name") == "ShellId").Value;
        try
        {
            var started = await SendAsync(Envelope("http://schemas.microsoft.com/wbem/wsman/1/windows/shell/Command", shellId,
                new XElement(Rsp + "CommandLine", new XElement(Rsp + "Command", command), new XElement(Rsp + "Arguments", arguments)),
                new XElement(W + "OptionSet",
                    new XElement(W + "Option", new XAttribute("Name", "WINRS_CONSOLEMODE_STDIN"), "TRUE"),
                    new XElement(W + "Option", new XAttribute("Name", "WINRS_SKIP_CMD_SHELL"), "TRUE"))), cancellationToken);
            var commandId = started.Descendants(Rsp + "CommandId").First().Value;

            var stdout = new MemoryStream();
            var stderr = new MemoryStream();
            while (true)
            {
                var received = await SendAsync(Envelope("http://schemas.microsoft.com/wbem/wsman/1/windows/shell/Receive", shellId,
                    new XElement(Rsp + "Receive", new XElement(Rsp + "DesiredStream", new XAttribute("CommandId", commandId), "stdout stderr")), null),
                    cancellationToken);
                foreach (var stream in received.Descendants(Rsp + "Stream").Where(s => s.Value.Length > 0))
                {
                    var bytes = Convert.FromBase64String(stream.Value);
                    ((string?)stream.Attribute("Name") == "stderr" ? stderr : stdout).Write(bytes);
                }
                var state = received.Descendants(Rsp + "CommandState").FirstOrDefault();
                if (state is not null && ((string?)state.Attribute("State"))?.EndsWith("/Done", StringComparison.Ordinal) == true)
                {
                    var exit = int.Parse(state.Element(Rsp + "ExitCode")?.Value ?? "-1", System.Globalization.CultureInfo.InvariantCulture);
                    return (exit, Encoding.UTF8.GetString(stdout.ToArray()), Encoding.UTF8.GetString(stderr.ToArray()));
                }
            }
        }
        finally
        {
            await SendAsync(Envelope("http://schemas.xmlsoap.org/ws/2004/09/transfer/Delete", shellId, null, null), CancellationToken.None);
        }
    }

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
        if (_auth is null) await AuthenticateAsync(cancellationToken);

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = new ByteArrayContent(Encrypt(soap)) };
        if (_finalLeg is { } final)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Negotiate", Convert.ToBase64String(final));
            _finalLeg = null;
        }
        request.Content.Headers.TryAddWithoutValidation("Content-Type",
            $"multipart/encrypted;protocol=\"application/HTTP-SPNEGO-session-encrypted\";boundary=\"{Boundary}\"");
        using var response = await _http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("Kimlik doğrulama reddedildi (kullanıcı adı/parola ya da WinRM yetkisi).");
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var xml = response.Content.Headers.ContentType?.MediaType == "multipart/encrypted" ? Decrypt(body) : body;
        if (!response.IsSuccessStatusCode)
        {
            var fault = xml.Length > 0 ? Encoding.UTF8.GetString(xml) : "";
            throw new HttpRequestException($"WinRM {(int)response.StatusCode} {response.ReasonPhrase}: {Fault(fault)}");
        }
        return XDocument.Parse(Encoding.UTF8.GetString(xml));
    }

    private static string Fault(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            return doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value.Trim()
                ?? doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Text")?.Value.Trim() ?? xml;
        }
        catch (System.Xml.XmlException)
        {
            return xml.Length > 300 ? xml[..300] : xml;
        }
    }

    /// <summary>
    /// NTLM Negotiate → Challenge with an empty POST on the pooled connection; the Authenticate
    /// message goes with the first encrypted request (as pywinrm does).
    /// </summary>
    private async Task AuthenticateAsync(CancellationToken cancellationToken)
    {
        var auth = new NegotiateAuthentication(new NegotiateAuthenticationClientOptions
        {
            Package = "NTLM",
            Credential = _credential,
            TargetName = "HTTP/" + _endpoint.Host,
            RequiredProtectionLevel = ProtectionLevel.EncryptAndSign,
        });
        byte[]? incoming = null;
        while (true)
        {
            var outgoing = auth.GetOutgoingBlob(incoming, out var status);
            if (status is not (NegotiateAuthenticationStatusCode.Completed or NegotiateAuthenticationStatusCode.ContinueNeeded))
                throw new InvalidOperationException($"NTLM: {status}");
            if (outgoing is null) break;
            if (status == NegotiateAuthenticationStatusCode.Completed)
            {
                _finalLeg = outgoing;
                break;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = new ByteArrayContent([]) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Negotiate", Convert.ToBase64String(outgoing));
            request.Content.Headers.TryAddWithoutValidation("Content-Type",
                $"multipart/encrypted;protocol=\"application/HTTP-SPNEGO-session-encrypted\";boundary=\"{Boundary}\"");
            using var response = await _http.SendAsync(request, cancellationToken);
            await response.Content.ReadAsByteArrayAsync(cancellationToken); // drain so the connection is reused
            var header = response.Headers.WwwAuthenticate.FirstOrDefault(h => h.Scheme is "Negotiate" or "NTLM");
            if (response.StatusCode != HttpStatusCode.Unauthorized || header?.Parameter is not { } challenge)
                throw new InvalidOperationException($"Beklenmeyen yanıt: {(int)response.StatusCode}; WWW-Authenticate: {string.Join(", ", response.Headers.WwwAuthenticate)}");
            incoming = Convert.FromBase64String(challenge);
        }
        if (!auth.IsAuthenticated) throw new UnauthorizedAccessException("NTLM tamamlanmadı.");
        _auth = auth;
    }

    private byte[] Encrypt(byte[] soap)
    {
        var sealedData = new ArrayBufferWriter<byte>();
        var status = _auth!.Wrap(soap, sealedData, requestEncryption: true, out var encrypted);
        if (status != NegotiateAuthenticationStatusCode.Completed || !encrypted) throw new InvalidOperationException($"Şifreleme başarısız: {status}");
        var wrapped = sealedData.WrittenSpan;

        var body = new MemoryStream();
        void Text(string s) => body.Write(Encoding.ASCII.GetBytes(s));
        Text($"--{Boundary}\r\n\tContent-Type: application/HTTP-SPNEGO-session-encrypted\r\n");
        Text($"\tOriginalContent: type=application/soap+xml;charset=UTF-8;Length={soap.Length}\r\n");
        Text($"--{Boundary}\r\n\tContent-Type: application/octet-stream\r\n");
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, 16); // NTLM signature size
        body.Write(length);
        body.Write(wrapped);
        Text($"--{Boundary}--\r\n");
        return body.ToArray();
    }

    private byte[] Decrypt(byte[] body)
    {
        var marker = Encoding.ASCII.GetBytes("Content-Type: application/octet-stream\r\n");
        var start = body.AsSpan().IndexOf(marker) + marker.Length;
        var end = body.AsSpan(start).LastIndexOf(Encoding.ASCII.GetBytes($"--{Boundary}"));
        var payload = body.AsSpan(start, end);
        var signatureLength = BinaryPrimitives.ReadInt32LittleEndian(payload);
        if (signatureLength != 16) throw new InvalidOperationException($"Beklenmeyen imza uzunluğu: {signatureLength}");
        var plain = new ArrayBufferWriter<byte>();
        var status = _auth!.Unwrap(payload[4..], plain, out _);
        if (status != NegotiateAuthenticationStatusCode.Completed) throw new InvalidOperationException($"Şifre çözme başarısız: {status}");
        return plain.WrittenSpan.ToArray();
    }

    public void Dispose()
    {
        _auth?.Dispose();
        _http.Dispose();
    }
}
