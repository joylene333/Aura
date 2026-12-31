using System.ComponentModel;
using System.Reflection;
using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;

namespace FlowDesk.Agent.Tests;

/// <summary>An installer's files are obfuscated: every name FlowDesk needs while it runs must be marked to be kept.</summary>
public class KeptNamesTests
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private static readonly HashSet<Type> Kept = [.. KeptNames.All.Select(n => n.Type)];

    private static bool IsMarked(Type type) =>
        type.GetCustomAttribute<ObfuscationAttribute>(inherit: false) is { Exclude: true, ApplyToMembers: true };

    [Fact]
    public void Every_name_is_there_in_a_build_that_is_not_obfuscated() => Assert.Empty(KeptNames.Lost());

    [Fact]
    public void Every_kept_type_tells_the_obfuscator_to_leave_it_alone() =>
        Assert.Empty(Kept.Where(t => !IsMarked(t)).Select(t => t.FullName));

    [Fact]
    public void Everything_the_server_and_FlowDesk_exchange_is_kept()
    {
        var types = typeof(SocketMessage).Assembly.GetTypes()
            .Where(t => t.IsPublic && (t.IsEnum || t is { IsAbstract: false, IsClass: true }));
        Assert.Empty(types.Where(t => !Kept.Contains(t)).Select(t => t.Name));
    }

    [Fact]
    public void Whatever_a_kept_type_holds_is_kept_too()
    {
        var missing = Kept.Where(t => !t.IsEnum && !typeof(ComputerTools).IsAssignableFrom(t) && t.GetConstructors().Length > 0 && !HasTools(t))
            .SelectMany(t => t.GetProperties().Select(p => (Owner: t, Holds: p.PropertyType)))
            .SelectMany(p => Parts(p.Holds).Select(part => (p.Owner, Part: part)))
            .Where(p => p.Part.Assembly.GetName().Name!.StartsWith("FlowDesk", StringComparison.Ordinal) && !Kept.Contains(p.Part));
        Assert.Empty(missing.Select(p => $"{p.Owner.Name} holds {p.Part.Name}"));
    }

    [Fact]
    public void Every_class_with_tools_for_the_model_is_kept()
    {
        var types = typeof(KeptNames).Assembly.GetTypes().Where(HasTools).ToList();
        Assert.NotEmpty(types);
        Assert.Empty(types.Where(t => !Kept.Contains(t)).Select(t => t.FullName));
    }

    /// <summary>
    /// The compiler writes the same helper type, such as &lt;&gt;z__ReadOnlyList, into each file that makes a read-only list with [..].
    /// Obfuscators that rename one of them have been seen to look for it in the other file, and the app then cannot start.
    /// </summary>
    [Fact]
    public void FlowDesks_files_have_no_helper_types_of_the_same_name()
    {
        static HashSet<string> Helpers(Assembly assembly) =>
            [.. assembly.GetTypes().Where(t => t.DeclaringType is null && t.Name.StartsWith("<>z", StringComparison.Ordinal)).Select(t => t.Name)];
        Assert.Empty(Helpers(typeof(SocketMessage).Assembly));
    }

    private enum Renamed { a, b }
    private sealed record Shuffled(string A)
    {
        public string Title { get; init; } = "";
    }

    [Fact]
    public void A_renamed_member_is_found()
    {
        Assert.Equal(["Renamed.Thought"], KeptNames.Lost((typeof(Renamed), "Thought")));
        Assert.Equal(["ComputerTools.TypeText(b"], KeptNames.Lost((typeof(ComputerTools), "TypeText(b")));
        Assert.Empty(KeptNames.Lost((typeof(Shuffled), "Title")));
    }

    private static bool HasTools(Type type) =>
        type.GetMethods(Any).Any(m => m.GetParameters().Any(p => p.GetCustomAttribute<DescriptionAttribute>() is not null));

    private static IEnumerable<Type> Parts(Type type) =>
        type.IsArray ? Parts(type.GetElementType()!)
        : type.IsGenericType ? type.GetGenericArguments().SelectMany(Parts)
        : [type];
}
