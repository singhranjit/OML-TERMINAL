using System.Net;
using System.Net.Sockets;
using System.Text;
using OmlTerminal.Core.Snmp;

namespace OmlTerminal.Core.Services;

public sealed record SnmpTrap(string Version, string Community, string Kind, IReadOnlyList<(string Name, string Value)> Details, byte[]? Acknowledgement);

/// <summary>Receives SNMP v1 and v2c traps and informs (informs are acknowledged). SNMPv3 is not decoded.</summary>
public sealed class SnmpTrapServer(string bindAddress = "0.0.0.0", int port = 162) : NetworkServiceBase
{
    private const string TrapOid = "1.3.6.1.6.3.1.1.4.1.0", UpTime = "1.3.6.1.2.1.1.3.0";

    private static readonly (string Oid, string Name)[] Known =
    [
        ("1.3.6.1.6.3.1.1.5.1", "coldStart"), ("1.3.6.1.6.3.1.1.5.2", "warmStart"), ("1.3.6.1.6.3.1.1.5.3", "linkDown"),
        ("1.3.6.1.6.3.1.1.5.4", "linkUp"), ("1.3.6.1.6.3.1.1.5.5", "authenticationFailure"), ("1.3.6.1.4.1.9.9.43.2.0.1", "ciscoConfigChanged"),
        ("1.3.6.1.2.1.15.7.1", "bgpEstablished"), ("1.3.6.1.2.1.15.7.2", "bgpBackwardTransition"), ("1.3.6.1.2.1.14.16.2.2", "ospfNbrStateChange"),
        ("1.3.6.1.2.1.2.2.1.1.", "ifIndex"), ("1.3.6.1.2.1.2.2.1.2.", "ifDescr"), ("1.3.6.1.2.1.2.2.1.3.", "ifType"),
        ("1.3.6.1.2.1.2.2.1.7.", "ifAdminStatus"), ("1.3.6.1.2.1.2.2.1.8.", "ifOperStatus"), ("1.3.6.1.2.1.31.1.1.1.1.", "ifName"),
        ("1.3.6.1.4.1.9.2.2.1.1.20.", "reason"),
    ];

    private static readonly string[] Generic = ["coldStart", "warmStart", "linkDown", "linkUp", "authenticationFailure", "egpNeighborLoss"];

    private UdpClient? _socket;

    public override string Name => "SNMP trap receiver";

    protected override void OnStart()
    {
        _socket = new UdpClient(new IPEndPoint(IPAddress.Parse(bindAddress), port));
        Log(LogLevel.Info, "", $"Listening for SNMP traps on {bindAddress}:{port}");
        _ = Task.Run(ReceiveLoopAsync);
    }

    protected override void OnStop()
    {
        try { _socket?.Dispose(); } catch { }
        _socket = null;
    }

    private async Task ReceiveLoopAsync()
    {
        var socket = _socket;
        while (KeepRunning && socket is not null)
        {
            UdpReceiveResult packet;
            try { packet = await socket.ReceiveAsync(); }
            catch (SocketException) when (KeepRunning) { continue; }
            catch { break; }
            try
            {
                var trap = Decode(packet.Buffer);
                if (trap.Acknowledgement is { } reply) await socket.SendAsync(reply, packet.RemoteEndPoint);
                Log(LogLevel.Receive, packet.RemoteEndPoint, $"{trap.Version} {trap.Kind}: {string.Join("; ", trap.Details.Select(d => $"{d.Name}={d.Value}"))}");
            }
            catch (Exception e) when (e is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException)
            {
                Log(LogLevel.Warning, packet.RemoteEndPoint, "A packet that is not an SNMP v1 or v2c trap: " + e.Message);
            }
        }
    }

    public static SnmpTrap Decode(byte[] packet)
    {
        var r = new Ber.Reader(packet);
        r.Enter();
        var version = r.ReadInteger();
        if (version is not (0 or 1)) throw new FormatException("SNMPv3 is not supported.");
        var community = Encoding.UTF8.GetString(r.ReadOctets());
        var pduStart = r.Position;
        var (tag, _, _) = r.Enter();
        var details = new List<(string, string)>();

        if (tag == 0xA4) // v1 trap
        {
            var enterprise = Value(ref r);
            var agent = Value(ref r);
            var generic = r.ReadInteger();
            var specific = r.ReadInteger();
            Value(ref r); // time stamp
            var kind = generic is >= 0 and <= 5 ? Generic[generic] : Translate($"{enterprise}.0.{specific}");
            details.Add(("agent", agent.ToString()));
            foreach (var (oid, value) in Bindings(ref r)) details.Add((Translate(oid), value));
            return new SnmpTrap("v1", community, kind, details, null);
        }
        if (tag is not (0xA6 or 0xA7)) throw new FormatException("Not a trap or inform.");
        r.ReadInteger();
        r.ReadInteger();
        r.ReadInteger();
        var name = "trap";
        foreach (var (oid, value) in Bindings(ref r))
        {
            if (oid == TrapOid) name = Translate(value);
            else if (oid != UpTime) details.Add((Translate(oid), value));
        }
        byte[]? acknowledgement = null;
        if (tag == 0xA6)
        {
            // An inform is acknowledged by sending its own content back as a response.
            acknowledgement = (byte[])packet.Clone();
            acknowledgement[pduStart] = SnmpType.Response;
        }
        return new SnmpTrap("v2c", community, tag == 0xA6 ? name + " (inform)" : name, details, acknowledgement);
    }

    private static SnmpValue Value(ref Ber.Reader r)
    {
        var (tag, start, length) = r.Next();
        return new SnmpValue(tag, r.Slice(start, length).ToArray());
    }

    private static List<(string Oid, string Value)> Bindings(ref Ber.Reader r)
    {
        var list = new List<(string, string)>();
        r.Enter();
        while (r.More && list.Count < 64)
        {
            r.Enter();
            var oid = Value(ref r);
            list.Add((oid.ToString(), Value(ref r).ToString()));
        }
        return list;
    }

    private static string Translate(string oid)
    {
        foreach (var (known, name) in Known)
            if (known.EndsWith('.') ? oid.StartsWith(known, StringComparison.Ordinal) : oid == known)
                return known.EndsWith('.') ? $"{name}.{oid[known.Length..]}" : name;
        return oid;
    }
}
