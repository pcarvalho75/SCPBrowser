namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Tests that compute a UMAP layout join this collection, so one layout is computed at a time, as in the app. The
    /// UMAP library starts one thread per core for every layout, so two layouts at once share the cores and both slow
    /// down many times over: a folder that takes 75 s one test at a time took more than 20 minutes in parallel. Tests
    /// that compute none still run in parallel with this collection.
    /// </summary>
    [CollectionDefinition(Name)]
    public sealed class UmapCollection
    {
        public const string Name = "Computes a UMAP";
    }
}
