using StreamKeepr.Infrastructure.Badges;
using StreamKeepr.Infrastructure.Catalogs;
using StreamKeepr.Infrastructure.Emotes;
using StreamKeepr.Infrastructure.Twitch;
using System.Net;

namespace StreamKeepr.Tests.Catalogs;

public sealed class CatalogFailureTests
{
    public static TheoryData<Exception, int?, string> Cases => new()
    {
        { BadgeCatalogException.InvalidPayload(), null, "invalid-payload" },
        { BadgeCatalogException.ResponseTooLarge(), null, "too-large" },
        { BadgeCatalogException.HttpFailure(503), 503, "http" },
        { EmoteProviderException.InvalidPayload("bttv", "BetterTTV", "global"), null, "invalid-payload" },
        { EmoteProviderException.ResponseTooLarge("bttv", "BetterTTV"), null, "too-large" },
        { new EmoteProviderException("ffz", 429, "rate limited"), 429, "http" },
        { new OperationCanceledException(), null, "timeout" },
        { new HttpRequestException("down", null, HttpStatusCode.BadGateway), 502, "transport" },
        { new HttpRequestException("down"), null, "transport" },
        { new TwitchApiException("Twitch returned HTTP 500."), null, "twitch-api" },
        { new InvalidOperationException("surprise"), null, "error" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Both_catalogs_share_one_reason_vocabulary(
        Exception exception, int? httpStatus, string reason) =>
        Assert.Equal((httpStatus, reason), CatalogFailure.Describe(exception));
}
