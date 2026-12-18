using FluentAssertions;
using NoireLib.Database;
using NoireLib.Database.Migrations;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// Groups every test that assigns <see cref="NoireDatabase.DatabaseDirectory"/> or <see cref="NoireDatabase.LogSink"/>.
/// Both are process-wide, so parallelization is disabled for the collection and no other test sees a value set here.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DatabaseGlobalsCollection
{
    /// <summary>
    /// The collection name shared by the definition and its member classes.
    /// </summary>
    public const string Name = "NoireDatabase globals";
}

/// <summary>A model whose columns come from the source generator, against the base type NoireLib.Client ships.</summary>
internal sealed partial class StandaloneCounterModel : NoireDbModelBase<StandaloneCounterModel>
{
    /// <summary>The database the next instance opens.</summary>
    public static string CurrentDatabase { get; set; } = string.Empty;

    protected override string DatabaseName => CurrentDatabase;
    protected override string? TableName => "counters";
    protected override string PrimaryKey => "id";
    protected override bool LoadDatabaseOnInit => false;

    [NoireDbColumn("id", IsPrimaryKey = true, IsAutoIncrement = true, IsNullable = false)]
    public partial long Id { get; set; }

    [NoireDbColumn("quantity", Type = "INTEGER", IsNullable = false)]
    public partial long Quantity { get; set; }
}

/// <summary>
/// The database runs with no plugin behind it: files land in <see cref="NoireDatabase.DatabaseDirectory"/>, lines reach
/// <see cref="NoireDatabase.LogSink"/>, and models and migrations work without NoireLib initialized.
/// </summary>
[Collection(DatabaseGlobalsCollection.Name)]
[SupportedOSPlatform("windows")]
public class NoireDatabaseStandaloneTests : IDisposable
{
    #region Helpers

    private sealed class CreateItemsTable : DatabaseMigrationBase
    {
        public override int FromVersion => 0;
        public override int ToVersion => 1;

        public override void Migrate(NoireDatabase database)
            => DatabaseMigrationBuilder.Create(database)
                .CreateTable("items", [new DbColumnDefinition("id", "INTEGER") { IsPrimaryKey = true, IsAutoIncrement = true }])
                .Apply();
    }

    private readonly string tempDirectory;
    private readonly string? previousDirectory;
    private readonly Action<DatabaseLogLevel, string, Exception?>? previousSink;
    private readonly List<string> databaseNames = new();
    private readonly List<string> openedDatabases = new();
    private readonly ConcurrentQueue<(DatabaseLogLevel Level, string Message, Exception? Exception)> lines = new();

    public NoireDatabaseStandaloneTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), $"NoireLib.Tests.{Guid.NewGuid():N}");
        previousDirectory = NoireDatabase.DatabaseDirectory;
        previousSink = NoireDatabase.LogSink;
    }

    public void Dispose()
    {
        // Only this test's databases are disposed: NoireDatabase.DisposeAll is process-wide.
        foreach (var databaseName in openedDatabases)
        {
            try
            {
                NoireDatabase.GetInstance(databaseName).Dispose();
            }
            catch
            {
                // Best effort cleanup.
            }
        }

        foreach (var databaseName in databaseNames)
            NoireDatabase.RemoveDatabaseDirectoryOverride(databaseName);

        NoireDatabase.DatabaseDirectory = previousDirectory;
        NoireDatabase.LogSink = previousSink;

        try
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A temp directory left behind is not worth failing a test over.
        }

        GC.SuppressFinalize(this);
    }

    private string NewDatabaseName()
    {
        var databaseName = $"NoireLibTests_{Guid.NewGuid():N}";
        databaseNames.Add(databaseName);
        return databaseName;
    }

    private NoireDatabase Open(string databaseName)
    {
        var db = NoireDatabase.GetInstance(databaseName);
        openedDatabases.Add(databaseName);
        return db;
    }

    private void CaptureLines()
        => NoireDatabase.LogSink = (level, message, exception) => lines.Enqueue((level, message, exception));

    #endregion

    [Fact]
    public void DefaultDatabaseDirectory_ShouldSitUnderLocalApplicationDataForTheEntryAssembly()
    {
        var entryName = Assembly.GetEntryAssembly()!.GetName().Name!;
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), entryName, "Databases");

        NoireDatabase.DefaultDatabaseDirectory().Should().Be(expected);
    }

    [Fact]
    public void GetDatabaseFilePath_WithoutOverride_ShouldUseDatabaseDirectory()
    {
        var databaseName = NewDatabaseName();
        NoireDatabase.DatabaseDirectory = tempDirectory;

        NoireDatabase.GetDatabaseFilePath(databaseName).Should().Be(Path.Combine(tempDirectory, $"{databaseName}.db"));
        Directory.Exists(tempDirectory).Should().BeTrue("resolving the path creates the directory");
    }

    [Fact]
    public void GetDatabaseFilePath_WithOverride_ShouldPreferTheOverride()
    {
        var databaseName = NewDatabaseName();
        var overrideDirectory = Path.Combine(tempDirectory, "override");
        NoireDatabase.DatabaseDirectory = Path.Combine(tempDirectory, "default");
        NoireDatabase.SetDatabaseDirectoryOverride(databaseName, overrideDirectory);

        NoireDatabase.GetDatabaseFilePath(databaseName).Should().Be(Path.Combine(overrideDirectory, $"{databaseName}.db"));
    }

    [Fact]
    public void GetInstance_WithNoDirectory_ShouldThrowAndOpenOnceADirectoryIsSet()
    {
        var databaseName = NewDatabaseName();
        NoireDatabase.DatabaseDirectory = null;

        NoireDatabase.GetDatabaseFilePath(databaseName).Should().BeNull();
        FluentActions.Invoking(() => NoireDatabase.GetInstance(databaseName))
            .Should().Throw<InvalidOperationException>().WithMessage($"*{databaseName}*");

        NoireDatabase.DatabaseDirectory = tempDirectory;

        Open(databaseName).DatabaseName.Should().Be(databaseName, "a failed open is not cached");
        File.Exists(Path.Combine(tempDirectory, $"{databaseName}.db")).Should().BeTrue();
    }

    [Fact]
    public void GetInstance_ShouldReportItsLinesToLogSink()
    {
        var databaseName = NewDatabaseName();
        NoireDatabase.DatabaseDirectory = tempDirectory;
        CaptureLines();

        NoireDatabase.GetInstance(databaseName).Dispose();

        var mine = lines.Where(line => line.Message.Contains(databaseName)).ToArray();
        mine.Should().Contain(line => line.Level == DatabaseLogLevel.Debug && line.Message.StartsWith("[NoireDatabase] Created"));
        mine.Should().Contain(line => line.Level == DatabaseLogLevel.Debug && line.Message.StartsWith("[NoireDatabase] Disposing"));
    }

    [Fact]
    public void LogSink_WhenItThrows_ShouldNotFailTheDatabaseCall()
    {
        var databaseName = NewDatabaseName();
        NoireDatabase.DatabaseDirectory = tempDirectory;
        NoireDatabase.LogSink = (_, _, _) => throw new InvalidOperationException("sink failure");

        var db = Open(databaseName);

        db.Execute("CREATE TABLE probe (id INTEGER)").Should().Be(0);
    }

    [Fact]
    public void Migration_ShouldRunWhenItsDatabaseOpensAndReportThroughLogSink()
    {
        var databaseName = NewDatabaseName();
        NoireDatabase.DatabaseDirectory = tempDirectory;
        CaptureLines();

        DatabaseMigrationExecutor.RegisterMigration(databaseName, new CreateItemsTable());
        var db = Open(databaseName);

        db.GetSchemaVersion().Should().Be(1);
        db.Insert("items", new Dictionary<string, object?> { ["id"] = null }).Should().BePositive("the migration created the table");
        lines.Should().Contain(line => line.Message == $"[DatabaseMigrationExecutor] Executing database migration path for {databaseName}");
    }

    [Fact]
    public void Model_WithoutOverride_ShouldRoundTripThroughDatabaseDirectory()
    {
        var databaseName = NewDatabaseName();
        NoireDatabase.DatabaseDirectory = tempDirectory;
        StandaloneCounterModel.CurrentDatabase = databaseName;
        Open(databaseName);

        var counter = new StandaloneCounterModel { Quantity = 1 };
        counter.Save().Should().BeTrue();

        StandaloneCounterModel.Find(counter.Id)!.Quantity.Should().Be(1);

        counter.Quantity = 2;
        counter.IsDirty("quantity").Should().BeTrue();
        counter.Save().Should().BeTrue();

        StandaloneCounterModel.Query().Where("quantity", 2).First()!.Id.Should().Be(counter.Id);
        counter.Delete().Should().BeTrue();
        StandaloneCounterModel.All().Should().BeEmpty();
        File.Exists(Path.Combine(tempDirectory, $"{databaseName}.db")).Should().BeTrue();
    }
}
