using CommonUtilities;
using Xunit;

namespace CommonUtilities.Tests
{
    public class ImageLoadingHelperTests
    {
        [Theory]
        [InlineData(@"C:\x\AchievoLab\ImageCache\tchinese\400.jpg", "tchinese")]
        [InlineData("C:/x/imagecache/English/400.jpg", "english")]
        [InlineData(@"C:\elsewhere\400.jpg", "german")]
        [InlineData("", "german")]
        public void DetermineLanguageFromPath_ReadsTheCacheFolder(string path, string expected) =>
            Assert.Equal(expected, ImageLoadingHelper.DetermineLanguageFromPath(path, "german"));

        [Theory]
        [InlineData(@"C:\ImageCache\japanese\1.jpg", true)]
        [InlineData("C:/ImageCache/Japanese/1.jpg", true)]
        [InlineData(@"C:\ImageCache\english\japanese.jpg", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsPathFromLanguage_ComparesWholeFolderNames(string? path, bool expected) =>
            Assert.Equal(expected, ImageLoadingHelper.IsPathFromLanguage(path, "japanese"));

        [Fact]
        public void IsNoIcon_RecognisesThePlaceholderAndMissingPaths()
        {
            Assert.True(ImageLoadingHelper.IsNoIcon(ImageLoadingHelper.GetNoIconPath()));
            Assert.True(ImageLoadingHelper.IsNoIcon(null));
            Assert.False(ImageLoadingHelper.IsNoIcon(@"C:\ImageCache\english\400.jpg"));
        }
    }
}
