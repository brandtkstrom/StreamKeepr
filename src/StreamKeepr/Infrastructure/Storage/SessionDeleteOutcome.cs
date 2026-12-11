namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// What <see cref="SessionStore.DeleteAsync"/> decided. Every member is a reason a caller has to
/// tell apart: one means the record is gone, three mean nothing was deleted, and the last is the
/// caller declining through its own precondition.
/// </summary>
public enum SessionDeleteOutcome
{
    /// <summary>
    /// No delete ran: a defaulted outcome. It must never be the one that authorizes removing a
    /// folder, which is why <see cref="Deleted"/> is not the zero value.
    /// </summary>
    Unknown = 0,

    /// <summary>The record is gone; the caller removes the folder and its own caches.</summary>
    Deleted,

    /// <summary>No record under that scope: already deleted.</summary>
    NotFound,

    /// <summary>The scope names a channel the record does not, so they describe different sessions.</summary>
    ChannelMismatch,

    /// <summary>
    /// The session is not complete, which today means it is still being captured. A future status
    /// that also wants its own answer needs its own member rather than falling in here.
    /// </summary>
    StillRecording,

    /// <summary>The caller's precondition declined; a later attempt can still succeed.</summary>
    RefusedByPrecondition,
}
