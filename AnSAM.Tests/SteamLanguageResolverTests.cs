using System.Globalization;
using CommonUtilities;
using Xunit;

public class SteamLanguageResolverTests
{
    [Theory]
    [InlineData("ar", "arabic")]
    [InlineData("pt-BR", "brazilian")]
    [InlineData("bg", "bulgarian")]
    [InlineData("cs", "czech")]
    [InlineData("da", "danish")]
    [InlineData("nl", "dutch")]
    [InlineData("fi", "finnish")]
    [InlineData("fr", "french")]
    [InlineData("de", "german")]
    [InlineData("el", "greek")]
    [InlineData("hu", "hungarian")]
    [InlineData("id", "indonesian")]
    [InlineData("it", "italian")]
    [InlineData("ja", "japanese")]
    [InlineData("ko", "korean")]
    [InlineData("es-419", "latam")]
    [InlineData("no", "norwegian")]
    [InlineData("pl", "polish")]
    [InlineData("pt-PT", "portuguese")]
    [InlineData("ro", "romanian")]
    [InlineData("ru", "russian")]
    [InlineData("zh-CN", "schinese")]
    [InlineData("es", "spanish")]
    [InlineData("sv", "swedish")]
    [InlineData("th", "thai")]
    [InlineData("tr", "turkish")]
    [InlineData("uk", "ukrainian")]
    [InlineData("vi", "vietnamese")]
    [InlineData("zh-TW", "tchinese")]
    [InlineData("zh-HK", "tchinese")]
    [InlineData("zh", "tchinese")]
    [InlineData("zh-MO", "tchinese")]
    [InlineData("zh-Hant-TW", "tchinese")]
    [InlineData("zh-SG", "schinese")]
    [InlineData("zh-Hans", "schinese")]
    [InlineData("zh-Hans-CN", "schinese")]
    [InlineData("es-ES", "spanish")]
    [InlineData("es-MX", "latam")]
    public void GetSteamLanguage_ReturnsExpectedLanguage(string cultureName, string expected)
    {
        var culture = new CultureInfo(cultureName);
        var language = SteamLanguageResolver.GetSteamLanguage(culture);
        Assert.Equal(expected, language);
    }

    [Fact]
    public void GetSteamLanguage_UnknownCulture_FallsBackToEnglish()
    {
        var culture = new CultureInfo("fa");
        var language = SteamLanguageResolver.GetSteamLanguage(culture);
        Assert.Equal("english", language);
    }

    [Fact]
    public void GetSteamLanguage_UsesCurrentUICulture()
    {
        SteamLanguageResolver.OverrideLanguage = null;
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("es-419");
            var language = SteamLanguageResolver.GetSteamLanguage();
            Assert.Equal("latam", language);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void Override_WinsUntilItIsBlank()
    {
        try
        {
            SteamLanguageResolver.OverrideLanguage = "thai";
            Assert.Equal("thai", SteamLanguageResolver.GetSteamLanguage());

            SteamLanguageResolver.OverrideLanguage = "  ";
            Assert.Null(SteamLanguageResolver.OverrideLanguage);
        }
        finally
        {
            SteamLanguageResolver.OverrideLanguage = null;
        }
    }

    [Fact]
    public void EveryWindowsCulture_GivesALanguageTheAppOffers() =>
        Assert.All(CultureInfo.GetCultures(CultureTypes.AllCultures), culture =>
            Assert.Contains(SteamLanguageResolver.GetSteamLanguage(culture), SteamLanguageResolver.SupportedLanguages));
}
