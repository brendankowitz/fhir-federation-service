using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql;
using Ignixa.Federation.Placement.Sql.Ledger;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// DO NOT MERGE: diagnostics for the lost-reply counter test. Each round repeats that test's scenario through an
/// instrumented relay on a fresh pool and logs the TDS traffic, the swallowed SqlClient error and the counter's state,
/// then classifies a round whose lost block is not counted. A second test checks, with no relay, that every grant is
/// visible to an independent locking read at once. Nothing here asserts; the log is the evidence.
/// </summary>
public sealed class CounterDiagnosticsTests(SqlServerContainer sql)
{
    private const int Rounds = 300;
    private const int RoundsPerDatabase = 5;
    private static readonly string LogPath = Environment.GetEnvironmentVariable("IGNIXA_DIAG_LOG") ?? Path.Combine(Path.GetTempPath(), "counter-diag.log");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LostReplyRounds_AreLoggedAndClassified()
    {
        using var log = new DiagLog(LogPath);
        using var errors = new SqlErrorListener(log);
        var verdicts = new Dictionary<string, int>(StringComparer.Ordinal);
        int failed = 0;
        int failedOnFreshDatabase = 0;

        // Like the original test, whose round 0 failed: a freshly migrated and provisioned database every few rounds.
        for (int first = 0; first < Rounds; first += RoundsPerDatabase)
        {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync("INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (1, 0);");
        for (int round = first; round < first + RoundsPerDatabase; round++)
        {
            log.Line($"===== round {round} (round {round % RoundsPerDatabase} on its database) =====");
            long before = await LockingReadAsync(db, log);
#pragma warning disable CA2000 // disposed by await using; the analyzer misreads the nested loop
            await using var relay = DiagRelay.Start(db.ConnectionString, log);
#pragma warning restore CA2000
            var relayed = new SqlEncryptionCounter(relay.Through(db.ConnectionString));
            EncryptionReservation warm = await relayed.ReserveAsync(1, 8, Ct);
            log.Line($"warm-up: {warm.Status} {warm.Count}");
            relay.Arm();
            log.Line("armed");
            var sealing = new ReplayFactSealing(new TestReplayFactProtector(), relayed, blockSize: 8);
            errors.Round = round;
            Exception? taker = null;
            try
            {
                using EncryptionAllotment unexpected = await sealing.TakeAsync(1, Ct);
                log.Line("taker: UNEXPECTED allotment");
            }
#pragma warning disable CA1031 // diagnostics: record whatever the taker saw
            catch (Exception e)
#pragma warning restore CA1031
            {
                taker = e;
                log.Line($"taker: {e.GetType().Name}");
            }

            bool cut = await Task.WhenAny(relay.Cut, Task.Delay(TimeSpan.FromSeconds(30), Ct)) == relay.Cut;
            log.Line($"cut observed: {cut}");
            RoundState state = await StateAsync(db, log, "immediately");
            long expected = before + 16;
            bool counted = state.Locking == expected && state.Plain == expected;
            RoundState later = state;
            if (!counted)
            {
                await Task.Delay(1000, Ct);
                later = await StateAsync(db, log, "after 1s");
            }

            log.Line($"before={before} expected={expected} plain={state.Plain} locking={state.Locking} plain1s={later.Plain} locking1s={later.Locking} counted={counted}");
            if (!counted)
            {
                failed++;
                if (round % RoundsPerDatabase == 0)
                {
                    failedOnFreshDatabase++;
                }

                foreach (string verdict in Classify(relay, state, later))
                {
                    verdicts[verdict] = verdicts.GetValueOrDefault(verdict) + 1;
                    log.Line($"VERDICT round {round}: {verdict}");
                }
            }
        }

        }

        log.Line($"===== SUMMARY: {failed} of {Rounds} rounds not counted ({failedOnFreshDatabase} of them the first round on a fresh database) =====");
        foreach ((string verdict, int count) in verdicts)
        {
            log.Line($"  {verdict}: {count}");
        }
    }

