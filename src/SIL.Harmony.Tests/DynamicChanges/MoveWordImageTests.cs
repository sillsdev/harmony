using SIL.Harmony.Resource;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>the sample's <see cref="MoveWordImageChange"/>: one authored change that edits two words</summary>
public class MoveWordImageTests : DataModelTestBase
{
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _c = Guid.NewGuid();
    private readonly Guid _image = Guid.NewGuid();

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await WriteNextChange(new NewWordChange(_a, "a"));
        await WriteNextChange(new NewWordChange(_b, "b"));
        await WriteNextChange(new NewWordChange(_c, "c"));
        await WriteNextChange(new CreateRemoteResourceChange<MediaMetadata>(_image, "remote-image"));
        await WriteNextChange(new AddWordImageChange(_a, _image));
    }

    private async Task<Guid?> ImageOf(Guid wordId) => (await DataModel.GetLatest<Word>(wordId))!.ImageResourceId;

    [Fact]
    public async Task AMoveTakesTheImageOffOneWordAndPutsItOnTheOther()
    {
        await WriteNextChange(new MoveWordImageChange(_a, _image, _b));

        (await ImageOf(_a)).Should().BeNull();
        (await ImageOf(_b)).Should().Be(_image);
        await this.AssertMatchesRegeneration();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoMovesOfOneImageLeaveItOnTheTargetOfTheFirstInCommitOrder(bool firstMoveArrivesLate)
    {
        var toB = new MoveWordImageChange(_a, _image, _b);
        var toC = new MoveWordImageChange(_a, _image, _c);

        if (firstMoveArrivesLate)
        {
            var later = await WriteNextChange(toC);
            await WriteChangeBefore(later, toB);
        }
        else
        {
            var earlier = await WriteNextChange(toB);
            await WriteChangeAfter(earlier, toC);
        }

        (await ImageOf(_a)).Should().BeNull();
        (await ImageOf(_b)).Should().Be(_image);
        (await ImageOf(_c)).Should().BeNull("a no longer held the image when the second move applied");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AMoveThereAndBack()
    {
        await WriteNextChange(new MoveWordImageChange(_a, _image, _b));

        await WriteNextChange(new MoveWordImageChange(_b, _image, _a));

        (await ImageOf(_a)).Should().Be(_image);
        (await ImageOf(_b)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AMoveToADeletedWordLeavesTheImageWhereItWas()
    {
        await WriteNextChange(DeleteWord(_b));

        await WriteNextChange(new MoveWordImageChange(_a, _image, _b));

        (await ImageOf(_a)).Should().Be(_image);
        (await ImageOf(_b)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ALateDeleteOfTheTargetSortedBeforeTheMoveUndoesIt()
    {
        var move = await WriteNextChange(new MoveWordImageChange(_a, _image, _b));
        (await ImageOf(_b)).Should().Be(_image);

        await WriteChangeBefore(move, DeleteWord(_b));

        (await ImageOf(_a)).Should().Be(_image, "replay now finds b deleted when the move applies");
        (await ImageOf(_b)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task TwoMovesInOneCommitChain()
    {
        await WriteNextChange([
            new MoveWordImageChange(_a, _image, _b),
            new MoveWordImageChange(_b, _image, _c),
        ]);

        (await ImageOf(_a)).Should().BeNull();
        (await ImageOf(_b)).Should().BeNull();
        (await ImageOf(_c)).Should().Be(_image, "the second change sees what the first one emitted");
        await this.AssertMatchesRegeneration();
    }
}
