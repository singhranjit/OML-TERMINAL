using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OmlTerminal.Core.Services;

/// <summary>
/// A small FTP server rooted in one folder - the tftpd64 FTP use case: let a device or PC upload/download files over
/// FTP. Passive (PASV, EPSV) and active (PORT, EPRT) transfers; anonymous or a single username/password. Nothing
/// outside the folder is reached, and data connections are only ever made with the client that signed in.
/// Not TLS - use on a trusted LAN.
/// </summary>
public sealed class FtpServer : NetworkServiceBase
{
    private const int MaxClients = 20;
    private readonly int _port;
    private TcpListener? _listener;
    private int _clients;

    public string RootDirectory { get; }
    public string BindAddress { get; }
    public string? Username { get; }
    public string? Password { get; }
    public bool AllowAnonymous => Username is null;
    public bool ReadOnly { get; }
    /// <summary>Passive data ports handed out to clients. Keep a small range you can open on a firewall.</summary>
    public (int From, int To) PassivePorts { get; init; } = (50000, 50100);
    public SignInGuard Guard { get; init; } = new();

    public override string Name => "FTP server";

    public FtpServer(string rootDirectory, string bindAddress = "0.0.0.0", int port = 21, string? username = null, string? password = null, bool readOnly = false)
    {
        RootDirectory = rootDirectory;
        BindAddress = bindAddress;
        _port = port;
        Username = username;
        Password = password;
        ReadOnly = readOnly;
    }

    protected override void OnStart()
    {
        Directory.CreateDirectory(RootDirectory);
        _listener = new TcpListener(IPAddress.Parse(BindAddress), _port);
        _listener.Start();
        Log(LogLevel.Info, "", $"Listening on {BindAddress}:{_port}, root {RootDirectory}{(AllowAnonymous ? " (anonymous)" : $" (user {Username})")}{(ReadOnly ? " [read-only]" : "")}");
        _ = Task.Run(AcceptLoopAsync);
    }

    protected override void OnStop()
    {
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    private async Task AcceptLoopAsync()
    {
        var listener = _listener;
        while (KeepRunning && listener is not null)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch { break; }
            if (Interlocked.Increment(ref _clients) > MaxClients) { Interlocked.Decrement(ref _clients); client.Dispose(); continue; }
            _ = Task.Run(async () =>
            {
                try { await new FtpSession(this, client).RunAsync(); }
                finally { Interlocked.Decrement(ref _clients); }
            });
        }
    }

    internal void Report(LogLevel level, IPEndPoint? peer, string message) => Log(level, peer, message);

    /// <summary>Resolves a client path (absolute from the FTP root, or relative to the session dir) to a real path
    /// inside the root, or null if it escapes the root.</summary>
    internal string? Resolve(string sessionDir, string requested) =>
        SharedFolder.Resolve(RootDirectory, requested.StartsWith('/') ? requested : sessionDir.TrimEnd('/') + "/" + requested);
}

