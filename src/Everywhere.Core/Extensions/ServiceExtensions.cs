using System.Diagnostics;
using System.Net;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.AI.Prompts.Database;
using Everywhere.Authentication;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Chat.Links;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Common;
using Everywhere.Common.Notification;
using Everywhere.Configuration;
using Everywhere.Database;
using Everywhere.Harness;
using Everywhere.Harness.Mcp;
using Everywhere.Initialization;
using Everywhere.Interop;
using Everywhere.Modding;
using Everywhere.Modding.DevHost;
using Everywhere.Modding.Hosting.Sources;
using Everywhere.Navigation;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.ProcessIsolation.Hosting;
using Everywhere.ProcessIsolation.Input;
using Everywhere.ProcessIsolation.ModDevHost;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.ProcessIsolation.Watchdog;
using Everywhere.Skills;
using Everywhere.Statistics;
using Everywhere.Statistics.Database;
using Everywhere.Storage;
using Everywhere.Views;
using Everywhere.Views.Pages;
using Everywhere.Web;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Extensions.Logging;

namespace Everywhere.Extensions;

public static class ServiceExtensions
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddApplicationLogging() =>
            services.AddLogging(builder => builder
#if DEBUG
                .SetMinimumLevel(LogLevel.Debug)
#endif
                // Entrance owns the global Serilog logger and closes it after post-exit callbacks run.
                .AddSerilog(dispose: false)
                .AddFilter<SerilogLoggerProvider>("Microsoft.EntityFrameworkCore", LogLevel.Warning));

        /// <summary>Registers Main's process-isolation lifecycle services.</summary>
        public IServiceCollection AddProcessIsolation() =>
            services
                .AddSingleton<HostProcessCoordinator>(sp => new HostProcessCoordinator(
                    sp.GetRequiredService<INamedPipePeerVerifier>(),
                    sp.GetService<IHostsServiceModeManager>()))
                .AddSingleton<IHostConnectionSource>(sp => sp.GetRequiredService<HostProcessCoordinator>())
                .AddSingleton(sp => new ChatVisualService(sp.GetRequiredService<IHostConnectionSource>()))
                .AddSingleton(sp => new DebuggerVisualContext(sp.GetRequiredService<IHostConnectionSource>()))
                .AddSingleton<MainHostControlServer>(sp => MainHostControlServer.Create(
                    sp.GetRequiredService<HostProcessCoordinator>(),
                    sp.GetRequiredService<INamedPipePeerVerifier>()))
                .AddAsyncInitializer<HostProcessCoordinator>()
                .AddAsyncInitializer<MainHostControlServer>();

        /// <summary>
        /// Registers non-spawning process-isolation stubs for isolated mod test hosts so side-effect
        /// child processes (InputHost, AutomationHost, Watchdog) and global control pipes are never launched.
        /// </summary>
        public IServiceCollection AddIsolatedProcessIsolation() =>
            services
                .AddSingleton<HostProcessCoordinator>(sp => new HostProcessCoordinator(
                    sp.GetRequiredService<INamedPipePeerVerifier>(),
                    sp.GetService<IHostsServiceModeManager>()))
                .AddSingleton<IHostConnectionSource>(sp => sp.GetRequiredService<HostProcessCoordinator>())
                .AddSingleton(sp => new ChatVisualService(sp.GetRequiredService<IHostConnectionSource>()))
                .AddSingleton(sp => new DebuggerVisualContext(sp.GetRequiredService<IHostConnectionSource>()))
                .AddSingleton<IShortcutListener, IsolatedShortcutListener>()
                .AddSingleton<IWatchdogManager, IsolatedWatchdogManager>();

        /// <summary>
        /// Registers Main's connection-restoring Input Host proxy for direct use or platform composition.
        /// </summary>
        public IServiceCollection AddInputHostShortcutListener()
        {
            return services
                .AddSingleton(sp => new InputHostShortcutListener(
                    sp.GetRequiredService<IHostConnectionSource>(),
                    sp.GetRequiredService<ILogger<InputHostShortcutListener>>()))
                .AddSingleton<IShortcutListener>(sp => sp.GetRequiredService<InputHostShortcutListener>());
        }

        public IServiceCollection AddSettings() =>
            services
                .AddSingleton<Settings>()
                .AddSingleton<IModSettingsRegistry, ModSettingsRegistry>()
                .AddSingleton<IWebSearchEngineRegistry, WebSearchEngineRegistry>()
                .AddAsyncInitializer<SettingsInitializer>()
                .AddTransient<SoftwareUpdateControl>()
                .AddTransient<HostsStatusControl>()
                .AddTransient<TextSelectionApplicationsControl>()
                .AddTransient<TextSelectionToolbarActionsControl>()
                .AddTransient<TextSelectionToolbarPreview>()
