using System.Collections.Concurrent;
using System.Net;

namespace Severino.Core.Network;

/// <summary>
/// Who is behind a loopback connection made by Severino itself on behalf of someone else. The WSL
/// tunnel connects from 127.0.0.1 like any Windows app; this is how the request log can still say
/// the call came from a distro.
/// </summary>
public sealed class LocalCallers
{
    private readonly ConcurrentDictionary<int, string> _byPort = new();

    /// <summary>Connections from 127.0.0.1:<paramref name="port"/> are <paramref name="caller"/>'s, until disposed.</summary>
    public IDisposable Register(int port, string caller)
    {
        _byPort[port] = caller;
        return new Registration(this, port, caller);
    }

    public string? Of(IPAddress? address, int port) =>
        address is not null && IPAddress.IsLoopback(address) ? _byPort.GetValueOrDefault(port) : null;

    public string? Of(EndPoint? remote) => remote is IPEndPoint ip ? Of(ip.Address, ip.Port) : null;

    private sealed class Registration(LocalCallers owner, int port, string caller) : IDisposable
    {
        // Only its own: Windows may have given the port to another connection already.
        public void Dispose() => owner._byPort.TryRemove(new(port, caller));
    }
}
