using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class ChatPanelTests
{
    [Theory]
    [InlineData("https://play.sooplive.com/Streamer/123?foo=bar", "https://play.sooplive.com/streamer/123?vtype=chat")]
    [InlineData("https://play.sooplive.co.kr/abc_1", "https://play.sooplive.co.kr/abc_1/22?vtype=chat")]
    public void PopupBelongsToTheCurrentPlayer(string player, string popup)
    {
        Assert.True(SoopChat.FromPlayer(player)!.MatchesPopup(popup));
        Assert.Null(SoopChat.FromPlayer(popup));
    }

    [Theory]
    [InlineData("https://play.sooplive.com/b/12?vtype=chat")]
    [InlineData("https://play.sooplive.com/a/13?vtype=chat")]
    [InlineData("https://play.sooplive.com/a/12?vtype=chat&vtype=live")]
    [InlineData("https://play.sooplive.com/a/12")]
    [InlineData("https://play.sooplive.com/a?vtype=chat")]
    [InlineData("https://play.sooplive.com.evil.example/a/12?vtype=chat")]
    [InlineData("http://play.sooplive.com/a/12?vtype=chat")]
    public void RejectOtherStreamsAndPlaybackPages(string popup) =>
        Assert.False(SoopChat.FromPlayer("https://play.sooplive.com/a/12")!.MatchesPopup(popup));

    [Theory]
    [InlineData("about:blank")]
    [InlineData("https://example.com/live")]
    [InlineData("https://play.sooplive.com/a/0")]
    [InlineData("https://play.sooplive.com/a/notanumber")]
    [InlineData("https://play.sooplive.com/a/12/extra")]
    [InlineData("https://vod.sooplive.com/a/10")]
    [InlineData("https://play.sooplive.com:8000/a/10")]
    [InlineData("https://user@play.sooplive.com/a/10")]
    public void UnsupportedSourcesHaveNoChat(string url) => Assert.Null(SoopChat.FromPlayer(url));
}
