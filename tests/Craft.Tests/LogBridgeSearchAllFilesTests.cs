using Craft.Configuration;
using Craft.Hosting;
using Craft.Services;

namespace Craft.Tests;

/// <summary>SearchAllFiles must return one timeline across the current and the rotated files.</summary>
[Collection(nameof(LogRedactorTests))] // LogBridge holds one static provider, which LogRedactorTests also sets
public class LogBridgeSearchAllFilesTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(11)] // craft.10.log sorts before craft.2.log as text
    public void SearchAllFiles_ReturnsLinesInTimeOrder_AcrossRotatedFiles(int rotations)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"craft-log-{Guid.NewGuid():N}");
        var provider = new FileLoggerProvider(new FileLoggingSettings { Directory = dir, MaxFileCount = 40 });
        try
        {
            var written = new List<string>();
            for (var i = 0; i <= rotations; i++)
            {
                if (i > 0) provider.ForceRotate();
                foreach (var part in new[] { "a", "b" })
                {
                    written.Add($"2026-01-01T00:00:{i:D2}.000Z [INF] file {i} {part}");
                    provider.WriteLine(written[^1], null);
                }
            }
            provider.Dispose();
            LogBridge.Initialize(provider);
            Assert.Equal(rotations + 1, LogBridge.GetLogFiles().Length);

            string[] Search(int tail, bool newestFirst) =>
                LogBridge.SearchAllFiles(level: "INF", tail: tail, sortNewestFirst: newestFirst)
                    .Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();

            var newestFirst = Enumerable.Reverse(written).ToArray();
            Assert.Equal(written, Search(0, newestFirst: false));
            Assert.Equal(newestFirst, Search(0, newestFirst: true));

            // Reaches into the previous file. The empty line after a file's last newline counts towards the tail.
            var tailed = Search(5, newestFirst: false);
            Assert.InRange(tailed.Length, 3, 5);
            Assert.Equal(written.TakeLast(tailed.Length), tailed);
            tailed = Search(5, newestFirst: true);
            Assert.InRange(tailed.Length, 3, 5);
            Assert.Equal(newestFirst.Take(tailed.Length), tailed);
        }
        finally
        {
            provider.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }
}
