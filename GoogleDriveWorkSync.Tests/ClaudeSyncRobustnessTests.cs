using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GoogleDriveWorkSync.Models;
using GoogleDriveWorkSync.Services;
using GoogleDriveWorkSync.Services.Interfaces;
using GoogleDriveWorkSync.ViewModels;
using Moq;
using Xunit;

namespace GoogleDriveWorkSync.Tests;

internal static class GitTestHelper
{
    public static void Run(string workingDirectory, params string[] args)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(workingDirectory);
        foreach (var arg in args) startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo)!;
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr.Result}");
    }
}

/// <summary>
/// Drive layout, staging and selection rules of Claude discovery, against a fake home and staging dir.
/// </summary>
public class ClaudeDiscoveryRobustnessTests : IDisposable
{
    private const string ValidMcpConfig = "{\"mcpServers\":{\"docs\":{\"command\":\"node\",\"args\":[\"server.js\"]}}}";

    private readonly string _rootDir;
    private readonly string _homeDir;
    private readonly string _stagingDir;
    private readonly DriveSyncSettings _settings = new();
    private readonly Mock<IDriveSyncService> _driveSyncMock = new();

    public ClaudeDiscoveryRobustnessTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "ClaudeRobustRoot_" + Guid.NewGuid().ToString("N"));
        _homeDir = Path.Combine(Path.GetTempPath(), "ClaudeRobustHome_" + Guid.NewGuid().ToString("N"));
        _stagingDir = Path.Combine(Path.GetTempPath(), "ClaudeRobustStaging_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_rootDir);
        Directory.CreateDirectory(_homeDir);
        Directory.CreateDirectory(_stagingDir);

        _driveSyncMock.Setup(d => d.Settings).Returns(_settings);
        _driveSyncMock.Setup(d => d.EvaluateFileStatus(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(CandidateSyncStatus.New);
    }

    private ClaudeDiscoveryService CreateService() => new(_driveSyncMock.Object, "git", _homeDir, _stagingDir);

    public void Dispose()
    {
        foreach (var dir in new[] { _rootDir, _homeDir, _stagingDir })
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task DiscoverAsync_SameSkillInTwoProjects_MapsToDistinctDrivePaths()
    {
        foreach (var project in new[] { "alpha", "beta" })
        {
            string skillDir = Path.Combine(_rootDir, project, ".claude", "skills", "shared");
            Directory.CreateDirectory(skillDir);
            File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), $"# {project}");
        }

        var service = CreateService();
        var report = await service.DiscoverAsync(_rootDir, maxDepth: 3);

        var drivePaths = report.Candidates
            .Where(c => c.Category == ClaudeDiscoveryCategory.Skill)
            .Select(service.BuildDriveRelativePath)
            .ToList();

        Assert.Equal(2, drivePaths.Count);
        Assert.Equal(2, drivePaths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("claude-md-unversioned/_sin-repo/alpha/.claude/skills/shared/SKILL.md", drivePaths);
    }

    [Fact]
    public async Task DiscoverAsync_HomeClaudeMdAndRootClaudeMd_MapToDistinctDrivePaths()
    {
        File.WriteAllText(Path.Combine(_homeDir, "CLAUDE.md"), "# Home root notes");
        Directory.CreateDirectory(Path.Combine(_homeDir, ".claude"));
        File.WriteAllText(Path.Combine(_homeDir, ".claude", "CLAUDE.md"), "# Global instructions");

        var service = CreateService();
        var report = await service.DiscoverAsync(_homeDir, maxDepth: 2);

        var rootFile = Assert.Single(report.Candidates, c => c.FilePath.Equals(Path.Combine(_homeDir, "CLAUDE.md"), StringComparison.OrdinalIgnoreCase));
        var globalFile = Assert.Single(report.Candidates, c => c.FilePath.Equals(Path.Combine(_homeDir, ".claude", "CLAUDE.md"), StringComparison.OrdinalIgnoreCase));

        Assert.Equal("claude-md-unversioned/_sin-repo/CLAUDE.md", service.BuildDriveRelativePath(rootFile));
        Assert.Equal("claude-md-unversioned/_claude-config/CLAUDE.md", service.BuildDriveRelativePath(globalFile));
    }

    [Fact]
    public async Task DiscoverAsync_HomeReferencesOutsideRoot_NeverProduceParentSegments()
    {
        Directory.CreateDirectory(Path.Combine(_homeDir, ".claude", "references"));
        File.WriteAllText(Path.Combine(_homeDir, ".claude", "references", "guide.md"), "# Guide");

        var service = CreateService();
        var report = await service.DiscoverAsync(_rootDir, maxDepth: 2);

        var reference = Assert.Single(report.Candidates, c => c.FilePath.EndsWith("guide.md", StringComparison.OrdinalIgnoreCase));
        string drivePath = service.BuildDriveRelativePath(reference);
        Assert.Equal("claude-md-unversioned/_claude-config/references/guide.md", drivePath);
        Assert.DoesNotContain("..", drivePath);
    }

    [Fact]
    public void BuildDriveRelativePath_ReposWithSameFolderName_UseTheirLocation()
    {
        var service = CreateService();
        ClaudeDiscoveryCandidate InRepo(string repoRoot) => new()
        {
            FilePath = Path.Combine(repoRoot, "CLAUDE.local.md"),
            RelativePath = "CLAUDE.local.md",
            RepositoryRoot = repoRoot,
            Category = ClaudeDiscoveryCategory.Context
        };

        string personal = service.BuildDriveRelativePath(InRepo(Path.Combine(_homeDir, "Repos", "app")));
        string work = service.BuildDriveRelativePath(InRepo(Path.Combine(_homeDir, "Work", "app")));

        Assert.Equal("claude-md-unversioned/Repos/app/CLAUDE.local.md", personal);
        Assert.Equal("claude-md-unversioned/Work/app/CLAUDE.local.md", work);
    }

    [Fact]
    public async Task DiscoverAsync_CategoryFoldersKeepSubfoldersWithWorkspaceSkipNames()
    {
        string skills = Path.Combine(_homeDir, ".claude", "skills");
        Directory.CreateDirectory(Path.Combine(skills, "security"));
        Directory.CreateDirectory(Path.Combine(skills, "release", "build"));
        Directory.CreateDirectory(Path.Combine(skills, "release", "node_modules"));
        File.WriteAllText(Path.Combine(skills, "security", "SKILL.md"), "# Security review");
        File.WriteAllText(Path.Combine(skills, "release", "build", "notes.md"), "# Build notes");
        File.WriteAllText(Path.Combine(skills, "release", "node_modules", "readme.md"), "# Dependency");

        string mods = Path.Combine(_homeDir, ".claude", "mods", "panel");
        Directory.CreateDirectory(Path.Combine(mods, "dist"));
        File.WriteAllText(Path.Combine(mods, "index.ts"), "export {};");
        File.WriteAllText(Path.Combine(mods, "dist", "index.js"), "// build output");

        var service = CreateService();
        var report = await service.DiscoverAsync(_rootDir, maxDepth: 2);

        var relativePaths = report.Candidates.Select(c => c.RelativePath).ToList();
        Assert.Contains("skills/security/SKILL.md", relativePaths);
        Assert.Contains("skills/release/build/notes.md", relativePaths);
        Assert.DoesNotContain("skills/release/node_modules/readme.md", relativePaths);
        Assert.Contains("mods/panel/index.ts", relativePaths);
        Assert.DoesNotContain("mods/panel/dist/index.js", relativePaths);
    }

    [Fact]
    public async Task DiscoverAsync_RemovesStagedCopyWhenProjectMcpConfigIsDeleted_AndKeepsUnrelatedFiles()
    {
        string project = Path.Combine(_rootDir, "project");
        Directory.CreateDirectory(project);
        string mcpJson = Path.Combine(project, ".mcp.json");
        File.WriteAllText(mcpJson, ValidMcpConfig);
        string unrelated = Path.Combine(_stagingDir, "settings.json");
        File.WriteAllText(unrelated, "{}");

        var service = CreateService();
        var first = await service.DiscoverAsync(_rootDir, maxDepth: 2);
        var staged = Assert.Single(first.Candidates, c => c.Category == ClaudeDiscoveryCategory.McpConfig).FilePath;
        Assert.True(File.Exists(staged));

        File.Delete(mcpJson);
        var second = await service.DiscoverAsync(_rootDir, maxDepth: 2);

        Assert.DoesNotContain(second.Candidates, c => c.Category == ClaudeDiscoveryCategory.McpConfig);
        Assert.False(File.Exists(staged));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public async Task DiscoverAsync_UnreadableMcpSource_KeepsPreviousStagedCopy()
    {
        string project = Path.Combine(_rootDir, "project");
        Directory.CreateDirectory(project);
        string mcpJson = Path.Combine(project, ".mcp.json");
        File.WriteAllText(mcpJson, ValidMcpConfig);

        var service = CreateService();
        var first = await service.DiscoverAsync(_rootDir, maxDepth: 2);
        var staged = Assert.Single(first.Candidates, c => c.Category == ClaudeDiscoveryCategory.McpConfig).FilePath;

        // Claude rewriting the file mid-scan leaves truncated JSON behind.
        File.WriteAllText(mcpJson, "{\"mcpServers\":{\"docs\":");
        var second = await service.DiscoverAsync(_rootDir, maxDepth: 2);

        Assert.Contains(second.Candidates, c => c.FilePath.Equals(staged, StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(staged));
    }

    [Fact]
    public async Task DiscoverAsync_ProjectOutsideNarrowedRoot_KeepsItsStagedCopy()
    {
        string project = Path.Combine(_rootDir, "project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, ".mcp.json"), ValidMcpConfig);
        string otherRoot = Path.Combine(_rootDir, "elsewhere");
        Directory.CreateDirectory(otherRoot);

        var service = CreateService();
        var first = await service.DiscoverAsync(_rootDir, maxDepth: 2);
        var staged = Assert.Single(first.Candidates, c => c.Category == ClaudeDiscoveryCategory.McpConfig).FilePath;

        // The source still exists; it is just outside this scan, so its Drive copy is still live.
        await service.DiscoverAsync(otherRoot, maxDepth: 2);

        Assert.True(File.Exists(staged));
    }

    [Fact]
    public async Task DiscoverAsync_HomeMcpConfigWithDuplicateKeys_DoesNotAbortAndKeepsStagedCopy()
    {
        string homeMcp = Path.Combine(_homeDir, ".mcp.json");
        File.WriteAllText(homeMcp, ValidMcpConfig);
        File.WriteAllText(Path.Combine(_rootDir, "CLAUDE.md"), "# Root");

        var service = CreateService();
        var first = await service.DiscoverAsync(_rootDir, maxDepth: 1);
        var staged = Assert.Single(first.Candidates, c => c.Category == ClaudeDiscoveryCategory.McpConfig).FilePath;

        File.WriteAllText(homeMcp, "{\"mcpServers\":{\"docs\":{\"command\":\"a\"},\"docs\":{\"command\":\"b\"}}}");
        var second = await service.DiscoverAsync(_rootDir, maxDepth: 1);

        Assert.Contains(second.Candidates, c => c.FilePath.EndsWith("CLAUDE.md", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(second.Candidates, c => c.FilePath.Equals(staged, StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(staged));
    }

    [Fact]
    public async Task DiscoverAsync_UnchangedMcpConfig_DoesNotRewriteStagedCopy()
    {
        File.WriteAllText(Path.Combine(_homeDir, ".mcp.json"), ValidMcpConfig);

        var service = CreateService();
        var first = await service.DiscoverAsync(_rootDir, maxDepth: 1);
        var staged = Assert.Single(first.Candidates, c => c.Category == ClaudeDiscoveryCategory.McpConfig).FilePath;
        var pinned = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(staged, pinned);

        await service.DiscoverAsync(_rootDir, maxDepth: 1);

        Assert.Equal(pinned, File.GetLastWriteTimeUtc(staged));
    }

    [Fact]
    public async Task DiscoverAsync_FileExcludedByUser_StaysDeselected()
    {
        string excluded = Path.Combine(_rootDir, "CLAUDE.md");
        string kept = Path.Combine(_rootDir, "CLAUDE.local.md");
        File.WriteAllText(excluded, "# Excluded");
        File.WriteAllText(kept, "# Kept");
        _settings.ClaudeExcludedFiles = new List<string> { excluded };

        var service = CreateService();
        var report = await service.DiscoverAsync(_rootDir, maxDepth: 1);

        Assert.False(report.Candidates.Single(c => c.FilePath == excluded).IsSelected);
        Assert.True(report.Candidates.Single(c => c.FilePath == kept).IsSelected);
    }
}

/// <summary>
/// Hash-index behaviour of Claude change detection, against an isolated data directory.
/// </summary>
public class ClaudeHashIndexRobustnessTests : IDisposable
{
    private readonly string _testDir;
    private readonly TempSettingsFileScope _settingsScope;

    public ClaudeHashIndexRobustnessTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "ClaudeHashIndex_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
        _settingsScope = new TempSettingsFileScope(Path.Combine(_testDir, "settings.json"));
    }

    public void Dispose()
    {
        _settingsScope.Dispose();
        try { if (Directory.Exists(_testDir)) Directory.Delete(_testDir, true); } catch { }
    }

    [Fact]
    public async Task EvaluateFileStatus_SameContentNewTimestamp_RecordsTimestampSoNextScanSkipsHashing()
    {
        using var service = new DriveSyncService();
        string file = Path.Combine(_testDir, "settings.json");
        File.WriteAllText(file, "{}");
        const string key = "claude-md-unversioned/_claude-config/settings.json";
        service.SaveKnownHash(key, service.ComputeSha256(file), new FileInfo(file), fileId: "drive-id", driveRelativePath: key, localFilePath: file);

        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(CandidateSyncStatus.UpToDate, service.EvaluateFileStatus(file, key));

        // With the timestamp recorded, the second scan must not need to read the file at all.
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(CandidateSyncStatus.UpToDate, service.EvaluateFileStatus(file, key));
        }

        // The refresh must keep the Drive FileId that restore and orphan cleanup rely on.
        File.Delete(file);
        var orphan = Assert.Single(await service.DetectClaudeOrphansAsync());
        Assert.Equal("drive-id", orphan.FileId);
    }

    [Fact]
    public async Task EvaluateFileStatus_CurrentKeySupersedesOlderOnes_AndRevertingRestoresIt()
    {
        using var service = new DriveSyncService();
        string file = Path.Combine(_testDir, "SKILL.md");
        File.WriteAllText(file, "# Skill");
        string hash = service.ComputeSha256(file);
        const string keyA = "claude-md-unversioned/_sin-repo/skills/shared/SKILL.md";
        const string keyB = "claude-md-unversioned/_sin-repo/alpha/.claude/skills/shared/SKILL.md";
        service.SaveKnownHash(keyA, hash, new FileInfo(file), fileId: "id_a", driveRelativePath: keyA, localFilePath: file);
        service.SaveKnownHash(keyB, hash, new FileInfo(file), fileId: "id_b", driveRelativePath: keyB, localFilePath: file);

        // Discovery maps the file to B (e.g. B was uploaded through "Reintentar").
        Assert.Equal(CandidateSyncStatus.UpToDate, service.EvaluateFileStatus(file, keyB));
        Assert.Equal(keyA, Assert.Single(await service.DetectClaudeOrphansAsync()).HashKey);

        // A setting is reverted and the file maps to A again: A is live, B is the stale copy.
        Assert.Equal(CandidateSyncStatus.UpToDate, service.EvaluateFileStatus(file, keyA));
        Assert.Equal(keyB, Assert.Single(await service.DetectClaudeOrphansAsync()).HashKey);
    }

    [Fact]
    public void EvaluateFileStatus_LockedModifiedFile_ReportsModifiedInsteadOfThrowing()
    {
        using var service = new DriveSyncService();
        string file = Path.Combine(_testDir, "CLAUDE.md");
        File.WriteAllText(file, "# v1");
        const string key = "claude-md-unversioned/_sin-repo/CLAUDE.md";
        service.SaveKnownHash(key, service.ComputeSha256(file), new FileInfo(file), localFilePath: file);
        File.WriteAllText(file, "# v2 with more text");

        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(CandidateSyncStatus.Modified, service.EvaluateFileStatus(file, key));
        }
    }

    [Fact]
    public async Task SyncClaudeCandidatesAsync_FileMovedToNewDrivePath_FlagsOldDriveCopyAsOrphan()
    {
        var handler = new DelegatingTestHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var results = doc.RootElement.GetProperty("files").EnumerateArray()
                .Select((_, i) => (object)new { status = "success", fileId = $"new_{i}" })
                .ToList();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { status = "success", results }), Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        using var service = new DriveSyncService(httpClient);
        service.UpdateSettings(new DriveSyncSettings
        {
            WebAppUrl = "https://script.google.com/macros/s/fake/exec",
            OnlyModifiedOrNew = true
        });

        string file = Path.Combine(_testDir, "SKILL.md");
        File.WriteAllText(file, "# Skill");
        const string oldKey = "claude-md-unversioned/_sin-repo/skills/shared/SKILL.md";
        const string newKey = "claude-md-unversioned/_sin-repo/alpha/.claude/skills/shared/SKILL.md";
        service.SaveKnownHash(oldKey, service.ComputeSha256(file), new FileInfo(file), fileId: "old_id", driveRelativePath: oldKey, localFilePath: file);

        Assert.Empty(await service.DetectClaudeOrphansAsync());

        var candidate = new ClaudeDiscoveryCandidate
        {
            FilePath = file,
            RelativePath = "alpha/.claude/skills/shared/SKILL.md",
            Category = ClaudeDiscoveryCategory.Skill,
            FileSizeBytes = new FileInfo(file).Length,
            SyncStatus = CandidateSyncStatus.New
        };

        var summary = await service.SyncClaudeCandidatesAsync(
            new[] { candidate }, _ => newKey, progress: null, CancellationToken.None, forceFullSync: false);

        Assert.Equal(1, summary.Uploaded);
        var orphan = Assert.Single(await service.DetectClaudeOrphansAsync());
        Assert.Equal(oldKey, orphan.HashKey);
        Assert.Equal("old_id", orphan.FileId);
        Assert.Equal(file, orphan.RenamedToPath);
    }

    private sealed class DelegatingTestHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _respond;

        public DelegatingTestHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _respond(request);
    }
}

public class ClaudeFileExclusionViewModelTests
{
    [Fact]
    public async Task UncheckingAFile_PersistsExclusion_AndRecheckingRemovesIt()
    {
        string root = Path.GetTempPath();
        string filePath = Path.Combine(root, "CLAUDE.md");
        var settings = new DriveSyncSettings { ClaudeTargetDirectory = root, ClaudeMaxDepth = 2 };

        var driveSyncMock = new Mock<IDriveSyncService>();
        driveSyncMock.Setup(s => s.Settings).Returns(settings);
        driveSyncMock.Setup(s => s.LastClaudeSyncErrors).Returns(Array.Empty<SyncErrorItem>());

        var discoveryMock = new Mock<IClaudeDiscoveryService>();
        discoveryMock.Setup(d => d.BuildDriveRelativePath(It.IsAny<ClaudeDiscoveryCandidate>()))
            .Returns((ClaudeDiscoveryCandidate c) => $"claude-md-unversioned/_sin-repo/{c.RelativePath}");
        discoveryMock.Setup(d => d.DiscoverAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ClaudeDiscoveryReport
            {
                Candidates = new List<ClaudeDiscoveryCandidate>
                {
                    new()
                    {
                        FilePath = filePath,
                        RelativePath = "CLAUDE.md",
                        Category = ClaudeDiscoveryCategory.Context,
                        SyncStatus = CandidateSyncStatus.Modified,
                        IsSelected = true
                    }
                }
            });

        var vm = new ContextDiscoveryViewModel(discoveryMock.Object, driveSyncMock.Object);
        await vm.DiscoverAsync();

        vm.Candidates.Single().IsSelected = false;
        Assert.Contains(filePath, settings.ClaudeExcludedFiles);

        vm.Candidates.Single().IsSelected = true;
        Assert.DoesNotContain(filePath, settings.ClaudeExcludedFiles);
    }

    [Fact]
    public async Task DeselectAll_IsTransientAndDoesNotPersistExclusions()
    {
        var settings = new DriveSyncSettings { ClaudeTargetDirectory = Path.GetTempPath(), ClaudeMaxDepth = 2 };
        var driveSyncMock = new Mock<IDriveSyncService>();
        driveSyncMock.Setup(s => s.Settings).Returns(settings);
        driveSyncMock.Setup(s => s.LastClaudeSyncErrors).Returns(Array.Empty<SyncErrorItem>());

        var discoveryMock = new Mock<IClaudeDiscoveryService>();
        discoveryMock.Setup(d => d.DiscoverAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClaudeDiscoveryReport
            {
                Candidates = new List<ClaudeDiscoveryCandidate>
                {
                    new()
                    {
                        FilePath = Path.Combine(Path.GetTempPath(), "CLAUDE.md"),
                        RelativePath = "CLAUDE.md",
                        Category = ClaudeDiscoveryCategory.Context,
                        SyncStatus = CandidateSyncStatus.New,
                        IsSelected = true
                    }
                }
            });

        var vm = new ContextDiscoveryViewModel(discoveryMock.Object, driveSyncMock.Object);
        await vm.DiscoverAsync();
        vm.DeselectAll();

        Assert.Empty(settings.ClaudeExcludedFiles);
    }
}
