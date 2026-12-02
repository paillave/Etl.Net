using System;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Paillave.Etl.Tests.EfSave;

/// <summary>
/// The context a node uses for a unit of work comes from dependency injection: it belongs to the container. Releasing it there (instead of through a scope) released it a
/// second time when the container disposed it, and with a pooled context the second release took the instance away from whoever the pool had lent it to in between.
/// </summary>
public class DbContextScopeTests : IDisposable
{
    private class Ctx(DbContextOptions<Ctx> options) : DbContext(options)
    {
        public DbSet<Row> Rows => Set<Row>();
    }
    public class Row
    {
        public int Id { get; set; }
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    public DbContextScopeTests()
    {
        _connection.Open();
        using var ctx = new Ctx(new DbContextOptionsBuilder<Ctx>().UseSqlite(_connection).Options);
        ctx.Database.EnsureCreated();
    }
    public void Dispose() => _connection.Dispose();

    [Fact]
    public void A_scoped_pooled_context_of_the_etl_is_still_usable_after_the_units_of_work()
    {
        // like AddDbContextPool: ONE context per scope; the ETL's scope keeps using it while its nodes open units of work
        var services = new ServiceCollection();
        services.AddDbContextPool<Ctx>(o => o.UseSqlite(_connection));
        services.AddScoped<DbContext>(sp => sp.GetRequiredService<Ctx>());
        using var root = services.BuildServiceProvider();
        using var etlScope = root.CreateScope();

        for (var chunk = 0; chunk < 3; chunk++)
        {
            using var unit = etlScope.ServiceProvider.CreateDbContextScope();
            _ = unit.Context.Set<Row>().Count();
        }

        // before the fix the unit of work disposed the scoped context itself: the ETL's scope then held a disposed context
        Assert.Null(Record.Exception(() => etlScope.ServiceProvider.GetRequiredService<DbContext>().Set<Row>().Count()));
    }

    [Fact]
    public void A_pooled_context_owned_by_the_scope_is_released_once_and_never_taken_from_its_next_borrower()
    {
        // like PMSv2: a new context per resolution, leased from ONE pool shared by the process, disposed by the scope that resolved it (MS DI tracks disposable transients)
        var options = new DbContextOptionsBuilder<Ctx>().UseSqlite(_connection).Options;
        var pool = new PooledDbContextFactory<Ctx>(options);
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<Ctx>>(pool);
        services.AddTransient<DbContext>(sp => sp.GetRequiredService<IDbContextFactory<Ctx>>().CreateDbContext());
        using var root = services.BuildServiceProvider();

        var etlScope = root.CreateScope();
        DbContext unitContext;
        using (var unit = etlScope.ServiceProvider.CreateDbContextScope())
        {
            unitContext = unit.Context;
            _ = unitContext.Set<Row>().Count();
        }

        // another ETL, at the same time: the pool lends it the same instance
        using var otherScope = root.CreateScope();
        var other = otherScope.ServiceProvider.GetRequiredService<DbContext>();
        Assert.Same(unitContext, other);

        // the first ETL ends: its scope must not release the instance again
        etlScope.Dispose();
        Assert.Null(Record.Exception(() => other.Set<Row>().Count()));
    }

    private sealed class ProviderWithoutScopes(DbContext context) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(DbContext) ? context : null;
    }

    [Fact]
    public void A_provider_that_cannot_create_scopes_keeps_the_former_behaviour()
    {
        var context = new Ctx(new DbContextOptionsBuilder<Ctx>().UseSqlite(_connection).Options);
        using (var unit = new ProviderWithoutScopes(context).CreateDbContextScope())
            _ = unit.Context.Set<Row>().Count();

        Assert.Throws<ObjectDisposedException>(() => context.Set<Row>().Count());
    }
}
