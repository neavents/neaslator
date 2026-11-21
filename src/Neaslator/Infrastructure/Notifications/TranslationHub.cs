using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Neaslator.Infrastructure.Access;

namespace Neaslator.Infrastructure.Notifications;

[Authorize]
public sealed class TranslationHub(ITranslationGroupAuthorizer authorizer) : Hub
{
    public async Task JoinVenueGroup(Ulid ownerId)
    {
        await authorizer.AuthorizeVenueGroupAsync(Context.User, ownerId, Context.ConnectionAborted)
            .ConfigureAwait(false);
        await Groups.AddToGroupAsync(Context.ConnectionId, $"venue:{ownerId}", Context.ConnectionAborted)
            .ConfigureAwait(false);
    }

    public async Task JoinMenuGroup(Ulid menuId)
    {
        await authorizer.AuthorizeMenuGroupAsync(Context.User, menuId, Context.ConnectionAborted)
            .ConfigureAwait(false);
        await Groups.AddToGroupAsync(Context.ConnectionId, $"menu:{menuId}", Context.ConnectionAborted)
            .ConfigureAwait(false);
    }
}
