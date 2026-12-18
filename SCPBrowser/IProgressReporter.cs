using System;

namespace SCPBrowser
{
    /// <summary>
    /// Interface for reporting progress during long-running operations
    /// </summary>
    public interface IProgressReporter
    {
        void ReportMessage(string message);
        void ReportProgress(string progressDetail);
    }
}