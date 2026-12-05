using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace GoogleDriveWorkSync.Models;

/// <summary>
/// One local folder to synchronize and the name of the Drive subfolder it lands in.
/// </summary>
public class SyncSource
{
    public string LocalFolderPath { get; set; } = string.Empty;

    /// <summary>Name of the destination subfolder in Drive.</summary>
    public string DestinationPrefix { get; set; } = string.Empty;

    /// <summary>
    /// Destination actually used when syncing.
    /// </summary>
    [JsonIgnore]
    public string EffectiveDestinationPrefix =>
        string.IsNullOrWhiteSpace(DestinationPrefix)
            ? (string.IsNullOrWhiteSpace(LocalFolderPath) ? "Work" : new DirectoryInfo(LocalFolderPath.TrimEnd('\\', '/')).Name)
            : DestinationPrefix.Replace('\\', '/').Trim('/');
}

/// <summary>
/// Settings for Google Drive synchronization across work folders and Claude context.
/// </summary>
public class DriveSyncSettings
{
    public string WebAppUrl { get; set; } = string.Empty;

    /// <summary>
    /// Drive folder the Web App writes into (user-facing clickable link).
    /// </summary>
    public string DriveFolderUrl { get; set; } = string.Empty;

    /// <summary>
    /// Optional shared secret authentication token for Google Apps Script Web App.
    /// </summary>
    public string AuthToken { get; set; } = string.Empty;

    public string IncludedExtensions { get; set; } = string.Empty;
    public string ExcludedExtensions { get; set; } = ".tmp, .log, .exe, .bak, .zip";
    public string ExcludedFolders { get; set; } = "node_modules, .git, bin, obj, .vs, temp";

    /// <summary>
    /// gitignore-style exclusion patterns, one per line (commas also separate). Merged with the
    /// optional <c>.syncignore</c> file at each work-source root.
    /// </summary>
    public string ExcludedPatterns { get; set; } = string.Empty;
    public long MaxFileSizeMb { get; set; } = 20;
    public bool OnlyModifiedOrNew { get; set; } = true;
    public bool IsEnabled { get; set; } = true;
    public DateTime? LastSyncTime { get; set; }
    public string LastSyncStatus { get; set; } = "Nunca sincronizado";

    /// <summary>Every folder to synchronize for Work Files.</summary>
    public List<SyncSource> Sources { get; set; } = new();

    /// <summary>Drive destination prefix for Claude AI Context.</summary>
    public string ClaudeDestinationPrefix { get; set; } = "claude-md-unversioned";

    /// <summary>Bucket for Claude files with no owning Git repository.</summary>
    public string ClaudeNoRepoBucketName { get; set; } = "_sin-repo";

    /// <summary>Bucket for Claude global configuration (skills, hooks, agents with no repo).</summary>
    public string ClaudeConfigBucketName { get; set; } = "_claude-config";

    /// <summary>Root directory scanned for Claude AI context files.</summary>
    public string ClaudeTargetDirectory { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Maximum directory traversal depth for Claude AI context discovery.</summary>
    public int ClaudeMaxDepth { get; set; } = 4;

    /// <summary>Timestamp of last successful Claude context sync.</summary>
    public DateTime? LastClaudeSyncAt { get; set; }

    /// <summary>Count of files uploaded in last Claude context sync.</summary>
    public int LastClaudeSyncCount { get; set; }

    /// <summary>Categories excluded by user preference from Claude AI context sync.</summary>
    public List<string> ClaudeDisabledCategories { get; set; } = new();

    /// <summary>Returns true when the given Claude discovery category is enabled for synchronization.</summary>
    public bool IsClaudeCategoryEnabled(string category)
        => ClaudeDisabledCategories == null || !ClaudeDisabledCategories.Contains(category, StringComparer.OrdinalIgnoreCase);

    /// <summary>Local paths of Claude files the user unchecked; scheduled syncs keep them deselected.</summary>
    public List<string> ClaudeExcludedFiles { get; set; } = new();

    /// <summary>Returns true when the user excluded the given Claude file from synchronization.</summary>
    public bool IsClaudeFileExcluded(string filePath)
        => ClaudeExcludedFiles != null && ClaudeExcludedFiles.Contains(filePath, StringComparer.OrdinalIgnoreCase);
}
