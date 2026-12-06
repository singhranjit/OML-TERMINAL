using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.IO;
using Microsoft.DevTunnels.Ssh.Messages;
using SshBuffer = Microsoft.DevTunnels.Ssh.Buffer;

namespace OmlTerminal.Core.Services;

/// <summary>
/// An SFTP and SCP server over one shared folder, for copying images and configurations to and from devices without
/// installing anything else. One user name and password; no shell, no commands, no port forwarding. SSH itself is
/// Microsoft's library; the file protocols are here.
/// </summary>
public sealed class SftpServer : NetworkServiceBase
{
    public const int DefaultPort = 2222;
    private const int MaxClients = 20;

    private readonly int _port;
    private readonly string _keyDirectory;
    private readonly ConcurrentDictionary<SshServerSession, TcpClient> _sessions = new();
    private TcpListener? _listener;
    private IKeyPair[] _keys = [];

    public string RootDirectory { get; }
    public string BindAddress { get; }
    public string Username { get; }
    public bool ReadOnly { get; }
    private readonly string _password;
    public SignInGuard Guard { get; init; } = new();
    /// <summary>Also offer diffie-hellman-group14-sha1 and ssh-rsa, which classic Cisco IOS needs and which rely on
    /// SHA-1. Off unless the owner asks, and always offered after the modern choices.</summary>
    public bool OldClients { get; init; }

    public override string Name => "SFTP / SCP server";

    /// <summary>The host key fingerprint a client is asked to accept the first time.</summary>
    public string Fingerprint { get; private set; } = "";

