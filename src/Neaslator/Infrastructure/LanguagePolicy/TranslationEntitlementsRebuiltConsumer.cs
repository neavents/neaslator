using MassTransit;
using Neavents.Messaging.Contracts.Subscriptions;

namespace Neaslator.Infrastructure.LanguagePolicy;

/// <summary>
/// Drops an organisation's cached translation language policy when its subscription entitlements are rebuilt
/// (e.g. upgrading from a language-capped tier to Pro, or downgrading), so the new cap takes effect immediately.
/// </summary>
public sealed class TranslationEntitlementsRebuiltConsumer : IConsumer<EntitlementsRebuilt>
{
    private readonly ITranslationLanguagePolicySource _policies;

    public TranslationEntitlementsRebuiltConsumer(ITranslationLanguagePolicySource policies) => _policies = policies;

    public Task Consume(ConsumeContext<EntitlementsRebuilt> context)
    {
        EntitlementsRebuilt message = context.Message;
        if (!string.Equals(message.SubscriberType, "organization", StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        return message.ExternalId == Ulid.Empty
            ? Task.CompletedTask
            : _policies.ForgetOrganisationAsync(message.ExternalId, context.CancellationToken);
    }
}
