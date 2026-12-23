using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Severino.Core.Wsl;

namespace Severino.Tests.Wsl;

/// <summary>Plays the agent's end of the tunnel (agent/tunnel.go) in memory. Answers every config with everything listening.</summary>
public sealed class FakeAgent : IWslAgentLink
{
    public const byte Open = 4, Data = 5, End = 6, Reset = 7, Credit = 8;

    private readonly Pipe _toWindows = new();
    private readonly Pipe _toAgent = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly TaskCompletionSource<string> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stream _out;

    public FakeAgent(string noise = "", int protocol = WslTunnel.Protocol)
    {
        _out = _toWindows.Writer.AsStream();
        FromAgent = _toWindows.Reader.AsStream();
        ToAgent = _toAgent.Writer.AsStream();
        _ = RunAsync(noise, protocol);
    }

    public Stream FromAgent { get; }
    public Stream ToAgent { get; }
    public Task<string> Ended => _ended.Task;

    public List<WslAgentConfig> Configs { get; } = [];

    /// <summary>Everything but configs: type, connection, payload.</summary>
    public System.Threading.Channels.Channel<(byte Type, uint Id, byte[] Payload)> Frames { get; } = System.Threading.Channels.Channel.CreateUnbounded<(byte, uint, byte[])>();

    public Func<WslAgentConfig, WslAgentStatus> Answer { get; set; } = c => new(true, c.Names.Count, []);

    public bool StoppedFromHere { get; private set; }

    public Task StopAsync(TimeSpan limit)
    {
        StoppedFromHere = true;
        Die("");
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The distro stopped, or the agent broke.</summary>
    public void Die(string said)
    {
        _ended.TrySetResult(said);
        _toWindows.Writer.Complete();
    }

    public async Task SendAsync(byte type, uint id, byte[] payload)
    {
        var frame = new byte[9 + payload.Length];
        frame[0] = type;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1), id);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(5), (uint)payload.Length);
        payload.CopyTo(frame, 9);
        await _writing.WaitAsync();
        try
        {
            await _out.WriteAsync(frame);
            await _out.FlushAsync();
        }
        finally
        {
            _writing.Release();
        }
    }

    public Task SendAsync(byte type, uint id, string text = "") => SendAsync(type, id, Encoding.ASCII.GetBytes(text));

    public async Task<(byte Type, uint Id, byte[] Payload)> NextAsync() => await Frames.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    private async Task RunAsync(string noise, int protocol)
    {
        await _out.WriteAsync(Encoding.ASCII.GetBytes(noise + WslTunnel.Magic));
        await SendAsync(1, 0, JsonSerializer.SerializeToUtf8Bytes(new WslAgentHello(protocol, "1.2.3"), JsonSerializerOptions.Web));
        var input = _toAgent.Reader.AsStream();
        var header = new byte[9];
        while (await input.ReadAtLeastAsync(header, 9, throwOnEndOfStream: false) == 9)
        {
            var payload = new byte[BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5))];
            await input.ReadExactlyAsync(payload);
            if (header[0] != 2)
            {
                Frames.Writer.TryWrite((header[0], BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1)), payload));
                continue;
            }
            var config = JsonSerializer.Deserialize<WslAgentConfig>(payload, JsonSerializerOptions.Web)!;
            lock (Configs)
                Configs.Add(config);
            await SendAsync(3, 0, JsonSerializer.SerializeToUtf8Bytes(Answer(config), JsonSerializerOptions.Web));
        }
    }
}

/// <summary>Starts a <see cref="FakeAgent"/> per call, or fails with <see cref="Error"/>.</summary>
public sealed class FakeAgentHost : IWslAgentHost
{
    public List<(string Distro, FakeAgent Agent)> Started { get; } = [];
    public string? Error { get; set; }
    public Func<FakeAgent> Create { get; set; } = () => new FakeAgent();
    public int Attempts { get; private set; }

    public Task<IWslAgentLink> StartAsync(string distro, CancellationToken cancellationToken)
    {
        Attempts++;
        if (Error is not null)
            throw new WslAgentException(Error);
        var agent = Create();
        lock (Started)
            Started.Add((distro, agent));
        return Task.FromResult<IWslAgentLink>(agent);
    }
}
