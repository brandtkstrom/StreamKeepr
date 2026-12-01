using StreamKeepr.Infrastructure.Twitch;

namespace StreamKeepr.Tests.Twitch;

public sealed class TwitchUserIdTests
{
    [Theory]
    [InlineData("1")]
    [InlineData("71092938")]
    [InlineData("12345678901234567890")]
    public void Numeric_ids_up_to_twenty_digits_are_valid(string id) =>
        Assert.True(TwitchUserId.IsValid(id));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("12a")]
    [InlineData("-1")]
    [InlineData("123456789012345678901")]
    public void Anything_else_is_invalid(string? id) =>
        Assert.False(TwitchUserId.IsValid(id));
}
