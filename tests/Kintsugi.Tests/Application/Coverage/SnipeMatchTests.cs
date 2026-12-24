using Kintsugi.Application.Coverage;
using static Kintsugi.Tests.Application.Coverage.CoverageTestData;

namespace Kintsugi.Tests.Application.Coverage;

public class SnipeMatchTests
{
    [Fact]
    public void OneLiveAsset_IsTheMatch_BySerial_IgnoringCaseAndSpaces()
    {
        var index = SnipeMatch.Index([AnAsset(1, "SERIAL0001")]);
        var result = SnipeMatch.Of(" serial0001 ", index);
        Assert.Equal(SnipeMatch.Matched, result.State);
        Assert.Equal(1, result.Asset!.AssetId);
    }

    [Fact]
    public void TwoLiveAssets_AreADuplicate_AndNoneIsChosen()
    {
        var index = SnipeMatch.Index([AnAsset(1, "SERIAL0001"), AnAsset(2, "SERIAL0001")]);
        var result = SnipeMatch.Of("SERIAL0001", index);
        Assert.Equal(SnipeMatch.Duplicate, result.State);
        Assert.Null(result.Asset);
    }

    [Fact]
    public void AnArchivedAsset_StandsOnlyWhenNoLiveOneDoes_AndTheNewestIdWins()
    {
        var withLive = SnipeMatch.Index([AnAsset(1, "SERIAL0001"), AnAsset(5, "SERIAL0001", "archived", archived: true)]);
        Assert.Equal(1, SnipeMatch.Of("SERIAL0001", withLive).Asset!.AssetId);

        var onlyArchived = SnipeMatch.Index([AnAsset(3, "SERIAL0001", "archived", archived: true), AnAsset(7, "SERIAL0001", "archived", archived: true)]);
        var result = SnipeMatch.Of("SERIAL0001", onlyArchived);
        Assert.Equal(SnipeMatch.Matched, result.State);
        Assert.Equal(7, result.Asset!.AssetId);
    }

    [Fact]
    public void NoAsset_IsNotInSnipe_AndAPlaceholderOrShortSerial_CannotBeMatched()
    {
        var index = SnipeMatch.Index([AnAsset(1, "SERIAL0001"), AnAsset(2, "None")]);
        Assert.Equal(SnipeMatch.NotInSnipe, SnipeMatch.Of("SERIAL9999", index).State);
        Assert.Equal(SnipeMatch.UnmatchableSerial, SnipeMatch.Of("None", index).State);
        Assert.Equal(SnipeMatch.UnmatchableSerial, SnipeMatch.Of("AB", index).State);
        Assert.Equal(SnipeMatch.UnmatchableSerial, SnipeMatch.Of("", index).State);
    }

    [Fact]
    public void TheLink_IsBuiltOnlyFromAnHttpsAddress()
    {
        Assert.Equal("https://snipe.example.com/hardware/42", SnipeMatch.LinkFor("https://snipe.example.com/", 42));
        Assert.Null(SnipeMatch.LinkFor("http://snipe.example.com", 42));
        Assert.Null(SnipeMatch.LinkFor(null, 42));
    }

    [Fact]
    public void Retired_IsArchivedOrAnythingButDeployable()
    {
        Assert.False(SnipeMatch.IsRetired(AnAsset(1, "S1")));
        Assert.True(SnipeMatch.IsRetired(AnAsset(2, "S2", "undeployable")));
        Assert.True(SnipeMatch.IsRetired(AnAsset(3, "S3", "pending")));
        Assert.True(SnipeMatch.IsRetired(AnAsset(4, "S4", "archived", archived: true)));
    }
}
