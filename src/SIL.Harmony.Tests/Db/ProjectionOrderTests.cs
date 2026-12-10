using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Entities;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Db;

/// <summary>
/// One batch of projected writes removes rows and writes others. A row that moves away from a parent the batch
/// removes must leave before the parent's row goes, or the database deletes it and everything below it
/// (ON DELETE CASCADE), and only the rows the batch writes come back.
/// </summary>
public class ProjectionOrderTests() : DataModelTestBase(configure: services => services.Configure<HarmonyConfig>(config =>
    config.ModelVersionBuilder.Add(config.ModelVersionBuilder.Versions[^1].Number + 1, "Projection order tests", v => v
        .Change<MoveDefinitionChange>()
        .Change<MoveWordTagChange>()
        .Change<DeleteChange<WordTag>>())))
{
    /// <summary>moves a definition to another word, which no change of the sample does</summary>
    public class MoveDefinitionChange(Guid entityId, Guid wordId) : EditChange<Definition>(entityId), ISelfNamedType<MoveDefinitionChange>
    {
        public Guid WordId { get; } = wordId;

        public override ValueTask ApplyChange(Definition entity, IChangeContext context)
        {
            //WordId is init-only because the sample never moves a definition
            typeof(Definition).GetProperty(nameof(Definition.WordId))!.SetValue(entity, WordId);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>moves a word's tag to another word, which no change of the sample does</summary>
    public class MoveWordTagChange(Guid entityId, Guid wordId) : EditChange<WordTag>(entityId), ISelfNamedType<MoveWordTagChange>
    {
        public Guid WordId { get; } = wordId;

        public override ValueTask ApplyChange(WordTag entity, IChangeContext context)
        {
            //WordId is init-only because the sample never moves a tag
            typeof(WordTag).GetProperty(nameof(WordTag.WordId))!.SetValue(entity, WordId);
            return ValueTask.CompletedTask;
        }
    }

    private readonly Guid _oldWord = Guid.NewGuid();
    private readonly Guid _newWord = Guid.NewGuid();
    private readonly Guid _definition = Guid.NewGuid();
    private readonly Guid _example = Guid.NewGuid();

    private async Task<Example?> ProjectedExample() =>
        await DbContext.Set<Example>().AsNoTracking().SingleOrDefaultAsync(e => e.Id == _example, TestContext.Current.CancellationToken);

    private async Task<Definition?> ProjectedDefinition() =>
        await DbContext.Set<Definition>().AsNoTracking().SingleOrDefaultAsync(d => d.Id == _definition, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARowMovedOffAParentTheSameBatchDeletesKeepsItsChildren(bool newParentIsCreatedInTheBatch)
    {
        await WriteNextChange(SetWord(_oldWord, "old"));
        if (!newParentIsCreatedInTheBatch) await WriteNextChange(SetWord(_newWord, "new"));
        await WriteNextChange(NewDefinition(_oldWord, "a definition", "noun", definitionId: _definition));
        await WriteNextChange(NewExampleChange.FromString(_definition, "an example", _example));

        List<Commit> batch = [];
        if (newParentIsCreatedInTheBatch) batch.Add(NextCommit(SetWord(_newWord, "new")));
        batch.Add(NextCommit(new MoveDefinitionChange(_definition, _newWord)));
        batch.Add(NextCommit(DeleteWord(_oldWord)));
        await AddCommitsViaSync(batch);

        (await ProjectedDefinition())!.WordId.Should().Be(_newWord);
        (await ProjectedExample()).Should().NotBeNull("its definition moved to another word before the old word was deleted");
    }

    /// <summary>WordTag has a unique index over its foreign keys, which the moved tag's new keys only fit once the delete ran</summary>
    [Fact]
    public async Task ARowMovedOffADeletedParentCanTakeAUniqueValueADeleteFreesInTheSameBatch()
    {
        var tag = Guid.NewGuid();
        var movedTag = Guid.NewGuid();
        var deletedTag = Guid.NewGuid();
        await WriteNextChange(SetWord(_oldWord, "old"));
        await WriteNextChange(SetWord(_newWord, "new"));
        await WriteNextChange(SetTag(tag, "tag"));
        await WriteNextChange(TagWord(_oldWord, tag, movedTag));
        await WriteNextChange(TagWord(_newWord, tag, deletedTag));

        await AddCommitsViaSync([
            NextCommit(new DeleteChange<WordTag>(deletedTag)),
            NextCommit(new MoveWordTagChange(movedTag, _newWord)),
            NextCommit(DeleteWord(_oldWord)),
        ]);

        var wordTag = (await DbContext.Set<WordTag>().AsNoTracking().ToArrayAsync(TestContext.Current.CancellationToken))
            .Should().ContainSingle().Subject;
        wordTag.Id.Should().Be(movedTag);
        wordTag.WordId.Should().Be(_newWord);
    }

    /// <summary>deferring the checks for a moved row must not let a row that points at no parent commit</summary>
    [Fact]
    public async Task ARowLeftWithoutItsParentStillFailsABatchThatDefersTheChecks()
    {
        await WriteNextChange(SetWord(_oldWord, "old"));
        await WriteNextChange(SetWord(_newWord, "new"));
        await WriteNextChange(NewDefinition(_newWord, "a definition", "noun", definitionId: _definition));

        //no change of the sample points a row at a word that doesn't exist, so the database is the last check
        var act = () => AddCommitsViaSync([
            NextCommit(new MoveDefinitionChange(_definition, Guid.NewGuid())),
            NextCommit(DeleteWord(_oldWord)),
        ]);

        await act.Should().ThrowAsync<SqliteException>();
    }

    /// <summary>the reason the deletes run before the upserts</summary>
    [Fact]
    public async Task AUniqueValueFreedByADeleteCanBeReusedInTheSameBatch()
    {
        var oldTag = Guid.NewGuid();
        var newTag = Guid.NewGuid();
        await WriteNextChange(new SetTagChange(oldTag, "tag"));

        await AddCommitsViaSync([
            NextCommit(new DeleteChange<Tag>(oldTag)),
            NextCommit(new SetTagChange(newTag, "tag")),
        ]);

        var tags = await DbContext.Set<Tag>().AsNoTracking().ToArrayAsync(TestContext.Current.CancellationToken);
        tags.Should().ContainSingle().Which.Id.Should().Be(newTag);
    }
}
