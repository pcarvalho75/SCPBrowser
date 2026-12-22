using System;

namespace SCPBrowser.Services
{
    /// <summary>
    /// A setting stored in the project is there and cannot be read (damaged, or written by a program with other values).
    /// It is never taken as "not set": the default would change what the project shows, and the next save would replace what
    /// the user had chosen. <paramref name="what"/> names the setting at the start of the message.
    /// </summary>
    public sealed class UnreadableSettingException(string what, Exception inner)
        : Exception($"{what} cannot be read: {inner.Message}", inner);
}
