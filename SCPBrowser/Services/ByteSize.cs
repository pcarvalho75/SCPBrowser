namespace SCPBrowser.Services
{
    /// <summary>Formats a backup size using the units and precision of the dialog that presents it.</summary>
    internal static class ByteSize
    {
        private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

        public static string Describe(long bytes, bool projectBackup = false)
        {
            if (bytes <= 0)
                return projectBackup ? "unknown size" : "unknown";

            // The project overwrite prompt has always used KB through GB, the delete preview B through TB.
            int unit = 0;
            double value = bytes;
            int last = projectBackup ? 3 : Units.Length - 1;
            while ((value >= 1024 || (projectBackup && unit == 0)) && unit < last)
            {
                value /= 1024;
                unit++;
            }
            string format = projectBackup ? (unit == 3 ? "F2" : "F1") : "0.##";
            return $"{value.ToString(format)} {Units[unit]}";
        }
    }
}
