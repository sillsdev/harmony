using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests;

/// <summary>
/// Pins down what deleting an entity does to the entities that reference it. The verified files are the contract for any
/// rewrite of the cascade: existing histories have to replay to the same snapshots.
/// </summary>
public class DeleteCascadeCharacterizationTests : DataModelTestBase
{
    //fixed ids, so the verified files list entities in the same order on every run
    private static readonly Guid Hot = Id(1);
    private static readonly Guid Cold = Id(2);
    private static readonly Guid Warm = Id(3);
    private static readonly Guid HotDefinition = Id(4);
    private static readonly Guid HotExample = Id(5);
    private static readonly Guid SecondHotDefinition = Id(6);

    private static Guid Id(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    private static IChange DeleteDefinition(Guid id) => new DeleteChange<Definition>(id);

    private async Task VerifyState()
    {
        var state = await this.AssertMatchesRegeneration();
        //an example's blob holds a random Yjs client id; its Text is the same content
        await Verify(state).IgnoreMembers<Example>(e => e.YTextBlob, e => e.YText);
    }

    [Fact]
    public async Task DeletingAWordDeletesItsDefinitionsAndTheirExamples()
    {
        await WriteNextChange(SetWord(Hot, "hot"));
        await WriteNextChange(NewDefinition(Hot, "high temperature", "adjective", definitionId: HotDefinition));
        await WriteNextChange(NewExampleChange.FromString(HotDefinition, "the stove is hot", HotExample));

        await WriteNextChange(DeleteWord(Hot));

        await VerifyState();
    }

    [Fact]
    public async Task DeletingAWordReachesReferrersThatAreAlreadyDeleted()
    {
        await WriteNextChange(SetWord(Hot, "hot"));
        await WriteNextChange(SetWord(Cold, "cold"));
        await WriteNextChange(new SetAntonymReferenceChange(Cold, Hot));
        await WriteNextChange(NewDefinition(Hot, "high temperature", "adjective", definitionId: HotDefinition));
        await WriteNextChange(DeleteWord(Cold));
        await WriteNextChange(DeleteDefinition(HotDefinition));

        await WriteNextChange(DeleteWord(Hot));

        await VerifyState();
    }

    [Fact]
    public async Task DeletingAWordThatIsItsOwnAntonym()
    {
        await WriteNextChange(SetWord(Hot, "hot"));
        await WriteNextChange(new SetAntonymReferenceChange(Hot, Hot));

        await WriteNextChange(DeleteWord(Hot));

        await VerifyState();
    }

    [Fact]
    public async Task DeletingOneOfTwoWordsThatAreEachOthersAntonym()
    {
        await WriteNextChange(SetWord(Hot, "hot"));
        await WriteNextChange(SetWord(Cold, "cold"));
        await WriteNextChange(new SetAntonymReferenceChange(Cold, Hot));
        await WriteNextChange(new SetAntonymReferenceChange(Hot, Cold));

        await WriteNextChange(DeleteWord(Hot));

        await VerifyState();
    }

    [Fact]
    public async Task TwoDeletesInOneCommit()
    {
        await WriteNextChange(SetWord(Hot, "hot"));
        await WriteNextChange(SetWord(Cold, "cold"));
        await WriteNextChange(SetWord(Warm, "warm"));
        await WriteNextChange(new SetAntonymReferenceChange(Cold, Hot));
        await WriteNextChange(new SetAntonymReferenceChange(Warm, Cold));
        await WriteNextChange(NewDefinition(Hot, "high temperature", "adjective", definitionId: HotDefinition));
        await WriteNextChange(NewExampleChange.FromString(HotDefinition, "the stove is hot", HotExample));

        await WriteNextChange([DeleteWord(Hot), DeleteWord(Cold)]);

        await VerifyState();
    }

    [Fact]
    public async Task ADeleteThatArrivesLate()
    {
        await WriteNextChange(SetWord(Hot, "hot"));
        await WriteNextChange(SetWord(Cold, "cold"));
        await WriteNextChange(SetWord(Warm, "warm"));
        await WriteNextChange(NewDefinition(Hot, "high temperature", "adjective", definitionId: HotDefinition));
        var antonymSet = await WriteNextChange(new SetAntonymReferenceChange(Cold, Hot));
        //written after the delete in commit order, by a client that had not seen it
        await WriteNextChange(new SetAntonymReferenceChange(Warm, Hot));
        await WriteNextChange(NewDefinition(Hot, "spicy", "adjective", definitionId: SecondHotDefinition));
        await WriteNextChange(NewExampleChange.FromString(HotDefinition, "the stove is hot", HotExample));
        await WriteNextChange(SetWordNote(Cold, "low temperature"));

        await AddCommitsViaSync([CommitAt(antonymSet.DateTime.AddHours(1), DeleteWord(Hot))]);

        await VerifyState();
    }
}
