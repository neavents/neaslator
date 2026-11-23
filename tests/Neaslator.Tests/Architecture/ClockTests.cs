using System.Text.RegularExpressions;
using FluentAssertions;

namespace Neaslator.Tests.Architecture;

public sealed class ClockTests
{
    private static string FindSrcRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "Neaslator");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/Neaslator.");
    }

    [Fact]
    public void Wave2Files_DoNotUseRawSystemClockOrRawThreadSleep()
    {
        string srcRoot = FindSrcRoot();
        string[] wave2Files =
        [
            Path.Combine(srcRoot, "Infrastructure", "Providers", "ProviderHealthRegistry.cs"),
            Path.Combine(srcRoot, "Infrastructure", "Providers", "ProviderResilienceFactory.cs"),
            Path.Combine(srcRoot, "Infrastructure", "Providers", "GeminiProvider.cs"),
            Path.Combine(srcRoot, "Infrastructure", "Providers", "OpenAiProvider.cs"),
            Path.Combine(srcRoot, "Infrastructure", "Cache", "TranslationCache.cs"),
            Path.Combine(srcRoot, "Features", "OnDemandTranslation", "TenantOnDemandRateLimiter.cs"),
            Path.Combine(srcRoot, "Features", "OnDemandTranslation", "OnDemandTranslationEndpoint.cs"),
            Path.Combine(srcRoot, "Features", "QualityUpgrade", "QualityUpgradeTracker.cs"),
            Path.Combine(srcRoot, "Features", "QualityUpgrade", "QualityUpgradeJob.cs"),
            Path.Combine(srcRoot, "Features", "Admin", "NeaslatorAdminEndpoints.cs"),
        ];

        List<string> violations = [];
        foreach (string file in wave2Files)
        {
            File.Exists(file).Should().BeTrue($"expected {file} to exist");
            string text = File.ReadAllText(file);
            if (Regex.IsMatch(text, @"\bDateTime\.(UtcNow|Now)\b|\bDateTimeOffset\.(UtcNow|Now)\b"))
                violations.Add($"{Path.GetFileName(file)}: raw DateTime/DateTimeOffset clock call");
            if (Regex.IsMatch(text, @"\bThread\.Sleep\b"))
                violations.Add($"{Path.GetFileName(file)}: Thread.Sleep");
            if (Regex.IsMatch(text, @"Task\.Delay\([^)]*\)\s*;") && !text.Contains("_timeProvider"))
                violations.Add($"{Path.GetFileName(file)}: Task.Delay without TimeProvider");
        }

        violations.Should().BeEmpty();
    }
}
