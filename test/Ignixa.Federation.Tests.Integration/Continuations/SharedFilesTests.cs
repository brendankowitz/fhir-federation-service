using System.Diagnostics;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// The rig's writes into a ring a replica is reading: a replica opens each ring file for reading (other readers only) on
/// every check, which on Windows makes a write, move over or delete of that file fail meanwhile. The rig waits it out.
/// </summary>
public sealed class SharedFilesTests
{
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(500);

    [Theory]
    [InlineData("write-owner-only")]
    [InlineData("write")]
    [InlineData("delete")]
    [InlineData("save")]
    public async Task AFileAReplicaIsReading_IsWrittenOnceItLetsGo(string operation)
    {
        using var ring = new RingDirectory();
        const string Name = "key-held.xml";
        string file = Path.Combine(ring.Path, Name);
        ring.WriteOwnerOnly(Name, "<old/>"u8);

        // Opened as the replica's read opens it, and released after a while.
        var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // The hold is real: the operation alone fails while it lasts.
                Should.Throw<IOException>(() => File.Delete(file));
            }

            Task released = Task.Run(
                async () =>
                {
                    await Task.Delay(Hold, TestContext.Current.CancellationToken);
                    await reader.DisposeAsync();
                },
                TestContext.Current.CancellationToken);
            long started = Stopwatch.GetTimestamp();
            switch (operation)
            {
                case "write-owner-only":
                    ring.WriteOwnerOnly(Name, "<new/>"u8);
                    break;
                case "write":
                    SharedFiles.WriteAllText(file, "<new/>");
                    break;
                case "delete":
                    SharedFiles.Delete(file);
                    break;
                default:
                    SharedFiles.Save(new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("new")), file);
                    break;
            }

            TimeSpan took = Stopwatch.GetElapsedTime(started);
            await released;
            if (OperatingSystem.IsWindows())
            {
                took.ShouldBeGreaterThan(Hold - TimeSpan.FromMilliseconds(100), "it waited for the reader");
            }
        }
        finally
        {
            await reader.DisposeAsync();
        }

        if (operation == "delete")
        {
            File.Exists(file).ShouldBeFalse();
        }
        else
        {
            System.Xml.Linq.XElement.Load(file).Name.LocalName.ShouldBe("new");
        }

        if (operation == "write-owner-only" && !OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(file).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Directory.GetFiles(ring.Path, "*.writing").ShouldBeEmpty();
    }

    [Fact]
    public void AnythingButAHeldFile_IsThrownAtOnce()
    {
        using var ring = new RingDirectory();
        long started = Stopwatch.GetTimestamp();
        Should.Throw<DirectoryNotFoundException>(() => SharedFiles.WriteAllText(Path.Combine(ring.Path, "missing", "file.xml"), "x"));
        Stopwatch.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }
}
