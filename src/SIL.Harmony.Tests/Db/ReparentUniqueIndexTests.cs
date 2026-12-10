using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Db;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Db;

/// <summary>
/// A row that moves off a parent the batch deletes is written before the parent goes (see <see cref="ProjectionOrderTests"/>).
/// The sample has no unique index over a foreign key and another column, so this model adds some.
/// </summary>
public class ReparentUniqueIndexTests : IAsyncLifetime
{
    private readonly Guid _oldWord = Guid.NewGuid();
    private readonly Guid _newWord = Guid.NewGuid();
    private readonly Guid _movedDefinition = Guid.NewGuid();
    private readonly Guid _otherDefinition = Guid.NewGuid();
    private int _commitTick;

    private ServiceProvider _services = null!;
    private UniqueIndexDbContext _context = null!;
    private FastProjection _fastProjection = null!;

    public async ValueTask InitializeAsync()
    {
        _services = new ServiceCollection()
            .AddCrdtDataSample(builder => builder.UseSqlite(new SqliteConnection("Data Source=:memory:"), true))
            .BuildServiceProvider();
        _fastProjection = _services.GetRequiredService<FastProjection>();
        _context = await CreateContext<UniqueIndexDbContext>((options, config) => new UniqueIndexDbContext(options, config));
    }

    /// <summary>EF caches a model per context type, so a model with other mappings needs its own type and database</summary>
    private async Task<UniqueIndexDbContext> CreateContext<TContext>(
        Func<DbContextOptions, IOptions<HarmonyConfig>, UniqueIndexDbContext> create) where TContext : UniqueIndexDbContext
    {
        var options = new DbContextOptionsBuilder<TContext>().UseSqlite(new SqliteConnection("Data Source=:memory:")).Options;
        var context = create(options, _services.GetRequiredService<IOptions<HarmonyConfig>>());
        await context.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        return context;
    }

    public async ValueTask DisposeAsync()
    {
        await _context.DisposeAsync();
        await _services.DisposeAsync();
    }

    [Fact]
    public async Task ARowThatMovesAndChangesAnotherColumnOfAUniqueIndexFitsWhereItsOldValueWouldNot()
    {
        await Project(
            new Word { Id = _oldWord, Text = "old" },
            new Word { Id = _newWord, Text = "new" },
            Definition(_movedDefinition, _oldWord, "noun", "moved"),
            Definition(_otherDefinition, _newWord, "noun", "other"));

        // the moved definition becomes a verb, so it only clashes with the other definition until its upsert
        await Project(
            Definition(_movedDefinition, _newWord, "verb", "moved"),
            new Word { Id = _oldWord, Text = "old", DeletedAt = DateTimeOffset.UnixEpoch });

        var definitions = await Definitions();
        definitions[_movedDefinition].WordId.Should().Be(_newWord);
        definitions[_movedDefinition].PartOfSpeech.Should().Be("verb");
        definitions[_otherDefinition].PartOfSpeech.Should().Be("noun");
    }

    [Fact]
    public async Task AColumnOfAUniqueIndexThatOverlapsOneOverAForeignKeyIsWrittenWithIt()
    {
        var thirdWord = Guid.NewGuid();
        await Project(
            new Word { Id = _oldWord, Text = "old" },
            new Word { Id = _newWord, Text = "new" },
            new Word { Id = thirdWord, Text = "third" },
            Definition(_movedDefinition, _oldWord, "noun", "shared"),
            Definition(_otherDefinition, thirdWord, "verb", "shared"));

        // (verb, shared) is the other definition's until the moved one's text changes too
        await Project(
            Definition(_movedDefinition, _newWord, "verb", "its own"),
            new Word { Id = _oldWord, Text = "old", DeletedAt = DateTimeOffset.UnixEpoch });

        var moved = (await Definitions())[_movedDefinition];
        moved.WordId.Should().Be(_newWord);
        moved.Text.Should().Be("its own");
    }

    [Fact]
    public async Task ARowWhoseReferenceIsSetNullTakesTheUniqueValueOfTheRowItReferencedWhenThatRowIsDeleted()
    {
        var target = Guid.NewGuid();
        var referenced = Guid.NewGuid();
        var referencing = Guid.NewGuid();
        await Project(
            new Word { Id = target, Text = "target" },
            new Word { Id = referenced, Text = "taken", AntonymId = target },
            new Word { Id = referencing, Text = "old", AntonymId = referenced });

        // the antonym reference is ON DELETE SET NULL, so the referencing word needs no write before the delete
        await Project(
            new Word { Id = referenced, Text = "taken", AntonymId = target, DeletedAt = DateTimeOffset.UnixEpoch },
            new Word { Id = referencing, Text = "taken", AntonymId = target });

        var word = await _context.Set<Word>().AsNoTracking()
            .SingleAsync(w => w.Id == referencing, TestContext.Current.CancellationToken);
        word.AntonymId.Should().Be(target);
        word.Text.Should().Be("taken");
    }

