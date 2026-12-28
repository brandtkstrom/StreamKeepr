using System.Security.Claims;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Whose viewing state is read or written (ADR-0025): one signed-in person, by Twitch user id, or
/// everyone who is signed out, as one viewer. Viewing state only; never an authorization check.
/// </summary>
public sealed record Viewer
{
    /// <summary>Everyone who is signed out. The hyphen keeps the key out of the Twitch id space.</summary>
    public static readonly Viewer SignedOut = new("signed-out");

    /// <summary>
    /// A sign-in that carries no user id. It has no viewing state: it reads nothing and writes
    /// nothing, so it can never land in the shared set or be keyed by a login.
    /// </summary>
    public static readonly Viewer Unknown = new("no-id");

    private Viewer(string key) => Key = key;

    /// <summary>The value stored with each row. Personal data: never log it.</summary>
    public string Key { get; }

    public bool IsPerson => this != SignedOut && this != Unknown;

    public static Viewer Person(string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var viewer = new Viewer(userId);
        return viewer.IsPerson
            ? viewer
            : throw new ArgumentException("The user id is a reserved viewer key.", nameof(userId));
    }

    /// <summary>The viewer with this stored <see cref="Key"/>, reserved keys included.</summary>
    public static Viewer FromKey(string key) =>
        key == SignedOut.Key ? SignedOut : key == Unknown.Key ? Unknown : Person(key);

    public static Viewer Of(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.Identity?.IsAuthenticated != true)
            return SignedOut;

        string? userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        return string.IsNullOrWhiteSpace(userId) ? Unknown : Person(userId);
    }

    /// <summary>Says which kind of viewer this is, without the id, so a log line cannot leak it.</summary>
    public override string ToString() =>
        this == SignedOut ? "signed-out viewer" : this == Unknown ? "viewer without an id" : "signed-in viewer";
}
