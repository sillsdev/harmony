using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>reactions registered by a test, driven through the sample model</summary>
public class ReactionTests : DataModelTestBase
{
    /// <summary>what one run of the recording reaction was given</summary>
    private record Seen(Guid Id, bool Created, string? NoteBefore, string? NoteAfter, bool DeletedBefore, bool DeletedAfter);

    private sealed class Recorder
    {
        public List<Seen> Runs { get; } = [];
        public bool Recording { get; set; } = true;
    }

    //each test has its own database, so one id for the word the ordering reactions write to is enough
    private static readonly Guid Log = Guid.NewGuid();
    private const string Boom = "boom";

    private readonly Recorder _recorder;
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();

    public ReactionTests() : this(new Recorder())
    {
    }

    private ReactionTests(Recorder recorder) : base(configure: services =>
    {
        TestChanges.Register(services);
        services.Configure<HarmonyConfig>(config => config.Reactions
            //registered out of order on purpose: the order argument decides, not the position in code
            .On<Word>("log-second", order: 220, (before, after, context) => LogNoteChange("second,", before, after, context))
            .On<Word>("log-first", order: 210, (before, after, context) => LogNoteChange("first,", before, after, context))
            .On<Word>("record", order: 201, (before, after, _) =>
            {
                if (recorder.Recording)
                {
                    recorder.Runs.Add(new Seen(after.Id, before is null, before?.Note, after.Note,
                        before?.DeletedAt is not null, after.DeletedAt is not null));
                }

                return ValueTask.CompletedTask;
            })
            .On<Word>("throw-on-boom", order: 230, (_, after, _) =>
                after.Note == Boom ? throw new InvalidOperationException("the reaction threw") : ValueTask.CompletedTask)
            .On<Word>("log-delete", order: 240, (before, after, context) =>
            {
                if (after.Id != Log && before?.DeletedAt is null && after.DeletedAt is not null)
                {
                    context.Emit(new CascadeChange(Log, "deleted,", []));
                }

                return ValueTask.CompletedTask;
            }));
    })
    {
        _recorder = recorder;
    }

    /// <summary>when a word's note changes, appends <paramref name="entry"/> to the note of the log word</summary>
    private static ValueTask LogNoteChange(string entry, Word? before, Word after, IChangeContext context)
    {
        //without the first check the reaction would react to its own change to the log, forever
        if (after.Id == Log || before is null || before.Note == after.Note) return ValueTask.CompletedTask;
        context.Emit(new CascadeChange(Log, entry, []));
        return ValueTask.CompletedTask;
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await WriteNextChange(SetWord(_a, "a"));
        await WriteNextChange(SetWord(_b, "b"));
        await WriteNextChange(SetWord(Log, "log"));
        _recorder.Runs.Clear();
    }

    private async Task<string?> Note(Guid id) => (await DataModel.GetLatest<Word>(id))!.Note;

    /// <summary>the runs so far; a regeneration replays history, and with it the reactions, so it stops recording first</summary>
    private async Task<List<Seen>> RunsThenAssertMatchesRegeneration()
    {
        _recorder.Recording = false;
        await this.AssertMatchesRegeneration();
        return _recorder.Runs;
    }

    private async Task<Commit> Sync(IChange change, int? authoredModelVersion = null)
    {
        var commit = BuildCommit(Guid.NewGuid(), NextDate(), [change]);
        foreach (var changeEntity in commit.ChangeEntities)
        {
            changeEntity.AuthoredModelVersion = authoredModelVersion ?? HarmonyConfig.CurrentModelVersion;
        }

        await AddCommitsViaSync([commit]);
        return commit;
    }

    [Fact]
    public async Task AReactionSeesACreateWithNothingBefore()
    {
        var created = Guid.NewGuid();

        await WriteNextChange(new NewWordChange(created, "new", note: "a note"));

        (await RunsThenAssertMatchesRegeneration()).Should().Equal(
            new Seen(created, Created: true, NoteBefore: null, NoteAfter: "a note", DeletedBefore: false, DeletedAfter: false));
    }

    [Fact]
    public async Task AReactionSeesAnEditWithTheStateBeforeAndAfter()
    {
        await WriteNextChange(SetWordNote(_b, "first"));
        _recorder.Runs.Clear();

        await WriteNextChange(SetWordNote(_b, "second"));

        //the edit of b, then the two changes the logging reactions emitted to the log word
        (await RunsThenAssertMatchesRegeneration()).Should().StartWith(
            new Seen(_b, Created: false, NoteBefore: "first", NoteAfter: "second", DeletedBefore: false, DeletedAfter: false));
    }

    [Fact]
    public async Task AReactionSeesADeleteAndARevive()
    {
        await WriteNextChange(DeleteWord(_b));
        //a change that can create revives a deleted entity
        await WriteNextChange(SetWord(_b, "b again"));

        (await RunsThenAssertMatchesRegeneration()).Where(run => run.Id == _b).Should().Equal(
            new Seen(_b, Created: false, NoteBefore: null, NoteAfter: null, DeletedBefore: false, DeletedAfter: true),
            new Seen(_b, Created: false, NoteBefore: null, NoteAfter: null, DeletedBefore: true, DeletedAfter: false));
    }

