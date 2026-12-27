using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// A loopback TCP relay between one SqlClient connection and SQL Server that, once armed, cuts the connection at its
/// COMMIT: either after the server has received and answered it (the commit happened, the client never hears), or
/// before it reaches the server (the commit never happened, the client cannot tell). It is a test tool, not a seam:
/// the product code under test talks to SQL Server through it exactly as it would directly.
/// </summary>
/// <remarks>
/// <para>
/// The relayed connection uses <c>Encrypt=Optional</c>, so only the login is encrypted and every later TDS message is
/// plain. Until <see cref="Arm"/> the relay copies bytes untouched, login included. The test arms it while the connection
/// is idle (between requests), so the next client byte starts a TDS packet and framing is exact from there.
/// </para>
/// <para>
/// The COMMIT is recognised structurally, never by text or byte count: a TDS packet of type <c>0x0E</c> (transaction
/// manager request) whose request type, read after its ALL_HEADERS block, is <c>TM_COMMIT_XACT</c> (7). That is the
/// request <see cref="SqlTransaction.Commit()"/> sends; a SQL batch containing the word COMMIT never matches.
/// </para>
/// </remarks>
internal sealed class TdsCommitCutter : IAsyncDisposable
{
    private const byte TransactionManagerRequest = 0x0E;
    private const ushort CommitTransaction = 7;
    private const int HeaderLength = 8;
    private const byte EndOfMessage = 0x01;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly IPEndPoint _server;
    private readonly CutMode _mode;
    private readonly List<Socket> _sockets = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _cut = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _armed;
    private Task? _accepting;

    private TdsCommitCutter(IPEndPoint server, CutMode mode)
    {
        _server = server;
        _mode = mode;
    }

    /// <summary>Where the cut lands.</summary>
    public enum CutMode
    {
        /// <summary>Forward COMMIT, wait for the server's reply, then drop both sides without forwarding it.</summary>
        AfterCommitReachesTheServer,

        /// <summary>Drop both sides instead of forwarding COMMIT.</summary>
        BeforeCommitReachesTheServer,

        /// <summary>
        /// Forward the next whole request after arming, whatever it is, wait for the server's reply, then drop both sides
        /// without forwarding it: for an autocommitted statement, which sends no COMMIT. Arm only while the relayed
        /// connection is idle, so the next request is the one under test.
        /// </summary>
        AfterNextRequestReachesTheServer,
    }

    /// <summary>Completes once the connection has been cut at a COMMIT.</summary>
    public Task Cut => _cut.Task;

