using Microsoft.Playwright;

namespace StreamKeepr.E2E;

/// <summary>
/// Waits and reads on the player's video element (docs/player-contract.md), shared by the
/// journeys that drive playback.
/// </summary>
internal static class PlayerHooks
{
    public const string VideoElement = "[data-sk='video']";

    /// <summary>Evaluates a boolean expression against the video element, e.g. <c>v => v.paused</c>.</summary>
    public static Task<bool> Video(IPage page, string expression) =>
        page.Locator(VideoElement).EvaluateAsync<bool>(expression);

    public static Task WaitForPlayingAsync(IPage page) =>
        page.WaitForFunctionAsync("!document.querySelector('[data-sk=video]').paused");

    public static Task WaitForPausedAsync(IPage page) =>
        page.WaitForFunctionAsync("document.querySelector('[data-sk=video]').paused");

    public static Task WaitForTimeAsync(IPage page, double seconds, double tolerance = 0.25) =>
        page.WaitForFunctionAsync(
            "([t, tol]) => Math.abs(document.querySelector('[data-sk=video]').currentTime - t) <= tol",
            new object[] { seconds, tolerance });
}
