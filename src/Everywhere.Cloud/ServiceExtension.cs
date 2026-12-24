using System.Diagnostics.CodeAnalysis;
using System.Net;
using Everywhere.AI;
using Everywhere.Authentication;
using Everywhere.Initialization;
using Everywhere.Navigation;
using Everywhere.ViewModels;
using Everywhere.Views.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Cloud;

public static class ServiceExtension
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers official cloud services. Pass <paramref name="isOffline"/> as <see langword="true"/>
        /// to keep DI service contracts resolvable while skipping background cloud initializers (for isolated dev hosts).
        /// </summary>
        public IServiceCollection AddCloudClient(bool isOffline = false)
        {
            services.AddSingleton<CloudNotificationSource>();
            if (!isOffline)
            {
                services.AddAsyncInitializer<CloudNotificationSource>();
            }
            // Guests use a public transport; authenticated requests reuse the normal token pipeline below.
            services.AddHttpClient(
                    CloudNotificationSource.AnonymousHttpClientName,
                    client =>
                    {
                        if (Uri.TryCreate(CloudConstants.CloudBaseUrl, UriKind.Absolute, out var address))
                        {
                            client.BaseAddress = address;
                        }
                        client.Timeout = TimeSpan.FromSeconds(15);
                    })
                .ConfigurePrimaryHttpMessageHandler(provider =>
                    NetworkExtension.CreatePrimaryHttpHandler(
                        provider.GetRequiredService<IWebProxy>(),
                        useProxy: true,
                        allowAutoRedirect: true,
                        useCookies: true))
                .AddHttpMessageHandler(_ => new UserAgentHandler());

            services.AddHttpClient(
                    CloudPresetModelCatalogSource.HttpClientName,
                    client =>
                    {
                        if (Uri.TryCreate(CloudConstants.CloudBaseUrl, UriKind.Absolute, out var address))
                        {
                            client.BaseAddress = address;
                        }
                        client.Timeout = TimeSpan.FromSeconds(30);
                    })
                .ConfigurePrimaryHttpMessageHandler(provider =>
                    NetworkExtension.CreatePrimaryHttpHandler(
                        provider.GetRequiredService<IWebProxy>(),
                        useProxy: true,
                        allowAutoRedirect: true,
                        useCookies: true))
                .AddHttpMessageHandler(_ => new UserAgentHandler());
            if (!isOffline)
            {
                var cloudCatalogBaseUri = Uri.TryCreate(CloudConstants.CloudBaseUrl, UriKind.Absolute, out var catalogAddress)
                    ? catalogAddress
                    : null;
                services.AddSingleton(provider => new CloudPresetModelCatalogSource(
                    provider.GetRequiredService<IHttpClientFactory>(),
                    provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CloudPresetModelCatalogSource>>(),
                    cloudCatalogBaseUri));
                services.AddSingleton<IPresetModelCatalogSource>(x => x.GetRequiredService<CloudPresetModelCatalogSource>());
            }

            services.AddSingleton<OAuthCloudClient>();
            services.AddSingleton<ICloudClient>(x => x.GetRequiredService<OAuthCloudClient>());
            services.AddSingleton<IUrlProtocolHandler>(x => x.GetRequiredService<OAuthCloudClient>());
            if (!isOffline)
            {
                services.AddAsyncInitializer<OAuthCloudClient>();
            }
            services.AddHttpClient(OAuthCloudClient.TransportName, client => client.Timeout = TimeSpan.FromSeconds(30))
                .RemoveAllLoggers()
                .ConfigurePrimaryHttpMessageHandler(provider => provider.GetRequiredService<IAuthenticationHttpHandlerFactory>().CreateHandler())
                .AddHttpMessageHandler(_ => new UserAgentHandler());
            services.AddTransient<ChatSyncPageViewModel>();
            services.AddSingleton<ChatSyncPage>();
            services.AddSingleton<ChatSyncService>();
            services.AddSingleton<IChatSyncService>(x => x.GetRequiredService<ChatSyncService>());
            if (!isOffline)
            {
                services.AddAsyncInitializer<ChatSyncService>();
            }

            services.AddSingleton<OfficialModelProvider>();
            services.AddSingleton<IOfficialModelProvider>(x => x.GetRequiredService<OfficialModelProvider>());
            if (!isOffline)
            {
                services.AddAsyncInitializer<OfficialModelProvider>();
            }

            AddAuthenticatedHttpClient(services, nameof(ICloudClient), CloudConstants.AIGatewayBaseUrl, TimeSpan.FromSeconds(30));
            AddAuthenticatedHttpClient(services, nameof(CloudNotificationSource), CloudConstants.CloudBaseUrl, TimeSpan.FromSeconds(15));
            // A sync request can stream an entire chat rather than one small part.
            AddAuthenticatedHttpClient(services, nameof(IChatSyncService), CloudConstants.CloudBaseUrl, TimeSpan.FromMinutes(5));
            return services;
        }
    }

    private static void AddAuthenticatedHttpClient(IServiceCollection services, string name, string baseUrl, TimeSpan timeout)
    {
        // This client includes the CloudAuthenticationHandler which:
        // - Automatically adds Bearer token to Authorization header
        // - Handles 401 responses by refreshing the token and retrying
        // Note: Authentication flows (login, token refresh) use the OAuthCloudClient.TransportName HttpClient
        // configured via IAuthenticationHttpHandlerFactory with proxy and security settings.
        services
            .AddHttpClient(
                name,
                client =>
                {
                    if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var address))
                    {
                        client.BaseAddress = address;
                    }

                    client.Timeout = timeout;
                })
            .ConfigurePrimaryHttpMessageHandler(serviceProvider =>
                NetworkExtension.CreatePrimaryHttpHandler(
                    serviceProvider.GetRequiredService<IWebProxy>(),
                    useProxy: true,
                    allowAutoRedirect: true,
                    useCookies: true))
            .AddHttpMessageHandler(x => x.GetRequiredService<ICloudClient>().CreateAuthenticationHandler())
            .AddHttpMessageHandler(_ => new UserAgentHandler());
    }

    /// <summary>
    /// Force override the User-Agent and X-Client-Version headers before send
    /// </summary>
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    private sealed class UserAgentHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var version = $"{App.Version}";
            request.Headers.Remove("User-Agent");
            request.Headers.Add("User-Agent", $"Everywhere/{version}");
            request.Headers.Remove("X-Client-Version");
            request.Headers.Add("X-Client-Version", version);

            return base.SendAsync(request, cancellationToken);
        }
    }
}