    /// <summary>Starts a relay to the SQL Server named by <paramref name="connectionString"/>.</summary>
    public static TdsCommitCutter Start(string connectionString, CutMode mode)
    {
        string[] parts = new SqlConnectionStringBuilder(connectionString).DataSource.Split(',');
        var cutter = new TdsCommitCutter(new IPEndPoint(IPAddress.Parse(parts[0]), int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)), mode);
        cutter._listener.Start();
        cutter._accepting = cutter.AcceptAsync();
        return cutter;
    }

    /// <summary>
    /// Rewrites <paramref name="connectionString"/> to connect through the relay with only the login encrypted, unpooled
    /// unless <paramref name="pooled"/>: a pooled connection, opened and returned once, lets a test arm the relay while that
    /// connection is idle before code that opens its own connection reuses it.
    /// </summary>
    public string Through(string connectionString, bool pooled = false) => new SqlConnectionStringBuilder(connectionString)
    {
        DataSource = $"127.0.0.1,{((IPEndPoint)_listener.LocalEndpoint).Port}",
        Encrypt = SqlConnectionEncryptOption.Optional,
        Pooling = pooled,
        MaxPoolSize = pooled ? 1 : 100,
        ConnectRetryCount = 0,
    }.ConnectionString;

    /// <summary>Starts watching for COMMIT. Call only while the relayed connection is idle.</summary>
    public void Arm() => _armed = true;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        _listener.Dispose();
        CloseAll();
        if (_accepting is not null)
        {
            try
            {
                await _accepting;
            }
            catch (Exception failure) when (failure is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Stopping the listener ends the accept loop.
            }
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client = await _listener.AcceptSocketAsync(_stop.Token);
            var server = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await server.ConnectAsync(_server, _stop.Token);
            client.NoDelay = true;
            lock (_sockets)
            {
                _sockets.Add(client);
                _sockets.Add(server);
            }

            var commitForwarded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(() => ClientToServerAsync(client, server, commitForwarded));
            _ = Task.Run(() => ServerToClientAsync(server, client, commitForwarded.Task));
        }
    }

    private async Task ClientToServerAsync(Socket client, Socket server, TaskCompletionSource commitForwarded)
    {
        byte[] buffer = new byte[64 * 1024];
        var pending = new List<byte>();
        try
        {
            while (true)
            {
                int read = await client.ReceiveAsync(buffer, SocketFlags.None, _stop.Token);
                if (read == 0)
                {
                    return;
                }

                if (!_armed)
                {
                    await SendAllAsync(server, buffer.AsMemory(0, read));
                    continue;
                }

                // Armed: frame whole TDS packets and inspect each before it goes on.
                pending.AddRange(buffer.AsSpan(0, read));
                while (pending.Count >= HeaderLength)
                {
                    int length = BinaryPrimitives.ReadUInt16BigEndian([pending[2], pending[3]]);
                    if (pending.Count < length)
                    {
                        break;
                    }

                    byte[] packet = [.. pending.GetRange(0, length)];
                    pending.RemoveRange(0, length);
                    if (_mode == CutMode.AfterNextRequestReachesTheServer)
                    {
                        // The last packet of the next request (end-of-message status bit): its reply is what is dropped.
                        if ((packet[1] & EndOfMessage) != 0)
                        {
                            commitForwarded.TrySetResult();
                        }
                    }
                    else if (IsCommit(packet))
                    {
                        if (_mode == CutMode.BeforeCommitReachesTheServer)
                        {
                            CloseAll();
                            _cut.TrySetResult();
                            return;
                        }

                        commitForwarded.TrySetResult();
                    }

                    await SendAllAsync(server, packet);
                }
            }
        }
        catch (Exception failure) when (failure is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The cut, or the end of the test.
        }
    }

    private async Task ServerToClientAsync(Socket server, Socket client, Task commitForwarded)
    {
        byte[] buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                int read = await server.ReceiveAsync(buffer, SocketFlags.None, _stop.Token);
                if (read == 0)
                {
                    return;
                }

                // Bytes after COMMIT was forwarded are its reply: the server has committed. The client never sees them.
                if (_mode is CutMode.AfterCommitReachesTheServer or CutMode.AfterNextRequestReachesTheServer && commitForwarded.IsCompleted)
                {
                    CloseAll();
                    _cut.TrySetResult();
                    return;
                }

                await SendAllAsync(client, buffer.AsMemory(0, read));
            }
        }
        catch (Exception failure) when (failure is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The cut, or the end of the test.
        }
    }

    // A transaction manager request whose request type, after its ALL_HEADERS block, is TM_COMMIT_XACT.
    private static bool IsCommit(byte[] packet)
    {
        if (packet[0] != TransactionManagerRequest || packet.Length < HeaderLength + 4)
        {
            return false;
        }

        int allHeaders = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(HeaderLength, 4));
        int requestType = HeaderLength + allHeaders;
        return allHeaders >= 4 && packet.Length >= requestType + 2
            && BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(requestType, 2)) == CommitTransaction;
    }

    private static async Task SendAllAsync(Socket socket, ReadOnlyMemory<byte> data)
    {
        while (!data.IsEmpty)
        {
            int sent = await socket.SendAsync(data, SocketFlags.None);
            data = data[sent..];
        }
    }

    private void CloseAll()
    {
        lock (_sockets)
        {
            foreach (Socket socket in _sockets)
            {
                try
                {
                    socket.Close(timeout: 0);
                }
                catch (ObjectDisposedException)
                {
                    // Already closed.
                }
            }

            _sockets.Clear();
        }
    }
}
