using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Paillave.Etl.EntityFrameworkCore;

/// <summary>
/// The DbContext a node uses for one unit of work (a chunk to save, a lookup batch...), released at the end of that unit.
/// <para>
/// The context comes from dependency injection, so it belongs to the container, never to this class: disposing it here would release it a second time when the container
/// disposes it in turn. With a POOLED context, the instance is back in the pool after the first dispose and may already be lent to another consumer (another ETL running at
/// the same time) when the second dispose happens: that consumer then loses its context and its connection in the middle of its work ("Cannot access a disposed context
/// instance", "Internal connection fatal error", or two threads blocked on the same MARS connection).
/// </para>
/// <para>
/// So the unit of work opens its own DI scope, resolves the context in it and disposes the SCOPE: the container releases the context exactly once, and nothing survives the
/// unit of work (no accumulation of contexts in the ETL's scope until the end of the run). A provider that cannot create scopes keeps the former behaviour.
/// </para>
/// </summary>
internal sealed class DbContextScope : IDisposable
{
    private readonly IServiceScope? _scope;
    public DbContext Context { get; }

    private DbContextScope(DbContext context, IServiceScope? scope)
    {
        Context = context;
        _scope = scope;
    }

    public static DbContextScope Create(IServiceProvider services, string? key = null, Type? dbContextType = null)
    {
        var scope = services.GetService<IServiceScopeFactory>()?.CreateScope();
        try
        {
            var provider = scope?.ServiceProvider ?? services;
            DbContext? ctx = key != null
                ? provider.GetKeyedService<DbContext>(key)
                : dbContextType != null
                    ? provider.GetService(dbContextType) as DbContext
                    : provider.GetService<DbContext>();

            return new DbContextScope(ctx ?? throw new InvalidOperationException(
                $"No DbContext could be resolved. Check your dependency injection configuration."), scope);
        }
        catch
        {
            scope?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_scope != null)
            _scope.Dispose();   // the container disposes the context it created for this scope, once
        else
            Context.Dispose();  // no scope support: former behaviour
    }
}