    [Fact]
    public async Task EveryGrant_IsVisibleToAnIndependentLockingReadAtOnce()
    {
        using var log = new DiagLog(LogPath);
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync("INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (1, 0);");
        var counter = new SqlEncryptionCounter(new SqlConnectionStringBuilder(db.ConnectionString) { MaxPoolSize = 3 }.ConnectionString);
        int violations = 0;
        int grants = 0;

        await Parallel.ForEachAsync(Enumerable.Range(0, 500), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct }, async (_, token) =>
        {
            EncryptionReservation reservation = await counter.ReserveAsync(1, 8, token);
            Interlocked.Increment(ref grants);
            long locking = await db.ScalarAsync<long>("SELECT [Reserved] FROM [ledger].[EncryptionCounter] WITH (READCOMMITTEDLOCK) WHERE [KeyVersion] = 1;");
            if (reservation.Status != EncryptionReservationStatus.Granted || locking < reservation.Count)
            {
                Interlocked.Increment(ref violations);
                log.Line($"GRANT NOT VISIBLE: {reservation.Status} {reservation.Count}, locking read {locking}");
            }
        });

        long final = await db.ScalarAsync<long>("SELECT [Reserved] FROM [ledger].[EncryptionCounter] WITH (READCOMMITTEDLOCK) WHERE [KeyVersion] = 1;");
        log.Line($"===== PRODUCT CHECK: {grants} grants, {violations} not visible to an immediate locking read, final {final} (expected {500 * 8}) =====");
    }

    private static IEnumerable<string> Classify(DiagRelay relay, RoundState state, RoundState later)
    {
        DiagRelay.Exchange? first = relay.FirstArmedExchange;
        if (first is null)
        {
            yield return "(?) no request after arming was seen";
            yield break;
        }

        if (relay.AcceptedAfterArming > 0 || first.RequestType != 0x01 || !first.RequestText.Contains("UPDATE [ledger].[EncryptionCounter]", StringComparison.Ordinal))
        {
            yield return $"(a) first request after arming is not the reservation: type 0x{first.RequestType:x2}, accepted after arming {relay.AcceptedAfterArming}, text '{first.RequestText}'";
        }

        if (first.Tokens.Any(t => t.StartsWith("ERROR", StringComparison.Ordinal)))
        {
            yield return "(b) the reply holds an ERROR";
        }

        if (!first.ReplyEndedWithFinalDone)
        {
            yield return "(c) the packet taken as end of message does not end with a final DONE";
        }

        if (state.Plain < state.Locking || later.Plain < later.Locking)
        {
            yield return $"(d) plain read older than locking read: {state.Plain} < {state.Locking}";
        }

        if (first.Tokens.Any(t => t.Contains("BeginTransaction", StringComparison.Ordinal)) && !first.Tokens.Any(t => t.Contains("CommitTransaction", StringComparison.Ordinal))
            || state.OpenTransactions > 0)
        {
            yield return $"(e) PRODUCT: no autocommit (begin without commit in the reply, or {state.OpenTransactions} open transactions on the counter session)";
        }

        if (state.LockingBlocked)
        {
            yield return "(e?) the locking read was blocked: an uncommitted change was held";
        }
    }

    private static async Task<long> LockingReadAsync(TestDatabase db, DiagLog log)
    {
        long value = await db.ScalarAsync<long>("SELECT [Reserved] FROM [ledger].[EncryptionCounter] WITH (READCOMMITTEDLOCK) WHERE [KeyVersion] = 1;");
        log.Line($"locking read: {value}");
        return value;
    }

    private static async Task<RoundState> StateAsync(TestDatabase db, DiagLog log, string when)
    {
        var state = new RoundState();
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        state.Plain = await ScalarAsync(connection, "SELECT [Reserved] FROM [ledger].[EncryptionCounter] WHERE [KeyVersion] = 1;");
        try
        {
            state.Locking = await ScalarAsync(connection, "SET LOCK_TIMEOUT 3000; SELECT [Reserved] FROM [ledger].[EncryptionCounter] WITH (READCOMMITTEDLOCK) WHERE [KeyVersion] = 1;");
        }
        catch (SqlException e) when (e.Number == 1222)
        {
            state.LockingBlocked = true;
            state.Locking = -1;
        }

        long trancount = await ScalarAsync(connection, "SELECT CAST(@@TRANCOUNT AS bigint);");
        long xactState = await ScalarAsync(connection, "SELECT CAST(XACT_STATE() AS bigint);");
        log.Line($"[{when}] plain={state.Plain} locking={(state.LockingBlocked ? "BLOCKED" : state.Locking.ToString(CultureInfo.InvariantCulture))} fresh @@TRANCOUNT={trancount} XACT_STATE={xactState}");
        try
        {
            await using var sessions = new SqlCommand(
                """
                SELECT s.session_id, ISNULL(s.program_name, '(null)'), ISNULL(s.status, '(null)'), s.open_transaction_count, CAST(ISNULL(t.transaction_id, 0) AS bigint), ISNULL(t.transaction_state, -1), ISNULL(t.name, '')
                FROM sys.dm_exec_sessions s
                LEFT JOIN sys.dm_tran_session_transactions st ON st.session_id = s.session_id
                LEFT JOIN sys.dm_tran_active_transactions t ON t.transaction_id = st.transaction_id
                WHERE s.database_id = DB_ID() AND s.session_id <> @@SPID;
                """,
                connection);
            await using SqlDataReader rows = await sessions.ExecuteReaderAsync(Ct);
            while (await rows.ReadAsync(Ct))
            {
                int open = rows.GetInt32(3);
                string program = rows.GetString(1);
                if (program.Contains("encryption counter", StringComparison.OrdinalIgnoreCase))
                {
                    state.OpenTransactions += open;
                }

                log.Line($"[{when}]   session {rows.GetInt16(0)} '{program}' {rows.GetString(2)} open_tx={open} tx={rows.GetInt64(4)} state={rows.GetInt32(5)} name='{rows.GetString(6)}'");
            }
        }
        catch (SqlException e)
        {
            log.Line($"[{when}]   DMV not visible: {e.Number} {e.Message}");
        }

        return state;
    }

    private static async Task<long> ScalarAsync(SqlConnection connection, string text)
    {
#pragma warning disable CA2100 // constant diagnostic statements
        await using var command = new SqlCommand(text, connection);
#pragma warning restore CA2100
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture);
    }

    private sealed class RoundState
    {
        public long Plain { get; set; }

        public long Locking { get; set; }

        public bool LockingBlocked { get; set; }

        public int OpenTransactions { get; set; }
    }

    /// <summary>Appends timestamped lines to the diagnostic log, shared by every test in the run.</summary>
    internal sealed class DiagLog : IDisposable
    {
        private static readonly object Gate = new();
        private readonly StreamWriter _writer;

        public DiagLog(string path)
        {
            lock (Gate)
            {
                _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            }
        }

        public void Line(string text)
        {
            string line = $"{DateTime.UtcNow:HH:mm:ss.fff} {text}";
            lock (Gate)
            {
                _writer.WriteLine(line);
            }

            Console.WriteLine(line);
        }

        public void Dispose() => _writer.Dispose();
    }

    /// <summary>Logs the SqlException SqlClient raises inside the product, which the product turns into a payload-free 503.</summary>
    private sealed class SqlErrorListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly DiagLog _log;
        private readonly List<IDisposable> _subscriptions = [];

        public SqlErrorListener(DiagLog log)
        {
            _log = log;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public int Round { get; set; } = -1;

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                lock (_subscriptions)
                {
                    _subscriptions.Add(value.Subscribe(this));
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (!value.Key.Contains("Error", StringComparison.Ordinal) || value.Value is null)
            {
                return;
            }

            object? exception = value.Value.GetType().GetProperty("Exception")?.GetValue(value.Value);
            string detail = exception switch
            {
                SqlException e => $"SqlException number={e.Number} class={e.Class} state={e.State} message='{e.Message}'",
                Exception e => $"{e.GetType().Name} message='{e.Message}'",
                _ => "(no exception)",
            };
            _log.Line($"sqlclient {value.Key} (round {Round}): {detail}");
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            lock (_subscriptions)
            {
                foreach (IDisposable subscription in _subscriptions)
                {
                    subscription.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// A copy of TdsCommitCutter's AfterNextReplyCompletes mode that logs, once armed, every client and server TDS
    /// packet, parses each server message's token stream, and records the first exchange after arming.
    /// </summary>
    internal sealed class DiagRelay : IAsyncDisposable
    {
        private const int HeaderLength = 8;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly IPEndPoint _server;
        private readonly DiagLog _log;
        private readonly List<Socket> _sockets = [];
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _cut = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _armed;
        private Task? _accepting;
        private int _accepted;

        private DiagRelay(IPEndPoint server, DiagLog log)
        {
            _server = server;
            _log = log;
        }

        public Task Cut => _cut.Task;

        public int AcceptedAfterArming { get; private set; }

        public Exchange? FirstArmedExchange { get; private set; }

        public static DiagRelay Start(string connectionString, DiagLog log)
        {
            string[] parts = new SqlConnectionStringBuilder(connectionString).DataSource.Split(',');
            var relay = new DiagRelay(new IPEndPoint(IPAddress.Parse(parts[0]), int.Parse(parts[1], CultureInfo.InvariantCulture)), log);
            relay._listener.Start();
            relay._accepting = relay.AcceptAsync();
            return relay;
        }

        public string Through(string connectionString) => new SqlConnectionStringBuilder(connectionString)
        {
            DataSource = $"127.0.0.1,{((IPEndPoint)_listener.LocalEndpoint).Port}",
            Encrypt = SqlConnectionEncryptOption.Optional,
            Pooling = true,
            MaxPoolSize = 1,
            ConnectRetryCount = 0,
        }.ConnectionString;

        public void Arm() => _armed = true;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            _listener.Dispose();
            CloseAll();
            try
            {
                if (_accepting is not null)
                {
                    await _accepting;
                }
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }

            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                Socket client = await _listener.AcceptSocketAsync(_stop.Token);
                int number = Interlocked.Increment(ref _accepted);
                if (_armed)
                {
                    AcceptedAfterArming++;
                }

                _log.Line($"relay: accepted connection #{number} (armed={_armed})");
                var server = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await server.ConnectAsync(_server, _stop.Token);
                client.NoDelay = true;
                lock (_sockets)
                {
                    _sockets.Add(client);
                    _sockets.Add(server);
                }

                var exchange = new Exchange(number);
                _ = Task.Run(() => ClientToServerAsync(client, server, exchange));
                _ = Task.Run(() => ServerToClientAsync(server, client, exchange));
            }
        }

        private async Task ClientToServerAsync(Socket client, Socket server, Exchange exchange)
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
                        _log.Line($"relay #{exchange.Connection}: client closed");
                        return;
                    }

                    if (!_armed)
                    {
                        await SendAllAsync(server, buffer.AsMemory(0, read));
                        continue;
                    }

                    pending.AddRange(buffer.AsSpan(0, read));
                    while (pending.Count >= HeaderLength)
                    {
                        int length = BinaryPrimitives.ReadUInt16BigEndian([pending[2], pending[3]]);
                        if (length < HeaderLength || pending.Count < length)
                        {
                            break;
                        }

                        byte[] packet = [.. pending.GetRange(0, length)];
                        pending.RemoveRange(0, length);
                        byte status = packet[1];
                        string text = Describe(packet);
                        _log.Line($"relay #{exchange.Connection} C->S type=0x{packet[0]:x2} status=0x{status:x2} (eom={(status & 1) != 0} reset={(status & 0x08) != 0} resetKeepTx={(status & 0x10) != 0}) len={length} {text}");
                        if (FirstArmedExchange is null)
                        {
                            exchange.RequestType = packet[0];
                            exchange.RequestText = text;
                            FirstArmedExchange = exchange;
                        }

                        if ((status & 1) != 0 && !exchange.RequestForwarded.Task.IsCompleted && FirstArmedExchange == exchange)
                        {
                            exchange.RequestForwarded.TrySetResult();
                        }

                        await SendAllAsync(server, packet);
                    }
                }
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        private async Task ServerToClientAsync(Socket server, Socket client, Exchange exchange)
        {
            byte[] buffer = new byte[64 * 1024];
            var withheld = new List<byte>();
            var message = new List<byte>();
            try
            {
                while (true)
                {
                    int read = await server.ReceiveAsync(buffer, SocketFlags.None, _stop.Token);
                    if (read == 0)
                    {
                        _log.Line($"relay #{exchange.Connection}: server closed");
                        return;
                    }

                    if (!exchange.RequestForwarded.Task.IsCompleted)
                    {
                        if (_armed)
                        {
                            _log.Line($"relay #{exchange.Connection} S->C {read} bytes before the armed request was forwarded (forwarded)");
                        }

                        await SendAllAsync(client, buffer.AsMemory(0, read));
                        continue;
                    }

                    withheld.AddRange(buffer.AsSpan(0, read));
                    int offset = 0;
                    while (withheld.Count - offset >= HeaderLength)
                    {
                        int length = BinaryPrimitives.ReadUInt16BigEndian([withheld[offset + 2], withheld[offset + 3]]);
                        if (length < HeaderLength || withheld.Count - offset < length)
                        {
                            break;
                        }

                        byte type = withheld[offset];
                        byte status = withheld[offset + 1];
                        _log.Line($"relay #{exchange.Connection} S->C (withheld) type=0x{type:x2} status=0x{status:x2} eom={(status & 1) != 0} len={length}");
                        message.AddRange(withheld.GetRange(offset + HeaderLength, length - HeaderLength));
                        offset += length;
                        if ((status & 1) != 0)
                        {
                            _log.Line($"relay #{exchange.Connection} withheld message hex {Convert.ToHexString([.. message])}");
                            exchange.Tokens = TokenWalker.Walk([.. message], _log, exchange.Connection);
                            exchange.ReplyEndedWithFinalDone = exchange.Tokens.LastOrDefault(t => t.StartsWith("DONE", StringComparison.Ordinal)) is { } last && last.Contains("more=False", StringComparison.Ordinal);
                            _log.Line($"relay #{exchange.Connection}: end of message; cutting");
                            CloseAll();
                            _cut.TrySetResult();
                            return;
                        }
                    }

                    withheld.RemoveRange(0, offset);
                }
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        private static string Describe(byte[] packet)
        {
            try
            {
                if (packet[0] is 0x01 or 0x03 && packet.Length > HeaderLength + 4 && (packet[1] & 0x04) == 0)
                {
                    int allHeaders = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(HeaderLength, 4));
                    int start = HeaderLength + allHeaders;
                    if (packet[0] == 0x01)
                    {
                        int chars = Math.Min((packet.Length - start) / 2, 120);
                        return "batch: " + Encoding.Unicode.GetString(packet, start, chars * 2).ReplaceLineEndings(" ");
                    }

                    int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(start, 2));
                    return nameLength == 0xFFFF
                        ? $"rpc: proc id {BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(start + 2, 2))}"
                        : "rpc: " + Encoding.Unicode.GetString(packet, start + 2, nameLength * 2);
                }
            }
            catch (ArgumentException)
            {
            }

            return string.Empty;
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
                    }
                }

                _sockets.Clear();
            }
        }

        /// <summary>One relayed connection's first armed request and its reply.</summary>
        internal sealed class Exchange(int connection)
        {
            public int Connection { get; } = connection;

            public TaskCompletionSource RequestForwarded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public byte RequestType { get; set; }

            public string RequestText { get; set; } = string.Empty;

            public IReadOnlyList<string> Tokens { get; set; } = [];

            public bool ReplyEndedWithFinalDone { get; set; }
        }
    }

    /// <summary>A best-effort walker of a TDS response message's token stream, for the few tokens these batches send.</summary>
    internal static class TokenWalker
    {
        private static readonly Dictionary<byte, string> EnvChanges = new()
        {
            [1] = "Database", [2] = "Language", [3] = "CharacterSet", [4] = "PacketSize", [7] = "Collation",
            [8] = "BeginTransaction", [9] = "CommitTransaction", [10] = "RollbackTransaction", [11] = "EnlistDtc",
            [12] = "DefectTransaction", [13] = "MirrorPartner", [15] = "PromoteTransaction", [16] = "TransactionManagerAddress",
            [17] = "TransactionEnded", [18] = "ResetConnectionAck", [19] = "UserInstance", [20] = "Routing",
        };

        public static List<string> Walk(byte[] data, DiagLog log, int connection)
        {
            var tokens = new List<string>();
            var columns = new List<(byte Type, int Length)>();
            int i = 0;
            try
            {
                while (i < data.Length)
                {
                    byte token = data[i++];
                    string text;
                    switch (token)
                    {
                        case 0xE3:
                        {
                            int length = U16(data, i);
                            byte type = data[i + 2];
                            string name = EnvChanges.GetValueOrDefault(type, $"type{type}");
                            text = $"ENVCHANGE {name} payload={Convert.ToHexString(data, i + 3, Math.Min(length - 1, 24))}";
                            i += 2 + length;
                            break;
                        }

                        case 0xAA or 0xAB:
                        {
                            int length = U16(data, i);
                            int number = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i + 2, 4));
                            byte state = data[i + 6];
                            byte @class = data[i + 7];
                            int chars = U16(data, i + 8);
                            string message = Encoding.Unicode.GetString(data, i + 10, chars * 2);
                            text = $"{(token == 0xAA ? "ERROR" : "INFO")} number={number} state={state} class={@class} message='{message}'";
                            i += 2 + length;
                            break;
                        }

                        case 0x81:
                        {
                            int count = U16(data, i);
                            i += 2;
                            columns.Clear();
                            if (count != 0xFFFF)
                            {
                                // With column encryption negotiated, a CEK table (here, its 2-byte count of 0) precedes the columns.
                                if (data[i + 6] is not (0x7F or 0x38 or 0x26) && data[i + 8] is 0x7F or 0x38 or 0x26)
                                {
                                    i += 2;
                                }

                                for (int c = 0; c < count; c++)
                                {
                                    i += 4 + 2; // user type, flags
                                    byte type = data[i++];
                                    int length = type switch
                                    {
                                        0x7F => 8,
                                        0x38 => 4,
                                        0x26 => -data[i++], // INTN: max length byte; values are length-prefixed
                                        _ => throw new NotSupportedException($"column type 0x{type:x2}"),
                                    };
                                    int nameChars = data[i++];
                                    i += nameChars * 2;
                                    columns.Add((type, length));
                                }
                            }

                            text = $"COLMETADATA columns={string.Join(",", columns.Select(c => $"0x{c.Type:x2}"))}";
                            break;
                        }

                        case 0xD1:
                        {
                            var values = new List<string>();
                            foreach ((byte type, int length) in columns)
                            {
                                if (length > 0)
                                {
                                    values.Add(length == 8 ? BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(i, 8)).ToString(CultureInfo.InvariantCulture) : BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i, 4)).ToString(CultureInfo.InvariantCulture));
                                    i += length;
                                }
                                else
                                {
                                    int actual = data[i++];
                                    values.Add(actual switch
                                    {
                                        0 => "NULL",
                                        8 => BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(i, 8)).ToString(CultureInfo.InvariantCulture),
                                        4 => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i, 4)).ToString(CultureInfo.InvariantCulture),
                                        _ => $"len{actual}",
                                    });
                                    i += actual;
                                }
                            }

                            text = $"ROW {string.Join(",", values)}";
                            break;
                        }

                        case 0xFD or 0xFE or 0xFF:
                        {
                            int status = U16(data, i);
                            int command = U16(data, i + 2);
                            long rows = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(i + 4, 8));
                            string kind = token switch { 0xFD => "DONE", 0xFE => "DONEPROC", _ => "DONEINPROC" };
                            text = $"{kind} status=0x{status:x4} more={(status & 0x1) != 0} error={(status & 0x2) != 0} inxact={(status & 0x4) != 0} count={(status & 0x10) != 0} attn={(status & 0x20) != 0} srverror={(status & 0x100) != 0} curcmd={command} rows={rows}";
                            i += 12;
                            break;
                        }

                        case 0x79:
                            text = $"RETURNSTATUS {BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i, 4))}";
                            i += 4;
                            break;
                        case 0xA9:
                            text = "ORDER";
                            i += 2 + U16(data, i);
                            break;
                        default:
                            text = $"UNPARSED token 0x{token:x2} at {i - 1}: {Convert.ToHexString(data, i - 1, Math.Min(32, data.Length - i + 1))}";
                            tokens.Add(text);
                            log.Line($"relay #{connection} token {text}");
                            return tokens;
                    }

                    tokens.Add(text);
                    log.Line($"relay #{connection} token {text}");
                }
            }
            catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or NotSupportedException)
            {
                log.Line($"relay #{connection} token walk stopped at {i}: {e.Message}; rest {Convert.ToHexString(data, Math.Min(i, data.Length), Math.Min(48, Math.Max(0, data.Length - i)))}");
            }

            return tokens;
        }

        private static int U16(byte[] data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at, 2));
    }
}
