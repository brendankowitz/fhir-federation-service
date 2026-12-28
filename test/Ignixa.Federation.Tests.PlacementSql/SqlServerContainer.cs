using System.Security.Cryptography;
using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Ignixa.Federation.Tests.PlacementSql;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

[assembly: AssemblyFixture(typeof(SqlServerContainer))]

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// One SQL Server container for the test run, publishing 1433 on the loopback interface only, with contained database
/// authentication on so tests can create database users with passwords. Every test creates its own database.
/// </summary>
public sealed class SqlServerContainer : IAsyncLifetime
{
    /// <summary>
    /// The SQL Server image the repository already pins, duplicated from
    /// test/Ignixa.Federation.Tests.BackendContracts/FhirSqlContainers.cs (SqlImage); keep the two equal.
    /// </summary>
    private const string SqlImage =
        "mcr.microsoft.com/mssql/server:2025-CU2-ubuntu-24.04@sha256:5ffdffd2ba852051c2fc2f5b310391bf896dbaf8d16cc026a3c859d6214b30d1";

    private const string SqlReadyMessage = "SQL Server is now ready for client connections";
    private const ushort SqlPort = 1433;

    private static readonly Uri DockerEndpoint = new(OperatingSystem.IsWindows()
        ? "npipe://./pipe/dockerDesktopLinuxEngine"
        : "unix:///var/run/docker.sock");

    private readonly string _containerName = $"placement-sql-{Guid.NewGuid():N}";
    private readonly string _password = NewPassword();
    private string? _server;

    /// <summary>Creates a fresh database with a case-insensitive default collation, as Azure SQL Database's default is.</summary>
    /// <param name="readCommittedSnapshot">Whether READ_COMMITTED_SNAPSHOT is ON, the Azure SQL Database default.</param>
    /// <param name="contained">Whether the database is partially contained, so it can hold users with passwords.</param>
    /// <param name="collation">The database's default collation; case-insensitive unless a test is about another.</param>
    /// <param name="nameLength">The name's length, padded with <c>x</c> up to 128; 0 keeps the short generated name.</param>
    public async Task<TestDatabase> CreateDatabaseAsync(
        bool readCommittedSnapshot = true, bool contained = false, string collation = "SQL_Latin1_General_CP1_CI_AS", int nameLength = 0)
    {
        string name = $"t_{Guid.NewGuid():N}".PadRight(nameLength, 'x');

        // A name over 123 characters needs explicit logical file names: the generated log name appends a suffix.
        string files = nameLength > 123
            ? $" ON PRIMARY (NAME = N'data', FILENAME = N'/var/opt/mssql/data/{Guid.NewGuid():N}.mdf') LOG ON (NAME = N'log', FILENAME = N'/var/opt/mssql/data/{Guid.NewGuid():N}.ldf')"
            : string.Empty;
        await using (var master = new SqlConnection(ConnectionString("master")))
        {
            await master.OpenAsync(TestContext.Current.CancellationToken);
            await TestDatabase.ExecuteAsync(master, $"CREATE DATABASE [{name}]{files} COLLATE {collation};");
            await TestDatabase.ExecuteAsync(master, $"ALTER DATABASE [{name}] SET READ_COMMITTED_SNAPSHOT {(readCommittedSnapshot ? "ON" : "OFF")};");
            if (contained)
            {
                await TestDatabase.ExecuteAsync(master, $"ALTER DATABASE [{name}] SET CONTAINMENT = PARTIAL;");
            }
        }

        return new TestDatabase(this, name);
    }

