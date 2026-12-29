using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using CommonUtilities;
using Xunit;

public class ImageFailureTrackingServiceTests
{
    [Fact]
    public void CleanupOldRecords_RemovesOnlyRecordsOlderThan30Days()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var tracker = new ImageFailureTrackingService(tempDir);

        try
        {
            tracker.RecordFailedDownload(1, "english", failedAt: DateTime.UtcNow.AddDays(-31));
            tracker.RecordFailedDownload(2, "english", failedAt: DateTime.UtcNow.AddDays(-31));
            tracker.RecordFailedDownload(2, "tchinese", failedAt: DateTime.UtcNow.AddDays(-29));

            tracker.CleanupOldRecords();

            var record = Assert.Single(tracker.GetFailedRecords());
            Assert.Equal((2, "tchinese"), (record.AppId, record.Language));
            Assert.Single(XDocument.Load(tracker.GetXmlFilePath()).Root!.Elements("Game"));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void FailureCount_IncrementsOnEachFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var tracker = new ImageFailureTrackingService(tempDir);
        var appId = Random.Shared.Next(800001, 900000);

        try
        {
            // First failure
            tracker.RecordFailedDownload(appId, "tchinese", "TestGame1");
            var records = tracker.GetFailedRecords();
            Assert.Contains(records, r => r.AppId == appId && r.Language == "tchinese");

            // Read XML to check FailureCount
            var doc = XDocument.Load(tracker.GetXmlFilePath());
            var failureCount = (int?)doc.Root?.Elements("Game")
                .FirstOrDefault(g => (int?)g.Attribute("AppId") == appId)?
                .Elements("Language")
                .FirstOrDefault(l => l.Attribute("Code")?.Value == "tchinese")?
                .Attribute("FailureCount");
            Assert.Equal(1, failureCount);

            // Second failure
            tracker.RecordFailedDownload(appId, "tchinese", "TestGame1");
            doc = XDocument.Load(tracker.GetXmlFilePath());
            failureCount = (int?)doc.Root?.Elements("Game")
                .FirstOrDefault(g => (int?)g.Attribute("AppId") == appId)?
                .Elements("Language")
                .FirstOrDefault(l => l.Attribute("Code")?.Value == "tchinese")?
                .Attribute("FailureCount");
            Assert.Equal(2, failureCount);

            // Third failure
            tracker.RecordFailedDownload(appId, "tchinese", "TestGame1");
            doc = XDocument.Load(tracker.GetXmlFilePath());
            failureCount = (int?)doc.Root?.Elements("Game")
                .FirstOrDefault(g => (int?)g.Attribute("AppId") == appId)?
                .Elements("Language")
                .FirstOrDefault(l => l.Attribute("Code")?.Value == "tchinese")?
                .Attribute("FailureCount");
            Assert.Equal(3, failureCount);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ExponentialBackoff_WorksCorrectly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var tracker = new ImageFailureTrackingService(tempDir);
        var appId = Random.Shared.Next(900001, 1000000);

        try
        {
            // First failure - should skip for 10 minutes (failure count = 1)
            var firstFailTime = DateTime.Now.AddMinutes(-8);
            tracker.RecordFailedDownload(appId, "japanese", "TestGame2", firstFailTime);
            Assert.True(tracker.ShouldSkipDownload(appId, "japanese")); // 8 分鐘前失敗，還在 10 分鐘退避期內

            // Simulate 11 minutes passed - should allow retry (still failure count = 1, backoff = 10 min)
            var elevenMinutesAgo = DateTime.Now.AddMinutes(-11);
            // Manually update the LastFailed time without incrementing failure count
            var doc = XDocument.Load(tracker.GetXmlFilePath());
            var languageElement = doc.Root?.Elements("Game")
                .FirstOrDefault(g => (int?)g.Attribute("AppId") == appId)?
                .Elements("Language")
                .FirstOrDefault(l => l.Attribute("Code")?.Value == "japanese");
            languageElement?.SetAttributeValue("LastFailed", elevenMinutesAgo.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            doc.Save(tracker.GetXmlFilePath());

            Assert.False(tracker.ShouldSkipDownload(appId, "japanese")); // 11 分鐘前失敗，已超過 10 分鐘

            // Second failure - should skip for 20 minutes (failure count = 2)
            tracker.RecordFailedDownload(appId, "japanese", "TestGame2");
            Assert.True(tracker.ShouldSkipDownload(appId, "japanese")); // 剛失敗，在 20 分鐘退避期內

            // Simulate 25 minutes passed - should allow retry (failure count = 2, backoff = 20 min)
            var twentyFiveMinutesAgo = DateTime.Now.AddMinutes(-25);
            doc = XDocument.Load(tracker.GetXmlFilePath());
            languageElement = doc.Root?.Elements("Game")
                .FirstOrDefault(g => (int?)g.Attribute("AppId") == appId)?
                .Elements("Language")
                .FirstOrDefault(l => l.Attribute("Code")?.Value == "japanese");
            languageElement?.SetAttributeValue("LastFailed", twentyFiveMinutesAgo.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            doc.Save(tracker.GetXmlFilePath());

            Assert.False(tracker.ShouldSkipDownload(appId, "japanese")); // 25 分鐘前失敗，已超過 20 分鐘

            // Third failure - should skip for 40 minutes (failure count = 3)
            tracker.RecordFailedDownload(appId, "japanese", "TestGame2");
            Assert.True(tracker.ShouldSkipDownload(appId, "japanese")); // 剛失敗，在 40 分鐘退避期內
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void SuccessfulDownload_ResetsFailureCount()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var tracker = new ImageFailureTrackingService(tempDir);
        var appId = Random.Shared.Next(1000001, 1100000);

        try
        {
            // Record multiple failures
            tracker.RecordFailedDownload(appId, "korean", "TestGame3");
            tracker.RecordFailedDownload(appId, "korean", "TestGame3");
            tracker.RecordFailedDownload(appId, "korean", "TestGame3");

            var records = tracker.GetFailedRecords();
            Assert.Contains(records, r => r.AppId == appId && r.Language == "korean");

            // Successful download - should remove the record entirely
            tracker.RemoveFailedRecord(appId, "korean");

            records = tracker.GetFailedRecords();
            Assert.DoesNotContain(records, r => r.AppId == appId && r.Language == "korean");

            // Next failure should start from count 1 again
            tracker.RecordFailedDownload(appId, "korean", "TestGame3");
            var doc = XDocument.Load(tracker.GetXmlFilePath());
            var failureCount = (int?)doc.Root?.Elements("Game")
                .FirstOrDefault(g => (int?)g.Attribute("AppId") == appId)?
                .Elements("Language")
                .FirstOrDefault(l => l.Attribute("Code")?.Value == "korean")?
                .Attribute("FailureCount");
            Assert.Equal(1, failureCount);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void BackwardCompatibility_OldRecordsWithoutFailureCount()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var tracker = new ImageFailureTrackingService(tempDir);
        var appId = Random.Shared.Next(1100001, 1200000);

        try
        {
            // Manually create old-style record without FailureCount
            var doc = new XDocument(new XElement("ImageFailures",
                new XElement("Game",
                    new XAttribute("AppId", appId),
                    new XAttribute("GameName", "OldStyleGame"),
                    new XElement("Language",
                        new XAttribute("Code", "english"),
                        new XAttribute("LastFailed", DateTime.Now.AddMinutes(-3).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture))))));
            doc.Save(tracker.GetXmlFilePath());

            // Should default to 0 failure count, which means 5 minute backoff
            // 3 minutes ago is within 5 minutes, so should skip
            Assert.True(tracker.ShouldSkipDownload(appId, "english"));

            // Recording a new failure should add FailureCount = 1
            tracker.RecordFailedDownload(appId, "english", "OldStyleGame");
            doc = XDocument.Load(tracker.GetXmlFilePath());
            var failureCount = (int?)doc.Root?.Elements("Game")
                .FirstOrDefault(g => (int?)g.Attribute("AppId") == appId)?
                .Elements("Language")
                .FirstOrDefault(l => l.Attribute("Code")?.Value == "english")?
                .Attribute("FailureCount");
            Assert.Equal(1, failureCount);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void BackOff_StopsGrowingAtTwoWeeks_EvenForHugeCounts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var tracker = new ImageFailureTrackingService(tempDir);

        try
        {
            void Write(int failureCount, double minutesAgo) => new XDocument(new XElement("ImageFailures",
                new XElement("Game", new XAttribute("AppId", 1),
                    new XElement("Language",
                        new XAttribute("Code", "english"),
                        new XAttribute("LastFailed", DateTime.UtcNow.AddMinutes(-minutesAgo).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
                        new XAttribute("FailureCount", failureCount))))).Save(tracker.GetXmlFilePath());

            // Without the cap, 5 * (1 << count) turns negative for 29, 31 and 61, and is 5 again for 32
            foreach (int count in new[] { 12, 29, 31, 32, 61 })
            {
                Write(count, 20480 - 5);
                Assert.True(tracker.ShouldSkipDownload(1));
                Write(count, 20480 + 5);
                Assert.False(tracker.ShouldSkipDownload(1));
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task TwoTrackersOnOneFile_KeepEachOthersRecords()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());

        try
        {
            // As with AnSAM and MyOwnGames running side by side
            var trackers = new[] { new ImageFailureTrackingService(tempDir), new ImageFailureTrackingService(tempDir) };
            await Task.WhenAll(trackers.Select((tracker, t) => Task.Run(() =>
            {
                for (int i = 0; i < 10; i++) tracker.RecordFailedDownload(100 * (t + 1) + i);
            })));

            Assert.Equal(20, trackers[0].GetFailedRecords().Count);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }
}
