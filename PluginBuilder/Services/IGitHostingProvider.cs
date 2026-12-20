using PluginBuilder.APIModels;

namespace PluginBuilder.Services;

public interface IGitHostingProvider
{
    bool CanHandle(string repoUrl);
    Task<string> FetchIdentifierFromCsprojAsync(string repoUrl, string gitRef, string? pluginDir = null);
    Task<List<GitHubContributor>> GetContributorsAsync(string repoUrl, string pluginDir);
    // Pass the raw repository-relative directory. The provider encodes the URL path.
    string? GetSourceUrl(string repoUrl, string? commit, string? pluginDir);
    (string Owner, string RepoName)? ParseRepository(string repoUrl);
}

internal static class GitSourceUrl
{
    public static string AppendDirectory(string treeUrl, string? pluginDir)
    {
        if (string.IsNullOrEmpty(pluginDir))
            return treeUrl;

        return treeUrl + "/" + string.Join('/', pluginDir.Split('/').Select(Uri.EscapeDataString));
    }
}