    public SftpServer(string rootDirectory, string keyDirectory, string username, string password, string bindAddress = "0.0.0.0", int port = DefaultPort, bool readOnly = false)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) throw new ArgumentException("An SFTP server needs a user name and a password.");
        (RootDirectory, _keyDirectory, Username, _password, BindAddress, _port, ReadOnly) = (rootDirectory, keyDirectory, username, password, bindAddress, port, readOnly);
    }

    protected override void OnStart()
    {
        Directory.CreateDirectory(RootDirectory);
        var rsa = LoadRsa(_keyDirectory);
        var ecdsa = LoadEcdsa(_keyDirectory);
        _keys = [new Microsoft.DevTunnels.Ssh.Algorithms.ECDsa.KeyPair(ecdsa), new Rsa.KeyPair(rsa)];
        var blob = new Microsoft.DevTunnels.Ssh.Algorithms.ECDsa.KeyPair(ecdsa).GetPublicKeyBytes("ecdsa-sha2-nistp256");
        Fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob.Array.AsSpan(blob.Offset, blob.Count))).TrimEnd('=');
        _listener = new TcpListener(IPAddress.Parse(BindAddress), _port);
        _listener.Start();
        Log(LogLevel.Info, "", $"Listening on {BindAddress}:{_port}, user {Username}{(ReadOnly ? " [read-only]" : "")}, host key {Fingerprint}");
        _ = Task.Run(AcceptLoopAsync);
    }

    protected override void OnStop()
    {
        try { _listener?.Stop(); } catch { }
        _listener = null;
        foreach (var (session, client) in _sessions) { try { session.Dispose(); client.Dispose(); } catch { } }
        _sessions.Clear();
    }

    private static System.Security.Cryptography.RSA LoadRsa(string directory)
    {
        var key = System.Security.Cryptography.RSA.Create(3072);
        Keep(directory, "sftp_host_rsa.pem", key.ExportPkcs8PrivateKeyPem, pem => key.ImportFromPem(pem));
        return key;
    }

    private static System.Security.Cryptography.ECDsa LoadEcdsa(string directory)
    {
        var key = System.Security.Cryptography.ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Keep(directory, "sftp_host_ecdsa.pem", key.ExportPkcs8PrivateKeyPem, pem => key.ImportFromPem(pem));
        return key;
    }

    /// <summary>The host key is made once and kept, so devices are asked to trust it only once.</summary>
    private static void Keep(string directory, string name, Func<string> export, Action<string> import)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        if (File.Exists(path)) { import(File.ReadAllText(path)); return; }
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var writer = new StreamWriter(path, options);
        writer.Write(export());
    }

    private async Task AcceptLoopAsync()
    {
        var listener = _listener;
        while (KeepRunning && listener is not null)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch { break; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var peer = (IPEndPoint)client.Client.RemoteEndPoint!;
        var address = peer.Address.IsIPv4MappedToIPv6 ? peer.Address.MapToIPv4() : peer.Address;
        if (Guard.IsBlocked(address) || _sessions.Count >= MaxClients)
        {
            Log(LogLevel.Warning, peer, Guard.IsBlocked(address) ? "Refused: too many wrong passwords from this address" : "Refused: too many connections");
            client.Dispose();
            return;
        }
        var config = new SshSessionConfiguration(useSecurity: true);
        if (OldClients)
        {
            config.KeyExchangeAlgorithms.Add(new Group14Sha1());
            config.PublicKeyAlgorithms.Add(new SshRsaSha1());
        }
        var session = new SshServerSession(config, new System.Diagnostics.TraceSource("sftp")) { Credentials = new SshServerCredentials(_keys) };
        _sessions[session] = client;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signedIn = false;
        try
        {
            session.Authenticating += (_, e) =>
            {
                if (e.AuthenticationType != SshAuthenticationType.ClientPassword) return;
                if (Guard.Check(address, e.Username, e.Password, Username, _password))
                {
                    signedIn = true;
                    Log(LogLevel.Info, peer, $"Signed in as {Username}");
                    e.AuthenticationTask = Task.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal(new ClaimsIdentity("password")));
                }
                else
                {
                    Log(LogLevel.Warning, peer, "Wrong user name or password");
                    e.AuthenticationTask = Task.Delay(1000).ContinueWith<ClaimsPrincipal?>(_ => null, TaskScheduler.Default);
                    if (Guard.IsBlocked(address)) _ = Task.Delay(1500).ContinueWith(_ => client.Dispose(), TaskScheduler.Default);
                }
            };
            session.ChannelOpening += (_, e) =>
            {
                if (!signedIn || e.Request.ChannelType != "session") { e.FailureReason = SshChannelOpenFailureReason.AdministrativelyProhibited; return; }
                var channel = e.Channel;
                channel.Request += (_, request) => OnRequest(channel, request, peer);
            };
            session.Closed += (_, _) => closed.TrySetResult();
            await session.ConnectAsync(new GreetingStream(client.GetStream()));
            // Someone who connects and never signs in does not keep the connection.
            if (await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(60))) != closed.Task && signedIn) await closed.Task;
        }
        catch (Exception e) when (e is SshConnectionException or IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            if (KeepRunning) Log(LogLevel.Info, peer, "Connection ended: " + e.Message);
        }
        catch (Exception e) { Log(LogLevel.Error, peer, e.Message); }
        finally
        {
            _sessions.TryRemove(session, out _);
            session.Dispose();
            client.Dispose();
        }
    }

    private sealed class NamedRequest : ChannelRequestMessage
    {
        public string Value { get; private set; } = "";
        protected override void OnRead(ref SshDataReader reader)
        {
            base.OnRead(ref reader);
            Value = reader.ReadString(Encoding.UTF8);
        }
    }

    private void OnRequest(SshChannel channel, SshRequestEventArgs<ChannelRequestMessage> request, IPEndPoint peer)
    {
        Func<Stream, Task>? work = null;
        if (request.RequestType is "subsystem" or "exec")
        {
            var value = request.Request.ConvertTo<NamedRequest>(true).Value;
            if (request.RequestType == "subsystem" && value == "sftp")
                work = stream => new SftpSessionHandler(this, stream, peer).RunAsync();
            else if (request.RequestType == "exec" && ScpHandler.TryParse(value, out var scp))
                work = stream => new ScpHandler(this, stream, peer).RunAsync(scp);
            else Log(LogLevel.Warning, peer, "Refused a command: only SFTP and SCP are offered");
        }
        if (work is null) { request.IsAuthorized = false; return; }
        request.IsAuthorized = true;
        var stream = new SshStream(channel);
        _ = Task.Run(async () =>
        {
            uint status = 0;
            try { await work(stream); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SshConnectionException or SshChannelException or OperationCanceledException) { status = 1; }
            catch (Exception e) { status = 1; Log(LogLevel.Error, peer, e.Message); }
            try { await channel.CloseAsync(status, CancellationToken.None); } catch { }
        });
    }

    internal void Report(LogLevel level, IPEndPoint peer, string message) => Log(level, peer, message);
}

