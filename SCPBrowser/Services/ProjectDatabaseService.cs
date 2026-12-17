using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using BioTessera;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Core database service responsible for project creation, schema management, and project metadata.
    /// This service owns the complete database schema - all table creation happens here.
    /// </summary>
    public class ProjectDatabaseService : DatabaseServiceBase
    {
        private const string BioTesseraSettingsKey = "BioTesseraSettings";

        public ProjectDatabaseService(string projectDbPath) : base(projectDbPath)
        {
        }

        /// <summary>
        /// DDL for the cellenONE isolation tables (per-cell metadata + images stored as blobs).
        /// Defined once and reused by both initial schema creation and the migration path so the two cannot drift.
        /// IMPORTANT: image blobs live ONLY in cell_images. Never SELECT blob columns in list/scan/plot queries -
        /// SQLite keeps large blobs on overflow pages, so row scans stay fast as long as the blob is not projected.
        /// </summary>
        private const string CellenOneSchemaSql = @"
            -- ==================== CELLENONE ISOLATION ====================

            -- One row per imported cellenONE .Run (isolation, or reagent-dispense provenance)
            CREATE TABLE IF NOT EXISTS cellenone_runs (
                cellenone_run_id INTEGER PRIMARY KEY AUTOINCREMENT,
                plate_id INTEGER NOT NULL,
                run_uid TEXT,
                run_type TEXT NOT NULL DEFAULT 'isolation',
                instrument TEXT,
                sw_version TEXT,
                operator_name TEXT,
                run_date TEXT,
                humidity REAL,
                total_detected INTEGER,
                volume_dispensed_nl REAL,
                concentration REAL,
                channels TEXT,
                target_labware TEXT,
                field_size_x INTEGER,
                field_size_y INTEGER,
                dot_pitch INTEGER,
                ejection_bound INTEGER,
                sedimentation_bound INTEGER,
                id_template TEXT,
                source_dir TEXT,
                gating_params_json TEXT,
                background_image BLOB,
                logfile_text TEXT,
                file_hash TEXT,
                imported_at TEXT DEFAULT CURRENT_TIMESTAMP,
                FOREIGN KEY (plate_id) REFERENCES plates(plate_id)
            );

            -- One row per isolated (printed) cell.
            -- raw_file_id is the DEFERRED link to the DIA-NN run; NULL until the reconcile step matches it.
            CREATE TABLE IF NOT EXISTS isolated_cells (
                cell_id INTEGER PRIMARY KEY AUTOINCREMENT,
                cellenone_run_id INTEGER NOT NULL,
                plate_id INTEGER NOT NULL,
                drop_no INTEGER,
                target_well TEXT,
                target INTEGER,
                field INTEGER,
                x_pos INTEGER,
                y_pos INTEGER,
                image_x REAL,
                image_y REAL,
                n_objects INTEGER,
                blob_count INTEGER,
                diameter REAL,
                elongation REAL,
                circularity REAL,
                intensity REAL,
                flu_diameter REAL,
                flu_intensity REAL,
                status TEXT,
                isolated_at TEXT,
                raw_file_id INTEGER,
                link_method TEXT,
                link_confidence REAL,
                review_status TEXT,
                review_note TEXT,
                FOREIGN KEY (cellenone_run_id) REFERENCES cellenone_runs(cellenone_run_id),
                FOREIGN KEY (plate_id) REFERENCES plates(plate_id),
                FOREIGN KEY (raw_file_id) REFERENCES raw_files(raw_file_id)
            );

            -- Per-cell images as blobs (one row per channel: 'Trans' | 'Blue').
            -- thumb_blob drives the plate/grid overview; image_blob is fetched lazily by cell_id on click.
            CREATE TABLE IF NOT EXISTS cell_images (
                image_id INTEGER PRIMARY KEY AUTOINCREMENT,
                cell_id INTEGER NOT NULL,
                channel TEXT NOT NULL,
                image_blob BLOB,
                thumb_blob BLOB,
                format TEXT,
                width INTEGER,
                height INTEGER,
                FOREIGN KEY (cell_id) REFERENCES isolated_cells(cell_id)
            );

            CREATE INDEX IF NOT EXISTS idx_cellenone_runs_plate ON cellenone_runs(plate_id);
            CREATE INDEX IF NOT EXISTS idx_isolated_cells_run ON isolated_cells(cellenone_run_id);
            CREATE INDEX IF NOT EXISTS idx_isolated_cells_plate ON isolated_cells(plate_id);
            CREATE INDEX IF NOT EXISTS idx_isolated_cells_rawfile ON isolated_cells(raw_file_id);
            CREATE INDEX IF NOT EXISTS idx_cell_images_cell ON cell_images(cell_id);

            -- Every detected object in every drop (the geoprops superset). >1 per drop = doublet/multiplet signal.
            CREATE TABLE IF NOT EXISTS cell_detections (
                detection_id INTEGER PRIMARY KEY AUTOINCREMENT,
                cellenone_run_id INTEGER NOT NULL,
                drop_no INTEGER,
                channel TEXT,
                object_index INTEGER,
                x REAL,
                y REAL,
                diameter REAL,
                elongation REAL,
                circularity REAL,
                intensity REAL,
                FOREIGN KEY (cellenone_run_id) REFERENCES cellenone_runs(cellenone_run_id)
            );
            CREATE INDEX IF NOT EXISTS idx_cell_detections_run ON cell_detections(cellenone_run_id);
            CREATE INDEX IF NOT EXISTS idx_cell_detections_drop ON cell_detections(cellenone_run_id, drop_no);

            -- CellProfiler-style per-cell phenotype features (long format: one row per cell per feature),
            -- computed in C# from the segmented cell image. See CellPhenotypeService.
            CREATE TABLE IF NOT EXISTS cell_features (
                cell_id INTEGER NOT NULL,
                feature TEXT NOT NULL,
                value REAL,
                PRIMARY KEY (cell_id, feature),
                FOREIGN KEY (cell_id) REFERENCES isolated_cells(cell_id)
            );
            CREATE INDEX IF NOT EXISTS idx_cell_features_cell ON cell_features(cell_id);
        ";

        /// <summary>DDL for user-defined marker-only classes (class name + marker genes, no expression profile).</summary>
        private const string MarkerClassSchemaSql = @"
            CREATE TABLE IF NOT EXISTS marker_classes (
                class_name TEXT PRIMARY KEY,
                color TEXT,
                enabled INTEGER NOT NULL DEFAULT 1,
                created_at TEXT DEFAULT CURRENT_TIMESTAMP
            );
            CREATE TABLE IF NOT EXISTS marker_class_genes (
                class_name TEXT NOT NULL,
                gene_name TEXT NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                PRIMARY KEY (class_name, gene_name)
            ) WITHOUT ROWID;
        ";

        /// <summary>
        /// Creates a new project database with all necessary tables
        /// </summary>
        /// <summary>
        /// Creates the schema WITHOUT inserting a project_info row.
        ///
        /// For standalone reference databases (the transcriptomic converter): they need the reference tables but
        /// are not projects, and stamping a project_info row into one makes a reference file indistinguishable
        /// from a real project - it can then be opened as one, and shows up as a project with no data.
        /// </summary>
        public async Task CreateSchemaOnlyAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";
            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await CreateProjectSchemaAsync(connection);
            }
        }

        public async Task CreateProjectAsync(string projectName, string description)
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await CreateProjectSchemaAsync(connection);

                // Insert initial project info
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                        INSERT INTO project_info (project_name, created_date, last_modified, description)
                        VALUES (@name, @created, @modified, @description)
                    ";
                    command.Parameters.AddWithValue("@name", projectName);
                    command.Parameters.AddWithValue("@created", DateTime.Now.ToString("o"));
                    command.Parameters.AddWithValue("@modified", DateTime.Now.ToString("o"));
                    command.Parameters.AddWithValue("@description", description ?? "");
                    await command.ExecuteNonQueryAsync();
                }
            }

            // A new project starts with the current negative-control and embedding defaults; a project with none
            // saved (made before them) keeps the older defaults when it is opened.
            await BackgroundRemovalService.SaveNewProjectSettingsAsync(this);
            await DimensionReductionSettings.NewProjectDefaults().SaveAsync(this);
            // A new project classifies with the Profile method; a project made before keeps the method of its
            // classifications (ProjectClassificationMethod).
            await SetSettingAsync(ProjectClassificationMethod.Setting, ProjectClassificationMethod.Default);
        }

        /// <summary>
        /// Ensures the project_settings table exists
        /// </summary>
        public async Task EnsureProjectSettingsTableExistsAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                CREATE TABLE IF NOT EXISTS project_settings (
                    setting_key TEXT PRIMARY KEY,
                    setting_value TEXT NOT NULL,
                    updated_at TEXT DEFAULT CURRENT_TIMESTAMP
                );
            ";
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        // Whether this service has made sure of the settings table; settings calls then skip the CREATE.
        private bool _settingsTableReady;

        private long _settingsConnectionsOpened;

        /// <summary>Connections the settings calls of this service have opened.</summary>
        public long SettingsConnectionsOpened => System.Threading.Interlocked.Read(ref _settingsConnectionsOpened);

        /// <summary>
        /// One connection to the project for a settings call; on this service's first call it also makes sure the settings
        /// table exists, in the same connection.
        /// </summary>
        private async Task<SqliteConnection> OpenSettingsConnectionAsync()
        {
            var connection = new SqliteConnection($"Data Source={_projectDbPath}");
            try
            {
                await connection.OpenAsync();
                System.Threading.Interlocked.Increment(ref _settingsConnectionsOpened);
                if (!_settingsTableReady)
                {
                    using var create = connection.CreateCommand();
                    create.CommandText = @"
                CREATE TABLE IF NOT EXISTS project_settings (
                    setting_key TEXT PRIMARY KEY,
                    setting_value TEXT NOT NULL,
                    updated_at TEXT DEFAULT CURRENT_TIMESTAMP
                );";
                    await create.ExecuteNonQueryAsync();
                    _settingsTableReady = true;
                }
                return connection;
            }
            catch
            {
                // The caller never gets it, so it is closed here: a failed open or table check holds no file handle.
                connection.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Gets a project setting value
        /// </summary>
        public async Task<string> GetSettingAsync(string key, string defaultValue = null)
        {
            using var connection = await OpenSettingsConnectionAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT setting_value FROM project_settings WHERE setting_key = @key";
            command.Parameters.AddWithValue("@key", key);
            var result = await command.ExecuteScalarAsync();
            return result?.ToString() ?? defaultValue;
        }

        public async Task<BioTesseraSettings?> LoadBioTesseraSettingsAsync()
        {
            string? saved = await GetSettingAsync(BioTesseraSettingsKey);
            return saved == null ? null : JsonSerializer.Deserialize<BioTesseraSettings>(saved);
        }

        public Task SaveBioTesseraSettingsAsync(BioTesseraSettings settings) =>
            SetSettingAsync(BioTesseraSettingsKey, JsonSerializer.Serialize(settings));

        /// <summary>
        /// Sets a project setting value
        /// </summary>
        public Task SetSettingAsync(string key, string value) =>
            SetSettingsAsync(new[] { new KeyValuePair<string, string>(key, value) });

        /// <summary>
        /// Writes several project settings through one connection in one transaction: all of them are saved, or none.
        /// Writes a "settings" line to the timing log with the keys written and the connections the save opened.
        /// </summary>
        public async Task SetSettingsAsync(IEnumerable<KeyValuePair<string, string>> settings)
        {
            using var perf = Services.PerfLog.Stage("settings");
            int keys = 0;
            using var connection = await OpenSettingsConnectionAsync();
            int connectionsOpened = 1;   // this save's own; the service may open others for other calls meanwhile
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
                INSERT INTO project_settings (setting_key, setting_value, updated_at)
                VALUES (@key, @value, @timestamp)
                ON CONFLICT(setting_key) DO UPDATE SET 
                    setting_value = @value,
                    updated_at = @timestamp
            ";
            var key = command.Parameters.Add("@key", SqliteType.Text);
            var value = command.Parameters.Add("@value", SqliteType.Text);
            command.Parameters.AddWithValue("@timestamp", DateTime.Now.ToString("o"));
            foreach (var (name, text) in settings)
            {
                key.Value = name;
                value.Value = (object)text ?? DBNull.Value;
                await command.ExecuteNonQueryAsync();
                keys++;
            }
            transaction.Commit();
            perf.Detail = $"keys={keys} connections={connectionsOpened}";
        }


        /// <summary>
        /// Creates the complete project database schema.
        /// ALL table definitions are centralized here for consistency and easier migrations.
        /// </summary>
        private async Task CreateProjectSchemaAsync(SqliteConnection connection)
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
            -- ==================== PROJECT TABLES ====================
            
            -- Project metadata
            CREATE TABLE IF NOT EXISTS project_info (
                project_id INTEGER PRIMARY KEY AUTOINCREMENT,
                project_name TEXT NOT NULL,
                created_date TEXT NOT NULL,
                last_modified TEXT NOT NULL,
                description TEXT
            );

            -- Plates (technical metadata only - NO biological condition or batch)
            CREATE TABLE IF NOT EXISTS plates (
                plate_id INTEGER PRIMARY KEY AUTOINCREMENT,
                project_id INTEGER NOT NULL,
                plate_name TEXT NOT NULL,
                run_date TEXT,
                instrument_name TEXT,
                operator_name TEXT,
                description TEXT,
                FOREIGN KEY (project_id) REFERENCES project_info(project_id)
            );

            -- Parquet file imports
            CREATE TABLE IF NOT EXISTS parquet_imports (
                import_id INTEGER PRIMARY KEY AUTOINCREMENT,
                plate_id INTEGER NOT NULL,
                file_name TEXT NOT NULL,
                file_hash TEXT NOT NULL,
                import_timestamp TEXT NOT NULL,
                row_count INTEGER NOT NULL,
                protein_count INTEGER NOT NULL,
                cell_count INTEGER NOT NULL,
                column_mapping TEXT NOT NULL,
                FOREIGN KEY (plate_id) REFERENCES plates(plate_id)
            );

            -- Raw files (biological condition stored at raw file level)
            CREATE TABLE IF NOT EXISTS raw_files (
                raw_file_id INTEGER PRIMARY KEY AUTOINCREMENT,
                import_id INTEGER NOT NULL,
                plate_id INTEGER NOT NULL,
                raw_file_name TEXT NOT NULL,
                biological_condition TEXT,
                protein_count INTEGER,
                peptide_count INTEGER,
                total_ion_current REAL,
                FOREIGN KEY (import_id) REFERENCES parquet_imports(import_id),
                FOREIGN KEY (plate_id) REFERENCES plates(plate_id)
            );

            -- Protein quantification summary
            CREATE TABLE IF NOT EXISTS protein_quant_summary (
                protein_id TEXT NOT NULL,
                raw_file_id INTEGER NOT NULL,
                median_intensity REAL,
                mean_intensity REAL,
                detection_count INTEGER,
                PRIMARY KEY (protein_id, raw_file_id),
                FOREIGN KEY (raw_file_id) REFERENCES raw_files(raw_file_id)
            );

            -- ==================== PROTEIN ANNOTATIONS ====================
            
            -- Protein annotations from FASTA database
            CREATE TABLE IF NOT EXISTS protein_annotations (
                accession TEXT PRIMARY KEY,
                entry_name TEXT,
                protein_name TEXT,
                gene_name TEXT,
                organism TEXT,
                full_header TEXT,
                source TEXT
            );

            -- ==================== REFERENCE DATA TABLES ====================
            
            -- Cell type profiles (transcriptomic reference data)
            CREATE TABLE IF NOT EXISTS cell_type_profiles (
                cell_type TEXT NOT NULL,
                gene_name TEXT NOT NULL,
                median_expression REAL NOT NULL,
                mean_expression REAL NOT NULL,
                percent_expressing REAL NOT NULL,
                PRIMARY KEY (cell_type, gene_name)
            ) WITHOUT ROWID;

            -- Cell type metadata
            CREATE TABLE IF NOT EXISTS cell_type_metadata (
                cell_type TEXT PRIMARY KEY,
                cell_count INTEGER NOT NULL,
                genes_expressed INTEGER NOT NULL,
                age_range TEXT,
                batch_info TEXT
            );

            -- ==================== CELL TYPE CLASSIFICATIONS ====================
            
            -- Raw file cell type classifications
            CREATE TABLE IF NOT EXISTS raw_file_cell_type_classifications (
                classification_id INTEGER PRIMARY KEY AUTOINCREMENT,
                raw_file_id INTEGER NOT NULL UNIQUE,
                predicted_cell_type TEXT NOT NULL,
                composite_score REAL NOT NULL,
                spearman_correlation REAL NOT NULL,
                specificity_score REAL NOT NULL,
                hypergeometric_pvalue REAL NOT NULL,
                confidence REAL NOT NULL DEFAULT 0.0,
                scorer_method TEXT NOT NULL DEFAULT 'Standard',
                classified_at TEXT DEFAULT CURRENT_TIMESTAMP,
                FOREIGN KEY (raw_file_id) REFERENCES raw_files(raw_file_id)
            );

            -- ==================== RUN EXCLUSIONS ====================
            
            -- Excluded runs (for filtering data sent to BioTessera)
            CREATE TABLE IF NOT EXISTS excluded_runs (
                raw_file_id INTEGER PRIMARY KEY,
                excluded_at TEXT DEFAULT CURRENT_TIMESTAMP,
                -- WHY this run was excluded. Without it, a cell dropped by cellenONE image QC is
                -- indistinguishable from one the user excluded by hand months later, and the reason a cell is
                -- missing from a published figure cannot be reconstructed.
                exclusion_reason TEXT,
                FOREIGN KEY (raw_file_id) REFERENCES raw_files(raw_file_id)
            );

            -- ==================== CELL TYPE KEY MARKERS ====================
            
            -- User-defined key markers for cell type classification
            CREATE TABLE IF NOT EXISTS cell_type_key_markers (
                cell_type TEXT NOT NULL,
                gene_name TEXT NOT NULL,
                added_at TEXT DEFAULT CURRENT_TIMESTAMP,
                PRIMARY KEY (cell_type, gene_name)
            ) WITHOUT ROWID;

            -- ==================== PROTEIN CONTAMINANTS ====================
            
            -- Proteins marked as contaminants by the user
            CREATE TABLE IF NOT EXISTS protein_contaminants (
                protein_group TEXT PRIMARY KEY,
                marked_at TEXT DEFAULT CURRENT_TIMESTAMP
            );

            -- ==================== INDICES ====================
            
            -- Project data indices
            CREATE INDEX IF NOT EXISTS idx_parquet_imports_plate ON parquet_imports(plate_id);
            CREATE INDEX IF NOT EXISTS idx_parquet_imports_filename ON parquet_imports(file_name);
            CREATE INDEX IF NOT EXISTS idx_raw_files_import ON raw_files(import_id);
            CREATE INDEX IF NOT EXISTS idx_raw_files_plate ON raw_files(plate_id);
            CREATE INDEX IF NOT EXISTS idx_raw_files_condition ON raw_files(biological_condition);
            CREATE INDEX IF NOT EXISTS idx_protein_quant_protein ON protein_quant_summary(protein_id);
            CREATE INDEX IF NOT EXISTS idx_protein_quant_rawfile ON protein_quant_summary(raw_file_id);
            
            -- Reference data indices
            CREATE INDEX IF NOT EXISTS idx_cell_type_profiles_cell_type ON cell_type_profiles(cell_type);
            CREATE INDEX IF NOT EXISTS idx_cell_type_profiles_gene ON cell_type_profiles(gene_name);
        ";
                await command.ExecuteNonQueryAsync();
            }

            // cellenONE isolation tables - run as a separate statement batch so the exact same DDL
            // can be reused by EnsureCellenOneTablesExistAsync() for databases created before this feature.
            using (var command = connection.CreateCommand())
            {
                command.CommandText = CellenOneSchemaSql;
                await command.ExecuteNonQueryAsync();
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = MarkerClassSchemaSql;
                await command.ExecuteNonQueryAsync();
            }
        }

        /// <summary>Ensures the marker-class tables exist (migration for older databases). Idempotent.</summary>
        public async Task EnsureMarkerClassesTablesExistAsync()
        {
            using (var connection = new SqliteConnection(ConnectionString))
            {
                await connection.OpenAsync();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = MarkerClassSchemaSql;
                    await command.ExecuteNonQueryAsync();
                }

                // Migration: per-marker enable/disable flag for databases created before that feature.
                bool hasEnabled = false;
                using (var check = connection.CreateCommand())
                {
                    check.CommandText = "PRAGMA table_info(marker_class_genes)";
                    using var reader = await check.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                        if (reader.GetString(1).Equals("enabled", StringComparison.OrdinalIgnoreCase)) { hasEnabled = true; break; }
                }
                if (!hasEnabled)
                {
                    using var alter = connection.CreateCommand();
                    alter.CommandText = "ALTER TABLE marker_class_genes ADD COLUMN enabled INTEGER NOT NULL DEFAULT 1";
                    await alter.ExecuteNonQueryAsync();
                }

                // Migration: class-level enable/disable flag.
                bool hasClassEnabled = false;
                using (var check = connection.CreateCommand())
                {
                    check.CommandText = "PRAGMA table_info(marker_classes)";
                    using var reader = await check.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                        if (reader.GetString(1).Equals("enabled", StringComparison.OrdinalIgnoreCase)) { hasClassEnabled = true; break; }
                }
                if (!hasClassEnabled)
                {
                    using var alter = connection.CreateCommand();
                    alter.CommandText = "ALTER TABLE marker_classes ADD COLUMN enabled INTEGER NOT NULL DEFAULT 1";
                    await alter.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// Ensures the cellenONE isolation tables exist (migration for databases created before this feature).
        /// Idempotent - safe to call on every project open.
        /// </summary>
        public async Task EnsureCellenOneTablesExistAsync()
        {
            using (var connection = new SqliteConnection(ConnectionString))
            {
                await connection.OpenAsync();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = CellenOneSchemaSql;
                    await command.ExecuteNonQueryAsync();
                }

                // Migration: add the in-frame pixel position columns to databases created before that feature.
                bool hasImageX = false;
                using (var check = connection.CreateCommand())
                {
                    check.CommandText = "PRAGMA table_info(isolated_cells)";
                    using var reader = await check.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        if (reader.GetString(1).Equals("image_x", StringComparison.OrdinalIgnoreCase)) { hasImageX = true; break; }
                    }
                }
                if (!hasImageX)
                {
                    using var alter = connection.CreateCommand();
                    alter.CommandText = "ALTER TABLE isolated_cells ADD COLUMN image_x REAL; ALTER TABLE isolated_cells ADD COLUMN image_y REAL;";
                    await alter.ExecuteNonQueryAsync();
                }

                bool hasNObjects = false;
                using (var check = connection.CreateCommand())
                {
                    check.CommandText = "PRAGMA table_info(isolated_cells)";
                    using var reader = await check.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        if (reader.GetString(1).Equals("n_objects", StringComparison.OrdinalIgnoreCase)) { hasNObjects = true; break; }
                    }
                }
                if (!hasNObjects)
                {
                    using var alter = connection.CreateCommand();
                    alter.CommandText = "ALTER TABLE isolated_cells ADD COLUMN n_objects INTEGER;";
                    await alter.ExecuteNonQueryAsync();
                }

                bool hasBlobCount = false;
                using (var check = connection.CreateCommand())
                {
                    check.CommandText = "PRAGMA table_info(isolated_cells)";
                    using var reader = await check.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        if (reader.GetString(1).Equals("blob_count", StringComparison.OrdinalIgnoreCase)) { hasBlobCount = true; break; }
                    }
                }
                if (!hasBlobCount)
                {
                    using var alter = connection.CreateCommand();
                    alter.CommandText = "ALTER TABLE isolated_cells ADD COLUMN blob_count INTEGER;";
                    await alter.ExecuteNonQueryAsync();
                }

                // Migration: per-cell QC review disposition (manual flag / keep / discard) set in the viewer.
                bool hasReviewStatus = false;
                using (var check = connection.CreateCommand())
                {
                    check.CommandText = "PRAGMA table_info(isolated_cells)";
                    using var reader = await check.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        if (reader.GetString(1).Equals("review_status", StringComparison.OrdinalIgnoreCase)) { hasReviewStatus = true; break; }
                    }
                }
                if (!hasReviewStatus)
                {
                    using var alter = connection.CreateCommand();
                    alter.CommandText = "ALTER TABLE isolated_cells ADD COLUMN review_status TEXT; ALTER TABLE isolated_cells ADD COLUMN review_note TEXT;";
                    await alter.ExecuteNonQueryAsync();
                }

                // Migration: run-level ejection/sedimentation zone boundaries (camera pixels).
                bool hasEjBound = false;
                using (var check = connection.CreateCommand())
                {
                    check.CommandText = "PRAGMA table_info(cellenone_runs)";
                    using var reader = await check.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        if (reader.GetString(1).Equals("ejection_bound", StringComparison.OrdinalIgnoreCase)) { hasEjBound = true; break; }
                    }
                }
                if (!hasEjBound)
                {
                    using var alter = connection.CreateCommand();
                    alter.CommandText = "ALTER TABLE cellenone_runs ADD COLUMN ejection_bound INTEGER; ALTER TABLE cellenone_runs ADD COLUMN sedimentation_bound INTEGER;";
                    await alter.ExecuteNonQueryAsync();
                }

                // ---- raw_file_name uniqueness -----------------------------------------------------------------
                // The code treats raw_file_name as unique across the project - GetRawFileNameToIdMappingAsync and
                // LoadCellTypeClassificationsAsync both build dictionaries keyed on it and THROW on a duplicate,
                // aborting the project load - but nothing enforced it. A duplicate import used to be able to
                // create one.
                //
                // The index cannot be created blindly: on a database that already contains duplicates
                // CREATE UNIQUE INDEX fails, which would make an existing project unopenable. So detect first,
                // and on an already-duplicated database leave the index off (the app-level guards prevent new
                // duplicates) rather than refuse to open the project.
                // exclusion_reason on pre-existing databases.
                bool hasExclusionReason = false;
                using (var check = connection.CreateCommand())
                {
                    check.CommandText = "PRAGMA table_info(excluded_runs)";
                    using var reader = await check.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        if (reader.GetString(1).Equals("exclusion_reason", StringComparison.OrdinalIgnoreCase))
                        { hasExclusionReason = true; break; }
                    }
                }
                if (!hasExclusionReason)
                {
                    using var alter = connection.CreateCommand();
                    alter.CommandText = "ALTER TABLE excluded_runs ADD COLUMN exclusion_reason TEXT";
                    await alter.ExecuteNonQueryAsync();
                }

                long duplicateNames = 0;
                using (var dupCheck = connection.CreateCommand())
                {
                    dupCheck.CommandText = @"
                        SELECT COUNT(*) FROM (
                            SELECT raw_file_name FROM raw_files
                            GROUP BY raw_file_name HAVING COUNT(*) > 1
                        )";
                    var scalar = await dupCheck.ExecuteScalarAsync();
                    duplicateNames = scalar == null || scalar == DBNull.Value ? 0 : Convert.ToInt64(scalar);
                }

                if (duplicateNames == 0)
                {
                    using var idx = connection.CreateCommand();
                    idx.CommandText =
                        "CREATE UNIQUE INDEX IF NOT EXISTS idx_raw_files_name_unique ON raw_files(raw_file_name)";
                    await idx.ExecuteNonQueryAsync();
                }
                else
                {
                    // Surface it rather than failing silently: these rows will still throw on project load until
                    // they are cleaned up, and the user needs to know which project is affected.
                    System.Diagnostics.Debug.WriteLine(
                        $"[Migration] raw_files contains {duplicateNames} duplicated raw_file_name value(s); " +
                        "the uniqueness index was NOT created. Remove the duplicate import to enable it.");
                }
            }
        }

        /// <summary>
        /// Loads project information
        /// </summary>
        public async Task<ProjectInfo> GetProjectInfoAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT * FROM project_info LIMIT 1";
                    using (var reader = await command.ExecuteReaderAsync())
                    {
                        if (await reader.ReadAsync())
                        {
                            return new ProjectInfo
                            {
                                ProjectId = reader.GetInt32(0),
                                ProjectName = reader.GetString(1),
                                CreatedDate = DateTime.Parse(reader.GetString(2)),
                                LastModified = DateTime.Parse(reader.GetString(3)),
                                Description = reader.IsDBNull(4) ? "" : reader.GetString(4)
                            };
                        }
                    }
                }
            }

            return null;
        }

        public async Task UpdateProjectInfoAsync(string projectName, string description)
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                        UPDATE project_info 
                        SET project_name = @name, description = @description, last_modified = @modified
                    ";
                    command.Parameters.AddWithValue("@name", projectName);
                    command.Parameters.AddWithValue("@description", description ?? "");
                    command.Parameters.AddWithValue("@modified", DateTime.Now.ToString("o"));
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// Ensures the cell type classifications table exists (for existing databases created before this feature)
        /// </summary>
        public async Task EnsureCellTypeClassificationsTableExistsAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                CREATE TABLE IF NOT EXISTS raw_file_cell_type_classifications (
                    classification_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    raw_file_id INTEGER NOT NULL UNIQUE,
                    predicted_cell_type TEXT NOT NULL,
                    composite_score REAL NOT NULL,
                    spearman_correlation REAL NOT NULL,
                    specificity_score REAL NOT NULL,
                    hypergeometric_pvalue REAL NOT NULL,
                    confidence REAL NOT NULL DEFAULT 0.0,
                    scorer_method TEXT NOT NULL DEFAULT 'Standard',
                    classified_at TEXT DEFAULT CURRENT_TIMESTAMP,
                    FOREIGN KEY (raw_file_id) REFERENCES raw_files(raw_file_id)
                );
            ";
                    await command.ExecuteNonQueryAsync();
                }

                // Migration: add confidence column to existing tables
                try
                {
                    using (var alterCmd = connection.CreateCommand())
                    {
                        alterCmd.CommandText = "ALTER TABLE raw_file_cell_type_classifications ADD COLUMN confidence REAL NOT NULL DEFAULT 0.0";
                        await alterCmd.ExecuteNonQueryAsync();
                    }
                }
                catch (Exception) { /* Column already exists */ }

                // Migration: tag which classifier produced each row (legacy rows are the shipped Standard classifier).
                try
                {
                    using (var alterCmd = connection.CreateCommand())
                    {
                        alterCmd.CommandText = "ALTER TABLE raw_file_cell_type_classifications ADD COLUMN scorer_method TEXT NOT NULL DEFAULT 'Standard'";
                        await alterCmd.ExecuteNonQueryAsync();
                    }
                }
                catch (Exception) { /* Column already exists */ }
            }
        }

        /// <summary>
        /// Ensures the excluded_runs table exists (for existing databases created before this feature)
        /// </summary>
        public async Task EnsureExcludedRunsTableExistsAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                CREATE TABLE IF NOT EXISTS excluded_runs (
                    raw_file_id INTEGER PRIMARY KEY,
                    excluded_at TEXT DEFAULT CURRENT_TIMESTAMP,
                    exclusion_reason TEXT,
                    FOREIGN KEY (raw_file_id) REFERENCES raw_files(raw_file_id)
                );
            ";
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// How many runs have a stored cell-type label: the number of labels CellTypeClassificationService's
        /// LoadCellTypeClassificationsAsync gives (its rows joined to their runs, one per run name), counted by the
        /// database without reading the labels, their class scores or their marker terms. Zero when the project has no
        /// classification table yet.
        /// </summary>
        public async Task<int> CountClassifiedRunsAsync()
        {
            using var connection = new SqliteConnection($"Data Source={_projectDbPath}");
            await connection.OpenAsync();
            using var count = connection.CreateCommand();
            count.CommandText = @"SELECT COUNT(DISTINCT rf.raw_file_name COLLATE BINARY)
                                  FROM raw_file_cell_type_classifications c JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id";
            try
            {
                return Convert.ToInt32(await count.ExecuteScalarAsync());
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 1) // SQLITE_ERROR includes an absent table.
            {
                // Check the schema only on failure. Other SQL errors still reach the status strip's fallback.
                using var exists = connection.CreateCommand();
                exists.CommandText = @"SELECT EXISTS (SELECT 1 FROM sqlite_master
                    WHERE type IN ('table', 'view') AND name = 'raw_file_cell_type_classifications' COLLATE NOCASE)";
                if (Convert.ToInt64(await exists.ExecuteScalarAsync()) == 0)
                    return 0;
                throw;
            }
        }

        /// <summary>
        /// The runs excluded in this project, by run name, each with the reason recorded for it (empty when none was).
        /// Reads the reason column only when the table has it (it is added at open on databases made before it).
        /// </summary>
        public async Task<Dictionary<string, string>> LoadExcludedRunsAsync()
        {
            var excluded = new Dictionary<string, string>(StringComparer.Ordinal);
            using var connection = new SqliteConnection($"Data Source={_projectDbPath}");
            await connection.OpenAsync();

            bool hasReason = false;
            using (var check = connection.CreateCommand())
            {
                check.CommandText = "PRAGMA table_info(excluded_runs)";
                using var columns = await check.ExecuteReaderAsync();
                while (await columns.ReadAsync())
                    hasReason |= columns.GetString(1).Equals("exclusion_reason", StringComparison.OrdinalIgnoreCase);
            }

            using var command = connection.CreateCommand();
            command.CommandText = hasReason
                ? "SELECT rf.raw_file_name, er.exclusion_reason FROM excluded_runs er JOIN raw_files rf ON rf.raw_file_id = er.raw_file_id"
                : "SELECT rf.raw_file_name, NULL FROM excluded_runs er JOIN raw_files rf ON rf.raw_file_id = er.raw_file_id";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                excluded[reader.GetString(0)] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            return excluded;
        }

        /// <summary>
        /// Records the run named <paramref name="runName"/> as excluded. A run already excluded keeps the reason it was
        /// excluded for; the given one is written only when none was. False when the project has no run of that name.
        /// </summary>
        public async Task<bool> ExcludeRunAsync(string runName, string reason)
        {
            using var connection = new SqliteConnection($"Data Source={_projectDbPath}");
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO excluded_runs (raw_file_id, excluded_at, exclusion_reason)
                SELECT raw_file_id, @at, @reason FROM raw_files WHERE raw_file_name = @run
                ON CONFLICT(raw_file_id) DO UPDATE SET
                    exclusion_reason = COALESCE(excluded_runs.exclusion_reason, excluded.exclusion_reason)";
            command.Parameters.AddWithValue("@run", runName);
            command.Parameters.AddWithValue("@at", DateTime.Now.ToString("o"));
            command.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
            return await command.ExecuteNonQueryAsync() > 0;
        }

        /// <summary>Takes the run named <paramref name="runName"/> out of the excluded runs.</summary>
        public async Task RestoreRunAsync(string runName)
        {
            using var connection = new SqliteConnection($"Data Source={_projectDbPath}");
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM excluded_runs WHERE raw_file_id IN (SELECT raw_file_id FROM raw_files WHERE raw_file_name = @run)";
            command.Parameters.AddWithValue("@run", runName);
            await command.ExecuteNonQueryAsync();
        }

        /// <summary>Removes every excluded run of the project, whatever it was excluded for.</summary>
        public async Task ClearExcludedRunsAsync()
        {
            using var connection = new SqliteConnection($"Data Source={_projectDbPath}");
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM excluded_runs";
            await command.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// Ensures the protein_annotations table exists (for existing databases created before this feature)
        /// </summary>
        public async Task EnsureProteinAnnotationsTableExistsAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                CREATE TABLE IF NOT EXISTS protein_annotations (
                    accession TEXT PRIMARY KEY,
                    entry_name TEXT,
                    protein_name TEXT,
                    gene_name TEXT,
                    organism TEXT,
                    full_header TEXT,
                    source TEXT
                );
            ";
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// Adds the source column to existing protein_annotations table (migration for existing databases)
        /// </summary>
        public async Task MigrateProteinAnnotationsAddSourceColumnAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    // Check if source column already exists
                    command.CommandText = "PRAGMA table_info(protein_annotations)";
                    bool sourceExists = false;

                    using (var reader = await command.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            var columnName = reader.GetString(1); // column name is at index 1
                            if (columnName.Equals("source", StringComparison.OrdinalIgnoreCase))
                            {
                                sourceExists = true;
                                break;
                            }
                        }
                    }

                    // Add column if it doesn't exist
                    if (!sourceExists)
                    {
                        command.CommandText = "ALTER TABLE protein_annotations ADD COLUMN source TEXT";
                        await command.ExecuteNonQueryAsync();
                    }
                }
            }
        }

        /// <summary>
        /// Ensures the cell_type_key_markers table exists (for existing databases created before this feature)
        /// </summary>
        public async Task EnsureKeyMarkersTableExistsAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                CREATE TABLE IF NOT EXISTS cell_type_key_markers (
                    cell_type TEXT NOT NULL,
                    gene_name TEXT NOT NULL,
                    added_at TEXT DEFAULT CURRENT_TIMESTAMP,
                    PRIMARY KEY (cell_type, gene_name)
                ) WITHOUT ROWID;
            ";
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// Saves key markers for a cell type (replaces existing markers for that cell type)
        /// </summary>
        public async Task SaveKeyMarkersAsync(string cellType, IEnumerable<string> markers)
        {
            await EnsureKeyMarkersTableExistsAsync();

            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var transaction = connection.BeginTransaction())
                {
                    // Delete existing markers for this cell type
                    using (var deleteCmd = connection.CreateCommand())
                    {
                        deleteCmd.CommandText = "DELETE FROM cell_type_key_markers WHERE cell_type = @cellType";
                        deleteCmd.Parameters.AddWithValue("@cellType", cellType);
                        await deleteCmd.ExecuteNonQueryAsync();
                    }

                    // Insert new markers
                    foreach (var marker in markers)
                    {
                        using (var insertCmd = connection.CreateCommand())
                        {
                            insertCmd.CommandText = @"
                                INSERT INTO cell_type_key_markers (cell_type, gene_name, added_at)
                                VALUES (@cellType, @geneName, @addedAt)
                            ";
                            insertCmd.Parameters.AddWithValue("@cellType", cellType);
                            insertCmd.Parameters.AddWithValue("@geneName", marker);
                            insertCmd.Parameters.AddWithValue("@addedAt", DateTime.Now.ToString("o"));
                            await insertCmd.ExecuteNonQueryAsync();
                        }
                    }

                    transaction.Commit();
                }
            }
        }

        /// <summary>
        /// Loads all key markers for all cell types
        /// </summary>
        public async Task<Dictionary<string, HashSet<string>>> LoadAllKeyMarkersAsync()
        {
            await EnsureKeyMarkersTableExistsAsync();

            var result = new Dictionary<string, HashSet<string>>();
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT cell_type, gene_name FROM cell_type_key_markers ORDER BY cell_type, gene_name";

                    using (var reader = await command.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            var cellType = reader.GetString(0);
                            var geneName = reader.GetString(1);

                            if (!result.ContainsKey(cellType))
                                result[cellType] = new HashSet<string>();

                            result[cellType].Add(geneName);
                        }
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Loads key markers for a specific cell type
        /// </summary>
        public async Task<HashSet<string>> LoadKeyMarkersForCellTypeAsync(string cellType)
        {
            await EnsureKeyMarkersTableExistsAsync();

            var result = new HashSet<string>();
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT gene_name FROM cell_type_key_markers WHERE cell_type = @cellType";
                    command.Parameters.AddWithValue("@cellType", cellType);

                    using (var reader = await command.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            result.Add(reader.GetString(0));
                        }
                    }
                }
            }

            return result;
        }

        // ==================== CELL TYPE PRIOR WEIGHTS ====================

        /// <summary>
        /// Ensures the cell_type_priors table exists
        /// </summary>
        public async Task EnsurePriorsTableExistsAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                CREATE TABLE IF NOT EXISTS cell_type_priors (
                    cell_type TEXT NOT NULL PRIMARY KEY,
                    weight REAL NOT NULL DEFAULT 1.0,
                    updated_at TEXT DEFAULT CURRENT_TIMESTAMP
                ) WITHOUT ROWID;
            ";
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// Saves a prior weight for a cell type
        /// </summary>
        public async Task SavePriorWeightAsync(string cellType, double weight)
        {
            await EnsurePriorsTableExistsAsync();

            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                    INSERT OR REPLACE INTO cell_type_priors (cell_type, weight, updated_at)
                    VALUES (@cellType, @weight, @updatedAt)
                ";
                    command.Parameters.AddWithValue("@cellType", cellType);
                    command.Parameters.AddWithValue("@weight", weight);
                    command.Parameters.AddWithValue("@updatedAt", DateTime.Now.ToString("o"));
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// Loads all prior weights for all cell types
        /// </summary>
        public async Task<Dictionary<string, double>> LoadAllPriorWeightsAsync()
        {
            await EnsurePriorsTableExistsAsync();

            var result = new Dictionary<string, double>();
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT cell_type, weight FROM cell_type_priors";

                    using (var reader = await command.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            result[reader.GetString(0)] = reader.GetDouble(1);
                        }
                    }
                }
            }

            return result;
        }

        // ==================== PROTEIN CONTAMINANTS ====================

        /// <summary>
        /// Ensures the protein_contaminants table exists (migration for existing databases)
        /// </summary>
        public async Task EnsureProteinContaminantsTableExistsAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                CREATE TABLE IF NOT EXISTS protein_contaminants (
                    protein_group TEXT PRIMARY KEY,
                    marked_at TEXT DEFAULT CURRENT_TIMESTAMP
                );
            ";
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// Saves the current set of contaminant protein groups to the database (replaces all).
        /// </summary>
        public async Task SaveContaminantsAsync(HashSet<string> contaminantIds)
        {
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var transaction = connection.BeginTransaction())
                {
                    try
                    {
                        using (var clearCmd = connection.CreateCommand())
                        {
                            clearCmd.CommandText = "DELETE FROM protein_contaminants";
                            await clearCmd.ExecuteNonQueryAsync();
                        }

                        if (contaminantIds != null && contaminantIds.Count > 0)
                        {
                            using (var insertCmd = connection.CreateCommand())
                            {
                                insertCmd.CommandText = "INSERT INTO protein_contaminants (protein_group) VALUES (@pg)";
                                var param = insertCmd.Parameters.Add("@pg", SqliteType.Text);

                                foreach (var pg in contaminantIds)
                                {
                                    param.Value = pg;
                                    await insertCmd.ExecuteNonQueryAsync();
                                }
                            }
                        }

                        await transaction.CommitAsync();
                    }
                    catch
                    {
                        await transaction.RollbackAsync();
                        throw;
                    }
                }
            }
        }

        /// <summary>
        /// Loads all contaminant protein groups from the database.
        /// </summary>
        public async Task<HashSet<string>> LoadContaminantsAsync()
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT protein_group FROM protein_contaminants";

                    using (var reader = await command.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            result.Add(reader.GetString(0));
                        }
                    }
                }
            }

            return result;
        }

        // ---- k-means cluster assignments (persisted so they survive reopen and can label the PLP export) ----

        public async Task EnsureKMeansClustersTableExistsAsync()
        {
            var connectionString = $"Data Source={_projectDbPath}";
            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                CREATE TABLE IF NOT EXISTS kmeans_clusters (
                    run_name TEXT PRIMARY KEY,
                    cluster_id INTEGER NOT NULL,
                    cluster_label TEXT,
                    k INTEGER,
                    basis TEXT,
                    updated_at TEXT DEFAULT CURRENT_TIMESTAMP
                );
            ";
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// Replaces the stored k-means assignment with the latest result. <paramref name="basis"/> records what the
        /// clustering was computed on (e.g. "UMAP, k=5") for transparency in the UI / export.
        /// </summary>
        public async Task SaveKMeansAssignmentsAsync(Dictionary<string, int> runToCluster, int k, string basis)
        {
            await EnsureKMeansClustersTableExistsAsync();
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                using (var transaction = connection.BeginTransaction())
                {
                    try
                    {
                        using (var clearCmd = connection.CreateCommand())
                        {
                            clearCmd.CommandText = "DELETE FROM kmeans_clusters";
                            await clearCmd.ExecuteNonQueryAsync();
                        }

                        if (runToCluster != null && runToCluster.Count > 0)
                        {
                            using (var insertCmd = connection.CreateCommand())
                            {
                                insertCmd.CommandText = @"INSERT OR REPLACE INTO kmeans_clusters
                                    (run_name, cluster_id, cluster_label, k, basis)
                                    VALUES (@run, @cid, @label, @k, @basis)";
                                var pRun = insertCmd.Parameters.Add("@run", SqliteType.Text);
                                var pCid = insertCmd.Parameters.Add("@cid", SqliteType.Integer);
                                var pLabel = insertCmd.Parameters.Add("@label", SqliteType.Text);
                                var pK = insertCmd.Parameters.Add("@k", SqliteType.Integer);
                                var pBasis = insertCmd.Parameters.Add("@basis", SqliteType.Text);
                                pK.Value = k;
                                pBasis.Value = (object)basis ?? DBNull.Value;

                                foreach (var kvp in runToCluster)
                                {
                                    if (kvp.Value < 0) continue; // unassigned (non-finite coords) → don't persist
                                    pRun.Value = kvp.Key;
                                    pCid.Value = kvp.Value;
                                    pLabel.Value = "Cluster " + (kvp.Value + 1);
                                    await insertCmd.ExecuteNonQueryAsync();
                                }
                            }
                        }

                        await transaction.CommitAsync();
                    }
                    catch
                    {
                        await transaction.RollbackAsync();
                        throw;
                    }
                }
            }
        }

        /// <summary>Loads the persisted per-run k-means cluster labels (run name → "Cluster N"), for the PLP export.</summary>
        public async Task<Dictionary<string, string>> LoadKMeansLabelsAsync()
        {
            var result = new Dictionary<string, string>();
            var connectionString = $"Data Source={_projectDbPath}";

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                // Tolerate a project that has never run k-means (table absent).
                using (var ensure = connection.CreateCommand())
                {
                    ensure.CommandText = @"
                CREATE TABLE IF NOT EXISTS kmeans_clusters (
                    run_name TEXT PRIMARY KEY,
                    cluster_id INTEGER NOT NULL,
                    cluster_label TEXT,
                    k INTEGER,
                    basis TEXT,
                    updated_at TEXT DEFAULT CURRENT_TIMESTAMP
                );";
                    await ensure.ExecuteNonQueryAsync();
                }

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT run_name, cluster_label FROM kmeans_clusters";
                    using (var reader = await command.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            if (!reader.IsDBNull(0))
                                result[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
                        }
                    }
                }
            }

            return result;
        }
    }
}
