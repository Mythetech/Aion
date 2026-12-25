using Aion.Components;
using Aion.Components.Connections;
using Aion.Components.Connections.Secrets;
using Aion.Components.History;
using Aion.Components.Infrastructure;
using Hermes;
using Hermes.Blazor;
using Hermes.Diagnostics;
using Mythetech.Framework.Desktop;
using Mythetech.Framework.Desktop.Hermes;
using Mythetech.Framework.Infrastructure.MessageBus;
using Mythetech.Framework.Infrastructure.Plugins;
using Mythetech.Framework.Infrastructure.Secrets;
using Mythetech.Framework.Infrastructure.Settings;
using Mythetech.Framework.Infrastructure.Initialization;
using Mythetech.Framework.Infrastructure.Smoke;
using Aion.Components.Querying;
using Aion.Components.Settings;
using Aion.Desktop.Services;
using Aion.Desktop.Smoke;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mythetech.Framework.Desktop.Environment;
using Aion.Components.NativeMenu;
using Aion.Desktop.NativeMenu;
using Hermes.Abstractions;
using Mythetech.Platform.Sdk;
using Velopack;
using Aion.Contracts.Database;
using Aion.Core.Database;
using Aion.Core.Database.LiteDB;
using Aion.Core.Database.SqlServer;
using Aion.Desktop.Configuration;
using Mythetech.Framework.Desktop.Updates;
using Aion.Desktop.Updates;
using Mythetech.Framework.Infrastructure.Guards;
using Mythetech.Framework.Components.Kbd;

namespace Aion.Desktop
{
    public class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            try
            {
                VelopackApp.Build().Run();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Velopack initialization failed: {ex.Message}");
            }

            HermesWindow.Prewarm();

            var isProd = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")?.Equals("Production", StringComparison.OrdinalIgnoreCase) ?? false;

            var appBuilder = HermesBlazorAppBuilder.CreateDefault(args);

            appBuilder.ConfigureWindow(options =>
            {
                options.Title = "Aion";
                options.Width = 1920;
                options.Height = 1080;
                options.CenterOnScreen = true;
                options.DevToolsEnabled = true;
                options.CustomTitleBar = true;
            });

            var configuration = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
                .Build();

            appBuilder.Services
                .AddLogging(builder =>
                {
                    builder.AddConfiguration(configuration.GetSection("Logging"));
                    builder.AddConsole();
                    builder.AddPlatformErrorReporting(o =>
                    {
                        o.AnonymousSessionId = HermesSession.AnonymousSessionId;

                        // Off until ErrorReportingHook reads privacy consent; the SDK default is enabled, and
                        // errors logged before then would otherwise buffer and upload without consent.
                        o.Enabled = false;
                    });
                });

            appBuilder.Services.AddHttpClient();
            appBuilder.Services.AddPlatformDiagnostics();

            appBuilder.RootComponents.Add<App>("#app");

            // Framework services
            appBuilder.Services.AddDesktopServices(DesktopHost.Hermes);
            appBuilder.Services.AddJsGuards();
            appBuilder.Services.AddDesktopAssetLoader();
            appBuilder.Services.AddNativeSecretManager("aion");
            appBuilder.Services.AddOnePasswordSecretManager();
            appBuilder.Services.AddMessageBus(typeof(Program).Assembly, typeof(RegistrationExtensions).Assembly);
            appBuilder.Services.AddRuntimeEnvironment(isProd ? DesktopRuntimeEnvironment.Production() : DesktopRuntimeEnvironment.Development());

            appBuilder.Services.AddSingleton<IPlatformDetector, NativePlatformDetector>();
            appBuilder.Services.AddAionComponents<ConnectionService>();
            appBuilder.Services.AddSingleton<IConnectionPrompt, ConnectionDialogPrompt>();
            appBuilder.Services.AddSingleton<IConnectionSecretStore, SecretManagerConnectionStore>();

            appBuilder.Services.AddScoped<IDatabaseProvider, PostgreSqlProvider>();
            appBuilder.Services.AddScoped<IDatabaseProvider, MySqlProvider>();
            appBuilder.Services.AddScoped<IDatabaseProvider, SqlServerProvider>();
            appBuilder.Services.AddScoped<IDatabaseProvider, LiteDBProvider>();

            // Settings
            appBuilder.Services.AddSettingsStorage<AionSettingsStorage>();
            appBuilder.Services.AddAionDesktopSettings();
            appBuilder.Services.AddSettingsSection<UpdateSettings>();

            // Update service
            appBuilder.Services.AddUpdateService(options =>
            {
                var platform = OperatingSystem.IsWindows() ? "windows"
                    : OperatingSystem.IsMacOS() ? "macos"
                    : "linux";
                var channel = OperatingSystem.IsWindows() ? "win"
                    : OperatingSystem.IsMacOS() ? "osx"
                    : "linux";
                options.UpdateUrl = $"{AionDownloadConfiguration.UpdateBaseUrl}/{platform}";
                options.Channel = channel;
            });

            // Async initialization
            appBuilder.Services.AddAsyncInitialization();
            appBuilder.Services.AddInitializationHook<SettingsInitializationHook>();
            appBuilder.Services.AddInitializationHook<CrashReportingHook>();
            appBuilder.Services.AddInitializationHook<ErrorReportingHook>();
            appBuilder.Services.AddSingleton<StartupUpdateCheck>();
            appBuilder.Services.AddInitializationHook(sp => sp.GetRequiredService<StartupUpdateCheck>());
            appBuilder.Services.AddInitializationHook<QueryHistoryInitializationHook>();

            appBuilder.Services.AddSmokeChecks()
                .WithSmokeCheck<EditorScriptsSmokeCheck>();

            appBuilder.Services.AddSingleton<IConnectionStorage>(_ => new FileConnectionStorage(FileConnectionStorage.DefaultFilePath));
            appBuilder.Services.AddSingleton<IQuerySaveService, FileQuerySaveService>();
            appBuilder.Services.AddSingleton<IQueryHistoryStore>(_ => new FileQueryHistoryStore(FileQueryHistoryStore.DefaultFilePath));
            
            // Native menu services
            appBuilder.Services.AddSingleton<INativeMenuService, Desktop.NativeMenu.NativeMenuService>();
            appBuilder.Services.AddSingleton<INativeMenuCommandDispatcher, NativeMenuCommandDispatcher>();

            var app = appBuilder.Build();

            app.RegisterHermesProvider();

            var menuService = app.Services.GetRequiredService<INativeMenuService>();
            menuService.Initialize(app.MainWindow.MenuBar);

            app.Services.UseMessageBus(typeof(Program).Assembly, typeof(RegistrationExtensions).Assembly);
            app.Services.UseSettingsFramework();
            app.Services.UsePluginFramework();
            app.Services.UseUpdateService();
            // Hands the registered keychain and 1Password managers to SecretManagerState; without it no manager is
            // active, so Tools > Secret Manager is empty and no connection password can be stored.
            app.Services.UseSecretManager();

            AppDomain.CurrentDomain.UnhandledException += (sender, error) =>
            {
                app.MainWindow.Dialogs.ShowMessage(
                    "Fatal exception",
                    error.ExceptionObject.ToString(),
                    DialogButtons.Ok,
                    DialogIcon.Error);
            };

            var queryState = app.Services.GetRequiredService<QueryState>();
            app.MainWindow.OnCloseRequested(async () =>
            {
                await queryState.SaveBeforeClosingAsync(TimeSpan.FromSeconds(3));
                return true;
            });

            app.Run();

            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
