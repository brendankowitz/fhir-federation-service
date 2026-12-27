using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// Both entry points refuse a connection string that does not name the placement database, before opening any
/// connection: without a database the login's default one would be used, and a system database is never the placement
/// store. Each refusal is thrown synchronously, before a task exists, so no connection can have been attempted; the
/// server is unroutable as well. Both also turn off enlistment in an ambient transaction, whatever the caller set.
/// </summary>
public sealed class PlacementSchemaConnectionStringTests
{
    private const string Server = "Server=tcp:192.0.2.1,1433;Connect Timeout=1;User ID=u;Password=p;";

    /// <summary>Gets connection strings with no usable database: missing, empty, blank or a system database.</summary>
    public static TheoryData<string> Refused =>
    [
        Server,
        Server + "Database=;",
        Server + "Initial Catalog='   ';",
        Server + "Database=master;",
        Server + "Database=MASTER;",
        Server + "Initial Catalog=Model;",
        Server + "Database=msdb;",
        Server + "Initial Catalog=TempDb;",
        Server + "Database=[master];",
        Server + "Database=' tempdb ';",
        Server + "Database=\"[ MSDB ]\";",
    ];

    [Theory]
    [MemberData(nameof(Refused))]
    public void Migrate_RefusesAConnectionStringWithoutAnApplicationDatabase_BeforeConnecting(string connectionString)
    {
        Should.Throw<ArgumentException>(() => PlacementSchema.MigrateAsync(connectionString))
            .ParamName.ShouldBe("connectionString");
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void Verify_RefusesAConnectionStringWithoutAnApplicationDatabase_BeforeConnecting(string connectionString)
    {
        Should.Throw<ArgumentException>(() => PlacementSchema.VerifyAsync(connectionString))
            .ParamName.ShouldBe("connectionString");
    }

    [Theory]
    [InlineData("Server=s;Database=placement;")]
    [InlineData("Server=s;Database=placement;Enlist=true;")]
    [InlineData("Server=s;Database=placement;enlist=True;Pooling=true;")]
    public void Unenlisted_TurnsEnlistmentOff_EvenWhenTheCallerTurnedItOn(string connectionString)
    {
        var built = new SqlConnectionStringBuilder(PlacementSchema.Unenlisted(connectionString).ConnectionString);

        built.Enlist.ShouldBeFalse();
        built.InitialCatalog.ShouldBe("placement");
    }

    // A name that only contains a system database's name is an application database. The token is already cancelled,
    // so the open stops at once: getting as far as cancellation shows the database check accepted the name.
    [Theory]
    [InlineData("placement")]
    [InlineData("masterdata")]
    [InlineData("tempdb_placement")]
    public async Task BothMethods_AcceptAnApplicationDatabase(string database)
    {
        string connectionString = Server + "Database=" + database + ";";
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        (await Should.ThrowAsync<Exception>(() => PlacementSchema.MigrateAsync(connectionString, null, cancelled.Token)))
            .ShouldBeAssignableTo<OperationCanceledException>();
        (await Should.ThrowAsync<Exception>(() => PlacementSchema.VerifyAsync(connectionString, cancelled.Token)))
            .ShouldBeAssignableTo<OperationCanceledException>();
    }
}