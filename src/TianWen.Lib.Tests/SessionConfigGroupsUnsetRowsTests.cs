using System.Linq;
using Shouldly;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A time nobody set is not a time of none: the run goes by its default, and the row says which. The rows for a rising target and for a clouded sky said
/// "None" for waits of fifteen and ten minutes.
/// </summary>
public class SessionConfigGroupsUnsetRowsTests
{
    private static ConfigFieldDescriptor Row(string label)
        => SessionConfigGroups.Groups.SelectMany(static g => g.Fields).Single(f => f.Label == label);

    [Theory]
    [InlineData("Recovery Grace", "Auto (3min)", "3min", "4min")]
    [InlineData("Max Wait Rising", "Auto (15min)", "15min", "30min")]
    [InlineData("Recovery Timeout", "Auto (10min)", "10min", "15min")]
    public void AWaitNobodySetSaysHowLongItIsAndStepsFromThere(string label, string unset, string first, string second)
    {
        var row = Row(label);
        var config = new SessionConfiguration();

        row.FormatValue(config).ShouldBe(unset);
        row.FormatValue(row.Decrement(config)).ShouldBe(unset, "there is nothing under it");
        var set = row.Increment(config);
        row.FormatValue(set).ShouldBe(first, "the wait that was in force, now set");
        row.FormatValue(row.Increment(set)).ShouldBe(second);
        while (row.FormatValue(set) is var value && value != unset)
        {
            set = row.Decrement(set);
            row.FormatValue(set).ShouldNotBe(value, "each step down is one");
        }
        set.ShouldBe(config, "under the shortest wait it is not set again");
    }

    [Fact]
    public void NoRowSaysNoneForWhatTheRunDecidesItself()
        => SessionConfigGroups.Groups.SelectMany(static g => g.Fields).Where(static f => f.Kind is ConfigFieldKind.NullableTimeSpanStepper)
            .Select(static f => f.FormatValue(new SessionConfiguration())).ShouldAllBe(static value => value.StartsWith("Auto ("));
}
