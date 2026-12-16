using System.Net;
using Newtonsoft.Json.Linq;
using PluginBuilder.APIModels;
using PluginBuilder.DataModels;
using PluginBuilder.Services;
using PluginBuilder.Util;
using Xunit;

namespace PluginBuilder.Tests;

public class GitHostingProviderTests
{
    // ── GitHub CanHandle ──────────────────────────────────────────────

    [Theory]
    [InlineData("https://github.com/owner/repo", true)]
    [InlineData("https://www.github.com/owner/repo", true)]
    [InlineData("https://github.com/owner/repo.git", true)]
    [InlineData("https://GITHUB.COM/owner/repo", true)]
    [InlineData("https://gitlab.com/owner/repo", false)]
    [InlineData("https://bitbucket.org/owner/repo", false)]
    [InlineData("not a url", false)]
    public void GitHub_CanHandle(string url, bool expected)
    {
        var provider = CreateGitHubProvider();
        Assert.Equal(expected, provider.CanHandle(url));
    }

    // ── GitLab CanHandle ──────────────────────────────────────────────

    [Theory]
    [InlineData("https://gitlab.com/owner/repo", true)]
    [InlineData("https://www.gitlab.com/owner/repo", true)]
    [InlineData("https://gitlab.com/group/subgroup/repo", true)]
    [InlineData("https://GITLAB.COM/owner/repo", true)]
    [InlineData("https://github.com/owner/repo", false)]
    [InlineData("not a url", false)]
    public void GitLab_CanHandle(string url, bool expected)
    {
        var provider = CreateGitLabProvider();
        Assert.Equal(expected, provider.CanHandle(url));
    }

    [Theory]
    [InlineData("https://gitlab.selfhosted.com/owner/repo", true)]
    [InlineData("https://github.com/owner/repo", false)]
    public void GitLab_CanHandle_AdditionalHosts(string url, bool expected)
    {
        var provider = CreateGitLabProvider(additionalHosts: new[] { "gitlab.selfhosted.com" });
        Assert.Equal(expected, provider.CanHandle(url));
    }

    [Theory]
    // Config "host:port" matches URL with same port
    [InlineData("gitlab.example.com:8443", "https://gitlab.example.com:8443/owner/repo", true)]
    // Config "host:port" does NOT match URL without port
    [InlineData("gitlab.example.com:8443", "https://gitlab.example.com/owner/repo", false)]
    // Config "host" matches URL with any port (host fallback)
    [InlineData("gitlab.example.com", "https://gitlab.example.com:8443/owner/repo", true)]
    [InlineData("gitlab.example.com", "https://gitlab.example.com/owner/repo", true)]
    public void GitLab_CanHandle_AdditionalHosts_PortAware(string configuredHost, string url, bool expected)
    {
        var provider = CreateGitLabProvider(additionalHosts: new[] { configuredHost });
        Assert.Equal(expected, provider.CanHandle(url));
    }

    // ── GitHub ParseRepository ────────────────────────────────────────

