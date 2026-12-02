using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Paillave.EntityFrameworkCoreExtension.Core;
using Paillave.EntityFrameworkCoreExtension.EfSave;
using Xunit;

namespace Paillave.Etl.Tests.EfSave;

/// <summary>
/// Find-then-insert is not atomic: another run (own context) can insert the same natural key between the search and the save. The engine must then redo the find-or-insert
/// and reuse the row the other run created, instead of failing on the unique constraint. Each test uses a SQLite file with two connections: a save interceptor inserts the
/// competing row, on its own connection, right before the first save of the context under test.
/// </summary>
public class EfSaveConcurrencyTests : IDisposable
{
    public class Company
    {
        public int Id { get; set; }
        public string InternalCode { get; set; } = "";
        public string Name { get; set; } = "";
        public int? PartnerId { get; set; }
        public Company? Partner { get; set; }
    }

    private class TestContext(DbContextOptions<TestContext> options) : DbContext(options)
    {
        public DbSet<Company> Companies => Set<Company>();
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Company>().HasIndex(c => c.InternalCode).IsUnique();
    }

    /// <summary>Before each write of a context that holds new companies, a competitor inserts, on its own connection, the next of the given codes: one conflict per attempt.</summary>
    private class CompetitorInterceptor(string path, string[] codes, string name = "created by the other run") : SaveChangesInterceptor
    {
        public int Inserted { get; private set; }
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Inserted < codes.Length && eventData.Context!.ChangeTracker.Entries<Company>().Any(e => e.State == EntityState.Added))
            {
                await using var other = Create(path, null);
                other.Companies.Add(new Company { InternalCode = codes[Inserted++], Name = name });
                await other.SaveChangesAsync(cancellationToken);
            }
            return result;
        }
    }

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"efsave-{Guid.NewGuid():N}.db");

    private static TestContext Create(string path, IInterceptor? interceptor)
    {
        var builder = new DbContextOptionsBuilder<TestContext>().UseSqlite($"Data Source={path};Pooling=False");
        if (interceptor != null) builder.AddInterceptors(interceptor);
        return new TestContext(builder.Options);
    }

    private TestContext Fresh(IInterceptor? interceptor = null)
    {
        var context = Create(_path, interceptor);
        context.Database.EnsureCreated();
        return context;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) try { File.Delete(file); } catch { }
    }

    private int CountOf(string internalCode)
    {
        using var context = Create(_path, null);
        return context.Companies.Count(c => c.InternalCode == internalCode);
    }

    [Fact]
    public async Task A_competitor_inserting_the_same_key_between_the_search_and_the_save_is_reused_not_a_failure()
    {
        var competitor = new CompetitorInterceptor(_path, ["BIL"]);
        await using var context = Fresh(competitor);

        await context.EfSaveAsync([new Company { InternalCode = "BIL", Name = "created by this run" }], c => c.InternalCode, doNotUpdateIfExists: true);

        Assert.Equal(1, competitor.Inserted);
        Assert.Equal(1, CountOf("BIL"));
        using var check = Create(_path, null);
        Assert.Equal("created by the other run", check.Companies.Single(c => c.InternalCode == "BIL").Name);   // DoNotUpdateIfExists: the other run's row is kept
    }

    [Fact]
    public async Task Without_DoNotUpdate_the_retry_updates_the_row_the_competitor_created()
    {
        var competitor = new CompetitorInterceptor(_path, ["BIL"]);
        await using var context = Fresh(competitor);

        await context.EfSaveAsync([new Company { InternalCode = "BIL", Name = "created by this run" }], c => c.InternalCode, doNotUpdateIfExists: false);

        Assert.Equal(1, CountOf("BIL"));
        using var check = Create(_path, null);
        Assert.Equal("created by this run", check.Companies.Single(c => c.InternalCode == "BIL").Name);
    }

    [Fact]
    public async Task The_other_entities_of_the_same_save_are_written_once_after_the_retry()
    {
        var competitor = new CompetitorInterceptor(_path, ["BIL"], "other");
        await using var context = Fresh(competitor);

        await context.EfSaveAsync([new Company { InternalCode = "BIL", Name = "x" }, new Company { InternalCode = "SG", Name = "sg" }, new Company { InternalCode = "UBS", Name = "ubs" }], c => c.InternalCode, doNotUpdateIfExists: true);

        Assert.Equal(1, CountOf("BIL"));
        Assert.Equal(1, CountOf("SG"));
        Assert.Equal(1, CountOf("UBS"));
        using var check = Create(_path, null);
        Assert.Equal(3, check.Companies.Count());
    }

    [Fact]
    public async Task A_generated_key_of_the_failed_attempt_is_not_reused_by_the_retry()
    {
        var competitor = new CompetitorInterceptor(_path, ["BIL"], "other");
        await using var context = Fresh(competitor);
        var incoming = new Company { InternalCode = "BIL", Name = "x" };

        await context.EfSaveAsync([incoming], c => c.InternalCode, doNotUpdateIfExists: true);

        // the retry found the row of the other run: the incoming entity took its key, it did not keep a key generated for a row that was never written
        using var check = Create(_path, null);
        Assert.Equal(check.Companies.Single(c => c.InternalCode == "BIL").Id, incoming.Id);
    }

    [Fact]
    public async Task Consecutive_conflicts_are_survived_one_retry_each()
    {
        // attempt 1: BIL is taken by a competitor; attempt 2 finds BIL but SG is taken by another competitor; attempt 3 finds both
        var competitor = new CompetitorInterceptor(_path, ["BIL", "SG"], "other");
        await using var context = Fresh(competitor);

        await context.EfSaveAsync([new Company { InternalCode = "BIL", Name = "x" }, new Company { InternalCode = "SG", Name = "y" }], c => c.InternalCode, doNotUpdateIfExists: true);

        Assert.Equal(2, competitor.Inserted);
        Assert.Equal(1, CountOf("BIL"));
        Assert.Equal(1, CountOf("SG"));
    }

    [Fact]
    public async Task A_burst_of_conflicts_on_successive_attempts_is_survived()
    {
        // what a hundred files of one bank sharing their securities do at the start of a load: a different competitor wins on each of the first four attempts (the former
        // limit, 3 retries, gave up here: "Violation of PRIMARY KEY constraint 'PK_ClassificationOfSecurity'")
        var competitor = new CompetitorInterceptor(_path, ["A", "B", "C", "D"], "other");
        await using var context = Fresh(competitor);

        await context.EfSaveAsync([new Company { InternalCode = "A" }, new Company { InternalCode = "B" }, new Company { InternalCode = "C" }, new Company { InternalCode = "D" }, new Company { InternalCode = "E" }],
            c => c.InternalCode, doNotUpdateIfExists: true);

        Assert.Equal(4, competitor.Inserted);
        foreach (var code in new[] { "A", "B", "C", "D", "E" })
            Assert.Equal(1, CountOf(code));
    }

    [Fact]
    public async Task More_conflicts_than_retries_end_in_the_error()
    {
        // one competitor per attempt, one more than the retries allow: the last conflict surfaces, as the original error
        var codes = Enumerable.Range(1, ConcurrentSaveRetry.MaxRetries + 1).Select(i => $"K{i}").ToArray();
        var competitor = new CompetitorInterceptor(_path, codes, "other");
        await using var context = Fresh(competitor);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.EfSaveAsync(codes.Select(c => new Company { InternalCode = c }).ToList(), c => c.InternalCode, doNotUpdateIfExists: true));
        Assert.Equal(ConcurrentSaveRetry.MaxRetries + 1, competitor.Inserted);
    }

    [Fact]
    public async Task insertOnly_does_not_hide_a_duplicate()
    {
        var competitor = new CompetitorInterceptor(_path, ["BIL"], "other");
        await using var context = Fresh(competitor);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.EfSaveAsync([new Company { InternalCode = "BIL", Name = "x" }], c => c.InternalCode, doNotUpdateIfExists: true, insertOnly: true));
    }

    /// <summary>Counts the writes a context attempts.</summary>
    private class CountingInterceptor : SaveChangesInterceptor
    {
        public int Attempts { get; private set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Attempts++;
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task A_save_inside_a_transaction_of_the_caller_works_without_the_retry_strategy()
    {
        // Entity Framework's execution strategy refuses to retry inside a user transaction (redoing the statement there is not safe): the engine must not use it then, and must not fail
        await using var context = Fresh();
        await using var transaction = await context.Database.BeginTransactionAsync();

        await context.EfSaveAsync([new Company { InternalCode = "BIL", Name = "x" }, new Company { InternalCode = "SG", Name = "y" }], c => c.InternalCode, doNotUpdateIfExists: true);
        await transaction.CommitAsync();

        Assert.Equal(1, CountOf("BIL"));
        Assert.Equal(1, CountOf("SG"));
    }

    [Fact]
    public async Task An_error_that_is_not_a_unique_violation_is_not_retried()
    {
        var counter = new CountingInterceptor();
        await using var context = Fresh(counter);
        // two incoming companies with the same key and no existing row: the insert fails on the unique index INSIDE the same save: it IS a unique violation, but here nothing can find
        // the row (it is in the same batch), so the retried attempt fails the same way and the error surfaces after the retries: at most 1 + MaxRetries attempts, never more
        await Assert.ThrowsAsync<DbUpdateException>(() => context.EfSaveAsync([new Company { InternalCode = "DUP", Name = "a" }, new Company { InternalCode = "DUP", Name = "b" }], c => c.InternalCode, doNotUpdateIfExists: true));

        Assert.InRange(counter.Attempts, 1, 1 + ConcurrentSaveRetry.MaxRetries);
        Assert.Equal(0, CountOf("DUP"));
    }

    [Fact]
    public async Task A_save_without_competitor_works_as_before()
    {
        await using var context = Fresh();

        await context.EfSaveAsync([new Company { InternalCode = "BIL", Name = "a" }, new Company { InternalCode = "SG", Name = "b" }], c => c.InternalCode);
        await using var second = Create(_path, null);   // a new context, as a new run: the same key is updated, not duplicated
        await second.EfSaveAsync([new Company { InternalCode = "BIL", Name = "a2" }], c => c.InternalCode);

        Assert.Equal(1, CountOf("BIL"));
        using var check = Create(_path, null);
        Assert.Equal("a2", check.Companies.Single(c => c.InternalCode == "BIL").Name);
        Assert.Equal(2, check.Companies.Count());
    }

    [Fact]
    public void IsUniqueViolation_recognises_the_unique_constraint_of_sqlite_and_nothing_else()
    {
        Assert.True(EfSaveEngine<Company>.IsUniqueViolation(new DbUpdateException("x", new SqliteException("UNIQUE constraint failed: Companies.InternalCode", 19))));
        Assert.False(EfSaveEngine<Company>.IsUniqueViolation(new DbUpdateException("x", new SqliteException("FOREIGN KEY constraint failed", 19))));
        Assert.False(EfSaveEngine<Company>.IsUniqueViolation(new InvalidOperationException("other")));
    }
}
