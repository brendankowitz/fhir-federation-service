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
/// <para>
/// Only a connection accepted before <see cref="Arm"/> is watched: the one the test warmed or holds open. A connection
/// opened after arming (say, because the pool discarded the warmed one) is relayed untouched, so its prelogin or login
/// reply is never mistaken for the request under test; <see cref="Cut"/> then never completes, and the test must count
/// the round as not exercised rather than pass. The reply modes cut only a SQL batch (<c>0x01</c>) or RPC
/// (<c>0x03</c>) request; any other request passes. <see cref="CutRequest"/> holds the request that was cut, so a test
/// can assert it was the statement under test.
/// </para>
/// </remarks>
internal sealed class TdsCommitCutter : IAsyncDisposable
{
    private const byte TransactionManagerRequest = 0x0E;
    private const ushort CommitTransaction = 7;
    private const int HeaderLength = 8;
    private const byte EndOfMessage = 0x01;
    private const byte SqlBatch = 0x01;
    private const byte RemoteProcedureCall = 0x03;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly IPEndPoint _server;
    private readonly CutMode _mode;
    private readonly List<Socket> _sockets = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _cut = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _rowConsumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _rowConsumedBeforeTheCut;
    private volatile bool _armed;
    private volatile TdsRequest? _cutRequest;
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
        /// Forward the next whole request after arming, whatever it is, then withhold the server's reply until its last
        /// TDS packet (the end-of-message status bit) and drop both sides without forwarding any of it: for an
        /// autocommitted batch, which sends no COMMIT. A complete reply means every statement of the batch ran to its
        /// end, so an autocommitted statement in it committed. Arm only while the relayed connection is idle, so the next
        /// request is the one under test.
        /// </summary>
        AfterNextReplyCompletes,

        /// <summary>
        /// Forward the next whole request after arming, then drop both sides on the first bytes of the server's reply,
        /// forwarding none: the reply may be incomplete, so whether an autocommitted statement in the batch committed is
        /// unknown (a statement can send its OUTPUT rows before it commits). Arm only while the connection is idle.
        /// </summary>
        AfterNextReplyStarts,

