using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace OmlTerminal.Core.NetTools;

public sealed record Concern(string Severity, string Title, string Detail);

// ---------- TLS certificate ----------

public sealed record TlsReport(string Subject, string Issuer, IReadOnlyList<string> Names, DateTime NotBefore, DateTime NotAfter, int DaysLeft,
    string Protocol, string Cipher, string Key, string Signature, string Fingerprint, IReadOnlyList<string> Chain, IReadOnlyList<Concern> Concerns);

public static class TlsProbe
{
    /// <summary>Completes a handshake whatever the certificate is like, and reports what a browser would object to.</summary>
    public static async Task<TlsReport> CheckAsync(string host, int port, string? serverName, TimeSpan timeout, CancellationToken ct = default)
    {
        var name = string.IsNullOrWhiteSpace(serverName) ? host : serverName.Trim();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(timeout);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, stop.Token);
        var errors = SslPolicyErrors.None;
        var chain = new List<string>();
        var problems = new List<string>();
        using var tls = new SslStream(tcp.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = name,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, _, built, e) =>
            {
                errors = e;
                if (built is not null)
                {
                    chain.AddRange(built.ChainElements.Select(x => x.Certificate.Subject));
                    problems.AddRange(built.ChainStatus.Select(s => s.StatusInformation.Trim()).Where(s => s.Length > 0).Distinct());
                }
                return true;
            },
        }, stop.Token);
        using var cert = new X509Certificate2(tls.RemoteCertificate ?? throw new AuthenticationException("The server sent no certificate."));

        var names = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>()
            .SelectMany(x => x.EnumerateDnsNames().Concat(x.EnumerateIPAddresses().Select(a => a.ToString()))).ToList();
        var rsa = cert.GetRSAPublicKey();
        var ec = cert.GetECDsaPublicKey();
        var key = rsa is not null ? $"RSA {rsa.KeySize}" : ec is not null ? $"ECDSA {ec.KeySize}" : cert.PublicKey.Oid.FriendlyName ?? "unknown";
        var signature = cert.SignatureAlgorithm.FriendlyName ?? cert.SignatureAlgorithm.Value ?? "";
        var days = (int)Math.Floor((cert.NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays);

        var concerns = new List<Concern>();
        if (DateTime.UtcNow > cert.NotAfter.ToUniversalTime()) concerns.Add(new("high", "The certificate has expired", $"It ended on {cert.NotAfter:yyyy-MM-dd}."));
        else if (days < 30) concerns.Add(new("medium", $"The certificate ends in {days} day{(days == 1 ? "" : "s")}", "Renew it before then."));
        if (DateTime.UtcNow < cert.NotBefore.ToUniversalTime()) concerns.Add(new("high", "The certificate is not valid yet", $"It starts on {cert.NotBefore:yyyy-MM-dd}."));
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) concerns.Add(new("high", $"The certificate is not for {name}", "Names it covers: " + (names.Count > 0 ? string.Join(", ", names) : "none")));
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
            concerns.Add(new("medium", cert.Subject == cert.Issuer ? "Self-signed certificate" : "The chain is not trusted by this server", string.Join(" ", problems)));
        if (rsa is not null && rsa.KeySize < 2048) concerns.Add(new("high", $"Weak key ({key})", "Use at least RSA 2048."));
        if (signature.Contains("sha1", StringComparison.OrdinalIgnoreCase) || signature.Contains("md5", StringComparison.OrdinalIgnoreCase)) concerns.Add(new("medium", $"Weak signature ({signature})", "Use SHA-256 or better."));
#pragma warning disable SYSLIB0039 // naming the old protocols is the point
        if (tls.SslProtocol is SslProtocols.Tls or SslProtocols.Tls11) concerns.Add(new("high", $"Old protocol ({tls.SslProtocol})", "Enable TLS 1.2 or 1.3."));
#pragma warning restore SYSLIB0039

        return new TlsReport(cert.Subject, cert.Issuer, names, cert.NotBefore, cert.NotAfter, days, tls.SslProtocol.ToString(),
            tls.NegotiatedCipherSuite.ToString(), key, signature, Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256)), chain, concerns);
    }
}

// ---------- HTTP ----------

public sealed record HttpHop(string Url, int Status, string Reason, double Milliseconds, string Location);
public sealed record HttpReport(IReadOnlyList<HttpHop> Hops, IReadOnlyList<(string Name, string Value)> Headers, IReadOnlyList<Concern> Concerns);

