using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using StreamKeepr.Components;

namespace StreamKeepr.Tests.Ui;

/// <summary>One call a component made into the island registry.</summary>
/// <param name="Invoked">The registry function the component called: boot, update, call or dispose.</param>
/// <param name="Island">The registered island name, e.g. <c>chat</c>.</param>
/// <param name="Verb">The island-facing verb: <c>boot</c>, <c>update</c>, <c>dispose</c>, or the named verb of a call.</param>
/// <param name="Arguments">The arguments the island sees: everything the C# side passed after the root element.</param>
internal sealed record IslandCall(string Invoked, string Island, string Verb, IReadOnlyList<object?> Arguments, ElementReference? Root)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The argument at <paramref name="index"/>, serialized the way Blazor sends it.</summary>
    public JsonElement Json(int index) => JsonSerializer.SerializeToElement(Arguments[index], Web);
}

internal static class IslandInterop
{
    /// <summary>The module path every island call goes through.</summary>
    public const string Registry = Islands.ModulePath;

    /// <summary>Every island call the runtime has seen, in the order the UI made them.</summary>
    public static IReadOnlyList<IslandCall> IslandCalls(this BunitContext context) =>
        [.. context.JSInterop.Invocations.Select(Read).OfType<IslandCall>()];

    /// <summary>Every island call the runtime has seen for <paramref name="island"/>, in the order the UI made them.</summary>
    public static IReadOnlyList<IslandCall> IslandCalls(this BunitContext context, string island) =>
        [.. context.IslandCalls().Where(call => call.Island == island)];

    /// <summary>
    /// Points interop at the island registry and lets any call through, so a component test asserts
    /// through <see cref="IslandCalls(BunitContext)"/> instead of stubbing a collocated module.
    /// </summary>
    public static BunitJSModuleInterop Setup(this BunitContext context)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        BunitJSModuleInterop module = context.JSInterop.SetupModule(Registry);
        module.Mode = JSRuntimeMode.Loose;
        return module;
    }

    /// <summary>Reads one interop invocation as an island call, or null when it is not one.</summary>
    private static IslandCall? Read(JSRuntimeInvocation invocation)
    {
        // The seam imports the registry once, then calls on that module reference, so an island call
        // is identified by the registry function it invokes:
        // boot/update: (<island>, <root>[, <args>])
        // call:        (<island>, <root>, <verb>[, <args>])
        // dispose:     (<island>, <root>)
        string invoked = invocation.Identifier;
        if (invoked is not ("boot" or "update" or "call" or "dispose"))
            return null;

        object?[] args = [.. invocation.Arguments];
        if (args.Length < 2 || args[0] is not string island)
            throw Unreadable("its first arguments are not an island and a root", args);

        bool named = invoked == "call";
        if ((named && args.Length < 3) || (named && args[2] is not string))
            throw Unreadable("a call must name the island verb as its third argument", args);

        int spreadIndex = named ? 3 : 2;
        if (args.Length > spreadIndex && args[spreadIndex] is not object?[])
        {
            // The C# seam always sends an array after the root; anything else means a call site
            // stopped naming an island and started hand-rolling the interop.
            throw Unreadable("the argument after the root is not an array", args);
        }

        object?[] spread = args.Length > spreadIndex ? (object?[])args[spreadIndex]! : [];
        return new IslandCall(invoked, island, named ? (string)args[2]! : invoked, spread,
            args[1] as ElementReference?);
    }

    /// <summary>A registry invocation this reader cannot make sense of is a defect, not a skip.</summary>
    private static InvalidOperationException Unreadable(string why, object?[] args) =>
        new($"An island call reached the registry with a shape the seam never sends: {why} "
            + $"(arguments: {string.Join(", ", args.Select(a => a?.GetType().Name ?? "null"))}).");
}
