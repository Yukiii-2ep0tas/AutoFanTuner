using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using QRCoder;

namespace AutoFanTuner.Core.Audio;

/// <summary>
/// Zero-dependency pure-LAN HTTPS + HTTP POST metric receiver fallback (for completely offline users).
/// Uses a self-signed SAN certificate for the host's LAN IP and serves a 1-click /cert.crt download
/// alongside the embedded mobile mic page. Also generates inline SVG QR codes for any URL.
/// </summary>
public sealed class LocalHttpsServer : IDisposable
{
    private readonly MobileRelayAudioSource _sink;
    private readonly string _mobileHtml;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private X509Certificate2? _serverCert;
    private byte[]? _publicCertDer;

    public bool IsRunning { get; private set; }
    public string LanIp { get; private set; } = "127.0.0.1";
    public int Port { get; private set; } = 18443;
    public string BaseUrl => $"https://{LanIp}:{Port}";

    public LocalHttpsServer(MobileRelayAudioSource sink, string mobileHtml)
    {
        _sink = sink;
        _mobileHtml = mobileHtml;
    }

    public static string GenerateQrSvg(string url)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        var svg = new SvgQRCode(data);
        return svg.GetGraphic(6, "#0f172a", "#ffffff", drawQuietZones: true, sizingMode: SvgQRCode.SizingMode.ViewBoxAttribute);
    }

    public static string DetectPrimaryLanIp()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = ni.Description.ToLowerInvariant();
                if (desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("hyper-v") || desc.Contains("wsl"))
                    continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        return ua.Address.ToString();
                }
            }
        }
        catch { }

        return "127.0.0.1";
    }

    public void Start(int preferredPort = 18443)
    {
        if (IsRunning) return;

        LanIp = DetectPrimaryLanIp();
        Port = preferredPort;
        (_serverCert, _publicCertDer) = CreateSelfSignedSanCertificate(LanIp);

        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, Port);
        _listener.Start();
        IsRunning = true;

        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 5000;
                using var ssl = new SslStream(client.GetStream(), false);
                await ssl.AuthenticateAsServerAsync(
                    _serverCert!,
                    clientCertificateRequired: false,
                    enabledSslProtocols: SslProtocols.Tls12 | SslProtocols.Tls13,
                    checkCertificateRevocation: false);

                // Persistent HTTP/1.1 Keep-Alive loop with proper Content-Length framing (no split-packet drops & no per-frame TLS handshakes!)
                var leftover = new List<byte>(4096);
                var readBuf = new byte[4096];

                while (!ct.IsCancellationRequested)
                {
                    var req = await ReadHttpRequestAsync(ssl, leftover, readBuf, ct);
                    if (req == null) break;

                    bool keepAlive = !req.ConnectionClose && req.Path != "/cert.crt";

                    if (req.Method == "OPTIONS")
                    {
                        await WriteResponseAsync(ssl, "204 No Content", "text/plain", Array.Empty<byte>(), keepAlive, ct);
                        if (!keepAlive) break;
                        continue;
                    }

                    if (req.Method == "GET" && (req.Path == "/" || req.Path == "/mic"))
                    {
                        await WriteResponseAsync(ssl, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(_mobileHtml), keepAlive, ct);
                        if (!keepAlive) break;
                        continue;
                    }

                    if (req.Method == "GET" && req.Path == "/cert.crt" && _publicCertDer != null)
                    {
                        await WriteResponseAsync(ssl, "200 OK", "application/x-x509-ca-cert", _publicCertDer, keepAlive: false, ct,
                            "Content-Disposition: attachment; filename=\"AutoFanTuner-LAN.crt\"\r\n");
                        break;
                    }

                    if (req.Method == "POST" && req.Path == "/api/metric")
                    {
                        if (!string.IsNullOrWhiteSpace(req.Body))
                        {
                            try
                            {
                                using var doc = JsonDocument.Parse(req.Body);
                                var root = doc.RootElement;
                                if (root.TryGetProperty("annoyed", out var ann) && ann.GetBoolean())
                                {
                                    _sink.NotifyAnnoyanceButtonPressed();
                                }
                                else
                                {
                                    double dbfsA = root.TryGetProperty("dbfsA", out var a) ? a.GetDouble() : -70;
                                    double raw = root.TryGetProperty("rawDbfs", out var r) ? r.GetDouble() : dbfsA;
                                    double peakHz = root.TryGetProperty("peakHz", out var p) ? p.GetDouble() : 0;
                                    double tonality = root.TryGetProperty("tonalityDb", out var t) ? t.GetDouble() : 0;
                                    if (double.IsFinite(dbfsA) && dbfsA >= -120 && dbfsA <= 5)
                                    {
                                        _sink.PushSample(dbfsA, double.IsFinite(raw) ? raw : dbfsA, peakHz, tonality, "手机麦克风 (本地局域网 HTTPS)");
                                    }
                                }
                            }
                            catch { }
                        }
                        await WriteResponseAsync(ssl, "200 OK", "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"), keepAlive, ct);
                        if (!keepAlive) break;
                        continue;
                    }

                    await WriteResponseAsync(ssl, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("Not Found"), keepAlive: false, ct);
                    break;
                }
            }
            catch { }
        }
    }

    private sealed record ParsedHttpRequest(string Method, string Path, string Body, bool ConnectionClose);

    private static async Task<ParsedHttpRequest?> ReadHttpRequestAsync(
        SslStream ssl,
        List<byte> buffer,
        byte[] readBuf,
        CancellationToken ct)
    {
        const int maxHeaderBytes = 16384;
        const int maxBodyBytes = 65536;

        int headerEndIdx;
        while ((headerEndIdx = FindHeaderEnd(buffer)) < 0)
        {
            if (buffer.Count > maxHeaderBytes) return null;
            int n = await ssl.ReadAsync(readBuf, ct);
            if (n <= 0) return null;
            for (int i = 0; i < n; i++) buffer.Add(readBuf[i]);
        }

        string headerText = Encoding.ASCII.GetString(buffer.GetRange(0, headerEndIdx).ToArray());
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var reqParts = lines[0].Split(' ');
        if (reqParts.Length < 2) return null;
        string method = reqParts[0].ToUpperInvariant();
        string path = reqParts[1].Split('?')[0];

        int contentLength = 0;
        bool connClose = false;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string name = lines[i][..colon].Trim();
            string val = lines[i][(colon + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out var cl))
                contentLength = Math.Clamp(cl, 0, maxBodyBytes);
            else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
                     val.Contains("close", StringComparison.OrdinalIgnoreCase))
                connClose = true;
        }

        int bodyStart = headerEndIdx + 4;
        int totalNeeded = bodyStart + contentLength;
        while (buffer.Count < totalNeeded)
        {
            int n = await ssl.ReadAsync(readBuf, ct);
            if (n <= 0) return null;
            for (int i = 0; i < n; i++) buffer.Add(readBuf[i]);
        }

        string body = contentLength > 0
            ? Encoding.UTF8.GetString(buffer.GetRange(bodyStart, contentLength).ToArray())
            : string.Empty;

        buffer.RemoveRange(0, totalNeeded);
        return new ParsedHttpRequest(method, path, body, connClose);
    }

    private static int FindHeaderEnd(List<byte> buf)
    {
        for (int i = 0; i <= buf.Count - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteResponseAsync(
        SslStream ssl,
        string status,
        string contentType,
        byte[] body,
        bool keepAlive,
        CancellationToken ct,
        string extraHeaders = "")
    {
        string connHeader = keepAlive
            ? "Connection: keep-alive\r\nKeep-Alive: timeout=15, max=1000\r\n"
            : "Connection: close\r\n";

        var headers =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            "Access-Control-Allow-Headers: Content-Type\r\n" +
            connHeader +
            extraHeaders +
            "\r\n";

        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await ssl.WriteAsync(headerBytes, ct);
        if (body.Length > 0) await ssl.WriteAsync(body, ct);
        await ssl.FlushAsync(ct);
    }

    private static (X509Certificate2 ServerCert, byte[] PublicDer) CreateSelfSignedSanCertificate(string lanIp)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN=AutoFanTuner LAN ({lanIp})", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var sanBuilder = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(lanIp, out var ip)) sanBuilder.AddIpAddress(ip);
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddDnsName("localhost");

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        req.CertificateExtensions.Add(sanBuilder.Build());

        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));
        byte[] pfxBytes = cert.Export(X509ContentType.Pfx);
        byte[] derBytes = cert.Export(X509ContentType.Cert);

        // Re-import with Exportable/MachineKeySet friendly storage so Windows SChannel SslStream accepts the private key
        var serverCert = new X509Certificate2(pfxBytes, (string?)null, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
        return (serverCert, derBytes);
    }

    public void Stop()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose()
    {
        Stop();
        _serverCert?.Dispose();
    }
}
