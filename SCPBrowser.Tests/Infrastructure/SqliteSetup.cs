using System.Runtime.CompilerServices;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Initialises the bundled SQLite library once for the test process, as the application does at start-up, so tests
/// that open a project database work without creating the WPF application.
/// </summary>
internal static class SqliteSetup
{
    [ModuleInitializer]
    internal static void Initialise() => SQLitePCL.Batteries.Init();
}
