using Microsoft.Extensions.Logging;
using Pim.Core.Exceptions;
using Pim.Module.Files.Services;
using Xunit;

namespace Pim.UnitTests.Files;

public class FileLinkSecurityTests
{
    [Fact]
    public void AcceptsHttpsWithoutEchoingQuery()
    {
        var link = FileLinkSecurity.EnsureSecure(
            "https://download.example.com/file?sig=SECRET-SIGNATURE",
            "onedrive",
            "下载直链",
            allowRelative: false);

        Assert.Equal("https://download.example.com/file?sig=SECRET-SIGNATURE", link);
    }

    [Theory]
    [InlineData("http://download.example.com/file?sig=SECRET-SIGNATURE")]
    [InlineData("not-a-url?sig=SECRET-SIGNATURE")]
    [InlineData("javascript:alert(1)")]
    public void RejectsInsecureAbsoluteLinks(string url)
    {
        var error = Assert.Throws<DomainException>(() => FileLinkSecurity.EnsureSecure(
            url, "onedrive", "下载直链", allowRelative: false));

        Assert.Equal(FileLinkSecurity.InsecureLinkCode, error.ErrorCode);
        Assert.Contains("HTTPS", error.Message);
        Assert.DoesNotContain("SECRET-SIGNATURE", error.Message);
    }

    [Fact]
    public void RejectsCredentialsInLink()
    {
        var error = Assert.Throws<DomainException>(() => FileLinkSecurity.EnsureSecure(
            "https://user:password@download.example.com/file",
            "onedrive",
            "预览",
            allowRelative: false));

        Assert.Equal(FileLinkSecurity.InsecureLinkCode, error.ErrorCode);
        Assert.Contains("账号或密码", error.Message);
    }

    [Fact]
    public void RelativeLinkIsOnlyAllowedForBuiltinLocalStorage()
    {
        Assert.Equal(
            "/api/v1/files/local/content?ticket=t",
            FileLinkSecurity.EnsureSecure(
                "/api/v1/files/local/content?ticket=t", "local", "缩略图", allowRelative: true));

        var error = Assert.Throws<DomainException>(() => FileLinkSecurity.EnsureSecure(
            "/api/v1/files/local/content?ticket=t", "onedrive", "缩略图", allowRelative: false));
        Assert.Equal(FileLinkSecurity.InsecureLinkCode, error.ErrorCode);
    }

    [Theory]
    [InlineData("//evil.example.com/collect")]
    [InlineData("/\\evil.example.com/collect")]
    public void ProtocolRelativePaths_AreNeverTreatedAsSameOrigin(string url)
    {
        var error = Assert.Throws<DomainException>(() => FileLinkSecurity.EnsureSecure(
            url, "local", "下载直链", allowRelative: true));

        Assert.Equal(FileLinkSecurity.InsecureLinkCode, error.ErrorCode);
    }

    [Fact]
    public void RejectionLogsHostAndPhaseButNotSignedParameters()
    {
        var logger = new CapturingLogger();

        var error = Assert.Throws<DomainException>(() => FileLinkSecurity.EnsureSecure(
            "http://download.example.com/file?sig=SECRET-SIGNATURE",
            "onedrive",
            "预览",
            allowRelative: false,
            logger));

        Assert.Equal(FileLinkSecurity.InsecureLinkCode, error.ErrorCode);
        var log = Assert.Single(logger.Messages);
        Assert.Contains("onedrive", log);
        Assert.Contains("预览", log);
        Assert.Contains("download.example.com", log);
        Assert.DoesNotContain("SECRET-SIGNATURE", log);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
