using SIL.Harmony.Changes;
using SIL.Harmony.Db;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>a change can be applied against a hand-written context, to test what it emits without a database</summary>
public class EmitApiTests
{
    private class FakeContext(Commit commit, params Word[] words) : IChangeContext
    {
        public CommitBase Commit => commit;

        public ValueTask<IObjectSnapshot?> GetSnapshot(Guid entityId)
        {
            var word = words.SingleOrDefault(w => w.Id == entityId);
            return ValueTask.FromResult<IObjectSnapshot?>(word is null ? null : new ObjectSnapshot(word, commit, isRoot: true));
        }

        public IAsyncEnumerable<object> GetObjectsReferencing(Guid entityId, bool includeDeleted = false) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<T> GetObjectsOfType<T>(string jsonTypeName, bool includeDeleted = false) where T : class =>
            throw new NotSupportedException();
    }

    private sealed class RecordingContext(Commit commit, params Word[] words) : FakeContext(commit, words), IEmittingChangeContext
    {
        public List<IChange> Emitted { get; } = [];

        public void Emit(IChange change) => Emitted.Add(change);
    }

    private static readonly Commit Commit = new() { ClientId = Guid.NewGuid(), HybridDateTime = new HybridDateTime(DateTimeOffset.UnixEpoch, 0) };

    [Fact]
    public async Task ATestDoubleRecordsWhatAChangeEmits()
    {
        var imageId = Guid.NewGuid();
        var from = new Word { Id = Guid.NewGuid(), Text = "from", ImageResourceId = imageId };
        var to = new Word { Id = Guid.NewGuid(), Text = "to" };
        var context = new RecordingContext(Commit, from, to);

        await new MoveWordImageChange(from.Id, imageId, to.Id).ApplyChange(from, context);

        from.ImageResourceId.Should().BeNull();
        var emitted = context.Emitted.Should().ContainSingle().Which.Should().BeOfType<AddWordImageChange>().Subject;
        emitted.EntityId.Should().Be(to.Id);
        emitted.ImageId.Should().Be(imageId);
    }

    [Fact]
    public async Task EmittingIntoAContextThatCannotTakeItSaysHowToFixTheTestDouble()
    {
        var imageId = Guid.NewGuid();
        var from = new Word { Id = Guid.NewGuid(), Text = "from", ImageResourceId = imageId };
        var to = new Word { Id = Guid.NewGuid(), Text = "to" };

        var apply = async () => await new MoveWordImageChange(from.Id, imageId, to.Id).ApplyChange(from, new FakeContext(Commit, from, to));

        await apply.Should().ThrowAsync<NotSupportedException>().WithMessage($"*{nameof(IEmittingChangeContext)}*");
    }

    [Fact]
    public void EmittingNothingThrows()
    {
        IChangeContext context = new RecordingContext(Commit);

        var emit = () => context.Emit(null!);

        emit.Should().Throw<ArgumentNullException>();
    }
}
