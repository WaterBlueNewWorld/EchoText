// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Tracks;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>Where EchoText may write and delete: the video's own folder, in a library.</summary>
public sealed class MediaFolderTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "echotext-paths");
    private static readonly string Library = Path.Combine(Root, "tv");
    private static readonly string Show = Path.Combine(Library, "Show");
    private static readonly string Video = Path.Combine(Show, "Show.S01E01.mkv");

    [Fact]
    public void AFileBelowALibraryIsInsideIt()
    {
        Assert.True(MediaFolder.IsInside(Video, Library));
        Assert.True(MediaFolder.IsInside(Video, Library + Path.DirectorySeparatorChar));
        Assert.True(MediaFolder.IsInsideAny(Video, [Path.Combine(Root, "movies"), Library]));
    }

    [Fact]
    public void ALibraryWhoseNameStartsTheSameIsAnother()
    {
        var other = Path.Combine(Root, "tv2", "Show", "Show.S01E01.mkv");
        Assert.False(MediaFolder.IsInside(other, Library));
        Assert.False(MediaFolder.IsInsideAny(other, [Library]));
    }

    [Fact]
    public void ClimbingOutOfALibraryIsOutside()
    {
        var climbing = Path.Combine(Library, "..", "secret", "file.mkv");
        Assert.False(MediaFolder.IsInside(climbing, Library));
    }

    [Fact]
    public void TheLibraryItselfNoLibraryAndRelativePathsAreOutside()
    {
        Assert.False(MediaFolder.IsInside(Library, Library));
        Assert.False(MediaFolder.IsInsideAny(Video, []));
        Assert.False(MediaFolder.IsInside(Video, string.Empty));
        Assert.False(MediaFolder.IsInside("Show/Show.S01E01.mkv", Library));
        Assert.False(MediaFolder.IsInside(Video, "tv"));
    }

    [Fact]
    public void APlainNameLandsBesideTheVideo()
    {
        Assert.Equal(Path.Combine(Show, "Show.S01E01.spa.mka"), MediaFolder.Beside(Video, "Show.S01E01.spa.mka"));
        Assert.Equal(Path.Combine(Show, "Show.S01E01.spa.Latino Mix.mka"), MediaFolder.Beside(Video, "Show.S01E01.spa.Latino Mix.mka"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../evil.mka")]
    [InlineData("sub/evil.mka")]
    [InlineData("nul\0.mka")]
    [InlineData("line\nbreak.mka")]
    public void ANameWithAFolderOrThatClimbsIsRefused(string name) => Assert.Null(MediaFolder.Beside(Video, name));

    [Fact]
    public void ANameWithTheOtherSlashIsRefusedOnWindows()
    {
        // On Linux a backslash is an ordinary character in a name, and the file stays in the folder.
        var beside = MediaFolder.Beside(Video, "a\\b.mka");
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(beside);
        }
        else
        {
            Assert.Equal(Path.Combine(Show, "a\\b.mka"), beside);
        }
    }

    [Fact]
    public void AnAbsolutePathAsANameIsRefused() => Assert.Null(MediaFolder.Beside(Video, Path.Combine(Root, "elsewhere.mka")));

    [Fact]
    public void TheVideoItselfIsNeverBesideIt()
    {
        Assert.Null(MediaFolder.Beside(Video, "Show.S01E01.mkv"));
        Assert.False(MediaFolder.IsBeside(Video, Video));
    }

    [Fact]
    public void OnlyFilesDirectlyInTheFolderAreBeside()
    {
        Assert.True(MediaFolder.IsBeside(Video, Path.Combine(Show, "Show.S01E01.spa.mka")));
        Assert.False(MediaFolder.IsBeside(Video, Path.Combine(Show, "Subs", "Show.S01E01.spa.mka")));
        Assert.False(MediaFolder.IsBeside(Video, Path.Combine(Library, "Show.S01E01.spa.mka")));
        Assert.False(MediaFolder.IsBeside(Video, Path.Combine(Show, "..", "Other", "Show.S01E01.spa.mka")));
        Assert.False(MediaFolder.IsBeside(Video, "Show.S01E01.spa.mka"));
    }
}