    [Fact]
    public async Task AReactionSeesWhatADynamicChangeDid()
    {
        await WriteNextChange(SetWordNote(_a, "the note"));
        _recorder.Runs.Clear();

        await WriteNextChange(new MoveNoteChange(_a, _b));

        (await RunsThenAssertMatchesRegeneration()).Should().Contain(
            new Seen(_b, Created: false, NoteBefore: null, NoteAfter: "the note", DeletedBefore: false, DeletedAfter: false),
            "the emitted change that put the note on b is a state change like any other");
    }

    [Fact]
    public async Task TheDeleteCascadeRunsAsTheFirstReactionAndReachesReferrersInIdOrder()
    {
        var referrers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var referrer in referrers)
        {
            await WriteNextChange(new NewWordChange(referrer, "referrer", antonymId: _b));
        }

        _recorder.Runs.Clear();

        await WriteNextChange(DeleteWord(_b));

        //b is deleted; the cascade emitted a reference removal per referrer before the test's reaction emitted its
        //change to the log word, so the referrers change first
        (await RunsThenAssertMatchesRegeneration()).Select(run => run.Id).Should().Equal([_b, .. referrers.Order(), Log]);
        (await Note(Log)).Should().Be("deleted,");
    }

    [Fact]
    public async Task ReactionsRunInTheirRegisteredOrder()
    {
        await WriteNextChange(SetWordNote(_a, "changed"));

        (await Note(Log)).Should().Be("first,second,");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task WhatAChangeEmitsAppliesBeforeWhatReactionsToItEmit()
    {
        await WriteNextChange(new CascadeChange(_a, "changed", [Step.Append(Log, "own,")]));

        (await Note(Log)).Should().Be("own,first,second,");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AReactionThatThrowsFailsTheCommit()
    {
        var author = async () => await WriteNextChange(SetWordNote(_a, Boom));

        await author.Should().ThrowAsync<InvalidOperationException>().WithMessage("the reaction threw");
        (await Note(_a)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AReactionThatThrowsUnderAChangeFromANewerModelVersionSkipsThatChange()
    {
        await Sync(SetWordNote(_a, Boom), HarmonyConfig.CurrentModelVersion + 1);

        (await Note(_a)).Should().BeNull("the change is skipped with everything it caused");
        (await Note(Log)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AReactionThatKeepsReactingToItselfIsStoppedByTheDepthCap()
    {
        await using var model = new DataModelTestBase(configure: services => services.Configure<HarmonyConfig>(config =>
        {
            config.MaxCascadeDepth = 5;
            config.Reactions.On<Word>("endless", order: 300, (_, after, context) =>
            {
                context.Emit(new SetWordNoteChange(after.Id, after.Note + "."));
                return ValueTask.CompletedTask;
            });
        }));

        var author = async () => await model.WriteNextChange(model.SetWord(_a, "a"));

        (await author.Should().ThrowAsync<CommitValidationException>()).WithMessage($"*{nameof(HarmonyConfig.MaxCascadeDepth)}*");
    }
}

public class ReactionBuilderTests
{
    private static ValueTask Nothing<T>(T? before, T after, IChangeContext context) => ValueTask.CompletedTask;

    [Fact]
    public void TwoReactionsOnOneEntityTypeCannotShareAnOrder()
    {
        var builder = new ReactionBuilder().On<Word>("first", order: 10, Nothing);

        var register = () => builder.On<Word>("second", order: 10, Nothing);

        register.Should().Throw<ArgumentException>().WithMessage("*second*order 10*first*");
    }

    [Fact]
    public void TheSameOrderOnDifferentEntityTypesIsFine()
    {
        var builder = new ReactionBuilder()
            .On<Word>("word", order: 10, Nothing)
            .On<Definition>("definition", order: 10, Nothing);

        builder.For(typeof(Word)).Select(r => r.Name).Should().Equal("word");
        builder.For(typeof(Definition)).Select(r => r.Name).Should().Equal("definition");
    }

    [Fact]
    public void TwoReactionsCannotShareAName()
    {
        var builder = new ReactionBuilder().On<Word>("same", order: 10, Nothing);

        var register = () => builder.On<Definition>("same", order: 20, Nothing);

        register.Should().Throw<ArgumentException>().WithMessage("*same*already registered*");
    }

    [Fact]
    public void AReactionOnABaseTypeRunsForEveryEntityOfThatType()
    {
        var builder = new ReactionBuilder()
            .On<Word>("word", order: 20, Nothing)
            .On<IObjectBase>("any entity", order: 10, Nothing);

        builder.For(typeof(Word)).Select(r => r.Name).Should().Equal("any entity", "word");
        builder.For(typeof(Definition)).Select(r => r.Name).Should().Equal("any entity");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void AReactionNeedsAName(string name)
    {
        var register = () => new ReactionBuilder().On<Word>(name, order: 10, Nothing);

        register.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AReactionNeedsAFunction()
    {
        var register = () => new ReactionBuilder().On<Word>("nothing to run", order: 10, null!);

        register.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void AFrozenBuilderRejectsNewReactions()
    {
        var builder = new ReactionBuilder();
        builder.Freeze();

        var register = () => builder.On<Word>("late", order: 10, Nothing);

        register.Should().Throw<InvalidOperationException>();
    }
}