public static class HttpProbe
{
    /// <summary>Asks for the page and follows redirects one at a time, so each step is seen. Bodies are not read.</summary>
    public static async Task<HttpReport> CheckAsync(string url, bool headOnly, bool anyCertificate, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!url.Contains("://")) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var next) || next.Scheme is not ("http" or "https")) throw new FormatException("Enter an http or https address.");
        var concerns = new List<Concern>();
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (anyCertificate) handler.ServerCertificateCustomValidationCallback = (_, _, _, errors) =>
        {
            if (errors != SslPolicyErrors.None && concerns.All(c => c.Title != "Certificate not trusted")) concerns.Add(new("medium", "Certificate not trusted", errors.ToString()));
            return true;
        };
        using var client = new HttpClient(handler) { Timeout = timeout };
        var hops = new List<HttpHop>();
        var headers = new List<(string, string)>();
        while (true)
        {
            var clock = Stopwatch.StartNew();
            using var request = new HttpRequestMessage(headOnly ? HttpMethod.Head : HttpMethod.Get, next);
            request.Headers.UserAgent.ParseAdd("OML-Terminal-WEB");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var location = response.Headers.Location is { } l ? new Uri(next, l) : null;
            hops.Add(new HttpHop(next.ToString(), (int)response.StatusCode, response.ReasonPhrase ?? "", clock.Elapsed.TotalMilliseconds, location?.ToString() ?? ""));
            if ((int)response.StatusCode is >= 300 and < 400 && location is not null && location.Scheme is "http" or "https")
            {
                if (hops.Count >= 8) { concerns.Add(new("medium", "Too many redirects", "Stopped after eight.")); break; }
                if (next.Scheme == "https" && location.Scheme == "http") concerns.Add(new("high", "Redirects from HTTPS to plain HTTP", location.ToString()));
                next = location;
                continue;
            }
            headers.AddRange(response.Headers.Concat(response.Content.Headers).Select(h => (h.Key, h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ? "(hidden)" : string.Join(", ", h.Value))));
            if ((int)response.StatusCode >= 400) concerns.Add(new("high", $"The server answered {(int)response.StatusCode} {response.ReasonPhrase}", next.ToString()));
            if (next.Scheme == "http") concerns.Add(new("medium", "The page is served without encryption", next.ToString()));
            else if (!response.Headers.Contains("Strict-Transport-Security")) concerns.Add(new("low", "No Strict-Transport-Security header", "Browsers are not told to insist on HTTPS."));
            if (!response.Headers.Contains("X-Content-Type-Options")) concerns.Add(new("low", "No X-Content-Type-Options header", ""));
            if (response.Headers.Server.ToString() is { } server && server.Any(char.IsDigit)) concerns.Add(new("low", "The Server header gives away a version", server));
            break;
        }
        return new HttpReport(hops, headers, concerns);
    }
}

// ---------- RADIUS ----------

public sealed record RadiusReply(string Result, double Milliseconds, IReadOnlyList<(string Name, string Value)> Attributes, bool MessageAuthenticator);

/// <summary>One RADIUS sign-in test (RFC 2865, PAP), as a switch or VPN would send it. Replies that were not signed
/// with the shared secret are ignored.</summary>
public static class RadiusClient
{
    private static readonly Dictionary<byte, string> Names = new()
    {
        [1] = "User-Name", [6] = "Service-Type", [7] = "Framed-Protocol", [8] = "Framed-IP-Address", [11] = "Filter-Id", [18] = "Reply-Message",
        [24] = "State", [25] = "Class", [26] = "Vendor-Specific", [27] = "Session-Timeout", [28] = "Idle-Timeout", [64] = "Tunnel-Type",
        [65] = "Tunnel-Medium-Type", [79] = "EAP-Message", [80] = "Message-Authenticator", [81] = "Tunnel-Private-Group-ID",
    };

