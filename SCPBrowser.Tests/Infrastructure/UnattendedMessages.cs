using System.Runtime.CompilerServices;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Every message the program raises during the tests is recorded and answered with its default button, never shown on
/// the desktop. The switch for that, <see cref="AppMessageBox.Unattended"/>, is one value for the whole test process and
/// starts off, so it is turned on here, before any test code runs, and no test turns it again
/// (<c>State/UnattendedMessagesTests</c> fails on any other write in the tests' sources). A test that saved the switch
/// and put it back could put back "off" while tests of other classes were running, and their messages then opened real
/// boxes on the desktop.
/// </summary>
internal static class UnattendedMessages
{
    [ModuleInitializer]
    internal static void TurnOn() => AppMessageBox.Unattended = true;
}
