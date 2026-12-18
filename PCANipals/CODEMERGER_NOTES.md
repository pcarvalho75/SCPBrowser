# Project Notes

## Protein Coverage Feature

Protein Coverage Feature - COMPLETE (reviewed x2)

New files:
- Services\ProteinCoverageService.cs - On-the-fly FASTA reading, parquet peptide extraction, coverage computation
- Controls\ProteinCoverageControl.xaml + .cs - WPF coverage viewer

Modified files:
- Services\UniProtService.cs - Added ProteinFeature, GetFeatures(), GetSequenceString(), SequenceString + Features
- Controls\PeptideTicControl.xaml - Added "Protein Coverage" tab, x:Name + SelectionChanged on BottomTabControl
- Controls\PeptideTicControl.xaml.cs - InitializeProteinCoverage(), RefreshProteinCoverageList(), BottomTabControl_SelectionChanged, UpdateChart syncs data to coverage panel
- MainWindow.xaml.cs - InitializeProteinCoverageAsync(), FASTA path saved on import

Review 2 fixes applied:
- Race condition guard (_isLoading flag + Load button disable during computation)
- Null accession check before ComputeCoverageAsync call
- Domain label Substring crash (maxChars guard against exceeding Description.Length)
- Division by zero guard (SequenceLength == 0 in RedrawAll)
- Stale ProteomicsData reference (UpdateProteomicsData called from UpdateChart)
- Cached frozen brushes for sequence text
- SizeChanged guarded against zero-width
- Coverage tab refresh only when visible + on tab switch

Build: 0 errors

## Lessons from fixes

One line per lesson: a fault a fix once had to correct, stated as the rule that keeps it from coming back. The names are the code where it applied.

### NipalsAlgorithm

- NipalsAlgorithm marks a component not converged on a failed initialization, the iteration cap, degenerate loadings or a deflation that raises the residual; components never extracted (residual exhausted) keep Converged true with Iterations 0, so detect an early stop through Iterations.
- ComponentConverged only means the change between iterations fell below the tolerance: late components can still be far from eigenvectors (an eigen residual of 1e-3 at the 30th component of a real project), so compare another PCA method with NIPALS only where NIPALS's own eigen residual is small.
- PcaResult.Transform must score a row the way the fit did: centre and scale only as WasCentered and WasScaled record (Means are computed even when centring is off), take each component from what the earlier components left (deflate after each score, as the fit deflated its residual), and give 0 below MinimumSupport. Projecting every component from the raw row only agrees with the fit for complete, centred data.
