using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Neaslator.Infrastructure.Access;
using Neaslator.Infrastructure.Notifications;
using NSubstitute;

namespace Neaslator.Tests.Notifications;

/// <summary>
/// Unit tests for <see cref="TranslationHub"/> ensuring <c>[Authorize]</c> is enforced,
/// authorization runs BEFORE <see cref="IGroupManager.AddToGroupAsync"/>, and mismatched
/// tenants fail with <see cref="HubException"/> without subscribing.
/// </summary>
public sealed class TranslationHubTests
{
    private readonly IGroupManager _groups = Substitute.For<IGroupManager>();
    private readonly ITranslationGroupAuthorizer _authorizer = Substitute.For<ITranslationGroupAuthorizer>();

    private TranslationHub CreateHub(string connectionId = "conn-1", ClaimsPrincipal? user = null)
    {
        HubCallerContext context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns(connectionId);
        context.ConnectionAborted.Returns(CancellationToken.None);
        context.User.Returns(user ?? new ClaimsPrincipal(new ClaimsIdentity([], "Test")));
        return new TranslationHub(_authorizer) { Context = context, Groups = _groups };
    }

    [Fact]
    public void TranslationHub_HasAuthorizeAttribute()
    {
        AuthorizeAttribute? attribute = typeof(TranslationHub).GetCustomAttribute<AuthorizeAttribute>();
        attribute.Should().NotBeNull();
    }

    [Fact]
    public async Task JoinVenueGroup_Authorized_AddsConnectionToVenueGroup()
    {
        Ulid ownerId = Ulid.NewUlid();
        TranslationHub hub = CreateHub("conn-abc");

        await hub.JoinVenueGroup(ownerId);

        await _authorizer.Received(1).AuthorizeVenueGroupAsync(hub.Context.User, ownerId, CancellationToken.None);
        await _groups.Received(1).AddToGroupAsync("conn-abc", $"venue:{ownerId}", CancellationToken.None);
    }

    [Fact]
    public async Task JoinMenuGroup_Authorized_AddsConnectionToMenuGroup()
    {
        Ulid menuId = Ulid.NewUlid();
        TranslationHub hub = CreateHub("conn-xyz");

        await hub.JoinMenuGroup(menuId);

        await _authorizer.Received(1).AuthorizeMenuGroupAsync(hub.Context.User, menuId, CancellationToken.None);
        await _groups.Received(1).AddToGroupAsync("conn-xyz", $"menu:{menuId}", CancellationToken.None);
    }

    [Fact]
    public async Task JoinVenueGroup_GroupNameMatchesNotifierPrefix()
    {
        Ulid ownerId = Ulid.NewUlid();
        TranslationHub hub = CreateHub();

        await hub.JoinVenueGroup(ownerId);

        await _groups.Received().AddToGroupAsync(
            Arg.Any<string>(),
            Arg.Is<string>(g => g == $"venue:{ownerId}"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task JoinVenueGroup_AuthorizationThrows_DoesNotAddToGroup()
    {
        Ulid ownerId = Ulid.NewUlid();
        _authorizer.AuthorizeVenueGroupAsync(Arg.Any<ClaimsPrincipal?>(), ownerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new HubException("Not authorized.")));
        TranslationHub hub = CreateHub("conn-denied");

        await Assert.ThrowsAsync<HubException>(() => hub.JoinVenueGroup(ownerId));

        await _groups.DidNotReceive().AddToGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task JoinMenuGroup_AuthorizationThrows_DoesNotAddToGroup()
    {
        Ulid menuId = Ulid.NewUlid();
        _authorizer.AuthorizeMenuGroupAsync(Arg.Any<ClaimsPrincipal?>(), menuId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new HubException("Not authorized.")));
        TranslationHub hub = CreateHub("conn-denied");

        await Assert.ThrowsAsync<HubException>(() => hub.JoinMenuGroup(menuId));

        await _groups.DidNotReceive().AddToGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
