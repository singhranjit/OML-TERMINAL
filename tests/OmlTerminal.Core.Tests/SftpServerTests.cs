using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using OmlTerminal.Core.Services;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace OmlTerminal.Core.Tests;

public sealed class SftpServerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("oml-sftp").FullName;
    private readonly string _keys = Directory.CreateTempSubdirectory("oml-keys").FullName;
    private readonly int _port = FreePort();

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private SftpServer Start(bool readOnly = false)
    {
        var server = new SftpServer(_root, _keys, "net", "lab-pass-1", "127.0.0.1", _port, readOnly);
        server.Start();
        return server;
    }

    private SftpClient Client(string password = "lab-pass-1")
    {
        var client = new SftpClient("127.0.0.1", _port, "net", password);
        client.Connect();
        return client;
    }

    [Fact]
    public void Sftp_UploadListRenameDownloadDelete()
    {
        using var server = Start();
        var data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17);
        using var client = Client();
        client.CreateDirectory("images");
        client.UploadFile(new MemoryStream(data), "images/ios.bin");
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(_root, "images", "ios.bin")));
        var listed = Assert.Single(client.ListDirectory("images"), f => f.Name == "ios.bin");
        Assert.Equal(data.Length, listed.Length);
        client.RenameFile("images/ios.bin", "images/new.bin");
        var back = new MemoryStream();
        client.DownloadFile("/images/new.bin", back);
        Assert.Equal(data, back.ToArray());
        client.DeleteFile("images/new.bin");
        client.DeleteDirectory("images");
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public void Scp_BothWays()
    {
        using var server = Start();
        using var scp = new ScpClient("127.0.0.1", _port, "net", "lab-pass-1");
        scp.Connect();
        scp.Upload(new MemoryStream(Encoding.ASCII.GetBytes("hostname R1\n")), "r1-confg");
        Assert.Equal("hostname R1\n", File.ReadAllText(Path.Combine(_root, "r1-confg")));
        var back = new MemoryStream();
        scp.Download("r1-confg", back);
        Assert.Equal("hostname R1\n", Encoding.ASCII.GetString(back.ToArray()));
    }

    [Fact]
    public void ReadOnly_RefusesEveryChange()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a");
        using var server = Start(readOnly: true);
        using var client = Client();
        Assert.Throws<SftpPermissionDeniedException>(() => client.UploadFile(new MemoryStream([1]), "b.txt"));
        Assert.Throws<SftpPermissionDeniedException>(() => client.DeleteFile("a.txt"));
        var back = new MemoryStream();
        client.DownloadFile("a.txt", back);
        Assert.Equal("a", Encoding.ASCII.GetString(back.ToArray()));
    }

    [Fact]
    public void NothingOutsideTheFolder()
    {
        var outside = Directory.CreateTempSubdirectory("oml-outside").FullName;
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(Path.Combine(_root, "link"), outside);
        using var server = Start();
        using var client = Client();
        var up = $"../{Path.GetFileName(outside)}/secret.txt";
        Assert.ThrowsAny<SshException>(() => client.DownloadFile(up, new MemoryStream()));
        Assert.ThrowsAny<SshException>(() => client.DownloadFile("/etc/passwd", new MemoryStream()));
        if (!OperatingSystem.IsWindows())
        {
            Assert.ThrowsAny<SshException>(() => client.DownloadFile("link/secret.txt", new MemoryStream()));
            Assert.DoesNotContain(client.ListDirectory("/"), f => f.Name == "link");
        }
        Assert.Null(SharedFolder.Resolve(_root, "../" + Path.GetFileName(_root).ToUpperInvariant() + "x"));
        Directory.Delete(outside, true);
    }

    [Fact]
    public void WrongPassword_IsRefused_ThenTheAddressWaits_AndNothingSecretIsLogged()
    {
        var log = new List<string>();
        var server = new SftpServer(_root, _keys, "net", "lab-pass-1", "127.0.0.1", _port) { Guard = new SignInGuard(allowed: 2) };
        server.Logged += e => { lock (log) log.Add(e.Message); };
        using var _ = server;
        server.Start();
        Assert.ThrowsAny<SshException>(() => Client("guess-one"));
        Assert.ThrowsAny<Exception>(() => Client("guess-two"));
        Assert.ThrowsAny<Exception>(() => Client());
        lock (log) Assert.DoesNotContain(log, m => m.Contains("guess") || m.Contains("lab-pass-1"));
    }

    /// <summary>A client limited to what classic Cisco IOS offers for key exchange and host key.</summary>
    private SftpClient OldClient()
    {
        var info = new PasswordConnectionInfo("127.0.0.1", _port, "net", "lab-pass-1");
        foreach (var name in info.KeyExchangeAlgorithms.Keys.Where(k => k != "diffie-hellman-group14-sha1").ToList()) info.KeyExchangeAlgorithms.Remove(name);
        foreach (var name in info.HostKeyAlgorithms.Keys.Where(k => k != "ssh-rsa").ToList()) info.HostKeyAlgorithms.Remove(name);
        var client = new SftpClient(info);
        client.Connect();
        return client;
    }

    [Fact]
    public void OldAlgorithms_AreRefusedUnlessAskedFor()
    {
        using (Start()) Assert.ThrowsAny<SshException>(() => OldClient());
        var server = new SftpServer(_root, _keys, "net", "lab-pass-1", "127.0.0.1", _port) { OldClients = true };
        using var _ = server;
        server.Start();
        using var old = OldClient();
        old.UploadFile(new MemoryStream([1, 2, 3]), "old.bin");
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(_root, "old.bin")));
        using var modern = Client();
        Assert.StartsWith("ecdh", modern.ConnectionInfo.CurrentKeyExchangeAlgorithm);
    }

    [Theory]
    [InlineData("SSH-2.0-Cisco-1.25\n")]
    [InlineData("SSH-2.0-Other-1.0\r\n")]
    public async Task AGreetingEndedEitherWayIsAccepted(string greeting)
    {
        using var server = Start();
        using var client = new TcpClient("127.0.0.1", _port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(greeting));
        // The server keeps waiting for the key exchange; a server that disliked the greeting closes at once.
        var buffer = new byte[4096];
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var closed = false;
        try { while (!closed) closed = await stream.ReadAsync(buffer, stop.Token) == 0; }
        catch (OperationCanceledException) { }
        catch (IOException) { closed = true; }
        Assert.False(closed);
    }

    [Fact]
    public void HostKey_IsKeptBetweenRuns()
    {
        string first;
        using (var a = Start()) first = a.Fingerprint;
        using var b = Start();
        Assert.Equal(first, b.Fingerprint);
        using var client = new SftpClient("127.0.0.1", _port, "net", "lab-pass-1");
        var seen = "";
        client.HostKeyReceived += (_, e) => seen = "SHA256:" + e.FingerPrintSHA256;
        client.Connect();
        Assert.StartsWith("SHA256:", seen);
    }

    public void Dispose()
    {
        Directory.Delete(_root, true);
        Directory.Delete(_keys, true);
    }
}
