using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Paillave.EntityFrameworkCoreExtension.Core;

namespace Paillave.EntityFrameworkCoreExtension.BulkSave;

public static class DbContextBulkExtensions
{
    public static void BulkSave<T>(this DbContext context, IList<T> entities, CancellationToken cancellationToken, Expression<Func<T, object>>? pivotKey = null, bool doNotUpdateIfExists = false, bool insertOnly = false) where T : class
    {
        var pivotKeys = pivotKey == null ? new Expression<Func<T, object>>[0] : new[] { pivotKey };
        BulkSave(context, entities, pivotKeys, doNotUpdateIfExists, insertOnly, cancellationToken);
    }
    /// <summary>
    /// Saves through a staging table and a MERGE (or a plain INSERT with <paramref name="insertOnly"/>).
    /// The MERGE is not atomic against another MERGE running at the same time on the same natural keys (another import): it may fail on the unique index although the row it
    /// wanted is now there, or be chosen as a deadlock victim. Nothing was written then (one statement), so the whole save is done again, with fresh staging tables
    /// (<see cref="ConcurrentSaveRetry"/>). insertOnly asks for a plain insert: a duplicate is then a genuine error, but a deadlock victim is still redone.
    /// </summary>
    public static void BulkSave<T>(this DbContext context, IList<T> entities, Expression<Func<T, object>>[] pivotKeys, bool doNotUpdateIfExists = false, bool insertOnly = false, CancellationToken cancellationToken = default) where T : class
    {
        void Attempt()
        {
            BulkSaveEngineBase<T> bulkSaveEngine = new BulkSaveEngine<T>(context, pivotKeys);
            bulkSaveEngine.Save(entities, cancellationToken, doNotUpdateIfExists, insertOnly);
        }
        if (insertOnly)
            ConcurrentSaveRetry.Execute(context, Attempt, retryOn: ConcurrentSaveRetry.IsDeadlock);
        else
            ConcurrentSaveRetry.Execute(context, Attempt);
    }
    public static void BulkUpdate<TEntity, TSource>(this DbContext context, IList<TSource> sources, Expression<Func<TSource, TEntity>> updateKey, Expression<Func<TSource, TEntity>> updateValues, CancellationToken cancellationToken = default) where TEntity : class
    {
        BulkUpdateEngineBase<TEntity, TSource> bulkUpdateEngine = new BulkUpdateEngine<TEntity, TSource>(context, updateKey, updateValues);
        bulkUpdateEngine.Update(sources);
    }
}
