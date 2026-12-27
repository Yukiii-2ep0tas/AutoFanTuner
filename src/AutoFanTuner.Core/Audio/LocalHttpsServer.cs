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
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using var ssl = new SslStream(client.GetStream(), false);
                await ssl.AuthenticateAsServerAsync(
                    _serverCert!,
                    clientCertificateRequired: false,
                    enabledSslProtocols: SslProtocols.Tls12 | SslProtocols.Tls13,
                    checkCertificateRevocation: false);

                var buf = new byte[16384];
                int read = await ssl.ReadAsync(buf, ct);
                if (read <= 0) return;

                var reqText = Encoding.UTF8.GetString(buf, 0, read);
                var firstLineEnd = reqText.IndexOf("\r\n", StringComparison.Ordinal);
                if (firstLineEnd < 0) return;

                var parts = reqText[..firstLineEnd].Split(' ');
                if (parts.Length < 2) return;
                var method = parts[0];
                var path = parts[1].Split('?')[0];

                if (method == "OPTIONS")
                {
                    await WriteResponseAsync(ssl, "204 No Content", "text/plain", Array.Empty<byte>(), ct);
                    return;
                }

                if (method == "GET" && (path == "/" || path == "/mic"))
                {
                    await WriteResponseAsync(ssl, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(_mobileHtml), ct);
                    return;
                }

                if (method == "GET" && path == "/cert.crt" && _publicCertDer != null)
                {
                    await WriteResponseAsync(ssl, "200 OK", "application/x-x509-ca-cert", _publicCertDer, ct,
                        "Content-Disposition: attachment; filename=\"AutoFanTuner-LAN.crt\"\r\n");
                    return;
                }

                if (method == "POST" && path == "/api/metric")
                {
                    var bodyIdx = reqText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (bodyIdx >= 0)
                    {
                        var body = reqText[(bodyIdx + 4)..].Trim();
                        using var doc = JsonDocument.Parse(body);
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
                            _sink.PushSample(dbfsA, raw, peakHz, tonality, "手机麦克风 (本地局域网 HTTPS)");
                        }
                    }
                    await WriteResponseAsync(ssl, "200 OK", "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"), ct);
                    return;
                }

                await WriteResponseAsync(ssl, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("Not Found"), ct);
            }
            catch { }
        }
    }

    private static async Task WriteResponseAsync(
        SslStream ssl,
        string status,
        string contentType,
        byte[] body,
        CancellationToken ct,
        string extraHeaders = "")
    {
        var headers =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            "Access-Control-Allow-Headers: Content-Type\r\n" +
            "Connection: close\r\n" +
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
