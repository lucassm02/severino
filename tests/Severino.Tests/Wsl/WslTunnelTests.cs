using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Severino.Core.Network;
using Severino.Core.Wsl;

namespace Severino.Tests.Wsl;

public sealed class WslTunnelTests : IDisposable
{
    private readonly TcpListener _server = new(IPAddress.Loopback, 0);
    private readonly LocalCallers _callers = new();

    public WslTunnelTests() => _server.Start();

    public void Dispose() => _server.Dispose();

    private (WslTunnel Tunnel, Task Run) Connect(FakeAgent agent)
    {
        var tunnel = new WslTunnel(agent.FromAgent, agent.ToAgent, e => e == "127.77.0.5:80" ? (IPEndPoint)_server.LocalEndpoint : null,
            "WSL (Ubuntu)", _callers, NullLogger.Instance);
        return (tunnel, tunnel.RunAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Bytes_go_both_ways_and_a_half_close_leaves_the_other_way_open()
    {
        var agent = new FakeAgent();
        Connect(agent);
        await agent.SendAsync(FakeAgent.Open, 7, "127.77.0.5:80");
        await agent.SendAsync(FakeAgent.Data, 7, "hello");
        await agent.SendAsync(FakeAgent.End, 7);

        using var client = await _server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("WSL (Ubuntu)", _callers.Of(client.Client.RemoteEndPoint));
        using var reader = new StreamReader(client.GetStream(), Encoding.ASCII, leaveOpen: true);
        Assert.Equal("hello", await reader.ReadToEndAsync());
        await client.GetStream().WriteAsync("answer"u8.ToArray());
        client.Client.Shutdown(SocketShutdown.Send);

        var data = await agent.NextAsync();
        Assert.Equal((FakeAgent.Data, 7u, "answer"), (data.Type, data.Id, Encoding.ASCII.GetString(data.Payload)));
        Assert.Equal(FakeAgent.End, (await agent.NextAsync()).Type);
    }

    [Fact]
    public async Task An_address_severino_did_not_publish_is_refused()
    {
        var agent = new FakeAgent();
        Connect(agent);

        await agent.SendAsync(FakeAgent.Open, 1, "127.0.0.1:22");

        Assert.Equal((FakeAgent.Reset, 1u), ((await agent.NextAsync()) is var f ? (f.Type, f.Id) : default));
        Assert.False(_server.Pending());
    }

    [Fact]
    public async Task A_server_that_is_down_resets_the_connection()
    {
        var agent = new FakeAgent();
        Connect(agent);
        _server.Stop();

        await agent.SendAsync(FakeAgent.Open, 1, "127.77.0.5:80");

        Assert.Equal(FakeAgent.Reset, (await agent.NextAsync()).Type);
    }

    [Fact]
    public async Task A_slow_app_stops_at_the_window_without_holding_the_others()
    {
        var agent = new FakeAgent();
        Connect(agent);
        await agent.SendAsync(FakeAgent.Open, 1, "127.77.0.5:80");
        using var slow = await _server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        _ = slow.GetStream().WriteAsync(new byte[3 * WslTunnel.Window]).AsTask();

        var received = 0;
        while (received < WslTunnel.Window)
            received += (await agent.NextAsync()).Payload.Length;
        Assert.Equal(WslTunnel.Window, received);

        await agent.SendAsync(FakeAgent.Open, 2, "127.77.0.5:80");
        using var other = await _server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await other.GetStream().WriteAsync("hi"u8.ToArray());
        Assert.Equal(2u, (await agent.NextAsync()).Id); // nothing more from the slow one

        var credit = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(credit, 1000);
        await agent.SendAsync(FakeAgent.Credit, 1, credit);
        var more = await agent.NextAsync();
        Assert.Equal((1u, 1000), (more.Id, more.Payload.Length));
    }

    [Fact]
    public async Task What_the_distro_prints_first_is_skipped_and_the_end_cuts_open_connections()
    {
        var agent = new FakeAgent(noise: "welcome to the distro\n\0SEVER");
        var (tunnel, run) = Connect(agent);
        Assert.Equal("1.2.3", (await tunnel.Hello.WaitAsync(TimeSpan.FromSeconds(10))).Version);
        await agent.SendAsync(FakeAgent.Open, 1, "127.77.0.5:80");
        using var client = await _server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));

        agent.Die("");

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<IOException>(() => client.GetStream().ReadExactlyAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }
}

public sealed class WslAgentScriptTests
{
    [Fact]
    public void The_chain_matches_the_one_the_agent_names()
    {
        // FNV-1a 32 of "foobar", from the algorithm's published test vectors.
        Assert.Equal("SEVERINO-bf9cf968", WslAgentScript.Chain("foobar"));
    }

    [Fact]
    public void Scripts_have_lf_only_and_clean_what_older_versions_wrote()
    {
        foreach (var script in new[] { WslAgentScript.Prepare("Ubuntu"), WslAgentScript.Remove("Ubuntu"), WslAgentScript.Install("abc") })
            Assert.DoesNotContain('\r', script);
        var remove = WslAgentScript.Remove("Ubuntu");
        Assert.Contains("-D OUTPUT -j SEVERINO 2>", remove);
        Assert.Contains("-D POSTROUTING -j SEVERINO-POST 2>", remove);
        Assert.Contains("rm -f /opt/severino/severino-agent ", remove);
    }

    [Fact]
    public void Notes_from_wsl_itself_are_not_the_agents_words()
    {
        Assert.Equal("no root", WslAgentHost.Clean("wsl: localhostForwarding has no effect\r\nno root\r\n"));
    }
}
