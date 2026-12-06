// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Tracks;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>The names of the files beside the video, and the checks on what the app gives for them.</summary>
public sealed class TrackNamesTests
{
    [Theory]
    [InlineData("spa")]
    [InlineData("eng")]
    [InlineData("und")]
    public void ThreeLowerCaseLettersAreALanguage(string language) => Assert.True(TrackNames.IsLanguage(language));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("es")]
    [InlineData("spaa")]
    [InlineData("SPA")]
    [InlineData("Spa")]
    [InlineData("sp1")]
    [InlineData("sp ")]
    [InlineData("spa\n")]
    [InlineData("\nspa")]
    [InlineData("s.a")]
    [InlineData("../")]
    [InlineData("ñap")]
    public void AnythingElseIsNot(string? language) => Assert.False(TrackNames.IsLanguage(language));

    [Theory]
    [InlineData("Latino", "Latino")]
    [InlineData("Director commentary", "Director commentary")]
    [InlineData("  Latino  ", "Latino")]
    [InlineData("castellano_2-0", "castellano_2-0")]
    [InlineData("Español", "Español")]
    [InlineData("日本語", "日本語")]
    [InlineData("1234567890123456789012345678901234567890", "1234567890123456789012345678901234567890")]
    public void TitlesOfLettersDigitsSpacesDashesAndUnderscores(string title, string expected) =>
        Assert.Equal(new TitleCheck(true, expected), TrackNames.CheckTitle(title));

    [Fact]
    public void ADecomposedLetterIsComposed()
    {
        // "Espan" + combining tilde + "ol": the same title as with "ñ", once composed.
        var check = TrackNames.CheckTitle("Español");
        Assert.Equal(new TitleCheck(true, "Español"), check);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoTitleIsNoTitle(string? title) => Assert.Equal(new TitleCheck(true, null), TrackNames.CheckTitle(title));

    [Theory]
    [InlineData("12345678901234567890123456789012345678901")]
    [InlineData("Latino.mka")]
    [InlineData("Latino (fixed)")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("tab\there")]
    [InlineData("line\nbreak")]
    [InlineData("emoji 😀")]
    [InlineData("quote\"")]
    public void AnyOtherCharacterOrALongerTitleIsRefused(string title) => Assert.Equal(new TitleCheck(false, null), TrackNames.CheckTitle(title));

    [Fact]
    public void TheNameIsTheVideosThenLanguageThenTitle()
    {
        const string Video = "/media/tv/Severance/Severance.S01E01.Good.News.About.Hell.1080p.ATVP.WEB-DL.DDP5.1.Atmos.H.264-mkvCinemas.mkv";
        Assert.Equal(
            "Severance.S01E01.Good.News.About.Hell.1080p.ATVP.WEB-DL.DDP5.1.Atmos.H.264-mkvCinemas.spa.Latino.mka",
            TrackNames.For(Video, "spa", "Latino"));
        Assert.Equal("Severance.S01E01.Good.News.About.Hell.1080p.ATVP.WEB-DL.DDP5.1.Atmos.H.264-mkvCinemas.spa.mka", TrackNames.For(Video, "spa", null));
        Assert.Equal("Movie.eng.Director commentary.mka", TrackNames.For("/m/Movie.mp4", "eng", "Director commentary"));
    }

    [Fact]
    public void ANameLongerThan255BytesDoesNotFit()
    {
        Assert.True(TrackNames.Fits(new string('a', 255)));
        Assert.False(TrackNames.Fits(new string('a', 256)));
        // Two bytes each in UTF-8.
        Assert.False(TrackNames.Fits(new string('ñ', 128)));
    }

    [Theory]
    [InlineData("Video.spa.aac", "Fixed", false, "Video.spa.Fixed.mka")]
    [InlineData("Video.spa.aac", null, false, null)]
    [InlineData("Video.spa.Latino.mka", "Latino", false, null)]
    [InlineData("Video.spa.Latino.mka", "latino", false, null)]
    [InlineData("Video.spa.aac", null, true, "Video.spa.mka")]
    [InlineData("Video.spa.Latino.mka", null, true, "Video.spa.Latino.mka")]
    [InlineData("Video.spa.aac", "Latino", true, "Video.spa.Latino.mka")]
    public void TheNameAnEditWrites(string source, string? title, bool replace, string? expected) =>
        Assert.Equal(expected, TrackNames.ForEdit("/media/Video.mkv", source, "spa", title, replace));

    [Theory]
    [InlineData("spa", "Video.eng.mka", "spa")]
    [InlineData("SPA", "Video.eng.mka", "spa")]
    [InlineData(null, "Video.jpn.Latino.mka", "jpn")]
    [InlineData("es", "Video.ita.aac", "ita")]
    [InlineData(null, "Video.aac", "und")]
    [InlineData(null, "Video.Latino.mka", "und")]
    [InlineData(null, "Other.spa.mka", "und")]
    public void TheLanguageOfAFileMadeFromAnother(string? listed, string fileName, string expected) =>
        Assert.Equal(expected, TrackNames.LanguageFor(listed, "/media/Video.mkv", fileName));
}
