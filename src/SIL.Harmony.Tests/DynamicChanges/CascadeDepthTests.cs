using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SIL.Harmony.Config;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;
using SIL.Harmony.Tests.Mocks;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>a change that emits itself forever must not hang replay: a cascade stops at a configured depth</summary>
public class CascadeDepthTests : DataModelTestBase
{
    private const int MaxDepth = 5;
    private static readonly RecordingLoggerProvider Logs = new();

    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();

    public CascadeDepthTests() : base(configure: services =>
    {
        services.AddLogging(logging => logging.AddProvider(Logs));
        services.Configure<HarmonyConfig>(config => config.MaxCascadeDepth = MaxDepth);
        TestChanges.Register(services);
    })
    {
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await WriteNextChange(SetWord(_a, "a"));
        await WriteNextChange(SetWord(_b, "b"));
    }

    private async Task<string?> Note(Guid id) => (await DataModel.GetLatest<Word>(id))!.Note;

    /// <summary>each step is emitted by the one before it, so the last of <paramref name="length"/> steps is that deep</summary>
    private static Step Chain(Guid target, int length) =>
        Step.Append(target, ".", length > 1 ? [Chain(target, length - 1)] : []);

    [Fact]
    public void TheDefaultCapIs64()
    {
        new HarmonyConfig().MaxCascadeDepth.Should().Be(64);
    }

    [Fact]
    public void TheCapCannotBeNegative()
    {
        var set = () => new HarmonyConfig().MaxCascadeDepth = -1;

        set.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task TheDeleteCascadeIsNotCutOffByTheCap()
    {
        //a delete travels as deep as the tree it deletes, as it did before the cap existed
        await using var model = new DataModelTestBase(configure: services =>
            services.Configure<HarmonyConfig>(config => config.MaxCascadeDepth = 0));
        var word = Guid.NewGuid();
        var definition = Guid.NewGuid();
        var example = Guid.NewGuid();
        await model.WriteNextChange(model.SetWord(word, "hot"));
        await model.WriteNextChange(model.NewDefinition(word, "high temperature", "adjective", definitionId: definition));
        await model.WriteNextChange(NewExampleChange.FromString(definition, "the stove is hot", example));

        await model.WriteNextChange(model.DeleteWord(word));

        (await model.DataModel.GetLatest<Definition>(definition))!.DeletedAt.Should().NotBeNull();
        (await model.DataModel.GetLatest<Example>(example))!.DeletedAt.Should().NotBeNull();
        await model.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ACascadeAsDeepAsTheCapApplies()
    {
        await WriteNextChange(new CascadeChange(_a, Chain(_b, MaxDepth)));

        (await Note(_b)).Should().Be(".....");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AuthoringACascadeDeeperThanTheCapThrows()
    {
        var author = async () => await WriteNextChange(new CascadeChange(_a, "edited", [Step.Loop(_b)]));

        (await author.Should().ThrowAsync<CommitValidationException>()).WithMessage($"*{nameof(HarmonyConfig.MaxCascadeDepth)}*");
        (await Note(_a)).Should().BeNull("the commit was rejected");
        (await Note(_b)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ReplayingACascadeDeeperThanTheCapKeepsTheChangesUpToTheCap()
    {
        var commit = BuildCommit(Guid.NewGuid(), NextDate(), [new CascadeChange(_a, "edited", [Step.Loop(_b)])]);
        foreach (var changeEntity in commit.ChangeEntities) changeEntity.AuthoredModelVersion = HarmonyConfig.CurrentModelVersion;

        await AddCommitsViaSync([commit]);

        (await Note(_a)).Should().Be("edited");
        (await Note(_b)).Should().Be(".....", "the loop's first five rounds are within the cap");
        Logs.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Message.Contains(commit.Id.ToString()));
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task TheCapCountsDepthNotTheNumberOfChanges()
    {
        //ten changes, each emitted by the authored one, so each is one deep
        await WriteNextChange(new CascadeChange(_a, [.. Enumerable.Range(0, 10).Select(_ => Step.Append(_b, "."))]));

        (await Note(_b)).Should().Be("..........");
        await this.AssertMatchesRegeneration();
    }
}
