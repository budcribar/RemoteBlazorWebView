using PeakSWC.RemoteWebView;

namespace StaticContentCache.Tests;

public class AppMessageWireTests
{
    [Fact]
    public void A_message_name_is_one_to_128_printable_ascii_characters_without_spaces()
    {
        Assert.False(AppMessageWire.IsValidName(null));
        Assert.False(AppMessageWire.IsValidName(""));
        Assert.True(AppMessageWire.IsValidName("!"));
        Assert.True(AppMessageWire.IsValidName("~"));
        Assert.True(AppMessageWire.IsValidName("checks.run@1"));
        Assert.False(AppMessageWire.IsValidName(" "));
        Assert.False(AppMessageWire.IsValidName("a b"));
        Assert.False(AppMessageWire.IsValidName("\tname"));
        Assert.False(AppMessageWire.IsValidName("\u007f"));
        Assert.False(AppMessageWire.IsValidName("caf\u00e9"));
        Assert.True(AppMessageWire.IsValidName(new string('a', AppMessageWire.MaxNameLength)));
        Assert.False(AppMessageWire.IsValidName(new string('a', AppMessageWire.MaxNameLength + 1)));
    }
}
