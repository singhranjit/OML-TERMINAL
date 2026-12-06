using System.Net;
using System.Net.Sockets;
using OmlTerminal.Core.NetTools;
using OmlTerminal.Core.Services;
using OmlTerminal.Core.Snmp;

namespace OmlTerminal.Core.Tests;

public sealed class ProbeTests
{
    private static int FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    [Theory]
    [InlineData("00:11:22:aa:bb:cc")]
    [InlineData("00-11-22-AA-BB-CC")]
    [InlineData("0011.22aa.bbcc")]
    public void WakeOnLan_ReadsTheUsualMacStyles(string mac)
    {
        var packet = WakeOnLan.MagicPacket(WakeOnLan.ParseMac(mac));
        Assert.Equal(102, packet.Length);
        Assert.Equal(new byte[] { 0xFF, 0, 0x11, 0x22 }, new[] { packet[5], packet[6], packet[7], packet[8] });
        Assert.Throws<FormatException>(() => WakeOnLan.ParseMac("00:11:22"));
    }

    private static byte[] V2(byte pdu, string trap) => Ber.Sequence(Ber.Integer(1), Ber.Octets("public"), Ber.Seq(pdu, Ber.Integer(7), Ber.Integer(0), Ber.Integer(0),
        Ber.Sequence(Ber.Sequence(Ber.Oid("1.3.6.1.6.3.1.1.4.1.0"), Ber.Oid(trap)), Ber.Sequence(Ber.Oid("1.3.6.1.2.1.2.2.1.2.4"), Ber.Octets("Gi0/3")))));

    [Fact]
    public void Traps_V2cAndInform()
    {
        var trap = SnmpTrapServer.Decode(V2(0xA7, "1.3.6.1.6.3.1.1.5.3"));
        Assert.Equal(("v2c", "linkDown"), (trap.Version, trap.Kind));
        Assert.Equal(("ifDescr.4", "Gi0/3"), trap.Details[0]);
        Assert.Null(trap.Acknowledgement);
        var inform = V2(0xA6, "1.3.6.1.6.3.1.1.5.4");
        var ack = SnmpTrapServer.Decode(inform).Acknowledgement!;
        Assert.Equal(inform.Length, ack.Length);
        Assert.Equal(1, inform.Zip(ack).Count(p => p.First != p.Second));
        Assert.Contains((byte)SnmpType.Response, ack);
    }

    [Fact]
    public void Traps_V1_AndRubbish()
    {
        var packet = Ber.Sequence(Ber.Integer(0), Ber.Octets("public"), Ber.Seq(0xA4, Ber.Oid("1.3.6.1.4.1.9.1.1"), Ber.Tlv(SnmpType.IpAddress, [10, 0, 0, 1]),
            Ber.Integer(2), Ber.Integer(0), Ber.Tlv(SnmpType.TimeTicks, [1]), Ber.Sequence()));
        var trap = SnmpTrapServer.Decode(packet);
        Assert.Equal(("v1", "linkDown", "10.0.0.1"), (trap.Version, trap.Kind, trap.Details[0].Value));
        Assert.ThrowsAny<Exception>(() => SnmpTrapServer.Decode([1, 2, 3, 4]));
        Assert.Throws<FormatException>(() => SnmpTrapServer.Decode(packet[..^3]));
    }

    [Fact]
    public async Task Ntp_AgainstTheBuiltInTimeServer()
    {
        var port = FreeUdpPort();
        using var server = new SntpServer("127.0.0.1", port);
        server.Start();
        var r = await NtpClient.QueryAsync("127.0.0.1", port, TimeSpan.FromSeconds(5));
        Assert.True(r.Synchronised);
        Assert.InRange(r.OffsetMilliseconds, -500, 500);
        await Assert.ThrowsAnyAsync<Exception>(() => NtpClient.QueryAsync("127.0.0.1", FreeUdpPort(), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task Radius_SilenceIsReportedAsSuch() => await Assert.ThrowsAnyAsync<Exception>(() =>
        RadiusClient.AuthenticateAsync("127.0.0.1", FreeUdpPort(), "s", "u", "p", TimeSpan.FromMilliseconds(300), 1));
}