/// <summary>One control connection. Speaks just enough FTP for real clients (Windows, WinSCP, FileZilla, IOS 'copy ftp').</summary>
internal sealed class FtpSession(FtpServer server, TcpClient control)
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(10), DataWait = TimeSpan.FromSeconds(30);

    private readonly IPEndPoint _peer = Plain((IPEndPoint)control.Client.RemoteEndPoint!);
    private readonly IPAddress _local = Plain((IPEndPoint)control.Client.LocalEndPoint!).Address;
    private StreamWriter _out = null!;
    private string _dir = "/";
    private bool _authenticated;
    private string? _pendingUser;
    private TcpListener? _pasv;
    private IPEndPoint? _active;
    private string _renameFrom = "";

    private static IPEndPoint Plain(IPEndPoint e) => e.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(e.Address.MapToIPv4(), e.Port) : e;

    public async Task RunAsync()
    {
        try
        {
            using var _ = control;
            var stream = control.GetStream();
            _out = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            using var reader = new StreamReader(stream, Encoding.UTF8);
            server.Report(LogLevel.Info, _peer, "Connected");
            if (server.Guard.IsBlocked(_peer.Address)) { await Send(421, "Too many wrong passwords from this address. Try again later."); return; }
            await Send(220, "OML Terminal FTP ready");

            while (server.IsRunning)
            {
                var line = await reader.ReadLineAsync().WaitAsync(Idle);
                if (line is null) break;
                if (line.Length > 4096) break;
                var space = line.IndexOf(' ');
                var cmd = (space < 0 ? line : line[..space]).ToUpperInvariant();
                var arg = space < 0 ? "" : line[(space + 1)..];
                if (cmd != "PASS") server.Report(LogLevel.Receive, _peer, $"{cmd} {arg}".Trim());
                bool more;
                try { more = await Handle(cmd, arg); }
                catch (UnauthorizedAccessException) { await Send(550, "Permission denied"); continue; }
                catch (Exception e) when (e is IOException or SocketException or TimeoutException or ArgumentException) { await Send(550, "That did not work"); server.Report(LogLevel.Error, _peer, e.Message); continue; }
                if (!more) break;
            }
        }
        catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException) { }
        catch (Exception ex) { server.Report(LogLevel.Error, _peer, ex.Message); }
        finally { ForgetData(); server.Report(LogLevel.Info, _peer, "Disconnected"); }
    }

    private async Task<bool> Handle(string cmd, string arg)
    {
        if (!_authenticated && cmd is not ("USER" or "PASS" or "QUIT" or "FEAT" or "SYST" or "OPTS" or "AUTH"))
        {
            await Send(530, "Log in first");
            return true;
        }
        switch (cmd)
        {
            case "USER":
                _pendingUser = arg;
                _authenticated = server.AllowAnonymous;
                if (server.AllowAnonymous) await Send(230, "Anonymous access granted");
                else await Send(331, "Password required");
                return true;
            case "PASS":
                _authenticated = server.AllowAnonymous || server.Guard.Check(_peer.Address, _pendingUser, arg, server.Username!, server.Password ?? "");
                if (!_authenticated) await Task.Delay(1000);
                await Send(_authenticated ? 230 : 530, _authenticated ? "Logged in" : "Login incorrect");
                return _authenticated || !server.Guard.IsBlocked(_peer.Address);
            case "SYST": await Send(215, "UNIX Type: L8"); return true;
            case "FEAT": await SendFeat(); return true;
            case "OPTS": await Send(200, "OK"); return true;
            case "TYPE": await Send(200, $"Type set to {arg}"); return true;
            case "PWD": case "XPWD": await Send(257, $"\"{_dir}\" is the current directory"); return true;
            case "CWD": case "XCWD": return await ChangeDir(arg);
            case "CDUP": return await ChangeDir("..");
            case "PASV": await OpenPassive(extended: false); return true;
            case "EPSV": await OpenPassive(extended: true); return true;
            case "PORT": await UseActive(ParsePort(arg)); return true;
            case "EPRT": await UseActive(ParseExtendedPort(arg)); return true;
            case "LIST": await Transfer(data => Write(data, Listing(arg, full: true))); return true;
            case "NLST": await Transfer(data => Write(data, Listing(arg, full: false))); return true;
            case "RETR": await Retrieve(arg); return true;
            case "STOR": await Store(arg); return true;
            case "SIZE": await SizeCmd(arg); return true;
            case "DELE": await Delete(arg); return true;
            case "MKD": case "XMKD": await MakeDir(arg); return true;
            case "RMD": case "XRMD": await RemoveDir(arg); return true;
            case "RNFR": _renameFrom = arg; await Send(350, "Ready for RNTO"); return true;
            case "RNTO": await Rename(arg); return true;
            case "NOOP": await Send(200, "OK"); return true;
            case "QUIT": await Send(221, "Bye"); return false;
            default: await Send(502, $"{cmd} not implemented"); return true;
        }
    }

    private async Task SendFeat()
    {
        await _out.WriteLineAsync("211-Features:");
        await _out.WriteLineAsync(" EPSV");
        await _out.WriteLineAsync(" PASV");
        await _out.WriteLineAsync(" SIZE");
        await _out.WriteLineAsync(" UTF8");
        await Send(211, "End");
    }

    private async Task<bool> ChangeDir(string arg)
    {
        var target = arg == ".." ? ParentOf(_dir) : (arg.StartsWith('/') ? arg : _dir.TrimEnd('/') + "/" + arg);
        var real = server.Resolve("/", target);
        if (real is null || !Directory.Exists(real)) { await Send(550, "No such directory"); return true; }
        _dir = SharedFolder.Virtual(server.RootDirectory, real);
        await Send(250, $"Directory changed to {_dir}");
        return true;
    }

    private static string ParentOf(string dir)
    {
        var t = dir.TrimEnd('/');
        int i = t.LastIndexOf('/');
        return i <= 0 ? "/" : t[..i];
    }

    // ---------- the data connection ----------

    private void ForgetData()
    {
        try { _pasv?.Stop(); } catch { }
        _pasv = null;
        _active = null;
    }

    private async Task OpenPassive(bool extended)
    {
        ForgetData();
        var (from, to) = server.PassivePorts;
        if (from > to) (from, to) = (to, from); // a range typed backwards still means the same ports
        for (int port = from; port <= to; port++)
        {
            try
            {
                // The address the client already reached us on is the one it can reach again.
                _pasv = new TcpListener(_local, port);
                _pasv.Start();
                if (extended) { await Send(229, $"Entering Extended Passive Mode (|||{port}|)"); return; }
                var ip = _local.GetAddressBytes();
                await Send(227, $"Entering Passive Mode ({ip[0]},{ip[1]},{ip[2]},{ip[3]},{port / 256},{port % 256})");
                return;
            }
            catch (SocketException) { _pasv = null; }
        }
        await Send(425, "No free passive port");
    }

    private static IPEndPoint? ParsePort(string arg)
    {
        var n = arg.Split(',');
        if (n.Length != 6 || !n.All(x => byte.TryParse(x.Trim(), out _))) return null;
        var b = n.Select(x => byte.Parse(x.Trim())).ToArray();
        return new IPEndPoint(new IPAddress(b[..4]), b[4] * 256 + b[5]);
    }

    private static IPEndPoint? ParseExtendedPort(string arg)
    {
        var parts = arg.Length > 1 ? arg.Split(arg[0]) : [];
        return parts.Length >= 4 && IPAddress.TryParse(parts[2], out var ip) && int.TryParse(parts[3], out var port) && port is > 0 and <= 65535 ? new IPEndPoint(ip, port) : null;
    }

    private async Task UseActive(IPEndPoint? target)
    {
        ForgetData();
        // Connecting anywhere else would let a client aim this server at a third machine.
        if (target is null || !target.Address.Equals(_peer.Address) || target.Port < 1024) { await Send(501, "Only your own address can be used"); return; }
        _active = target;
        await Send(200, "OK");
    }

    private async Task<TcpClient> OpenData()
    {
        if (_active is { } target)
        {
            var outgoing = new TcpClient(target.AddressFamily);
            try { await outgoing.ConnectAsync(target).WaitAsync(DataWait); return outgoing; }
            catch { outgoing.Dispose(); throw; }
        }
        using var stop = new CancellationTokenSource(DataWait);
        while (true)
        {
            TcpClient incoming;
            try { incoming = await _pasv!.AcceptTcpClientAsync(stop.Token); }
            catch (OperationCanceledException) { throw new TimeoutException("The client did not open the data connection."); }
            if (Plain((IPEndPoint)incoming.Client.RemoteEndPoint!).Address.Equals(_peer.Address)) return incoming;
            server.Report(LogLevel.Warning, _peer, "Refused a data connection from another address");
            incoming.Dispose();
        }
    }

    private async Task<bool> Transfer(Func<Stream, Task> body, string opening = "Opening data connection")
    {
        if (_pasv is null && _active is null) { await Send(425, "Use PASV or PORT first"); return false; }
        await Send(150, opening);
        try
        {
            using var data = await OpenData();
            await body(data.GetStream());
        }
        finally { ForgetData(); }
        await Send(226, "Transfer complete");
        return true;
    }

    private static async Task Write(Stream data, string text) => await data.WriteAsync(new UTF8Encoding(false).GetBytes(text));

    private string Listing(string arg, bool full)
    {
        var real = server.Resolve(_dir, string.IsNullOrWhiteSpace(arg) || arg.StartsWith('-') ? "" : arg);
        if (real is null || !Directory.Exists(real)) return "";
        var sb = new StringBuilder();
        foreach (var entry in new DirectoryInfo(real).EnumerateFileSystemInfos().Where(e => e.LinkTarget is null).OrderBy(e => e is FileInfo).ThenBy(e => e.Name, StringComparer.Ordinal))
        {
            if (!full) sb.Append(entry.Name).Append("\r\n");
            else sb.Append(entry is FileInfo f ? $"-rw-r--r-- 1 owner group {f.Length} {Fmt(f.LastWriteTime)} {f.Name}\r\n" : $"drwxr-xr-x 1 owner group 0 {Fmt(entry.LastWriteTime)} {entry.Name}\r\n");
        }
        return sb.ToString();
    }

    private static string Fmt(DateTime t) => t.ToString("MMM dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    // ---------- files ----------

    private async Task Retrieve(string arg)
    {
        var real = server.Resolve(_dir, arg);
        if (real is null || !File.Exists(real)) { await Send(550, "File not found"); return; }
        if (await Transfer(async data =>
            {
                await using var file = File.OpenRead(real);
                await file.CopyToAsync(data);
            }, $"Sending {Path.GetFileName(real)}"))
            server.Report(LogLevel.Send, _peer, $"Sent {arg}");
    }

    private async Task Store(string arg)
    {
        if (server.ReadOnly) { await Send(550, "Server is read-only"); return; }
        var real = server.Resolve(_dir, arg);
        if (real is null || Directory.Exists(real)) { await Send(553, "Illegal path"); return; }
        if (await Transfer(async data =>
            {
                await using var file = File.Create(real);
                await data.CopyToAsync(file);
            }, $"Receiving {Path.GetFileName(real)}"))
            server.Report(LogLevel.Success, _peer, $"Received {arg}");
    }

    private async Task SizeCmd(string arg)
    {
        var real = server.Resolve(_dir, arg);
        if (real is null || !File.Exists(real)) { await Send(550, "File not found"); return; }
        await Send(213, new FileInfo(real).Length.ToString());
    }

    private async Task Delete(string arg)
    {
        if (server.ReadOnly) { await Send(550, "Server is read-only"); return; }
        var real = server.Resolve(_dir, arg);
        if (real is null || !File.Exists(real)) { await Send(550, "File not found"); return; }
        File.Delete(real);
        await Send(250, "Deleted");
    }

    private async Task MakeDir(string arg)
    {
        if (server.ReadOnly) { await Send(550, "Server is read-only"); return; }
        var real = server.Resolve(_dir, arg);
        if (real is null) { await Send(550, "Illegal path"); return; }
        Directory.CreateDirectory(real);
        await Send(257, $"\"{arg}\" created");
    }

    private async Task RemoveDir(string arg)
    {
        if (server.ReadOnly) { await Send(550, "Server is read-only"); return; }
        var real = server.Resolve(_dir, arg);
        if (real is null || !Directory.Exists(real) || SharedFolder.Virtual(server.RootDirectory, real) == "/") { await Send(550, "No such directory"); return; }
        Directory.Delete(real, false);
        await Send(250, "Removed");
    }

    private async Task Rename(string arg)
    {
        if (server.ReadOnly) { await Send(550, "Server is read-only"); return; }
        var from = server.Resolve(_dir, _renameFrom);
        var to = server.Resolve(_dir, arg);
        if (from is null || to is null || !File.Exists(from) || Directory.Exists(to)) { await Send(550, "Rename failed"); return; }
        File.Move(from, to, true);
        await Send(250, "Renamed");
    }

    private Task Send(int code, string message)
    {
        server.Report(code >= 400 ? LogLevel.Warning : LogLevel.Info, _peer, $"{code} {message}");
        return _out.WriteLineAsync($"{code} {message}");
    }
}
