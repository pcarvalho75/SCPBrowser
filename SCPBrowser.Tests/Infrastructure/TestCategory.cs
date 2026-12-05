namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Trait names shared by every test. Mark a test that takes more than about 20 seconds with
/// <c>[Trait(TestCategory.Name, TestCategory.Slow)]</c>; the quick suite runs with the filter <c>Category!=Slow</c>
/// and the full suite runs everything.
/// </summary>
public static class TestCategory
{
    public const string Name = "Category";
    public const string Slow = "Slow";
}
