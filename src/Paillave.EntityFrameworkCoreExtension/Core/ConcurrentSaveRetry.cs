using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Paillave.EntityFrameworkCoreExtension.Core;

/// <summary>
/// Redoes a save that lost a race against another save running at the same time (the imports run in parallel, each on its own context).
/// <para>
/// A find-or-insert, an Entity Framework one (search then SaveChanges) or a MERGE without HOLDLOCK, is not atomic between two connections: the other one may insert the same
/// natural key between the search and the insert (unique/primary key violation, SQL Server 2601/2627), or the two may lock the same rows in a different order and SQL Server
/// kills one of them (deadlock victim, 1205, "Rerun the transaction"). In both cases nothing of the failed statement was written (SaveChanges and MERGE are atomic), so the
/// whole save is simply done again: the search now finds the row the other save inserted.
/// </para>
/// <para>
/// It is Entity Framework's own execution strategy, switched on for this ONE operation (the contexts are not configured with EnableRetryOnFailure, and must not be: that
/// would change every operation of the application): progressive delay with jitter, cancellation, and no retry inside a transaction opened by the caller (redoing the
/// statement there would not be safe, the save runs once as before). When many saves fight for the same keys at once (a hundred files of the same bank sharing their
/// securities), one attempt can lose against another competitor each time: hence several attempts and delays of up to a few seconds.
/// </para>
/// </summary>
public static class ConcurrentSaveRetry
{
    /// <summary>How many more times a save is attempted after losing a race.</summary>
    public const int MaxRetries = 6;
    /// <summary>Longest wait between two attempts (the delays grow 0 s, ~1 s, ~3 s, then this value).</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    /// <summary>True when the failure means another save won the race: unique/primary key violation (SQL Server 2601, 2627, or the unique constraint message of the other
    /// providers such as SQLite) or deadlock victim (SQL Server 1205).</summary>
    public static bool IsLostRace(Exception exception) => IsUniqueViolation(exception) || IsDeadlock(exception);

    public static bool IsUniqueViolation(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (HasSqlServerError(current, 2601, 2627))
                return true;
            if (current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsDeadlock(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
            if (HasSqlServerError(current, 1205))
                return true;
        return false;
    }

    private static bool HasSqlServerError(Exception exception, params int[] numbers)
        => exception is Microsoft.Data.SqlClient.SqlException sqlException
            && sqlException.Errors.Cast<Microsoft.Data.SqlClient.SqlError>().Any(e => numbers.Contains(e.Number));

    /// <summary>Runs <paramref name="operation"/>, again after <paramref name="beforeRetry"/> each time it loses a race; the last failure is thrown as it was.</summary>
    public static async Task ExecuteAsync(DbContext context, Func<Task> operation, Action? beforeRetry = null, CancellationToken cancellationToken = default)
    {
        if (context.Database.CurrentTransaction != null)
        {
            await operation();
            return;
        }
        var strategy = new LostRaceRetryStrategy(context, beforeRetry, null);
        try
        {
            await strategy.ExecuteAsync(async ct => { await operation(); return true; }, cancellationToken);
        }
        // the strategy wraps the last failure when it gives up: callers (and the message shown to the people) expect the original error, as before
        catch (RetryLimitExceededException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
        }
    }

    /// <summary>Synchronous <see cref="ExecuteAsync"/>.</summary>
    /// <param name="retryOn">Which failures are redone; every lost race (<see cref="IsLostRace"/>) by default.</param>
    public static void Execute(DbContext context, Action operation, Action? beforeRetry = null, Func<Exception, bool>? retryOn = null)
    {
        if (context.Database.CurrentTransaction != null)
        {
            operation();
            return;
        }
        var strategy = new LostRaceRetryStrategy(context, beforeRetry, retryOn);
        try
        {
            strategy.Execute(operation);
        }
        catch (RetryLimitExceededException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
        }
    }

    private sealed class LostRaceRetryStrategy(DbContext context, Action? beforeRetry, Func<Exception, bool>? retryOn) : ExecutionStrategy(context, MaxRetries, MaxDelay)
    {
        protected override bool ShouldRetryOn(Exception exception) => (retryOn ?? IsLostRace)(exception);
        protected override void OnRetry() => beforeRetry?.Invoke();
    }
}
