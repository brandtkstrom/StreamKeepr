using System.Linq.Expressions;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Narrows a chat query to one chatter. Twitch user ID is the stable identity (logins can be
/// renamed); the login is only the fallback for a message that carries no ID. Exactly one of
/// the two is set, which <see cref="TryCreate"/> guarantees.
/// </summary>
public sealed record ChatUserFilter
{
    /// <summary>The longest ID or login accepted; Twitch's own limits are far lower.</summary>
    public const int MaxLength = 64;

    private ChatUserFilter(string? userId, string? login)
    {
        UserId = userId;
        Login = login;
        _matches = new Lazy<Func<ChatMessageRow, bool>>(() => Predicate.Compile());
    }

    public string? UserId { get; }

    public string? Login { get; }

    /// <summary>
    /// Builds the filter from the raw parameters, where null means the parameter was absent.
    /// Returns true with a null filter when both are absent (unfiltered), and false when both
    /// are present or the one present is blank or longer than <see cref="MaxLength"/>.
    /// </summary>
    public static bool TryCreate(string? userId, string? login, out ChatUserFilter? filter)
    {
        filter = null;
        if (userId is null && login is null)
            return true;

        if (userId is not null && login is not null)
            return false;

        string value = userId ?? login!;
        if (value.Length is 0 or > MaxLength)
            return false;

        filter = userId is not null ? new ChatUserFilter(value, null) : new ChatUserFilter(null, value);
        return true;
    }

    /// <summary>
    /// The one definition of which rows belong to the chatter, as an expression so the record
    /// store applies it in the query (a filtered read then never loads other chatters' rows)
    /// and <see cref="Matches"/> applies the same rule in memory.
    /// </summary>
    public Expression<Func<ChatMessageRow, bool>> Predicate
    {
        get
        {
            string? userId = UserId;
            string? login = Login?.ToLowerInvariant();
            return userId is not null
                ? row => row.UserId == userId
                : row => (row.UserId == null || row.UserId == "") && row.Login.ToLower() == login;
        }
    }

    public bool Matches(ChatMessageRow row) => _matches.Value(row);

    private readonly Lazy<Func<ChatMessageRow, bool>> _matches;
}
