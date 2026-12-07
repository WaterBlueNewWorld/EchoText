// EchoText — audio tracks beside the video for Jellyfin

using System.Reflection;
using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Tracks;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using static Jellyfin.Plugin.EchoText.Tests.World;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>Who may call what, and where the routes are.</summary>
public sealed class RoutesTests : IDisposable
{
    private readonly World _world = new();

    public void Dispose() => _world.Dispose();

    private static IEnumerable<MethodInfo> Actions() =>
        typeof(EchoTextController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any());

    /// <summary>Every route but <c>Info</c> and <c>Keyframes</c>: the administrators' ones.</summary>
    private static IEnumerable<IActionResult?> Everything(EchoTextController routes)
    {
        var id = ItemId.ToString("N");
        yield return routes.Tracks(id).Result.Result;
        yield return routes.Upload(id, "spa", null).Result.Result;
        yield return routes.DeleteTrack(id, "2").Result;
        yield return routes.Edit(id, "2", new EditInput { Title = "x" }).Result.Result;
        yield return routes.Wave(id, "2", null).Result;
        yield return routes.Job(Guid.NewGuid().ToString("N")).Result.Result;
        yield return routes.CancelJob(Guid.NewGuid().ToString("N")).Result;
    }

    [Fact]
    public void TheRoutesAreTheContracts()
    {
        Assert.Equal("EchoText", typeof(EchoTextController).GetCustomAttribute<RouteAttribute>()!.Template);
        var routes = Actions()
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>().Select(a => $"{a.HttpMethods.Single()} {a.Template}"))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(
            [
                "DELETE Items/{itemId}/Audio/{index}",
                "DELETE Jobs/{jobId}",
                "GET Info",
                "GET Items/{itemId}/Audio",
                "GET Items/{itemId}/Audio/{index}/Wave",
                "GET Items/{itemId}/Keyframes",
                "GET Jobs/{jobId}",
                "POST Items/{itemId}/Audio",
                "POST Items/{itemId}/Audio/{index}/Edit",
            ],
            routes);
    }

    [Fact]
    public void EveryRouteButInfoAndKeyframesNeedsJellyfinsElevation()
    {
        foreach (var action in Actions())
        {
            var policy = action.GetCustomAttribute<AuthorizeAttribute>()?.Policy;
            if (action.Name == nameof(EchoTextController.Info))
            {
                Assert.NotNull(action.GetCustomAttribute<AuthorizeAttribute>());
                Assert.Null(policy);
            }
            else if (action.Name == nameof(EchoTextController.Keyframes))
            {
                Assert.Equal(Policies.SubtitleManagement, policy);
                Assert.Equal("SubtitleManagement", policy);
            }
            else
            {
                Assert.True(policy == Policies.RequiresElevation, action.Name);
            }

            Assert.Null(action.GetCustomAttribute<AllowAnonymousAttribute>());
        }

        Assert.Null(typeof(EchoTextController).GetCustomAttribute<AllowAnonymousAttribute>());
    }

    [Fact]
    public void UploadsAreNotLimitedByTheServersBodySizeNorReadAsAForm()
    {
        var upload = typeof(EchoTextController).GetMethod(nameof(EchoTextController.Upload))!;
        Assert.NotNull(upload.GetCustomAttribute<DisableRequestSizeLimitAttribute>());
        Assert.NotNull(upload.GetCustomAttribute<StreamedBodyAttribute>());
    }

    [Fact]
    public void AStreamedBodyHasNoFormValueProviders()
    {
        var factories = new List<IValueProviderFactory>
        {
            new FormValueProviderFactory(),
            new JQueryFormValueProviderFactory(),
            new FormFileValueProviderFactory(),
            new QueryStringValueProviderFactory(),
            new RouteValueProviderFactory(),
        };
        var action = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        new StreamedBodyAttribute().OnResourceExecuting(new ResourceExecutingContext(action, [], factories));
        Assert.Equal([typeof(QueryStringValueProviderFactory), typeof(RouteValueProviderFactory)], factories.Select(f => f.GetType()));
    }

    [Fact]
    public void InfoIsForAnySignedInUser()
    {
        var info = Answered(_world.Routes(Member).Info()).Value;
        Assert.Equal("0.2.0.0", info.Version);
        Assert.Equal(["audioUpload", "audioDelete", "audioEdit", "audioWave", "keyframes"], info.Capabilities);
    }

    [Fact]
    public async Task KeyframesAreForAnyUserJellyfinLetsManageSubtitles()
    {
        // Jellyfin's SubtitleManagement policy lets them in; EchoText asks nothing more of a user.
        var result = await _world.Routes(Member).Keyframes(ItemId.ToString("N"), null);
        Assert.Equal(202, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        await _world.KeyframeStore.ScansEnded();
        Assert.Equal(200, Answered(await _world.Routes(Member).Keyframes(ItemId.ToString("N"), null)).Status);
    }

    [Fact]
    public async Task KeyframesRefuseAnApiKey()
    {
        Assert.Equal((403, "not-admin", null), Refusal(await _world.Routes(apiKey: true).Keyframes(ItemId.ToString("N"), null)));
        Assert.Equal((403, "not-admin", null), Refusal(await _world.Routes(Guid.Empty).Keyframes(ItemId.ToString("N"), null)));

        // Even one that comes with a user.
        _world.Auth.ApiKeyNamesAUser = true;
        Assert.Equal((403, "not-admin", null), Refusal(await _world.Routes(Member, apiKey: true).Keyframes(ItemId.ToString("N"), null)));
        Assert.Empty(_world.Runner.Runs);
    }

    [Fact]
    public async Task KeyframesOfAnItemTheUserCantSeeAreNotFound()
    {
        _world.Items.Hidden.Add((ItemId, Member));
        Assert.Equal((404, "not-found", null), Refusal(await _world.Routes(Member).Keyframes(ItemId.ToString("N"), null)));
        Assert.Equal((404, "not-found", null), Refusal(await _world.Routes(Member).Keyframes(Guid.NewGuid().ToString("N"), null)));
        Assert.Equal((404, "not-found", null), Refusal(await _world.Routes(Member).Keyframes("not-an-id", null)));
        Assert.Empty(_world.Runner.Runs);

        // Someone who may see it gets it.
        var result = await _world.Routes(Admin).Keyframes(ItemId.ToString("N"), null);
        Assert.Equal(202, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        await _world.KeyframeStore.ScansEnded();
    }

    [Fact]
    public void EveryOtherRouteRefusesAMember()
    {
        foreach (var result in Everything(_world.Routes(Member)))
        {
            Assert.Equal((403, "not-admin", null), Refusal(result));
        }

        AssertUntouched();
    }

    [Fact]
    public void EveryOtherRouteRefusesAnApiKey()
    {
        foreach (var result in Everything(_world.Routes(apiKey: true)))
        {
            Assert.Equal((403, "not-admin", null), Refusal(result));
        }

        AssertUntouched();
    }

    [Fact]
    public void EveryOtherRouteRefusesNoOne()
    {
        foreach (var result in Everything(_world.Routes(Guid.Empty)))
        {
            Assert.Equal((403, "not-admin", null), Refusal(result));
        }
    }

    [Fact]
    public async Task AnAdministratorWhoIsntOneAnyMoreIsRefused()
    {
        Assert.Equal(200, Answered(await _world.Routes(Admin).Tracks(ItemId.ToString("N"))).Status);
        _world.Admins.Ids.Remove(Admin);
        Assert.Equal((403, "not-admin", null), Refusal(await _world.Routes(Admin).Tracks(ItemId.ToString("N"))));
    }

    private void AssertUntouched()
    {
        Assert.Empty(_world.Runner.Runs);
        Assert.Equal(["Show.S01E01.mkv", "Show.S01E01.spa.aac"], _world.Beside());
        Assert.Empty(_world.Leftovers());
    }
}
