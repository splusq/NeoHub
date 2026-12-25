using DSC.TLink;
using DSC.TLink.ITv2;
using NeoHub.Components;
using NeoHub.Services;
using NeoHub.Services.Settings;
using NeoHub.Services.Diagnostics;
using NeoHub.Api.WebSocket;
using NeoHub.Services.PanelConfiguration;
using MudBlazor.Services;
using Microsoft.AspNetCore.DataProtection;

namespace NeoHub
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Migrate legacy settings format if needed (safe to remove once all deployments are migrated)
            SettingsMigration.MigrateIfNeeded(builder.Environment.ContentRootPath);

            // Load user settings from persist folder (overrides appsettings.json).
            // Path respects NEOHUB_PERSIST_PATH env var (used by HA addon to point to addon_config).
            builder.Configuration.AddJsonFile(
                SettingsPersistenceService.GetSettingsFilePath(builder.Environment.ContentRootPath),
                optional: true,
                reloadOnChange: true);

            // Keep data protection keys (antiforgery and circuit tokens) in the persist folder,
            // so open browser sessions survive a container upgrade.
            builder.Services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(
                    SettingsPersistenceService.GetPersistPath(builder.Environment.ContentRootPath),
                    "DataProtection-Keys")));

            // Register settings
            builder.Services.Configure<PanelConnectionsSettings>(
                builder.Configuration.GetSection(PanelConnectionsSettings.SectionName));
            builder.Services.Configure<DiagnosticsSettings>(
                builder.Configuration.GetSection(DiagnosticsSettings.SectionName));
            builder.Services.Configure<ApplicationSettings>(
                builder.Configuration.GetSection(ApplicationSettings.SectionName));

            // Register settings services
            builder.Services.AddSingleton<ISettingsDiscoveryService, SettingsDiscoveryService>();
            builder.Services.AddSingleton<ISettingsPersistenceService, SettingsPersistenceService>();

            // Diagnostics log service (must be before logging configuration)
            builder.Services.AddSingleton<IDiagnosticsLogService, DiagnosticsLogService>();

            // Add custom logging provider
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole();
            builder.Logging.AddDebug();
            builder.Logging.Services.AddSingleton<ILoggerProvider, DiagnosticsLoggerProvider>();

            // Allow Trace-level logs to reach the DiagnosticsLoggerProvider.
            // The provider does its own filtering via DiagnosticsSettings.MinimumLogLevel.
            // Without this, the framework's default "Information" floor discards Trace/Debug
            // before they ever reach the provider.
            builder.Logging.AddFilter<DiagnosticsLoggerProvider>(null, LogLevel.Trace);

            // HttpContextAccessor for Home Assistant ingress path base
            builder.Services.AddHttpContextAccessor();

            // Add Blazor services
            builder.Services.AddRazorComponents()
                .AddInteractiveServerComponents();

            // Told about panels connecting/disconnecting, in this order: settings and the session
            // list first, then the configuration pull and the alarm watch (which run in the background).
            builder.Services.AddSingleton<DSC.TLink.ITv2.Sessions.IPanelLifecycleObserver, NeoHub.Services.Handlers.SessionLifecycleHandler>();
            builder.Services.AddSingleton<DSC.TLink.ITv2.Sessions.IPanelLifecycleObserver, NeoHub.Services.Handlers.PanelConfigurationHandler>();
            builder.Services.AddSingleton<DSC.TLink.ITv2.Sessions.IPanelLifecycleObserver, NeoHub.Services.Handlers.AlarmStatusMonitor>();

            // Application services
            builder.Services.AddSingleton<NeoHub.Domain.PanelStore>();
            builder.Services.AddSingleton<NeoHub.Domain.PanelOperations>();
            builder.Services.AddSingleton<NeoHub.Domain.IPanelOperations>(sp => sp.GetRequiredService<NeoHub.Domain.PanelOperations>());
            builder.Services.AddSingleton<IPanelStateService>(sp => sp.GetRequiredService<NeoHub.Domain.PanelStore>());
            builder.Services.AddSingleton<DSC.TLink.ITv2.IPanelMessageSink>(sp => sp.GetRequiredService<NeoHub.Domain.PanelStore>());
            builder.Services.AddSingleton<IPanelCommandService, PanelCommandService>();
            builder.Services.AddSingleton<IPanelUserService, PanelUserService>();
            builder.Services.AddSingleton<IPanelUserListFileService, PanelUserListFileService>();
            builder.Services.AddSingleton<IPanelConfigurationService, PanelConfigurationService>();
            builder.Services.AddSingleton<IPanelConfigFileService, PanelConfigFileService>();
            builder.Services.AddSingleton<IPanelAccessCodeService, PanelAccessCodeService>();
            builder.Services.AddSingleton<ISessionMonitor, SessionMonitor>();
            builder.Services.AddSingleton<IConnectionSettingsProvider, ConnectionSettingsProvider>();

            // WebSocket API
            builder.Services.AddSingleton<ClientHub>();
            builder.Services.AddSingleton<PanelWebSocketHandler>();

            // TLink infrastructure
            var listenPort = builder.Configuration.GetValue(
                $"{ApplicationSettings.SectionName}:{nameof(ApplicationSettings.ListenPort)}",
                ConnectionSettings.DefaultListenPort);
            builder.UseITv2(listenPort);

            // Configure Kestrel — web UI ports
            builder.WebHost.ConfigureKestrel((context, options) =>
            {
                var httpPort = context.Configuration.GetValue("HttpPort", 8080);
                var httpsPort = context.Configuration.GetValue("HttpsPort", 8443);
                var enableHttps = context.Configuration.GetValue("EnableHttps", false);

                options.ListenAnyIP(httpPort);

                if (enableHttps)
                {
                    options.ListenAnyIP(httpsPort, listenOptions => listenOptions.UseHttps());
                }
            });

            // Add MudBlazor services
            builder.Services.AddMudServices();

            var app = builder.Build();

            var logger = app.Services.GetRequiredService<ILogger<Program>>();
            logger.LogInformation("NeoHub build {buildNumber} GitHub hash {hash} build datetime UTC {buildDateTime}", BuildInfo.BuildNumber, BuildInfo.GitCommit,  BuildInfo.BuildTimeUtc);
            // Force initialization
            app.Services.GetRequiredService<ISettingsDiscoveryService>();

            app.UseWebSockets();

            // HA ingress support: set PathBase from X-Ingress-Path header
            app.Use(async (context, next) =>
            {
                var ingressPath = context.Request.Headers["X-Ingress-Path"].FirstOrDefault();
                if (!string.IsNullOrEmpty(ingressPath))
                {
                    context.Request.PathBase = ingressPath;
                }
                await next();
            });

            if (!app.Environment.IsDevelopment())
            {
                app.UseExceptionHandler("/Error");
            }

            // HSTS and the HTTPS redirect only make sense when Kestrel has an HTTPS
            // endpoint. Without one, the redirect middleware logs a warning at startup
            // ("Failed to determine the https port for redirect") and does nothing.
            if (app.Configuration.GetValue("EnableHttps", false))
            {
                if (!app.Environment.IsDevelopment())
                    app.UseHsts();
                app.UseHttpsRedirection();
            }
            app.UseStaticFiles();
            app.UseAntiforgery();

            app.Map("/api/ws", async context =>
            {
                var handler = context.RequestServices.GetRequiredService<PanelWebSocketHandler>();
                await handler.HandleConnectionAsync(context);
            });

            // Since .NET 9, framework assets such as _framework/blazor.web.js are
            // served from the static assets manifest, not by UseStaticFiles.
            app.MapStaticAssets();
            app.MapRazorComponents<App>()
                .AddInteractiveServerRenderMode();

            app.Run();
        }
    }
}
