using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Severino.Core.Network;

namespace Severino.Core.Wsl;

/// <summary>
/// The Windows end of the tunnel to the agent in a distro (agent/tunnel.go has the other end and
/// the protocol). The agent only says which Severino address an app called;
/// <paramref name="destination"/> says where that goes, so a distro reaches what Severino
/// published and nothing else on this computer.
/// </summary>
/// <param name="destination">Where connections to an endpoint ("127.77.0.5:80") go; null refuses them.</param>
/// <param name="caller">How the request log names this distro.</param>
public sealed class WslTunnel(Stream fromAgent, Stream toAgent, Func<string, IPEndPoint?> destination, string caller, LocalCallers? callers, ILogger logger)
{
    public const string Magic = "\0SEVERINO-TUNNEL\n";
    public const int Protocol = 1;

    /// <summary>What one connection may have in flight each way: a slow one stops there and the others go on.</summary>
    public const int Window = 1024 * 1024;

    private const int HeaderSize = 9;
    private const int MaxData = 64 * 1024;

    /// <summary>What a distro may print before the agent speaks, e.g. from a broken profile.</summary>
    private const int MaxNoise = 64 * 1024;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<uint, Connection> _connections = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly TaskCompletionSource<WslAgentHello> _hello = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private enum Frame : byte
    {
        Hello = 1,
        Config = 2,
        Status = 3,
        Open = 4,
        Data = 5,
        End = 6,
        Reset = 7,
        Credit = 8,
    }

    /// <summary>Completes when the agent answered; faults when it ended before that.</summary>
    public Task<WslAgentHello> Hello => _hello.Task;

    /// <summary>Raised on the reading thread: must not block.</summary>
    public event Action<WslAgentStatus>? StatusReceived;

    public Task ConfigureAsync(WslAgentConfig config) =>
        SendAsync(Frame.Config, 0, JsonSerializer.SerializeToUtf8Bytes(config, JsonSerializerOptions.Web));

