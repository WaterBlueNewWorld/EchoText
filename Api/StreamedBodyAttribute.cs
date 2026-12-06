// EchoText — audio tracks beside the video for Jellyfin

using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Jellyfin.Plugin.EchoText.Api;

/// <summary>
/// Keeps ASP.NET from reading a request's body as a form before the action does. With a form's
/// content type (which a client may send by mistake), its form value providers would read the
/// whole body into memory to bind values, and refuse it; an upload's body is read by the action
/// alone, as it arrives, whatever its content type.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class StreamedBodyAttribute : Attribute, IResourceFilter
{
    /// <summary>Removes the form value providers before model binding.</summary>
    /// <param name="context">The request's resource context.</param>
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var factories = context.ValueProviderFactories;
        factories.RemoveType<FormValueProviderFactory>();
        factories.RemoveType<JQueryFormValueProviderFactory>();
        factories.RemoveType<FormFileValueProviderFactory>();
    }

    /// <summary>Nothing to do afterwards.</summary>
    /// <param name="context">The request's resource context.</param>
    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
