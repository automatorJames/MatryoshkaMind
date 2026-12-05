using MatryoshkaMind.Core;

namespace MatryoshkaMind.Tests;

public class RemoteAccessTests
{
    [Fact]
    public void Password_hash_verifies_only_the_same_password()
    {
        var hash = RemoteAccess.HashPassword("correct horse battery");
        Assert.True(RemoteAccess.VerifyPassword("correct horse battery", hash));
        Assert.False(RemoteAccess.VerifyPassword("correct horse batterY", hash));
        Assert.False(RemoteAccess.VerifyPassword("", hash));
        Assert.NotEqual(hash, RemoteAccess.HashPassword("correct horse battery")); // salted
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("pbkdf2-sha256$x$y$z")]
    [InlineData("pbkdf2-sha256$1000$!!!$???")]
    public void A_missing_or_malformed_hash_never_verifies(string stored) =>
        Assert.False(RemoteAccess.VerifyPassword("anything at all", stored));

    [Theory]
    [InlineData("/s/abc?x=1", "/s/abc?x=1")]
    [InlineData("/settings", "/settings")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("/redirect?to=https://evil.example", "/")]
    public void Sign_in_returns_only_to_a_path_on_this_site(string? r, string expected) =>
        Assert.Equal(expected, RemoteAccess.SafeReturn(r));

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("matryoshka.goofy.tools", false)]
    [InlineData("localhost.evil.example", false)]
    [InlineData("", false)]
    public void The_local_port_answers_only_to_localhost_names(string host, bool ok) =>
        Assert.Equal(ok, RemoteAccess.IsLocalHostName(host));
}
