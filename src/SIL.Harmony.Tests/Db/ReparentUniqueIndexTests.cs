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
        var connection = new SqliteConnection("Data Source=:memory:");
        _services = new ServiceCollection()
            .AddCrdtDataSample(builder => builder.UseSqlite(connection, true))
            .BuildServiceProvider();
        _fastProjection = _services.GetRequiredService<FastProjection>();
        var options = new DbContextOptionsBuilder<UniqueIndexDbContext>().UseSqlite(connection).Options;
        _context = new UniqueIndexDbContext(options, _services.GetRequiredService<IOptions<HarmonyConfig>>());
        await _context.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await _context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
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

    private sealed class UniqueIndexDbContext(
        DbContextOptions<UniqueIndexDbContext> options,
        IOptions<HarmonyConfig> crdtConfig) : DbContext(options), ICrdtDbContext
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
}
