using System.Text.RegularExpressions;
using StreamKeepr.Components;

namespace StreamKeepr.Tests.Ui;

/// <summary>
/// The registry names islands in JS and every component names one in C#. A name that drifts on
/// either side fails in the browser only, so the two lists are checked against each other here.
/// </summary>
public sealed partial class IslandRegistryTests
{
    [Fact]
    public void Every_island_a_component_names_is_registered_and_every_registration_is_named()
    {
        (SortedSet<string> named, SortedSet<string> registered) = IslandNames();

        Assert.Equal(registered, named);
    }

    [Fact]
    public void The_registry_is_where_the_Csharp_seam_imports_it()
    {
        string path = Path.Combine(
            TestPaths.RepositoryRoot(),
            "src",
            "StreamKeepr",
            "wwwroot",
            Islands.ModulePath.TrimStart('.', '/'));

        Assert.True(File.Exists(path), $"the seam imports {Islands.ModulePath}, but {path} does not exist");
    }

    [Fact]
    public void Every_module_the_registry_records_exists()
    {
        string root = TestPaths.RepositoryRoot();
        SortedDictionary<string, string> modules = ModulePaths();

        Assert.NotEmpty(modules);
        foreach ((string island, string module) in modules)
        {
            // An island module is collocated with its component, so it is served from the project
            // root as a static web asset rather than from wwwroot.
            string path = Path.Combine(
                root, "src", "StreamKeepr", module.TrimStart('/'));
            Assert.True(File.Exists(path), $"island {island} points at {module}, which does not exist");
        }
    }

    /// <summary>The island names C# components declare and the registry's keys.</summary>
    private static (SortedSet<string> Named, SortedSet<string> Registered) IslandNames()
    {
        string root = TestPaths.RepositoryRoot();
        var named = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(
            Path.Combine(root, "src", "StreamKeepr", "Components"), "*.razor", SearchOption.AllDirectories))
        {
            string markup = File.ReadAllText(file);
            // Two ways a component can name an island: a declared name it passes around, or a name it
            // boots straight from a page script, which has no circuit to hold that constant.
            foreach (Match match in IslandNameRegex().Matches(markup))
                named.Add(match.Groups[1].Value);
            foreach (Match match in ScriptBootRegex().Matches(markup))
                named.Add(match.Groups[1].Value);
        }

        Assert.NotEmpty(named);

        var registered = new SortedSet<string>(StringComparer.Ordinal);
        string registry = File.ReadAllText(Path.Combine(
            root, "src", "StreamKeepr", "wwwroot", Islands.ModulePath.TrimStart('.', '/')));
        string modules = ModuleTableRegex().Match(registry) is { Success: true } table
            ? table.Groups[1].Value
            : throw new InvalidOperationException("the registry has no MODULES table");
        foreach (Match match in ModuleKeyRegex().Matches(modules))
            registered.Add(match.Groups[1].Value);

        Assert.NotEmpty(registered);
        return (named, registered);
    }

    /// <summary>The registry's island names and the module each one is served from.</summary>
    private static SortedDictionary<string, string> ModulePaths()
    {
        string registry = File.ReadAllText(Path.Combine(
            TestPaths.RepositoryRoot(),
            "src",
            "StreamKeepr",
            "wwwroot",
            Islands.ModulePath.TrimStart('.', '/')));
        string modules = ModuleTableRegex().Match(registry) is { Success: true } table
            ? table.Groups[1].Value
            : throw new InvalidOperationException("the registry has no MODULES table");

        var paths = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in ModuleEntryRegex().Matches(modules))
            paths[match.Groups[1].Value] = match.Groups[2].Value;
        return paths;
    }

    [GeneratedRegex("""const\s+string\s+Island\s*=\s*"([a-z][a-z0-9-]*)"\s*;""")]
    private static partial Regex IslandNameRegex();

    [GeneratedRegex("""\bboot\(\s*"([a-z][a-z0-9-]*)"\s*,""")]
    private static partial Regex ScriptBootRegex();

    [GeneratedRegex(@"const MODULES = \{(.*?)\n\};", RegexOptions.Singleline)]
    private static partial Regex ModuleTableRegex();

    [GeneratedRegex("""^\s{2}"?([a-z][a-z0-9-]*)"?: "(/[^"]+)",?$""", RegexOptions.Multiline)]
    private static partial Regex ModuleEntryRegex();

    [GeneratedRegex("""^\s{2}"?([a-z][a-z0-9-]*)"?: "/""", RegexOptions.Multiline)]
    private static partial Regex ModuleKeyRegex();
}
