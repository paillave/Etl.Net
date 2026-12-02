using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Paillave.Etl.Core;

/// <summary>
/// Resolves a service from the first of its providers that knows it (the ETL's internal services, then the caller's).
/// <para>
/// It is also its own <see cref="IServiceScopeFactory"/>: a scope opens a scope on EVERY underlying provider that can create one, so that a service registered by the caller
/// (a DbContext...) is resolved in, and released with, the caller's scope. Returning the factory of the first provider instead (the internal one) would give scopes that
/// do not know the caller's services at all.
/// </para>
/// </summary>
public class CompositeServiceProvider(params IServiceProvider?[] serviceProviders) : IServiceProvider, IServiceScopeFactory
{
    private readonly IServiceProvider[] _serviceProviders = [.. serviceProviders.Where(sp => sp != null).Cast<IServiceProvider>()];

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(IServiceScopeFactory))
            return this;
        foreach (var serviceProvider in _serviceProviders)
        {
            var service = serviceProvider.GetService(serviceType);
            if (service != null)
                return service;
        }
        return null;
    }

    public IServiceScope CreateScope()
    {
        var scopes = new List<IServiceScope>();
        try
        {
            var providers = _serviceProviders.Select(sp =>
            {
                var scope = sp.GetService<IServiceScopeFactory>()?.CreateScope();
                if (scope == null) return sp;   // a provider that cannot create scopes is used as it is
                scopes.Add(scope);
                return scope.ServiceProvider;
            }).ToArray();
            return new CompositeServiceScope(new CompositeServiceProvider(providers), scopes);
        }
        catch
        {
            for (var i = scopes.Count - 1; i >= 0; i--) scopes[i].Dispose();
            throw;
        }
    }

    private sealed class CompositeServiceScope(IServiceProvider serviceProvider, List<IServiceScope> scopes) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = serviceProvider;
        public void Dispose()
        {
            for (var i = scopes.Count - 1; i >= 0; i--) scopes[i].Dispose();
        }
    }
}
