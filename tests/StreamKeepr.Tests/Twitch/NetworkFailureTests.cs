using System.Net.Sockets;
using System.Security.Authentication;
using Polly.CircuitBreaker;
using Polly.Timeout;
using StreamKeepr.Infrastructure.Http;
using StreamKeepr.Infrastructure.Twitch;

namespace StreamKeepr.Tests.Twitch;

public sealed class NetworkFailureTests
{
    [Fact]
    public void A_reset_connection_under_wrappers_is_expected_and_names_the_socket_error()
    {
        var failure = new TwitchApiException(
            "Twitch request failed.",
            new HttpRequestException(
                "An error occurred while sending the request.",
                new IOException(
                    "Unable to read data from the transport connection.",
                    new SocketException((int)SocketError.ConnectionReset))));

        Assert.True(NetworkFailure.TryDescribe(failure, out string? description));
        Assert.StartsWith("SocketException (ConnectionReset): ", description, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pipeline_timeout_wrapping_a_cancellation_is_expected()
    {
        var failure = new TwitchApiException(
            "Twitch request failed.",
            new TimeoutRejectedException(
                "The operation didn't complete within the allowed timeout of '00:00:10'.",
                new OperationCanceledException()));

        Assert.True(NetworkFailure.TryDescribe(failure, out string? description));
        Assert.StartsWith("TimeoutRejectedException: ", description, StringComparison.Ordinal);
    }

    [Fact]
    public void An_open_circuit_is_expected()
    {
        Assert.True(NetworkFailure.TryDescribe(
            new BrokenCircuitException("The circuit is now open."), out string? description));
        Assert.Equal("BrokenCircuitException: The circuit is now open.", description);
    }

    [Fact]
    public void An_unexpected_innermost_failure_keeps_its_stack_even_under_a_network_wrapper()
    {
        var failure = new HttpRequestException(
            "The SSL connection could not be established.",
            new AuthenticationException("The remote certificate is invalid."));

        Assert.False(NetworkFailure.TryDescribe(failure, out string? description));
        Assert.Null(description);
    }

    [Fact]
    public void A_programming_error_is_not_expected()
    {
        Assert.False(NetworkFailure.TryDescribe(new InvalidOperationException("bug"), out _));
    }
}