        /// <summary>
        /// Forward the next whole request, withhold its reply until its last packet (so an autocommitted statement in it
        /// committed), then deliver only the reply up to the end of its first <c>ROW</c> token, as one packet without the
        /// end-of-message bit, and drop both sides: the client reads that row (an <c>OUTPUT</c> row) and loses the rest.
        /// The reply's first packet must hold that row. The drop waits for the client to report, through
        /// <see cref="OutputRowReadAsync"/>, that it read the row (at most ten seconds; <see cref="RowConsumedBeforeTheCut"/>
        /// says whether it did), so the cut always falls after the row was consumed. Arm only while the connection is idle.
        /// </summary>
        AfterTheFirstRowOfTheNextReply,
    }

    /// <summary>
    /// Completes once a watched connection has been cut. It completes before the sockets close, so a client that has
    /// seen the cut can rely on <c>Cut.IsCompleted</c>.
    /// </summary>
    public Task Cut => _cut.Task;

    /// <summary>The request whose COMMIT or reply was cut, once <see cref="Cut"/> has completed.</summary>
    public TdsRequest? CutRequest => _cutRequest;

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

    /// <summary>Starts watching the connections already open, and only those. Call only while the relayed connection is idle.</summary>
    public void Arm() => _armed = true;

    /// <summary>
    /// Whether, in <see cref="CutMode.AfterTheFirstRowOfTheNextReply"/>, the client reported reading the row before the
    /// relay dropped the connection. False when it never did within ten seconds: the cut then tested nothing about the row.
    /// </summary>
    public bool RowConsumedBeforeTheCut => _rowConsumedBeforeTheCut;

    /// <summary>
    /// The handshake a client calls right after reading the row of <see cref="CutMode.AfterTheFirstRowOfTheNextReply"/>
    /// (as <c>SqlEncryptionCounter.AfterOutputRowRead</c>): once a watched request has been selected, it lets the relay
    /// drop the connection and completes with <see cref="Cut"/>, so the client reads on only after the cut. Before that
    /// (not armed, or the row came on a connection opened after arming, which is never watched) it does nothing, so a
    /// round whose pool replaced the warmed connection runs through uncut instead of waiting for a cut that never comes.
    /// </summary>
    public Task OutputRowReadAsync()
    {
        if (!_armed || _cutRequest is null)
        {
            return Task.CompletedTask;
        }

        _rowConsumed.TrySetResult();
        return Cut;
    }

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

            // A connection accepted once armed was opened after the request under test was meant to go out: relay it untouched.
            bool watched = !_armed;
            var commitForwarded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(() => ClientToServerAsync(client, server, commitForwarded, watched));
            _ = Task.Run(() => ServerToClientAsync(server, client, commitForwarded.Task));
        }
    }

    private async Task ClientToServerAsync(Socket client, Socket server, TaskCompletionSource commitForwarded, bool watched)
    {
        byte[] buffer = new byte[64 * 1024];
        var pending = new List<byte>();
        var request = new List<byte>();
        byte requestType = 0;
        try
        {
            while (true)
            {
                int read = await client.ReceiveAsync(buffer, SocketFlags.None, _stop.Token);
                if (read == 0)
                {
                    return;
                }

                if (!_armed || !watched)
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
                    if (commitForwarded.Task.IsCompleted)
                    {
                        // The request under test has gone; anything after it (an attention, say) passes.
                    }
                    else if (_mode is CutMode.AfterNextReplyCompletes or CutMode.AfterNextReplyStarts or CutMode.AfterTheFirstRowOfTheNextReply)
                    {
                        // The next SQL batch or RPC, whole: on its last packet (end-of-message status bit), its reply is
                        // what is dropped. Any other request passes with its reply.
                        if (request.Count == 0)
                        {
                            requestType = packet[0];
                        }

                        request.AddRange(packet.AsSpan(HeaderLength));
                        if ((packet[1] & EndOfMessage) != 0)
                        {
                            if (requestType is SqlBatch or RemoteProcedureCall)
                            {
                                _cutRequest = new TdsRequest(requestType, [.. request]);
                                commitForwarded.TrySetResult();
                            }

                            request.Clear();
                        }
                    }
                    else if (IsCommit(packet))
                    {
                        _cutRequest = new TdsRequest(TransactionManagerRequest, packet[HeaderLength..]);
                        if (_mode == CutMode.BeforeCommitReachesTheServer)
                        {
                            _cut.TrySetResult();
                            CloseAll();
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
        var withheld = new List<byte>();
        try
        {
            while (true)
            {
                int read = await server.ReceiveAsync(buffer, SocketFlags.None, _stop.Token);
                if (read == 0)
                {
                    return;
                }

                if (!commitForwarded.IsCompleted)
                {
                    await SendAllAsync(client, buffer.AsMemory(0, read));
                    continue;
                }

                // Bytes after COMMIT was forwarded are its reply: the server has committed. After any other request, the
                // first bytes prove nothing; only the reply's last packet does. The client never sees any of them.
                if (_mode is CutMode.AfterCommitReachesTheServer or CutMode.AfterNextReplyStarts
                    || (_mode == CutMode.AfterNextReplyCompletes && EndsAReply(withheld, buffer.AsSpan(0, read))))
                {
                    _cut.TrySetResult();
                    CloseAll();
                    return;
                }

                if (_mode == CutMode.AfterTheFirstRowOfTheNextReply && EndsAReply(withheld, buffer.AsSpan(0, read)))
                {
                    await SendAllAsync(client, UpToTheFirstRow([.. withheld]));

                    // The handshake: drop only once the client has read the row. A client that never reads it leaves
                    // RowConsumedBeforeTheCut false, and the test fails on that rather than pass on an earlier failure.
                    try
                    {
                        await _rowConsumed.Task.WaitAsync(TimeSpan.FromSeconds(10), _stop.Token);
                        _rowConsumedBeforeTheCut = true;
                    }
                    catch (TimeoutException)
                    {
                        _rowConsumedBeforeTheCut = false;
                    }

                    _cut.TrySetResult();
                    CloseAll();
                    return;
                }
            }
        }
        catch (Exception failure) when (failure is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The cut, or the end of the test.
        }
        catch (Exception failure) when (failure is InvalidOperationException or ArgumentException or IndexOutOfRangeException)
        {
            // A reply the relay cannot parse (UpToTheFirstRow): fault Cut, so the test sees the failure rather than a
            // round that never cut, and close the sockets, so the client fails instead of waiting.
            _cut.TrySetException(failure);
            CloseAll();
        }
    }

    // The reply's first packet, cut after the end of its first ROW token and re-framed without the end-of-message bit. The
    // tokens before it are the few a reservation's reply starts with: ENVCHANGE, DONE/DONEPROC/DONEINPROC, COLMETADATA of
    // one bigint column (with or without an empty CEK table) and the ROW itself.
    private static byte[] UpToTheFirstRow(byte[] reply)
    {
        int length = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(2, 2));
        int i = HeaderLength;
        while (i < length)
        {
            switch (reply[i])
            {
                case 0xE3:
                    i += 3 + BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(i + 1, 2));
                    break;
                case 0xFD or 0xFE or 0xFF:
                    i += 13;
                    break;
                case 0x81:
                    // Count 1, optionally an empty CEK table (2 bytes), then user type (4), flags (2), INT8 (0x7F), name.
                    int column = reply[i + 3 + 6] == 0x7F ? i + 3 : i + 5;
                    if (BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(i + 1, 2)) != 1 || reply[column + 6] != 0x7F)
                    {
                        throw new InvalidOperationException("The reply's metadata is not one bigint column.");
                    }

                    i = column + 8 + (reply[column + 7] * 2);
                    break;
                case 0xD1:
                    int end = i + 1 + 8;
                    byte[] cut = reply[..end];
                    cut[1] = 0;
                    BinaryPrimitives.WriteUInt16BigEndian(cut.AsSpan(2, 2), (ushort)end);
                    return cut;
                default:
                    throw new InvalidOperationException($"Unexpected token 0x{reply[i]:x2} before the first row.");
            }
        }

        throw new InvalidOperationException("The reply's first packet holds no row.");
    }

    // Appends reply bytes to the withheld ones and reports whether a whole packet with the end-of-message status bit has
    // arrived. The relay framed from an idle connection, so the withheld bytes start at a packet header.
    private static bool EndsAReply(List<byte> withheld, ReadOnlySpan<byte> received)
    {
        withheld.AddRange(received);
        int offset = 0;
        while (withheld.Count - offset >= HeaderLength)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian([withheld[offset + 2], withheld[offset + 3]]);
            if (length < HeaderLength || withheld.Count - offset < length)
            {
                return false;
            }

            if ((withheld[offset + 1] & EndOfMessage) != 0)
            {
                return true;
            }

            offset += length;
        }

        return false;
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

/// <summary>A whole TDS request the relay cut: its packet type and its payload, packet headers removed.</summary>
internal sealed class TdsRequest(byte type, byte[] payload)
{
    /// <summary>The TDS packet type: <c>0x01</c> SQL batch, <c>0x03</c> RPC, <c>0x0E</c> transaction manager request.</summary>
    public byte Type { get; } = type;

    /// <summary>Whether the request carries <paramref name="text"/>, as SQL text or a string parameter (UTF-16LE).</summary>
    public bool Carries(string text) => payload.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes(text)) >= 0;
}
