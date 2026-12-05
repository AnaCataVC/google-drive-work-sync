using System;
using System.IO;
using System.Linq;
using GoogleDriveWorkSync.Models;
using GoogleDriveWorkSync.Services;
using GoogleDriveWorkSync.Services.Interfaces;
using Moq;
using Xunit;

namespace GoogleDriveWorkSync.Tests;

public class ClaudeDiscoveryServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeHomeDir;
    private readonly Mock<IDriveSyncService> _driveSyncMock;

    public ClaudeDiscoveryServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ClaudeDiscoveryTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _fakeHomeDir = Path.Combine(Path.GetTempPath(), "ClaudeDiscoveryTests_FakeHome_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_fakeHomeDir);

        _driveSyncMock = new Mock<IDriveSyncService>();
        _driveSyncMock.Setup(d => d.Settings).Returns(new DriveSyncSettings());
        _driveSyncMock.Setup(d => d.EvaluateFileStatus(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(CandidateSyncStatus.New);
    }

    // Staging is redirected so stale-copy cleanup can never touch the real app's staged MCP files.
    private string StagingDir => Path.Combine(_fakeHomeDir, "_staging");

    private ClaudeDiscoveryService CreateService(string gitExecutable = "git") => new(_driveSyncMock.Object, gitExecutable, _fakeHomeDir, StagingDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }
        if (Directory.Exists(_fakeHomeDir))
        {
            try { Directory.Delete(_fakeHomeDir, true); } catch { }
        }
    }

    [Theory]
    [InlineData(".git", true)]
    [InlineData("node_modules", true)]
    [InlineData(".trash", true)]
    [InlineData("worktrees", true)]
    [InlineData(".worktrees", true)]
    [InlineData("memory", true)]
    [InlineData("agent-memory", true)]
    [InlineData("plans", true)]
    [InlineData("security", true)]
    [InlineData("cache", true)]
    [InlineData("plugins", true)]
    [InlineData("_backup_2026", true)]
    [InlineData("backup_old", true)]
    [InlineData("src", false)]
    [InlineData("references", false)]
    public void IsDirectorySkipped_IdentifiesExcludedDirectories(string dirName, bool expected)
    {
        bool result = ClaudeDiscoveryService.IsDirectorySkipped(dirName);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void IsGitRepoRoot_ReturnsTrueForDirectoryWithDotGitFolder()
    {
        string repoDir = Path.Combine(_tempDir, "fake-repo");
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));

        Assert.True(ClaudeDiscoveryService.IsGitRepoRoot(repoDir));
    }

    [Fact]
    public void IsGitRepoRoot_ReturnsTrueForWorktreeWithDotGitFile()
    {
        // git worktrees have a .git *file* (not directory) containing "gitdir: ..."
        string worktreeDir = Path.Combine(_tempDir, "fake-worktree");
        Directory.CreateDirectory(worktreeDir);
        File.WriteAllText(Path.Combine(worktreeDir, ".git"), "gitdir: ../.git/worktrees/fake-worktree\n");

        Assert.True(ClaudeDiscoveryService.IsGitRepoRoot(worktreeDir));
    }

    [Fact]
    public void IsGitRepoRoot_ReturnsFalseForPlainDirectory()
    {
        string plainDir = Path.Combine(_tempDir, "plain-folder");
        Directory.CreateDirectory(plainDir);

        Assert.False(ClaudeDiscoveryService.IsGitRepoRoot(plainDir));
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_InsideNestedRepo_SkipsTrackedFilesAndBacksUpUntrackedOnes()
    {
        string subRepoDir = Path.Combine(_tempDir, "sub-repo");
        Directory.CreateDirectory(Path.Combine(subRepoDir, ".claude", "skills", "local-skill"));
        File.WriteAllText(Path.Combine(subRepoDir, "CLAUDE.md"), "# Versioned — must NOT be synced");
        File.WriteAllText(Path.Combine(subRepoDir, "CLAUDE.local.md"), "# Untracked — must be synced");
        File.WriteAllText(Path.Combine(subRepoDir, ".claude", "skills", "local-skill", "SKILL.md"), "# Untracked skill");
        GitTestHelper.Run(subRepoDir, "init", "--quiet");
        GitTestHelper.Run(subRepoDir, "add", "CLAUDE.md");

        File.WriteAllText(Path.Combine(_tempDir, "CLAUDE.md"), "# Unversioned — must be synced");

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 3);

        Assert.Contains(report.Candidates, c => c.FilePath.Equals(
            Path.Combine(_tempDir, "CLAUDE.md"), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(report.Candidates, c => c.FilePath.Equals(
            Path.Combine(subRepoDir, "CLAUDE.md"), StringComparison.OrdinalIgnoreCase));

        var local = Assert.Single(report.Candidates, c => c.FilePath.Equals(
            Path.Combine(subRepoDir, "CLAUDE.local.md"), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(subRepoDir, local.RepositoryRoot, ignoreCase: true);
        Assert.Contains(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Skill &&
                                                c.RelativePath.Replace('\\', '/') == ".claude/skills/local-skill/SKILL.md");
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_SkipsVersionedClaudeMdInsideWorktree()
    {
        // Simulate a git worktree: rootPath/my-worktree/ with .git file
        string worktreeDir = Path.Combine(_tempDir, "my-worktree");
        Directory.CreateDirectory(worktreeDir);
        File.WriteAllText(Path.Combine(worktreeDir, ".git"), "gitdir: ../.git/worktrees/my-worktree\n");
        File.WriteAllText(Path.Combine(worktreeDir, "CLAUDE.md"), "# Worktree — must NOT be synced");

        // Unversioned CLAUDE.md at root
        File.WriteAllText(Path.Combine(_tempDir, "CLAUDE.md"), "# Unversioned — must be synced");

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 3);

        Assert.Contains(report.Candidates, c => c.FilePath.Equals(
            Path.Combine(_tempDir, "CLAUDE.md"), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(report.Candidates, c => c.FilePath.Contains("my-worktree"));
    }

    [Fact]
    public void HasInfrastructureSecret_DetectsPrivateKey()
    {
        string filePath = Path.Combine(_tempDir, "key.md");
        File.WriteAllText(filePath, "# Config\n-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA...\n-----END RSA PRIVATE KEY-----");

        Assert.True(ClaudeDiscoveryService.HasInfrastructureSecret(filePath));
        Assert.False(ClaudeDiscoveryService.IsCandidateAllowed(filePath));
    }

    [Fact]
    public void HasInfrastructureSecret_DetectsGitHubPAT()
    {
        string filePath = Path.Combine(_tempDir, "pat.md");
        File.WriteAllText(filePath, "token: ghp_123456789012345678901234567890123456");

        Assert.True(ClaudeDiscoveryService.HasInfrastructureSecret(filePath));
        Assert.False(ClaudeDiscoveryService.IsCandidateAllowed(filePath));
    }

    [Fact]
    public void IsCandidateAllowed_AllowsCleanMarkdownFile()
    {
        string filePath = Path.Combine(_tempDir, "CLAUDE.md");
        File.WriteAllText(filePath, "# System Prompt\nFollow coding rules.");

        Assert.False(ClaudeDiscoveryService.HasInfrastructureSecret(filePath));
        Assert.True(ClaudeDiscoveryService.IsCandidateAllowed(filePath));
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_IgnoresReferencesFolderWithoutClaudeMarker()
    {
        string otherToolDir = Path.Combine(_tempDir, "gemini-project");
        Directory.CreateDirectory(Path.Combine(otherToolDir, "references"));
        File.WriteAllText(Path.Combine(otherToolDir, "references", "gemini-notes.md"), "# Gemini notes");

        string claudeDir = Path.Combine(_tempDir, "claude-project");
        Directory.CreateDirectory(Path.Combine(claudeDir, "references"));
        File.WriteAllText(Path.Combine(claudeDir, "CLAUDE.md"), "# Claude context");
        File.WriteAllText(Path.Combine(claudeDir, "references", "claude-notes.md"), "# Claude notes");

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 3);

        Assert.Contains(report.Candidates, c => c.FilePath.EndsWith("claude-notes.md"));
        Assert.DoesNotContain(report.Candidates, c => c.FilePath.EndsWith("gemini-notes.md"));
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_FindsSkillsAgentsScheduledTasksHooksAndMemories_AndIgnoresTranscripts()
    {
        string dotClaudeDir = Path.Combine(_tempDir, ".claude");

        Directory.CreateDirectory(Path.Combine(dotClaudeDir, "skills", "my-skill"));
        File.WriteAllText(Path.Combine(dotClaudeDir, "skills", "my-skill", "SKILL.md"), "# My Skill");

        Directory.CreateDirectory(Path.Combine(dotClaudeDir, "agents"));
        File.WriteAllText(Path.Combine(dotClaudeDir, "agents", "my-agent.md"), "# My Agent");

        Directory.CreateDirectory(Path.Combine(dotClaudeDir, "scheduled-tasks", "my-task"));
        File.WriteAllText(Path.Combine(dotClaudeDir, "scheduled-tasks", "my-task", "SKILL.md"), "# My Task");

        Directory.CreateDirectory(Path.Combine(dotClaudeDir, "hooks"));
        File.WriteAllText(Path.Combine(dotClaudeDir, "hooks", "my-hook.ps1"), "Write-Host 'hi'");
        File.WriteAllText(Path.Combine(dotClaudeDir, "hooks", "state.json"), "{}");

        Directory.CreateDirectory(Path.Combine(dotClaudeDir, "agent-memory", "qa-tester"));
        File.WriteAllText(Path.Combine(dotClaudeDir, "agent-memory", "qa-tester", "MEMORY.md"), "# QA Tester Memory");

        // Home auto-memory under ~/.claude/projects/<slug>/memory + session .jsonl transcripts
        string homeProjectsDir = Path.Combine(_fakeHomeDir, ".claude", "projects", "my-project");
        Directory.CreateDirectory(Path.Combine(homeProjectsDir, "memory"));
        File.WriteAllText(Path.Combine(homeProjectsDir, "memory", "MEMORY.md"), "# Project Memory");
        File.WriteAllText(Path.Combine(homeProjectsDir, "session-123.jsonl"), "{\"transcript\": true}");

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 3);

        var skill = Assert.Single(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Skill);
        Assert.Equal(".claude/skills/my-skill/SKILL.md", skill.RelativePath);

        var agent = Assert.Single(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Agent);
        Assert.Equal(".claude/agents/my-agent.md", agent.RelativePath);

        var scheduledTask = Assert.Single(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.ScheduledTask);
        Assert.Equal(".claude/scheduled-tasks/my-task/SKILL.md", scheduledTask.RelativePath);

        var hook = Assert.Single(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Hook);
        Assert.Equal(".claude/hooks/my-hook.ps1", hook.RelativePath);

        var memories = report.Candidates.Where(c => c.Category == ClaudeDiscoveryCategory.Memory).ToList();
        Assert.Equal(2, memories.Count);
        Assert.Contains(memories, m => m.RelativePath == ".claude/agent-memory/qa-tester/MEMORY.md");
        Assert.Contains(memories, m => m.RelativePath == "projects/my-project/memory/MEMORY.md");

        Assert.DoesNotContain(report.Candidates, c => c.FilePath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(report.Candidates, c => c.FilePath.EndsWith("state.json"));
    }

    [Theory]
    [InlineData("settings.json", true)]
    [InlineData("mcp-secret.json", false)]
    [InlineData("notes.md", false)]
    public void IsJsonConfigAllowed_FiltersByExtensionAndName(string fileName, bool expected)
    {
        string filePath = Path.Combine(_tempDir, fileName);
        File.WriteAllText(filePath, "{}");

        Assert.Equal(expected, ClaudeDiscoveryService.IsJsonConfigAllowed(filePath));
    }

    [Fact]
    public void IsJsonConfigAllowed_RejectsFileWithInfrastructureSecret()
    {
        string filePath = Path.Combine(_tempDir, "settings.json");
        File.WriteAllText(filePath, "{\"token\": \"ghp_123456789012345678901234567890123456\"}");

        Assert.False(ClaudeDiscoveryService.IsJsonConfigAllowed(filePath));
    }

    [Fact]
    public void ExtractSanitizedMcpConfig_RedactsSecretShapedValuesAndKeepsSafeOnes()
    {
        string sourcePath = Path.Combine(_tempDir, ".claude.json");
        string outputPath = Path.Combine(_tempDir, "mcp-config.sanitized.json");
        File.WriteAllText(sourcePath, """
        {
          "oauthAccount": { "id": "should-not-appear" },
          "mcpServers": {
            "my-server": {
              "command": "npx",
              "args": ["my-mcp-server"],
              "env": { "API_KEY": "sk-live-should-be-redacted" }
            }
          }
        }
        """);

        bool result = ClaudeDiscoveryService.ExtractSanitizedMcpConfig(sourcePath, outputPath);

        Assert.True(result);
        string sanitized = File.ReadAllText(outputPath);
        Assert.Contains("\"command\": \"npx\"", sanitized);
        Assert.Contains("[REDACTED]", sanitized);
        Assert.DoesNotContain("sk-live-should-be-redacted", sanitized);
        Assert.DoesNotContain("should-not-appear", sanitized);
    }

    [Fact]
    public void BuildDriveRelativePath_UsesCustomBucketNamesFromSettings()
    {
        var customSettings = new DriveSyncSettings
        {
            ClaudeDestinationPrefix = "custom-claude-root",
            ClaudeNoRepoBucketName = "untracked-notes",
            ClaudeConfigBucketName = "global-ai-configs"
        };
        _driveSyncMock.Setup(d => d.Settings).Returns(customSettings);

        var service = CreateService();

        var noRepoCandidate = new ClaudeDiscoveryCandidate
        {
            FilePath = Path.Combine(_tempDir, "CLAUDE.md"),
            RelativePath = "CLAUDE.md",
            RepositoryRoot = string.Empty,
            Category = ClaudeDiscoveryCategory.Context
        };

        var configCandidate = new ClaudeDiscoveryCandidate
        {
            FilePath = Path.Combine(_fakeHomeDir, ".claude", "skills", "test", "SKILL.md"),
            RelativePath = "skills/test/SKILL.md",
            RepositoryRoot = string.Empty,
            Category = ClaudeDiscoveryCategory.Skill
        };

        string noRepoPath = service.BuildDriveRelativePath(noRepoCandidate);
        string configPath = service.BuildDriveRelativePath(configCandidate);

        Assert.Equal("custom-claude-root/untracked-notes/CLAUDE.md", noRepoPath);
        Assert.Equal("custom-claude-root/global-ai-configs/skills/test/SKILL.md", configPath);
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_FindsModsInHomeDotClaude_AndExcludesGeneratedSdkTypes()
    {
        string modRoot = Path.Combine(_fakeHomeDir, ".claude", "mods", "child-sessions");
        Directory.CreateDirectory(Path.Combine(modRoot, ".claude-plugin", "types", "claude-code"));
        Directory.CreateDirectory(Path.Combine(modRoot, "hooks"));
        Directory.CreateDirectory(Path.Combine(modRoot, "types"));

        File.WriteAllText(Path.Combine(modRoot, "tsconfig.json"), "{ \"extends\": \"./.claude-plugin/types/tsconfig.json\" }");
        File.WriteAllText(Path.Combine(modRoot, ".claude-plugin", "plugin.json"), "{ \"name\": \"child-sessions\" }");
        File.WriteAllText(Path.Combine(modRoot, "hooks", "hooks.json"), "{ \"modules\": [\"./register.tsx\"] }");
        File.WriteAllText(Path.Combine(modRoot, "hooks", "register.tsx"), "export default function register() {}");
        File.WriteAllText(Path.Combine(modRoot, "types", "index.d.ts"), "export interface Session {}");

        // Auto-generated SDK types that must be excluded
        File.WriteAllText(Path.Combine(modRoot, ".claude-plugin", "types", "tsconfig.json"), "{}");
        File.WriteAllText(Path.Combine(modRoot, ".claude-plugin", "types", "claude-code", "index.d.ts"), "declare module 'claude-code' {}");

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 3);

        var modCandidates = report.Candidates.Where(c => c.Category == ClaudeDiscoveryCategory.Mod).ToList();
        Assert.Equal(5, modCandidates.Count);
        Assert.Contains(modCandidates, c => c.RelativePath == "mods/child-sessions/tsconfig.json");
        Assert.Contains(modCandidates, c => c.RelativePath == "mods/child-sessions/.claude-plugin/plugin.json");
        Assert.Contains(modCandidates, c => c.RelativePath == "mods/child-sessions/hooks/hooks.json");
        Assert.Contains(modCandidates, c => c.RelativePath == "mods/child-sessions/hooks/register.tsx");
        Assert.Contains(modCandidates, c => c.RelativePath == "mods/child-sessions/types/index.d.ts");

        Assert.DoesNotContain(report.Candidates, c => c.RelativePath.Contains(".claude-plugin/types/", StringComparison.OrdinalIgnoreCase));

        string drivePath = service.BuildDriveRelativePath(modCandidates.First(c => c.RelativePath == "mods/child-sessions/hooks/register.tsx"));
        Assert.Equal("claude-md-unversioned/_claude-config/mods/child-sessions/hooks/register.tsx", drivePath);
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_DistinguishesHomeSettingsFromSubprojectSettings()
    {
        // Global home settings
        string homeClaude = Path.Combine(_fakeHomeDir, ".claude");
        Directory.CreateDirectory(homeClaude);
        File.WriteAllText(Path.Combine(homeClaude, "settings.local.json"), "{\"global\": true}");

        // Subproject settings in a workspace (not git repo)
        string subprojectClaude = Path.Combine(_tempDir, "workspace", ".claude");
        Directory.CreateDirectory(subprojectClaude);
        File.WriteAllText(Path.Combine(subprojectClaude, "settings.local.json"), "{\"project\": true}");

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 3);

        var settings = report.Candidates.Where(c => c.FilePath.EndsWith("settings.local.json")).ToList();
        Assert.Equal(2, settings.Count);

        var globalSetting = settings.First(s => s.FilePath.StartsWith(_fakeHomeDir));
        var projectSetting = settings.First(s => s.FilePath.StartsWith(_tempDir));

        Assert.Equal(ClaudeDiscoveryCategory.GlobalSetting, globalSetting.Category);
        Assert.Equal("settings.local.json", globalSetting.RelativePath);
        Assert.Equal("claude-md-unversioned/_claude-config/settings.local.json", service.BuildDriveRelativePath(globalSetting));

        Assert.Equal(ClaudeDiscoveryCategory.ProjectSetting, projectSetting.Category);
        Assert.Equal("workspace/.claude/settings.local.json", projectSetting.RelativePath.Replace('\\', '/'));
        Assert.Equal("claude-md-unversioned/_sin-repo/workspace/.claude/settings.local.json", service.BuildDriveRelativePath(projectSetting));
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_SkipsHomeAppDataDirectory_WhenScanningUserProfile()
    {
        string homeSkillDir = Path.Combine(_fakeHomeDir, ".claude", "skills", "real-skill");
        Directory.CreateDirectory(homeSkillDir);
        File.WriteAllText(Path.Combine(homeSkillDir, "SKILL.md"), "# Real skill");

        string tempE2eSkillDir = Path.Combine(_fakeHomeDir, "AppData", "Local", "Temp", "amiga-e2e-claude-123", ".claude", "skills", "ami-test");
        Directory.CreateDirectory(tempE2eSkillDir);
        File.WriteAllText(Path.Combine(tempE2eSkillDir, "SKILL.md"), "# Temp E2E skill");

        var service = CreateService();
        var report = await service.DiscoverAsync(_fakeHomeDir, maxDepth: 4);

        Assert.Contains(report.Candidates, c => c.RelativePath == "skills/real-skill/SKILL.md");
        Assert.DoesNotContain(report.Candidates, c => c.FilePath.Contains("amiga-e2e-claude", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_RoutesNonHomeDotClaudeSkillsToNoRepoBucket_NotGlobalConfig()
    {
        string localSkillDir = Path.Combine(_tempDir, "workspace", ".claude", "skills", "local-skill");
        Directory.CreateDirectory(localSkillDir);
        File.WriteAllText(Path.Combine(localSkillDir, "SKILL.md"), "# Workspace skill");

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 3);

        var skill = Assert.Single(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Skill);
        Assert.Equal("workspace/.claude/skills/local-skill/SKILL.md", skill.RelativePath);
        Assert.Equal("claude-md-unversioned/_sin-repo/workspace/.claude/skills/local-skill/SKILL.md", service.BuildDriveRelativePath(skill));
    }

    [Fact]
    public void IsCandidateAllowed_RejectsProviderApiKeys()
    {
        string anthropicFile = Path.Combine(_tempDir, "hook-a.md");
        File.WriteAllText(anthropicFile, "ANTHROPIC_API_KEY=sk-ant-api03-abcdefghijklmnopqrstuvwxyz123456");

        string googleFile = Path.Combine(_tempDir, "hook-g.md");
        File.WriteAllText(googleFile, "GEMINI_KEY=AIzaSyDummyKeyValue1234567890123456789012");

        Assert.False(ClaudeDiscoveryService.IsCandidateAllowed(anthropicFile));
        Assert.False(ClaudeDiscoveryService.IsCandidateAllowed(googleFile));
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_FindsClaudeLocalRulesCommandsOutputStylesPlansAndPluginManifests()
    {
        // Project-level CLAUDE.local.md + .claude/rules, commands, output-styles
        string workspace = Path.Combine(_tempDir, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, ".claude", "rules", "api"));
        Directory.CreateDirectory(Path.Combine(workspace, ".claude", "commands"));
        Directory.CreateDirectory(Path.Combine(workspace, ".claude", "output-styles"));
        File.WriteAllText(Path.Combine(workspace, "CLAUDE.local.md"), "# Local personal instructions");
        File.WriteAllText(Path.Combine(workspace, ".claude", "CLAUDE.local.md"), "# DotClaude local");
        File.WriteAllText(Path.Combine(workspace, ".claude", "rules", "api", "endpoints.md"), "# API rules");
        File.WriteAllText(Path.Combine(workspace, ".claude", "commands", "deploy.md"), "# Deploy command");
        File.WriteAllText(Path.Combine(workspace, ".claude", "output-styles", "concise.md"), "# Concise style");

        // Home plans and plugin manifests (while ignoring plugins/cache and plugins/.trash)
        string homeClaude = Path.Combine(_fakeHomeDir, ".claude");
        Directory.CreateDirectory(Path.Combine(homeClaude, "plans"));
        Directory.CreateDirectory(Path.Combine(homeClaude, "plugins", "cache"));
        Directory.CreateDirectory(Path.Combine(homeClaude, "plugins", ".trash"));
        File.WriteAllText(Path.Combine(homeClaude, "plans", "feature-plan.md"), "# Feature plan");
        File.WriteAllText(Path.Combine(homeClaude, "plugins", "installed_plugins.json"), "{\"plugins\":[]}");
        File.WriteAllText(Path.Combine(homeClaude, "plugins", "known_marketplaces.json"), "{\"marketplaces\":[]}");
        File.WriteAllText(Path.Combine(homeClaude, "plugins", "cache", "cached.json"), "{}");
        File.WriteAllText(Path.Combine(homeClaude, "plugins", ".trash", "old.json"), "{}");

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 4);

        Assert.Contains(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Context && c.FilePath.EndsWith("workspace\\CLAUDE.local.md") || c.FilePath.EndsWith("workspace/CLAUDE.local.md"));
        Assert.Contains(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Context && c.RelativePath.EndsWith("CLAUDE.local.md") && c.FilePath.Contains(".claude"));
        Assert.Contains(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Rule && c.RelativePath == "workspace/.claude/rules/api/endpoints.md");
        Assert.Contains(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Command && c.RelativePath == "workspace/.claude/commands/deploy.md");
        Assert.Contains(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.OutputStyle && c.RelativePath == "workspace/.claude/output-styles/concise.md");
        Assert.Contains(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Plan && c.RelativePath == "plans/feature-plan.md");

        var plugins = report.Candidates.Where(c => c.Category == ClaudeDiscoveryCategory.PluginManifest).ToList();
        Assert.Equal(2, plugins.Count);
        Assert.Contains(plugins, p => p.RelativePath == "plugins/installed_plugins.json");
        Assert.Contains(plugins, p => p.RelativePath == "plugins/known_marketplaces.json");
        Assert.DoesNotContain(report.Candidates, c => c.FilePath.Contains("cache", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(report.Candidates, c => c.FilePath.Contains(".trash", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_SanitizesExpandedMcpConfigs_GlobalDesktopAndProject()
    {
        using var scope = new TempSettingsFileScope(Path.Combine(_tempDir, "settings.json"));

        // Global ~/.mcp.json
        File.WriteAllText(Path.Combine(_fakeHomeDir, ".mcp.json"), """
        {
          "mcpServers": {
            "global-mcp": {
              "command": "npx",
              "env": { "API_TOKEN": "secret-global-token" }
            }
          }
        }
        """);

        // Claude Desktop Windows config under _fakeHomeDir\AppData\Roaming\Claude
        string desktopDir = Path.Combine(_fakeHomeDir, "AppData", "Roaming", "Claude");
        Directory.CreateDirectory(desktopDir);
        File.WriteAllText(Path.Combine(desktopDir, "claude_desktop_config.json"), """
        {
          "mcpServers": {
            "desktop-mcp": {
              "command": "node",
              "env": { "AUTH_SECRET": "secret-desktop-value" }
            }
          }
        }
        """);

        // Project-level .mcp.json
        string projectDir = Path.Combine(_tempDir, "my-workspace");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, ".mcp.json"), """
        {
          "mcpServers": {
            "project-mcp": {
              "command": "python",
              "env": { "DB_PASSWORD": "secret-project-password" }
            }
          }
        }
        """);

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 3);

        var mcpCandidates = report.Candidates.Where(c => c.Category == ClaudeDiscoveryCategory.McpConfig).ToList();
        Assert.Equal(3, mcpCandidates.Count);

        var globalMcp = Assert.Single(mcpCandidates, c => c.RelativePath == "mcp-global.sanitized.json");
        var desktopMcp = Assert.Single(mcpCandidates, c => c.RelativePath == "claude-desktop-mcp.sanitized.json");
        var projectMcp = Assert.Single(mcpCandidates, c => c.RelativePath == "my-workspace/.mcp.json.sanitized.json");

        Assert.Equal("claude-md-unversioned/_claude-config/mcp-global.sanitized.json", service.BuildDriveRelativePath(globalMcp));
        Assert.Equal("claude-md-unversioned/_claude-config/claude-desktop-mcp.sanitized.json", service.BuildDriveRelativePath(desktopMcp));
        Assert.Equal("claude-md-unversioned/_sin-repo/my-workspace/.mcp.json.sanitized.json", service.BuildDriveRelativePath(projectMcp));

        foreach (var candidate in mcpCandidates)
        {
            string content = File.ReadAllText(candidate.FilePath);
            Assert.Contains("[REDACTED]", content);
            Assert.DoesNotContain("secret-global-token", content);
            Assert.DoesNotContain("secret-desktop-value", content);
            Assert.DoesNotContain("secret-project-password", content);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_SkipsTrashAndWorktreesEverywhere()
    {
        // .trash inside root, inside .claude/skills/.trash, and inside .claude/plugins/.trash
        Directory.CreateDirectory(Path.Combine(_tempDir, ".trash"));
        File.WriteAllText(Path.Combine(_tempDir, ".trash", "CLAUDE.md"), "# Trashed root");

        string homeClaude = Path.Combine(_fakeHomeDir, ".claude");
        Directory.CreateDirectory(Path.Combine(homeClaude, "skills", ".trash", "old-skill"));
        File.WriteAllText(Path.Combine(homeClaude, "skills", ".trash", "old-skill", "SKILL.md"), "# Trashed skill");

        // Worktrees: .worktrees/, worktrees/, linked git worktree (.git file), and Claude worktree project memory slug
        Directory.CreateDirectory(Path.Combine(_tempDir, ".worktrees", "feat-a"));
        File.WriteAllText(Path.Combine(_tempDir, ".worktrees", "feat-a", "CLAUDE.md"), "# Worktree A");

        Directory.CreateDirectory(Path.Combine(_tempDir, "worktrees", "feat-b"));
        File.WriteAllText(Path.Combine(_tempDir, "worktrees", "feat-b", "CLAUDE.md"), "# Worktree B");

        string linkedWorktree = Path.Combine(_tempDir, "linked-wt");
        Directory.CreateDirectory(Path.Combine(linkedWorktree, ".claude", "skills", "wt-skill"));
        File.WriteAllText(Path.Combine(linkedWorktree, ".git"), "gitdir: ../.git/worktrees/linked-wt\n");
        File.WriteAllText(Path.Combine(linkedWorktree, "CLAUDE.local.md"), "# Linked worktree local");
        File.WriteAllText(Path.Combine(linkedWorktree, ".claude", "skills", "wt-skill", "SKILL.md"), "# Linked worktree skill");

        string wtMemDir = Path.Combine(homeClaude, "projects", "C--repo--claude-worktrees-feat", "memory");
        Directory.CreateDirectory(wtMemDir);
        File.WriteAllText(Path.Combine(wtMemDir, "MEMORY.md"), "# Worktree memory");

        // Valid control file outside .trash and worktrees
        File.WriteAllText(Path.Combine(_tempDir, "CLAUDE.md"), "# Valid root");

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 4);

        var onlyCandidate = Assert.Single(report.Candidates);
        Assert.Equal(Path.Combine(_tempDir, "CLAUDE.md"), onlyCandidate.FilePath);

        // Also ensure scanning a linked worktree directly as rootPath skips its files
        var directWorktreeReport = await service.DiscoverAsync(linkedWorktree, maxDepth: 4);
        Assert.Empty(directWorktreeReport.Candidates);
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_RespectsDisabledCategoriesFromSettings()
    {
        _driveSyncMock.Setup(d => d.Settings).Returns(new DriveSyncSettings
        {
            ClaudeDisabledCategories = { ClaudeDiscoveryCategory.Plan, ClaudeDiscoveryCategory.Memory }
        });

        string homeClaude = Path.Combine(_fakeHomeDir, ".claude");
        Directory.CreateDirectory(Path.Combine(homeClaude, "plans"));
        Directory.CreateDirectory(Path.Combine(homeClaude, "skills", "active-skill"));
        Directory.CreateDirectory(Path.Combine(homeClaude, "projects", "my-proj", "memory"));

        File.WriteAllText(Path.Combine(homeClaude, "plans", "p1.md"), "# Plan");
        File.WriteAllText(Path.Combine(homeClaude, "projects", "my-proj", "memory", "MEMORY.md"), "# Memory");
        File.WriteAllText(Path.Combine(homeClaude, "skills", "active-skill", "SKILL.md"), "# Active skill");

        var service = CreateService();
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 3);

        var plan = Assert.Single(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Plan);
        var memory = Assert.Single(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Memory);
        var skill = Assert.Single(report.Candidates, c => c.Category == ClaudeDiscoveryCategory.Skill);

        Assert.False(plan.IsSelected);
        Assert.False(memory.IsSelected);
        Assert.True(skill.IsSelected);
    }

    [Fact]
    public async System.Threading.Tasks.Task DiscoverAsync_SkipsGitProcessCalls_WhenNoGitAncestorExists()
    {
        string homeClaude = Path.Combine(_fakeHomeDir, ".claude");
        for (int i = 0; i < 20; i++)
        {
            string skillDir = Path.Combine(homeClaude, "skills", $"skill-{i}");
            Directory.CreateDirectory(skillDir);
            File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), $"# Skill {i}");
        }

        // Passing a nonexistent git binary ensures any unexpected git spawn would fail/cost time
        var service = CreateService("nonexistent-git-binary-for-test");
        var report = await service.DiscoverAsync(_tempDir, maxDepth: 2);

        Assert.Equal(20, report.Candidates.Count(c => c.Category == ClaudeDiscoveryCategory.Skill));

        var groups = CandidateGroup.BuildFrom(report.Candidates);
        var skillGroup = Assert.Single(groups);
        Assert.False(skillGroup.IsExpanded);
        Assert.Equal($"{ClaudeDiscoveryCategory.Skill} (20)", skillGroup.HeaderDisplay);
    }
}
