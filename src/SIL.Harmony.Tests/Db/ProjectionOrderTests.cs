using Microsoft.EntityFrameworkCore;
using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.DynamicChanges;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests.Db;

/// <summary>
/// One batch of projected writes removes rows and writes others. A row that moves away from a parent the batch
/// removes must leave before the parent's row goes, or the database deletes it and everything below it
/// (ON DELETE CASCADE), and only the rows the batch writes come back.
/// </summary>
public class ProjectionOrderTests() : DataModelTestBase(configure: TestChanges.Register)
{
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
        var last = await WriteNextChange(NewExampleChange.FromString(_definition, "an example", _example));

        List<Commit> batch = [];
        var at = last.DateTime;
        if (newParentIsCreatedInTheBatch) batch.Add(CommitAt(at = at.AddHours(1), SetWord(_newWord, "new")));
        batch.Add(CommitAt(at = at.AddHours(1), new MoveDefinitionChange(_definition, _newWord)));
        batch.Add(CommitAt(at.AddHours(1), DeleteWord(_oldWord)));
        await AddCommitsViaSync(batch);

        (await ProjectedDefinition())!.WordId.Should().Be(_newWord);
        (await ProjectedExample()).Should().NotBeNull("its definition moved to another word before the old word was deleted");
        await this.AssertMatchesRegeneration();
    }

    /// <summary>the reason the deletes run before the upserts</summary>
    [Fact]
    public async Task AUniqueValueFreedByADeleteCanBeReusedInTheSameBatch()
    {
        var oldTag = Guid.NewGuid();
        var newTag = Guid.NewGuid();
        var last = await WriteNextChange(new SetTagChange(oldTag, "tag"));

        await AddCommitsViaSync([
            CommitAt(last.DateTime.AddHours(1), new DeleteChange<Tag>(oldTag)),
            CommitAt(last.DateTime.AddHours(2), new SetTagChange(newTag, "tag")),
        ]);

        var tags = await DbContext.Set<Tag>().AsNoTracking().ToArrayAsync(TestContext.Current.CancellationToken);
        tags.Should().ContainSingle().Which.Id.Should().Be(newTag);
        await this.AssertMatchesRegeneration();
    }
}
