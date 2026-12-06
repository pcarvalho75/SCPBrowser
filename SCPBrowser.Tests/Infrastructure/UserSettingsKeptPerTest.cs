using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Configuration;
using System.Reflection;
using SCPBrowser.Tests.State;
using Xunit.Sdk;

[assembly: SCPBrowser.Tests.Infrastructure.UserSettingsKeptPerTest]

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Keeps the application's user settings from passing from one test to another. They are one set for the whole test
/// process (see <see cref="InMemorySettingsProvider"/>), and the controls write them whenever a user changes one (the
/// Explorer's confidence slider, the GO settings, the identification plot style, the recent projects), so a test that
/// writes one turns a neighbour that reads it red, whether the two overlap or one only follows the other. Around every
/// test of this assembly: a test of a collection that runs alone (<see cref="RunsAloneCollection"/>,
/// <see cref="TimingLogCollection"/>) may write settings, and they are put back to the value the process started with;
/// any other test that changes one fails, naming it, and the settings are put back to that same value.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class UserSettingsKeptPerTestAttribute : BeforeAfterTestAttribute
{
    // The main window clears this one-time upgrade flag on its first start in a process: not a setting a user makes.
    private static readonly HashSet<string> NotGuarded = new(StringComparer.Ordinal) { "UpgradeRequired" };

    private static readonly string[] RunAloneCollections = [RunsAloneCollection.Name, TimingLogCollection.Name];

    // The settings as each running test found them, by its method (a theory's rows run one after another), with the
    // number of saves made before it began.
    private static readonly ConcurrentDictionary<MethodInfo, (Dictionary<string, object?> Values, long Saves)> Found = new();

    // The settings at the first test of this process. A test's own snapshot can already be a value a neighbour
    // wrote, and putting that snapshot back would leave it for every test that follows.
    private static readonly object BaselineGate = new();
    private static Dictionary<string, object?>? _baseline;

    private static Dictionary<string, object?> Baseline()
    {
        lock (BaselineGate)
            return _baseline ??= Read();
    }

    // Every save of the settings in this process, with the code that made it, so a failure can name the writer.
    private static readonly ConcurrentQueue<(long Number, string Where)> Saves = new();
    private static long _saves;

    static UserSettingsKeptPerTestAttribute() => Settings.SettingsSaving += (_, _) =>
    {
        long number = Interlocked.Increment(ref _saves);
        string where = string.Join(" < ", new System.Diagnostics.StackTrace(1, false).GetFrames()
            .Select(f => f.GetMethod())
            .Where(m => m?.DeclaringType?.Namespace?.StartsWith("SCPBrowser", StringComparison.Ordinal) == true)
            .Select(m => $"{m!.DeclaringType!.Name}.{m.Name}")
            .Distinct()
            .Take(8));
        Saves.Enqueue((number, where));
        while (Saves.Count > 200 && Saves.TryDequeue(out _)) { }
    };

    internal static ApplicationSettingsBase Settings => (ApplicationSettingsBase)typeof(App).Assembly
        .GetType("SCPBrowser.Settings", throwOnError: true)!
        .GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>Whether tests of <paramref name="testClass"/> may write settings: they run alone.</summary>
    internal static bool RunsAlone(Type? testClass)
    {
        string? collection = testClass?.GetCustomAttributesData()
            .FirstOrDefault(a => a.AttributeType == typeof(CollectionAttribute))?
            .ConstructorArguments.FirstOrDefault().Value as string;
        return collection != null && RunAloneCollections.Contains(collection);
    }

    /// <summary>Every setting's value; a collection is copied, since the controls change it in place.</summary>
    internal static Dictionary<string, object?> Read()
    {
        var settings = Settings;
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (SettingsProperty property in settings.Properties)
            values[property.Name] = Copy(settings[property.Name]);
        return values;
    }

    private static object? Copy(object? value)
    {
        if (value is not StringCollection list)
            return value;
        var copy = new StringCollection();
        foreach (string? item in list)
            copy.Add(item);
        return copy;
    }

    private static bool Same(object? a, object? b) =>
        a is StringCollection x && b is StringCollection y
            ? x.Cast<string?>().SequenceEqual(y.Cast<string?>())
            : Equals(a, b);

    /// <summary>The settings whose value is not the one in <paramref name="found"/>.</summary>
    internal static List<string> Changed(Dictionary<string, object?> found) =>
        Read().Where(kv => !Same(kv.Value, found.GetValueOrDefault(kv.Key))).Select(kv => kv.Key).ToList();

    /// <summary>Puts every setting back to its value in <paramref name="found"/> and saves them to the store.</summary>
    internal static void PutBack(Dictionary<string, object?> found)
    {
        var settings = Settings;
        foreach (var (name, value) in found)
            settings[name] = Copy(value);
        settings.Save();
    }

    public override void Before(MethodInfo methodUnderTest)
    {
        Baseline();
        Found[methodUnderTest] = (Read(), Interlocked.Read(ref _saves));
    }

    public override void After(MethodInfo methodUnderTest)
    {
        if (!Found.TryRemove(methodUnderTest, out var entry))
            return;
        var (found, savesBefore) = entry;
        var changed = Changed(found);
        if (changed.Count == 0)
            return;
        PutBack(Baseline());
        string writers = string.Join(" | ", Saves.Where(s => s.Number > savesBefore).Select(s => s.Where).Distinct());
        var guarded = changed.Where(name => !NotGuarded.Contains(name)).ToList();
        if (guarded.Count > 0 && !RunsAlone(methodUnderTest.ReflectedType ?? methodUnderTest.DeclaringType))
            throw new InvalidOperationException(
                $"The user setting(s) {string.Join(", ", guarded)} changed while this test ran, by it or by a test running " +
                "beside it; every test in this process shares them (they are put back now). A test that writes settings " +
                "belongs to a collection that runs alone, [Collection(RunsAloneCollection.Name)], where they are put back " +
                "after it without failing it. Saved by: " + (writers.Length > 0 ? writers : "no save, an assignment only") + ".");
    }
}
