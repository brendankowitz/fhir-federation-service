using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ignixa.Federation.Tests.BackendContracts;

/// <summary>
/// The Docker resources one fixture owns: a private network, one SQL Server reachable only on it, and FHIR server
/// containers that each publish one port, only on the loopback interface, at a Docker-assigned host port. The fixture
/// removes everything it created. Failures never forward Docker exceptions, which can carry configuration.
/// </summary>
internal sealed class FhirSqlContainers : IAsyncDisposable
{
    /// <summary>
    /// Schema migration 119 in the pinned Microsoft FHIR release requires SQL Server 2025's native vector type; the
    /// pinned Ignixa release also provisions its schema on SQL Server 2025.
    /// </summary>
    public const string SqlImage =
        "mcr.microsoft.com/mssql/server:2025-CU2-ubuntu-24.04@sha256:5ffdffd2ba852051c2fc2f5b310391bf896dbaf8d16cc026a3c859d6214b30d1";

    /// <summary>The SQL Server's name on the private network.</summary>
    public const string SqlAlias = "sql";

    private const string SqlReadyMessage = "SQL Server is now ready for client connections";
    private const int LogByteLimit = 12 * 1024;

    private static readonly TimeSpan RemovalBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PingBudget = TimeSpan.FromSeconds(30);

    private static readonly Uri DockerEndpoint = new(OperatingSystem.IsWindows()
        ? "npipe://./pipe/dockerDesktopLinuxEngine"
        : "unix:///var/run/docker.sock");

    private readonly string _prefix;
    private readonly string _runId = Guid.NewGuid().ToString("N");
    private readonly List<(string Label, string Name)> _containers = [];
    private INetwork? _network;

    /// <param name="prefix">Names every network and container this fixture creates, followed by a run id.</param>
    public FhirSqlContainers(string prefix)
    {
        _prefix = prefix;
        SqlPassword = NewSqlPassword();
    }

    /// <summary>Gets the SQL Server <c>sa</c> password: letters and digits only, so it is safe in a connection string.</summary>
    public string SqlPassword { get; }

    /// <summary>Creates the private network and starts SQL Server on it, ready for connections.</summary>
    /// <exception cref="BackendEvidenceException">Docker is unreachable or SQL Server did not start.</exception>
    public async Task StartSqlAsync(CancellationToken cancellationToken)
    {
        // Avoid giving a helper container the host Docker socket. Delete the owned resources ourselves.
        INetwork network = await RunPhaseAsync(
            BackendFailureKind.Prerequisite,
            "creating the private Docker network (is a Docker engine reachable?)",
            async () =>
            {
                using DockerClient docker = new DockerClientBuilder().WithEndpoint(DockerEndpoint).Build();
                using (var ping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    // An absent engine can leave the connection waiting rather than refusing it.
                    ping.CancelAfter(PingBudget);
                    try
                    {
                        await docker.System.PingAsync(ping.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException();
                    }
                }

                TestcontainersSettings.ResourceReaperEnabled = false;

                INetwork created = new NetworkBuilder()
                    .WithName($"{_prefix}-{_runId}")
                    .WithDockerEndpoint(DockerEndpoint)
                    .WithLogger(NullLogger.Instance)
                    .Build();
                _network = created;
                await created.CreateAsync(cancellationToken);
                return created;
            });

        await RunPhaseAsync(
            BackendFailureKind.Startup,
            "starting SQL Server",
            async () =>
            {
                string name = $"{_prefix}-sql-{_runId}";
                IContainer sql = new ContainerBuilder(SqlImage)
                    .WithName(name)
                    .WithDockerEndpoint(DockerEndpoint)
                    .WithNetwork(network)
                    .WithNetworkAliases(SqlAlias)
                    .WithEnvironment("ACCEPT_EULA", "Y")
                    .WithEnvironment("MSSQL_SA_PASSWORD", SqlPassword)
                    .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged(SqlReadyMessage))
                    .WithLogger(NullLogger.Instance)
                    .Build();
                _containers.Add(("SQL", name));
                await sql.StartAsync(cancellationToken);
                return sql;
            });
    }

