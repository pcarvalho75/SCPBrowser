using System.Security.AccessControl;
using System.Security.Principal;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Orion counts as installed only when its install folder under LocalApplicationData holds both Update.exe and
/// current\OrionMS.Desktop.exe; one of them, none, or a folder this user may not read is not installed, and the
/// check never throws. Each test builds a fake LocalApplicationData folder; the real one is never looked at here.
/// </summary>
public sealed class OrionInstallTests
{
    private static string FakeLocalAppData(bool updater, bool program)
    {
        string localAppData = TestData.NewScratchFolder("localappdata");
        string orion = Path.Combine(localAppData, "OrionDIA");
        Directory.CreateDirectory(Path.Combine(orion, "current"));
        if (updater)
            File.WriteAllBytes(Path.Combine(orion, "Update.exe"), []);
        if (program)
            File.WriteAllBytes(Path.Combine(orion, "current", "OrionMS.Desktop.exe"), []);
        return localAppData;
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void OrionIsInstalledOnlyWithBothItsUpdaterAndItsProgram(bool updater, bool program, bool installed)
    {
        Assert.Equal(installed, OrionInstall.IsInstalled(FakeLocalAppData(updater, program)));
    }

    [Fact]
    public void NoFolderOrOneThatCannotBeNamedIsNotInstalled()
    {
        Assert.False(OrionInstall.IsInstalled(null));
        Assert.False(OrionInstall.IsInstalled(" "));
        Assert.False(OrionInstall.IsInstalled(Path.Combine(TestData.NewScratchFolder("localappdata"), "missing")));
        Assert.False(OrionInstall.IsInstalled("C:\\bad\0name"));
    }

    [Fact]
    public void AnInstallFolderThisUserMayNotReadIsNotInstalled()
    {
        string localAppData = FakeLocalAppData(updater: true, program: true);
        var folder = new DirectoryInfo(OrionInstall.InstallFolder(localAppData));
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
            FileSystemRights.ReadData | FileSystemRights.Traverse | FileSystemRights.ReadAttributes,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny);
        var rules = folder.GetAccessControl();
        rules.AddAccessRule(deny);
        folder.SetAccessControl(rules);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => folder.GetFiles());
            Assert.False(OrionInstall.IsInstalled(localAppData));
        }
        finally
        {
            rules = folder.GetAccessControl();
            rules.RemoveAccessRuleSpecific(deny);
            folder.SetAccessControl(rules);
        }
        Assert.True(OrionInstall.IsInstalled(localAppData));
    }

    [Fact]
    public void TheProgramAndTheFolderAreNamedUnderTheGivenLocalApplicationData()
    {
        Assert.Equal(Path.Combine("X:\\Users\\u\\AppData\\Local", "OrionDIA"), OrionInstall.InstallFolder("X:\\Users\\u\\AppData\\Local"));
        Assert.Equal("X:\\Users\\u\\AppData\\Local\\OrionDIA\\current\\OrionMS.Desktop.exe",
            OrionInstall.DesktopProgram("X:\\Users\\u\\AppData\\Local"));
    }
}
