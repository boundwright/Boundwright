namespace Boundwright.Integrations.Tests;

/// <summary>
/// The installation token request takes repository names, so the binding has to be reduced to one — or refused.
/// A URL this parser guesses at becomes a token for a repository the run was never bound to. SPEC §18.1.
/// </summary>
public sealed class GitHubRepositoryReferenceTests
{
    [Theory]
    [InlineData("https://github.com/boundwright/boundwright", "boundwright")]
    [InlineData("https://github.com/boundwright/boundwright.git", "boundwright")]
    [InlineData("https://github.com/boundwright/forge.fleet", "forge.fleet")]
    [InlineData("https://github.com/boundwright/boundwright/", "boundwright")]
    public void A_canonical_url_yields_the_repository_name(string url, string expected)
    {
        Assert.Equal(expected, GitHubRepositoryReference.Parse(url)?.Name);
    }

    [Fact]
    public void A_canonical_url_keeps_the_owner_for_repository_paths()
    {
        var repository = GitHubRepositoryReference.Parse("https://github.com/boundwright/boundwright.git");

        Assert.NotNull(repository);
        Assert.Equal("boundwright", repository.Owner);
        Assert.Equal("boundwright/boundwright", repository.FullName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("git@github.com:boundwright/boundwright.git")]
    [InlineData("http://github.com/boundwright/boundwright")]
    [InlineData("https://github.com/boundwright")]
    [InlineData("https://github.com/boundwright/boundwright/tree/main")]
    [InlineData("https://github.com/boundwright/boundwright?x=1")]
    [InlineData("https://github.com/boundwright/boundwright#readme")]
    [InlineData("https://github.com/../boundwright")]
    public void Anything_else_is_refused_rather_than_guessed(string? url)
    {
        Assert.Null(GitHubRepositoryReference.Parse(url));
    }
}
