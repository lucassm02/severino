using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Severino.Core.Discovery;
using Severino.Core.Resources;

namespace Severino.Core.Wsl;

/// <summary>Why the agent could not start in a distro, ready to show.</summary>
public sealed class WslAgentException(string message) : Exception(message);

/// <summary>A running agent: its two ends, and how it finished.</summary>
public interface IWslAgentLink : IAsyncDisposable
{
    Stream FromAgent { get; }

    Stream ToAgent { get; }

    /// <summary>Completes when the agent is gone, with what it said about it (empty when nothing).</summary>
    Task<string> Ended { get; }

    /// <summary>Asks the agent to clean up and leave, by closing its input; kills it past <paramref name="limit"/>.</summary>
    Task StopAsync(TimeSpan limit);
}

public interface IWslAgentHost
{
    /// <summary>Puts this version's agent in <paramref name="distro"/>, if it is not there yet, and starts it. Starts the distro if it is stopped.</summary>
    /// <exception cref="WslAgentException">It could not.</exception>
    Task<IWslAgentLink> StartAsync(string distro, CancellationToken cancellationToken);
}

/// <summary>
/// Runs the agent through <c>wsl.exe -d distro -u root</c>: its stdin and stdout are the tunnel,
/// so there is no port to open, no firewall, and it leaves with Severino. The binary goes in
/// through stdin too, since a distro may not mount the Windows drives.
/// </summary>
/// <param name="binaries">Folder with severino-agent-amd64 and severino-agent-arm64.</param>
public sealed class WslAgentHost(IWslShell shell, string binaries) : IWslAgentHost
{
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromSeconds(30);

    public async Task<IWslAgentLink> StartAsync(string distro, CancellationToken cancellationToken)
    {
        var asked = await shell.RunAsRootAsync(distro, WslAgentScript.Prepare(distro), cancellationToken);
        if (asked.TimedOut)
            throw new WslAgentException(Strings.WslAgent_NoAnswer);
        if (!asked.Succeeded)
            throw new WslAgentException(string.Format(Strings.WslAgent_Failed, Said(asked.Error, asked.ExitCode)));

        // "x86_64 5.15.0-microsoft-standard-WSL2 <sha256 or ->"
        var answer = asked.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (answer.Length != 3)
            throw new WslAgentException(string.Format(Strings.WslAgent_Failed, asked.Output.Trim()));
        if (answer[1].EndsWith("-Microsoft", StringComparison.Ordinal))
            throw new WslAgentException(Strings.WslAgent_Wsl1);
        var binary = answer[0] switch
        {
            "x86_64" => "severino-agent-amd64",
            "aarch64" => "severino-agent-arm64",
            var other => throw new WslAgentException(string.Format(Strings.WslAgent_Architecture, other)),
        };
        var path = Path.Combine(binaries, binary);
        if (!File.Exists(path))
            throw new WslAgentException(Strings.WslAgent_Missing);
        var content = await File.ReadAllBytesAsync(path, cancellationToken);
        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        if (answer[2] != hash)
            await InstallAsync(distro, content, hash, cancellationToken);

        return Link.Start(distro, [WslAgentScript.AgentPath, "run", distro]);
    }

    private static async Task InstallAsync(string distro, byte[] content, string hash, CancellationToken cancellationToken)
    {
        await using var link = Link.Start(distro, ["sh", "-c", WslAgentScript.Install(hash)]);
        try
        {
            await link.ToAgent.WriteAsync(content, cancellationToken);
            link.ToAgent.Close();
        }
        catch (IOException)
        {
            // It gave up before the end; its stderr says why.
        }
        try
        {
            await link.Ended.WaitAsync(InstallTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new WslAgentException(Strings.WslAgent_NoAnswer);
        }
        if (link.ExitCode != 0)
            throw new WslAgentException(string.Format(Strings.WslAgent_Failed, Said(await link.Ended, link.ExitCode)));
    }

    private static string Said(string error, int exitCode) => Clean(error) is { Length: > 0 } said ? said : $"exit {exitCode}";

    /// <summary>Without the notes wsl.exe itself writes about .wslconfig, which start with "wsl: ".</summary>
    internal static string Clean(string error) =>
        string.Join(" ", error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => !l.StartsWith("wsl: ", StringComparison.Ordinal)));

    private sealed class Link : IWslAgentLink
    {
        private readonly Process _process;

        private Link(Process process)
        {
            _process = process;
            Ended = EndedAsync();
        }

        public Stream FromAgent => _process.StandardOutput.BaseStream;

        public Stream ToAgent => _process.StandardInput.BaseStream;

        public Task<string> Ended { get; }

        public int ExitCode { get; private set; } = -1;

        public static Link Start(string distro, IReadOnlyList<string> command)
        {
            var start = new ProcessStartInfo("wsl.exe")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8,
            };
            start.Environment["WSL_UTF8"] = "1";
            foreach (var argument in (string[])["-d", distro, "-u", "root", "--cd", "/", "--exec", .. command])
                start.ArgumentList.Add(argument);
            var process = new Process { StartInfo = start };
            try
            {
                process.Start();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                process.Dispose();
                throw new WslAgentException(ex.Message);
            }
            ChildProcesses.EndWithSeverino(process);
            return new Link(process);
        }

        public async Task StopAsync(TimeSpan limit)
        {
            try
            {
                _process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // Gone already.
            }
            try
            {
                await Ended.WaitAsync(limit);
            }
            catch (TimeoutException)
            {
                Kill();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!Ended.IsCompleted)
                Kill();
            await Ended;
            _process.Dispose();
        }

        private void Kill()
        {
            try
            {
                _process.Kill();
            }
            catch (InvalidOperationException)
            {
                // Ended in between.
            }
        }

        private async Task<string> EndedAsync()
        {
            var error = await _process.StandardError.ReadToEndAsync();
            await _process.WaitForExitAsync();
            ExitCode = _process.ExitCode;
            return Clean(error);
        }
    }
}
