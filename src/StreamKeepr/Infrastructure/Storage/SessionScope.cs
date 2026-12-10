using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using StreamKeepr.Domain;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// A session's one identity: the channel and id it is addressed by, and the folder those resolve
/// to under the recordings root. A caller builds it once — an unsafe channel or id is rejected
/// here, never downstream — and the store's path-addressed half takes it instead of a folder
/// string, so a session cannot be addressed by two different spellings.
/// </summary>
public sealed record SessionScope
{
    private SessionScope(string channel, string id, string folder)
    {
        Channel = channel;
        Id = id;
        Folder = folder;
    }

    /// <summary>The validated Twitch login the session was recorded for.</summary>
    public string Channel { get; }

    /// <summary>The validated session id (<see cref="Session.IsValidId"/>).</summary>
    public string Id { get; }

    /// <summary>
    /// The session folder: absolute, without a trailing separator. Canonical, so it is also the
    /// key of the session's lock.
    /// </summary>
    public string Folder { get; }

    /// <summary>
    /// Resolves the scope of an address that came from outside — a route, a query string or a
    /// stored summary. Returns false, never throwing, when the channel or id is not a safe folder.
    /// </summary>
    public static bool TryCreate(
        string recordingsRoot,
        string? channel,
        string? id,
        [NotNullWhen(true)] out SessionScope? scope)
    {
        if (!RecordingsPath.TryResolveSession(recordingsRoot, channel, id, out string folder))
        {
            scope = null;
            return false;
        }

        scope = new SessionScope(channel, id, folder);
        return true;
    }

    /// <summary>
    /// Resolves the scope of a stored summary, the shape every reader of the library holds.
    /// </summary>
    public static bool TryCreate(
        string recordingsRoot, RecordingSummary summary, [NotNullWhen(true)] out SessionScope? scope)
    {
        ArgumentNullException.ThrowIfNull(summary);

        return TryCreate(recordingsRoot, summary.Channel, summary.Id, out scope);
    }

    /// <summary>
    /// The scope of a session the recorder just created. It is not re-validated: the recorder
    /// built the folder from a validated login and a derived id. It is still canonicalised, so it
    /// compares equal to the scope an address resolves to.
    /// </summary>
    internal static SessionScope For(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);

        string folder = RecordingsPath.Canonical(session.Directory);
        Debug.Assert(Path.IsPathFullyQualified(folder), "A session scope must be an absolute path.");

        return new SessionScope(session.Channel, session.Id, folder);
    }

    public override string ToString() => Folder;
}
