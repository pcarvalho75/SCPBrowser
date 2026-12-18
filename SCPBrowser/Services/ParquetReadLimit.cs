using System;
using System.Threading;
using System.Threading.Tasks;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The one limit on reading reports, shared by every report and every row group the program reads at once: at most
    /// <see cref="Reports"/> reports are read together (each holds one reader for its schema), and at most
    /// <see cref="RowGroups"/> row groups are decoded together across all of them (each through a reader of its own). So
    /// however many reports a project loads, no more than <see cref="MostReaders"/> readers are open, and the memory of
    /// the decoded columns waiting to be taken in is bounded the same way.
    /// </summary>
    public static class ParquetReadLimit
    {
        /// <summary>Reports read at the same time.</summary>
        public static readonly int Reports = 2;

        /// <summary>Row groups decoded at the same time, across every report: one per processor, at least two.</summary>
        public static readonly int RowGroups = Math.Max(2, Environment.ProcessorCount);

        /// <summary>The most readers open at once: one per report read plus one per row group decoded.</summary>
        public static int MostReaders => Reports + RowGroups;

        private static readonly SemaphoreSlim ReportSlots = new(Reports, Reports);
        private static readonly SemaphoreSlim RowGroupSlots = new(RowGroups, RowGroups);
        private static int _open;
        private static int _mostOpen;

        /// <summary>Readers open now.</summary>
        public static int OpenReaders => Volatile.Read(ref _open);

        /// <summary>The most readers that were open at once since <see cref="ResetMostOpen"/>.</summary>
        public static int MostOpenReaders => Volatile.Read(ref _mostOpen);

        /// <summary>Starts counting <see cref="MostOpenReaders"/> again from the readers open now.</summary>
        public static void ResetMostOpen() => Volatile.Write(ref _mostOpen, OpenReaders);

        /// <summary>Reads one report once a report slot is free.</summary>
        public static Task<T> ReportAsync<T>(Func<Task<T>> read) => WithSlotAsync(ReportSlots, read);

        /// <summary>Decodes one row group once a row-group slot is free.</summary>
        public static Task<T> RowGroupAsync<T>(Func<Task<T>> decode) => WithSlotAsync(RowGroupSlots, decode);

        private static async Task<T> WithSlotAsync<T>(SemaphoreSlim slots, Func<Task<T>> work)
        {
            await slots.WaitAsync().ConfigureAwait(false);
            int open = Interlocked.Increment(ref _open);
            int most;
            while (open > (most = Volatile.Read(ref _mostOpen)) && Interlocked.CompareExchange(ref _mostOpen, open, most) != most)
            {
            }
            try
            {
                return await work().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _open);
                slots.Release();
            }
        }
    }
}
