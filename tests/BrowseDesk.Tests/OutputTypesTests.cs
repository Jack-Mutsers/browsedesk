using BrowseDesk.Core.Outputs;

namespace BrowseDesk.Tests;

public class OutputTypesTests
{
    [Fact]
    public void OffersTheSystemsThatAnswerHere()
    {
        Assert.Equal(["google", "sonos", "this-pc"], OutputTypes.Shown([("sonos", true), ("google", true)]));
        Assert.Equal(["sonos", "this-pc"], OutputTypes.Shown([("sonos", true), ("google", false), ("google", false)]));
        Assert.Equal(["google", "this-pc"], OutputTypes.Shown([("sonos", false), ("google", true)]));
    }

    [Fact]
    public void WhenNothingAnswersTheKnownSystemsStay()
    {
        Assert.Equal(["sonos", "this-pc"], OutputTypes.Shown([("sonos", false)]));
        Assert.Equal(["google", "sonos", "this-pc"], OutputTypes.Shown([]));
    }

    [Theory]
    [InlineData("google", "sonos")]
    [InlineData("sonos", "sonos")]
    [InlineData("this-pc", "this-pc")]
    [InlineData("something-old", "sonos")]
    public void TheOtherSystemShowsWhereTheChosenOneIsNot(string preferred, string shown) =>
        Assert.Equal(shown, OutputTypes.Choose(preferred, ["sonos", "this-pc"]));
}