/// <summary>SFTP protocol version 3, the one every client speaks.</summary>
internal sealed class SftpSessionHandler(SftpServer server, Stream stream, IPEndPoint peer)
{
    private const int MaxPacket = 1024 * 1024, MaxRead = 128 * 1024, MaxHandles = 64;

    private enum Type : byte { Init = 1, Version = 2, Open = 3, Close = 4, Read = 5, Write = 6, LStat = 7, FStat = 8, SetStat = 9, FSetStat = 10, OpenDir = 11, ReadDir = 12, Remove = 13, MkDir = 14, RmDir = 15, RealPath = 16, Stat = 17, Rename = 18, Status = 101, Handle = 102, Data = 103, Name = 104, Attrs = 105, Extended = 200 }

    private enum Code : uint { Ok = 0, Eof = 1, NoSuchFile = 2, Denied = 3, Failure = 4, Unsupported = 8 }

    private sealed class Open_ : IDisposable
    {
        public FileStream? File;
        public Queue<FileSystemInfo>? Entries;
        public required string Path;
        public bool Writing;
        public void Dispose() => File?.Dispose();
    }

    private readonly Dictionary<string, Open_> _handles = new();
    private int _next;

    public async Task RunAsync()
    {
        try
        {
            var header = new byte[4];
            while (await Fill(header))
            {
                var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header);
                if (length is 0 or > MaxPacket) return;
                var packet = new byte[length];
                if (!await Fill(packet)) return;
                var reply = Handle(new Reader(packet));
                await stream.WriteAsync(reply);
                await stream.FlushAsync();
            }
        }
        finally
        {
            foreach (var h in _handles.Values) h.Dispose();
            _handles.Clear();
        }
    }

    private async Task<bool> Fill(byte[] buffer)
    {
        var done = 0;
        while (done < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(done));
            if (read == 0) return false;
            done += read;
        }
        return true;
    }

    private byte[] Handle(Reader r)
    {
        var type = (Type)r.Byte();
        if (type == Type.Init) return Packet(Type.Version, w => w.UInt(3));
        uint id = 0;
        try
        {
            id = r.UInt();
            switch (type)
            {
                case Type.RealPath:
                {
                    var path = Real(r.Text());
                    return Names(id, [(SharedFolder.Virtual(server.RootDirectory, path), null)]);
                }
                case Type.Stat or Type.LStat:
                {
                    var info = Info(Real(r.Text()));
                    return info is null ? Status(id, Code.NoSuchFile) : Packet(Type.Attrs, w => { w.UInt(id); Attributes(w, info); });
                }
                case Type.FStat:
                {
                    var h = Find(r.Text());
                    h.File?.Flush();
                    return Packet(Type.Attrs, w => { w.UInt(id); Attributes(w, Info(h.Path)!); });
                }
                case Type.Open: return OpenFile(id, r);
                case Type.Close:
                {
                    var key = r.Text();
                    var h = Find(key);
                    _handles.Remove(key);
                    h.Dispose();
                    if (h.File is not null) server.Report(h.Writing ? LogLevel.Success : LogLevel.Send, peer, $"{(h.Writing ? "Received" : "Sent")} {SharedFolder.Virtual(server.RootDirectory, h.Path)}");
                    return Status(id, Code.Ok);
                }
                case Type.Read:
                {
                    var h = Find(r.Text());
                    var offset = (long)r.ULong();
                    var length = (int)Math.Min(r.UInt(), MaxRead);
                    if (h.File is null) return Status(id, Code.Failure);
                    var data = new byte[length];
                    h.File.Position = offset;
                    var read = h.File.Read(data, 0, length);
                    return read == 0 ? Status(id, Code.Eof) : Packet(Type.Data, w => { w.UInt(id); w.Bytes(data.AsSpan(0, read)); });
                }
                case Type.Write:
                {
                    var h = Find(r.Text());
                    var offset = (long)r.ULong();
                    var data = r.Blob();
                    if (h.File is null || !h.Writing) return Status(id, Code.Denied);
                    h.File.Position = offset;
                    h.File.Write(data);
                    return Status(id, Code.Ok);
                }
                case Type.OpenDir:
                {
                    var path = Real(r.Text());
                    if (!Directory.Exists(path)) return Status(id, Code.NoSuchFile);
                    return NewHandle(id, new Open_ { Path = path, Entries = new Queue<FileSystemInfo>(new DirectoryInfo(path).EnumerateFileSystemInfos().Where(f => f.LinkTarget is null).OrderBy(f => f.Name, StringComparer.Ordinal)) });
                }
                case Type.ReadDir:
                {
                    var h = Find(r.Text());
                    if (h.Entries is null) return Status(id, Code.Failure);
                    if (h.Entries.Count == 0) return Status(id, Code.Eof);
                    var batch = new List<(string, FileSystemInfo?)>();
                    while (batch.Count < 100 && h.Entries.TryDequeue(out var entry)) batch.Add((entry.Name, entry));
                    return Names(id, batch);
                }
                case Type.Remove:
                {
                    var path = Writable(r.Text());
                    if (!File.Exists(path)) return Status(id, Code.NoSuchFile);
                    File.Delete(path);
                    server.Report(LogLevel.Warning, peer, $"Deleted {SharedFolder.Virtual(server.RootDirectory, path)}");
                    return Status(id, Code.Ok);
                }
                case Type.MkDir:
                {
                    var path = Writable(r.Text());
                    if (File.Exists(path) || Directory.Exists(path)) return Status(id, Code.Failure);
                    Directory.CreateDirectory(path);
                    return Status(id, Code.Ok);
                }
                case Type.RmDir:
                {
                    var path = Writable(r.Text());
                    if (!Directory.Exists(path)) return Status(id, Code.NoSuchFile);
                    Directory.Delete(path, false);
                    return Status(id, Code.Ok);
                }
                case Type.Rename:
                {
                    var (from, to) = (Writable(r.Text()), Writable(r.Text()));
                    if (File.Exists(to) || Directory.Exists(to)) return Status(id, Code.Failure);
                    if (Directory.Exists(from)) Directory.Move(from, to);
                    else if (File.Exists(from)) File.Move(from, to);
                    else return Status(id, Code.NoSuchFile);
                    return Status(id, Code.Ok);
                }
                // Times and permissions are accepted and left alone, so clients that preserve them still succeed.
                case Type.SetStat: Writable(r.Text()); return Status(id, Code.Ok);
                case Type.FSetStat: Find(r.Text()); return Status(id, server.ReadOnly ? Code.Denied : Code.Ok);
                default: return Status(id, Code.Unsupported);
            }
        }
        catch (UnauthorizedAccessException) { return Status(id, Code.Denied); }
        catch (FileNotFoundException) { return Status(id, Code.NoSuchFile); }
        catch (DirectoryNotFoundException) { return Status(id, Code.NoSuchFile); }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidDataException or KeyNotFoundException or NotSupportedException) { return Status(id, Code.Failure); }
    }

    private byte[] OpenFile(uint id, Reader r)
    {
        var name = r.Text();
        var flags = r.UInt();
        var writing = (flags & 0x1E) != 0; // write, append, create, truncate
        var path = writing ? Writable(name) : Real(name);
        if (Directory.Exists(path)) return Status(id, Code.Failure);
        var mode = !writing ? FileMode.Open
            : (flags & 0x20) != 0 && (flags & 0x08) != 0 ? FileMode.CreateNew
            : (flags & 0x10) != 0 ? ((flags & 0x08) != 0 ? FileMode.Create : FileMode.Truncate)
            : (flags & 0x08) != 0 ? FileMode.OpenOrCreate : FileMode.Open;
        if (!writing && !File.Exists(path)) return Status(id, Code.NoSuchFile);
        if (_handles.Count >= MaxHandles) return Status(id, Code.Failure);
        var access = !writing ? FileAccess.Read : (flags & 0x01) != 0 ? FileAccess.ReadWrite : FileAccess.Write;
        return NewHandle(id, new Open_ { Path = path, Writing = writing, File = new FileStream(path, mode, access, FileShare.Read) });
    }

    private string Real(string name) => SharedFolder.Resolve(server.RootDirectory, name == "." ? "" : name) ?? throw new UnauthorizedAccessException();

    private string Writable(string name)
    {
        if (server.ReadOnly) throw new UnauthorizedAccessException();
        var path = Real(name);
        return SharedFolder.Virtual(server.RootDirectory, path) == "/" ? throw new UnauthorizedAccessException() : path;
    }

    private static FileSystemInfo? Info(string path) => Directory.Exists(path) ? new DirectoryInfo(path) : File.Exists(path) ? new FileInfo(path) : null;

    private Open_ Find(string handle) => _handles[handle];

    private byte[] NewHandle(uint id, Open_ open)
    {
        if (_handles.Count >= MaxHandles) { open.Dispose(); return Status(id, Code.Failure); }
        var key = (++_next).ToString();
        _handles[key] = open;
        return Packet(Type.Handle, w => { w.UInt(id); w.Text(key); });
    }

    private static void Attributes(Writer w, FileSystemInfo info)
    {
        var folder = info is DirectoryInfo;
        w.UInt(0x01 | 0x04 | 0x08); // size, permissions, times
        w.ULong(folder ? 0 : (ulong)((FileInfo)info).Length);
        w.UInt(folder ? 0x41EDu : 0x81A4u); // drwxr-xr-x / -rw-r--r--
        var time = (uint)Math.Clamp(new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds(), 0, uint.MaxValue);
        w.UInt(time);
        w.UInt(time);
    }

    private static byte[] Names(uint id, IReadOnlyList<(string Name, FileSystemInfo? Info)> entries) => Packet(Type.Name, w =>
    {
        w.UInt(id);
        w.UInt((uint)entries.Count);
        foreach (var (name, info) in entries)
        {
            w.Text(name);
            w.Text(info is null ? name : $"{(info is DirectoryInfo ? "drwxr-xr-x" : "-rw-r--r--")} 1 oml oml {(info is FileInfo f ? f.Length : 0),12} {info.LastWriteTime.ToString("MMM dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} {name}");
            if (info is null) w.UInt(0); else Attributes(w, info);
        }
    });

    private static byte[] Status(uint id, Code code) => Packet(Type.Status, w =>
    {
        w.UInt(id);
        w.UInt((uint)code);
        w.Text(code switch { Code.Ok => "OK", Code.Eof => "End of file", Code.NoSuchFile => "No such file", Code.Denied => "Permission denied", Code.Unsupported => "Not supported", _ => "Failed" });
        w.Text("en");
    });

    private static byte[] Packet(Type type, Action<Writer> build)
    {
        var w = new Writer();
        w.Byte(0); w.Byte(0); w.Byte(0); w.Byte(0);
        w.Byte((byte)type);
        build(w);
        var bytes = w.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)(bytes.Length - 4));
        return bytes;
    }

    private sealed class Reader(byte[] data)
    {
        private int _at;
        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > data.Length - _at) throw new InvalidDataException("Short packet.");
            var span = data.AsSpan(_at, count);
            _at += count;
            return span;
        }
        public byte Byte() => Take(1)[0];
        public uint UInt() => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        public ulong ULong() => System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(Take(8));
        public ReadOnlySpan<byte> Blob() => Take(checked((int)UInt()));
        public string Text() => Encoding.UTF8.GetString(Blob());
    }

    private sealed class Writer
    {
        private readonly MemoryStream _s = new();
        public void Byte(byte b) => _s.WriteByte(b);
        public void UInt(uint v) { Span<byte> b = stackalloc byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, v); _s.Write(b); }
        public void ULong(ulong v) { Span<byte> b = stackalloc byte[8]; System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(b, v); _s.Write(b); }
        public void Bytes(ReadOnlySpan<byte> v) { UInt((uint)v.Length); _s.Write(v); }
        public void Text(string v) => Bytes(Encoding.UTF8.GetBytes(v));
        public byte[] ToArray() => _s.ToArray();
    }
}

