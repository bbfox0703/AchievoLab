using System.Collections.Generic;
using CommonUtilities;
using Xunit;

namespace CommonUtilities.Tests
{
    public class CdnStatsFormatterTests
    {
        private const string Cloudflare = "shared.cloudflare.steamstatic.com";
        private const string Steam = "cdn.steamstatic.com";

        private static string Format(params (string Domain, int Active, bool Blocked, double Rate)[] cdns)
        {
            var stats = new Dictionary<string, (int Active, bool IsBlocked, double SuccessRate)>();
            foreach (var cdn in cdns) stats[cdn.Domain] = (cdn.Active, cdn.Blocked, cdn.Rate);
            return CdnStatsFormatter.FormatCdnStats(stats);
        }

        [Fact]
        public void NoStats_GiveNoText()
        {
            Assert.Equal("", CdnStatsFormatter.FormatCdnStats(null!));
            Assert.Equal("", Format());
        }

        [Fact]
        public void ActiveCdns_AreListedBusiestFirst() =>
            Assert.Equal("CDN: Steam:3 CF:1 (75%)", Format((Cloudflare, 1, false, 0.5), (Steam, 3, false, 1.0)));

        [Fact]
        public void BlockedCdn_IsMarkedEvenWhenIdle() =>
            Assert.Equal("CDN: Steam:2 CF:0🚫 (50%)", Format((Cloudflare, 0, true, 0), (Steam, 2, false, 1.0)));

        [Fact]
        public void IdleCdns_ShowOnlyTheSuccessRate()
        {
            Assert.Equal("CDN OK (100%)", Format((Steam, 0, false, 1.0)));
            Assert.Equal("", Format((Steam, 0, false, 0)));
        }

        [Fact]
        public void UnknownHost_IsNamedByItsFirstPart() =>
            Assert.Equal("images", CdnStatsFormatter.GetShortName("images.example.com"));
    }
}
