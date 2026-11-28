using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Net.WebSockets;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace StreamKeepr.Infrastructure.Http;

/// <summary>
/// Recognizes the network failures the app expects and already recovers from (a reset
/// connection, a route change, an open circuit), so callers can log them in one line instead
/// of a full stack. Anything else is unexpected and keeps its stack.
/// </summary>
internal static class NetworkFailure
{
    /// <summary>
    /// Describes <paramref name="exception"/> when its innermost exception is an expected network
    /// failure, for example <c>SocketException (ConnectionReset): Connection reset by peer</c>.
    /// A cancellation wrapped by a pipeline timeout is skipped, so the timeout is what counts.
    /// Returns false for anything else, including an unexpected cause under a network wrapper
    /// (a TLS failure inside an <see cref="HttpRequestException"/> keeps its stack).
    /// </summary>
    public static bool TryDescribe(
        Exception exception, [NotNullWhen(true)] out string? description)
    {
        Exception innermost = exception;
        while (innermost.InnerException is { } inner
               && !(inner is OperationCanceledException && innermost is TimeoutRejectedException))
        {
            innermost = inner;
        }

        description = !IsExpected(innermost) ? null
            : innermost is SocketException socket
                ? $"{nameof(SocketException)} ({socket.SocketErrorCode}): {socket.Message}"
                : $"{innermost.GetType().Name}: {innermost.Message}";
        return description is not null;
    }

    private static bool IsExpected(Exception exception) =>
        exception is SocketException
            or IOException
            or WebSocketException
            or HttpRequestException
            or TimeoutException
            or TimeoutRejectedException
            or BrokenCircuitException;
}
