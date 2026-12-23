using System.Text;

namespace Severino.Core.Wsl;

/// <summary>
/// Shell scripts, run as root inside a WSL distro, that prepare it for the agent and clean up
/// after it. While it runs, the agent itself keeps the names in <c>/etc/hosts</c> and its nat
/// rules, and takes both out when it leaves; these are for when it could not, and for what
/// Severino 0.7 and older wrote.
/// </summary>
public static class WslAgentScript
{
    public const string AgentPath = "/opt/severino/severino-agent";

    /// <summary>nat chains and the saved route_localnet of Severino 0.7 and older, which sent each port straight to its target.</summary>
    private const string OldChain = "SEVERINO";
    private const string OldPostChain = "SEVERINO-POST";
    private const string OldLocalnet = "/run/severino-route_localnet";

    /// <summary>The nat chain of the agent in <paramref name="distro"/>: "SEVERINO-" and the FNV-1a hash of its name, as in agent/nat.go.</summary>
    public static string Chain(string distro)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(distro))
            hash = unchecked((hash ^ b) * 16777619u);
        return $"SEVERINO-{hash:x8}";
    }

    /// <summary>Cleans leftovers and prints the machine, the kernel and the installed agent's SHA-256 ("-" without one).</summary>
    public static string Prepare(string distro) => Clean(distro) + $$"""
        found=-
        [ -f {{AgentPath}} ] && found=$(sha256sum {{AgentPath}} | cut -d' ' -f1)
        echo "$(uname -m) $(uname -r) $found"

        """.Replace("\r\n", "\n");

    /// <summary>Takes the agent from stdin. It only replaces the old one once it arrived whole.</summary>
    public static string Install(string sha256) => $$"""
        set -e
        umask 022
        mkdir -p /opt/severino
        cat > {{AgentPath}}.new
        [ "$(sha256sum {{AgentPath}}.new | cut -d' ' -f1)" = {{sha256}} ] || { rm -f {{AgentPath}}.new; echo 'the agent did not arrive whole' >&2; exit 3; }
        chmod 755 {{AgentPath}}.new
        mv -f {{AgentPath}}.new {{AgentPath}}
        """.Replace("\r\n", "\n");

    /// <summary>Leaves the distro as it was before Severino, agent included.</summary>
    public static string Remove(string distro) => Clean(distro) + $"rm -f {AgentPath} {AgentPath}.new\nrmdir /opt/severino 2>/dev/null\nexit 0\n";

    private static string Clean(string distro)
    {
        var script = new StringBuilder("""
            if grep -q '^[[:space:]]*# >>> Severino' /etc/hosts; then
              hosts=$(mktemp) && awk '
                /^[ \t]*# >>> Severino/ { inblock = 1; next }
                inblock { if ($0 ~ /^[ \t]*# <<< Severino/) inblock = 0; next }
                { print }
              ' /etc/hosts > "$hosts" && cat "$hosts" > /etc/hosts
              rm -f "$hosts"
            fi
            if command -v iptables >/dev/null 2>&1; then

            """.Replace("\r\n", "\n"));
        foreach (var (chain, hook) in new[] { (Chain(distro), "OUTPUT"), (OldChain, "OUTPUT"), (OldPostChain, "POSTROUTING") })
        {
            script.Append($"  while iptables -w -t nat -D {hook} -j {chain} 2>/dev/null; do :; done\n");
            script.Append($"  iptables -w -t nat -F {chain} 2>/dev/null; iptables -w -t nat -X {chain} 2>/dev/null\n");
        }
        script.Append("fi\n");
        script.Append($"if [ -e {OldLocalnet} ]; then sysctl -qw net.ipv4.conf.all.route_localnet=$(cat {OldLocalnet}); rm -f {OldLocalnet}; fi\n");
        return script.ToString();
    }
}
