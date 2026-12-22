using HMSync.Services;
using Xunit;

namespace HMSync.Tests;

public class SearchTextTests
{
    [Theory]
    [InlineData(245u, "T5")]
    [InlineData(383u, "T9S")]
    [InlineData(196u, "T13")]
    [InlineData(587u, "A12S")]
    [InlineData(805u, "O12S")]
    [InlineData(949u, "E12S")]
    [InlineData(1008u, "P4")]
    [InlineData(1154u, "P12S")]
    [InlineData(1232u, "M4S")]
    [InlineData(1327u, "M12S")]
    [InlineData(1238u, "绝伊甸 FRU")]
    [InlineData(128u, "")]
    public void DutyAlias_MapsRaidTerritories(uint territory, string expected) => Assert.Equal(expected, SearchText.DutyAlias(territory));

    [Theory]
    [InlineData("灯光 p4", true)]
    [InlineData("P4　灯光", true)]
    [InlineData("灯光 p6", false)]
    [InlineData("", true)]
    public void Matches_NeedsEveryTerm(string filter, bool expected)
        => Assert.Equal(expected, SearchText.Matches(SearchText.Terms(filter), "n4gw_p4-5_lig", "P4-5 灯光", null));
}
