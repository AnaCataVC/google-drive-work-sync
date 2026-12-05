using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GoogleDriveWorkSync.Helpers;
using GoogleDriveWorkSync.Models;
using GoogleDriveWorkSync.Services.Interfaces;

namespace GoogleDriveWorkSync.Services;

/// <summary>
/// Implementation of Google Drive synchronization service using Google Apps Script Web App bridge.
/// Supports batching up to 8 files / 9 MB, SHA-256 caching with fast-path metadata, retry with backoff,
/// read-only preview of out-of-sync files, and shared hash index for work files and Claude context.
/// </summary>
public partial class DriveSyncService : IDriveSyncService, IDisposable
{
    private const string SettingsKey = "DriveSyncSettings";
    public static readonly string DefaultDataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GoogleDriveWorkSync",
        "Data");

    /// <summary>
    /// Directory holding the hash index and error log. Settable so tests never touch the user's real index.
    /// </summary>
    public static string DataDirectory { get; set; } = DefaultDataDirectory;
    private static string HashIndexFile => Path.Combine(DataDirectory, "sync_hashes.json");
    private static string ErrorsFile => Path.Combine(DataDirectory, "sync_errors.json");
    private static string ClaudeErrorsFile => Path.Combine(DataDirectory, "sync_claude_errors.json");

    private const string UnreadableDirectoryCategory = "Carpeta sin acceso";
    private const int MaxBatchFileCount = 8;
    private const long MaxBatchRawBytes = 9L * 1024 * 1024;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly SemaphoreSlim _uploadSemaphore = new(1, 1);
    private readonly object _hashLock = new();
    private bool _hashIndexDirty;
    private readonly object _errorLock = new();
    private readonly List<SyncErrorItem> _lastSyncErrors = new();
    private readonly List<SyncErrorItem> _lastClaudeSyncErrors = new();
    private Dictionary<string, HashCacheEntry> _hashIndex = new(StringComparer.OrdinalIgnoreCase);

    private DriveSyncSettings _settings;
    private CancellationTokenSource? _activeCts;
    private readonly object _ctsLock = new();
    private int _isSyncing; // 0 = idle, 1 = syncing

    public DriveSyncSettings Settings => _settings;
    public bool IsSyncing => Volatile.Read(ref _isSyncing) == 1;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_settings.WebAppUrl);

    public IReadOnlyList<SyncErrorItem> LastSyncErrors
    {
        get
        {
            lock (_errorLock)
            {
                return _lastSyncErrors.ToList().AsReadOnly();
            }
        }
    }

    public IReadOnlyList<SyncErrorItem> LastClaudeSyncErrors
    {
        get
        {
            lock (_errorLock)
            {
                return _lastClaudeSyncErrors.ToList().AsReadOnly();
            }
        }
    }

    public event EventHandler? SettingsChanged;
    public event EventHandler<SyncProgressReport>? SyncProgressChanged;
    public event EventHandler<SyncResultSummary>? SyncCompleted;
    public event EventHandler<IReadOnlyList<SyncErrorItem>>? SyncErrorsChanged;
    public event EventHandler<IReadOnlyList<SyncErrorItem>>? ClaudeSyncErrorsChanged;

    public DriveSyncService(HttpClient? httpClient = null)
    {
        _ownsClient = httpClient == null;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _settings = LoadSettings();
        LoadHashIndex();
        LoadSyncErrors();
        LoadClaudeSyncErrors();
    }

    public void UpdateSettings(DriveSyncSettings settings)
    {
        // Ordinal: Apps Script deployment IDs are case-sensitive, so a case change is a different target.
        if (!string.Equals(_settings.WebAppUrl, settings.WebAppUrl, StringComparison.Ordinal))
        {
            ClearHashIndex();
        }

        _settings = settings;
        SaveSettings();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearHashIndex()
    {
        lock (_hashLock)
        {
            _hashIndex.Clear();
            SaveHashIndex();
        }
    }

    public void ClearSyncErrors()
    {
        lock (_errorLock)
        {
            _lastSyncErrors.Clear();
            SaveSyncErrors();
        }
        SyncErrorsChanged?.Invoke(this, LastSyncErrors);
    }

    public void ClearClaudeSyncErrors()
    {
        lock (_errorLock)
        {
            _lastClaudeSyncErrors.Clear();
            SaveClaudeSyncErrors();
        }
        ClaudeSyncErrorsChanged?.Invoke(this, LastClaudeSyncErrors);
    }

    public void CancelSync()
    {
        lock (_ctsLock)
        {
            try
            {
                if (_activeCts != null && !_activeCts.IsCancellationRequested)
                {
                    _activeCts.Cancel();
                }
            }
            catch (ObjectDisposedException) { }
        }
    }

    public async Task<SyncResultSummary> RunSyncAsync(
        IProgress<SyncProgressReport>? progress = null,
        CancellationToken cancellationToken = default,
        bool forceFullSync = false,
        SyncSource? onlySource = null)
    {
        if (Interlocked.CompareExchange(ref _isSyncing, 1, 0) != 0)
        {
            return new SyncResultSummary
            {
                Message = "Ya hay una sincronización en curso."
            };
        }

        if (!IsConfigured || !EnumerateSources().Any())
        {
            Interlocked.Exchange(ref _isSyncing, 0);
            return new SyncResultSummary
            {
                Message = "Configuración incompleta: Verifica la URL del Web App y las carpetas locales."
            };
        }

        CancellationToken token;
        lock (_ctsLock)
        {
            _activeCts?.Dispose();
            _activeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            token = _activeCts.Token;
        }

        var summary = new SyncResultSummary();
        var currentRunErrors = new List<SyncErrorItem>();

        try
        {
            ReportProgress(progress, new SyncProgressReport
            {
                StatusMessage = "Escaneando archivos locales..."
            });

            var (localFiles, unreadableDirectories) = await CollectFilesAsync(progress, token, onlySource);
            summary.TotalScanned = localFiles.Count;

            foreach (var directory in unreadableDirectories)
            {
                RecordError(summary, currentRunErrors, new SyncErrorItem
                {
                    FileName = Path.GetFileName(directory),
                    FilePath = directory,
                    ErrorCategory = UnreadableDirectoryCategory,
                    ErrorMessage = "No se pudo leer la carpeta; su contenido no se sincronizó.",
                    Timestamp = DateTime.Now
                });
            }

            int processed = 0;
            var pendingUploads = new List<UploadCandidate>();

            foreach (var file in localFiles)
            {
                if (token.IsCancellationRequested)
                {
                    summary.Message = "Sincronización cancelada por el usuario.";
                    break;
                }

                processed++;

                var classification = ClassifyFile(file, forceFullSync);

                if (classification.Outcome == FileClassificationOutcome.MetadataStale)
                {
                    SetKnownHash(file.HashKey, classification.Hash!, classification.StatFileInfo);
                }

                if (classification.Outcome == FileClassificationOutcome.Unreadable)
                {
                    var (category, friendlyMsg) = CategorizeError(classification.ReadError!, file.FilePath);
                    RecordError(summary, currentRunErrors, new SyncErrorItem
                    {
                        FileName = file.FileName,
                        FilePath = file.FilePath,
                        RelativePath = file.RelativePath,
                        HashKey = file.HashKey,
                        ErrorCategory = category,
                        ErrorMessage = friendlyMsg,
                        Timestamp = DateTime.Now
                    });
                    continue;
                }

                if (classification.Outcome != FileClassificationOutcome.NeedsUpload)
                {
                    summary.Skipped++;
                    ReportProgress(progress, new SyncProgressReport
                    {
                        TotalFiles = summary.TotalScanned,
                        ProcessedFiles = processed,
                        CurrentFileName = file.FileName,
                        UploadedCount = summary.Uploaded,
                        SkippedCount = summary.Skipped,
                        ErrorCount = summary.Errors,
                        StatusMessage = $"Sin cambios: {file.FileName}"
                    });
                    continue;
                }

                file.Hash = classification.Hash!;
                pendingUploads.Add(new UploadCandidate(
                    file.FilePath, file.FileName, file.RelativePath, file.HashKey, file.Hash, classification.StatFileInfo!, classification.IsNew));
            }

            PersistHashIndex();

            if (!token.IsCancellationRequested)
            {
                int totalPending = pendingUploads.Count;
                var batches = BuildBatches(pendingUploads);
                foreach (var batch in batches)
                {
                    if (token.IsCancellationRequested)
                    {
                        summary.Message = "Sincronización cancelada por el usuario.";
                        break;
                    }

                    ReportProgress(progress, new SyncProgressReport
                    {
                        TotalFiles = summary.TotalScanned,
                        ProcessedFiles = processed,
                        CurrentFileName = batch.Count == 1 ? batch[0].FileName : $"{batch.Count} archivos",
                        UploadedCount = summary.Uploaded,
                        SkippedCount = summary.Skipped,
                        ErrorCount = summary.Errors,
                        TotalPendingFiles = totalPending,
                        StatusMessage = batch.Count == 1
                            ? $"Subiendo: {batch[0].FileName}..."
                            : $"Subiendo lote de {batch.Count} archivos..."
                    });

                    var completedItems = await ProcessBatchAsync(batch, summary, currentRunErrors, token);

                    ReportProgress(progress, new SyncProgressReport
                    {
                        TotalFiles = summary.TotalScanned,
                        ProcessedFiles = processed,
                        CurrentFileName = batch[^1].FileName,
                        UploadedCount = summary.Uploaded,
                        SkippedCount = summary.Skipped,
                        ErrorCount = summary.Errors,
                        TotalPendingFiles = totalPending,
                        CompletedItems = completedItems,
                        StatusMessage = $"Progreso: {summary.Uploaded} subidos, {summary.Errors} errores."
                    });
                }
            }

            lock (_errorLock)
            {
                _lastSyncErrors.Clear();
                _lastSyncErrors.AddRange(currentRunErrors);
                SaveSyncErrors();
            }
            SyncErrorsChanged?.Invoke(this, LastSyncErrors);

            if (!token.IsCancellationRequested)
            {
                // Note: Orphan hashes are preserved in _hashIndex so the user can review and trash them
                // via DetectOrphansAsync / TrashOrphansAsync. Manual purging remains available via PurgeOrphanHashes().

                summary.Message = summary.Success
                    ? $"Sincronización completada: {summary.Uploaded} subidos, {summary.Skipped} sin cambios."
                    : $"Sincronización completada con {summary.Errors} errores ({summary.Uploaded} subidos, {summary.Skipped} sin cambios).";

                _settings.LastSyncTime = DateTime.Now;
                _settings.LastSyncStatus = summary.Success
                    ? $"Al día ({DateTime.Now:HH:mm})"
                    : $"Completado con {summary.Errors} errores ({DateTime.Now:HH:mm})";
                SaveSettings();
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.LogCrash("DriveSyncService_RunSyncAsync", ex, "Error durante la sincronización");
            summary.Message = $"Error durante la sincronización: {ex.Message}";
        }
        finally
        {
            lock (_ctsLock)
            {
                _activeCts?.Dispose();
                _activeCts = null;
            }

            Interlocked.Exchange(ref _isSyncing, 0);
            SyncCompleted?.Invoke(this, summary);
        }

        return summary;
    }

    public async Task<SyncResultSummary> RetryFailedFilesAsync(
        IProgress<SyncProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _isSyncing, 1, 0) != 0)
        {
            return new SyncResultSummary
            {
                Message = "Ya hay una sincronización en curso."
            };
        }

        if (!IsConfigured)
        {
            Interlocked.Exchange(ref _isSyncing, 0);
            return new SyncResultSummary
            {
                Message = "Configuración incompleta: Verifica la URL del Web App."
            };
        }

        List<SyncErrorItem> filesToRetry;
        lock (_errorLock)
        {
            filesToRetry = _lastSyncErrors.ToList();
        }

        if (filesToRetry.Count == 0)
        {
            Interlocked.Exchange(ref _isSyncing, 0);
            return new SyncResultSummary
            {
                Message = "No hay archivos con error pendientes de reintentar."
            };
        }

        CancellationToken token;
        lock (_ctsLock)
        {
            _activeCts?.Dispose();
            _activeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            token = _activeCts.Token;
        }

        var summary = new SyncResultSummary
        {
            TotalScanned = filesToRetry.Count
        };

        var remainingErrors = new List<SyncErrorItem>();
        int processed = 0;

        try
        {
            var pendingRetries = new List<UploadCandidate>();
            var filters = CreateFilters();
            var activePrefixes = new HashSet<string>(
                EnumerateSources().Select(s => s.EffectiveDestinationPrefix), StringComparer.OrdinalIgnoreCase);

            foreach (var item in filesToRetry)
            {
                processed++;

                // A directory cannot be retried on its own; the next full sync re-scans it.
                if (item.ErrorCategory == UnreadableDirectoryCategory)
                {
                    remainingErrors.Add(item);
                    continue;
                }

                // Drop errors whose source was removed or whose file is now filtered out:
                // a regular sync would no longer upload them either.
                var pipeIndex = item.HashKey.IndexOf('|');
                if (pipeIndex < 0 || !activePrefixes.Contains(item.HashKey[..pipeIndex]) ||
                    (File.Exists(item.FilePath) && !filters.ShouldIncludeFile(new FileInfo(item.FilePath), out _)))
                {
                    continue;
                }

                if (!File.Exists(item.FilePath))
                {
                    summary.Errors++;
                    var (category, friendlyMsg) = CategorizeError(
                        new FileNotFoundException("El archivo local ya no existe.", item.FilePath), item.FilePath);
                    item.ErrorMessage = friendlyMsg;
                    item.ErrorCategory = category;
                    item.Timestamp = DateTime.Now;
                    remainingErrors.Add(item);
                    summary.FailedFiles.Add(item);
                    continue;
                }

                // Snapshot metadata before hashing, and hash the current bytes rather than reusing
                // the failed run's hash, so the index describes what is actually uploaded now.
                var info = SnapshotFileInfo(item.FilePath);
                string currentHash;
                try
                {
                    currentHash = ComputeSha256(item.FilePath);
                }
                catch (Exception ex)
                {
                    summary.Errors++;
                    var (category, friendlyMsg) = CategorizeError(ex, item.FilePath);
                    item.ErrorMessage = friendlyMsg;
                    item.ErrorCategory = category;
                    item.Timestamp = DateTime.Now;
                    remainingErrors.Add(item);
                    summary.FailedFiles.Add(item);
                    continue;
                }

                pendingRetries.Add(new UploadCandidate(
                    item.FilePath, item.FileName, item.RelativePath, item.HashKey, currentHash, info, GetKnownHash(item.HashKey) == null));
            }

            int totalRetries = pendingRetries.Count;
            var batches = BuildBatches(pendingRetries);
            for (int bi = 0; bi < batches.Count; bi++)
            {
                if (token.IsCancellationRequested)
                {
                    summary.Message = "Reintento cancelado por el usuario.";
                    for (int rem = bi; rem < batches.Count; rem++)
                    {
                        foreach (var candidate in batches[rem])
                        {
                            remainingErrors.Add(BuildErrorItem(candidate, "Cancelado", "Reintento cancelado por el usuario."));
                        }
                    }
                    break;
                }

                var batch = batches[bi];

                ReportProgress(progress, new SyncProgressReport
                {
                    TotalFiles = summary.TotalScanned,
                    ProcessedFiles = processed,
                    CurrentFileName = batch.Count == 1 ? batch[0].FileName : $"{batch.Count} archivos",
                    UploadedCount = summary.Uploaded,
                    SkippedCount = summary.Skipped,
                    ErrorCount = summary.Errors,
                    TotalPendingFiles = totalRetries,
                    StatusMessage = batch.Count == 1
                        ? $"Reintentando: {batch[0].FileName}..."
                        : $"Reintentando lote de {batch.Count} archivos..."
                });

                var completedItems = await ProcessBatchAsync(batch, summary, remainingErrors, token);

                ReportProgress(progress, new SyncProgressReport
                {
                    TotalFiles = summary.TotalScanned,
                    ProcessedFiles = processed,
                    CurrentFileName = batch[^1].FileName,
                    UploadedCount = summary.Uploaded,
                    SkippedCount = summary.Skipped,
                    ErrorCount = summary.Errors,
                    TotalPendingFiles = totalRetries,
                    CompletedItems = completedItems,
                    StatusMessage = $"Progreso: {summary.Uploaded} subidos, {summary.Errors} errores."
                });
            }

            lock (_errorLock)
            {
                _lastSyncErrors.Clear();
                _lastSyncErrors.AddRange(remainingErrors);
                SaveSyncErrors();
            }
            SyncErrorsChanged?.Invoke(this, LastSyncErrors);

            summary.FailedFiles = remainingErrors;
            if (!token.IsCancellationRequested)
            {
                summary.Message = summary.Success
                    ? $"Reintento exitoso: Todos los {summary.Uploaded} archivos se subieron correctamente."
                    : $"Reintento completado: {summary.Uploaded} subidos, {summary.Errors} aún con error.";

                _settings.LastSyncTime = DateTime.Now;
                _settings.LastSyncStatus = summary.Success
                    ? $"Al día ({DateTime.Now:HH:mm})"
                    : $"Completado con {summary.Errors} errores ({DateTime.Now:HH:mm})";
                SaveSettings();
            }
        }
        catch (Exception ex)
        {
            summary.Message = $"Error durante el reintento: {ex.Message}";
        }
        finally
        {
            lock (_ctsLock)
            {
                _activeCts?.Dispose();
                _activeCts = null;
            }

            Interlocked.Exchange(ref _isSyncing, 0);
            SyncCompleted?.Invoke(this, summary);
        }

        return summary;
    }

    public async Task<SyncResultSummary> SyncClaudeCandidatesAsync(
        IEnumerable<ClaudeDiscoveryCandidate> candidates,
        Func<ClaudeDiscoveryCandidate, string> drivePathBuilder,
        IProgress<SyncProgressReport>? progress = null,
        CancellationToken cancellationToken = default,
        bool forceFullSync = false)
    {
        if (Interlocked.CompareExchange(ref _isSyncing, 1, 0) != 0)
        {
            return new SyncResultSummary
            {
                Message = "Ya hay una sincronización en curso."
            };
        }

        if (!IsConfigured)
        {
            Interlocked.Exchange(ref _isSyncing, 0);
            return new SyncResultSummary
            {
                Message = "Configuración incompleta: Verifica la URL del Web App en Ajustes."
            };
        }

        CancellationToken token;
        lock (_ctsLock)
        {
            _activeCts?.Dispose();
            _activeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            token = _activeCts.Token;
        }

        var summary = new SyncResultSummary();
        var currentRunErrors = new List<SyncErrorItem>();

        try
        {
            var candidateList = (candidates ?? Enumerable.Empty<ClaudeDiscoveryCandidate>())
                .Where(c => !c.IsTrackedByGit)
                .ToList();

            summary.TotalScanned = candidateList.Count;
            var pendingUploads = new List<UploadCandidate>();
            var candidateByPath = new Dictionary<string, ClaudeDiscoveryCandidate>(StringComparer.OrdinalIgnoreCase);
            int processed = 0;

            foreach (var candidate in candidateList)
            {
                if (token.IsCancellationRequested)
                {
                    summary.Message = "Sincronización cancelada por el usuario.";
                    break;
                }

                processed++;
                candidateByPath[candidate.FilePath] = candidate;
                string drivePath = drivePathBuilder(candidate);

                var localMeta = new LocalFileMetadata
                {
                    FilePath = candidate.FilePath,
                    FileName = Path.GetFileName(candidate.FilePath),
                    RelativePath = drivePath,
                    HashKey = drivePath,
                    FileSize = candidate.FileSizeBytes
                };

                var classification = ClassifyFile(localMeta, forceFullSync);

                if (classification.Outcome == FileClassificationOutcome.MetadataStale)
                {
                    RefreshKnownMetadata(drivePath, classification.StatFileInfo!);
                    DiagnosticLogger.RunOnUIThread(() => candidate.SyncStatus = CandidateSyncStatus.UpToDate);
                }

                if (classification.Outcome == FileClassificationOutcome.Unreadable)
                {
                    var (category, friendlyMsg) = CategorizeError(classification.ReadError!, candidate.FilePath);
                    RecordError(summary, currentRunErrors, new SyncErrorItem
                    {
                        FileName = localMeta.FileName,
                        FilePath = candidate.FilePath,
                        RelativePath = drivePath,
                        HashKey = drivePath,
                        ErrorCategory = category,
                        ErrorMessage = friendlyMsg,
                        Timestamp = DateTime.Now
                    });
                    continue;
                }

                if (classification.Outcome != FileClassificationOutcome.NeedsUpload)
                {
                    DiagnosticLogger.RunOnUIThread(() => candidate.SyncStatus = CandidateSyncStatus.UpToDate);
                    summary.Skipped++;
                    progress?.Report(new SyncProgressReport
                    {
                        TotalFiles = summary.TotalScanned,
                        ProcessedFiles = processed,
                        CurrentFileName = localMeta.FileName,
                        UploadedCount = summary.Uploaded,
                        SkippedCount = summary.Skipped,
                        ErrorCount = summary.Errors,
                        StatusMessage = $"Sin cambios: {localMeta.FileName}"
                    });
                    continue;
                }

                pendingUploads.Add(new UploadCandidate(
                    candidate.FilePath,
                    localMeta.FileName,
                    drivePath,
                    drivePath,
                    classification.Hash!,
                    classification.StatFileInfo!,
                    classification.IsNew));
            }

            PersistHashIndex();

            if (!token.IsCancellationRequested)
            {
                int totalPending = pendingUploads.Count;
                var batches = BuildBatches(pendingUploads);
                int processedPending = 0;

                foreach (var batch in batches)
                {
                    if (token.IsCancellationRequested)
                    {
                        summary.Message = "Sincronización cancelada por el usuario.";
                        break;
                    }

                    progress?.Report(new SyncProgressReport
                    {
                        TotalFiles = totalPending,
                        ProcessedFiles = processedPending,
                        CurrentFileName = batch.Count == 1 ? batch[0].FileName : $"{batch.Count} archivos",
                        UploadedCount = summary.Uploaded,
                        SkippedCount = summary.Skipped,
                        ErrorCount = summary.Errors,
                        TotalPendingFiles = totalPending,
                        StatusMessage = batch.Count == 1
                            ? $"Subiendo: {batch[0].FileName}..."
                            : $"Subiendo lote de {batch.Count} archivos de contexto IA..."
                    });

                    var completedItems = await ProcessBatchAsync(batch, summary, currentRunErrors, token, emitGlobalReport: false);
                    processedPending += batch.Count;

                    var succeededPaths = new HashSet<string>(completedItems.Where(c => c.Success).Select(c => c.FilePath), StringComparer.OrdinalIgnoreCase);
                    foreach (var uploaded in batch.Where(b => succeededPaths.Contains(b.FilePath)))
                    {
                        MarkSupersededClaudeEntries(uploaded.HashKey, uploaded.FilePath);
                    }
                    PersistPendingHashIndexChanges();

                    DiagnosticLogger.RunOnUIThread(() =>
                    {
                        foreach (var completed in completedItems)
                        {
                            if (completed.Success && candidateByPath.TryGetValue(completed.FilePath, out var matchedCandidate))
                            {
                                matchedCandidate.SyncStatus = CandidateSyncStatus.UpToDate;
                            }
                        }
                    });

                    progress?.Report(new SyncProgressReport
                    {
                        TotalFiles = totalPending,
                        ProcessedFiles = processedPending,
                        CurrentFileName = batch[^1].FileName,
                        UploadedCount = summary.Uploaded,
                        SkippedCount = summary.Skipped,
                        ErrorCount = summary.Errors,
                        TotalPendingFiles = totalPending,
                        CompletedItems = completedItems,
                        StatusMessage = $"Progreso: {summary.Uploaded} subidos, {summary.Errors} errores."
                    });
                }
            }

            lock (_errorLock)
            {
                _lastClaudeSyncErrors.Clear();
                _lastClaudeSyncErrors.AddRange(currentRunErrors);
                SaveClaudeSyncErrors();
            }
            ClaudeSyncErrorsChanged?.Invoke(this, LastClaudeSyncErrors);

            summary.FailedFiles = currentRunErrors;

            if (!token.IsCancellationRequested)
            {
                summary.Message = summary.Success
                    ? (summary.Uploaded == 0 && summary.Skipped > 0
                        ? $"Todos los archivos seleccionados ({summary.Skipped}) ya están al día en Google Drive."
                        : $"Sincronización completada: {summary.Uploaded} respaldados, {summary.Skipped} sin cambios.")
                    : $"Sincronización completada con {summary.Errors} errores ({summary.Uploaded} respaldados, {summary.Skipped} sin cambios).";

                if (summary.Uploaded > 0 || summary.Errors == 0)
                {
                    _settings.LastClaudeSyncAt = DateTime.Now;
                    if (summary.Uploaded > 0)
                    {
                        _settings.LastClaudeSyncCount = summary.Uploaded;
                    }
                    SaveSettings();
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.LogCrash("DriveSyncService_SyncClaudeCandidatesAsync", ex, "Error durante la sincronización de Claude");
            summary.Message = $"Error durante la sincronización: {ex.Message}";
        }
        finally
        {
            lock (_ctsLock)
            {
                _activeCts?.Dispose();
                _activeCts = null;
            }

            Interlocked.Exchange(ref _isSyncing, 0);
        }

        return summary;
    }

    public async Task<SyncResultSummary> RetryClaudeFailedFilesAsync(
        IProgress<SyncProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _isSyncing, 1, 0) != 0)
        {
            return new SyncResultSummary
            {
                Message = "Ya hay una sincronización en curso."
            };
        }

        if (!IsConfigured)
        {
            Interlocked.Exchange(ref _isSyncing, 0);
            return new SyncResultSummary
            {
                Message = "Configuración incompleta: Verifica la URL del Web App."
            };
        }

        List<SyncErrorItem> filesToRetry;
        lock (_errorLock)
        {
            filesToRetry = _lastClaudeSyncErrors.ToList();
        }

        if (filesToRetry.Count == 0)
        {
            Interlocked.Exchange(ref _isSyncing, 0);
            return new SyncResultSummary
            {
                Message = "No hay archivos de Claude con error pendientes de reintentar."
            };
        }

        CancellationToken token;
        lock (_ctsLock)
        {
            _activeCts?.Dispose();
            _activeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            token = _activeCts.Token;
        }

        var summary = new SyncResultSummary
        {
            TotalScanned = filesToRetry.Count
        };

        var remainingErrors = new List<SyncErrorItem>();

        try
        {
            var pendingRetries = new List<UploadCandidate>();

            foreach (var item in filesToRetry)
            {
                if (!File.Exists(item.FilePath))
                {
                    summary.Errors++;
                    var (category, friendlyMsg) = CategorizeError(
                        new FileNotFoundException("El archivo local ya no existe.", item.FilePath), item.FilePath);
                    item.ErrorMessage = friendlyMsg;
                    item.ErrorCategory = category;
                    item.Timestamp = DateTime.Now;
                    remainingErrors.Add(item);
                    summary.FailedFiles.Add(item);
                    continue;
                }

                var info = SnapshotFileInfo(item.FilePath);
                string currentHash;
                try
                {
                    currentHash = ComputeSha256(item.FilePath);
                }
                catch (Exception ex)
                {
                    summary.Errors++;
                    var (category, friendlyMsg) = CategorizeError(ex, item.FilePath);
                    item.ErrorMessage = friendlyMsg;
                    item.ErrorCategory = category;
                    item.Timestamp = DateTime.Now;
                    remainingErrors.Add(item);
                    summary.FailedFiles.Add(item);
                    continue;
                }

                pendingRetries.Add(new UploadCandidate(
                    item.FilePath,
                    item.FileName,
                    item.RelativePath,
                    item.HashKey,
                    currentHash,
                    info,
                    GetKnownHash(item.HashKey) == null));
            }

            int totalRetries = pendingRetries.Count;
            var batches = BuildBatches(pendingRetries);
            int processedRetries = 0;

            for (int bi = 0; bi < batches.Count; bi++)
            {
                if (token.IsCancellationRequested)
                {
                    summary.Message = "Reintento cancelado por el usuario.";
                    for (int rem = bi; rem < batches.Count; rem++)
                    {
                        foreach (var candidate in batches[rem])
                        {
                            remainingErrors.Add(BuildErrorItem(candidate, "Cancelado", "Reintento cancelado por el usuario."));
                        }
                    }
                    break;
                }

                var batch = batches[bi];

                progress?.Report(new SyncProgressReport
                {
                    TotalFiles = totalRetries,
                    ProcessedFiles = processedRetries,
                    CurrentFileName = batch.Count == 1 ? batch[0].FileName : $"{batch.Count} archivos",
                    UploadedCount = summary.Uploaded,
                    SkippedCount = summary.Skipped,
                    ErrorCount = summary.Errors,
                    TotalPendingFiles = totalRetries,
                    StatusMessage = batch.Count == 1
                        ? $"Reintentando: {batch[0].FileName}..."
                        : $"Reintentando lote de {batch.Count} archivos..."
                });

                var completedItems = await ProcessBatchAsync(batch, summary, remainingErrors, token, emitGlobalReport: false);
                processedRetries += batch.Count;

                progress?.Report(new SyncProgressReport
                {
                    TotalFiles = totalRetries,
                    ProcessedFiles = processedRetries,
                    CurrentFileName = batch[^1].FileName,
                    UploadedCount = summary.Uploaded,
                    SkippedCount = summary.Skipped,
                    ErrorCount = summary.Errors,
                    TotalPendingFiles = totalRetries,
                    CompletedItems = completedItems,
                    StatusMessage = $"Progreso: {summary.Uploaded} subidos, {summary.Errors} errores."
                });
            }

            lock (_errorLock)
            {
                _lastClaudeSyncErrors.Clear();
                _lastClaudeSyncErrors.AddRange(remainingErrors);
                SaveClaudeSyncErrors();
            }
            ClaudeSyncErrorsChanged?.Invoke(this, LastClaudeSyncErrors);

            summary.FailedFiles = remainingErrors;
            if (!token.IsCancellationRequested)
            {
                summary.Message = summary.Success
                    ? $"Reintento exitoso: Todos los {summary.Uploaded} archivos de Claude se subieron correctamente."
                    : $"Reintento completado: {summary.Uploaded} subidos, {summary.Errors} aún con error.";

                if (summary.Uploaded > 0)
                {
                    _settings.LastClaudeSyncAt = DateTime.Now;
                    _settings.LastClaudeSyncCount = summary.Uploaded;
                    SaveSettings();
                }
            }
        }
        catch (Exception ex)
        {
            summary.Message = $"Error durante el reintento: {ex.Message}";
        }
        finally
        {
            lock (_ctsLock)
            {
                _activeCts?.Dispose();
                _activeCts = null;
            }

            Interlocked.Exchange(ref _isSyncing, 0);
        }

        return summary;
    }

    public async Task<IReadOnlyList<OutOfSyncFile>> PreviewOutOfSyncAsync(
        CancellationToken cancellationToken = default,
        SyncSource? onlySource = null)
    {
        if (!IsConfigured)
        {
            return Array.Empty<OutOfSyncFile>();
        }

        var (localFiles, _) = await CollectFilesAsync(progress: null, cancellationToken, onlySource);
        var result = new List<OutOfSyncFile>();

        foreach (var file in localFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var classification = ClassifyFile(file, forceFullSync: false);
            if (classification.Outcome is not (FileClassificationOutcome.NeedsUpload or FileClassificationOutcome.Unreadable))
                continue;

            result.Add(new OutOfSyncFile
            {
                FileName = file.FileName,
                FilePath = file.FilePath,
                RelativePath = file.RelativePath,
                FileSize = file.FileSize,
                Reason = classification.Outcome == FileClassificationOutcome.Unreadable
                    ? "Sin acceso"
                    : classification.IsNew ? "Nuevo" : "Modificado"
            });
        }

        return result;
    }

    public async Task<string?> TestConnectionAsync(string webAppUrl, string? authToken = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(webAppUrl))
            throw new ArgumentException("La URL del Web App no puede estar vacía.");

        string tempFile = Path.Combine(Path.GetTempPath(), "test_drive_sync.txt");
        try
        {
            await File.WriteAllTextAsync(tempFile, $"Google Drive Work Sync - Prueba de conexión realizada el {DateTime.Now}", cancellationToken);
            var (success, _) = await UploadSingleFileInternalWithResultAsync(tempFile, "_healthcheck/connection-test.txt", "text/plain", webAppUrl, authToken, cancellationToken);
            return success ? "OK" : null;
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
    }


    public async Task<(bool Success, string? FileId)> UploadSingleFileWithResultAsync(
        string localFilePath,
        string destinationRelativePath,
        string mimeType,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured) return (false, null);
        return await UploadSingleFileInternalWithResultAsync(localFilePath, destinationRelativePath, mimeType, _settings.WebAppUrl, null, cancellationToken);
    }

    private async Task<(bool Success, string? FileId)> UploadSingleFileInternalWithResultAsync(
        string localFilePath,
        string destinationRelativePath,
        string mimeType,
        string webAppUrl,
        string? overrideAuthToken,
        CancellationToken cancellationToken)
    {
        var fileInfo = new FileInfo(localFilePath);
        string hash = ComputeSha256(localFilePath);
        string fileName = Path.GetFileName(localFilePath);

        var candidate = new UploadCandidate(localFilePath, fileName, destinationRelativePath, destinationRelativePath, hash, fileInfo);
        var results = await UploadBatchAsync(new List<UploadCandidate> { candidate }, webAppUrl, cancellationToken, mimeType, overrideAuthToken);
        if (results.Count > 0 && results[0].Success)
        {
            return (true, results[0].FileId);
        }
        return (false, null);
    }

    public CandidateSyncStatus EvaluateFileStatus(string filePath, string destinationKey)
    {
        if (!File.Exists(filePath)) return CandidateSyncStatus.New;

        // Metadata is captured before hashing (see ClassifyFile) so a concurrent write is never
        // recorded as confirmed.
        var fileInfo = SnapshotFileInfo(filePath);
        string? cachedHash = GetKnownHash(destinationKey);

        if (cachedHash != null && IsMetadataConfirmed(destinationKey, filePath, fileInfo.Length))
        {
            ClaimCurrentClaudeKey(destinationKey, filePath);
            return CandidateSyncStatus.UpToDate;
        }

        if (cachedHash == null)
        {
            return CandidateSyncStatus.New;
        }

        ClaimCurrentClaudeKey(destinationKey, filePath);

        string currentHash;
        try
        {
            currentHash = ComputeSha256(filePath);
        }
        catch (Exception ex)
        {
            // A locked file must neither abort the whole scan nor pass as unchanged: reporting it as
            // modified sends it to the sync, which records the read failure as a per-file error.
            DiagnosticLogger.LogCrash("DriveSyncService_EvaluateFileStatus", ex, $"No se pudo calcular hash (archivo bloqueado o sin permiso): {filePath}");
            return CandidateSyncStatus.Modified;
        }

        if (!string.Equals(cachedHash, currentHash, StringComparison.OrdinalIgnoreCase))
        {
            return CandidateSyncStatus.Modified;
        }

        // Same content with a new timestamp: record the timestamp, or the file is re-hashed on every scan.
        RefreshKnownMetadata(destinationKey, fileInfo);
        return CandidateSyncStatus.UpToDate;
    }

    public void PersistPendingHashIndexChanges()
    {
        lock (_hashLock)
        {
            if (!_hashIndexDirty) return;
            SaveHashIndex();
            _hashIndexDirty = false;
        }
    }

    /// <summary>
    /// Updates timestamp and size of an existing entry in place, keeping its FileId and paths,
    /// which restore and orphan detection rely on.
    /// </summary>
    private void RefreshKnownMetadata(string hashKey, FileInfo statFileInfo)
    {
        lock (_hashLock)
        {
            if (!_hashIndex.TryGetValue(hashKey, out var entry)) return;
            entry.LastWriteTimeUtcTicks = statFileInfo.LastWriteTimeUtc.Ticks;
            entry.FileSize = statFileInfo.Length;
            _hashIndexDirty = true;
        }
    }

    /// <summary>
    /// Records that <paramref name="currentKey"/> is where the local file syncs today: an earlier
    /// supersession of it is lifted (for example after a setting is reverted) and other entries for
    /// the same file are superseded. Only keys already on Drive claim, so an older copy is never
    /// offered for removal before its replacement exists.
    /// </summary>
    private void ClaimCurrentClaudeKey(string currentKey, string localFilePath)
    {
        lock (_hashLock)
        {
            if (!_hashIndex.TryGetValue(currentKey, out var current)) return;
            if (current.SupersededByKey != null)
            {
                current.SupersededByKey = null;
                _hashIndexDirty = true;
            }
        }
        MarkSupersededClaudeEntries(currentKey, localFilePath);
    }

    /// <summary>
    /// Flags other Claude entries that pointed at the same local file under an older Drive path
    /// (layout or settings change), so orphan detection offers to remove the stale Drive copy.
    /// </summary>
    private void MarkSupersededClaudeEntries(string currentKey, string localFilePath)
    {
        string claudePrefix = string.IsNullOrWhiteSpace(_settings.ClaudeDestinationPrefix)
            ? "claude-md-unversioned"
            : _settings.ClaudeDestinationPrefix.Trim('/');
        lock (_hashLock)
        {
            foreach (var (key, entry) in _hashIndex)
            {
                if (string.Equals(key, currentKey, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(entry.LocalFilePath, localFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isClaudeEntry = key.StartsWith(claudePrefix, StringComparison.OrdinalIgnoreCase) ||
                                     (entry.DriveRelativePath?.StartsWith(claudePrefix, StringComparison.OrdinalIgnoreCase) ?? false);
                if (isClaudeEntry && !string.Equals(entry.SupersededByKey, currentKey, StringComparison.OrdinalIgnoreCase))
                {
                    entry.SupersededByKey = currentKey;
                    _hashIndexDirty = true;
                }
            }
        }
    }

    public sealed record UploadCandidate(string FilePath, string FileName, string RelativePath, string HashKey, string Hash, FileInfo Info, bool IsNew = false);
    private sealed record BatchUploadResult(bool Success, string? FileId, string? ErrorMessage);

    public static List<List<UploadCandidate>> BuildBatches(List<UploadCandidate> candidates)
    {
        var batches = new List<List<UploadCandidate>>();
        var current = new List<UploadCandidate>();
        long currentBytes = 0;

        foreach (var candidate in candidates)
        {
            if (current.Count > 0 &&
                (current.Count >= MaxBatchFileCount || currentBytes + candidate.Info.Length > MaxBatchRawBytes))
            {
                batches.Add(current);
                current = new List<UploadCandidate>();
                currentBytes = 0;
            }

            current.Add(candidate);
            currentBytes += candidate.Info.Length;
        }

        if (current.Count > 0)
            batches.Add(current);

        return batches;
    }

    private static SyncErrorItem BuildErrorItem(UploadCandidate candidate, string category, string message) => new()
    {
        FileName = candidate.FileName,
        FilePath = candidate.FilePath,
        RelativePath = candidate.RelativePath,
        HashKey = candidate.HashKey,
        Hash = candidate.Hash,
        ErrorMessage = message,
        ErrorCategory = category,
        Timestamp = DateTime.Now
    };

    private static void RecordError(SyncResultSummary summary, List<SyncErrorItem> errorSink, SyncErrorItem errorItem)
    {
        summary.Errors++;
        errorSink.Add(errorItem);
        summary.FailedFiles.Add(errorItem);
    }

    /// <summary>
    /// Returns a FileInfo whose length and timestamps are read now. FileInfo otherwise caches them
    /// lazily on first access, which could record metadata from after the hash was computed.
    /// </summary>
    private static FileInfo SnapshotFileInfo(string filePath)
    {
        var info = new FileInfo(filePath);
        info.Refresh();
        return info;
    }

    private SyncFilterOptions CreateFilters() => SyncFilterOptions.Create(
        _settings.IncludedExtensions,
        _settings.ExcludedExtensions,
        _settings.ExcludedFolders,
        _settings.MaxFileSizeMb);

    private async Task<List<CompletedSyncItem>> ProcessBatchAsync(
        List<UploadCandidate> batch,
        SyncResultSummary summary,
        List<SyncErrorItem> errorSink,
        CancellationToken token,
        bool emitGlobalReport = true)
    {
        var completedItems = new List<CompletedSyncItem>();
        try
        {
            var results = await UploadBatchAsync(batch, _settings.WebAppUrl, token);
            for (int i = 0; i < batch.Count; i++)
            {
                var candidate = batch[i];
                var result = results[i];

                if (result.Success)
                {
                    SetKnownHash(candidate.HashKey, candidate.Hash, candidate.Info, result.FileId, candidate.RelativePath, candidate.FilePath);
                    summary.Uploaded++;
                    completedItems.Add(new CompletedSyncItem
                    {
                        FilePath = candidate.FilePath,
                        FileName = candidate.FileName,
                        IsNew = candidate.IsNew,
                        Success = true
                    });
                }
                else
                {
                    summary.Errors++;
                    var (category, friendlyMsg) = CategorizeError(new Exception(result.ErrorMessage ?? "Error desconocido"), candidate.FilePath);
                    var errorItem = BuildErrorItem(candidate, category, friendlyMsg);
                    errorSink.Add(errorItem);
                    summary.FailedFiles.Add(errorItem);
                    completedItems.Add(new CompletedSyncItem
                    {
                        FilePath = candidate.FilePath,
                        FileName = candidate.FileName,
                        IsNew = candidate.IsNew,
                        Success = false
                    });
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Not a failure: a regular sync re-detects these files, and a retry keeps them pending.
            foreach (var candidate in batch)
            {
                errorSink.Add(BuildErrorItem(candidate, "Cancelado", "Subida cancelada por el usuario."));
                completedItems.Add(new CompletedSyncItem
                {
                    FilePath = candidate.FilePath,
                    FileName = candidate.FileName,
                    IsNew = candidate.IsNew,
                    Success = false
                });
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.LogCrash("DriveSyncService_ProcessBatchAsync", ex, $"Error al procesar lote de {batch.Count} archivos");
            var (category, friendlyMsg) = CategorizeError(ex, batch.Count == 1 ? batch[0].FilePath : $"{batch.Count} archivos en lote");
            foreach (var candidate in batch)
            {
                summary.Errors++;
                var errorItem = BuildErrorItem(candidate, category, friendlyMsg);
                errorSink.Add(errorItem);
                summary.FailedFiles.Add(errorItem);
                completedItems.Add(new CompletedSyncItem
                {
                    FilePath = candidate.FilePath,
                    FileName = candidate.FileName,
                    IsNew = candidate.IsNew,
                    Success = false
                });
            }
        }
        finally
        {
            PersistHashIndex();
        }

        return completedItems;
    }

    private static async Task<byte[]> ReadFileBytesSharedAsync(string filePath, CancellationToken token)
    {
        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 81920,
            useAsync: true);

        using var ms = new MemoryStream((int)Math.Min(stream.Length, int.MaxValue));
        await stream.CopyToAsync(ms, token);
        return ms.ToArray();
    }

    private async Task<List<BatchUploadResult>> UploadBatchAsync(
        List<UploadCandidate> batch,
        string webAppUrl,
        CancellationToken token,
        string? overrideMimeType = null,
        string? overrideAuthToken = null)
    {
        await _uploadSemaphore.WaitAsync(token);
        try
        {
            var results = new BatchUploadResult?[batch.Count];
            var uploadableIndices = new List<int>();
            var fileEntries = new List<object>();

            for (int i = 0; i < batch.Count; i++)
            {
                var candidate = batch[i];
                try
                {
                    byte[] fileBytes = await ReadFileBytesSharedAsync(candidate.FilePath, token);
                    string fileName = ResolveUploadName(candidate.FilePath, candidate.RelativePath);

                    fileEntries.Add(new
                    {
                        filename = fileName,
                        relativePath = candidate.RelativePath,
                        mimeType = overrideMimeType ?? GetMimeType(fileName),
                        data = Convert.ToBase64String(fileBytes)
                    });
                    uploadableIndices.Add(i);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    DiagnosticLogger.LogCrash("DriveSyncService_UploadBatchAsync_ReadFile", ex, $"Error al leer archivo para subida: {candidate.FilePath}");
                    var (category, friendlyMsg) = CategorizeError(ex, candidate.FilePath);
                    results[i] = new BatchUploadResult(false, null, friendlyMsg);
                }
            }

            if (fileEntries.Count == 0)
            {
                return results.Select(r => r ?? new BatchUploadResult(false, null, "Error al preparar archivo.")).ToList();
            }

            var payload = new Dictionary<string, object?> { ["files"] = fileEntries };
            string? tokenToUse = !string.IsNullOrWhiteSpace(overrideAuthToken)
                ? overrideAuthToken.Trim()
                : _settings.AuthToken;

            if (!string.IsNullOrWhiteSpace(tokenToUse))
            {
                payload["authToken"] = tokenToUse.Trim();
            }

            string requestJson = JsonSerializer.Serialize(payload);

            int maxRetries = 2;
            int delayMs = 1500;

            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                try
                {
                    var content = new StringContent(requestJson, Encoding.UTF8, "application/json");
                    var response = await _httpClient.PostAsync(webAppUrl, content, token);

                    if ((response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
                         response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable ||
                         response.StatusCode == System.Net.HttpStatusCode.InternalServerError) && attempt < maxRetries)
                    {
                        await Task.Delay(delayMs + Random.Shared.Next(100, 500), token);
                        delayMs *= 2;
                        continue;
                    }

                    response.EnsureSuccessStatusCode();

                    var responseString = await response.Content.ReadAsStringAsync(token);

                    JsonElement result;
                    try
                    {
                        result = JsonSerializer.Deserialize<JsonElement>(responseString);
                    }
                    catch (JsonException)
                    {
                        if (attempt < maxRetries)
                        {
                            await Task.Delay(delayMs + Random.Shared.Next(100, 500), token);
                            delayMs *= 2;
                            continue;
                        }

                        string rawPreview = responseString.Length > 200 ? responseString[..200] + "..." : responseString;
                        throw new Exception($"Respuesta inválida de Apps Script (no es JSON):\n{rawPreview}");
                    }

                    if (result.TryGetProperty("status", out var status) && status.GetString() == "error")
                    {
                        string msg = result.TryGetProperty("message", out var m) ? m.GetString() ?? "Error desconocido" : "Error desconocido";

                        if ((msg.Contains("Service invoked too many times", StringComparison.OrdinalIgnoreCase) ||
                             msg.Contains("rate limit", StringComparison.OrdinalIgnoreCase)) && attempt < maxRetries)
                        {
                            await Task.Delay(delayMs + Random.Shared.Next(100, 500), token);
                            delayMs *= 2;
                            continue;
                        }

                        throw new Exception($"Apps Script Error: {msg}");
                    }

                    var perFileResults = new List<BatchUploadResult>(uploadableIndices.Count);
                    if (result.TryGetProperty("results", out var resultsArray) && resultsArray.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in resultsArray.EnumerateArray())
                        {
                            bool itemSuccess = item.TryGetProperty("status", out var itemStatus) && itemStatus.GetString() == "success";
                            string? fileId = item.TryGetProperty("fileId", out var fid) ? fid.GetString() : null;
                            string? errMsg = item.TryGetProperty("message", out var im) ? im.GetString() : null;
                            perFileResults.Add(new BatchUploadResult(itemSuccess, fileId, errMsg));
                        }
                    }

                    if (perFileResults.Count != uploadableIndices.Count)
                    {
                        throw new Exception("Apps Script devolvió una cantidad de resultados distinta a la cantidad de archivos enviados.");
                    }

                    for (int j = 0; j < uploadableIndices.Count; j++)
                    {
                        results[uploadableIndices[j]] = perFileResults[j];
                    }

                    return results.Select(r => r ?? new BatchUploadResult(false, null, "Error al procesar archivo.")).ToList();
                }
                catch (Exception ex) when (attempt < maxRetries && !token.IsCancellationRequested &&
                                           (ex is TaskCanceledException || ex is HttpRequestException))
                {
                    await Task.Delay(delayMs + Random.Shared.Next(100, 500), token);
                    delayMs *= 2;
                }
            }

            throw new Exception("Se agotaron los intentos de subida.");
        }
        finally
        {
            _uploadSemaphore.Release();
        }
    }

    public static (string Category, string FriendlyMessage) CategorizeError(Exception ex, string filePath)
    {
        if (ex is IOException ioEx && (ioEx.HResult == unchecked((int)0x80070020) || ioEx.Message.Contains("used by another process", StringComparison.OrdinalIgnoreCase)))
        {
            return ("Archivo en uso / Bloqueado", "El archivo está abierto en otra aplicación o bloqueado por Windows.");
        }

        if (ex is UnauthorizedAccessException)
        {
            return ("Permiso denegado", "Sin permisos de lectura para acceder a este archivo local.");
        }

        if (ex is TaskCanceledException || ex is TimeoutException)
        {
            return ("Tiempo de espera agotado", "La subida superó el límite de tiempo de Google Apps Script.");
        }

        var message = ex.Message;
        if (message.Contains("429") || message.Contains("Service invoked too many times", StringComparison.OrdinalIgnoreCase) || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
        {
            return ("Límite de Google Apps Script", "Google Apps Script ha superado la cuota de peticiones por minuto o día.");
        }

        if (message.Contains("503") || message.Contains("500") || message.Contains("504") || message.Contains("Respuesta inválida de Apps Script", StringComparison.OrdinalIgnoreCase))
        {
            return ("Error de servidor en Google", "El servidor de Google Apps Script falló o devolvió una respuesta no válida.");
        }

        if (message.Contains("Payload too large", StringComparison.OrdinalIgnoreCase) || message.Contains("OutOfMemory", StringComparison.OrdinalIgnoreCase))
        {
            return ("Archivo demasiado grande", "El archivo excede el tamaño máximo permitido para subir vía Base64.");
        }

        return ("Error de subida", message);
    }

    public static string ResolveUploadName(string filePath, string normalizedRelativePath)
    {
        var lastSegment = normalizedRelativePath.Split('/')[^1];
        return string.IsNullOrWhiteSpace(lastSegment) ? Path.GetFileName(filePath) : lastSegment;
    }

    /// <summary>
    /// Scans a folder breadth-first. Directory links (junctions, symlinks) are not followed, since they
    /// can form cycles. Directories that cannot be read are added to <paramref name="unreadableDirectories"/>
    /// so the caller can report them instead of treating their contents as synced.
    /// Glob exclusion patterns (settings plus the root's <c>.syncignore</c>) prune excluded directories
    /// without descending into them, so excluded files are never uploaded, previewed or hashed.
    /// </summary>
    public List<LocalFileMetadata> ScanFolder(
        string rootFolderPath,
        SyncFilterOptions? filters = null,
        List<string>? unreadableDirectories = null,
        GlobPatternMatcher? excludePatterns = null)
    {
        var results = new List<LocalFileMetadata>();
        if (string.IsNullOrWhiteSpace(rootFolderPath) || !Directory.Exists(rootFolderPath))
            return results;

        filters ??= new SyncFilterOptions();
        excludePatterns ??= GlobPatternMatcher.ForRoot(_settings.ExcludedPatterns, rootFolderPath);
        var directoriesQueue = new Queue<string>();
        directoriesQueue.Enqueue(rootFolderPath);

        while (directoriesQueue.Count > 0)
        {
            var currentDir = directoriesQueue.Dequeue();

            try
            {
                var subDirs = Directory.GetDirectories(currentDir);
                foreach (var subDir in subDirs)
                {
                    var dirInfo = new DirectoryInfo(subDir);
                    if (!filters.IsFolderExcluded(dirInfo.Name) &&
                        !dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                        !excludePatterns.IsExcluded(ToScanRelativePath(rootFolderPath, subDir), isDirectory: true))
                    {
                        directoriesQueue.Enqueue(subDir);
                    }
                }
            }
            catch (Exception)
            {
                unreadableDirectories?.Add(currentDir);
                continue;
            }

            try
            {
                var files = Directory.GetFiles(currentDir);
                foreach (var file in files)
                {
                    try
                    {
                        var relativePath = Path.GetRelativePath(rootFolderPath, file);
                        if (excludePatterns.IsExcluded(relativePath.Replace('\\', '/'), isDirectory: false))
                            continue;

                        var fileInfo = new FileInfo(file);
                        if (filters.ShouldIncludeFile(fileInfo, out _))
                        {
                            results.Add(new LocalFileMetadata
                            {
                                FilePath = file,
                                FileName = fileInfo.Name,
                                RelativePath = relativePath,
                                FileSize = fileInfo.Length,
                                Hash = string.Empty
                            });
                        }
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception)
            {
                unreadableDirectories?.Add(currentDir);
            }
        }

        return results;
    }

    private static string ToScanRelativePath(string rootFolderPath, string fullPath) =>
        Path.GetRelativePath(rootFolderPath, fullPath).Replace('\\', '/');

    private IEnumerable<SyncSource> EnumerateSources(SyncSource? onlySource = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool foundOnlySource = false;

        foreach (var source in _settings.Sources)
        {
            if (string.IsNullOrWhiteSpace(source.LocalFolderPath))
                continue;

            if (onlySource != null &&
                !string.Equals(source.LocalFolderPath, onlySource.LocalFolderPath, StringComparison.OrdinalIgnoreCase))
                continue;

            if (seen.Add($"{source.EffectiveDestinationPrefix}|{source.LocalFolderPath}"))
            {
                if (onlySource != null)
                {
                    foundOnlySource = true;
                }
                yield return source;
            }
        }

        if (onlySource != null && !foundOnlySource && !string.IsNullOrWhiteSpace(onlySource.LocalFolderPath))
        {
            yield return onlySource;
        }
    }

    private async Task<(List<LocalFileMetadata> Files, List<string> UnreadableDirectories)> CollectFilesAsync(
        IProgress<SyncProgressReport>? progress,
        CancellationToken token,
        SyncSource? onlySource = null)
    {
        return await Task.Run(() =>
        {
            var collected = new List<LocalFileMetadata>();
            var unreadableDirectories = new List<string>();
            var filters = CreateFilters();

            foreach (var source in EnumerateSources(onlySource))
            {
                token.ThrowIfCancellationRequested();

                var prefix = source.EffectiveDestinationPrefix;

                ReportProgress(progress, new SyncProgressReport
                {
                    StatusMessage = $"Escaneando {prefix}..."
                });

                foreach (var file in ScanFolder(source.LocalFolderPath, filters, unreadableDirectories))
                {
                    file.RelativePath = CombineDestination(prefix, file.RelativePath);
                    file.HashKey = $"{prefix}|{file.FilePath}";
                    collected.Add(file);
                }
            }

            return (collected, unreadableDirectories);
        }, token);
    }

    public static string CombineDestination(string? prefix, string relativePath)
    {
        var normalized = (relativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(prefix))
            return normalized;

        return $"{prefix.Replace('\\', '/').Trim('/')}/{normalized}";
    }

    private enum FileClassificationOutcome
    {
        Unchanged,
        MetadataStale,
        NeedsUpload,
        Unreadable
    }

    private readonly record struct FileClassification(
        FileClassificationOutcome Outcome, string? Hash, FileInfo? StatFileInfo, bool IsNew, Exception? ReadError = null);

    private FileClassification ClassifyFile(LocalFileMetadata file, bool forceFullSync)
    {
        // Metadata is captured before hashing: if the file changes in between, the stored timestamp
        // is older than the file's, so the next run re-hashes instead of trusting a stale entry.
        var statFileInfo = SnapshotFileInfo(file.FilePath);

        if (!forceFullSync && _settings.OnlyModifiedOrNew)
        {
            string? cachedHash = GetKnownHash(file.HashKey);
            bool metadataConfirmed = cachedHash != null && IsMetadataConfirmed(file.HashKey, file.FilePath, file.FileSize);

            if (metadataConfirmed)
            {
                return new FileClassification(FileClassificationOutcome.Unchanged, cachedHash, null, IsNew: false);
            }

            string hash;
            try
            {
                hash = ComputeSha256(file.FilePath);
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogCrash("DriveSyncService_ClassifyFile", ex, $"No se pudo calcular hash (archivo bloqueado o sin permiso): {file.FilePath}");
                return new FileClassification(FileClassificationOutcome.Unreadable, null, statFileInfo, IsNew: false, ex);
            }

            if (cachedHash != null && string.Equals(cachedHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                return new FileClassification(FileClassificationOutcome.MetadataStale, hash, statFileInfo, IsNew: false);
            }

            return new FileClassification(FileClassificationOutcome.NeedsUpload, hash, statFileInfo, IsNew: cachedHash == null);
        }
        else
        {
            string hash;
            try
            {
                hash = ComputeSha256(file.FilePath);
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogCrash("DriveSyncService_ClassifyFile", ex, $"No se pudo calcular hash (archivo bloqueado o sin permiso): {file.FilePath}");
                return new FileClassification(FileClassificationOutcome.Unreadable, null, statFileInfo, IsNew: false, ex);
            }
            return new FileClassification(FileClassificationOutcome.NeedsUpload, hash, statFileInfo, IsNew: GetKnownHash(file.HashKey) == null);
        }
    }

    public string ComputeSha256(string filePath)
    {
        return NativeSyncEngine.ComputeFileHash(filePath);
    }

    private void ReportProgress(IProgress<SyncProgressReport>? progress, SyncProgressReport report)
    {
        progress?.Report(report);
        SyncProgressChanged?.Invoke(this, report);
    }

    private string? GetKnownHash(string hashKey)
    {
        lock (_hashLock)
        {
            return _hashIndex.TryGetValue(hashKey, out var entry) ? entry.Hash : null;
        }
    }

    private bool IsMetadataConfirmed(string hashKey, string filePath, long scannedFileSize)
    {
        lock (_hashLock)
        {
            if (!_hashIndex.TryGetValue(hashKey, out var entry))
                return false;

            // Skip entries that were saved without metadata (legacy hash-only format).
            if (entry.LastWriteTimeUtcTicks == 0L)
                return false;

            try
            {
                var fi = new FileInfo(filePath);
                return fi.Exists &&
                       fi.LastWriteTimeUtc.Ticks == entry.LastWriteTimeUtcTicks &&
                       fi.Length == entry.FileSize &&
                       scannedFileSize == entry.FileSize;
            }
            catch
            {
                return false;
            }
        }
    }

    public void SaveKnownHash(string hashKey, string hash, FileInfo? fileInfo = null, string? fileId = null, string? driveRelativePath = null, string? localFilePath = null)
    {
        SetKnownHash(hashKey, hash, fileInfo, fileId, driveRelativePath, localFilePath);
        PersistHashIndex();
    }

    /// <summary>
    /// Updates the in-memory index only; bulk callers persist once per batch with <see cref="PersistHashIndex"/>.
    /// </summary>
    private void SetKnownHash(string hashKey, string hash, FileInfo? fileInfo, string? fileId = null, string? driveRelativePath = null, string? localFilePath = null)
    {
        lock (_hashLock)
        {
            _hashIndex[hashKey] = new HashCacheEntry
            {
                Hash = hash,
                LastWriteTimeUtcTicks = fileInfo != null ? fileInfo.LastWriteTimeUtc.Ticks : 0L,
                FileSize = fileInfo?.Length ?? 0L,
                FileId = fileId,
                DriveRelativePath = driveRelativePath,
                LocalFilePath = localFilePath
            };
        }
    }

    private void PersistHashIndex()
    {
        lock (_hashLock)
        {
            SaveHashIndex();
        }
    }

    private static string? TryReadFileText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveJsonFile<T>(string path, T value)
    {
        // Write-then-replace: a crash mid-write must not leave a truncated index, which would
        // load as empty and silently trigger a full re-upload.
        string tempPath = path + ".tmp";
        try
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllText(tempPath, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = false }));
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            DiagnosticLogger.LogCrash("DriveSyncService_SaveJsonFile", ex, $"No se pudo guardar {path}");
        }
    }

    private void LoadHashIndex()
    {
        lock (_hashLock)
        {
            var newIndex = new Dictionary<string, HashCacheEntry>(StringComparer.OrdinalIgnoreCase);
            var json = TryReadFileText(HashIndexFile);

            if (json != null)
            {
                try
                {
                    var doc = JsonSerializer.Deserialize<JsonElement>(json);

                    if (doc.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String)
                            {
                                newIndex[prop.Name] = new HashCacheEntry
                                {
                                    Hash = prop.Value.GetString() ?? string.Empty,
                                    LastWriteTimeUtcTicks = 0L,
                                    FileSize = 0L
                                };
                            }
                            else if (prop.Value.ValueKind == JsonValueKind.Object)
                            {
                                var entry = JsonSerializer.Deserialize<HashCacheEntry>(prop.Value.GetRawText());
                                if (entry != null)
                                    newIndex[prop.Name] = entry;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    DiagnosticLogger.LogCrash("DriveSyncService_LoadHashIndex", ex, "Índice de hashes corrupto; se reinicia vacío");
                    newIndex.Clear();
                }
            }

            _hashIndex = newIndex;
            MigrateLegacyHashesInPlace();
        }
    }

    /// <summary>
    /// Performs an in-place migration of legacy entries to BLAKE3 using the native Rust engine (with Rayon).
    /// Only updates files on disk whose timestamp and size match, preserving FileId and preventing full re-uploads.
    /// </summary>
    private void MigrateLegacyHashesInPlace()
    {
        if (!NativeSyncEngine.IsNativeAvailable)
            return;

        var candidates = new List<(string Key, string FilePath, HashCacheEntry Entry)>();
        foreach (var (key, entry) in _hashIndex)
        {
            if (string.IsNullOrEmpty(entry.Hash) || entry.LastWriteTimeUtcTicks == 0L || entry.FileSize <= 0)
                continue;

            string? localPath = entry.LocalFilePath;
            if (string.IsNullOrWhiteSpace(localPath))
            {
                var pipe = key.IndexOf('|');
                if (pipe >= 0 && pipe + 1 < key.Length) localPath = key[(pipe + 1)..];
            }

            if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
            {
                candidates.Add((key, localPath, entry));
            }
        }

        if (candidates.Count == 0) return;

        // Verify metadata still matches
        var pathsToHash = new List<string>();
        var matchingEntries = new List<(string Key, HashCacheEntry Entry)>();

        foreach (var item in candidates)
        {
            try
            {
                var fi = new FileInfo(item.FilePath);
                if (fi.Exists && fi.Length == item.Entry.FileSize && fi.LastWriteTimeUtc.Ticks == item.Entry.LastWriteTimeUtcTicks)
                {
                    pathsToHash.Add(item.FilePath);
                    matchingEntries.Add((item.Key, item.Entry));
                }
            }
            catch { }
        }

        if (pathsToHash.Count == 0) return;

        var batchRes = NativeSyncEngine.BatchHashFiles(pathsToHash);
        if (batchRes?.Results != null && batchRes.Results.Count > 0)
        {
            bool modified = false;
            for (int i = 0; i < batchRes.Results.Count && i < matchingEntries.Count; i++)
            {
                var resItem = batchRes.Results[i];
                var (key, entry) = matchingEntries[i];
                if (resItem.Success && !string.IsNullOrEmpty(resItem.Hash))
                {
                    if (!string.Equals(entry.Hash, resItem.Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Hash = resItem.Hash;
                        modified = true;
                    }
                }
            }

            if (modified)
            {
                SaveHashIndex();
            }
        }
    }

    private void SaveHashIndex()
    {
        SaveJsonFile(HashIndexFile, _hashIndex);
    }

    private void LoadSyncErrors()
    {
        lock (_errorLock)
        {
            var json = TryReadFileText(ErrorsFile);
            if (json == null) return;

            try
            {
                var list = JsonSerializer.Deserialize<List<SyncErrorItem>>(json);
                if (list != null)
                {
                    _lastSyncErrors.Clear();
                    _lastSyncErrors.AddRange(list);
                }
            }
            catch
            {
                _lastSyncErrors.Clear();
            }
        }
    }

    private void SaveSyncErrors()
    {
        SaveJsonFile(ErrorsFile, _lastSyncErrors);
    }

    private void LoadClaudeSyncErrors()
    {
        lock (_errorLock)
        {
            var json = TryReadFileText(ClaudeErrorsFile);
            if (json == null) return;

            try
            {
                var list = JsonSerializer.Deserialize<List<SyncErrorItem>>(json);
                if (list != null)
                {
                    _lastClaudeSyncErrors.Clear();
                    _lastClaudeSyncErrors.AddRange(list);
                }
            }
            catch
            {
                _lastClaudeSyncErrors.Clear();
            }
        }
    }

    private void SaveClaudeSyncErrors()
    {
        SaveJsonFile(ClaudeErrorsFile, _lastClaudeSyncErrors);
    }

    private static DriveSyncSettings LoadSettings()
    {
        return LocalSettingsHelper.LoadJson<DriveSyncSettings>(SettingsKey);
    }

    private void SaveSettings()
    {
        LocalSettingsHelper.SaveJson(SettingsKey, _settings);
    }

    private static string GetMimeType(string fileName)
    {
        string extension = Path.GetExtension(fileName).ToLowerInvariant();
        return extension switch
        {
            ".md" => "text/markdown",
            ".txt" or ".ps1" or ".sh" or ".py" or ".js" or ".mjs" or ".cjs" or ".ts" or ".tsx" or ".jsx" or ".css" or ".cmd" or ".bat" or ".yaml" or ".yml" or ".toml" => "text/plain",
            ".pdf" => "application/pdf",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".zip" => "application/zip",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".csv" => "text/csv",
            ".json" => "application/json",
            _ => "application/octet-stream",
        };
    }

    public void PurgeOrphanHashes()
    {
        lock (_hashLock)
        {
            var orphanKeys = new List<string>();
            foreach (var (key, _) in _hashIndex)
            {
                // Only work-file keys ("prefix|localPath") carry a local path. Claude context keys are
                // Drive-relative paths with no local counterpart, so File.Exists would always drop them.
                var pipeIndex = key.IndexOf('|');
                if (pipeIndex < 0)
                    continue;

                if (!File.Exists(key[(pipeIndex + 1)..]))
                {
                    orphanKeys.Add(key);
                }
            }

            foreach (var k in orphanKeys)
            {
                _hashIndex.Remove(k);
            }

            if (orphanKeys.Count > 0)
            {
                SaveHashIndex();
            }
        }
    }

    private async Task<IReadOnlyList<DriveOrphanItem>> DetectOrphansInternalAsync(
        Func<string, HashCacheEntry, (bool Match, string localPath, string driveRelativePath)> selector,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var orphans = new List<DriveOrphanItem>();
            Dictionary<string, HashCacheEntry> snapshot;
            lock (_hashLock)
            {
                snapshot = new Dictionary<string, HashCacheEntry>(_hashIndex, StringComparer.OrdinalIgnoreCase);
            }

            // Map existing active files by SHA-256 for instant rename/move detection
            var activeFileByHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, e) in snapshot)
            {
                if (!string.IsNullOrEmpty(e.Hash) && e.FileSize > 0)
                {
                    string? candidatePath = e.LocalFilePath;
                    if (string.IsNullOrWhiteSpace(candidatePath))
                    {
                        var pipe = k.IndexOf('|');
                        if (pipe >= 0 && pipe + 1 < k.Length) candidatePath = k[(pipe + 1)..];
                    }

                    if (!string.IsNullOrWhiteSpace(candidatePath) && File.Exists(candidatePath) && !activeFileByHash.ContainsKey(e.Hash))
                    {
                        activeFileByHash[e.Hash] = candidatePath;
                    }
                }
            }

            foreach (var (key, entry) in snapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (match, localPath, driveRelativePath) = selector(key, entry);
                if (!match || string.IsNullOrWhiteSpace(localPath))
                    continue;

                bool isSuperseded = !string.IsNullOrEmpty(entry.SupersededByKey) && snapshot.ContainsKey(entry.SupersededByKey);
                if (isSuperseded && File.Exists(localPath))
                {
                    // The local file still exists but is now synced under a newer Drive path.
                    orphans.Add(new DriveOrphanItem
                    {
                        HashKey = key,
                        LocalFilePath = localPath,
                        FileName = Path.GetFileName(localPath),
                        DriveRelativePath = driveRelativePath,
                        FileId = entry.FileId,
                        FileSize = entry.FileSize,
                        LastWriteTimeUtc = entry.LastWriteTimeUtcTicks > 0
                            ? new DateTime(entry.LastWriteTimeUtcTicks, DateTimeKind.Utc)
                            : null,
                        RenamedToPath = localPath,
                        IsSelected = true
                    });
                }
                else if (!File.Exists(localPath))
                {
                    string? renamedTo = null;
                    if (!string.IsNullOrEmpty(entry.Hash) && activeFileByHash.TryGetValue(entry.Hash, out var existingPath))
                    {
                        if (!string.Equals(existingPath, localPath, StringComparison.OrdinalIgnoreCase))
                        {
                            renamedTo = existingPath;
                        }
                    }

                    // Secondary check: look for candidate sibling in same directory
                    if (renamedTo == null && !string.IsNullOrEmpty(entry.Hash) && entry.FileSize > 0)
                    {
                        try
                        {
                            var dir = Path.GetDirectoryName(localPath);
                            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                            {
                                foreach (var sibling in Directory.GetFiles(dir))
                                {
                                    if (string.Equals(sibling, localPath, StringComparison.OrdinalIgnoreCase)) continue;
                                    var fi = new FileInfo(sibling);
                                    if (fi.Length == entry.FileSize && ComputeSha256(sibling).Equals(entry.Hash, StringComparison.OrdinalIgnoreCase))
                                    {
                                        renamedTo = sibling;
                                        break;
                                    }
                                }
                            }
                        }
                        catch { }
                    }

                    orphans.Add(new DriveOrphanItem
                    {
                        HashKey = key,
                        LocalFilePath = localPath,
                        FileName = Path.GetFileName(localPath),
                        DriveRelativePath = driveRelativePath,
                        FileId = entry.FileId,
                        FileSize = entry.FileSize,
                        LastWriteTimeUtc = entry.LastWriteTimeUtcTicks > 0
                            ? new DateTime(entry.LastWriteTimeUtcTicks, DateTimeKind.Utc)
                            : null,
                        RenamedToPath = renamedTo,
                        IsSelected = true
                    });
                }
            }

            return (IReadOnlyList<DriveOrphanItem>)orphans;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<DriveOrphanItem>> DetectOrphansAsync(CancellationToken cancellationToken = default)
    {
        var activeSources = _settings.Sources
            .Where(s => !string.IsNullOrWhiteSpace(s.LocalFolderPath))
            .ToList();
        var matchersBySource = activeSources.ToDictionary(
            s => s,
            s => GlobPatternMatcher.ForRoot(_settings.ExcludedPatterns, s.LocalFolderPath));

        return DetectOrphansInternalAsync((key, entry) =>
        {
            var pipeIndex = key.IndexOf('|');
            if (pipeIndex < 0) return (false, string.Empty, string.Empty);

            string prefix = key[..pipeIndex];
            string localPath = key[(pipeIndex + 1)..];

            var matchedSource = activeSources.FirstOrDefault(s =>
                string.Equals(s.EffectiveDestinationPrefix, prefix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.DestinationPrefix, prefix, StringComparison.OrdinalIgnoreCase));

            if (matchedSource == null) return (false, string.Empty, string.Empty);

            // A file the user now excludes is intentionally out of scope, not deleted: never suggest trashing it.
            if (IsInsideRoot(localPath, matchedSource.LocalFolderPath) &&
                matchersBySource[matchedSource].IsExcluded(ToScanRelativePath(matchedSource.LocalFolderPath, localPath), isDirectory: false))
            {
                return (false, string.Empty, string.Empty);
            }

            string fileName = Path.GetFileName(localPath);
            string driveRelativePath = !string.IsNullOrWhiteSpace(entry.DriveRelativePath)
                ? entry.DriveRelativePath
                : (localPath.StartsWith(matchedSource.LocalFolderPath, StringComparison.OrdinalIgnoreCase)
                    ? $"{prefix}/{Path.GetRelativePath(matchedSource.LocalFolderPath, localPath).Replace('\\', '/')}"
                    : $"{prefix}/{fileName}");

            return (true, localPath, driveRelativePath);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<DriveOrphanItem>> DetectClaudeOrphansAsync(CancellationToken cancellationToken = default)
    {
        string claudePrefix = string.IsNullOrWhiteSpace(_settings.ClaudeDestinationPrefix)
            ? "claude-md-unversioned"
            : _settings.ClaudeDestinationPrefix.Trim('/');
        var claudeExcludePatterns = GlobPatternMatcher.Parse(_settings.ExcludedPatterns);
        string claudeRoot = _settings.ClaudeTargetDirectory;

        return DetectOrphansInternalAsync((key, entry) =>
        {
            string? localPath = entry.LocalFilePath;
            if (string.IsNullOrWhiteSpace(localPath)) return (false, string.Empty, string.Empty);

            if (!claudeExcludePatterns.IsEmpty && !string.IsNullOrWhiteSpace(claudeRoot) &&
                ClaudeDiscoveryService.IsExcludedUnderRoot(claudeExcludePatterns, claudeRoot, localPath))
            {
                return (false, string.Empty, string.Empty);
            }

            bool isClaudeEntry = key.StartsWith(claudePrefix, StringComparison.OrdinalIgnoreCase) ||
                (entry.DriveRelativePath?.StartsWith(claudePrefix, StringComparison.OrdinalIgnoreCase) ?? false);

            if (!isClaudeEntry) return (false, string.Empty, string.Empty);

            string driveRelativePath = !string.IsNullOrWhiteSpace(entry.DriveRelativePath)
                ? entry.DriveRelativePath
                : key;

            return (true, localPath, driveRelativePath);
        }, cancellationToken);
    }

    public const int DefaultTrashChunkSize = 25;

    public async Task<TrashResultSummary> TrashOrphansAsync(
        IEnumerable<DriveOrphanItem> orphans,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var orphanList = orphans?.ToList() ?? new List<DriveOrphanItem>();
        if (orphanList.Count == 0)
        {
            return new TrashResultSummary
            {
                TotalRequested = 0,
                SuccessfullyTrashed = 0,
                NotFoundCount = 0,
                ErrorCount = 0
            };
        }

        if (!IsConfigured)
        {
            return new TrashResultSummary
            {
                TotalRequested = orphanList.Count,
                ErrorCount = orphanList.Count,
                ErrorMessages = new List<string> { "La URL del Web App de Google Apps Script no está configurada." }
            };
        }

        var summary = new TrashResultSummary
        {
            TotalRequested = orphanList.Count
        };

        await _uploadSemaphore.WaitAsync(cancellationToken);
        try
        {
            var keysToPurge = new List<string>();

            // Chunk in batches of DefaultTrashChunkSize to avoid Google Apps Script execution timeout (30s limit)
            var chunks = orphanList
                .Select((item, index) => new { item, index })
                .GroupBy(x => x.index / DefaultTrashChunkSize)
                .Select(g => g.Select(x => x.item).ToList())
                .ToList();

            foreach (var chunk in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await TrashOrphansChunkInternalAsync(chunk, summary, keysToPurge, cancellationToken);
            }

            if (keysToPurge.Count > 0)
            {
                lock (_hashLock)
                {
                    foreach (var k in keysToPurge)
                    {
                        _hashIndex.Remove(k);
                    }
                    SaveHashIndex();
                }
            }

            return summary;
        }
        finally
        {
            _uploadSemaphore.Release();
        }
    }

    private async Task TrashOrphansChunkInternalAsync(
        List<DriveOrphanItem> chunk,
        TrashResultSummary summary,
        List<string> keysToPurge,
        CancellationToken cancellationToken)
    {
        var fileEntries = chunk.Select(o => new
        {
            fileId = o.FileId,
            relativePath = o.DriveRelativePath,
            filename = !string.IsNullOrWhiteSpace(o.FileName)
                ? o.FileName
                : Path.GetFileName(o.DriveRelativePath ?? string.Empty)
        }).ToList();

        var payload = new Dictionary<string, object?>
        {
            ["action"] = "trash",
            ["files"] = fileEntries
        };

        if (!string.IsNullOrWhiteSpace(_settings.AuthToken))
        {
            payload["authToken"] = _settings.AuthToken.Trim();
        }

        string requestJson = JsonSerializer.Serialize(payload);
        var content = new StringContent(requestJson, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.PostAsync(_settings.WebAppUrl, content, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            summary.ErrorCount += chunk.Count;
            summary.ErrorMessages.Add($"Error de red al enviar solicitud de papelera: {ex.Message}");
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            summary.ErrorCount += chunk.Count;
            summary.ErrorMessages.Add($"El servidor respondió con código HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
            return;
        }

        var responseString = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(responseString);
        var root = doc.RootElement;

        string status = root.TryGetProperty("status", out var sProp) ? sProp.GetString() ?? "" : "";
        if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
        {
            string errorMsg = root.TryGetProperty("message", out var mProp) ? mProp.GetString() ?? "Error desconocido en el servidor." : "Error desconocido en el servidor.";
            summary.ErrorCount += chunk.Count;
            summary.ErrorMessages.Add(errorMsg);
            return;
        }

        // Validate that the server processed a 'trash' action rather than falling through to legacy upload
        string returnedAction = root.TryGetProperty("action", out var actProp) ? actProp.GetString() ?? "" : "";
        if (!string.Equals(returnedAction, "trash", StringComparison.OrdinalIgnoreCase))
        {
            summary.ErrorCount += chunk.Count;
            summary.ErrorMessages.Add(
                "El Web App de Google Apps Script es una versión desactualizada que no soporta la acción de papelera ('trash'). " +
                "Actualiza Code.gs en script.google.com con el script de docs/google-setup-guide.md " +
                "y despliega una 'Nueva versión' en Administrar implementaciones.");
            return;
        }

        if (root.TryGetProperty("results", out var resultsElement) && resultsElement.ValueKind == JsonValueKind.Array)
        {
            var orphanByRelativePath = new Dictionary<string, DriveOrphanItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var orphan in chunk)
            {
                if (!string.IsNullOrEmpty(orphan.DriveRelativePath))
                {
                    orphanByRelativePath[orphan.DriveRelativePath.TrimStart('/')] = orphan;
                }
            }

            int index = 0;
            foreach (var item in resultsElement.EnumerateArray())
            {
                string itemStatus = item.TryGetProperty("status", out var isProp) ? isProp.GetString() ?? "" : "";
                string relPath = item.TryGetProperty("relativePath", out var rpProp) ? rpProp.GetString() ?? "" : "";
                string cleanRelPath = relPath.TrimStart('/');

                DriveOrphanItem? matchingOrphan = null;
                if (!string.IsNullOrEmpty(cleanRelPath) && orphanByRelativePath.TryGetValue(cleanRelPath, out var found))
                {
                    matchingOrphan = found;
                }
                else if (index < chunk.Count)
                {
                    matchingOrphan = chunk[index];
                }

                if (string.Equals(itemStatus, "trashed", StringComparison.OrdinalIgnoreCase))
                {
                    summary.SuccessfullyTrashed++;
                    if (matchingOrphan != null)
                    {
                        keysToPurge.Add(matchingOrphan.HashKey);
                    }
                }
                else if (string.Equals(itemStatus, "already_trashed", StringComparison.OrdinalIgnoreCase))
                {
                    summary.AlreadyTrashedCount++;
                    if (matchingOrphan != null)
                    {
                        keysToPurge.Add(matchingOrphan.HashKey);
                    }
                }
                else if (string.Equals(itemStatus, "not_found", StringComparison.OrdinalIgnoreCase))
                {
                    summary.NotFoundCount++;
                    if (matchingOrphan != null)
                    {
                        keysToPurge.Add(matchingOrphan.HashKey);
                    }
                }
                else
                {
                    summary.ErrorCount++;
                    string err = item.TryGetProperty("message", out var errProp) ? errProp.GetString() ?? "Error al procesar archivo." : "Error al procesar archivo.";
                    summary.ErrorMessages.Add($"{relPath}: {err}");
                }

                index++;
            }
        }
    }

    public void DismissOrphans(IEnumerable<DriveOrphanItem> orphans)
    {
        if (orphans == null) return;
        lock (_hashLock)
        {
            bool changed = false;
            foreach (var orphan in orphans)
            {
                if (_hashIndex.Remove(orphan.HashKey))
                {
                    changed = true;
                }
            }
            if (changed)
            {
                SaveHashIndex();
            }
        }
    }

    public async Task<DuplicateScanResult> DetectDuplicatesAsync(
        SyncSource? onlySource = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var allScannedFiles = new List<LocalFileMetadata>();
            var unreadableDirectories = new List<string>();
            var seenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var scanFilters = CreateFilters();
            scanFilters.MaxFileSizeBytes = long.MaxValue;

            foreach (var source in EnumerateSources(onlySource))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var prefix = source.EffectiveDestinationPrefix;
                foreach (var file in ScanFolder(source.LocalFolderPath, scanFilters, unreadableDirectories))
                {
                    if (seenFilePaths.Add(file.FilePath))
                    {
                        file.RelativePath = CombineDestination(prefix, file.RelativePath);
                        file.HashKey = $"{prefix}|{file.FilePath}";
                        allScannedFiles.Add(file);
                    }
                }
            }

            return DetectDuplicatesInternal(allScannedFiles, cancellationToken);
        }, cancellationToken);
    }

    public async Task<DuplicateScanResult> DetectCandidateDuplicatesAsync(
        IEnumerable<ClaudeDiscoveryCandidate> candidates,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var candidateList = candidates?.ToList() ?? new List<ClaudeDiscoveryCandidate>();
            var allScannedFiles = new List<LocalFileMetadata>();
            var seenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var candidate in candidateList)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(candidate.FilePath) || !File.Exists(candidate.FilePath))
                    continue;

                if (seenFilePaths.Add(candidate.FilePath))
                {
                    allScannedFiles.Add(new LocalFileMetadata
                    {
                        FilePath = candidate.FilePath,
                        FileName = Path.GetFileName(candidate.FilePath),
                        RelativePath = candidate.RelativePath,
                        FileSize = candidate.FileSizeBytes,
                        HashKey = candidate.FilePath
                    });
                }
            }

            return DetectDuplicatesInternal(allScannedFiles, cancellationToken);
        }, cancellationToken);
    }

    private DuplicateScanResult DetectDuplicatesInternal(
        List<LocalFileMetadata> allScannedFiles,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var result = new DuplicateScanResult
        {
            TotalScannedFiles = allScannedFiles.Count
        };

        // Tier 1: Cluster by FileSize > 0. Filter to buckets with count >= 2. Discard unique sizes and zero-length files.
        var candidateBuckets = allScannedFiles
            .Where(f => f.FileSize > 0)
            .GroupBy(f => f.FileSize)
            .Where(g => g.Count() >= 2)
            .ToList();

        result.CandidateSizeBuckets = candidateBuckets.Count;

        if (candidateBuckets.Count == 0)
        {
            return result;
        }

        foreach (var bucket in candidateBuckets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var candidatesWithFullHash = new List<(LocalFileMetadata Meta, string FullHash, DateTime LastModified)>();
            var uncachedCandidates = new List<(LocalFileMetadata Meta, DateTime LastModified)>();

            // Tier 2: Check _hashIndex for size-colliding candidates via TryGetCachedHash.
            foreach (var file in bucket)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (TryGetCachedHash(file, out var cachedHash, out var cachedLastModified))
                {
                    candidatesWithFullHash.Add((file, cachedHash!, cachedLastModified));
                }
                else
                {
                    try
                    {
                        var fi = new FileInfo(file.FilePath);
                        if (!fi.Exists) continue;
                        uncachedCandidates.Add((file, fi.LastWriteTimeUtc));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        DiagnosticLogger.LogCrash("DriveSyncService_DetectDuplicates_Stat", ex, $"No se pudo leer metadatos de {file.FilePath}");
                        continue;
                    }
                }
            }

            // Tier 3A: For uncached files, compute 16 KB header SHA-256 (read up to 16,384 bytes).
            var uncachedWithHeaders = new List<(LocalFileMetadata Meta, string HeaderHash, int BytesRead, DateTime LastModified)>();

            foreach (var (file, lastModified) in uncachedCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var headerInfo = ComputeHeaderHash(file.FilePath, cancellationToken);
                if (headerInfo.HasValue)
                {
                    uncachedWithHeaders.Add((file, headerInfo.Value.HeaderHash, headerInfo.Value.BytesRead, lastModified));
                }
            }

            string? ResolveCandidateFullHash((LocalFileMetadata Meta, string HeaderHash, int BytesRead, DateTime LastModified) item)
            {
                return (item.BytesRead == item.Meta.FileSize || item.Meta.FileSize <= 16384)
                    ? item.HeaderHash
                    : SafeComputeFullSha256(item.Meta.FilePath, cancellationToken);
            }

            if (candidatesWithFullHash.Count > 0)
            {
                foreach (var item in uncachedWithHeaders)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? fullHash = ResolveCandidateFullHash(item);
                    if (!string.IsNullOrEmpty(fullHash))
                    {
                        candidatesWithFullHash.Add((item.Meta, fullHash, item.LastModified));
                    }
                }
            }
            else
            {
                // All candidates in this size bucket are uncached.
                // Tier 3A filtering: Cluster by HeaderHash. Discard clusters with count < 2.
                var headerClusters = uncachedWithHeaders
                    .GroupBy(u => u.HeaderHash, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() >= 2)
                    .ToList();

                // Tier 3B: For remaining candidates sharing identical size and 16 KB header, compute full SHA-256.
                foreach (var headerCluster in headerClusters)
                {
                    foreach (var item in headerCluster)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string? fullHash = ResolveCandidateFullHash(item);
                        if (!string.IsNullOrEmpty(fullHash))
                        {
                            candidatesWithFullHash.Add((item.Meta, fullHash, item.LastModified));
                        }
                    }
                }
            }

            // Group all candidates in this size bucket by identical full SHA-256
            var fullHashGroups = candidatesWithFullHash
                .GroupBy(c => c.FullHash, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() >= 2)
                .ToList();

            foreach (var hashGroup in fullHashGroups)
            {
                var first = hashGroup.First();
                var items = hashGroup
                    .Select(c => new DuplicateFileItem
                    {
                        FilePath = c.Meta.FilePath,
                        FileName = c.Meta.FileName,
                        RelativePath = c.Meta.RelativePath,
                        FileSize = c.Meta.FileSize,
                        LastModified = c.LastModified
                    })
                    .OrderBy(f => f.LastModified)
                    .ThenBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (items.Count >= 2)
                {
                    // Mark the first file as primary (protected from deletion), and pre-select redundant copies
                    items[0].IsPrimary = true;
                    items[0].IsSelected = false;

                    for (int i = 1; i < items.Count; i++)
                    {
                        items[i].IsPrimary = false;
                        items[i].IsSelected = true;
                    }

                    result.Groups.Add(new DuplicateFileGroup
                    {
                        Hash = hashGroup.Key,
                        FileSize = first.Meta.FileSize,
                        Files = items
                    });
                }
            }
        }

        return result;
    }

    public async Task<DuplicateCleanupResultSummary> DeleteDuplicateFilesAsync(
        IEnumerable<DuplicateFileItem> filesToPurge,
        bool trashFromDrive = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var summary = new DuplicateCleanupResultSummary();
        var filesList = filesToPurge?.Where(f => !f.IsPrimary).ToList() ?? new List<DuplicateFileItem>();

        if (filesList.Count == 0)
        {
            return summary;
        }

        // 1. If trashFromDrive is requested, identify matching index entries and soft-trash them in Google Drive
        if (trashFromDrive && IsConfigured)
        {
            var orphansToTrash = new List<DriveOrphanItem>();
            Dictionary<string, HashCacheEntry> snapshot;
            lock (_hashLock)
            {
                snapshot = new Dictionary<string, HashCacheEntry>(_hashIndex, StringComparer.OrdinalIgnoreCase);
            }

            foreach (var file in filesList)
            {
                cancellationToken.ThrowIfCancellationRequested();

                foreach (var (key, entry) in snapshot)
                {
                    bool match = false;
                    if (!string.IsNullOrWhiteSpace(entry.LocalFilePath) &&
                        string.Equals(entry.LocalFilePath, file.FilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        match = true;
                    }
                    else if (key.EndsWith("|" + file.FilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        match = true;
                    }

                    if (match)
                    {
                        orphansToTrash.Add(new DriveOrphanItem
                        {
                            HashKey = key,
                            LocalFilePath = file.FilePath,
                            FileName = file.FileName,
                            DriveRelativePath = entry.DriveRelativePath ?? key,
                            FileId = entry.FileId,
                            FileSize = entry.FileSize > 0 ? entry.FileSize : file.FileSize,
                            IsSelected = true
                        });
                    }
                }
            }

            if (orphansToTrash.Count > 0)
            {
                var trashResult = await TrashOrphansAsync(orphansToTrash, cancellationToken);
                summary.DriveFilesTrashed = trashResult.SuccessfullyTrashed + trashResult.AlreadyTrashedCount;
                if (trashResult.ErrorMessages.Count > 0)
                {
                    summary.ErrorMessages.AddRange(trashResult.ErrorMessages);
                }
            }
        }

        // 2. Safely send each selected file to the Windows Recycle Bin
        foreach (var file in filesList)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (WindowsRecycleBinHelper.SendToRecycleBin(file.FilePath, out var win32Error))
            {
                summary.LocalFilesRecycled++;
                summary.BytesFreed += file.FileSize;

                // Also purge any remaining local hash entry if not already purged
                lock (_hashLock)
                {
                    var keysToRemove = _hashIndex
                        .Where(kvp => (!string.IsNullOrWhiteSpace(kvp.Value.LocalFilePath) &&
                                       string.Equals(kvp.Value.LocalFilePath, file.FilePath, StringComparison.OrdinalIgnoreCase)) ||
                                      kvp.Key.EndsWith("|" + file.FilePath, StringComparison.OrdinalIgnoreCase))
                        .Select(kvp => kvp.Key)
                        .ToList();

                    if (keysToRemove.Count > 0)
                    {
                        foreach (var k in keysToRemove)
                        {
                            _hashIndex.Remove(k);
                        }
                        PersistHashIndex();
                    }
                }
            }
            else
            {
                summary.ErrorMessages.Add($"No se pudo mover a la papelera: {file.FileName} ({win32Error})");
            }
        }

        return summary;
    }

    private bool TryGetCachedHash(LocalFileMetadata file, out string? cachedHash, out DateTime lastModified)
    {
        cachedHash = null;
        lastModified = default;

        lock (_hashLock)
        {
            HashCacheEntry? entry = null;
            if (!_hashIndex.TryGetValue(file.HashKey, out entry))
            {
                _hashIndex.TryGetValue(file.FilePath, out entry);
            }

            if (entry == null || entry.LastWriteTimeUtcTicks == 0L || string.IsNullOrEmpty(entry.Hash))
                return false;

            try
            {
                var fi = new FileInfo(file.FilePath);
                if (!fi.Exists || fi.Length != entry.FileSize || file.FileSize != entry.FileSize)
                    return false;

                if (fi.LastWriteTimeUtc.Ticks != entry.LastWriteTimeUtcTicks)
                    return false;

                cachedHash = entry.Hash;
                lastModified = new DateTime(entry.LastWriteTimeUtcTicks, DateTimeKind.Utc);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private static (string HeaderHash, int BytesRead)? ComputeHeaderHash(string filePath, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return NativeSyncEngine.ComputeHeaderHash(filePath, 16384, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            DiagnosticLogger.LogCrash("DriveSyncService_ComputeHeaderHash", ex, $"No se pudo leer cabecera: {filePath}");
            return null;
        }
    }

    private string? SafeComputeFullSha256(string filePath, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ComputeSha256(filePath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            DiagnosticLogger.LogCrash("DriveSyncService_SafeComputeFullSha256", ex, $"No se pudo calcular hash SHA-256: {filePath}");
            return null;
        }
    }

    public void Dispose()
    {
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
        _uploadSemaphore.Dispose();
    }
}
