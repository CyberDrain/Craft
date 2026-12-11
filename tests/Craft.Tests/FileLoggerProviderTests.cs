using System.Text.RegularExpressions;
using Craft.Configuration;
using Craft.Hosting;

namespace Craft.Tests;

public class FileLoggerProviderTests
{
    [Fact]
    public void AFlood_IsBoundedByDroppingLines_AndTheKeptLinesStayInOrder()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"craft-log-{Guid.NewGuid():N}");
        const int Producers = 8, PerProducer = 250_000;
        var provider = new FileLoggerProvider(new FileLoggingSettings { Directory = dir, MaxFileSizeMB = 1000 });
        var maxDepth = 0;
        Parallel.For(0, Producers, new ParallelOptions { MaxDegreeOfParallelism = Producers }, p =>
        {
            for (var i = 0; i < PerProducer; i++)
            {
                provider.WriteLine($"line {p} {i}", null);
                if ((i & 1023) == 0) InterlockedMax(ref maxDepth, provider.QueueDepth);
            }
        });
        // Dispose gives the writer 2 s and then abandons the tail, so let a slow runner drain first.
        SpinWait.SpinUntil(() => provider.QueueDepth == 0, TimeSpan.FromSeconds(60));
        provider.Dispose();

        try
        {
            Assert.True(maxDepth <= FileLoggerProvider.QueueCapacity, $"the log queue held {maxDepth} lines");
            var last = Enumerable.Repeat(-1, Producers).ToArray();
            long kept = 0, dropped = 0;
            foreach (var line in File.ReadLines(Path.Combine(dir, "craft.log")))
            {
                if (Regex.Match(line, @"Dropped (\d+) log lines") is { Success: true } d)
                {
                    dropped += long.Parse(d.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                    continue;
                }
                var m = Regex.Match(line, @"line (\d+) (\d+)$");
                int p = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), i = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(i > last[p], $"producer {p}: line {i} was written after line {last[p]}");
                last[p] = i;
                kept++;
            }
            Assert.True(dropped > 0, "nothing was dropped, so the flood never filled the queue");
            Assert.Equal(Producers * PerProducer, kept + dropped);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AnUnwritableLogFile_WritesToTheFallback_AndMovesItBackAsTheNewestFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"craft-log-{Guid.NewGuid():N}");
        var dir = Path.Combine(root, "logs");
        var fallback = Path.Combine(root, "fallback");
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, "craft.1.log"), ["old"]);
        Directory.CreateDirectory(Path.Combine(dir, "craft.log")); // a directory where the log file goes: every open fails
        var provider = new FileLoggerProvider(new FileLoggingSettings { Directory = dir }, Microsoft.Extensions.Logging.LogLevel.Information, fallback) { ReopenIntervalMs = 0 };
        try
        {
            provider.WriteLine("during", null);
            provider.ForceRotate(); // consumer barrier, and leaves two fallback files to move back
            Assert.Equal(fallback, provider.LogDirectory);
            Directory.Delete(Path.Combine(dir, "craft.log"));
            provider.WriteLine("after", null);
            provider.Dispose();

            Assert.Equal(dir, provider.LogDirectory);
            Assert.Equal(["after"], File.ReadAllLines(Path.Combine(dir, "craft.log")));
            Assert.Equal(["during"], File.ReadAllLines(Path.Combine(dir, "craft.1.log")));
            Assert.Equal(["old"], File.ReadAllLines(Path.Combine(dir, "craft.3.log")));
            Assert.Empty(Directory.GetFiles(fallback));
        }
        finally
        {
            provider.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        for (var seen = Volatile.Read(ref target); value > seen; seen = Volatile.Read(ref target))
            if (Interlocked.CompareExchange(ref target, value, seen) == seen) return;
    }
}
