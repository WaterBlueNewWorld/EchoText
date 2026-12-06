// EchoText — audio tracks beside the video for Jellyfin

using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.EchoText.Api;

/// <summary>Who is an administrator, asked of Jellyfin each time. <see cref="JellyfinAdministrators"/> is the real one.</summary>
public interface IAdministrators
{
    /// <summary>Whether user <paramref name="userId"/> is an administrator whose account is enabled.</summary>
    /// <param name="userId">The user; empty for an API key, which never is one.</param>
    /// <returns>True when they are.</returns>
    bool IsAdministrator(Guid userId);
}

/// <summary><see cref="IAdministrators"/> on Jellyfin's own users and their policies.</summary>
public sealed class JellyfinAdministrators : IAdministrators
{
    private readonly IUserManager _users;

    /// <summary>Creates it (Jellyfin does, with its services).</summary>
    /// <param name="users">Jellyfin's users.</param>
    public JellyfinAdministrators(IUserManager users) => _users = users;

    /// <inheritdoc />
    public bool IsAdministrator(Guid userId) =>
        userId != Guid.Empty
        && _users.GetUserById(userId) is { } user
        && _users.GetUserDto(user, null).Policy is { IsAdministrator: true, IsDisabled: false };
}
