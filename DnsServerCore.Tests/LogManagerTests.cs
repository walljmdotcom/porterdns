using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests;

public sealed class LogManagerTests
{
    /// <summary>
    /// Every entry written before the log is disposed is in the file, the last ones included. Repeated, since the
    /// entries lost were the few still being written when the file closed.
    /// </summary>
    [Fact]
    public async Task Dispose_WritesEveryQueuedEntryBeforeClosingTheFile()
    {
        const int Entries = 200;

        for (int round = 0; round < 20; round++)
        {
            using ConfigFolder folder = new();
            string logFolder;

            await using (LogManager log = new(false, folder.Path))
            {
                log.LoggingType = LoggingType.File;
                logFolder = log.LogFolderAbsolutePath;

                for (int i = 0; i < Entries; i++)
                    log.Write("entry " + i + ".");
            }

            string text = string.Concat(Directory.GetFiles(logFolder, "*.log").Select(File.ReadAllText));
            int written = Enumerable.Range(0, Entries).Count(i => text.Contains("entry " + i + ".", StringComparison.Ordinal));
            Assert.Equal(Entries, written);
        }
    }
}