    /// <summary>
    /// The open case: with a cascading self-reference, the row about to be deleted can hold the very value the moving
    /// row takes. Writing the moving row's unique-index columns before that delete collides with it, and writing only
    /// its foreign key would break <see cref="ARowThatMovesAndChangesAnotherColumnOfAUniqueIndexFitsWhereItsOldValueWouldNot"/>.
    /// </summary>
    [Fact]
    public async Task ARowWhoseReferenceCascadesTakesTheUniqueValueOfTheRowItReferencedWhenThatRowIsDeleted()
    {
        await _context.DisposeAsync();
        _context = await CreateContext<CascadingAntonymDbContext>((options, config) => new CascadingAntonymDbContext(options, config));
        var target = Guid.NewGuid();
        var referenced = Guid.NewGuid();
        var referencing = Guid.NewGuid();
        await Project(
            new Word { Id = target, Text = "target" },
            new Word { Id = referenced, Text = "taken", AntonymId = target },
            new Word { Id = referencing, Text = "old", AntonymId = referenced },
            Definition(_movedDefinition, referencing, "noun", "below the moving word"));

        await Project(
            new Word { Id = referenced, Text = "taken", AntonymId = target, DeletedAt = DateTimeOffset.UnixEpoch },
            new Word { Id = referencing, Text = "taken", AntonymId = target });

        var word = await _context.Set<Word>().AsNoTracking()
            .SingleAsync(w => w.Id == referencing, TestContext.Current.CancellationToken);
        word.AntonymId.Should().Be(target);
        word.Text.Should().Be("taken");
        (await Definitions()).Should().ContainKey(_movedDefinition, "its word moved off the deleted word before that delete cascaded");
    }

    private Task Project(params IObjectBase[] entities) =>
        _fastProjection.AddSnapshotsRawAsync(_context, [.. entities.Select(Snapshot)]);

    private Task<Dictionary<Guid, Definition>> Definitions() =>
        _context.Set<Definition>().AsNoTracking().ToDictionaryAsync(d => d.Id, TestContext.Current.CancellationToken);

    private static Definition Definition(Guid id, Guid wordId, string partOfSpeech, string text) =>
        new() { Id = id, WordId = wordId, Text = text, Order = 1, PartOfSpeech = partOfSpeech };

    private ObjectSnapshot Snapshot(IObjectBase entity)
    {
        var commit = new Commit(Guid.NewGuid())
        {
            ClientId = Guid.Empty,
            HybridDateTime = new HybridDateTime(new DateTime(2000, 1, 1), _commitTick++),
            ChangeEntities =
            [
                new ChangeEntity<IChange>
                {
                    Change = new SetWordTextChange(entity.Id, "unused"),
                    CommitId = default,
                    EntityId = entity.Id,
                    Index = 0
                }
            ]
        };
        return new ObjectSnapshot(entity, commit, false);
    }

    private class UniqueIndexDbContext(DbContextOptions options, IOptions<HarmonyConfig> crdtConfig)
        : DbContext(options), ICrdtDbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseCrdt(crdtConfig.Value);
            modelBuilder.Entity<Definition>().HasIndex(d => new { d.WordId, d.PartOfSpeech }).IsUnique();
            modelBuilder.Entity<Definition>().HasIndex(d => new { d.PartOfSpeech, d.Text }).IsUnique();
            modelBuilder.Entity<Word>().HasIndex(w => new { w.AntonymId, w.Text }).IsUnique();
        }

        public DbSet<Commit> Commits => Set<Commit>();
        public DbSet<ChangeEntity<IChange>> ChangeEntities => Set<ChangeEntity<IChange>>();
        public DbSet<ObjectSnapshot> Snapshots => Set<ObjectSnapshot>();
    }

    private sealed class CascadingAntonymDbContext(DbContextOptions options, IOptions<HarmonyConfig> crdtConfig)
        : UniqueIndexDbContext(options, crdtConfig)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Word>().HasOne(w => w.Antonym).WithMany().HasForeignKey(w => w.AntonymId)
                .OnDelete(DeleteBehavior.Cascade);
        }
    }
}
