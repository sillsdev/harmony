using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Config;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>
/// The sample's <see cref="Word.AntonymText"/>, a copy of another entity's value kept current by the reaction
/// <see cref="CrdtSampleKernel.UpdateAntonymText"/>.
/// </summary>
public class AntonymTextTests : DataModelTestBase
{
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _c = Guid.NewGuid();

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await WriteNextChange(new NewWordChange(_a, "a"));
        await WriteNextChange(new NewWordChange(_b, "b"));
        await WriteNextChange(new NewWordChange(_c, "c"));
    }

    private async Task<Word> Word(Guid id) => (await DataModel.GetLatest<Word>(id))!;

    [Fact]
    public async Task SettingTheAntonymFillsItsText()
    {
        await WriteNextChange(new SetAntonymReferenceChange(_a, _b));

        (await Word(_a)).AntonymText.Should().Be("b");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ANewWordWithAnAntonymGetsItsText()
    {
        var created = Guid.NewGuid();

        await WriteNextChange(new NewWordChange(created, "new", antonymId: _b));

        (await Word(created)).AntonymText.Should().Be("b");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task RenamingTheAntonymUpdatesEveryWordThatReferencesIt()
    {
        await WriteNextChange(new SetAntonymReferenceChange(_a, _b));
        await WriteNextChange(new SetAntonymReferenceChange(_c, _b));

        var rename = await WriteNextChange(SetWord(_b, "b renamed"));

        (await Word(_a)).AntonymText.Should().Be("b renamed");
        (await Word(_c)).AntonymText.Should().Be("b renamed");
        (await DataModel.GetLatestSnapshotByObjectId(_a)).CommitId.Should().Be(rename.Id, "the update belongs to the commit that caused it");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ARenameThatArrivesLateStillReachesTheReferrer()
    {
        var setReference = await WriteNextChange(new SetAntonymReferenceChange(_a, _b));
        await WriteNextChange(SetWordNote(_a, "a later edit of the referrer"));

        await WriteChangeAfter(setReference, SetWord(_b, "b renamed"));

        var word = await Word(_a);
        word.AntonymText.Should().Be("b renamed");
        word.Note.Should().Be("a later edit of the referrer");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ARenameSortedBeforeTheReferenceWasSetChangesNothingTwice()
    {
        var setReference = await WriteNextChange(new SetAntonymReferenceChange(_a, _b));

        await WriteChangeBefore(setReference, SetWord(_b, "b renamed"));

        (await Word(_a)).AntonymText.Should().Be("b renamed", "the reference was set after the rename, so it read the new text");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task DeletingTheAntonymClearsItsText()
    {
        await WriteNextChange(new SetAntonymReferenceChange(_a, _b));

        await WriteNextChange(DeleteWord(_b));

        var word = await Word(_a);
        word.AntonymId.Should().BeNull();
        word.AntonymText.Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AWordThatIsItsOwnAntonymFollowsItsOwnRename()
    {
        await WriteNextChange(new SetAntonymReferenceChange(_a, _a));

        await WriteNextChange(SetWord(_a, "a renamed"));

        var word = await Word(_a);
        word.Text.Should().Be("a renamed");
        word.AntonymText.Should().Be("a renamed");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ARenameAndARetargetInOneCommit()
    {
        await WriteNextChange(new SetAntonymReferenceChange(_a, _b));

        await WriteNextChange([
            SetWord(_b, "b renamed"),
            new SetAntonymReferenceChange(_a, _c),
            SetWord(_b, "b renamed again"),
        ]);

        (await Word(_a)).AntonymText.Should().Be("c", "a no longer references b when b is renamed the second time");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task TwoWordsThatAreEachOthersAntonym()
    {
        //two rows that reference each other can't be inserted in an order that satisfies the foreign key, a limit of
        //the projected tables that has nothing to do with reactions, so this one runs on snapshots alone
        await using var model = new DataModelTestBase(configure: services =>
            services.Configure<HarmonyConfig>(config => config.EnableProjectedTables = false));
        await model.WriteNextChange(new NewWordChange(_a, "a"));
        await model.WriteNextChange(new NewWordChange(_b, "b"));
        await model.WriteNextChange(new SetAntonymReferenceChange(_a, _b));
        await model.WriteNextChange(new SetAntonymReferenceChange(_b, _a));

        await model.WriteNextChange(model.SetWord(_a, "a renamed"));
        await model.WriteNextChange(model.SetWord(_b, "b renamed"));

        (await model.DataModel.GetLatest<Word>(_a))!.AntonymText.Should().Be("b renamed");
        (await model.DataModel.GetLatest<Word>(_b))!.AntonymText.Should().Be("a renamed");
        await model.AssertMatchesRegeneration(projectedTables: false);
    }

    [Fact]
    public async Task UpgradingToTheVersionWithTheReactionReplaysTheRenamesItMissed()
    {
        //the app as it was before the reaction: the same changes, at the model version before "Antonym text"
        await using var oldApp = new DataModelTestBase(configure: services => services.Configure<HarmonyConfig>(config =>
        {
            config.ModelVersionBuilder.Clear();
            config.ModelVersionBuilder
                .Add(0, "Before model versions", CrdtSampleKernel.VersionZero)
                .Add(1, "Move an image between words", v => v.Change<MoveWordImageChange>());
            config.Reactions.Clear();
        }));
        await oldApp.DataModel.ReconcileModelVersions();
        await oldApp.WriteNextChange(new NewWordChange(_a, "a"));
        await oldApp.WriteNextChange(new NewWordChange(_b, "b"));
        await oldApp.WriteNextChange(new SetAntonymReferenceChange(_a, _b));
        await oldApp.WriteNextChange(oldApp.SetWord(_b, "b renamed"));
        (await oldApp.DataModel.GetLatest<Word>(_a))!.AntonymText.Should().Be("b", "nothing told a that b was renamed");

        await using var newApp = oldApp.ForkDatabase(configure: null);
        await newApp.DataModel.ReconcileModelVersions();

        (await newApp.DataModel.GetLatest<Word>(_a))!.AntonymText.Should().Be("b renamed");
        await newApp.AssertMatchesRegeneration();
    }
}