#if WINDOWS
                .AddTransient<HostsServiceModeControl>()
#endif
                .AddTransient<OpenWebBrowserControl>()
                .AddTransient<DebugFeaturesControl>()
                .AddSingleton<FontFamilyCatalog>()
                .AddSingleton<PersistentKeyValueStorage>()
                .AddSingleton<IKeyValueStorage>(sp => sp.GetRequiredService<PersistentKeyValueStorage>())
                .AddAsyncInitializer<PersistentKeyValueStorage>()
                .AddSingleton<PersistentState>();

        public IServiceCollection AddViewsAndViewModels() =>
            services
                .AddSingleton<INavigationService, AppNavigationService>()
                .AddSingleton<UrlProtocolRouter>()
                .AddSingleton<IUrlProtocolHandler, ModUrlProtocolHandler>()
                .AddSingleton<VisualTreeDebugger>()
                .AddSingleton(provider => new ChatLinkInteraction(
                    provider.GetRequiredService<ILinkFileOperations>(),
                    provider.GetRequiredService<WebPreviewService>(),
                    provider.GetRequiredService<Settings>().ChatWindow,
                    provider.GetRequiredService<ILogger<ChatLinkInteraction>>()))
                .AddSingleton<ChatWindowViewModel>()
                .AddSingleton<ChatWindow>()
                .AddSingleton<HomePageViewModel>()
                .AddSingleton<IMainViewNavigationItem, HomePage>()
                .AddSingleton<CustomAssistantPageViewModel>()
                .AddSingleton<IMainViewNavigationItem, CustomAssistantPage>()
                .AddSingleton<PromptPageViewModel>()
                .AddSingleton<IMainViewNavigationItem, PromptPage>()
                .AddTransient<PromptEditorViewModel>()
                .AddTransient<PromptEditorPage>()
                .AddSingleton<ChatPluginPageViewModel>()
                .AddSingleton<IMainViewNavigationItem, ChatPluginPage>()
                .AddSingleton<SkillPageViewModel>()
                .AddSingleton<IMainViewNavigationItem, SkillPage>()
                .AddSingleton<ModPageViewModel>()
                .AddSingleton<IMainViewNavigationItem, ModPage>()
                .AddTransient<IMainViewNavigationItem, SettingsPage>()
                .AddTransient<WelcomeFlow>()
                .AddSingleton<OobeCoordinator>()
                .AddSingleton<ReducedMotionCoordinator>()
                .AddAsyncInitializer<ReducedMotionCoordinator>()
                .AddTransient<ChangeLogViewModel>()
                .AddTransient<ChangeLogView>()
                .AddSingleton<MainViewModel>()
                .AddSingleton<MainView>()
                .AddSingleton<VisualElementEffect>()
                .AddSingleton<IVisualContextScanEffect>(x => x.GetRequiredService<VisualElementEffect>());

        /// <summary>
        /// Registers database factories and storage, allowing final chat and statistics writes
        /// through already-injected dependencies during ordinary DI disposal.
        /// </summary>
        /// <remarks>
        /// The platform entry points await this shutdown sequence after Avalonia exits:
        /// <code>
        /// ServiceProvider.DisposeAsync() marks the root provider as disposed
        ///   -> ChatContextManager.DisposeAsync()
        ///      -> cancel chat work and await its final model/statistics updates
        ///      -> commit the remaining incremental chat writes
        /// </code>
        /// AddDbContextFactory normally stores the application IServiceProvider in its options.
        /// A newly created context can then resolve ILoggerFactory from that provider on its
        /// first operation, even though the factory and its consumer were already constructed.
        /// Such a resolution fails during DI disposal, before the consumer can save its data.
        /// Merely using the options-only registration overload does not remove this dependency.
        ///
        /// Capture the existing ILoggerFactory during options creation, then clear the implicit
        /// application-provider reference. DI constructs the logger factory before these options
        /// and their consumers, so it remains available until their disposal has completed.
        /// This preserves application logging without resolving services from a closed provider.
        /// EF still owns its internal services, and each storage operation still owns its context;
        /// there is no second application container or special shutdown database connection.
        /// </remarks>
        public IServiceCollection AddDatabaseAndStorage() =>
            services
                .AddDbContextFactory<ChatV2DbContext>((provider, options) =>
                {
                    var dbPath = RuntimeConstants.GetDatabasePath("chat-v2.db");
                    options.UseSqlite(
                        new SqliteConnectionStringBuilder
                        {
                            DataSource = dbPath,
                            ForeignKeys = true,
                        }.ToString());
                    options.UseLoggerFactory(provider.GetRequiredService<ILoggerFactory>());
                    options.UseApplicationServiceProvider(null);
                })
                // Prompt Manager owns an isolated database. The built-in default prompt is virtual
                // and is provided by IDefaultPromptProvider rather than inserted into this database.
                .AddDbContextFactory<PromptDbContext>((_, options) =>
                {
                    var dbPath = RuntimeConstants.GetDatabasePath("prompt.db");
                    options.UseSqlite($"Data Source={dbPath}");
                })
                .AddDbContextFactory<StatisticsDbContext>((provider, options) =>
                {
                    var dbPath = RuntimeConstants.GetDatabasePath("statistics.db");
                    options.UseSqlite($"Data Source={dbPath}");
                    // Canceled requests complete their invocation statistics before the final
                    // chat save. Use the same disposal-safe dependencies described above.
                    options.UseLoggerFactory(provider.GetRequiredService<ILoggerFactory>());
                    options.UseApplicationServiceProvider(null);
                })
                .AddSingleton<IDefaultPromptProvider, DefaultPromptProvider>()
                .AddSingleton<IPromptService, PromptService>()
                .AddSingleton<IBlobStorage, BlobStorage>()
                .AddSingleton<ChatTurnStorage>()
                .AddSingleton<IChatContextStorage>(provider => provider.GetRequiredService<ChatTurnStorage>())
                .AddSingleton(provider => new ChatStoreUpgradeService(
                    provider.GetRequiredService<IDbContextFactory<ChatV2DbContext>>(),
                    RuntimeConstants.GetDatabasePath("chat.db"),
                    provider.GetRequiredService<INativeHelper>()))
                .AddSingleton<NotificationCenter>()
                .AddSingleton<INotificationCenter>(x => x.GetRequiredService<NotificationCenter>())
                .AddSingleton(typeof(INotificationPublisher<>), typeof(NotificationPublisher<>))
                .AddSingleton<IStatisticsRecorder, StatisticsRecorder>()
                .AddSingleton<IStatisticsService, StatisticsService>()
                .AddTransient(provider => new ChatV2StoreInitializer(
                    provider.GetRequiredService<IDbContextFactory<ChatV2DbContext>>(),
                    RuntimeConstants.GetDatabasePath("chat.db"),
                    provider.GetRequiredService<ILogger<ChatV2StoreInitializer>>()))
                .AddAsyncInitializer<ChatV2StoreInitializer>()
                .AddAsyncInitializer<ChatStoreUpgradeNoticeInitializer>()
                .AddAsyncInitializer<PromptDbInitializer>()
                .AddAsyncInitializer<StatisticsDbInitializer>()
                .AddAsyncInitializer<StatisticsBackfiller>();

        public IServiceCollection AddChatEssentials() =>
            services
                .AddSingleton<ModelsDevPresetModelProvider>()
                .AddSingleton<IPresetModelCatalogSource>(x => x.GetRequiredService<ModelsDevPresetModelProvider>())
                .AddSingleton<CompositePresetModelProvider>()
                .AddSingleton<IPresetModelProvider>(x => x.GetRequiredService<CompositePresetModelProvider>())
                .AddAsyncInitializer<CompositePresetModelProvider>()
                .AddSingleton<IAuthenticationProviderRegistry, AuthenticationProviderRegistry>()
                .AddSingleton<IModAttachmentRegistry, ModAttachmentRegistry>()
                .AddSingleton<IChatToolRulesetRegistry, ChatToolRulesetRegistry>()
                .AddSingleton<AssistantCatalog>()
                .AddSingleton<AssistantCatalogSynchronizer>()
                .AddAsyncInitializer<AssistantCatalogSynchronizer>()
                .AddSingleton<AssistantSpecializationResolver>()
                .AddSingleton<IModelSessionFactory, ModelSessionFactory>()
                .AddSingleton<IChatPluginManager, ChatPluginManager>()
                .AddSingleton<SkillSource>()
                .AddSingleton<SkillManager>()
                .AddSingleton<ISkillManager>(x => x.GetRequiredService<SkillManager>())
                .AddSingleton<ISkillPromptProvider>(x => x.GetRequiredService<SkillManager>())
                .AddAsyncInitializer<SkillManager>()
                .AddSingleton<FileHandler, PdfFileHandler>()
                .AddSingleton<FileHandler, TextFileHandler>()
                .AddSingleton<FileHandler, BinaryFileHandler>()
                .AddSingleton<FileHandlerContextFactory>()
                .AddSingleton<IChatService, ChatService>()
                .AddSingleton<IWebBrowserHost, WebBrowserHost>()
                .AddChatContextManager()
                .AddManagedMcp()

                // Add built-in plugins
                .AddSingleton<BuiltInChatPlugin, EssentialPlugin>()
                .AddSingleton<BuiltInChatPlugin, VisualContextPlugin>()
                .AddSingleton<BuiltInChatPlugin, FileSystemPlugin>()
                .AddSingleton<BuiltInChatPlugin, WebPlugin>()
                .AddSingleton<BuiltInChatPlugin, TerminalPlugin>()
                .AddSingleton<BuiltInChatPlugin, OfficeCLIPlugin>();

        /// <summary>
        /// Registers the mod manager, configured repository HTTP client, and startup reconciliation initializer.
        /// </summary>
        public IServiceCollection AddModding(ModManagerOptions? options = null)
        {
            services
                .AddHttpClient(ModManager.HttpClientName, static client => client.Timeout = TimeSpan.FromMinutes(5))
                .ConfigurePrimaryHttpMessageHandler(static serviceProvider =>
                    NetworkExtension.CreatePrimaryHttpHandler(
                        serviceProvider.GetService<IWebProxy>(),
                        useProxy: true,
                        allowAutoRedirect: true,
                        useCookies: true));

            return services
                .AddSingleton(sp => new ModManager(sp, options, builtInSources: sp.GetServices<IModRepositorySource>()))
                .AddSingleton<IModManager>(sp => sp.GetRequiredService<ModManager>())
                .AddAsyncInitializer<ModManager>()
                .AddSingleton<ModDevHostService>()
                .AddSingleton<IModDevHostService>(sp => sp.GetRequiredService<ModDevHostService>());
        }
    }

    private sealed class IsolatedShortcutListener : IShortcutListener
    {
        public IDisposable Register(KeyboardShortcut shortcut, Action handler) => Disposable.Empty;

        public IDisposable Register(MouseShortcut shortcut, Action handler) => Disposable.Empty;

        public IKeyboardShortcutScope StartCaptureKeyboardShortcut() => new EmptyShortcutScope();

        private sealed class EmptyShortcutScope : IKeyboardShortcutScope
        {
            public KeyboardShortcut PressingShortcut => default;

            public bool IsDisposed { get; private set; }

            public event IKeyboardShortcutScope.PressingShortcutChangedHandler? PressingShortcutChanged
            {
                add { }
                remove { }
            }

            public event IKeyboardShortcutScope.ShortcutFinishedHandler? ShortcutFinished
            {
                add { }
                remove { }
            }

            public void Dispose() => IsDisposed = true;
        }
    }

    private sealed class IsolatedWatchdogManager : IWatchdogManager
    {
        public Task<WatchdogRegistration?> RegisterProcessAsync(int processId) => Task.FromResult<WatchdogRegistration?>(null);

        public Task<WatchdogRegistration?> RegisterProcessAsync(Process process) =>
            Task.FromResult<WatchdogRegistration?>(null);
    }
}
