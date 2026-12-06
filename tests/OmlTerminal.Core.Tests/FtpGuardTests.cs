using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using OmlTerminal.Core.Services;

namespace OmlTerminal.Core.Tests;

public sealed class FtpGuardTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("oml-ftp").FullName;
    private readonly int _port = FreePort();

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private sealed class Control : IDisposable
    {
        private readonly TcpClient _client;
        private readonly StreamReader _in;
        private readonly StreamWriter _out;

        public Control(int port)
        {
            _client = new TcpClient("127.0.0.1", port) { ReceiveTimeout = 10000 };
            _in = new StreamReader(_client.GetStream());
            _out = new StreamWriter(_client.GetStream()) { NewLine = "\r\n", AutoFlush = true };
            Read();
        }

        public string Read() => _in.ReadLine() ?? "";
        public string Send(string line) { _out.WriteLine(line); return Read(); }
        public void Dispose() => _client.Dispose();
    }

    [Fact]
    public void ActiveModeOnlyReachesTheClientItself()
    {
        using var server = new FtpServer(_root, "127.0.0.1", _port);
        server.Start();
        using var c = new Control(_port);
        c.Send("USER anonymous");
        Assert.StartsWith("501", c.Send("PORT 10,0,0,9,200,10"));
        Assert.StartsWith("501", c.Send("EPRT |1|10.0.0.9|50000|"));
        Assert.StartsWith("501", c.Send("PORT 127,0,0,1,0,22"));
    }

    [Fact]
    public async Task AStrangerCannotTakeThePassiveConnection()
    {
        if (!OperatingSystem.IsLinux()) return; // needs a second loopback address
        File.WriteAllText(Path.Combine(_root, "a.txt"), "only-for-the-client");
        using var server = new FtpServer(_root, "127.0.0.1", _port) { PassivePorts = (_port + 1, _port + 40) };
        server.Start();
        using var c = new Control(_port);
        c.Send("USER anonymous");
        var found = Regex.Match(c.Send("PASV"), @"(\d+),(\d+)\)");
        var data = int.Parse(found.Groups[1].Value) * 256 + int.Parse(found.Groups[2].Value);
        Assert.StartsWith("150", c.Send("RETR a.txt"));

        using var stranger = new TcpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
        await stranger.ConnectAsync(IPAddress.Loopback, data);
        Assert.Equal(0, await stranger.GetStream().ReadAsync(new byte[64]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));

        using var own = new TcpClient();
        await own.ConnectAsync(IPAddress.Loopback, data);
        Assert.Equal("only-for-the-client", await new StreamReader(own.GetStream(), Encoding.ASCII).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.StartsWith("226", c.Read());
    }

    [Fact]
    public void WrongPasswordsMakeTheAddressWait()
    {
        using var server = new FtpServer(_root, "127.0.0.1", _port, "net", "lab-pass-1") { Guard = new SignInGuard(allowed: 2) };
        server.Start();
        using (var c = new Control(_port))
        {
            c.Send("USER net"); Assert.StartsWith("530", c.Send("PASS no-1"));
            c.Send("USER net"); Assert.StartsWith("530", c.Send("PASS no-2"));
        }
        using var again = new TcpClient("127.0.0.1", _port) { ReceiveTimeout = 10000 };
        Assert.StartsWith("421", new StreamReader(again.GetStream()).ReadLine());
    }

    public void Dispose() => Directory.Delete(_root, true);
}
