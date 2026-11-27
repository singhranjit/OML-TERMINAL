using OmlTerminal.Core.Models;

namespace OmlTerminal.Core.Tests;

public class OmlLabNodeReadyToConnectTests
{
    private static OmlLabNode Node(string status, OmlConsoleType type, int? consolePort = null, int? rdpPort = null, int? vncWsPort = null) =>
        new("id", "N", "router", "tmpl", status, type, consolePort, null, vncWsPort, rdpPort);

    [Fact]
    public void StoppedNode_IsNeverReadyRegardlessOfPorts()
        => Assert.False(Node("stopped", OmlConsoleType.Telnet, consolePort: 2001).IsReadyToConnect);

    [Fact]
    public void RunningTelnetWithoutConsolePort_IsNotReady()
        => Assert.False(Node("running", OmlConsoleType.Telnet).IsReadyToConnect);

    [Fact]
    public void RunningTelnetWithConsolePort_IsReady()
        => Assert.True(Node("running", OmlConsoleType.Telnet, consolePort: 2001).IsReadyToConnect);

    [Fact]
    public void RunningRdpNeedsRdpPortSpecifically()
    {
        Assert.False(Node("running", OmlConsoleType.Rdp, consolePort: 2001).IsReadyToConnect); // wrong port field
        Assert.True(Node("running", OmlConsoleType.Rdp, rdpPort: 13391).IsReadyToConnect);
    }

    [Fact]
    public void RunningVncNeedsVncWsPortSpecifically()
    {
        Assert.False(Node("running", OmlConsoleType.Vnc, consolePort: 2001).IsReadyToConnect);
        Assert.True(Node("running", OmlConsoleType.Vnc, vncWsPort: 6915).IsReadyToConnect);
    }

    [Fact]
    public void ConsoleTypeNone_IsNeverReady()
        => Assert.False(Node("running", OmlConsoleType.None).IsReadyToConnect);
}

public class OmlLabsClientRealShapeTests
{
    // Shape captured from a live OML Labs: running IOSv reports console_type "html5" with an INTERNAL console_port and the
    // externally reachable raw port in telnet_port; bridges report console_type "none".
    private const string Json = """
    [
      {"id":"a","name":"Cisco IOSv1","node_type":"router","device_template":"cisco-iosv","status":"running","console_port":5001,"telnet_port":15001,"vnc_port":5900,"vnc_ws_port":6900,"rdp_port":null,"console_type":"html5"},
      {"id":"b","name":"Bridge","node_type":"bridge","device_template":"bridge","status":"running","console_port":null,"telnet_port":null,"vnc_port":null,"vnc_ws_port":null,"rdp_port":null,"console_type":"none"},
      {"id":"c","name":"Stopped","node_type":"firewall","device_template":"x","status":"stopped","console_port":null,"telnet_port":null,"vnc_port":null,"vnc_ws_port":null,"rdp_port":null,"console_type":"html5"}
    ]
    """;

    [Fact]
    public async Task Html5Console_IsConnectableAsTelnet_OnTheTelnetPort()
    {
        using var listener = new System.Net.HttpListener();
        int port; { var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start(); port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); }
        listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
        var serve = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var bytes = System.Text.Encoding.UTF8.GetBytes(Json);
            ctx.Response.ContentType = "application/json"; ctx.Response.OutputStream.Write(bytes); ctx.Response.Close();
        });
        using var client = new OmlLabsClient();
        var nodes = await client.GetNodesAsync(new OmlLabLink($"http://127.0.0.1:{port}", "lab", "Lab", "tok", "oml-labs"));
        await serve;

        var ios = nodes[0];
        Assert.Equal(OmlConsoleType.Telnet, ios.ConsoleType);
        Assert.True(ios.Connectable);
        Assert.True(ios.IsReadyToConnect);
        Assert.Equal(15001, ios.TelnetEndpointPort); // not the internal 5001
        Assert.False(nodes[1].Connectable);          // bridge: no console
        Assert.True(nodes[2].Connectable);
        Assert.False(nodes[2].IsReadyToConnect);     // stopped
    }

    [Fact]
    public void OlderPlatformWithoutTelnetPort_FallsBackToConsolePort()
        => Assert.Equal(2001, new OmlLabNode("i", "n", "router", "t", "running", OmlConsoleType.Telnet, 2001, null, null, null).TelnetEndpointPort);
}
