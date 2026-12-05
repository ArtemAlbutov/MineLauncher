using System.IO.Compression;
using System.Net;
using System.Text;
using MineLauncher.Core.Java;

namespace MineLauncher.Core.Tests;

public sealed class JavaManagerTests
{
    [Theory]
    [InlineData("1.8", 8)]
    [InlineData("1.8.9", 8)]
    [InlineData("1.7.10", 8)]
    [InlineData("1.12.2", 8)]
    [InlineData("1.16.5", 8)]
    [InlineData("1.17", 17)]
    [InlineData("1.17.1", 17)]
    [InlineData("1.18.2", 17)]
    [InlineData("1.19.4", 17)]
    [InlineData("1.20.1", 17)]
    [InlineData("1.20.4", 17)]
    [InlineData("1.20.5", 21)]
    [InlineData("1.20.6", 21)]
    [InlineData("1.21", 21)]
    [InlineData("1.21.11", 21)]
    public void RequiredJava_FollowsTheMinecraftVersion(string version, int expected)
        => Assert.Equal(expected, JavaManager.GetRequiredJavaVersion(version));

    [Theory]
    [InlineData("fabric-loader-0.16.9-1.21.1", 21)]
    [InlineData("fabric-loader-0.15.7-1.18.2", 17)]
    [InlineData("neoforge-1.21.1", 21)]
    [InlineData("1.20.1-forge-47.2.20", 17)]
    [InlineData("1.12.2-forge1.12.2-14.23.5.2860", 8)]
    [InlineData("1.20.1-forge1.20.1-47.2.20", 17)]
    public void RequiredJava_ReadsLoaderVersionNames(string version, int expected)
        => Assert.Equal(expected, JavaManager.GetRequiredJavaVersion(version));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("latest")]
    [InlineData("24w14a")]
    [InlineData("1.1984.2")]
    public void RequiredJava_UnknownVersionAssumesModern(string? version)
        => Assert.Equal(21, JavaManager.GetRequiredJavaVersion(version));

    [Fact]
    public void RequiredJava_NeverAsksForAnUnsupportedRuntime()
    {
        foreach (var version in new[] { "1.8", "1.12.2", "1.18.2", "1.21" })
        {
            var major = JavaManager.GetRequiredJavaVersion(version);
            Assert.InRange(major, JavaManager.MinSupportedMajor, JavaManager.MaxSupportedMajor);
        }
    }

    [Fact]
    public async Task EnsureJava_DownloadsAdoptiumJreAndFindsJavaw()
    {
        var root = NewTempDirectory();
        try
        {
            var handler = new StubHandler(_ => ZipResponse(BuildJreZip("jdk-21.0.1+12-jre")));
            using var http = new HttpClient(handler);
            var manager = new JavaManager(http, root);

            var messages = new List<string>();
            var result = await manager.EnsureJavaAsync(21, new CollectingProgress(messages));

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(21, result.MajorVersion);
            Assert.NotNull(result.JavaPath);
            Assert.True(File.Exists(result.JavaPath));
            Assert.Equal("javaw.exe", Path.GetFileName(result.JavaPath));

            // The JRE root, not the wrapping archive folder, is what ends up in java/21.
            Assert.Equal(
                Path.GetFullPath(Path.Combine(root, "21")),
                Path.GetFullPath(Path.GetDirectoryName(Path.GetDirectoryName(result.JavaPath!))!));

            Assert.Contains(handler.Requests, r => r.Contains("/latest/21/ga/windows/x64/jre/hotspot/normal/eclipse"));
            Assert.Contains(messages, m => m.Contains("Java 21"));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task EnsureJava_ReusesAnInstalledRuntime()
    {
        var root = NewTempDirectory();
        try
        {
            // A runtime that is already on disk must be detected without a single network call.
            var bin = Path.Combine(root, "17", "bin");
            Directory.CreateDirectory(bin);
            var javaw = Path.Combine(bin, "javaw.exe");
            await File.WriteAllBytesAsync(javaw, Array.Empty<byte>());

            var handler = new StubHandler(_ => ZipResponse(BuildJreZip("jdk-17.0.9+9-jre")));
            using var http = new HttpClient(handler);
            var manager = new JavaManager(http, root);

            var result = await manager.EnsureJavaAsync(17);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(javaw, result.JavaPath);
            Assert.Empty(handler.Requests);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task EnsureJava_ReportsAdoptiumErrors()
    {
        var root = NewTempDirectory();
        try
        {
            var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            using var http = new HttpClient(handler);
            var manager = new JavaManager(http, root);

            var result = await manager.EnsureJavaAsync(8);

            Assert.False(result.Success);
            Assert.Null(result.JavaPath);
            Assert.Contains("404", result.ErrorMessage);
            Assert.False(Directory.Exists(Path.Combine(root, "8")));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task EnsureJava_RejectsUnsupportedFeatureVersion()
    {
        var root = NewTempDirectory();
        try
        {
            using var http = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("no network expected")));
            var manager = new JavaManager(http, root);

            var result = await manager.EnsureJavaAsync(5);

            Assert.False(result.Success);
            Assert.Contains("не поддерживается", result.ErrorMessage);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private static byte[] BuildJreZip(string rootFolder)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var binary = archive.CreateEntry($"{rootFolder}/bin/javaw.exe");
            using (var writer = new StreamWriter(binary.Open(), Encoding.UTF8))
                writer.Write("fake javaw");

            var legal = archive.CreateEntry($"{rootFolder}/legal/java.base/LICENSE");
            using (var writer = new StreamWriter(legal.Open(), Encoding.UTF8))
                writer.Write("license");
        }

        return buffer.ToArray();
    }

    private static HttpResponseMessage ZipResponse(byte[] bytes)
        => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
        };

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ml-java-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of the temp folder.
        }
    }

    /// <summary>Progress that records synchronously, so assertions never race the thread pool.</summary>
    private sealed class CollectingProgress : IProgress<string>
    {
        private readonly List<string> _messages;

        public CollectingProgress(List<string> messages) => _messages = messages;

        public void Report(string value) => _messages.Add(value);
    }

    /// <summary>Records every requested URL and answers through a callback.</summary>
    private sealed class StubHandler : HttpMessageHandler
    {        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri?.ToString() ?? string.Empty);
            return Task.FromResult(_responder(request));
        }
    }
}
