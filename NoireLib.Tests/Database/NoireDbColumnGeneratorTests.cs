using FluentAssertions;
using NoireLib.Database;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Columns of every nullability, accessors from the source generator.</summary>
internal sealed partial class NullabilityProbeModel : NoireDbModelBase<NullabilityProbeModel>
{
    protected override string DatabaseName => "NoireLibTests_NullabilityProbe";
    protected override string? TableName => "probes";
    protected override string PrimaryKey => "id";
    protected override bool LoadDatabaseOnInit => false;

    [NoireDbColumn("id", IsPrimaryKey = true, IsAutoIncrement = true, IsNullable = false)]
    public partial long Id { get; set; }

    [NoireDbColumn("label", Type = "TEXT", IsNullable = false)]
    public partial string Label { get; set; }

    [NoireDbColumn("note", Type = "TEXT")]
    public partial string? Note { get; set; }

    [NoireDbColumn("limit_value", Type = "INTEGER")]
    public partial long? Limit { get; set; }
}

/// <summary>
/// The column generator keeps each property's declared nullability: a non-nullable string reads empty for a NULL or
/// unset column, and a nullable column reads null.
/// </summary>
public class NoireDbColumnGeneratorTests
{
    [Fact]
    public void NonNullableString_WhenNullOrUnset_ShouldReadEmpty()
    {
        var model = new NullabilityProbeModel();

        model.Label.Should().BeEmpty("an unset column reads empty");

        model.SetColumn("label", null);
        model.Label.Should().BeEmpty("a NULL from the database reads empty");

        model.Label = "set";
        model.Label.Should().Be("set");
    }

    [Fact]
    public void NullableString_WhenNullOrUnset_ShouldReadNull()
    {
        var model = new NullabilityProbeModel();

        model.Note.Should().BeNull();

        model.Note = "set";
        model.Note = null;
        model.Note.Should().BeNull();
    }

    [Fact]
    public void NullableValueType_WhenUnset_ShouldReadNull()
    {
        var model = new NullabilityProbeModel();

        model.Limit.Should().BeNull();

        model.Limit = 3;
        model.Limit.Should().Be(3);
    }
}
