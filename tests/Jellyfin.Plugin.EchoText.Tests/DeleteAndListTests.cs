// EchoText — audio tracks beside the video for Jellyfin

using System.Text.Json;
using Jellyfin.Plugin.EchoText.Api;
using Microsoft.AspNetCore.Mvc;
using static Jellyfin.Plugin.EchoText.Tests.World;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>Listing a video's tracks, and deleting one: only an external file beside the video.</summary>
public sealed class DeleteAndListTests : IDisposable
{
    private readonly World _world = new();

    public void Dispose() => _world.Dispose();

    private Task<ActionResult> Delete(string index, string? item = null) =>
        _world.Routes().DeleteTrack(item ?? ItemId.ToString("N"), index);

    [Fact]
    public async Task TheTracksAreListedWithTheFileNamesOfExternalOnesOnly()
    {
        var (status, list) = Answered(await _world.Routes().Tracks(ItemId.ToString("N")));
        Assert.Equal(200, status);
        Assert.Equal(
            [
                new Track(1, "eng", null, "eac3", 6, false, true, null),
                new Track(2, "spa", "Latino", "aac", 2, true, false, "Show.S01E01.spa.aac"),
                new Track(3, "eng", null, "aac", 2, true, false, "Show.S01E01.eng.mka"),
                new Track(4, "jpn", "Commentary", "ac3", 2, false, false, null),
                new Track(5, "fra", null, "aac", 2, true, false, "Show.S01E01.fra.mka"),
            ],
            list.Tracks);
    }

    [Fact]
    public void TheListsJsonIsPascalCaseWithoutNullsOrPaths()
    {
        var json = JsonSerializer.Serialize(new TrackList(
        [
            new Track(2, "spa", "Latino", "aac", 6, true, false, "Show.spa.Latino.mka"),
            new Track(1, null, null, "eac3", null, false, true, null),
        ]));
        Assert.Equal(
            """{"Tracks":[{"Index":2,"Language":"spa","Title":"Latino","Codec":"aac","Channels":6,"External":true,"Default":false,"FileName":"Show.spa.Latino.mka"},{"Index":1,"Codec":"eac3","External":false,"Default":true}]}""",
            json);
        Assert.Equal("""{"FileName":"a.spa.mka"}""", JsonSerializer.Serialize(new UploadAnswer("a.spa.mka", null)));
        Assert.Equal("""{"Error":"not-found"}""", JsonSerializer.Serialize(new RefusalBody("not-found", null)));
        Assert.Equal("""{"Error":"bad-edit","Field":"Tempo"}""", JsonSerializer.Serialize(new RefusalBody("bad-edit", "Tempo")));
    }

    [Fact]
    public async Task AnUnknownItemHasNoTracks() =>
        Assert.Equal((404, "not-found", null), Refusal(await _world.Routes().Tracks(Guid.NewGuid().ToString("N"))));

    [Fact]
    public async Task AnExternalFileBesideTheVideoIsDeleted()
    {
        Assert.IsType<NoContentResult>(await Delete("2"));
        Assert.False(File.Exists(_world.External));
        Assert.True(File.Exists(_world.Video));
        Assert.Equal([ItemId], _world.Items.Refreshed);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("4")]
    public async Task AnEmbeddedTrackIsNotExternal(string index)
    {
        Assert.Equal((409, "not-external", null), Refusal(await Delete(index)));
        Assert.True(File.Exists(_world.Video));
    }

    [Fact]
    public async Task AnExternalFileElsewhereIsNotBesideTheVideoAndStays()
    {
        Assert.Equal((409, "not-external", null), Refusal(await Delete("3")));
        Assert.Equal((409, "not-external", null), Refusal(await Delete("5")));
        Assert.True(File.Exists(_world.Nested));
        Assert.True(File.Exists(_world.Outside));
        Assert.Empty(_world.Items.Refreshed);
    }

    [Fact]
    public async Task AListedPathThatClimbsOutOfTheFolderIsNotExternal()
    {
        var climbing = Path.Combine(_world.Show, "..", "..", "elsewhere", "Show.S01E01.fra.mka");
        _world.Items.Videos[ItemId] = _world.Items.Videos[ItemId] with
        {
            AudioStreams = [new Jellyfin.Plugin.EchoText.Tracks.AudioStream(7, "fra", null, "aac", 2, true, false, climbing)],
        };
        Assert.Equal((409, "not-external", null), Refusal(await Delete("7")));
        Assert.True(File.Exists(_world.Outside));
    }

    [Fact]
    public async Task TheVideoItselfIsNeverDeletedEvenIfListedAsExternal()
    {
        _world.Items.Videos[ItemId] = _world.Items.Videos[ItemId] with
        {
            AudioStreams = [new Jellyfin.Plugin.EchoText.Tracks.AudioStream(8, "eng", null, "aac", 2, true, false, _world.Video)],
        };
        Assert.Equal((409, "not-external", null), Refusal(await Delete("8")));
        Assert.True(File.Exists(_world.Video));
    }

    [Theory]
    [InlineData("9")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("x")]
    [InlineData("2.0")]
    [InlineData("")]
    public async Task NoSuchStreamIsNotFound(string index) => Assert.Equal((404, "not-found", null), Refusal(await Delete(index)));

    [Fact]
    public async Task NoSuchItemIsNotFound() => Assert.Equal((404, "not-found", null), Refusal(await Delete("2", Guid.NewGuid().ToString("N"))));

    [Fact]
    public async Task AFileInAReadOnlyFolderIsReadOnlyAndStays()
    {
        using (new ReadOnlyFolder(_world.Show, _world.External))
        {
            Assert.Equal((409, "read-only", null), Refusal(await Delete("2")));
        }

        Assert.True(File.Exists(_world.External));
        Assert.Empty(_world.Items.Refreshed);
    }

    [Fact]
    public async Task AFileAlreadyGoneIsDeleted()
    {
        File.Delete(_world.External);
        Assert.IsType<NoContentResult>(await Delete("2"));
    }
}
