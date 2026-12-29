using System.Collections.Generic;
using AnSAM.Services;
using Xunit;

namespace AnSAM.Tests
{
    public class CoverLoadPlanTests
    {
        [Theory]
        [InlineData("tchinese", "tchinese,english", "tchinese", CoverPass.None)]
        [InlineData("tchinese", "english", "english", CoverPass.ReplaceEnglish)]
        [InlineData("tchinese", "", null, CoverPass.LoadMissing)]
        [InlineData("tchinese", "japanese", null, CoverPass.LoadMissing)]
        [InlineData("english", "english", "english", CoverPass.None)]
        [InlineData("english", "", null, CoverPass.LoadMissing)]
        public void Create_PicksTheCachedCoverAndOneLaterPass(string language, string cached, string? shown, CoverPass pass)
        {
            var languages = new HashSet<string>(cached.Split(','));

            var plan = CoverLoadPlan.Create(language, l => languages.Contains(l) ? l : null);

            Assert.Equal(new CoverLoadPlan(shown, pass), plan);
        }
    }
}
