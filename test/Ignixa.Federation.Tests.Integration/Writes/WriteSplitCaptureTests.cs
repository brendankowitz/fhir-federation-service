using System.Runtime.InteropServices;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Api.Writes;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Shards.UnitTests.Capabilities;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// Each write check compares a write setting with the value the read path actually uses, not with a second capture of
/// it. The host builder captures the read grants and, in catalog mode, the read transport's registry; the policy copy is
/// captured later, at start. A configuration reload between the two must not let a role read and write, or let the write
/// identity be the read identity the transport uses.
/// </summary>
public sealed class WriteSplitCaptureTests
{
    private const string Overlap = "Federation:Host:WriteRoles must not name a role that Federation:Host:Roles also names.";

    /// <summary>
    /// Built with read role <c>Federation.Reader</c> and write role <c>Federation.Writer</c>; reloaded, before start, to read
    /// role <c>Other.Reader</c> and write roles that add <c>Federation.Reader</c>. Read admission keeps the registered
    /// grants, so <c>Federation.Reader</c> would read and write: startup fails.
    /// </summary>
    [Fact]
    public async Task AReloadThatMovesTheReadRoleIntoWriteRoles_FailsStartup_AgainstTheRegisteredReadGrants()
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup);
        var settings = new ReloadableSettings(setup.Settings);
        var reloaded = setup.Settings.Where(s => !s.Key.StartsWith("Federation:Host:Roles:", StringComparison.Ordinal))
            .Append(KeyValuePair.Create("Federation:Host:Roles:Other.Reader:0", (string?)"Patient"))
            .Append(KeyValuePair.Create($"Federation:Host:WriteRoles:{SearchWorld.ReaderRole}:0", (string?)"Patient"))
            .ToList();

        Exception failure = await Should.ThrowAsync<OptionsValidationException>(async () =>
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            ((IConfigurationBuilder)builder.Configuration).Add(settings);
            builder.Services.AddSingleton(TestSpecifications.R4);
            builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
            builder.Services.AddSingleton(setup.Capabilities!);
            builder.AddPrimarySearch();
            settings.Replace(reloaded);
            await using WebApplication host = builder.Build();
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        failure.Message.ShouldBe(Overlap);
    }

    /// <summary>
    /// In catalog mode the read transport's registry is built while the host is built. Built with shard 0 reading as
    /// <c>federation-writer-0</c> (its write identity), then reloaded so the policy copy reads as another client: the
    /// transport still reads as the write identity, so startup fails.
    /// </summary>
    [Fact]
    public async Task AReloadThatHidesAReadIdentityEqualToTheWriteIdentity_FailsStartup_AgainstTheReadTransport()
    {
        await using var rig = new CatalogBackendRig();
        var overlay = new ReloadableSettings([KeyValuePair.Create("Federation:Shards:0:Auth:ClientId", (string?)"federation-writer-0")]);

        Exception failure = await rig.StartFailureAsync(
            setup => setup.Settings["Federation:Writes:Enabled"] = "true",
            overlay,
            () => overlay.Replace([KeyValuePair.Create("Federation:Shards:0:Auth:ClientId", (string?)"other-reader")]));

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe("Federation:Shards:0:WriteAuth: must name a different principal from Auth.");
    }

    [Fact]
    public async Task WithoutAReload_DistinctReadAndWriteIdentities_Start()
    {
        await using var rig = new CatalogBackendRig();
        using SearchHost host = await rig.StartAdmittedAsync(writesEnabled: true);

        host.Services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty();
    }

    /// <summary>The first read asks for no more than the declared length plus one byte, or 16 KiB when the length is unknown.</summary>
    [Theory]
    [InlineData(10L, 11)]
    [InlineData(0L, 1)]
    [InlineData(null, 16 * 1024)]
    public async Task ABodyRead_StartsSmall(long? declared, int firstRead)
    {
        await using var body = new RecordingStream(new byte[(int)(declared ?? 10)], chunk: 4096);

        byte[]? read = await QualifiedWrites.ReadBodyAsync(body, declared, TestContext.Current.CancellationToken);

        read.ShouldNotBeNull().Length.ShouldBe((int)(declared ?? 10));
        body.Requests[0].Count.ShouldBeLessThanOrEqualTo(firstRead);
    }

    /// <summary>
    /// A body of unknown length is read whole up to exactly the limit, and one byte past it is refused without reading
    /// further. Every buffer the read let go of is cleared, since a body may hold PHI.
    /// </summary>
    [Theory]
    [InlineData(QualifiedWrites.MaxBodyBytes, true)]
    [InlineData(QualifiedWrites.MaxBodyBytes + 1, false)]
    [InlineData(QualifiedWrites.MaxBodyBytes + 50_000, false)]
    public async Task ABodyOfUnknownLength_IsReadUpToTheLimit_AndReleasedBuffersAreCleared(int length, bool accepted)
    {
        byte[] content = new byte[length];
        content.AsSpan().Fill((byte)'x');
        await using var body = new RecordingStream(content, chunk: 7000);

        byte[]? read = await QualifiedWrites.ReadBodyAsync(body, declaredLength: null, TestContext.Current.CancellationToken);

        if (accepted)
        {
            read.ShouldNotBeNull().ShouldBe(content);
        }
        else
        {
            read.ShouldBeNull();
            body.Position.ShouldBeLessThanOrEqualTo(QualifiedWrites.MaxBodyBytes + 1 + 7000, "the read stops at the limit");
        }

        foreach (byte[] buffer in body.Requests.Select(r => r.Array!).Distinct().Where(b => !ReferenceEquals(b, read)))
        {
            buffer.ShouldAllBe(b => b == 0, "a released buffer is cleared");
        }
    }

    /// <summary>Serves bytes in chunks and records each buffer the reader offered.</summary>
    private sealed class RecordingStream(byte[] content, int chunk) : Stream
    {
        private int _position;

        public List<ArraySegment<byte>> Requests { get; } = [];

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            MemoryMarshal.TryGetArray<byte>(buffer, out ArraySegment<byte> segment).ShouldBeTrue();
            Requests.Add(segment);
            int count = Math.Min(Math.Min(chunk, buffer.Length), content.Length - _position);
            content.AsSpan(_position, count).CopyTo(buffer.Span);
            _position += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
