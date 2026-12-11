using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace StreamKeepr.Components;

/// <summary>
/// The C# side of <c>wwwroot/js/islands.js</c>. A call site names an island and a verb; the module
/// path and the island's factory live on the JS side, so neither is spelled twice.
/// </summary>
internal static class Islands
{
    /// <summary>The registry the browser imports. Every island call goes through it.</summary>
    public const string ModulePath = "./js/islands.js";

    /// <summary>
    /// The imported registry, one per circuit. Blazor resolves an interop call on a path as a JS
    /// expression rather than importing a module, so the module is imported once with <c>import</c>
    /// and every call goes through the reference it answers with. The table is keyed by the runtime,
    /// so a circuit that ends takes its reference with it.
    /// </summary>
    private static readonly ConditionalWeakTable<IJSRuntime, Task<IJSObjectReference>> Imported = new();

    // The seam lets an interop failure reach the component that owns the recovery policy: some
    // degrade (the shell still opens its drawer), some navigate (the settings exit), and each decides
    // whether the circuit is gone or the island broke. Catching here would flatten those decisions.
    // The release path below is the one call that decides for itself, and it is guarded.
#pragma warning disable BL0016 // JS interop call is not guarded with a try/catch block

    /// <summary>Creates the island for <paramref name="root"/>, replacing any it already held.</summary>
    public static async ValueTask BootAsync(
        IJSRuntime js, string island, ElementReference root, params object?[] args) =>
        await (await ModuleAsync(js).ConfigureAwait(false))
            .InvokeVoidAsync("boot", island, root, args).ConfigureAwait(false);

    /// <summary>A render: the island receives its new view.</summary>
    public static async ValueTask UpdateAsync(
        IJSRuntime js, string island, ElementReference root, params object?[] args) =>
        await (await ModuleAsync(js).ConfigureAwait(false))
            .InvokeVoidAsync("update", island, root, args).ConfigureAwait(false);

    /// <summary>A command on the island's instance.</summary>
    public static async ValueTask CallAsync(
        IJSRuntime js, string island, string verb, ElementReference root, params object?[] args) =>
        await (await ModuleAsync(js).ConfigureAwait(false))
            .InvokeVoidAsync("call", island, root, verb, args).ConfigureAwait(false);

    /// <summary>
    /// A command whose verb answers with a value. Only call it behind a successful boot: a call into
    /// an island that is not attached answers <see langword="default"/>, which reads as a real
    /// negative answer rather than as "the island was not there".
    /// </summary>
    public static async ValueTask<T> CallAsync<T>(
        IJSRuntime js, string island, string verb, ElementReference root, params object?[] args) =>
        await (await ModuleAsync(js).ConfigureAwait(false))
            .InvokeAsync<T>("call", island, root, verb, args).ConfigureAwait(false);

#pragma warning restore BL0016

    /// <summary>
    /// Releases the island for <paramref name="root"/>, if it holds one. A release is the one call
    /// with no recovery decision behind it — the island, its root and possibly the whole circuit are
    /// going away — so it reports nothing: an island that was never booted, an import that never
    /// finished and a circuit that has already disconnected all mean the same thing, and the JS
    /// registry treats a root it does not hold as a no-op too.
    /// </summary>
    public static async ValueTask DisposeAsync(IJSRuntime js, string island, ElementReference root)
    {
        if (!Imported.TryGetValue(js, out Task<IJSObjectReference>? imported))
            return;

        IJSObjectReference module;
        try
        {
            module = await imported.ConfigureAwait(false);
        }
        catch (Exception error) when (error is JSDisconnectedException or JSException or OperationCanceledException or ObjectDisposedException)
        {
            // The import never finished and the boot that wanted it already reported why, so there is
            // no island to release. Anything else is a defect worth seeing, not a release to swallow.
            // JSDisconnectedException is not a JSException, so a release that arrives after the circuit
            // died has to name it here as well as on the invoke below.
            return;
        }

        try
        {
            await module.InvokeVoidAsync("dispose", island, root).ConfigureAwait(false);
        }
        catch (JSDisconnectedException)
        {
            // The circuit is gone and the island went with the page: nothing is left to release.
        }
    }

    /// <summary>
    /// The circuit's imported registry, imported on first use. A failed import is not remembered, so
    /// the next call tries again rather than replaying one failure for the life of the circuit.
    /// </summary>
    private static Task<IJSObjectReference> ModuleAsync(IJSRuntime js) =>
        // GetValue adds atomically: a second first call on one circuit waits on the task the first
        // one stored instead of racing it into the table.
        Imported.GetValue(js, ImportAsync);

    private static async Task<IJSObjectReference> ImportAsync(IJSRuntime js)
    {
        try
        {
            return await js.InvokeAsync<IJSObjectReference>("import", ModulePath).ConfigureAwait(false);
        }
        catch
        {
            _ = Imported.Remove(js);
            throw;
        }
    }
}

#pragma warning restore BL0016 // JS interop call is not guarded with a try/catch block
