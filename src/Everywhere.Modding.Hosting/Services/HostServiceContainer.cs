using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Autofac;
using Autofac.Builder;
using Autofac.Core;
using Autofac.Core.Resolving.Pipeline;
using Autofac.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Modding.Hosting.Services;

/// <summary>
/// Owns application services and creates activation-local scopes for collectible mod services.
/// Continue registering services through IServiceCollection; mods use IModContext.Services.
/// </summary>
public sealed class HostServiceContainer : IKeyedServiceProvider, IDisposable, IAsyncDisposable, IModServiceBoundaryFactory
{
    private static readonly ConditionalWeakTable<IComponentRegistration, object> GuardedRegistrations = new();
    private static readonly object GuardedMarker = new();

    private readonly IContainer _container;
    private readonly AutofacServiceProvider _provider;
    private readonly HostRegistrationSources _registrationSources;

    /// <summary>
    /// Builds the application container with scope-local native relationships and generic ownership
    /// filters. Activations bind collectible services and inherit host services through Autofac.
    /// </summary>
    public HostServiceContainer(IServiceCollection services)
    {
        ModReflectionCache.EnsurePinned();
        var registrations = services.ToArray();
        _registrationSources = new HostRegistrationSources(registrations.Where(service => service.ServiceType.IsGenericTypeDefinition));

        var builder = new ContainerBuilder();
        builder.RegisterCallback(static registryBuilder =>
        {
            registryBuilder.Registered += static (_, args) =>
            {
                AttachDefaultContextualReflectionGuard(args.ComponentRegistration);
            };
        });
        builder.Populate(registrations.Where(service => !service.ServiceType.IsGenericTypeDefinition));
        _registrationSources.RegisterHost(builder);
        builder.RegisterInstance(this).As<IModServiceBoundaryFactory>().ExternallyOwned();
        _container = builder.Build(ContainerBuildOptions.ExcludeDefaultModules);
        _provider = new AutofacServiceProvider(_container);
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType) => _provider.GetService(serviceType);

    /// <inheritdoc />
    public object? GetKeyedService(Type serviceType, object? serviceKey) => _provider.GetKeyedService(serviceType, serviceKey);

    /// <inheritdoc />
    public object GetRequiredKeyedService(Type serviceType, object? serviceKey) => _provider.GetRequiredKeyedService(serviceType, serviceKey);

    /// <summary>
    /// Creates one scope per activation. Local Populate also owns the standard scope factory so
    /// IServiceScopeFactory cannot accidentally create a sibling under the application root.
    /// Mod entries themselves remain lifecycle-owned and are not registered with the container.
    /// </summary>
    ModServiceBoundary IModServiceBoundaryFactory.CreateBoundary(AssemblyLoadContext context)
    {
        var scope = _container.BeginLoadContextLifetimeScope(
            context,
            builder =>
            {
                _registrationSources.RegisterActivation(builder);
                builder.Populate([]);
                builder.Register(component => new ModServiceBoundary(component.Resolve<ILifetimeScope>()))
                    .As<ModServiceBoundary>()
                    .As<IServiceProvider>()
                    .As<IServiceScopeFactory>()
                    .As<IServiceProviderIsService>()
                    .As<IServiceProviderIsKeyedService>()
                    .As<IKeyedServiceProvider>()
                    .InstancePerLifetimeScope()
                    .ExternallyOwned();
            });

        return scope.Resolve<ModServiceBoundary>();
    }

    /// <summary>
    /// Resets any active collectible contextual reflection scope before activating host-owned components
    /// so lazy host singletons never bind reflection or UI caches to a caller mod's collectible context.
    /// </summary>
    internal static void AttachDefaultContextualReflectionGuard(IComponentRegistration registration)
    {
        if (!GuardedRegistrations.TryAdd(registration, GuardedMarker))
        {
            return;
        }

        registration.PipelineBuilding += static (_, pipeline) =>
        {
            pipeline.Use(
                PipelinePhase.Activation,
                MiddlewareInsertionMode.StartOfPhase,
                static (context, next) =>
                {
                    if (AssemblyLoadContext.CurrentContextualReflectionContext is not null)
                    {
                        using var _ = AssemblyLoadContext.EnterContextualReflection(null);
                        next(context);
                        return;
                    }

                    next(context);
                });
        };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            _provider.Dispose();
        }
        finally
        {
            _registrationSources.Dispose();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _provider.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _registrationSources.Dispose();
        }
    }
}
