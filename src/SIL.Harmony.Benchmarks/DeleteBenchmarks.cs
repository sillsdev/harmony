using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests;

namespace SIL.Harmony.Benchmarks;

/// <summary>
/// Deleting words in an existing project: each delete cascades to its 2 definitions and their examples, and every
/// deleted entity looks up what references it.
/// </summary>
[SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "BenchmarkDotNet setup and cleanup methods are synchronous")]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 2, iterationCount: 10)]
public class DeleteBenchmarks
{
    private const int HubDefinitionCount = 2_000;
    private DataModelTestBase _template = null!;
    private DataModelTestBase _model = null!;
    private Guid[] _wordIds = null!;
    private Guid[][] _definitionIds = null!;
    private readonly Guid _hubWordId = Guid.NewGuid();
    private Guid[] _hubDefinitionIds = null!;
    private int _next;

    /// <summary>each word brings 2 definitions and 2 examples, and is edited once: 6 snapshots per word</summary>
    [Params(2_000, 20_000)]
    public int WordCount { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        _template = new DataModelTestBase(performanceTest: true);
        var clientId = Guid.NewGuid();
        _wordIds = Enumerable.Range(0, WordCount).Select(_ => Guid.NewGuid()).ToArray();
        _definitionIds = _wordIds.Select(_ => new[] { Guid.NewGuid(), Guid.NewGuid() }).ToArray();
        var creates = _wordIds.Select((wordId, i) =>
        {
            var definitionIds = _definitionIds[i];
            return BenchmarkWorkloadBuilders.NewCommit(clientId, _template.NextDate(),
                _template.SetWord(wordId, $"word {i}"),
                _template.NewDefinition(wordId, $"definition a {i}", "noun", definitionId: definitionIds[0]),
                _template.NewDefinition(wordId, $"definition b {i}", "verb", definitionId: definitionIds[1]),
                NewExampleChange.FromString(definitionIds[0], $"example a {i}"),
                NewExampleChange.FromString(definitionIds[1], $"example b {i}"));
        });
        var edits = _wordIds.Select(wordId =>
            BenchmarkWorkloadBuilders.NewCommit(clientId, _template.NextDate(), _template.SetWordNote(wordId, "note")));
        _hubDefinitionIds = Enumerable.Range(0, HubDefinitionCount).Select(_ => Guid.NewGuid()).ToArray();
        IChange[] hub =
        [
            _template.SetWord(_hubWordId, "hub"),
            .. _hubDefinitionIds.Select((id, i) => _template.NewDefinition(_hubWordId, $"hub definition {i}", "noun", definitionId: id)),
        ];
        var hubCommit = BenchmarkWorkloadBuilders.NewCommit(clientId, _template.NextDate(), hub);
        foreach (var chunk in creates.Concat(edits).Append(hubCommit).Chunk(5000))
        {
            _template.AddCommitsViaSync(chunk).Wait();
            _template.DbContext.ChangeTracker.Clear();
        }
    }

    [IterationSetup]
    public void IterationSetup()
    {
        _model = _template.ForkDatabaseToFile();
        _next = 0;
    }

    [Benchmark(OperationsPerInvoke = 5)]
    public void DeleteWord()
    {
        for (var i = 0; i < 5; i++)
        {
            var wordId = _wordIds[_next++ * 97 % _wordIds.Length];
            _model.WriteNextChange(_model.DeleteWord(wordId)).AsTask().Wait();
        }
    }

    /// <summary>one commit deletes a word and, explicitly, its definitions, as an app that deletes children itself does</summary>
    [Benchmark(OperationsPerInvoke = 5)]
    public void DeleteWordAndItsDefinitions()
    {
        for (var i = 0; i < 5; i++)
        {
            var index = _next++ * 97 % _wordIds.Length;
            IChange[] changes =
            [
                _model.DeleteWord(_wordIds[index]),
                .. _definitionIds[index].Select(id => new DeleteChange<Definition>(id)),
            ];
            _model.WriteNextChange(changes).AsTask().Wait();
        }
    }

    /// <summary>one commit deleting 100 words, each cascading</summary>
    [Benchmark]
    public void DeleteHundredWords()
    {
        var changes = Enumerable.Range(0, 100).Select(i => _model.DeleteWord(_wordIds[i * 13 % _wordIds.Length]));
        _model.WriteNextChange(changes).AsTask().Wait();
    }

    /// <summary>one commit deleting a word and, explicitly, each of its 2,000 definitions</summary>
    [Benchmark]
    public void DeleteHubAndItsDefinitions()
    {
        IChange[] changes =
        [
            _model.DeleteWord(_hubWordId),
            .. _hubDefinitionIds.Select(id => new DeleteChange<Definition>(id)),
        ];
        _model.WriteNextChange(changes).AsTask().Wait();
    }

    [IterationCleanup]
    public void IterationCleanup() => _model.DisposeAsync().AsTask().Wait();

    [GlobalCleanup]
    public void GlobalCleanup() => _template.DisposeAsync().AsTask().Wait();
}
