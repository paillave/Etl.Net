using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Paillave.EntityFrameworkCoreExtension.Core;
using Xunit;

namespace Paillave.Etl.Tests.EfSave;

/// <summary>
/// The retry shared by the Entity Framework save and the MERGE (BulkSave): a save that lost a race against another import (unique key taken in between, or chosen as
/// deadlock victim) is done again; anything else fails at once, and nothing is redone inside a transaction of the caller.
/// </summary>
public class ConcurrentSaveRetryTests : IDisposable
{
    private class EmptyContext(DbContextOptions<EmptyContext> options) : DbContext(options);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"retry-{Guid.NewGuid():N}.db");

    private EmptyContext Context()
    {
        var context = new EmptyContext(new DbContextOptionsBuilder<EmptyContext>().UseSqlite($"Data Source={_path};Pooling=False").Options);
        context.Database.EnsureCreated();
        return context;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) try { File.Delete(file); } catch { }
    }

    /// <summary>A SqlException as SQL Server raises it (its constructors are internal): one error with the given number.</summary>
    private static SqlException SqlServerError(int number, string message)
    {
        var errorCtor = typeof(SqlError).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .OrderByDescending(c => c.GetParameters().Length).First();
        var args = errorCtor.GetParameters().Select(p => p.ParameterType switch
        {
            var t when t == typeof(int) && p.Name == "infoNumber" => (object)number,
            var t when t == typeof(string) && p.Name == "errorMessage" => message,
            var t when t == typeof(string) => "x",
            var t when t == typeof(Exception) => null!,
            var t when t.IsValueType => Activator.CreateInstance(t)!,
            _ => null!,
        }).ToArray();
        var error = (SqlError)errorCtor.Invoke(args);
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), true)!;
        typeof(SqlErrorCollection).GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(errors, [error]);
        var create = typeof(SqlException).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Where(m => m.Name == "CreateException").OrderBy(m => m.GetParameters().Length).First();
        var createArgs = create.GetParameters().Select(p => p.ParameterType == typeof(SqlErrorCollection) ? errors : p.ParameterType == typeof(string) ? "16.0" : (p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)).ToArray();
        return (SqlException)create.Invoke(null, createArgs)!;
    }

    private static readonly Func<Exception> Deadlock = () => new DbUpdateException("save failed", SqlServerError(1205, "Transaction (Process ID 109) was deadlocked on lock resources with another process and has been chosen as the deadlock victim. Rerun the transaction."));
    private static readonly Func<Exception> DuplicateKey = () => SqlServerError(2601, "Cannot insert duplicate key row in object 'Entities.Entity' with unique index 'IX_Entity_Discriminator_InternalCode_TenantId'.");
    private static readonly Func<Exception> PrimaryKey = () => new DbUpdateException("save failed", SqlServerError(2627, "Violation of PRIMARY KEY constraint 'PK_ClassificationOfSecurity'."));
    private static readonly Func<Exception> ForeignKey = () => SqlServerError(547, "The INSERT statement conflicted with the FOREIGN KEY constraint.");

    [Fact]
    public void The_sql_server_errors_of_a_lost_race_are_recognised_and_nothing_else()
    {
        Assert.True(ConcurrentSaveRetry.IsDeadlock(Deadlock()));
        Assert.True(ConcurrentSaveRetry.IsLostRace(Deadlock()));
        Assert.True(ConcurrentSaveRetry.IsUniqueViolation(DuplicateKey()));
        Assert.True(ConcurrentSaveRetry.IsUniqueViolation(PrimaryKey()));
        Assert.False(ConcurrentSaveRetry.IsDeadlock(PrimaryKey()));
        Assert.False(ConcurrentSaveRetry.IsUniqueViolation(Deadlock()));
        Assert.False(ConcurrentSaveRetry.IsLostRace(ForeignKey()));
        Assert.False(ConcurrentSaveRetry.IsLostRace(new InvalidOperationException("Transaction was deadlocked")));
    }

    [Fact]
    public void A_merge_chosen_as_deadlock_victim_is_done_again()
    {
        using var context = Context();
        var attempts = 0;
        ConcurrentSaveRetry.Execute(context, () => { if (++attempts == 1) throw Deadlock(); });
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void A_merge_failing_on_the_unique_index_is_done_again_with_the_preparation_before_each_retry()
    {
        using var context = Context();
        var attempts = 0;
        var prepared = 0;
        ConcurrentSaveRetry.Execute(context, () => { if (++attempts <= 2) throw DuplicateKey(); }, () => prepared++);
        Assert.Equal(3, attempts);
        Assert.Equal(2, prepared);
    }

    [Fact]
    public async Task An_entity_framework_save_chosen_as_deadlock_victim_is_done_again()
    {
        await using var context = Context();
        var attempts = 0;
        await ConcurrentSaveRetry.ExecuteAsync(context, () => ++attempts == 1 ? Task.FromException(Deadlock()) : Task.CompletedTask);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void Another_error_is_not_retried()
    {
        using var context = Context();
        var attempts = 0;
        Assert.Throws<SqlException>(() => ConcurrentSaveRetry.Execute(context, () => { attempts++; throw ForeignKey(); }));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void An_insert_only_save_redoes_a_deadlock_but_not_a_duplicate()
    {
        using var context = Context();
        var attempts = 0;
        ConcurrentSaveRetry.Execute(context, () => { if (++attempts == 1) throw Deadlock(); }, retryOn: ConcurrentSaveRetry.IsDeadlock);
        Assert.Equal(2, attempts);

        attempts = 0;
        Assert.Throws<SqlException>(() => ConcurrentSaveRetry.Execute(context, () => { attempts++; throw DuplicateKey(); }, retryOn: ConcurrentSaveRetry.IsDeadlock));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void Inside_a_transaction_of_the_caller_the_save_runs_once()
    {
        using var context = Context();
        using var transaction = context.Database.BeginTransaction();
        var attempts = 0;
        Assert.Throws<DbUpdateException>(() => ConcurrentSaveRetry.Execute(context, () => { attempts++; throw Deadlock(); }));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void When_every_attempt_loses_the_original_error_surfaces_after_the_last_retry()
    {
        using var context = Context();
        var attempts = 0;
        var error = Assert.Throws<DbUpdateException>(() => ConcurrentSaveRetry.Execute(context, () => { attempts++; throw Deadlock(); }));
        Assert.True(ConcurrentSaveRetry.IsDeadlock(error));
        Assert.Equal(ConcurrentSaveRetry.MaxRetries + 1, attempts);
    }
}