    /// <summary>
    /// Starts a server container on the private network, publishing <paramref name="port"/> on loopback only. The caller
    /// waits for its readiness.
    /// </summary>
    /// <param name="label">Names the container in diagnostics, such as <c>FHIR</c>.</param>
    /// <param name="files">Files copied into the container before it starts, readable by every user.</param>
    /// <exception cref="BackendEvidenceException">The container did not start.</exception>
    public Task<IContainer> StartServerAsync(
        string label,
        string image,
        ushort port,
        IReadOnlyDictionary<string, string> environment,
        IReadOnlyList<(byte[] Content, string Path)> files,
        CancellationToken cancellationToken) =>
        RunPhaseAsync(
            BackendFailureKind.Startup,
            $"starting the {label} server",
            async () =>
            {
                string name = $"{_prefix}-{Slug(label)}-{_runId}";
                ContainerBuilder builder = new ContainerBuilder(image)
                    .WithName(name)
                    .WithDockerEndpoint(DockerEndpoint)
                    .WithNetwork(_network ?? throw new InvalidOperationException("Start SQL Server before any server."))
                    .WithExposedPort(port)
                    .WithCreateParameterModifier(parameters =>
                    {
                        // Loopback only, Docker picks the host port.
                        parameters.HostConfig ??= new HostConfig();
                        parameters.HostConfig.PortBindings = new Dictionary<string, IList<PortBinding>>
                        {
                            [$"{port}/tcp"] = [new PortBinding { HostIP = "127.0.0.1", HostPort = string.Empty }],
                        };
                    })
                    .WithLogger(NullLogger.Instance);
                foreach ((string key, string value) in environment)
                {
                    builder = builder.WithEnvironment(key, value);
                }

                foreach ((byte[] content, string path) in files)
                {
                    builder = builder.WithResourceMapping(content, FilePath.Of(path), fileMode: Unix.FileMode644);
                }

                IContainer container = builder.Build();
                _containers.Add((label, name));
                await container.StartAsync(cancellationToken);
                return container;
            });

    /// <summary>
    /// After a failed start: reports each container's state, writes each container's redacted log tail to standard error,
    /// and removes everything. Returns the state and cleanup details for the caller's sanitized exception.
    /// </summary>
    public async Task<string[]> ReportAndRemoveAsync()
    {
        var details = new List<string>();
        foreach ((string label, string name) in _containers)
        {
            details.Add(await DescribeContainerAsync(label, name));
        }

        foreach ((string label, string name) in Enumerable.Reverse(_containers))
        {
            await WriteContainerLogsAsync(label, name, SqlPassword);
        }

        if (await CleanUpAsync() is { } cleanup)
        {
            details.Add(cleanup);
        }

        return [.. details];
    }

    /// <summary>Writes each container's redacted log tail to standard error, for a failure found after startup.</summary>
    public async Task WriteLogsAsync()
    {
        foreach ((string label, string name) in Enumerable.Reverse(_containers))
        {
            await WriteContainerLogsAsync(label, name, SqlPassword);
        }
    }

    /// <summary>Removes every container, newest first, then the network; returns what could not be removed, or null.</summary>
    public async Task<string?> CleanUpAsync()
    {
        var failures = new List<string>();
        foreach ((string label, string name) in Enumerable.Reverse(_containers))
        {
            if (await TryRemoveAsync($"{label} container", ct => RemoveContainerAsync(name, ct)) is { } failure)
            {
                failures.Add(failure);
            }
        }

        if (await TryRemoveAsync("Docker network", _network is { } bridge ? bridge.DeleteAsync : null) is { } networkFailure)
        {
            failures.Add(networkFailure);
        }

        _containers.Clear();
        _network = null;
        return failures.Count == 0 ? null : $"Cleanup failed: {string.Join(", ", failures)}.";
    }

    public async ValueTask DisposeAsync()
    {
        if (await CleanUpAsync() is { } failure)
        {
            throw new BackendEvidenceException(BackendFailureKind.Cleanup, failure);
        }
    }

    internal static async Task<string> ReadContainerLogTailAsync(
        MultiplexedStream logs, string label, string password, CancellationToken cancellationToken)
    {
        // The extra byte records whether the retained window starts at a line boundary.
        var bytes = new byte[LogByteLimit + 1];
        int next = 0;
        bool wrapped = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MultiplexedStream.ReadResult result = await logs.ReadOutputAsync(bytes, next, bytes.Length - next, cancellationToken);
            if (result.EOF)
            {
                break;
            }

            next += result.Count;
            if (next == bytes.Length)
            {
                next = 0;
                wrapped = true;
            }
        }

        if (wrapped && next != 0)
        {
            // Put the circular buffer in chronological order without another buffer.
            bytes.AsSpan(0, next).Reverse();
            bytes.AsSpan(next).Reverse();
            bytes.AsSpan().Reverse();
        }

