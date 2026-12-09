using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Config;

namespace SIL.Harmony.Tests.DynamicChanges;

public static class TestChanges
{
    /// <summary>adds a model version listing the change types these tests author; what they emit needs no listing</summary>
    public static void Register(IServiceCollection services)
    {
        services.Configure<HarmonyConfig>(config =>
            config.ModelVersionBuilder.AddNext("Dynamic change tests", v => v
                .Change<CascadeChange>()
                .Change<MoveNoteChange>()
                .Change<MoveDefinitionChange>()));
    }

    /// <summary>appends a version after whatever the sample has, so a test doesn't break when the sample gains one</summary>
    public static ModelVersionBuilder AddNext(this ModelVersionBuilder builder, string name, Action<ModelVersionChanges> changes) =>
        builder.Add(builder.Versions[^1].Number + 1, name, changes);
}
