using System.Text.RegularExpressions;
using Severino.Core.Wsl;

namespace Severino.Tests.Wsl;

/// <summary>The app and the agent are two builds of one protocol: changing one side alone has to fail here.</summary>
public class WslAgentSourceTests
{
    private static readonly string Source = File.ReadAllText(Path.Combine(RepoRoot(), "agent", "tunnel.go"));

    [Fact]
    public void The_agent_speaks_the_protocol_of_the_app()
    {
        Assert.Equal(WslTunnel.Protocol.ToString(), Constant(@"protocol\s*=\s*(\d+)"));
        Assert.Equal(WslTunnel.Magic, Regex.Unescape(Constant("magic\\s*=\\s*\"([^\"]+)\"")));
    }

    private static string Constant(string pattern)
    {
        var match = Regex.Match(Source, @"^\s*" + pattern, RegexOptions.Multiline);
        Assert.True(match.Success, $"agent/tunnel.go has no {pattern}");
        return match.Groups[1].Value;
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", ".."));
}