/// <summary>The older SCP copy protocol ("scp -t" receives, "scp -f" sends), single files, which network devices use.</summary>
internal sealed class ScpHandler(SftpServer server, Stream stream, IPEndPoint peer)
{
    public readonly record struct Command(bool Receive, string Path);

    public static bool TryParse(string command, out Command parsed)
    {
        parsed = default;
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != "scp") return false;
        bool? receive = null;
        var i = 1;
        for (; i < parts.Length && parts[i].StartsWith('-') && parts[i] != "--"; i++)
        {
            if (parts[i].Contains('r')) return false; // whole folders are what SFTP is for
            if (parts[i].Contains('t')) receive = true;
            if (parts[i].Contains('f')) receive = false;
        }
        if (i < parts.Length && parts[i] == "--") i++;
        if (receive is null || i >= parts.Length) return false;
        parsed = new Command(receive.Value, string.Join(' ', parts[i..]).Trim('\'', '"'));
        return true;
    }

    public Task RunAsync(Command command) => command.Receive ? ReceiveAsync(command.Path) : SendAsync(command.Path);

    private async Task SendAsync(string name)
    {
        var path = SharedFolder.Resolve(server.RootDirectory, name);
        if (!await Acknowledged()) return;
        if (path is null || !File.Exists(path)) { await Error("No such file"); return; }
        await using var file = File.OpenRead(path);
        await Line($"C0644 {file.Length} {Path.GetFileName(path)}");
        if (!await Acknowledged()) return;
        await file.CopyToAsync(stream);
        stream.WriteByte(0);
        await stream.FlushAsync();
        if (await Acknowledged()) server.Report(LogLevel.Send, peer, $"Sent {name}");
    }

    private async Task ReceiveAsync(string target)
    {
        if (server.ReadOnly) { await Error("The server is read-only"); return; }
        await Ack();
        var header = await ReadLine();
        while (header is { Length: > 0 } && header[0] == 'T') { await Ack(); header = await ReadLine(); }
        var parts = header?.Split(' ', 3);
        if (parts is not { Length: 3 } || !parts[0].StartsWith('C') || !long.TryParse(parts[1], out var length) || length < 0) { await Error("Only single files are accepted"); return; }
        var path = SharedFolder.Resolve(server.RootDirectory, target is "." or "" ? parts[2] : target);
        if (path is not null && Directory.Exists(path)) path = SharedFolder.Resolve(server.RootDirectory, SharedFolder.Virtual(server.RootDirectory, path) + "/" + Path.GetFileName(parts[2]));
        if (path is null || Directory.Exists(path)) { await Error("That name is not allowed"); return; }
        await using (var file = File.Create(path))
        {
            await Ack();
            var buffer = new byte[64 * 1024];
            for (var left = length; left > 0;)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)));
                if (read == 0) throw new IOException("The upload stopped early.");
                await file.WriteAsync(buffer.AsMemory(0, read));
                left -= read;
            }
        }
        if (!await Acknowledged()) return;
        server.Report(LogLevel.Success, peer, $"Received {SharedFolder.Virtual(server.RootDirectory, path)} ({length:N0} bytes)");
        await Ack();
    }

    private async Task Ack() { stream.WriteByte(0); await stream.FlushAsync(); }

    private async Task Error(string message)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes($"\u0001scp: {message}\n"));
        await stream.FlushAsync();
        server.Report(LogLevel.Warning, peer, message);
    }

    private async Task Line(string text) { await stream.WriteAsync(Encoding.UTF8.GetBytes(text + "\n")); await stream.FlushAsync(); }

    private async Task<bool> Acknowledged()
    {
        var one = new byte[1];
        return await stream.ReadAsync(one) == 1 && one[0] == 0;
    }

    private async Task<string?> ReadLine()
    {
        var text = new List<byte>();
        var one = new byte[1];
        while (text.Count < 4096)
        {
            if (await stream.ReadAsync(one) == 0) return null;
            if (one[0] == '\n') return Encoding.UTF8.GetString(text.ToArray());
            text.Add(one[0]);
        }
        return null;
    }
}
