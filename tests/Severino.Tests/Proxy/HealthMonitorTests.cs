using System.Net;
using System.Net.Sockets;
using Severino.Core.Configuration;
using Severino.Proxy;

namespace Severino.Tests.Proxy;

public sealed class HealthMonitorTests
{
    [Fact]
    public async Task Reports_target_going_up_and_down()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var route = new RouteEntry { Domain = "a.sev", Target = $"http://127.0.0.1:{port}" };

        await using var monitor = new HealthMonitor(TimeSpan.FromMilliseconds(100));
        var changes = new List<RouteHealth>();
        monitor.Changed += (_, h) => { lock (changes) changes.Add(h); };
        monitor.Update([route]);
        monitor.Start();

        await WaitUntil(() => monitor.IsUp(route.Id) == true);
        listener.Stop();
        await WaitUntil(() => monitor.IsUp(route.Id) == false);

        lock (changes)
            Assert.Equal([new RouteHealth(route.Id, true), new RouteHealth(route.Id, false)], changes);
    }

    [Fact]
    public async Task Localhost_target_listening_on_ipv6_only_is_up()
    {
        var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Start();
        try
        {
            var route = new RouteEntry { Domain = "a.sev", Target = $"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}" };
            await using var monitor = new HealthMonitor(TimeSpan.FromMilliseconds(100));
            monitor.Update([route]);

            await WaitUntil(() => monitor.IsUp(route.Id) == true);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Localhost_target_listening_on_ipv4_only_is_up_within_the_timeout()
    {
        // "localhost" resolves to ::1 first; a refused ::1 must not eat the 1 s budget.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            // A busy machine can use up the second by itself; a ::1 that eats it would do so every time.
            var up = false;
            for (var attempt = 0; attempt < 5 && !up; attempt++)
                up = await HealthMonitor.CanConnectAsync("localhost", port, CancellationToken.None);

            Assert.True(up);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task A_service_is_up_only_when_every_port_answers_and_says_which_does_not()
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        var service = Service(false, (5672, first), (15672, second));
        await using var monitor = new HealthMonitor(TimeSpan.FromMilliseconds(100));
        monitor.Update([], [service]);
        monitor.Start();
        await WaitUntil(() => monitor.IsUp(service.Id) == true);

        second.Stop();

        await WaitUntil(() => monitor.IsUp(service.Id) == false);
        Assert.Equal([15672], monitor.DownPorts(service.Id));
        first.Stop();
        await WaitUntil(() => monitor.DownPorts(service.Id).Count == 0); // all down: just down
        Assert.False(monitor.IsUp(service.Id));
    }

    [Fact]
    public async Task A_port_forward_that_accepts_and_hangs_up_is_down()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        // As kubectl does when the pod does not answer.
        var hangUp = Task.Run(async () =>
        {
            while (true)
                (await listener.AcceptTcpClientAsync()).Dispose();
        });
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Assert.True(await HealthMonitor.CanConnectAsync("127.0.0.1", port, CancellationToken.None));
        Assert.False(await HealthMonitor.HoldsConnectionAsync("127.0.0.1", port, CancellationToken.None));

        listener.Stop();
        await hangUp.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [Fact]
    public async Task A_port_forward_that_stays_open_is_up()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var service = Service(true, (5432, listener));
        await using var monitor = new HealthMonitor(TimeSpan.FromHours(1));

        monitor.Update([], [service]);

        await WaitUntil(() => monitor.IsUp(service.Id) == true);
    }

    private static ServiceRoute Service(bool forwarded, params (int Port, TcpListener Target)[] ports) => new()
    {
        Names = ["fila"],
        Address = "127.77.0.2",
        PortForward = forwarded,
        Ports = [.. ports.Select(p => new ServicePort { Port = p.Port, TargetHost = "127.0.0.1", TargetPort = ((IPEndPoint)p.Target.LocalEndpoint).Port })],
    };

    [Fact]
    public async Task Disabled_routes_are_not_checked()
    {
        var route = new RouteEntry { Domain = "a.sev", Target = "http://127.0.0.1:1", Enabled = false };
        await using var monitor = new HealthMonitor(TimeSpan.FromMilliseconds(50));
        monitor.Update([route]);
        monitor.Start();

        await Task.Delay(300);

        Assert.Null(monitor.IsUp(route.Id));
    }

    [Fact]
    public async Task Disposing_twice_is_harmless()
    {
        var monitor = new HealthMonitor();
        monitor.Start();

        await monitor.DisposeAsync();
        await monitor.DisposeAsync();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 60 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }
}
