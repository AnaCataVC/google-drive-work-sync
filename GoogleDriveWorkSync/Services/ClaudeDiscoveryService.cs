using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GoogleDriveWorkSync.Helpers;
using GoogleDriveWorkSync.Models;
using GoogleDriveWorkSync.Services.Interfaces;

namespace GoogleDriveWorkSync.Services;

public class ClaudeDiscoveryService : IClaudeDiscoveryService
{
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", "bin", "obj", ".vs", ".idea",
        ".vscode", "vendor", "packages", "dist", "build", "target", "out",
        "artifacts", "releases", ".next", ".nuxt", ".venv", "venv", "env",
        "__pycache__", ".pytest_cache", ".terraform", ".angular",
        ".trash", "worktrees", ".worktrees"
    };

    private static readonly HashSet<string> SensitiveNameKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "secret", "credential", "password", "token", "private_key", "id_rsa", "id_ed25519"
    };

    private static readonly List<Regex> InfrastructureSecretPatterns = new()
    {
        new Regex(@"-----BEGIN\s+(?:RSA|OPENSSH|DSA|EC|PGP)?\s*PRIVATE KEY-----", RegexOptions.Compiled),
        new Regex(@"(?:A3T[A-Z0-9]|AKIA|AGPA|AIDA|AROA|AIPA|ANPA|ANVA|ASIA)[A-Z0-9]{16}", RegexOptions.Compiled),
        new Regex(@"ghp_[a-zA-Z0-9]{36,255}", RegexOptions.Compiled),
        new Regex(@"gho_[a-zA-Z0-9]{36,255}", RegexOptions.Compiled),
        new Regex(@"github_pat_[a-zA-Z0-9]{22}_[a-zA-Z0-9]{59}", RegexOptions.Compiled),
        new Regex(@"xox[baprs]-[0-9]{10,13}-[0-9]{10,13}[a-zA-Z0-9-]*", RegexOptions.Compiled),
        new Regex(@"sk-ant-[A-Za-z0-9\-_]{20,}", RegexOptions.Compiled),
        new Regex(@"sk-proj-[A-Za-z0-9\-_]{20,}", RegexOptions.Compiled),
        new Regex(@"AIza[0-9A-Za-z\-_]{35}", RegexOptions.Compiled)
    };

    private static readonly List<Regex> McpValueSecretPatterns = new()
    {
        new Regex(@"Bearer\s+[A-Za-z0-9\-_\.=]{16,}", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"://[^/\s:@]+:[^/\s@]+@", RegexOptions.Compiled)
    };

    private static readonly HashSet<string> HookScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ps1", ".sh", ".py", ".js", ".cmd", ".bat"
    };

    private static readonly HashSet<string> ModFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".json", ".md", ".txt",
        ".css", ".ps1", ".sh", ".py", ".cmd", ".bat", ".yaml", ".yml", ".toml"
    };

    private static readonly string[] SensitiveMcpKeyFragments =
    {
        "token", "key", "secret", "password", "auth", "header", "env"
    };

    // Category folders are user-authored trees: only dependency and VCS folders are noise there.
    // The broader workspace skip list would drop legitimate names such as skills/security or skills/build.
    private static readonly HashSet<string> CategoryWalkSkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", ".venv", "venv", "__pycache__", ".pytest_cache",
        ".trash", "worktrees", ".worktrees"
    };

    private const string StagedMcpSuffix = ".sanitized.json";
    private const string GlobalMcpStagedName = "mcp-config.sanitized.json";
    private const string HomeMcpStagedName = "mcp-global.sanitized.json";
    private const string DesktopMcpStagedName = "claude-desktop-mcp.sanitized.json";
    private const string ProjectMcpStagedPrefix = "project-mcp-";
    private const string StagingManifestName = "mcp-staging-sources.json";

    private readonly string _gitExecutable;
    private readonly string _homeDirectory;
    private readonly string? _stagingDirectory;
    private readonly IDriveSyncService _driveSyncService;

    public ClaudeDiscoveryService(IDriveSyncService driveSyncService, string gitExecutable = "git", string? homeDirectory = null, string? stagingDirectory = null)
    {
        _driveSyncService = driveSyncService;
        _gitExecutable = gitExecutable;
        _homeDirectory = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _stagingDirectory = stagingDirectory;
    }

    // Resolved on every discovery because the settings path can be redirected after construction.
    private string StagingDirectory => _stagingDirectory ?? Path.GetDirectoryName(LocalSettingsHelper.SettingsFilePath) ?? Path.GetTempPath();

    public string BuildDriveRelativePath(ClaudeDiscoveryCandidate candidate)
    {
        string destinationPrefix = _driveSyncService.Settings.ClaudeDestinationPrefix;
        string noRepoBucket = _driveSyncService.Settings.ClaudeNoRepoBucketName;
        string claudeConfigBucket = _driveSyncService.Settings.ClaudeConfigBucketName;

        string projectSegment;
        bool isGlobalMcpConfig = candidate.Category == ClaudeDiscoveryCategory.McpConfig &&
                                 string.IsNullOrEmpty(candidate.RepositoryRoot) &&
                                 !candidate.RelativePath.Contains('/') &&
                                 !candidate.RelativePath.StartsWith(".mcp", StringComparison.OrdinalIgnoreCase);
        bool isGlobalClaudeSource = isGlobalMcpConfig || IsUnderHomeClaude(candidate.FilePath);
        if (!string.IsNullOrEmpty(candidate.RepositoryRoot))
        {
            projectSegment = BuildRepositorySegment(candidate.RepositoryRoot);
        }
        else if (isGlobalClaudeSource && candidate.Category != ClaudeDiscoveryCategory.ProjectSetting)
        {
            projectSegment = string.IsNullOrWhiteSpace(claudeConfigBucket) ? "_claude-config" : claudeConfigBucket.Trim();
        }
        else
        {
            projectSegment = string.IsNullOrWhiteSpace(noRepoBucket) ? "_sin-repo" : noRepoBucket.Trim();
        }

        string relative = candidate.RelativePath.Replace('\\', '/');
        string prefix = string.IsNullOrWhiteSpace(destinationPrefix) ? "claude-md-unversioned" : destinationPrefix.Trim('/');
        return $"{prefix}/{projectSegment}/{relative}";
    }

    /// <summary>
    /// Names a repository by its location rather than its folder name, so two checkouts called
    /// the same (e.g. a fork and the upstream) never share a Drive folder or a hash-index key.
    /// Repositories under the home directory use their home-relative path; others use their full
    /// path without the drive colon.
    /// </summary>
    private string BuildRepositorySegment(string repositoryRoot)
    {
        var repoFull = Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var homeFull = Path.GetFullPath(_homeDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(repoFull, homeFull, StringComparison.OrdinalIgnoreCase))
            return "_home";

        var relative = Path.GetRelativePath(homeFull, repoFull);
        bool isUnderHome = !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
        var segment = isUnderHome ? relative : repoFull.Replace(":", string.Empty);
        return segment.Replace('\\', '/').Trim('/');
    }

    private bool IsUnderHomeClaude(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(_homeDirectory))
            return false;

        try
        {
            string homeClaudeRoot = Path.GetFullPath(Path.Combine(_homeDirectory, ".claude"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(filePath);
            return fullPath.StartsWith(homeClaudeRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private bool IsHomeAppDataDirectory(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || string.IsNullOrWhiteSpace(_homeDirectory))
            return false;

        try
        {
            string homeAppData = Path.GetFullPath(Path.Combine(_homeDirectory, "AppData"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullDir = Path.GetFullPath(dirPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(fullDir, homeAppData, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public async Task<ClaudeDiscoveryReport> DiscoverAsync(string rootPath, int maxDepth = 4, CancellationToken cancellationToken = default)
    {
        var report = new ClaudeDiscoveryReport();
        if (!Directory.Exists(rootPath))
            return report;

        var repoCandidateMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var directCandidates = new List<string>();
        var categoryByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var explicitRelativePath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var originalPathByCandidatePath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string stagingDir = StagingDirectory;
        var stagingManifest = LoadStagingManifest(stagingDir);

        var worktreeDirCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        var homeClaudeDir = Path.Combine(_homeDirectory, ".claude");
        var homeAlreadyCoveredByRoot = string.Equals(Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(_homeDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        if (!homeAlreadyCoveredByRoot && Directory.Exists(homeClaudeDir) && !IsInsideTrashOrGitWorktree(homeClaudeDir, worktreeDirCache))
        {
            CollectFromDotClaudeDir(homeClaudeDir, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude: true);
        }

        // Global MCP configs (sanitized)
        var homeClaudeJson = Path.Combine(_homeDirectory, ".claude.json");
        var sanitizedMcpConfigPath = Path.Combine(stagingDir, GlobalMcpStagedName);
        var globalMcpResult = IsInsideTrashOrGitWorktree(homeClaudeJson, worktreeDirCache)
            ? McpStagingResult.SourceUnreadable
            : StageAndTrack(homeClaudeJson, sanitizedMcpConfigPath, stagingManifest);
        if (globalMcpResult == McpStagingResult.NotApplicable)
        {
            RemoveStagedCopy(sanitizedMcpConfigPath, stagingManifest);
        }
        else if (IsStagedCopySyncable(globalMcpResult, sanitizedMcpConfigPath))
        {
            directCandidates.Add(sanitizedMcpConfigPath);
            categoryByPath[sanitizedMcpConfigPath] = ClaudeDiscoveryCategory.McpConfig;
            explicitRelativePath[sanitizedMcpConfigPath] = GlobalMcpStagedName;
        }

        var homeMcpJson = Path.Combine(_homeDirectory, ".mcp.json");
        var sanitizedHomeMcpPath = Path.Combine(stagingDir, HomeMcpStagedName);
        var homeMcpResult = IsInsideTrashOrGitWorktree(homeMcpJson, worktreeDirCache)
            ? McpStagingResult.SourceUnreadable
            : StageAndTrack(homeMcpJson, sanitizedHomeMcpPath, stagingManifest);
        if (homeMcpResult == McpStagingResult.NotApplicable)
        {
            RemoveStagedCopy(sanitizedHomeMcpPath, stagingManifest);
        }
        else if (IsStagedCopySyncable(homeMcpResult, sanitizedHomeMcpPath))
        {
            directCandidates.Add(sanitizedHomeMcpPath);
            categoryByPath[sanitizedHomeMcpPath] = ClaudeDiscoveryCategory.McpConfig;
            explicitRelativePath[sanitizedHomeMcpPath] = HomeMcpStagedName;
        }

        var sanitizedDesktopMcpPath = Path.Combine(stagingDir, DesktopMcpStagedName);
        bool desktopStaged = false;
        bool desktopUnreadable = false;
        foreach (var desktopConfigPath in GetClaudeDesktopConfigPaths(_homeDirectory))
        {
            if (IsInsideTrashOrGitWorktree(desktopConfigPath, worktreeDirCache)) continue;
            var desktopResult = StageAndTrack(desktopConfigPath, sanitizedDesktopMcpPath, stagingManifest);
            desktopUnreadable |= desktopResult == McpStagingResult.SourceUnreadable;
            if (desktopResult == McpStagingResult.Staged)
            {
                desktopStaged = true;
                directCandidates.Add(sanitizedDesktopMcpPath);
                categoryByPath[sanitizedDesktopMcpPath] = ClaudeDiscoveryCategory.McpConfig;
                explicitRelativePath[sanitizedDesktopMcpPath] = DesktopMcpStagedName;
                break;
            }
        }
        if (!desktopStaged)
        {
            if (desktopUnreadable && File.Exists(sanitizedDesktopMcpPath))
            {
                directCandidates.Add(sanitizedDesktopMcpPath);
                categoryByPath[sanitizedDesktopMcpPath] = ClaudeDiscoveryCategory.McpConfig;
                explicitRelativePath[sanitizedDesktopMcpPath] = DesktopMcpStagedName;
            }
            else if (!desktopUnreadable)
            {
                RemoveStagedCopy(sanitizedDesktopMcpPath, stagingManifest);
            }
        }

        var excludePatterns = GlobPatternMatcher.Parse(_driveSyncService.Settings?.ExcludedPatterns);

        var queue = new Queue<(string Path, int Depth)>();
        if (!IsInsideTrashOrGitWorktree(rootPath, worktreeDirCache))
        {
            queue.Enqueue((rootPath, 0));
        }

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentDir, depth) = queue.Dequeue();

            try
            {
                var claudeFile = Path.Combine(currentDir, "CLAUDE.md");
                var hasRootClaudeFile = File.Exists(claudeFile);
                if (hasRootClaudeFile && IsCandidateAllowed(claudeFile))
                {
                    directCandidates.Add(claudeFile);
                }

                var claudeLocalFile = Path.Combine(currentDir, "CLAUDE.local.md");
                var hasRootClaudeLocalFile = File.Exists(claudeLocalFile);
                if (hasRootClaudeLocalFile && IsCandidateAllowed(claudeLocalFile))
                {
                    directCandidates.Add(claudeLocalFile);
                }

                var dotClaudeDir = Path.Combine(currentDir, ".claude");
                var hasDotClaudeFile = File.Exists(Path.Combine(dotClaudeDir, "CLAUDE.md")) ||
                                       File.Exists(Path.Combine(dotClaudeDir, "CLAUDE.local.md"));

                if (hasRootClaudeFile || hasRootClaudeLocalFile || hasDotClaudeFile)
                {
                    var refDir = Path.Combine(currentDir, "references");
                    if (Directory.Exists(refDir))
                    {
                        foreach (var f in SafeEnumerateFiles(refDir, "*.md"))
                        {
                            if (IsCandidateAllowed(f)) directCandidates.Add(f);
                        }
                    }
                }

                var projectMcpJson = Path.Combine(currentDir, ".mcp.json");
                bool isHomeMcpDuplicate = string.Equals(
                    Path.GetFullPath(projectMcpJson),
                    Path.GetFullPath(homeMcpJson),
                    StringComparison.OrdinalIgnoreCase);
                if (!isHomeMcpDuplicate && File.Exists(projectMcpJson) && !IsInsideTrashOrGitWorktree(projectMcpJson, worktreeDirCache))
                {
                    string hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(projectMcpJson).ToUpperInvariant())))[..16].ToLowerInvariant();
                    string sanitizedProjectMcpPath = Path.Combine(stagingDir, $"{ProjectMcpStagedPrefix}{hashHex}{StagedMcpSuffix}");
                    var projectResult = StageAndTrack(projectMcpJson, sanitizedProjectMcpPath, stagingManifest);
                    if (projectResult == McpStagingResult.NotApplicable)
                    {
                        RemoveStagedCopy(sanitizedProjectMcpPath, stagingManifest);
                    }
                    else if (IsStagedCopySyncable(projectResult, sanitizedProjectMcpPath))
                    {
                        directCandidates.Add(sanitizedProjectMcpPath);
                        categoryByPath[sanitizedProjectMcpPath] = ClaudeDiscoveryCategory.McpConfig;
                        originalPathByCandidatePath[sanitizedProjectMcpPath] = projectMcpJson;
                    }
                }

                if (Directory.Exists(dotClaudeDir))
                {
                    bool isHome = string.Equals(Path.GetFullPath(dotClaudeDir).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(homeClaudeDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
                    CollectFromDotClaudeDir(dotClaudeDir, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude: isHome);
                }
            }
            catch { }

            if (depth >= maxDepth)
                continue;

            try
            {
                foreach (var sub in Directory.GetDirectories(currentDir))
                {
                    var dirInfo = new DirectoryInfo(sub);
                    // Skip reparse points (symlinks/junctions) so the scan cannot escape the configured root tree.
                    if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;

                    var name = dirInfo.Name;
                    // Skip directories whose name is in the blocklist.
                    if (IsDirectorySkipped(name))
                        continue;

                    // Skip the user's AppData tree (e.g. AppData\Local\Temp) even when rootPath is UserProfile.
                    if (IsHomeAppDataDirectory(sub))
                        continue;

                    // Nested repositories are walked so their untracked Claude files are backed up;
                    // tracked files are dropped later through `git ls-files`. A .git *file* marks a
                    // linked worktree or submodule, whose content belongs to another checkout.
                    if (File.Exists(Path.Combine(sub, ".git")))
                        continue;
                    if (excludePatterns.IsExcluded(Path.GetRelativePath(rootPath, sub), isDirectory: true))
                        continue;
                    queue.Enqueue((sub, depth + 1));
                }
            }
            catch { }
        }

        // Guard against any candidate residing inside .trash or a linked git worktree.
        directCandidates.RemoveAll(file =>
        {
            var effectivePath = originalPathByCandidatePath.TryGetValue(file, out var orig) ? orig : file;
            return IsInsideTrashOrGitWorktree(effectivePath, worktreeDirCache);
        });

        // Files collected outside the BFS (home .claude, .claude subtrees) are filtered here too.
        if (!excludePatterns.IsEmpty)
        {
            directCandidates.RemoveAll(file =>
            {
                var effectivePath = originalPathByCandidatePath.TryGetValue(file, out var orig) ? orig : file;
                return IsExcludedUnderRoot(excludePatterns, rootPath, effectivePath);
            });
        }

        RemoveStagedCopiesWithMissingSource(stagingManifest);
        directCandidates.RemoveAll(file => originalPathByCandidatePath.ContainsKey(file) && !File.Exists(file));
        SaveStagingManifest(stagingDir, stagingManifest);

        var settings = _driveSyncService.Settings;
        var repoRootCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in directCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var effectivePath = originalPathByCandidatePath.TryGetValue(file, out var orig) ? orig : file;
            var fileDir = Path.GetDirectoryName(effectivePath);
            if (string.IsNullOrEmpty(fileDir)) continue;

            string? repoRoot = FindRepositoryRoot(fileDir, repoRootCache);
            if (!string.IsNullOrEmpty(repoRoot))
            {
                if (!repoCandidateMap.TryGetValue(repoRoot, out var list))
                {
                    list = new List<string>();
                    repoCandidateMap[repoRoot] = list;
                }
                list.Add(file);
            }
            else
            {
                var fi = new FileInfo(file);
                string relPath;
                if (explicitRelativePath.TryGetValue(file, out var explicitRel))
                {
                    relPath = explicitRel;
                }
                else if (originalPathByCandidatePath.ContainsKey(file))
                {
                    relPath = Path.GetRelativePath(rootPath, effectivePath).Replace('\\', '/') + ".sanitized.json";
                }
                else
                {
                    relPath = Path.GetRelativePath(rootPath, file).Replace('\\', '/');
                }

                string category = categoryByPath.TryGetValue(file, out var cat) ? cat : ClaudeDiscoveryCategory.Context;
                bool isCategoryEnabled = settings?.IsClaudeCategoryEnabled(category) ?? true;
                bool isFileExcluded = settings?.IsClaudeFileExcluded(file) ?? false;

                var candidate = new ClaudeDiscoveryCandidate
                {
                    FilePath = file,
                    RelativePath = relPath,
                    RepositoryRoot = string.Empty,
                    Category = category,
                    IsTrackedByGit = false,
                    FileSizeBytes = fi.Exists ? fi.Length : 0,
                    LastModified = fi.Exists ? fi.LastWriteTime : DateTime.Now
                };

                // Classify with hash cache
                string drivePath = BuildDriveRelativePath(candidate);
                candidate.SyncStatus = _driveSyncService.EvaluateFileStatus(candidate.FilePath, drivePath);
                candidate.IsSelected = isCategoryEnabled && !isFileExcluded && candidate.SyncStatus != CandidateSyncStatus.UpToDate;

                report.Candidates.Add(candidate);
            }
        }

        report.RepositoriesScanned = repoCandidateMap.Count;
        report.TotalCandidatesCount = directCandidates.Distinct(StringComparer.OrdinalIgnoreCase).Count();

        foreach (var kvp in repoCandidateMap)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var repoRoot = kvp.Key;
            var files = kvp.Value;

            var relFiles = files.Select(f =>
            {
                var effectivePath = originalPathByCandidatePath.TryGetValue(f, out var orig) ? orig : f;
                return Path.GetRelativePath(repoRoot, effectivePath);
            }).ToList();
            var tracked = await GetTrackedFilesAsync(repoRoot, relFiles, cancellationToken);

            for (int i = 0; i < files.Count; i++)
            {
                var absPath = files[i];
                var relPath = relFiles[i];
                var isTracked = tracked.Contains(relPath.Replace('/', Path.DirectorySeparatorChar));
                if (isTracked) continue;

                var fi = new FileInfo(absPath);
                string candidateRelativePath = originalPathByCandidatePath.ContainsKey(absPath)
                    ? relPath.Replace('\\', '/') + ".sanitized.json"
                    : relPath;
                string category = categoryByPath.TryGetValue(absPath, out var candidateCategory) ? candidateCategory : ClaudeDiscoveryCategory.Context;
                bool isCategoryEnabled = settings?.IsClaudeCategoryEnabled(category) ?? true;
                bool isFileExcluded = settings?.IsClaudeFileExcluded(absPath) ?? false;

                var candidate = new ClaudeDiscoveryCandidate
                {
                    FilePath = absPath,
                    RelativePath = candidateRelativePath,
                    RepositoryRoot = repoRoot,
                    Category = category,
                    IsTrackedByGit = false,
                    FileSizeBytes = fi.Exists ? fi.Length : 0,
                    LastModified = fi.Exists ? fi.LastWriteTime : DateTime.Now
                };

                string drivePath = BuildDriveRelativePath(candidate);
                candidate.SyncStatus = _driveSyncService.EvaluateFileStatus(candidate.FilePath, drivePath);
                candidate.IsSelected = isCategoryEnabled && !isFileExcluded && candidate.SyncStatus != CandidateSyncStatus.UpToDate;

                report.Candidates.Add(candidate);
            }
        }

        report.UntrackedCandidatesCount = report.Candidates.Count;
        _driveSyncService.PersistPendingHashIndexChanges();
        return report;
    }

    /// <summary>
    /// Patterns are relative to the Claude target directory, so files outside it never match.
    /// </summary>
    public static bool IsExcludedUnderRoot(GlobPatternMatcher patterns, string rootPath, string filePath)
    {
        var relative = Path.GetRelativePath(rootPath, filePath);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return false;
        return patterns.IsExcluded(relative, isDirectory: false);
    }

    public static bool IsDirectorySkipped(string dirName)
    {
        if (SkippedDirectories.Contains(dirName))
            return true;

        if (dirName.StartsWith("_backup_", StringComparison.OrdinalIgnoreCase) ||
            dirName.StartsWith("backup_", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("memory", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("agent-memory", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("plans", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("security", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("cache", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("plugins", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="fullPath"/> is itself the root of a git repository
    /// (i.e. contains a <c>.git</c> directory OR a <c>.git</c> file, the latter being the
    /// case for git worktrees created via <c>git worktree add</c>).
    /// This is used during BFS traversal to prevent the scanner from descending into
    /// nested/sibling repositories and picking up versioned CLAUDE.md files.
    /// </summary>
    public static bool IsGitRepoRoot(string fullPath)
    {
        var gitEntry = Path.Combine(fullPath, ".git");
        // Standard repository: .git is a directory
        if (Directory.Exists(gitEntry))
            return true;
        // Linked worktree: .git is a plain text file starting with "gitdir:"
        if (File.Exists(gitEntry))
            return true;
        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="filePath"/> resides inside a <c>.trash</c>, <c>.worktrees</c>,
    /// or <c>worktrees</c> directory, or inside a linked git worktree (identified by a <c>.git</c> file
    /// in any ancestor directory).
    /// </summary>
    public static bool IsInsideTrashOrGitWorktree(string filePath)
        => IsInsideTrashOrGitWorktree(filePath, dirCache: null);

    private static bool IsInsideTrashOrGitWorktree(string filePath, Dictionary<string, bool>? dirCache)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        try
        {
            var fullPath = Path.GetFullPath(filePath);
            var segments = fullPath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var segment in segments)
            {
                if (segment.Equals(".trash", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals(".worktrees", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals("worktrees", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var dir = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
            var visited = dirCache != null ? new List<string>() : null;
            bool result = false;

            while (!string.IsNullOrEmpty(dir))
            {
                if (dirCache != null && dirCache.TryGetValue(dir, out bool cached))
                {
                    result = cached;
                    break;
                }

                visited?.Add(dir);
                if (File.Exists(Path.Combine(dir, ".git")))
                {
                    result = true;
                    break;
                }
                dir = Path.GetDirectoryName(dir);
            }

            if (dirCache != null && visited != null)
            {
                foreach (var v in visited)
                {
                    dirCache[v] = result;
                }
            }

            return result;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the nearest ancestor of <paramref name="directory"/> holding a <c>.git</c> entry, or null.
    /// Read from the filesystem rather than <c>git rev-parse</c> so a file's Drive path does not
    /// change between runs depending on whether git could answer.
    /// </summary>
    private static string? FindRepositoryRoot(string directory, Dictionary<string, string?> cache)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return null;

        try
        {
            var dir = Path.GetFullPath(directory);
            var visited = new List<string>();
            string? repoRoot = null;

            while (!string.IsNullOrEmpty(dir))
            {
                if (cache.TryGetValue(dir, out var cached))
                {
                    repoRoot = cached;
                    break;
                }

                visited.Add(dir);
                if (IsGitRepoRoot(dir))
                {
                    repoRoot = dir;
                    break;
                }
                dir = Path.GetDirectoryName(dir);
            }

            foreach (var v in visited)
            {
                cache[v] = repoRoot;
            }

            return repoRoot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static IEnumerable<string> GetClaudeDesktopConfigPaths(string homeDirectory)
    {
        if (string.IsNullOrWhiteSpace(homeDirectory))
            yield break;

        yield return Path.Combine(homeDirectory, "AppData", "Roaming", "Claude", "claude_desktop_config.json");

        var packagesDir = Path.Combine(homeDirectory, "AppData", "Local", "Packages");
        if (!Directory.Exists(packagesDir))
            yield break;

        string[] packageDirs;
        try
        {
            packageDirs = Directory.GetDirectories(packagesDir, "Claude_*");
        }
        catch
        {
            yield break;
        }

        foreach (var packageDir in packageDirs)
        {
            yield return Path.Combine(packageDir, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json");
        }
    }

    public static bool IsCandidateAllowed(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        if (!string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fileName = Path.GetFileName(filePath);
        foreach (var keyword in SensitiveNameKeywords)
        {
            if (fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (HasInfrastructureSecret(filePath))
            return false;

        return true;
    }

    public static bool IsHookScriptAllowed(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        if (!HookScriptExtensions.Contains(ext))
        {
            return false;
        }

        var fileName = Path.GetFileName(filePath);
        foreach (var keyword in SensitiveNameKeywords)
        {
            if (fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (HasInfrastructureSecret(filePath))
            return false;

        return true;
    }

    public static bool IsJsonConfigAllowed(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        if (!string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fileName = Path.GetFileName(filePath);
        foreach (var keyword in SensitiveNameKeywords)
        {
            if (fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (HasInfrastructureSecret(filePath))
            return false;

        return true;
    }

    public static bool IsModFileAllowed(string filePath)
    {
        var normalizedPath = filePath.Replace('\\', '/');
        if (normalizedPath.Contains("/.claude-plugin/types/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var ext = Path.GetExtension(filePath);
        if (!ModFileExtensions.Contains(ext))
        {
            return false;
        }

        var fileName = Path.GetFileName(filePath);
        foreach (var keyword in SensitiveNameKeywords)
        {
            if (fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (HasInfrastructureSecret(filePath))
            return false;

        return true;
    }

    public static bool HasInfrastructureSecret(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
                return false;

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var buffer = new char[65536];
            int read = reader.Read(buffer, 0, buffer.Length);
            if (read <= 0) return false;

            var content = new string(buffer, 0, read);
            return MatchesAnySecretPattern(content, InfrastructureSecretPatterns);
        }
        catch
        {
            return false;
        }
    }

    private static bool MatchesAnySecretPattern(string content, IEnumerable<Regex> patterns)
    {
        foreach (var pattern in patterns)
        {
            if (pattern.IsMatch(content))
                return true;
        }
        return false;
    }

    private static void CollectFromDotClaudeDir(
        string dotClaudeDir,
        List<string> directCandidates,
        Dictionary<string, string> categoryByPath,
        Dictionary<string, string> explicitRelativePath,
        bool isHomeClaude)
    {
        var dotClaudeFile = Path.Combine(dotClaudeDir, "CLAUDE.md");
        if (File.Exists(dotClaudeFile) && IsCandidateAllowed(dotClaudeFile))
        {
            directCandidates.Add(dotClaudeFile);
            if (isHomeClaude) explicitRelativePath[dotClaudeFile] = "CLAUDE.md";
        }

        var dotClaudeLocalFile = Path.Combine(dotClaudeDir, "CLAUDE.local.md");
        if (File.Exists(dotClaudeLocalFile) && IsCandidateAllowed(dotClaudeLocalFile))
        {
            directCandidates.Add(dotClaudeLocalFile);
            if (isHomeClaude) explicitRelativePath[dotClaudeLocalFile] = "CLAUDE.local.md";
        }

        var dotClaudeRefs = Path.Combine(dotClaudeDir, "references");
        if (Directory.Exists(dotClaudeRefs))
        {
            foreach (var f in SafeEnumerateFilesRecursive(dotClaudeRefs, 3, IsCategoryWalkDirectorySkipped))
            {
                if (!IsCandidateAllowed(f)) continue;
                directCandidates.Add(f);
                // Home references live outside the scan root when the root is not the home folder.
                if (isHomeClaude) explicitRelativePath[f] = Path.GetRelativePath(dotClaudeDir, f).Replace('\\', '/');
            }
        }

        CollectCategoryFiles(dotClaudeDir, "rules", 3, ClaudeDiscoveryCategory.Rule, IsCandidateAllowed, IsCategoryWalkDirectorySkipped, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude);
        CollectCategoryFiles(dotClaudeDir, "skills", 3, ClaudeDiscoveryCategory.Skill, IsCandidateAllowed, IsCategoryWalkDirectorySkipped, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude);
        CollectCategoryFiles(dotClaudeDir, "commands", 3, ClaudeDiscoveryCategory.Command, IsCandidateAllowed, IsCategoryWalkDirectorySkipped, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude);
        CollectCategoryFiles(dotClaudeDir, "agents", 1, ClaudeDiscoveryCategory.Agent, IsCandidateAllowed, IsCategoryWalkDirectorySkipped, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude);
        CollectCategoryFiles(dotClaudeDir, "output-styles", 2, ClaudeDiscoveryCategory.OutputStyle, IsCandidateAllowed, IsCategoryWalkDirectorySkipped, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude);
        CollectCategoryFiles(dotClaudeDir, "scheduled-tasks", 3, ClaudeDiscoveryCategory.ScheduledTask, IsCandidateAllowed, IsCategoryWalkDirectorySkipped, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude);
        CollectCategoryFiles(dotClaudeDir, "hooks", 1, ClaudeDiscoveryCategory.Hook, IsHookScriptAllowed, IsCategoryWalkDirectorySkipped, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude);
        CollectCategoryFiles(dotClaudeDir, "mods", 4, ClaudeDiscoveryCategory.Mod, IsModFileAllowed, IsDirectorySkipped, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude);
        CollectCategoryFiles(dotClaudeDir, "agent-memory", 3, ClaudeDiscoveryCategory.Memory, IsCandidateAllowed, IsCategoryWalkDirectorySkipped, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude);

        if (isHomeClaude)
        {
            CollectHomeProjectMemories(dotClaudeDir, directCandidates, categoryByPath, explicitRelativePath);
            CollectCategoryFiles(dotClaudeDir, "plans", 2, ClaudeDiscoveryCategory.Plan, IsCandidateAllowed, IsCategoryWalkDirectorySkipped, directCandidates, categoryByPath, explicitRelativePath, isHomeClaude);
            CollectPluginManifest(dotClaudeDir, "installed_plugins.json", directCandidates, categoryByPath, explicitRelativePath);
            CollectPluginManifest(dotClaudeDir, "known_marketplaces.json", directCandidates, categoryByPath, explicitRelativePath);

            CollectSingleFile(dotClaudeDir, "settings.json", ClaudeDiscoveryCategory.GlobalSetting, IsJsonConfigAllowed, directCandidates, categoryByPath, explicitRelativePath, setExplicitRelativePath: true);
            CollectSingleFile(dotClaudeDir, "settings.local.json", ClaudeDiscoveryCategory.GlobalSetting, IsJsonConfigAllowed, directCandidates, categoryByPath, explicitRelativePath, setExplicitRelativePath: true);
            CollectSingleFile(dotClaudeDir, "keybindings.json", ClaudeDiscoveryCategory.Keybinding, IsJsonConfigAllowed, directCandidates, categoryByPath, explicitRelativePath, setExplicitRelativePath: true);
        }
        else
        {
            CollectSingleFile(dotClaudeDir, "settings.json", ClaudeDiscoveryCategory.ProjectSetting, IsJsonConfigAllowed, directCandidates, categoryByPath, explicitRelativePath, setExplicitRelativePath: false);
            CollectSingleFile(dotClaudeDir, "settings.local.json", ClaudeDiscoveryCategory.ProjectSetting, IsJsonConfigAllowed, directCandidates, categoryByPath, explicitRelativePath, setExplicitRelativePath: false);
        }
    }

    private static void CollectHomeProjectMemories(
        string dotClaudeDir,
        List<string> directCandidates,
        Dictionary<string, string> categoryByPath,
        Dictionary<string, string> explicitRelativePath)
    {
        var projectsDir = Path.Combine(dotClaudeDir, "projects");
        if (!Directory.Exists(projectsDir))
            return;

        try
        {
            foreach (var projectDir in Directory.GetDirectories(projectsDir))
            {
                var dirInfo = new DirectoryInfo(projectDir);
                if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;

                var slug = dirInfo.Name;
                if (slug.Contains("--claude-worktrees-", StringComparison.OrdinalIgnoreCase) ||
                    slug.Contains("-.worktrees-", StringComparison.OrdinalIgnoreCase) ||
                    slug.Contains(".trash", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var memoryDir = Path.Combine(projectDir, "memory");
                if (!Directory.Exists(memoryDir))
                    continue;

                var memoryDirInfo = new DirectoryInfo(memoryDir);
                if (memoryDirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;

                foreach (var f in SafeEnumerateFilesRecursive(memoryDir, 2, IsCategoryWalkDirectorySkipped))
                {
                    if (!IsCandidateAllowed(f)) continue;

                    directCandidates.Add(f);
                    categoryByPath[f] = ClaudeDiscoveryCategory.Memory;
                    explicitRelativePath[f] = Path.GetRelativePath(dotClaudeDir, f).Replace('\\', '/');
                }
            }
        }
        catch { }
    }

    private static void CollectPluginManifest(
        string dotClaudeDir,
        string fileName,
        List<string> directCandidates,
        Dictionary<string, string> categoryByPath,
        Dictionary<string, string> explicitRelativePath)
    {
        var filePath = Path.Combine(dotClaudeDir, "plugins", fileName);
        if (!File.Exists(filePath) || !IsJsonConfigAllowed(filePath)) return;

        directCandidates.Add(filePath);
        categoryByPath[filePath] = ClaudeDiscoveryCategory.PluginManifest;
        explicitRelativePath[filePath] = $"plugins/{fileName}";
    }

    private enum McpStagingResult
    {
        Staged,
        NotApplicable,
        SourceUnreadable
    }

    public static bool ExtractSanitizedMcpConfig(string claudeJsonPath, string outputPath)
        => StageSanitizedMcpConfig(claudeJsonPath, outputPath) == McpStagingResult.Staged;

    private static McpStagingResult StageSanitizedMcpConfig(string claudeJsonPath, string outputPath)
    {
        if (!File.Exists(claudeJsonPath)) return McpStagingResult.NotApplicable;

        string json;
        try
        {
            using var stream = new FileStream(claudeJsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;

            var sanitized = new JsonObject();

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("mcpServers", out var globalServers) && globalServers.ValueKind == JsonValueKind.Object)
            {
                sanitized["mcpServers"] = SanitizeMcpJsonNode(JsonNode.Parse(globalServers.GetRawText()));
            }

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("projects", out var projects) && projects.ValueKind == JsonValueKind.Object)
            {
                var perProjectServers = new JsonObject();
                foreach (var project in projects.EnumerateObject())
                {
                    if (project.Value.ValueKind == JsonValueKind.Object &&
                        project.Value.TryGetProperty("mcpServers", out var projServers) &&
                        projServers.ValueKind == JsonValueKind.Object &&
                        projServers.EnumerateObject().Any())
                    {
                        perProjectServers[project.Name] = SanitizeMcpJsonNode(JsonNode.Parse(projServers.GetRawText()));
                    }
                }

                if (perProjectServers.Count > 0)
                {
                    sanitized["projectMcpServers"] = perProjectServers;
                }
            }

            if (sanitized.Count == 0) return McpStagingResult.NotApplicable;

            json = sanitized.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception ex)
        {
            // Malformed content (truncated mid-write, duplicate keys) must not abort discovery.
            DiagnosticLogger.LogCrash("ClaudeDiscoveryService_StageSanitizedMcpConfig", ex, $"No se pudo leer la configuración MCP: {claudeJsonPath}");
            return McpStagingResult.SourceUnreadable;
        }

        if (MatchesAnySecretPattern(json, InfrastructureSecretPatterns) || MatchesAnySecretPattern(json, McpValueSecretPatterns))
        {
            return McpStagingResult.NotApplicable;
        }

        try
        {
            // Rewriting identical content would bump the timestamp and force a re-hash on every scan.
            if (File.Exists(outputPath) && string.Equals(File.ReadAllText(outputPath), json, StringComparison.Ordinal))
            {
                return McpStagingResult.Staged;
            }

            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tempPath = $"{outputPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, outputPath, overwrite: true);
            return McpStagingResult.Staged;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return McpStagingResult.SourceUnreadable;
        }
    }

    /// <summary>
    /// Stages one MCP config and records which source produced it in the staging manifest.
    /// </summary>
    private static McpStagingResult StageAndTrack(string sourcePath, string stagedPath, Dictionary<string, string> manifest)
    {
        var result = StageSanitizedMcpConfig(sourcePath, stagedPath);
        if (result == McpStagingResult.Staged)
        {
            manifest[Path.GetFullPath(stagedPath)] = Path.GetFullPath(sourcePath);
        }
        return result;
    }

    /// <summary>
    /// Claude rewrites these configs while running, so an unreadable source keeps syncing the previous
    /// staged copy instead of looking like a deleted config.
    /// </summary>
    private static bool IsStagedCopySyncable(McpStagingResult result, string stagedPath)
        => result == McpStagingResult.Staged ||
           (result == McpStagingResult.SourceUnreadable && File.Exists(stagedPath));

    /// <summary>
    /// Deletes a staged copy whose source no longer yields one. While a staged copy exists, orphan
    /// detection treats its Drive copy as live, so a removed config would otherwise stay on Drive forever.
    /// </summary>
    private static void RemoveStagedCopy(string stagedPath, Dictionary<string, string> manifest)
    {
        manifest.Remove(Path.GetFullPath(stagedPath));
        try
        {
            if (File.Exists(stagedPath)) File.Delete(stagedPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLogger.LogCrash("ClaudeDiscoveryService_RemoveStagedCopy", ex, $"No se pudo eliminar la copia MCP obsoleta: {stagedPath}");
        }
    }

    /// <summary>
    /// Removes staged project copies whose source file is gone. Decided by the source's existence,
    /// never by whether this walk reached it: a narrower root, a lower depth, an exclusion or a
    /// skipped directory must not turn a live config into an orphan.
    /// </summary>
    private static void RemoveStagedCopiesWithMissingSource(Dictionary<string, string> manifest)
    {
        foreach (var (stagedPath, sourcePath) in manifest.ToList())
        {
            if (!File.Exists(sourcePath))
            {
                RemoveStagedCopy(stagedPath, manifest);
            }
        }
    }

    private static Dictionary<string, string> LoadStagingManifest(string stagingDir)
    {
        var path = Path.Combine(stagingDir, StagingManifestName);
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                if (loaded != null) return new Dictionary<string, string>(loaded, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            DiagnosticLogger.LogCrash("ClaudeDiscoveryService_LoadStagingManifest", ex, $"No se pudo leer el manifiesto de staging: {path}");
        }
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveStagingManifest(string stagingDir, Dictionary<string, string> manifest)
    {
        var path = Path.Combine(stagingDir, StagingManifestName);
        try
        {
            Directory.CreateDirectory(stagingDir);
            string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLogger.LogCrash("ClaudeDiscoveryService_SaveStagingManifest", ex, $"No se pudo guardar el manifiesto de staging: {path}");
        }
    }

    private static JsonNode? SanitizeMcpJsonNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var resultObj = new JsonObject();
                foreach (var property in obj)
                {
                    if (IsSensitiveMcpKey(property.Key))
                    {
                        resultObj[property.Key] = "[REDACTED]";
                    }
                    else
                    {
                        resultObj[property.Key] = SanitizeMcpJsonNode(property.Value?.DeepClone());
                    }
                }
                return resultObj;

            case JsonArray array:
                var resultArray = new JsonArray();
                foreach (var item in array)
                {
                    resultArray.Add(SanitizeMcpJsonNode(item?.DeepClone()));
                }
                return resultArray;

            default:
                if (node is JsonValue value && value.TryGetValue(out string? stringValue) && stringValue != null &&
                    (MatchesAnySecretPattern(stringValue, InfrastructureSecretPatterns) || MatchesAnySecretPattern(stringValue, McpValueSecretPatterns)))
                {
                    return "[REDACTED]";
                }
                return node?.DeepClone();
        }
    }

    private static bool IsSensitiveMcpKey(string key)
    {
        foreach (var fragment in SensitiveMcpKeyFragments)
        {
            if (key.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static void CollectSingleFile(
        string dotClaudeDir,
        string fileName,
        string category,
        Func<string, bool> isAllowed,
        List<string> directCandidates,
        Dictionary<string, string> categoryByPath,
        Dictionary<string, string> explicitRelativePath,
        bool setExplicitRelativePath)
    {
        var filePath = Path.Combine(dotClaudeDir, fileName);
        if (!File.Exists(filePath) || !isAllowed(filePath)) return;

        directCandidates.Add(filePath);
        categoryByPath[filePath] = category;
        if (setExplicitRelativePath)
        {
            explicitRelativePath[filePath] = fileName;
        }
    }

    private static void CollectCategoryFiles(
        string dotClaudeDir,
        string subfolderName,
        int maxDepth,
        string category,
        Func<string, bool> isAllowed,
        Func<string, bool> isDirectorySkipped,
        List<string> directCandidates,
        Dictionary<string, string> categoryByPath,
        Dictionary<string, string> explicitRelativePath,
        bool isHomeClaude)
    {
        var folder = Path.Combine(dotClaudeDir, subfolderName);
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var f in SafeEnumerateFilesRecursive(folder, maxDepth, isDirectorySkipped))
        {
            if (!isAllowed(f)) continue;

            directCandidates.Add(f);
            categoryByPath[f] = category;
            // Project .claude folders keep their path under the scan root: a .claude-relative path
            // would map every project's skills/foo/SKILL.md to the same Drive file.
            if (isHomeClaude) explicitRelativePath[f] = Path.GetRelativePath(dotClaudeDir, f).Replace('\\', '/');
        }
    }

    private static bool IsCategoryWalkDirectorySkipped(string dirName)
        => CategoryWalkSkippedDirectories.Contains(dirName);

    private static IEnumerable<string> SafeEnumerateFiles(string dirPath, string searchPattern)
    {
        try
        {
            return Directory.GetFiles(dirPath, searchPattern, SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return Enumerable.Empty<string>();
        }
    }

    private static IEnumerable<string> SafeEnumerateFilesRecursive(string rootDir, int maxDepth, Func<string, bool> isDirectorySkipped)
    {
        var results = new List<string>();
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((rootDir, 0));

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            try
            {
                foreach (var file in Directory.GetFiles(current))
                {
                    results.Add(file);
                }
            }
            catch { }

            if (depth >= maxDepth) continue;

            try
            {
                foreach (var sub in Directory.GetDirectories(current))
                {
                    var dirInfo = new DirectoryInfo(sub);
                    if (!dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                        !isDirectorySkipped(dirInfo.Name))
                    {
                        queue.Enqueue((sub, depth + 1));
                    }
                }
            }
            catch { }
        }

        return results;
    }

    public async Task<HashSet<string>> GetTrackedFilesAsync(
        string repoRoot,
        IEnumerable<string> relativeFilePaths,
        CancellationToken cancellationToken)
    {
        var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileList = relativeFilePaths.ToList();
        if (fileList.Count == 0) return tracked;

        const int batchSize = 50;
        for (int i = 0; i < fileList.Count; i += batchSize)
        {
            var batch = fileList.Skip(i).Take(batchSize).ToList();
            var startInfo = new ProcessStartInfo
            {
                FileName = _gitExecutable,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            // Without quotePath=false git prints non-ASCII paths as octal escapes, which never
            // match the requested path and make tracked files look untracked.
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("core.quotePath=false");
            startInfo.ArgumentList.Add("-C");
            startInfo.ArgumentList.Add(repoRoot);
            startInfo.ArgumentList.Add("ls-files");
            startInfo.ArgumentList.Add("--");
            foreach (var relPath in batch)
            {
                startInfo.ArgumentList.Add(relPath.Replace('\\', '/'));
            }

            try
            {
                using var process = Process.Start(startInfo);
                if (process == null) continue;

                var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
                var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
                await process.WaitForExitAsync(cancellationToken);
                var stdout = await stdoutTask;
                var stderr = await stderrTask;

                // Fail-open on purpose: when git cannot answer, files are treated as untracked and
                // get backed up, since an extra upload is cheaper than silently skipping a file.
                if (process.ExitCode != 0)
                {
                    DiagnosticLogger.LogCrash("ClaudeDiscoveryService_GetTrackedFiles", null,
                        $"git ls-files falló en {repoRoot} (exit {process.ExitCode}): {stderr.Trim()}");
                }
                else if (!string.IsNullOrWhiteSpace(stdout))
                {
                    using var reader = new StringReader(stdout);
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            var normalized = line.Trim().Replace('/', Path.DirectorySeparatorChar);
                            tracked.Add(normalized);
                        }
                    }
                }
            }
            catch { }
        }

        return tracked;
    }
}
