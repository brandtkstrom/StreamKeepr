using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Ui;

/// <summary>
/// Whose viewing state this page reads and writes (ADR-0025). Settled once, from the sign-in the
/// page was opened with, and fixed for the page's life: a sign-in that lapses, or a reconnect that
/// brings a different one, never moves the page to another viewer. For viewing state only; admin
/// rights come from the authentication state, which does change.
/// </summary>
/// <remarks>
/// A page can outlive its circuit: resuming one that the server let go starts a new circuit, and a
/// new instance of this service, under whoever is signed in by then. The key therefore travels in
/// Blazor's persisted component state, which the server encrypts, and wins over that sign-in.
/// </remarks>
public sealed class CurrentViewer(IViewingStore viewing)
{
    private Viewer? _viewer;
    private bool _read;

    /// <summary>The page's viewer. Signed out when nothing has said otherwise.</summary>
    public Viewer Value
    {
        get
        {
            _read = true;
            return _viewer ?? Viewer.SignedOut;
        }
    }

    /// <summary>
    /// For the framework only: saved when the page is prerendered or its circuit is let go, and
    /// restored after <see cref="Settle"/> but before any component renders.
    /// </summary>
    [PersistentState]
    public string? PersistedKey
    {
        get => _viewer?.Key;
        set
        {
            if (value is not null)
                Use(Viewer.FromKey(value));
        }
    }

    /// <summary>Settles the viewer from the page's first sign-in state; later calls do nothing.</summary>
    public void Settle(ClaimsPrincipal user)
    {
        if (_viewer is not null)
            return;

        Viewer viewer = Viewer.Of(user);
        Use(viewer);
        // Not awaited: the claim is in memory at once, and its write is logged if it fails.
        _ = viewing.ClaimAsync(viewer);
    }

    private void Use(Viewer viewer)
    {
        if (_read && viewer != (_viewer ?? Viewer.SignedOut))
        {
            throw new InvalidOperationException(
                "Viewing state was read before the page's viewer was settled.");
        }

        _viewer = viewer;
    }
}
