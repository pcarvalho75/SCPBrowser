using System;
using System.ComponentModel;

namespace SCPBrowser.Models
{
    /// <summary>
    /// Represents a single plate/experiment in the project
    /// </summary>
    public class PlateInfo : INotifyPropertyChanged
    {
        private int _plateId;
        private string _plateName;
        private string _runDate;
        private string _instrumentName;
        private string _operatorName;
        private string _description;
        private int _fileCount;

        public int PlateId
        {
            get => _plateId;
            set { _plateId = value; OnPropertyChanged(nameof(PlateId)); }
        }

        public string PlateName
        {
            get => _plateName;
            set { _plateName = value; OnPropertyChanged(nameof(PlateName)); }
        }

        public string RunDate
        {
            get => _runDate;
            set { _runDate = value; OnPropertyChanged(nameof(RunDate)); }
        }

        public string InstrumentName
        {
            get => _instrumentName;
            set { _instrumentName = value; OnPropertyChanged(nameof(InstrumentName)); }
        }

        public string OperatorName
        {
            get => _operatorName;
            set { _operatorName = value; OnPropertyChanged(nameof(OperatorName)); }
        }

        public string Description
        {
            get => _description;
            set { _description = value; OnPropertyChanged(nameof(Description)); }
        }

        public int FileCount
        {
            get => _fileCount;
            set { _fileCount = value; OnPropertyChanged(nameof(FileCount)); OnPropertyChanged(nameof(FileCountText)); }
        }

        public string FileCountText => Services.CountText.Of(_fileCount, "raw file");

        public event PropertyChangedEventHandler PropertyChanged;

        protected void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>
    /// Represents a single raw file run within an imported parquet
    /// </summary>
    public class RawFileInfo : INotifyPropertyChanged
    {
        private int _rawFileId;
        private int _importId;
        private string _rawFileName;
        private string _biologicalCondition;
        private int? _plateId;
        private string _plateName;
        private int _proteinCount;
        private int _peptideCount;
        private double _totalIonCurrent;

        public int RawFileId
        {
            get => _rawFileId;
            set
            {
                if (_rawFileId != value)
                {
                    _rawFileId = value;
                    OnPropertyChanged(nameof(RawFileId));
                }
            }
        }

        public int ImportId
        {
            get => _importId;
            set
            {
                if (_importId != value)
                {
                    _importId = value;
                    OnPropertyChanged(nameof(ImportId));
                }
            }
        }

        public string RawFileName
        {
            get => _rawFileName;
            set
            {
                if (_rawFileName != value)
                {
                    _rawFileName = value;
                    OnPropertyChanged(nameof(RawFileName));
                }
            }
        }

        public string BiologicalCondition
        {
            get => _biologicalCondition;
            set
            {
                if (_biologicalCondition != value)
                {
                    _biologicalCondition = value;
                    OnPropertyChanged(nameof(BiologicalCondition));
                }
            }
        }

        public int? PlateId
        {
            get => _plateId;
            set
            {
                if (_plateId != value)
                {
                    _plateId = value;
                    OnPropertyChanged(nameof(PlateId));
                }
            }
        }

        public string PlateName
        {
            get => _plateName;
            set
            {
                if (_plateName != value)
                {
                    _plateName = value;
                    OnPropertyChanged(nameof(PlateName));
                }
            }
        }

        public int ProteinCount
        {
            get => _proteinCount;
            set
            {
                if (_proteinCount != value)
                {
                    _proteinCount = value;
                    OnPropertyChanged(nameof(ProteinCount));
                }
            }
        }

        public int PeptideCount
        {
            get => _peptideCount;
            set
            {
                if (_peptideCount != value)
                {
                    _peptideCount = value;
                    OnPropertyChanged(nameof(PeptideCount));
                }
            }
        }

        public double TotalIonCurrent
        {
            get => _totalIonCurrent;
            set
            {
                if (_totalIonCurrent != value)
                {
                    _totalIonCurrent = value;
                    OnPropertyChanged(nameof(TotalIonCurrent));
                }
            }
        }

        // ---- Shown in the Plate Data grid, never stored: filled from the analysis data before the grid is bound ----

        /// <summary>Protein groups left in this run after negative-control background removal; null when none is applied.</summary>
        public int? ProteinsAfterRemoval { get; set; }

        /// <summary>Peptides left in this run after negative-control background removal; null when none is applied.</summary>
        public int? PeptidesAfterRemoval { get; set; }

        /// <summary>How the analyses treat this run, for example "Blank, left out"; empty for an ordinary run.</summary>
        public string AnalysisNote { get; set; } = string.Empty;

        /// <summary>
        /// Identifications Parallax added to this run, shown in the import dialog for an Orion result that records
        /// provenance; null otherwise.
        /// </summary>
        public int? ParallaxAdded { get; set; }

        public event PropertyChangedEventHandler PropertyChanged;

        protected virtual void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>
    /// Represents a parquet file import record
    /// </summary>
    public class ParquetImportInfo
    {
        public int ImportId { get; set; }
        public int PlateId { get; set; }
        public string FileName { get; set; } = string.Empty;
        public string FileHash { get; set; } = string.Empty;
        public DateTime ImportTimestamp { get; set; }
        public int ProteinCount { get; set; }
        public int CellCount { get; set; }
        public string ColumnMappingJson { get; set; } = string.Empty;

        /// <summary>The search engine that made the file (a name of <see cref="Services.SearchEngines"/>).</summary>
        public string Engine { get; set; } = Services.SearchEngines.DiaNn;

        /// <summary>The engine's version as the file records it, or null when it records none.</summary>
        public string? EngineVersion { get; set; }

        /// <summary>The options the file was read with, as JSON (<see cref="Services.ImportOptions.ToJson"/>), or null when none were recorded.</summary>
        public string? ImportOptionsJson { get; set; }
    }

    /// <summary>
    /// One project of the Recent Projects list: listed at once under the name of its folder, then shown as its file says
    /// (<see cref="Show"/>) once that was read.
    /// </summary>
    public class RecentProjectItem : System.ComponentModel.INotifyPropertyChanged
    {
        public RecentProjectItem(string path)
        {
            Path = path;
            Name = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) is { Length: > 0 } folder ? folder : path;
        }

        public string Path { get; }
        public string Name { get; private set; }

        /// <summary>The project's description, or why it could not be read; null for none.</summary>
        public string? Description { get; private set; }

        /// <summary>True when the project file was not found: moved, deleted, or on a drive that is not connected.</summary>
        public bool IsMissing { get; private set; }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        /// <summary>Shows what reading the project gave; an empty <paramref name="name"/> keeps the folder's.</summary>
        public void Show(string? name, string? description, bool missing)
        {
            if (!string.IsNullOrEmpty(name))
                Name = name;
            Description = string.IsNullOrEmpty(description) ? null : description;
            IsMissing = missing;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(string.Empty));   // all of them
        }
    }

    /// <summary>
    /// Project-level information
    /// </summary>
    public class ProjectInfo
    {
        public int ProjectId { get; set; }
        public string ProjectName { get; set; } = string.Empty;
        public DateTime CreatedDate { get; set; }
        public DateTime LastModified { get; set; }
        public string Description { get; set; } = string.Empty;
    }
}