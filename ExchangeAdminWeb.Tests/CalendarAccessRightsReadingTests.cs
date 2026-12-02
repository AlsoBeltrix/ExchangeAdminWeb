using System.Collections;
using System.Management.Automation;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The access rights a calendar folder permission row holds, read by each right's own text, however the row comes back:
/// deserialized (an on-premises read through remoting), or live with its rights as strings, wrapped strings or one text.
/// </summary>
public sealed class CalendarAccessRightsReadingTests
{
    /// <summary>An access right as a type of Exchange's own, whose text is its level's name.</summary>
    public sealed class StandInRight(string name)
    {
        public string Name { get; } = name;
        public override string ToString() => Name;
    }

    /// <summary>
    /// A folder permission row whose <c>AccessRights</c> holds <paramref name="rights"/> in the given shape: "deserialized"
    /// (each a <see cref="StandInRight"/>, the row serialized and deserialized as remoting does), "strings", "wrapped"
    /// (each a string in a <see cref="PSObject"/>), or "text" (one comma-joined text).
    /// </summary>
    public static PSObject Row(string shape, params string[] rights)
    {
        object value = shape switch
        {
            "deserialized" => rights.Select(right => new StandInRight(right)).ToArray(),
            "strings" => rights,
            "wrapped" => rights.Select(right => new PSObject(right)).ToArray(),
            "text" => string.Join(", ", rights),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
        var row = new PSObject();
        row.Properties.Add(new PSNoteProperty("User", "jdoe@contoso.test"));
        row.Properties.Add(new PSNoteProperty("AccessRights", value));
        return shape == "deserialized" ? (PSObject)PSSerializer.Deserialize(PSSerializer.Serialize(row, 3)) : row;
    }

    // The shape the reader must meet: each right of a deserialized row is a deserialized object, whose base object's text
    // is empty, and whose own text is the level's name.
    [Fact]
    public void ADeserializedRowsRight_HasItsTextOnlyOnItself_NotOnItsBaseObject()
    {
        var row = Row("deserialized", "Reviewer");

        var value = Assert.IsType<PSObject>(row.Properties["AccessRights"].Value);
        var right = Assert.IsType<PSObject>(Assert.Single(((IEnumerable)value.BaseObject).Cast<object>()));
        Assert.IsType<PSCustomObject>(right.BaseObject);
        Assert.Equal("", right.BaseObject.ToString());
        Assert.Equal("Reviewer", right.ToString());
    }

    [Theory]
    [InlineData("deserialized")]
    [InlineData("strings")]
    [InlineData("wrapped")]
    [InlineData("text")]
    public void EachRight_IsReadByItsOwnText_InEveryShape(string shape)
    {
        Assert.Equal(["Reviewer"], CalendarPermissionService.AccessRightsOf(Row(shape, "Reviewer")));
        Assert.Equal(["ReadItems", "FolderVisible"], CalendarPermissionService.AccessRightsOf(Row(shape, "ReadItems", "FolderVisible")));
    }

    // One text, comma-joined and padded, of one level is that level; a deserialized single right is read by its own text.
    [Fact]
    public void ASingleText_IsItsParts_AndASingleDeserializedRight_IsItsOwnText()
    {
        var row = new PSObject();
        row.Properties.Add(new PSNoteProperty("AccessRights", new PSObject(" Reviewer , ")));
        Assert.Equal(["Reviewer"], CalendarPermissionService.AccessRightsOf(row));

        var single = new PSObject();
        single.Properties.Add(new PSNoteProperty("AccessRights", new StandInRight("Editor")));
        Assert.Equal(["Editor"], CalendarPermissionService.AccessRightsOf((PSObject)PSSerializer.Deserialize(PSSerializer.Serialize(single, 3))));
    }

    [Theory]
    [InlineData("deserialized")]
    [InlineData("strings")]
    [InlineData("wrapped")]
    public void AnEmptyCollection_HoldsNoRights(string shape) =>
        Assert.Empty(CalendarPermissionService.AccessRightsOf(Row(shape)));
}
