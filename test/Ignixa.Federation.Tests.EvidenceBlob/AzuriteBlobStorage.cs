using Azure.Storage.Blobs;
using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using Ignixa.Federation.Tests.EvidenceBlob;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.Azurite;

[assembly: AssemblyFixture(typeof(AzuriteBlobStorage))]

namespace Ignixa.Federation.Tests.EvidenceBlob;

/// <summary>
/// One Azurite container for the test run, publishing its ports on the loopback interface only, in memory. Every test
/// creates its own blob container, because the contract fixtures reuse fixed attempt ids.
/// </summary>
public sealed class AzuriteBlobStorage : IAsyncLifetime
{
    /// <summary>The Azurite image, pinned by the digest of its multi-platform index.</summary>
    private const string AzuriteImage =
        "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec";

    // Azurite's blob, queue and table ports. Only blob is used, but the module's connection string names all three.
    private static readonly ushort[] AzuritePorts = [10000, 10001, 10002];

    private static readonly Uri DockerEndpoint = new(OperatingSystem.IsWindows()
        ? "npipe://./pipe/dockerDesktopLinuxEngine"
        : "unix:///var/run/docker.sock");

    private readonly string _containerName = $"evidence-blob-{Guid.NewGuid():N}";
    private BlobServiceClient? _service;

    private BlobServiceClient Service => _service ?? throw new InvalidOperationException("Azurite has not started.");

    /// <summary>Creates a new, empty blob container with a unique name, as an operator would provision it.</summary>
    public async Task<BlobContainerClient> CreateContainerAsync()
    {
        BlobContainerClient container = ContainerClient($"t{Guid.NewGuid():N}");
        await container.CreateAsync(cancellationToken: TestContext.Current.CancellationToken);
        return container;
    }

    /// <summary>A client for the container named <paramref name="name"/>, which this call neither creates nor checks.</summary>
    public BlobContainerClient ContainerClient(string name) => Service.GetBlobContainerClient(name);

    public async ValueTask InitializeAsync()
    {
        using (DockerClient docker = new DockerClientBuilder().WithEndpoint(DockerEndpoint).Build())
        {
            await docker.System.PingAsync(TestContext.Current.CancellationToken);
        }

        // As in the other container fixtures: no helper container with the host Docker socket; this fixture removes its own
        // container.
        TestcontainersSettings.ResourceReaperEnabled = false;
        AzuriteContainer azurite = new AzuriteBuilder(AzuriteImage)
            .WithName(_containerName)
            .WithDockerEndpoint(DockerEndpoint)
            .WithInMemoryPersistence()

            // The SDK sends its newest service version, which can be newer than this Azurite release knows; the writer's
            // requests (conditional Put Blob, Get Blob) are older than any version either supports.
            .WithCommand("--skipApiVersionCheck")
            .WithCreateParameterModifier(parameters =>
            {
                // Loopback only; Docker picks the host ports.
                parameters.HostConfig ??= new HostConfig();
                parameters.HostConfig.PortBindings = AzuritePorts.ToDictionary(
                    port => $"{port}/tcp",
                    IList<PortBinding> (_) => [new PortBinding { HostIP = "127.0.0.1", HostPort = string.Empty }]);
            })
            .WithLogger(NullLogger.Instance)
            .Build();
        await azurite.StartAsync(TestContext.Current.CancellationToken);
        _service = new BlobServiceClient(azurite.GetConnectionString());
    }

    public async ValueTask DisposeAsync()
    {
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
}
