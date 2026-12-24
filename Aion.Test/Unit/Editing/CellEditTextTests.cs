using System.Globalization;
using Aion.Components.Querying.Editing;
using Aion.Contracts.Database;
using Aion.Contracts.Database.Dialects;
using Shouldly;

namespace Aion.Test.Unit.Editing;

public class CellEditTextTests
{
    [Fact]
    public void From_Null_IsNull()
    {
        CellEditText.From(null).ShouldBeNull();
        CellEditText.From(DBNull.Value).ShouldBeNull();
    }

    [Fact]
    public void From_Numbers_KeepEveryDigitAndIgnoreTheCurrentCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            CellEditText.From(259.96999999999997).ShouldBe("259.96999999999997");
            CellEditText.From(1234.5m).ShouldBe("1234.5");
            CellEditText.From(150L).ShouldBe("150");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void From_DatesAndBooleans_UseTheTextSqlReads()
    {
        CellEditText.From(new DateTime(2024, 12, 31, 8, 30, 0)).ShouldBe("2024-12-31 08:30:00");
        CellEditText.From(new DateTime(2024, 12, 31), "date").ShouldBe("2024-12-31");
        CellEditText.From(true).ShouldBe("true");
    }

    [Fact]
    public void CanEdit_IsFalseForBinaryValues()
    {
        CellEditText.CanEdit(new byte[] { 1, 2 }).ShouldBeFalse();
        CellEditText.CanEdit("text").ShouldBeTrue();
        CellEditText.CanEdit(null).ShouldBeTrue();
    }

    [Fact]
    public void Resolve_TextThatStillReadsAsTheOriginal_KeepsTheOriginalValue()
    {
        object original = 150L;

        CellEditText.Resolve("150", original).ShouldBeSameAs(original);
    }

    [Fact]
    public void Resolve_NullForANullOriginal_IsNull()
    {
        CellEditText.Resolve(null, null).ShouldBeNull();
    }

    [Fact]
    public void Resolve_ChangedText_IsTheText()
    {
        CellEditText.Resolve("151", 150L).ShouldBe("151");
    }

    [Fact]
    public void Resolve_EmptyText_IsAnEmptyStringNotNull()
    {
        CellEditText.Resolve("", "USB-C Hub").ShouldBe("");
    }

    [Fact]
    public void Resolve_Null_IsNullEvenWhenTheOriginalHadAValue()
    {
        CellEditText.Resolve(null, "USB-C Hub").ShouldBeNull();
    }

    private static readonly EditableColumn Flag = new(true, true, false, null, IsBoolean: true);

    // MySQL stores BOOLEAN as tinyint(1) and rejects the text 'false' there, so the words become a real boolean.
    [Theory]
    [InlineData("false", true, false)]
    [InlineData("TRUE", false, true)]
    [InlineData(" true ", null, true)]
    public void Resolve_TheWordsOfABooleanInAFlagColumn_AreABoolean(string text, bool? original, bool expected)
    {
        CellEditText.Resolve(text, original, rules: Flag).ShouldBe(expected);
    }

    [Fact]
    public void Resolve_OtherTextInAFlagColumn_StaysText()
    {
        CellEditText.Resolve("1", false, rules: Flag).ShouldBe("1");
        CellEditText.Resolve("maybe", false, rules: Flag).ShouldBe("maybe");
    }

    [Fact]
    public void Resolve_TheWordsOfABooleanInATextColumn_StayText()
    {
        var text = new EditableColumn(true, true, true, null);

        CellEditText.Resolve("false", "true", rules: text).ShouldBe("false");
    }

    [Theory]
    [InlineData("one\r\ntwo", "one\ntwo")]
    [InlineData("one\rtwo", "one\ntwo")]
    public void Resolve_OnlyTheLineEndingsDiffer_KeepsTheOriginalValue(string original, string fromTextArea)
    {
        CellEditText.Resolve(fromTextArea, original).ShouldBeSameAs(original);
    }

    [Theory]
    [InlineData("one\r\ntwo", "one\r\n2\r\nthree")]
    [InlineData("one\ntwo", "one\n2\nthree")]
    public void Resolve_EditedLines_KeepTheOriginalsLineEndings(string original, string expected)
    {
        CellEditText.Resolve("one\n2\nthree", original).ShouldBe(expected);
    }

