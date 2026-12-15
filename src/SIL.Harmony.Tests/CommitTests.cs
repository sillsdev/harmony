using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;

namespace SIL.Harmony.Tests;

public class CommitTests
{
    private HybridDateTime Now() => new(DateTimeOffset.UtcNow, 0);

    [Fact]
    public void CanRoundTripCommitThroughJson()
    {
        var serializerOptions = new ServiceCollection()
            .AddCrdtDataSample(":memory:")
            .BuildServiceProvider().GetRequiredService<JsonSerializerOptions>();
        IChange change = new SetWordTextChange(Guid.NewGuid(), "hello");
        var commit = new Commit
        {
            ClientId = Guid.NewGuid(),
            HybridDateTime = Now(),
        };
        commit.ChangeEntities.Add(new ChangeEntity<IChange>
        {
            Change = change,
            Index = 0,
            CommitId = commit.Id,
            EntityId = change.EntityId
        });
        var json = JsonSerializer.Serialize(commit, serializerOptions);
        var commit2 = JsonSerializer.Deserialize<Commit>(json, serializerOptions);
        commit2.Should().BeEquivalentTo(commit);
    }
}
