using Severino.Core.Configuration;
using Severino.Proxy;

namespace Severino.App.Services;

/// <summary>What "Testar endereço" needs to know about the running app.</summary>
public sealed class AddressTests(ConfigService config, ProxyServer proxy, ProxyCoordinator coordinator, SystemProxy windowsProxy)
{
    public AddressTester Tester { get; } = new();

    public AddressFacts Facts() => new(config.Current, coordinator.IsPaused, proxy.Status, proxy.HttpsStatus, windowsProxy.Read());
}
