namespace OpenDevHub.Git;

/// <summary>
/// Inspects a cloned repository to detect tech stacks, Docker Compose files, .env templates,
/// and matching Chunk 1 environment module IDs for one-click local setup.
/// </summary>
public static class RepoEnvironmentDetector
{
    public static DetectedRepoStack Inspect(string repoPath)
    {
        if (!Directory.Exists(repoPath))
            throw new DirectoryNotFoundException($"Repository path not found: {repoPath}");

        var stacks = new List<string>();
        var modules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var setupCommands = new List<string>();
        var composeFiles = new List<string>();

        var topFiles = Directory.EnumerateFiles(repoPath, "*", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(n => n is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (topFiles.Any(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                              f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ||
                              f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) ||
            FileExistsInSrc(repoPath, "*.csproj"))
        {
            stacks.Add(".NET");
            modules.Add("dotnet");
            setupCommands.Add("dotnet restore");
        }

        if (topFiles.Contains("package.json"))
        {
            stacks.Add("Node.js");
            modules.Add("node");
            var pkgCmd = topFiles.Contains("pnpm-lock.yaml") ? "pnpm install"
                : topFiles.Contains("yarn.lock") ? "yarn install"
                : "npm install";
            setupCommands.Add(pkgCmd);
        }

        if (topFiles.Contains("pyproject.toml") || topFiles.Contains("requirements.txt"))
        {
            stacks.Add("Python");
            modules.Add("python");
            setupCommands.Add(topFiles.Contains("pyproject.toml") ? "uv sync" : "uv pip install -r requirements.txt");
        }

        if (topFiles.Contains("go.mod"))
        {
            stacks.Add("Go");
            modules.Add("go");
            setupCommands.Add("go mod download");
        }

        if (topFiles.Contains("Cargo.toml"))
        {
            stacks.Add("Rust");
            modules.Add("rust");
            setupCommands.Add("cargo fetch");
        }

        foreach (var candidate in new[] { "docker-compose.yml", "docker-compose.yaml", "compose.yml", "compose.yaml" })
        {
            if (topFiles.Contains(candidate))
            {
                composeFiles.Add(candidate);
                modules.Add("docker");
            }
        }

        var hasEnvExample = topFiles.Contains(".env.example") || topFiles.Contains(".env.sample");

        return new DetectedRepoStack(
            Stacks: stacks,
            SuggestedModuleIds: modules.ToList(),
            DockerComposeFiles: composeFiles,
            HasEnvExample: hasEnvExample,
            SuggestedSetupCommands: setupCommands);
    }

    private static bool FileExistsInSrc(string repoPath, string pattern)
    {
        var srcDir = Path.Combine(repoPath, "src");
        return Directory.Exists(srcDir) &&
               Directory.EnumerateFiles(srcDir, pattern, SearchOption.AllDirectories).Any();
    }
}
