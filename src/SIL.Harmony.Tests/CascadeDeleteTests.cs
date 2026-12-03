using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Entities;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests;

/// <summary>
/// A link references a word and one of its definitions, so deleting the word reaches the link twice:
/// directly, and through the definition the delete cascades to.
/// </summary>
public class CascadeDeleteTests() : DataModelTestBase(configure: RegisterLinks)
{
    public class DefinitionLink : IObjectBase<DefinitionLink>
    {
        public Guid Id { get; init; }
        public Guid? WordId { get; set; }
        public Guid? DefinitionId { get; set; }
        public DateTimeOffset? DeletedAt { get; set; }

        public Guid[] GetReferences() => new[] { WordId, DefinitionId }.OfType<Guid>().ToArray();

        public void RemoveReference(Guid id, CommitBase commit)
        {
            if (WordId == id) WordId = null;
            if (DefinitionId == id) DefinitionId = null;
        }

        public IObjectBase Copy() => new DefinitionLink { Id = Id, WordId = WordId, DefinitionId = DefinitionId, DeletedAt = DeletedAt };
    }

    public class NewDefinitionLinkChange(Guid entityId, Guid wordId, Guid definitionId)
        : CreateChange<DefinitionLink>(entityId), ISelfNamedType<NewDefinitionLinkChange>
    {
        public Guid WordId { get; } = wordId;
        public Guid DefinitionId { get; } = definitionId;

        public override ValueTask<DefinitionLink> NewEntity(Commit commit, IChangeContext context)
        {
            return ValueTask.FromResult(new DefinitionLink { Id = EntityId, WordId = WordId, DefinitionId = DefinitionId });
        }
    }

    private static void RegisterLinks(IServiceCollection services)
    {
        services.Configure<HarmonyConfig>(config =>
        {
            config.ModelVersionBuilder.Add(1, "Definition links", v => v.Change<NewDefinitionLinkChange>());
            config.ObjectTypeListBuilder.DefaultAdapter().Add<DefinitionLink>();
        });
    }

    private readonly Guid _wordId = Guid.NewGuid();

    private IChange[] WordDefinitionAndLink(Guid definitionId, Guid linkId) =>
    [
        SetWord(_wordId, "word"),
        NewDefinition(_wordId, "definition", "noun", definitionId: definitionId),
        new NewDefinitionLinkChange(linkId, _wordId, definitionId),
    ];

    [Fact]
    public async Task DeletingAWord_RemovesTheCascadeDeletedDefinitionFromALinkReachedAfterIt()
    {
        // the definition is reached first, so its cascade updates the link before the loop gets to it
        var definitionId = new Guid("00000000-0000-0000-0000-000000000001");
        var linkId = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff");
        await WriteNextChange([.. WordDefinitionAndLink(definitionId, linkId), DeleteWord(_wordId)]);

        var link = await DataModel.GetLatest<DefinitionLink>(linkId);
        link.Should().NotBeNull();
        link.WordId.Should().BeNull();
        link.DefinitionId.Should().BeNull();
    }

    [Fact]
    public async Task DeletingAWord_RegenerateSnapshotsArrivesAtTheSameLink()
    {
        // the link sorts before the definition when read back from the database, the reverse of the order they were created in
        var linkId = new Guid("00000000-0000-0000-0000-000000000001");
        var definitionId = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff");
        foreach (var change in WordDefinitionAndLink(definitionId, linkId)) await WriteNextChange(change);
        await WriteNextChange(DeleteWord(_wordId));
        var incremental = await DataModel.GetLatest<DefinitionLink>(linkId);

        await DataModel.RegenerateSnapshots();

        var regenerated = await DataModel.GetLatest<DefinitionLink>(linkId);
        regenerated.Should().BeEquivalentTo(incremental);
        regenerated.DefinitionId.Should().BeNull();
    }
}