    [Theory]
    [InlineData("https://github.com/Kukks/btcpayserver", "Kukks", "btcpayserver")]
    [InlineData("https://github.com/Kukks/btcpayserver.git", "Kukks", "btcpayserver")]
    [InlineData("https://www.github.com/Kukks/btcpayserver/", "Kukks", "btcpayserver")]
    public void GitHub_ParseRepository_Valid(string url, string expectedOwner, string expectedRepo)
    {
        var provider = CreateGitHubProvider();
        var result = provider.ParseRepository(url);
        Assert.NotNull(result);
        Assert.Equal(expectedOwner, result.Value.Owner);
        Assert.Equal(expectedRepo, result.Value.RepoName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://github.com/")]
    [InlineData("https://gitlab.com/owner/repo")]
    public void GitHub_ParseRepository_Invalid(string url)
    {
        var provider = CreateGitHubProvider();
        var result = provider.ParseRepository(url);
        Assert.Null(result);
    }

    // ── GitLab ParseRepository ────────────────────────────────────────

    [Theory]
    [InlineData("https://gitlab.com/owner/repo", "owner", "repo")]
    [InlineData("https://gitlab.com/owner/repo.git", "owner", "repo")]
    [InlineData("https://gitlab.com/group/subgroup/repo", "group/subgroup", "repo")]
    [InlineData("https://gitlab.com/a/b/c/repo", "a/b/c", "repo")]
    public void GitLab_ParseRepository_Valid(string url, string expectedOwner, string expectedRepo)
    {
        var provider = CreateGitLabProvider();
        var result = provider.ParseRepository(url);
        Assert.NotNull(result);
        Assert.Equal(expectedOwner, result.Value.Owner);
        Assert.Equal(expectedRepo, result.Value.RepoName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://gitlab.com/")]
    [InlineData("https://gitlab.com/onlyone")]
    public void GitLab_ParseRepository_Invalid(string url)
    {
        var provider = CreateGitLabProvider();
        var result = provider.ParseRepository(url);
        Assert.Null(result);
    }

    [Theory]
    [InlineData("https://github.com/org/repo.git", "https://github.com/org/repo/tree/abc123")]
    [InlineData("https://gitlab.com/org/sub/repo.git", "https://gitlab.com/org/sub/repo/-/tree/abc123")]
    public void GetSourceUrl_EscapesEachDirectorySegmentOnce(string repository, string treeUrl)
    {
        var provider = CreateFactory().GetProvider(repository)!;
        var url = provider.GetSourceUrl(repository, "abc123", "Plugins/C#/A B?/%23");

        Assert.Equal($"{treeUrl}/Plugins/C%23/A%20B%3F/%2523", url);
    }

    // ── GitHub GetSourceUrl ───────────────────────────────────────────

    [Fact]
    public void GitHub_GetSourceUrl_WithCommitAndPluginDir()
    {
        var provider = CreateGitHubProvider();
        var url = provider.GetSourceUrl(
            "https://github.com/NicolasDorier/btcpayserver",
            "abc123",
            "Plugins/MyPlugin");
        Assert.Equal("https://github.com/NicolasDorier/btcpayserver/tree/abc123/Plugins/MyPlugin", url);
    }

    [Fact]
    public void GitHub_GetSourceUrl_WithCommitNoPluginDir()
    {
        var provider = CreateGitHubProvider();
        var url = provider.GetSourceUrl(
            "https://github.com/NicolasDorier/btcpayserver",
            "abc123",
            null);
        Assert.Equal("https://github.com/NicolasDorier/btcpayserver/tree/abc123", url);
    }

    [Fact]
    public void GitHub_GetSourceUrl_NullCommit()
    {
        var provider = CreateGitHubProvider();
        var url = provider.GetSourceUrl(
            "https://github.com/NicolasDorier/btcpayserver",
            null,
            "Plugins/MyPlugin");
        Assert.Null(url);
    }

    [Theory]
    [InlineData("Plugins/AOPP", "Plugins/AOPP")]
    [InlineData("Plugins/C#/Example", "Plugins/C%23/Example")]
    public void GitHub_GetSourceUrl_GitAtUrl(string directory, string expectedPath)
    {
        var provider = CreateGitHubProvider();
        var url = provider.GetSourceUrl(
            "git@github.com:Kukks/btcpayserver.git",
            "abc123",
            directory);
        Assert.Equal($"https://github.com/Kukks/btcpayserver/tree/abc123/{expectedPath}", url);
    }

    // ── GitLab GetSourceUrl ───────────────────────────────────────────

    [Fact]
    public void GitLab_GetSourceUrl_WithCommitAndPluginDir()
    {
        var provider = CreateGitLabProvider();
        var url = provider.GetSourceUrl(
            "https://gitlab.com/mygroup/myrepo",
            "def456",
            "src/MyPlugin");
        Assert.Equal("https://gitlab.com/mygroup/myrepo/-/tree/def456/src/MyPlugin", url);
    }

    [Fact]
    public void GitLab_GetSourceUrl_NestedGroup()
    {
        var provider = CreateGitLabProvider();
        var url = provider.GetSourceUrl(
            "https://gitlab.com/group/subgroup/repo",
            "def456",
            null);
        Assert.Equal("https://gitlab.com/group/subgroup/repo/-/tree/def456", url);
    }

    [Fact]
    public void GitLab_GetSourceUrl_NullCommit()
    {
        var provider = CreateGitLabProvider();
        var url = provider.GetSourceUrl(
            "https://gitlab.com/owner/repo",
            null,
            null);
        Assert.Null(url);
    }

    [Fact]
    public void GitLab_GetSourceUrl_DotGitSuffix()
    {
        var provider = CreateGitLabProvider();
        var url = provider.GetSourceUrl(
            "https://gitlab.com/owner/repo.git",
            "abc",
            null);
        Assert.Equal("https://gitlab.com/owner/repo/-/tree/abc", url);
    }

    [Theory]
    [InlineData("https://www.gitlab.com/owner/repo", "https://gitlab.com/owner/repo/-/tree/abc")]
    [InlineData("https://www.gitlab.com:443/owner/repo.git/", "https://gitlab.com/owner/repo/-/tree/abc")]
    [InlineData("https://www.gitlab.com:8443/owner/repo", "https://www.gitlab.com:8443/owner/repo/-/tree/abc")]
    [InlineData("https://www.gitlab.example.com/owner/repo", "https://www.gitlab.example.com/owner/repo/-/tree/abc")]
    public void GitLab_GetSourceUrl_NormalizesPublicHostAliasOnly(string repository, string expected)
    {
        var provider = CreateGitLabProvider();
        Assert.Equal(expected, provider.GetSourceUrl(repository, "abc", null));
    }

    // ── Factory ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://github.com/owner/repo", typeof(GitHubHostingProvider))]
    [InlineData("https://gitlab.com/owner/repo", typeof(GitLabHostingProvider))]
    public void Factory_ReturnsCorrectProvider(string url, Type expectedType)
    {
        var factory = CreateFactory();
        var provider = factory.GetProvider(url);
        Assert.NotNull(provider);
        Assert.IsType(expectedType, provider);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://bitbucket.org/owner/repo")]
    public void Factory_ReturnsNull_ForUnsupported(string? url)
    {
        var factory = CreateFactory();
        var provider = factory.GetProvider(url);
        Assert.Null(provider);
    }

    // ── PublishedPlugin provider-agnostic methods ─────────────────────

    [Fact]
    public void PublishedPlugin_GetSourceUrl_GitHub()
    {
        var factory = CreateFactory();
        var plugin = new PublishedPlugin
        {
            BuildInfo = JObject.FromObject(new
            {
                gitRepository = "https://github.com/owner/repo",
                gitCommit = "abc123",
                pluginDir = "Plugins/MyPlugin"
            })
        };
        var url = plugin.GetSourceUrl(factory);
        Assert.Equal("https://github.com/owner/repo/tree/abc123/Plugins/MyPlugin", url);
    }

    [Fact]
    public void PublishedPlugin_GetSourceUrl_GitLab()
    {
        var factory = CreateFactory();
        var plugin = new PublishedPlugin
        {
            BuildInfo = JObject.FromObject(new
            {
                gitRepository = "https://gitlab.com/group/repo",
                gitCommit = "def456",
                pluginDir = "src/Plugin"
            })
        };
        var url = plugin.GetSourceUrl(factory);
        Assert.Equal("https://gitlab.com/group/repo/-/tree/def456/src/Plugin", url);
    }

    [Fact]
    public void PublishedPlugin_GetOwnerName_GitHub()
    {
        var factory = CreateFactory();
        var plugin = new PublishedPlugin
        {
            BuildInfo = JObject.FromObject(new
            {
                gitRepository = "https://github.com/NicolasDorier/btcpayserver"
            })
        };
        Assert.Equal("NicolasDorier", plugin.GetOwnerName(factory));
    }

    [Fact]
    public void PublishedPlugin_GetOwnerName_GitLab_NestedGroup()
    {
        var factory = CreateFactory();
        var plugin = new PublishedPlugin
        {
            BuildInfo = JObject.FromObject(new
            {
                gitRepository = "https://gitlab.com/group/subgroup/repo"
            })
        };
        Assert.Equal("group/subgroup", plugin.GetOwnerName(factory));
    }

    [Fact]
    public void PublishedPlugin_GetOwnerProfileUrl_GitHub()
    {
        var factory = CreateFactory();
        var plugin = new PublishedPlugin
        {
            BuildInfo = JObject.FromObject(new
            {
                gitRepository = "https://github.com/Kukks/btcpayserver"
            })
        };
        Assert.Equal("https://github.com/Kukks", plugin.GetOwnerProfileUrl(factory));
    }

    [Fact]
    public void PublishedPlugin_GetOwnerProfileUrl_GitLab()
    {
        var factory = CreateFactory();
        var plugin = new PublishedPlugin
        {
            BuildInfo = JObject.FromObject(new
            {
                gitRepository = "https://gitlab.com/mygroup/myrepo"
            })
        };
        Assert.Equal("https://gitlab.com/mygroup", plugin.GetOwnerProfileUrl(factory));
    }

    [Fact]
    public void PublishedPlugin_GetSourceUrl_NullBuildInfo()
    {
        var factory = CreateFactory();
        var plugin = new PublishedPlugin { BuildInfo = null };
        Assert.Null(plugin.GetSourceUrl(factory));
    }

    // ── PluginController.GetUrl backward compatibility ────────────────

    [Fact]
    public void PluginController_GetUrl_GitHub_WithFactory()
    {
        var factory = CreateFactory();
        var buildInfo = new BuildInfo
        {
            GitRepository = "https://github.com/Kukks/btcpayserver",
            GitCommit = "abc123",
            PluginDir = "Plugins/AOPP"
        };
        var url = Controllers.PluginController.GetUrl(buildInfo, factory);
        Assert.Equal("https://github.com/Kukks/btcpayserver/tree/abc123/Plugins/AOPP", url);
    }

    [Fact]
    public void PluginController_GetUrl_GitLab_WithFactory()
    {
        var factory = CreateFactory();
        var buildInfo = new BuildInfo
        {
            GitRepository = "https://gitlab.com/group/repo",
            GitCommit = "def456",
            PluginDir = "src/Plugin"
        };
        var url = Controllers.PluginController.GetUrl(buildInfo, factory);
        Assert.Equal("https://gitlab.com/group/repo/-/tree/def456/src/Plugin", url);
    }

    [Theory]
    [InlineData("Plugins/AOPP", "Plugins/AOPP")]
    [InlineData("Plugins/C#/Example", "Plugins/C%23/Example")]
    public void PluginController_GetUrl_GitAtUrl_WithoutFactory(string directory, string expectedPath)
    {
        // Backward compat: no factory, git@ URL should still work
        var buildInfo = new BuildInfo
        {
            GitRepository = "git@github.com:Kukks/btcpayserver.git",
            GitCommit = "abc123",
            PluginDir = directory
        };
        var url = Controllers.PluginController.GetUrl(buildInfo);
        Assert.Equal($"https://github.com/Kukks/btcpayserver/tree/abc123/{expectedPath}", url);
    }

    [Fact]
    public void PluginController_GetUrl_NullBuildInfo()
    {
        var factory = CreateFactory();
        Assert.Null(Controllers.PluginController.GetUrl(null, factory));
    }

    [Fact]
    public void PluginController_GetUrl_UnsupportedProvider_WithoutFactory()
    {
        var buildInfo = new BuildInfo
        {
            GitRepository = "https://bitbucket.org/owner/repo",
            GitCommit = "abc123"
        };
        Assert.Null(Controllers.PluginController.GetUrl(buildInfo));
    }

    // ── Self-hosted / port preservation ─────────────────────────────

    [Fact]
    public void PublishedPlugin_GetOwnerProfileUrl_PreservesPort()
    {
        var httpFactory = new TestHttpClientFactory();
        var gitlabProvider = new GitLabHostingProvider(httpFactory, new[] { "gitlab.example.com" });
        var factory = new GitHostingProviderFactory(new IGitHostingProvider[] { gitlabProvider });
        var plugin = new PublishedPlugin
        {
            BuildInfo = JObject.FromObject(new
            {
                gitRepository = "https://gitlab.example.com:8443/group/repo"
            })
        };
        Assert.Equal("https://gitlab.example.com:8443/group", plugin.GetOwnerProfileUrl(factory));
    }

    [Fact]
    public void GitLab_GetSourceUrl_PreservesPort()
    {
        var provider = CreateGitLabProvider(additionalHosts: new[] { "gitlab.example.com" });
        var url = provider.GetSourceUrl(
            "https://gitlab.example.com:8443/group/repo",
            "abc123",
            "src/Plugin");
        Assert.Equal("https://gitlab.example.com:8443/group/repo/-/tree/abc123/src/Plugin", url);
    }

    // ── GitHub ExtractOwnerRepo .git handling ─────────────────────────

    [Fact]
    public void GitHub_GetSourceUrl_RepoNameContainsDotGit()
    {
        var provider = CreateGitHubProvider();
        var url = provider.GetSourceUrl(
            "https://github.com/owner/my.gitrepo",
            "abc123",
            null);
        Assert.Equal("https://github.com/owner/my.gitrepo/tree/abc123", url);
    }

    [Fact]
    public void GitHub_ParseRepository_RepoNameContainsDotGit()
    {
        var provider = CreateGitHubProvider();
        var result = provider.ParseRepository("https://github.com/owner/my.gitrepo");
        Assert.NotNull(result);
        Assert.Equal("owner", result.Value.Owner);
        Assert.Equal("my.gitrepo", result.Value.RepoName);
    }

    // ── GitLab avatar resolution ─────────────────────────────────────

    [Fact]
    public async Task GitLab_GetContributors_ResolvesAvatarFromEmail()
    {
        var commitsJson = JArray.FromObject(new[]
        {
            new { author_name = "Alice", author_email = "alice@example.com" },
            new { author_name = "Alice", author_email = "alice@example.com" },
            new { author_name = "Bob", author_email = "bob@example.com" }
        }).ToString();

        var handler = new FakeHttpHandler(new Dictionary<string, (HttpStatusCode, string)>
        {
            ["projects/owner%2Frepo/repository/commits?per_page=100&page=1"] =
                (HttpStatusCode.OK, commitsJson),
            ["avatar?email=alice%40example.com&size=48"] =
                (HttpStatusCode.OK, """{"avatar_url":"https://gitlab.com/uploads/-/alice.png"}"""),
            ["avatar?email=bob%40example.com&size=48"] =
                (HttpStatusCode.OK, """{"avatar_url":"https://gitlab.com/uploads/-/bob.png"}""")
        });

        var provider = CreateGitLabProvider(handler: handler);
        var contributors = await provider.GetContributorsAsync("https://gitlab.com/owner/repo", "");

        Assert.Equal(2, contributors.Count);

        var alice = contributors.First(c => c.Login == "Alice");
        Assert.Equal("https://gitlab.com/uploads/-/alice.png", alice.AvatarUrl);
        Assert.Equal(2, alice.Contributions);

        var bob = contributors.First(c => c.Login == "Bob");
        Assert.Equal("https://gitlab.com/uploads/-/bob.png", bob.AvatarUrl);
        Assert.Equal(1, bob.Contributions);
    }

    [Fact]
    public async Task GitLab_GetContributors_AvatarEndpointFails_StillReturnsContributors()
    {
        var commitsJson = JArray.FromObject(new[]
        {
            new { author_name = "Alice", author_email = "alice@example.com" }
        }).ToString();

        var handler = new FakeHttpHandler(new Dictionary<string, (HttpStatusCode, string)>
        {
            ["projects/owner%2Frepo/repository/commits?per_page=100&page=1"] =
                (HttpStatusCode.OK, commitsJson),
            // avatar endpoint returns 500
            ["avatar?email=alice%40example.com&size=48"] =
                (HttpStatusCode.InternalServerError, "")
        });

        var provider = CreateGitLabProvider(handler: handler);
        var contributors = await provider.GetContributorsAsync("https://gitlab.com/owner/repo", "");

        var alice = Assert.Single(contributors);
        Assert.Equal("Alice", alice.Login);
        Assert.Null(alice.AvatarUrl); // gracefully null
    }

    [Fact]
    public async Task GitLab_GetContributors_NoEmail_SkipsAvatarResolution()
    {
        var commitsJson = JArray.FromObject(new[]
        {
            new { author_name = "NoEmail", author_email = (string?)null }
        }).ToString();

        var handler = new FakeHttpHandler(new Dictionary<string, (HttpStatusCode, string)>
        {
            ["projects/owner%2Frepo/repository/commits?per_page=100&page=1"] =
                (HttpStatusCode.OK, commitsJson)
            // no avatar endpoint registered — would throw if called
        });

        var provider = CreateGitLabProvider(handler: handler);
        var contributors = await provider.GetContributorsAsync("https://gitlab.com/owner/repo", "");

        var c = Assert.Single(contributors);
        Assert.Equal("NoEmail", c.Login);
        Assert.Null(c.AvatarUrl);
    }

    // ── GitLab Users API resolution ───────────────────────────────────

    [Fact]
    public async Task GitLab_GetContributors_ResolvesUserViaPublicEmail()
    {
        var commitsJson = JArray.FromObject(new[]
        {
            new { author_name = "Alice Commit", author_email = "alice@example.com" }
        }).ToString();

        var userJson = JArray.FromObject(new[]
        {
            new
            {
                username = "alice_gitlab",
                web_url = "https://gitlab.com/alice_gitlab",
                avatar_url = "https://gitlab.com/uploads/-/alice.png"
            }
        }).ToString();

        var handler = new FakeHttpHandler(new Dictionary<string, (HttpStatusCode, string)>
        {
            ["projects/owner%2Frepo/repository/commits?per_page=100&page=1"] =
                (HttpStatusCode.OK, commitsJson),
            ["users?public_email=alice%40example.com"] =
                (HttpStatusCode.OK, userJson)
        });

        var provider = CreateGitLabProvider(handler: handler);
        var contributors = await provider.GetContributorsAsync("https://gitlab.com/owner/repo", "");

        var alice = Assert.Single(contributors);
        Assert.Equal("alice_gitlab", alice.Login); // uses canonical username
        Assert.Equal("https://gitlab.com/alice_gitlab", alice.HtmlUrl);
        Assert.Equal("https://gitlab.com/uploads/-/alice.png", alice.AvatarUrl);
    }

    [Fact]
    public async Task GitLab_GetContributors_FallsBackToSearchWhenPublicEmailEmpty()
    {
        var commitsJson = JArray.FromObject(new[]
        {
            new { author_name = "Bob Commit", author_email = "bob@example.com" }
        }).ToString();

        var userJson = JArray.FromObject(new[]
        {
            new
            {
                username = "bob_gitlab",
                web_url = "https://gitlab.com/bob_gitlab",
                avatar_url = "https://gitlab.com/uploads/-/bob.png"
            }
        }).ToString();

        var handler = new FakeHttpHandler(new Dictionary<string, (HttpStatusCode, string)>
        {
            ["projects/owner%2Frepo/repository/commits?per_page=100&page=1"] =
                (HttpStatusCode.OK, commitsJson),
            // public_email returns empty (user hasn't made email public)
            ["users?public_email=bob%40example.com"] =
                (HttpStatusCode.OK, "[]"),
            // search returns a single match
            ["users?search=bob%40example.com"] =
                (HttpStatusCode.OK, userJson)
        });

        var provider = CreateGitLabProvider(handler: handler);
        var contributors = await provider.GetContributorsAsync("https://gitlab.com/owner/repo", "");

        var bob = Assert.Single(contributors);
        Assert.Equal("bob_gitlab", bob.Login);
        Assert.Equal("https://gitlab.com/bob_gitlab", bob.HtmlUrl);
        Assert.Equal("https://gitlab.com/uploads/-/bob.png", bob.AvatarUrl);
    }

    [Fact]
    public async Task GitLab_GetContributors_SearchAmbiguous_FallsBackToAvatarOnly()
    {
        var commitsJson = JArray.FromObject(new[]
        {
            new { author_name = "Carol Commit", author_email = "carol@example.com" }
        }).ToString();

        // Two matches — ambiguous, should be rejected
        var ambiguousJson = JArray.FromObject(new[]
        {
            new { username = "carol1", web_url = "https://gitlab.com/carol1", avatar_url = "https://gitlab.com/carol1.png" },
            new { username = "carol2", web_url = "https://gitlab.com/carol2", avatar_url = "https://gitlab.com/carol2.png" }
        }).ToString();

        var handler = new FakeHttpHandler(new Dictionary<string, (HttpStatusCode, string)>
        {
            ["projects/owner%2Frepo/repository/commits?per_page=100&page=1"] =
                (HttpStatusCode.OK, commitsJson),
            ["users?public_email=carol%40example.com"] =
                (HttpStatusCode.OK, "[]"),
            ["users?search=carol%40example.com"] =
                (HttpStatusCode.OK, ambiguousJson),
            ["avatar?email=carol%40example.com&size=48"] =
                (HttpStatusCode.OK, """{"avatar_url":"https://gitlab.com/uploads/-/carol_gravatar.png"}""")
        });

        var provider = CreateGitLabProvider(handler: handler);
        var contributors = await provider.GetContributorsAsync("https://gitlab.com/owner/repo", "");

        var carol = Assert.Single(contributors);
        // Name stays as commit author since we couldn't resolve unambiguously
        Assert.Equal("Carol Commit", carol.Login);
        // No profile URL since we couldn't resolve
        Assert.Null(carol.HtmlUrl);
        // But avatar came through via the /avatar fallback
        Assert.Equal("https://gitlab.com/uploads/-/carol_gravatar.png", carol.AvatarUrl);
    }

    [Fact]
    public async Task GitLab_GetContributors_NoUserMatch_AllFallbacksFail_LeavesNull()
    {
        var commitsJson = JArray.FromObject(new[]
        {
            new { author_name = "Ghost", author_email = "ghost@example.com" }
        }).ToString();

        var handler = new FakeHttpHandler(new Dictionary<string, (HttpStatusCode, string)>
        {
            ["projects/owner%2Frepo/repository/commits?per_page=100&page=1"] =
                (HttpStatusCode.OK, commitsJson),
            ["users?public_email=ghost%40example.com"] = (HttpStatusCode.OK, "[]"),
            ["users?search=ghost%40example.com"] = (HttpStatusCode.OK, "[]"),
            // avatar endpoint returns 500
            ["avatar?email=ghost%40example.com&size=48"] = (HttpStatusCode.InternalServerError, "")
        });

        var provider = CreateGitLabProvider(handler: handler);
        var contributors = await provider.GetContributorsAsync("https://gitlab.com/owner/repo", "");

        var ghost = Assert.Single(contributors);
        Assert.Equal("Ghost", ghost.Login); // original commit author name
        Assert.Null(ghost.HtmlUrl);
        Assert.Null(ghost.AvatarUrl);
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private static GitHubHostingProvider CreateGitHubProvider()
    {
        var factory = new TestHttpClientFactory();
        return new GitHubHostingProvider(factory);
    }

    private static GitLabHostingProvider CreateGitLabProvider(
        IEnumerable<string>? additionalHosts = null,
        FakeHttpHandler? handler = null)
    {
        var factory = handler != null
            ? new FakeHttpClientFactory(handler)
            : (IHttpClientFactory)new TestHttpClientFactory();
        return new GitLabHostingProvider(factory, additionalHosts);
    }

    private static GitHostingProviderFactory CreateFactory()
    {
        var httpFactory = new TestHttpClientFactory();
        var providers = new IGitHostingProvider[]
        {
            new GitHubHostingProvider(httpFactory),
            new GitLabHostingProvider(httpFactory)
        };
        return new GitHostingProviderFactory(providers);
    }

    private class TestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private class FakeHttpClientFactory : IHttpClientFactory
    {
        private readonly FakeHttpHandler _handler;
        public FakeHttpClientFactory(FakeHttpHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name)
        {
            return new HttpClient(_handler)
            {
                BaseAddress = new Uri("https://gitlab.com/api/v4/")
            };
        }
    }

    private class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _responses;

        public FakeHttpHandler(Dictionary<string, (HttpStatusCode, string)> responses)
        {
            _responses = responses;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Match on the path+query relative to the base address
            var key = request.RequestUri!.PathAndQuery.TrimStart('/');
            // Strip the base path prefix (e.g., "/api/v4/")
            const string prefix = "api/v4/";
            if (key.StartsWith(prefix))
                key = key[prefix.Length..];

            if (_responses.TryGetValue(key, out var resp))
            {
                return Task.FromResult(new HttpResponseMessage(resp.Status)
                {
                    Content = new StringContent(resp.Body)
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
