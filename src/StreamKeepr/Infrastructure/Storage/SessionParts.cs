using Microsoft.Extensions.Logging;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// The verdict on one observed part playlist (GLOSSARY: "Part health"). <see cref="Empty"/> and
/// <see cref="Malformed"/> are separate because a whole playlist with no segment line yet is
/// legitimate, while a partial write breaks the recorder contract and fails the live index.
/// </summary>
internal enum PartHealth
{
    /// <summary>A whole playlist with at least one complete segment line.</summary>
    Healthy,

    /// <summary>A whole playlist that has no complete segment line yet.</summary>
    Empty,

    /// <summary>Readable, but not a whole playlist: a partial write or foreign content.</summary>
    Malformed,

    /// <summary>The file could not be read; a later pass may succeed.</summary>
    Unreadable,
}

/// <summary>One part's observation, verdict and parse, from <see cref="SessionParts.ReadAsync"/>.</summary>
internal sealed class PartRead
{
    private readonly string? _content;
    private readonly ParsedPart? _parsed;
    private readonly Exception? _failure;

    public PartRead(
        PartFileObservation observation,
        PartHealth health,
        string? content,
        ParsedPart? parsed,
        Exception? failure = null)
    {
        Observation = observation;
        Health = health;
        _content = content;
        _parsed = parsed;
        _failure = failure;
    }

    public PartFileObservation Observation { get; }

    public PartHealth Health { get; }

    public int PartNumber => Observation.PartNumber;

    /// <summary>
    /// The part's text. Only an <see cref="PartHealth.Unreadable"/> part has none, so this throws
    /// instead of handing a caller a null it would have to check again.
    /// </summary>
    public string Text => _content ?? throw Missing("text");

    /// <summary>The parse. Only an <see cref="PartHealth.Unreadable"/> part has none.</summary>
    public ParsedPart Parsed => _parsed ?? throw Missing("parse");

    /// <summary>
    /// The read failure. Only an <see cref="PartHealth.Unreadable"/> part has one, so raising it
    /// is <see cref="Unreadable"/>; asking in any other state is a bug, not a null to branch on.
    /// </summary>
    public Exception Failure => _failure ?? throw Missing("read failure");

    public bool Unreadable => Health == PartHealth.Unreadable;

    private InvalidOperationException Missing(string what) =>
        new($"Part {PartNumber} is {Health}, so it has no {what} to give.");
}

/// <summary>Every part in a session folder, in ascending part order.</summary>
internal sealed record SessionPartsRead(IReadOnlyList<PartRead> Parts);

/// <summary>
/// The one place a part playlist is read and classified: observes a session folder's parts,
/// reads them, and gives each one a <see cref="PartHealth"/>. Callers keep their own reaction to a
/// verdict (skip, retry, fail the build, re-scan) and never decide completeness themselves. It
/// never logs a verdict: the verdict is the signal, and the caller decides whether a failure is a
/// warning, a retry, or an exception.
/// </summary>
internal static class SessionParts
{
    /// <summary>
    /// Reads <paramref name="directory"/>'s part playlists, delegating enumeration failures to
    /// <see cref="PartPlaylistScan.Observe"/>.
    /// </summary>
    public static Task<SessionPartsRead> ReadAsync(
        string directory, IPartPlaylistSource source, ILogger logger, CancellationToken ct) =>
        ReadAsync(PartPlaylistScan.Observe(directory, logger), source, ct);

    /// <summary>
    /// Reads the parts a caller has already observed. Callers that decide per part what to read
    /// (the live index, the recording timeline) use <see cref="ReadOneAsync"/> instead.
    /// </summary>
    public static async Task<SessionPartsRead> ReadAsync(
        IReadOnlyList<PartFileObservation> observed, IPartPlaylistSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(observed);
        ArgumentNullException.ThrowIfNull(source);

        var reads = new List<PartRead>(observed.Count);
        foreach (PartFileObservation observation in observed)
            reads.Add(await ReadOneAsync(observation, source, ct).ConfigureAwait(false));

        return new SessionPartsRead(reads);
    }

    /// <summary>
    /// Reads and classifies one observed part. The only place a part playlist is opened and
    /// judged; a caller decides what to do with the verdict.
    /// </summary>
    public static async Task<PartRead> ReadOneAsync(
        PartFileObservation observation, IPartPlaylistSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);

        string content;
        try
        {
            content = await source.ReadAsync(observation.Path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PartRead(observation, PartHealth.Unreadable, content: null, parsed: null, ex);
        }

        if (!PlaylistStitcher.IsCompletePart(content))
        {
            return new PartRead(
                observation,
                PartHealth.Malformed,
                content,
                PlaylistStitcher.ParsePart(observation.PartNumber, content));
        }

        ParsedPart parsed = PlaylistStitcher.ParsePart(observation.PartNumber, content);
        return new PartRead(
            observation, parsed.HasSegments ? PartHealth.Healthy : PartHealth.Empty, content, parsed);
    }
}
