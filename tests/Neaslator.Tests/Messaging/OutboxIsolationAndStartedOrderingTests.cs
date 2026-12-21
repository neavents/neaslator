using FluentAssertions;
using Xunit;

namespace Neaslator.Tests.Messaging;

public sealed class OutboxIsolationAndStartedOrderingTests
{
    [Fact]
    public void EntityFrameworkOutbox_uses_read_committed_isolation_to_prevent_40001_serialization_failures()
    {
        string messagingSource = File.ReadAllText(Path.Combine(SrcRoot(), "ServiceDefaults", "NeaslatorServiceRegistration.cs"));

        messagingSource.Should().Contain("IsolationLevel = System.Data.IsolationLevel.ReadCommitted");
    }

    [Fact]
    public void StartTranslationConsumer_publishes_started_event_via_bus_instead_of_deferring_to_outbox_commit()
    {
        string consumerSource = File.ReadAllText(
            Path.Combine(SrcRoot(), "Features", "TranslateMenu", "StartTranslationConsumer.cs"));

        consumerSource.Should().Contain("SafePublishStartedAsync");
        consumerSource.Should().Contain("_bus.Publish(startedEvent");
        consumerSource.Should().Contain("if (completedAt <= startedAt) completedAt = startedAt.AddMilliseconds(1);");
    }

    private static string SrcRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "Neaslator");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/Neaslator.");
    }
}