        ReadOnlySpan<byte> tail = wrapped ? bytes.AsSpan(1) : bytes.AsSpan(0, next);
        bool truncated = wrapped || (!tail.IsEmpty && tail[^1] != (byte)'\n');
        int lastLineEnd = tail.LastIndexOf((byte)'\n');
        // A clipped line could hold only part of a credential, which exact redaction cannot remove.
        int firstLineStart = wrapped && bytes[0] != (byte)'\n'
            ? tail.IndexOf((byte)'\n') + 1
            : 0;
        string text = Encoding.UTF8.GetString(tail[firstLineStart..(lastLineEnd + 1)]);
        string printable = string.Concat(text.Where(c => c == '\n' || (!char.IsControl(c) && c is not '\u2028' and not '\u2029')));
        printable = printable.Replace(password, "[redacted]", StringComparison.Ordinal);
        string lines = string.Join('\n', printable.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => $"[{label}] {line}"));
        return $"[{label} startup log tail{(truncated ? ", truncated" : string.Empty)}]\n{lines}";
    }

    /// <summary>Runs one startup phase, replacing any failure but cancellation with a sanitized one naming the phase.</summary>
    internal static async Task<T> RunPhaseAsync<T>(BackendFailureKind kind, string phase, Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            throw new BackendEvidenceException(kind, $"{phase} failed ({e.GetType().Name}). Docker details are not shown because they can contain credentials.");
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed log read must not block cleanup or expose Docker exception details.")]
    private static async Task WriteContainerLogsAsync(string label, string name, string password)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using DockerClient docker = new DockerClientBuilder().WithEndpoint(DockerEndpoint).Build();
            using MultiplexedStream logs = await docker.Containers.GetContainerLogsAsync(
                name, new ContainerLogsParameters { ShowStdout = true, ShowStderr = true, Tail = "60" }, budget.Token);
            await Console.Error.WriteLineAsync(await ReadContainerLogTailAsync(logs, label, password, budget.Token));
        }
        catch (Exception e)
        {
            await Console.Error.WriteLineAsync($"[{label} startup logs unavailable: {e.GetType().Name}]");
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed diagnostic must not block cleanup or expose Docker exception details.")]
    private static async Task<string> DescribeContainerAsync(string label, string name)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using DockerClient docker = new DockerClientBuilder().WithEndpoint(DockerEndpoint).Build();
            ContainerInspectResponse report = await docker.Containers.InspectContainerAsync(name, budget.Token);
            return report.State switch
            {
                { Running: true } => $"{label} container is running.",
                { } state => $"{label} container is not running (Docker exit code {state.ExitCode}).",
                null => $"{label} container did not report its state.",
            };
        }
        catch (Exception e)
        {
            // Report the unavailable diagnostic without emitting daemon messages or container configuration.
            return $"{label} container state unavailable ({e.GetType().Name}).";
        }
    }

    private static async Task RemoveContainerAsync(string name, CancellationToken cancellationToken)
    {
        // With Ryuk disabled, Testcontainers 4.17 DisposeAsync stops containers but does not delete them.
        using DockerClient docker = new DockerClientBuilder().WithEndpoint(DockerEndpoint).Build();
        try
        {
            await docker.Containers.RemoveContainerAsync(
                name, new ContainerRemoveParameters { Force = true, RemoveVolumes = true }, cancellationToken);
        }
        catch (DockerContainerNotFoundException)
        {
            // Docker never created the container, or it is already gone.
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Report every removal failure without leaking Docker exception details or skipping the remaining resources.")]
    private static async Task<string?> TryRemoveAsync(string name, Func<CancellationToken, Task>? remove)
    {
        if (remove is null)
        {
            return null;
        }

        using var budget = new CancellationTokenSource(RemovalBudget);
        try
        {
            await remove(budget.Token);
            return null;
        }
        catch (Exception e)
        {
            return $"{name} ({e.GetType().Name})";
        }
    }

    private static string Slug(string label) =>
        string.Concat(label.Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-'));

    private static string NewSqlPassword()
    {
        const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string Lower = "abcdefghijkmnopqrstuvwxyz";
        const string Digits = "23456789";
        const string All = Upper + Lower + Digits;

        // Letters and digits only, so the value is safe inside a connection string. One of each
        // class is guaranteed because SQL Server enforces a complexity policy.
        char[] chars = [.. RandomNumberGenerator.GetItems<char>(All, 28)];
        char[] required =
        [
            RandomNumberGenerator.GetItems<char>(Upper, 1)[0],
            RandomNumberGenerator.GetItems<char>(Lower, 1)[0],
            RandomNumberGenerator.GetItems<char>(Digits, 1)[0],
        ];
        char[] password = [.. chars, .. required];
        RandomNumberGenerator.Shuffle(password.AsSpan());
        return new string(password);
    }
}
