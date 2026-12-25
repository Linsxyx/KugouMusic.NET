using KaMusic.Cli.Services;

namespace KaMusic.Cli.Tests;

public sealed class TerminalUpdateServiceTests
{
    [Theory]
    [InlineData("1.0.1", "1.0.0", 1)]
    [InlineData("1.0.0", "1.0.0", 0)]
    [InlineData("1.0.0", "1.0.1", -1)]
    [InlineData("1.0.0", "1.0.0-beta.1", 1)]
    [InlineData("1.0.0-beta.1", "1.0.0", -1)]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2", 1)]
    [InlineData("1.0.0-rc.1", "1.0.0-beta.9", 1)]
    [InlineData("v2.3.4", "2.3.4+build.42", 0)]
    public void CompareSemVerRespectsPrereleasePrecedence(string a, string b, int expectedSign)
    {
        var actual = TerminalUpdateService.CompareSemVer(a, b);
        Assert.Equal(expectedSign, Math.Sign(actual));
    }

    [Fact]
    public void DetectInstallSourceDistinguishesNpmAndStandalone()
    {
        Assert.Equal(
            CliInstallSource.NpmWrapper,
            TerminalUpdateService.DetectInstallSource(npmWrapperEnv: "1", processPath: "/usr/local/bin/kamusic"));

        Assert.Equal(
            CliInstallSource.NpmDirect,
            TerminalUpdateService.DetectInstallSource(
                npmWrapperEnv: "",
                processPath: "/opt/homebrew/lib/node_modules/@linsxyx/kamusic-darwin-arm64/bin/kamusic"));

        Assert.Equal(
            CliInstallSource.Standalone,
            TerminalUpdateService.DetectInstallSource(
                npmWrapperEnv: "",
                processPath: "/Users/test/Downloads/kamusic"));
    }
}
