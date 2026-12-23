namespace Severino.Core.Wsl;

/// <summary>What the agent listens for in the distro ("127.77.0.5:80") and the names that lead there.</summary>
public sealed record WslAgentConfig(IReadOnlyList<string> Endpoints, IReadOnlyList<WslAgentName> Names);

public sealed record WslAgentName(string Name, string Address);

/// <param name="Protocol">Has to be <see cref="WslTunnel.Protocol"/>.</param>
public sealed record WslAgentHello(int Protocol, string Version);

/// <param name="Redirect">
/// False when the distro has no usable iptables: the agent then holds the ports themselves, and an
/// app there cannot open one of them on 0.0.0.0.
/// </param>
/// <param name="Names">Names now in the distro's /etc/hosts.</param>
public sealed record WslAgentStatus(bool Redirect, int Names, IReadOnlyList<WslAgentRefusal> Refused, string? Error = null)
{
    /// <summary>The agent's words for an address the agent of another distro holds, serving this one too (agent/front.go).</summary>
    public const string HeldByAnother = "held by the Severino agent of another distro";
}

public sealed record WslAgentRefusal(string Endpoint, string Error);