    /// <summary>Reads until the agent leaves, then cuts what was open. Never throws for a broken tunnel.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var input = new BufferedStream(fromAgent, 256 * 1024);
            await SkipToMagicAsync(input, cancellationToken);
            var header = new byte[HeaderSize];
            while (await input.ReadAtLeastAsync(header, HeaderSize, throwOnEndOfStream: false, cancellationToken) == HeaderSize)
            {
                var id = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
                var size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5));
                if (size > 16 * 1024 * 1024)
                    throw new InvalidDataException($"Frame of {size} bytes");
                var payload = new byte[size];
                await input.ReadExactlyAsync(payload, cancellationToken);
                Handle((Frame)header[0], id, payload);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException or ObjectDisposedException)
        {
            if (!cancellationToken.IsCancellationRequested)
                logger.LogInformation("The tunnel to {Caller} ended: {Error}", caller, ex.Message);
        }
        finally
        {
            _hello.TrySetException(new EndOfStreamException());
            _ = _hello.Task.Exception; // observed: nobody may be waiting any more
            foreach (var connection in _connections.Values)
                connection.Abort();
        }
    }

    private static async Task SkipToMagicAsync(Stream input, CancellationToken cancellationToken)
    {
        var magic = Encoding.ASCII.GetBytes(Magic);
        var one = new byte[1];
        for (int matched = 0, read = 0; matched < magic.Length; read++)
        {
            if (read > MaxNoise)
                throw new InvalidDataException("The agent did not introduce itself");
            await input.ReadExactlyAsync(one, cancellationToken);
            // The magic starts with its only NUL, so a mismatch can only start over.
            matched = one[0] == magic[matched] ? matched + 1 : one[0] == magic[0] ? 1 : 0;
        }
    }

    private void Handle(Frame frame, uint id, byte[] payload)
    {
        switch (frame)
        {
            case Frame.Hello:
                _hello.TrySetResult(JsonSerializer.Deserialize<WslAgentHello>(payload, JsonSerializerOptions.Web)!);
                break;
            case Frame.Status:
                StatusReceived?.Invoke(JsonSerializer.Deserialize<WslAgentStatus>(payload, JsonSerializerOptions.Web)!);
                break;
            case Frame.Open:
                var opened = new Connection(this, id);
                _connections[id] = opened;
                _ = opened.RunAsync(Encoding.ASCII.GetString(payload));
                break;
            case Frame.Data when _connections.TryGetValue(id, out var connection):
                connection.Receive(payload);
                break;
            case Frame.End when _connections.TryGetValue(id, out var connection):
                connection.EndOfData();
                break;
            case Frame.Reset when _connections.TryGetValue(id, out var connection):
                connection.Abort();
                break;
            case Frame.Credit when payload.Length == 4 && _connections.TryGetValue(id, out var connection):
                connection.AddCredit(BinaryPrimitives.ReadInt32BigEndian(payload));
                break;
            case Frame.Data or Frame.End or Frame.Reset or Frame.Credit:
                break; // closed here a moment ago
            default:
                throw new InvalidDataException($"Unknown frame {frame}");
        }
    }

    /// <summary>A write that fails means the agent left; the reader finds out and ends the tunnel.</summary>
    private async Task SendAsync(Frame frame, uint id, ReadOnlyMemory<byte> payload)
    {
        var message = new byte[HeaderSize + payload.Length];
        message[0] = (byte)frame;
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(1), id);
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(5), (uint)payload.Length);
        payload.CopyTo(message.AsMemory(HeaderSize));
        await _writing.WaitAsync();
        try
        {
            await toAgent.WriteAsync(message);
            await toAgent.FlushAsync();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>One connection an app in the distro made, and the one made here for it.</summary>
    private sealed class Connection(WslTunnel tunnel, uint id)
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true, SingleWriter = true });
        private readonly SemaphoreSlim _creditAdded = new(0);
        private readonly CancellationTokenSource _gone = new();
        private int _credit = Window;
        private int _queued;

        public void Receive(byte[] data)
        {
            if (Interlocked.Add(ref _queued, data.Length) > Window)
                throw new InvalidDataException("The agent ignored the window");
            _incoming.Writer.TryWrite(data);
        }

        public void EndOfData() => _incoming.Writer.TryComplete();

        public void AddCredit(int bytes)
        {
            Interlocked.Add(ref _credit, bytes);
            _creditAdded.Release();
        }

        /// <summary>The app is gone, or the tunnel.</summary>
        public void Abort() => _gone.Cancel();

        public async Task RunAsync(string endpoint)
        {
            var clean = false;
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                if (tunnel.Destination(endpoint) is not { } target)
                    return;
                // Bound first: the other end may ask who is calling as soon as it accepts.
                socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                using var caller = tunnel.Register(((IPEndPoint)socket.LocalEndPoint!).Port);
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_gone.Token))
                {
                    timeout.CancelAfter(ConnectTimeout);
                    await socket.ConnectAsync(target, timeout.Token);
                }
                var directions = new[] { ToWindowsAsync(socket), ToDistroAsync(socket) };
                // One broken direction takes the other with it.
                foreach (var direction in directions)
                    _ = direction.ContinueWith(_ => _gone.Cancel(), CancellationToken.None, TaskContinuationOptions.NotOnRanToCompletion, TaskScheduler.Default);
                await Task.WhenAll(directions);
                clean = true;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
            finally
            {
                tunnel._connections.TryRemove(id, out _);
                if (!clean)
                {
                    socket.LingerState = new(true, 0); // the server sees a reset, as the app did
                    await tunnel.SendAsync(Frame.Reset, id, default);
                }
            }
        }

        private async Task ToWindowsAsync(Socket socket)
        {
            var consumed = 0;
            await foreach (var data in _incoming.Reader.ReadAllAsync(_gone.Token))
            {
                for (var sent = 0; sent < data.Length;)
                    sent += await socket.SendAsync(data.AsMemory(sent), SocketFlags.None, _gone.Token);
                Interlocked.Add(ref _queued, -data.Length);
                consumed += data.Length;
                if (consumed >= Window / 4)
                {
                    var credit = new byte[4];
                    BinaryPrimitives.WriteInt32BigEndian(credit, consumed);
                    await tunnel.SendAsync(Frame.Credit, id, credit);
                    consumed = 0;
                }
            }
            socket.Shutdown(SocketShutdown.Send);
        }

        private async Task ToDistroAsync(Socket socket)
        {
            var buffer = new byte[MaxData];
            while (true)
            {
                int credit;
                while ((credit = Volatile.Read(ref _credit)) <= 0)
                    await _creditAdded.WaitAsync(_gone.Token);
                var read = await socket.ReceiveAsync(buffer.AsMemory(0, Math.Min(credit, buffer.Length)), SocketFlags.None, _gone.Token);
                if (read == 0)
                    break;
                Interlocked.Add(ref _credit, -read);
                await tunnel.SendAsync(Frame.Data, id, buffer.AsMemory(0, read));
            }
            await tunnel.SendAsync(Frame.End, id, default);
        }
    }

    private IPEndPoint? Destination(string endpoint) => destination(endpoint);

    private IDisposable? Register(int port) => callers?.Register(port, caller);
}
