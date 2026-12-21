// Every MessageBox.Show in this program goes through SCPBrowser's message box, which a test run answers without showing it.
global using MessageBox = SCPBrowser.Services.AppMessageBox;

using System.Runtime.CompilerServices;
using System.Windows;

[assembly: InternalsVisibleTo("SCPBrowser.Tests")]

[assembly: ThemeInfo(
    ResourceDictionaryLocation.None,            //where theme specific resource dictionaries are located
                                                //(used if a resource is not found in the page,
                                                // or application resource dictionaries)
    ResourceDictionaryLocation.SourceAssembly   //where the generic resource dictionary is located
                                                //(used if a resource is not found in the page,
                                                // app, or any theme specific resource dictionaries)
)]
