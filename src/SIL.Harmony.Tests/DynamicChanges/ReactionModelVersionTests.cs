using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>
/// A reaction is part of how history replays, so the set of reactions can only change together with a model version.
/// The database starts out written by the sample app, and is then opened by a fork with different reactions.
/// </summary>
public class ReactionModelVersionTests : DataModelTestBase
{
    private static ValueTask Nothing(Word? before, Word after, IChangeContext context) => ValueTask.CompletedTask;

    private static Action<IServiceCollection> App(Action<HarmonyConfig> configure) =>
        services => services.Configure(configure);

    private static void AddReaction(HarmonyConfig config) => config.Reactions.On<Word>("extra", order: 20, Nothing);

    private static void RemoveReactions(HarmonyConfig config) => config.Reactions.Clear();

    private static void MoveReaction(HarmonyConfig config)
    {
        config.Reactions.Clear();
        config.Reactions.On<Word>("antonym-text", order: 50, CrdtSampleKernel.UpdateAntonymText);
    }

    private static void RetargetReaction(HarmonyConfig config)
    {
        config.Reactions.Clear();
        config.Reactions.On<Definition>("antonym-text", order: 10, (_, _, _) => ValueTask.CompletedTask);
    }

    private static void AddModelVersion(HarmonyConfig config) =>
        config.ModelVersionBuilder.AddNext("Reactions changed", v => v.Change<SetWordTextChange>(invalidateFrom: 0));

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await WriteNextChange(SetWord(Guid.NewGuid(), "a word"));
        await DataModel.ReconcileModelVersions();
    }

    public static TheoryData<string, Action<HarmonyConfig>, string> ReactionChanges => new()
    {
        { "add", AddReaction, "added extra" },
        { "remove", RemoveReactions, "removed antonym-text" },
        { "reorder", MoveReaction, "moved antonym-text from order 10 to 50" },
        { "retarget", RetargetReaction, "moved antonym-text from entity type Word to Definition" },
    };

    [Theory]
    [MemberData(nameof(ReactionChanges))]
    public async Task ChangingTheReactionsWithoutAModelVersionFailsTheReconcile(string _, Action<HarmonyConfig> change, string difference)
    {
        await using var app = ForkDatabase(App(change));

        var reconcile = () => app.DataModel.ReconcileModelVersions();

        (await reconcile.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*{nameof(HarmonyConfig.Reactions)} changed without a new model version ({difference})*");
    }

    [Theory]
    [MemberData(nameof(ReactionChanges))]
    public async Task ChangingTheReactionsWithAModelVersionReconciles(string _, Action<HarmonyConfig> change, string difference)
    {
        difference.Should().NotBeEmpty();
        Action<HarmonyConfig> changeWithVersion = config =>
        {
            change(config);
            AddModelVersion(config);
        };
        await using var app = ForkDatabase(App(changeWithVersion));

        var result = await app.DataModel.ReconcileModelVersions();

        result.Changed.Should().BeTrue();
        result.OldestInvalidatedCommit.Should().NotBeNull("the new version lists a change type history contains");
        //the new set is what the database now holds: the same app reconciles again without complaint
        await using var reopened = app.ForkDatabase(App(changeWithVersion));
        (await reopened.DataModel.ReconcileModelVersions()).Changed.Should().BeFalse();
    }

    [Fact]
    public async Task TheSameReactionsReconcileWithoutReplaying()
    {
        await using var app = ForkDatabase();

        (await app.DataModel.ReconcileModelVersions()).Changed.Should().BeFalse();
    }

    [Fact]
    public async Task ADatabaseFromBeforeReactionsHasNone()
    {
        //what an app without reactions stored, before Harmony stored reactions at all
        await using var oldApp = ForkDatabase(App(RemoveReactions));
        var stored = await DataModel.GetLocalState<JsonElement>(StoredModelVersions.LocalStateKey);
        var withoutReactions = JsonSerializer.SerializeToElement(new
        {
            Version = stored.GetProperty(nameof(StoredModelVersions.Version)),
            Versions = stored.GetProperty(nameof(StoredModelVersions.Versions)),
        });
        await oldApp.DataModel.SetLocalState(StoredModelVersions.LocalStateKey, withoutReactions);

        (await oldApp.DataModel.ReconcileModelVersions()).Changed.Should().BeFalse("it opens as it always did");

        await using var appWithReaction = oldApp.ForkDatabase(App(AddReaction));
        var reconcile = () => appWithReaction.DataModel.ReconcileModelVersions();
        (await reconcile.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*added antonym-text, added extra*");
    }

    [Fact]
    public async Task ANewDatabaseStartsWithWhateverReactionsTheAppHas()
    {
        await using var app = new DataModelTestBase(configure: App(AddReaction));

        await app.DataModel.ReconcileModelVersions();

        await app.WriteNextChange(app.SetWord(Guid.NewGuid(), "a word"));
        (await app.DataModel.ReconcileModelVersions()).Changed.Should().BeFalse();
    }

    [Fact]
    public async Task ADatabaseWithHistoryAndNoStoredVersionHasNoReactions()
    {
        //an app from before model versions: version 0, no reactions, and it never stored a version
        Action<HarmonyConfig> versionZero = config =>
        {
            config.ModelVersionBuilder.Clear();
            config.ModelVersionBuilder.Add(0, "Before model versions", CrdtSampleKernel.VersionZero);
            config.Reactions.Clear();
        };
        await using var oldApp = new DataModelTestBase(configure: App(versionZero));
        await oldApp.WriteNextChange(oldApp.SetWord(Guid.NewGuid(), "a word"));

        await using var appWithReaction = oldApp.ForkDatabase(App(config =>
        {
            versionZero(config);
            AddReaction(config);
        }));
        var reconcile = () => appWithReaction.DataModel.ReconcileModelVersions();

        (await reconcile.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*added extra*model version 0*");
    }

    [Fact]
    public async Task DescribeReactions()
    {
        await using var app = ForkDatabase(App(config => config.Reactions
            .On<Definition>("definition", order: 5, (_, _, _) => ValueTask.CompletedTask)
            .On<Word>("extra", order: 5, Nothing)));

        await Verify(app.CrdtConfig.DescribeReactions());
    }
}
