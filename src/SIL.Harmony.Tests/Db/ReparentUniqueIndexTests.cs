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
/// The sample has no unique index over a foreign key and another column, so this model adds one.
/// </summary>
public class ReparentUniqueIndexTests
{
    private readonly Guid _oldWord = Guid.NewGuid();
    private readonly Guid _newWord = Guid.NewGuid();
    private readonly Guid _movedDefinition = Guid.NewGuid();
    private readonly Guid _otherDefinition = Guid.NewGuid();
    private int _commitTick;

    [Fact]
    public async Task ARowThatMovesAndChangesAnotherColumnOfAUniqueIndexFitsWhereItsOldValueWouldNot()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await using var services = new ServiceCollection()
            .AddCrdtDataSample(builder => builder.UseSqlite(connection, true))
            .BuildServiceProvider();
        var config = services.GetRequiredService<IOptions<HarmonyConfig>>();
        var fastProjection = services.GetRequiredService<FastProjection>();
        var options = new DbContextOptionsBuilder<UniquePartOfSpeechDbContext>().UseSqlite(connection).Options;
        await using var context = new UniquePartOfSpeechDbContext(options, config);
        await context.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        await fastProjection.AddSnapshotsRawAsync(context,
        [
            Snapshot(new Word { Id = _oldWord, Text = "old" }),
            Snapshot(new Word { Id = _newWord, Text = "new" }),
            Snapshot(Definition(_movedDefinition, _oldWord, "noun")),
            Snapshot(Definition(_otherDefinition, _newWord, "noun")),
        ]);

        // the moved definition becomes a verb, so it only clashes with the other definition until its upsert
        await fastProjection.AddSnapshotsRawAsync(context,
        [
            Snapshot(Definition(_movedDefinition, _newWord, "verb")),
            Snapshot(new Word { Id = _oldWord, Text = "old", DeletedAt = DateTimeOffset.UnixEpoch }),
        ]);

        var definitions = await context.Set<Definition>().AsNoTracking()
            .ToDictionaryAsync(d => d.Id, TestContext.Current.CancellationToken);
        definitions[_movedDefinition].WordId.Should().Be(_newWord);
        definitions[_movedDefinition].PartOfSpeech.Should().Be("verb");
        definitions[_otherDefinition].PartOfSpeech.Should().Be("noun");
    }

    private static Definition Definition(Guid id, Guid wordId, string partOfSpeech) =>
        new() { Id = id, WordId = wordId, Text = "a definition", Order = 1, PartOfSpeech = partOfSpeech };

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

    private sealed class UniquePartOfSpeechDbContext(
        DbContextOptions<UniquePartOfSpeechDbContext> options,
        IOptions<HarmonyConfig> crdtConfig) : DbContext(options), ICrdtDbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseCrdt(crdtConfig.Value);
            modelBuilder.Entity<Definition>().HasIndex(d => new { d.WordId, d.PartOfSpeech }).IsUnique();
        }

        public DbSet<Commit> Commits => Set<Commit>();
        public DbSet<ChangeEntity<IChange>> ChangeEntities => Set<ChangeEntity<IChange>>();
        public DbSet<ObjectSnapshot> Snapshots => Set<ObjectSnapshot>();
    }
}