    private static readonly DateTime Local = new(2024, 12, 31, 8, 30, 0);
    private static readonly DateTime Utc = new(2024, 12, 31, 8, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("2024-03-04 09:15:30.5", "N'2024-03-04T09:15:30.5'")]
    [InlineData("2024-03-04T09:15", "N'2024-03-04T09:15:00'")]
    [InlineData("2024/3/4 9:15 PM", "N'2024-03-04T21:15:00'")]
    [InlineData(" 2024-03-04 ", "N'2024-03-04T00:00:00'")]
    public void Resolve_AnEditedDateTime_IsWrittenTheWayEverySessionLanguageReads(string text, string expected)
    {
        SqlServerDialect.Instance.FormatLiteral(CellEditText.Resolve(text, Local, "datetime")).ShouldBe(expected);
    }

    [Fact]
    public void From_AUtcTime_ShowsItsOffset()
    {
        CellEditText.From(Utc, "timestamp with time zone").ShouldBe("2024-12-31 08:30:00 +00:00");
    }

    [Theory]
    [InlineData("2024-12-31 09:30:00", 9)]
    [InlineData("2024-12-31 09:30:00 +00:00", 9)]
    [InlineData("2024-12-31 09:30:00Z", 9)]
    [InlineData("2024-12-31 09:30:00+02:00", 7)]
    [InlineData("2024-12-31 09:30:00+02", 7)]
    public void Resolve_AnEditedUtcTime_NeverDependsOnTheSessionTimeZone(string text, int utcHour)
    {
        PostgreSqlDialect.Instance.FormatLiteral(CellEditText.Resolve(text, Utc, "timestamp with time zone"))
            .ShouldBe($"'2024-12-31T{utcHour:00}:30:00Z'");
    }

    [Fact]
    public void Resolve_AUtcTimeRetypedWithoutItsOffset_IsNoChange()
    {
        CellEditText.Resolve("2024-12-31 08:30:00", Utc).ShouldBe(Utc);
    }

    [Fact]
    public void Resolve_AnEditedOffsetTime_KeepsTheOffsetTyped()
    {
        var original = new DateTimeOffset(2024, 12, 31, 8, 30, 0, TimeSpan.FromHours(2));

        SqlServerDialect.Instance.FormatLiteral(CellEditText.Resolve("2024-12-31 09:30:00 +02:00", original))
            .ShouldBe("N'2024-12-31T09:30:00+02:00'");
    }

    [Theory]
    [InlineData("now")]
    [InlineData("03/04/2024")]
    [InlineData("2024-02-30")]
    [InlineData("2024-12-31 09:30:00+02:00")]
    public void Resolve_TextThatIsNoPlainDate_IsLeftForTheServer(string text)
    {
        CellEditText.Resolve(text, Local, "timestamp").ShouldBe(text);
    }

    [Fact]
    public void Resolve_AnEditedDurationOfDays_IsWrittenInHours()
    {
        MySqlDialect.Instance.FormatLiteral(CellEditText.Resolve("1.03:00:00", new TimeSpan(26, 0, 0), "TIME")).ShouldBe("'27:00:00'");
        CellEditText.Resolve("5", new TimeSpan(26, 0, 0), "TIME").ShouldBe("5");
        CellEditText.Resolve("27:00:00", new TimeSpan(26, 0, 0), "TIME").ShouldBe("27:00:00");
    }

    private static object? ResolveNew(string text, string dataType, DatabaseType engine) => CellEditText.Resolve(
        text, null, dataType, EditableColumn.For("at", [new ColumnInfo { Name = "at", DataType = dataType, IsNullable = true }], engine));

    [Fact]
    public void Resolve_ADateTypedOverNull_FollowsTheColumnsType()
    {
        SqlServerDialect.Instance.FormatLiteral(ResolveNew("2024-03-04 09:15:00", "datetime", DatabaseType.SQLServer))
            .ShouldBe("N'2024-03-04T09:15:00'");
        PostgreSqlDialect.Instance.FormatLiteral(ResolveNew("2024-03-04 09:15:00", "timestamp with time zone", DatabaseType.PostgreSQL))
            .ShouldBe("'2024-03-04T09:15:00+00:00'");
    }

    [Fact]
    public void Resolve_ADateTypedOverNullWhereDatesAreText_StaysAsTyped()
    {
        ResolveNew("2024-03-04", "DATETIME", DatabaseType.SQLite).ShouldBe("2024-03-04");
        ResolveNew("2024-03-04", "text", DatabaseType.PostgreSQL).ShouldBe("2024-03-04");
    }

    [Fact]
    public void Resolve_AnOffsetChangedToTheSameInstant_IsAnEdit()
    {
        var original = new DateTimeOffset(2024, 3, 4, 10, 0, 0, TimeSpan.Zero);

        var edited = CellEditText.Resolve("2024-03-04 12:00:00 +02:00", original).ShouldBeOfType<DateTimeOffset>();

        edited.Offset.ShouldBe(TimeSpan.FromHours(2));
    }
}
