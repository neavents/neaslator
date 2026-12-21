using Neaslator.Observability;
using Neaslator.Persistence;
using Neaslator.ServiceDefaults;
using Serilog;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls("http://0.0.0.0:5300");

builder.AddNeaslatorLogging();

builder.Services
    .AddNeaslatorPersistence(builder.Configuration)
    .AddNeaslatorTranslationProviders(builder.Configuration)
    .AddNeaslatorTelemetry(builder.Configuration)
    .AddNeaslatorMessaging(builder.Configuration)
    .AddNeaslatorHealthChecks(builder.Configuration)
    .AddNeaslatorExternalClients(builder.Configuration)
    .AddNeaslatorAuthAndRealtime(builder.Configuration)
    .AddNeaslatorFeatureHandlers()
    .AddOpenApi();

WebApplication app = builder.Build();

using (IServiceScope scope = app.Services.CreateScope())
{
    NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
    await db.MigrateWithAdvisoryLockAsync(
        scope.ServiceProvider.GetRequiredService<PostgresDirect>(), "neaslator", logger: app.Logger);
}

app.UseMiddleware<TelemetryEnrichmentMiddleware>();
app.UseSerilogRequestLogging();
app.UseMiddleware<Neaslator.InternalKeyMiddleware>();

app.UseAuthentication();
app.UseAuthorization();

app.MapNeaslatorEndpoints();

app.Run();

public partial class Program;