    /// <summary>
    /// Creates a fresh database, as <see cref="CreateDatabaseAsync"/> does, and runs <paramref name="prepare"/> on it; if
    /// preparing throws, drops the database before rethrowing. Every helper that returns a prepared database must use
    /// this: a database created but never returned is never dropped, and with a stale schema manifest every migration
    /// throws, so one run leaked hundreds of databases until the container's server stopped answering (run 52342936403).
    /// </summary>
    /// <param name="prepare">The preparation, typically the migration and any seed rows.</param>
    /// <param name="readCommittedSnapshot">Whether READ_COMMITTED_SNAPSHOT is ON, the Azure SQL Database default.</param>
    /// <param name="contained">Whether the database is partially contained, so it can hold users with passwords.</param>
    /// <param name="collation">The database's default collation; case-insensitive unless a test is about another.</param>
    /// <param name="nameLength">The name's length, padded with <c>x</c> up to 128; 0 keeps the short generated name.</param>
    public async Task<TestDatabase> PreparedDatabaseAsync(
        Func<TestDatabase, Task> prepare,
        bool readCommittedSnapshot = true,
        bool contained = false,
        string collation = "SQL_Latin1_General_CP1_CI_AS",
        int nameLength = 0)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        TestDatabase db = await CreateDatabaseAsync(readCommittedSnapshot, contained, collation, nameLength);
        try
        {
            await prepare(db);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    /// <summary>Builds an <c>sa</c> connection string for <paramref name="database"/>.</summary>
    internal string ConnectionString(string database) => ConnectionString(database, "sa", _password);

    /// <summary>Builds a connection string for <paramref name="user"/> in <paramref name="database"/>.</summary>
    internal string ConnectionString(string database, string user, string password) => new SqlConnectionStringBuilder
    {
        DataSource = _server ?? throw new InvalidOperationException("SQL Server has not started."),
        InitialCatalog = database,
        UserID = user,
        Password = password,
        TrustServerCertificate = true,
        ConnectTimeout = 30,
    }.ConnectionString;

    public async ValueTask InitializeAsync()
    {
        using (DockerClient docker = new DockerClientBuilder().WithEndpoint(DockerEndpoint).Build())
        {
            await docker.System.PingAsync(TestContext.Current.CancellationToken);
        }

        // As in FhirSqlContainers: no helper container with the host Docker socket; this fixture removes its own container.
        TestcontainersSettings.ResourceReaperEnabled = false;
        IContainer sql = new ContainerBuilder(SqlImage)
            .WithName(_containerName)
            .WithDockerEndpoint(DockerEndpoint)
            .WithEnvironment("ACCEPT_EULA", "Y")
            .WithEnvironment("MSSQL_SA_PASSWORD", _password)
            .WithExposedPort(SqlPort)
            .WithCreateParameterModifier(parameters =>
            {
                // Loopback only; Docker picks the host port.
                parameters.HostConfig ??= new HostConfig();
                parameters.HostConfig.PortBindings = new Dictionary<string, IList<PortBinding>>
                {
                    [$"{SqlPort}/tcp"] = [new PortBinding { HostIP = "127.0.0.1", HostPort = string.Empty }],
                };
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged(SqlReadyMessage))
            .WithLogger(NullLogger.Instance)
            .Build();
        await sql.StartAsync(TestContext.Current.CancellationToken);
        _server = $"127.0.0.1,{sql.GetMappedPublicPort(SqlPort)}";

        // The ready message can precede the first accepted login by a moment.
        await using var master = new SqlConnection(ConnectionString("master"));
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await master.OpenAsync(TestContext.Current.CancellationToken);
                break;
            }
            catch (SqlException) when (attempt < 30)
            {
                SqlConnection.ClearAllPools();
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            }
        }

        await TestDatabase.ExecuteAsync(master, "EXEC sp_configure 'contained database authentication', 1; RECONFIGURE;");
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();

        // With Ryuk disabled, Testcontainers stops containers but does not delete them.
        using DockerClient docker = new DockerClientBuilder().WithEndpoint(DockerEndpoint).Build();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await docker.Containers.RemoveContainerAsync(
                _containerName, new ContainerRemoveParameters { Force = true, RemoveVolumes = true }, budget.Token);
        }
        catch (DockerContainerNotFoundException)
        {
            // Docker never created the container.
        }
    }

    private static string NewPassword()
    {
        // Letters and digits only, so the value is safe inside a connection string; one of each class for SQL Server's
        // complexity policy.
        const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string Lower = "abcdefghijkmnopqrstuvwxyz";
        const string Digits = "23456789";
        char[] password =
        [
            .. RandomNumberGenerator.GetItems<char>(Upper + Lower + Digits, 28),
            RandomNumberGenerator.GetItems<char>(Upper, 1)[0],
            RandomNumberGenerator.GetItems<char>(Lower, 1)[0],
            RandomNumberGenerator.GetItems<char>(Digits, 1)[0],
        ];
        RandomNumberGenerator.Shuffle(password.AsSpan());
        return new string(password);
    }
}