    public static async Task<RadiusReply> AuthenticateAsync(string host, int port, string secret, string user, string password, TimeSpan timeout, int tries = 3, CancellationToken ct = default)
    {
        var name = Encoding.UTF8.GetBytes(user);
        var pass = Encoding.UTF8.GetBytes(password);
        if (name.Length is 0 or > 253) throw new FormatException("Enter a user name of up to 253 bytes.");
        if (pass.Length > 128) throw new FormatException("RADIUS passwords are limited to 128 bytes.");
        if (secret.Length == 0) throw new FormatException("Enter the shared secret.");
        var key = Encoding.UTF8.GetBytes(secret);

        using var socket = new UdpClient();
        socket.Connect(host, port);
        var local = ((IPEndPoint)socket.Client.LocalEndPoint!).Address;
        if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();

        var authenticator = RandomNumberGenerator.GetBytes(16);
        var id = RandomNumberGenerator.GetBytes(1)[0];
        var body = new MemoryStream();
        void Add(byte type, byte[] value) { body.WriteByte(type); body.WriteByte((byte)(value.Length + 2)); body.Write(value); }
        Add(80, new byte[16]); // first, so a forged prefix cannot be slipped in front of it
        Add(1, name);
        Add(2, Hide(pass, key, authenticator));
        if (local.AddressFamily == AddressFamily.InterNetwork) Add(4, local.GetAddressBytes());
        Add(32, "oml-terminal"u8.ToArray());
        var packet = new byte[20 + body.Length];
        packet[0] = 1;
        packet[1] = id;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        authenticator.CopyTo(packet, 4);
        body.ToArray().CopyTo(packet, 20);
        HMACMD5.HashData(key, packet).CopyTo(packet, 22);

        var clock = Stopwatch.StartNew();
        var unsigned = false;
        for (var attempt = 0; attempt < tries; attempt++)
        {
            await socket.SendAsync(packet, ct);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(timeout);
            try
            {
                while (true)
                {
                    var reply = (await socket.ReceiveAsync(stop.Token)).Buffer;
                    if (reply.Length < 20 || reply[1] != id) continue;
                    var length = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(2));
                    if (length < 20 || length > reply.Length) continue;
                    var signed = reply[..length];
                    authenticator.CopyTo(signed, 4);
                    var expected = MD5.HashData(signed.Concat(key).ToArray());
                    if (!CryptographicOperations.FixedTimeEquals(expected, reply.AsSpan(4, 16))) { unsigned = true; continue; }
                    var (attributes, hasMac, macGood) = Read(signed, key);
                    if (hasMac && !macGood) { unsigned = true; continue; }
                    var result = reply[0] switch { 2 => "Access-Accept", 3 => "Access-Reject", 11 => "Access-Challenge", var c => $"Code {c}" };
                    return new RadiusReply(result, clock.Elapsed.TotalMilliseconds, attributes, hasMac);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        throw new TimeoutException(unsigned
            ? "A reply came back, but it was not signed with this shared secret. Check the secret."
            : "No reply. Check the address and port, and that this server's address is a client of the RADIUS server (a wrong secret is often answered with silence).");
    }

    private static byte[] Hide(byte[] password, byte[] secret, byte[] authenticator)
    {
        var padded = new byte[Math.Max(16, (password.Length + 15) / 16 * 16)];
        password.CopyTo(padded, 0);
        var previous = authenticator;
        for (var block = 0; block < padded.Length; block += 16)
        {
            var mask = MD5.HashData(secret.Concat(previous).ToArray());
            for (var i = 0; i < 16; i++) padded[block + i] ^= mask[i];
            previous = padded[block..(block + 16)];
        }
        return padded;
    }

    private static (List<(string, string)>, bool Has, bool Good) Read(byte[] packet, byte[] key)
    {
        var list = new List<(string, string)>();
        var (has, good) = (false, false);
        for (var at = 20; at + 2 <= packet.Length;)
        {
            int type = packet[at], size = packet[at + 1];
            if (size < 2 || at + size > packet.Length) break;
            var value = packet.AsSpan(at + 2, size - 2).ToArray();
            if (type == 80 && value.Length == 16)
            {
                var copy = (byte[])packet.Clone();
                Array.Clear(copy, at + 2, 16);
                (has, good) = (true, CryptographicOperations.FixedTimeEquals(HMACMD5.HashData(key, copy), value));
            }
            else list.Add(Describe((byte)type, value));
            at += size;
        }
        return (list, has, good);
    }

    private static (string, string) Describe(byte type, byte[] value)
    {
        var name = Names.GetValueOrDefault(type, $"Attribute {type}");
        if (type == 26 && value.Length > 6)
        {
            var vendor = BinaryPrimitives.ReadUInt32BigEndian(value);
            return (vendor == 9 ? "Cisco-AVPair" : $"Vendor {vendor} attribute {value[4]}", Printable(value[6..]));
        }
        if (type is 6 or 7 or 27 or 28 && value.Length == 4) return (name, BinaryPrimitives.ReadUInt32BigEndian(value).ToString());
        if (type is 64 or 65 && value.Length == 4) return (name, (BinaryPrimitives.ReadUInt32BigEndian(value) & 0xFFFFFF).ToString());
        if (type == 8 && value.Length == 4) return (name, new IPAddress(value).ToString());
        if (type == 81 && value.Length > 0 && value[0] <= 0x1F) value = value[1..];
        return (name, Printable(value));
    }

    private static string Printable(byte[] value) => value.All(b => b is >= 0x20 and < 0x7F) ? Encoding.ASCII.GetString(value) : "0x" + Convert.ToHexString(value);
}

// ---------- NTP ----------

public sealed record NtpReply(string Server, int Stratum, string Reference, double OffsetMilliseconds, double DelayMilliseconds, DateTime ServerTimeUtc, bool Synchronised);

public static class NtpClient
{
    private static readonly DateTime Epoch = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static async Task<NtpReply> QueryAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        using var socket = new UdpClient();
        socket.Connect(host, port);
        var request = new byte[48];
        request[0] = 0b00_100_011; // version 4, client
        var sent = DateTime.UtcNow;
        Write(request, 40, sent);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(timeout);
        try
        {
            await socket.SendAsync(request, stop.Token);
            while (true)
            {
                var reply = (await socket.ReceiveAsync(stop.Token)).Buffer;
                var arrived = DateTime.UtcNow;
                // The server must echo our own timestamp, or the packet is not an answer to this question.
                if (reply.Length < 48 || (reply[0] & 7) != 4 || !reply.AsSpan(24, 8).SequenceEqual(request.AsSpan(40, 8))) continue;
                int stratum = reply[1];
                var reference = stratum <= 1 ? Encoding.ASCII.GetString(reply, 12, 4).TrimEnd('\0') : new IPAddress(reply.AsSpan(12, 4)).ToString();
                if (stratum == 0) throw new InvalidOperationException($"The server refused: {reference}.");
                var (received, transmitted) = (Read(reply, 32), Read(reply, 40));
                var offset = ((received - sent) + (transmitted - arrived)) / 2;
                var delay = (arrived - sent) - (transmitted - received);
                return new NtpReply(host, stratum, reference, offset.TotalMilliseconds, delay.TotalMilliseconds, transmitted, (reply[0] >> 6) != 3 && stratum < 16);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"{host} did not answer on UDP {port}."); }
    }

    private static void Write(byte[] b, int at, DateTime utc)
    {
        var ticks = (utc - Epoch).Ticks;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at), (uint)(ticks / TimeSpan.TicksPerSecond));
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at + 4), (uint)((ticks % TimeSpan.TicksPerSecond << 32) / TimeSpan.TicksPerSecond));
    }

    private static DateTime Read(byte[] b, int at)
    {
        var seconds = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));
        var fraction = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at + 4));
        // Seconds wrap in 2036; small values belong to the era after it.
        var full = seconds < 0x80000000 ? seconds + 0x100000000L : seconds;
        return Epoch.AddTicks(full * TimeSpan.TicksPerSecond + (long)((ulong)fraction * TimeSpan.TicksPerSecond >> 32));
    }
}

// ---------- Wake-on-LAN ----------

public static class WakeOnLan
{
    public static byte[] ParseMac(string text)
    {
        var hex = new string(text.Where(c => c is not (':' or '-' or '.' or ' ')).ToArray());
        if (hex.Length != 12 || !hex.All(Uri.IsHexDigit)) throw new FormatException($"'{text.Trim()}' is not a MAC address.");
        return Convert.FromHexString(hex);
    }

    public static byte[] MagicPacket(byte[] mac) => Enumerable.Repeat((byte)0xFF, 6).Concat(Enumerable.Range(0, 16).SelectMany(_ => mac)).ToArray();

    public static async Task SendAsync(byte[] mac, IPAddress broadcast, int port, CancellationToken ct = default)
    {
        using var socket = new UdpClient(broadcast.AddressFamily) { EnableBroadcast = true };
        var packet = MagicPacket(mac);
        for (var i = 0; i < 3; i++)
        {
            await socket.SendAsync(packet, new IPEndPoint(broadcast, port), ct);
            await Task.Delay(100, ct);
        }
    }
}
