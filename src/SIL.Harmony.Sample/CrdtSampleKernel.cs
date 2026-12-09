using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Linq2db;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Sample;

public static class CrdtSampleKernel
{
    public static IServiceCollection AddCrdtDataSample(this IServiceCollection services, string dbPath)
    {
        return services.AddCrdtDataSample(builder => builder.UseSqlite($"Data Source={dbPath}"));
    }

    public static IServiceCollection AddCrdtDataSample(this IServiceCollection services,
        Action<DbContextOptionsBuilder> optionsBuilder, bool performanceTest = false)
    {
        services.AddDbContext<SampleDbContext>((provider, builder) =>
        {
            //this ensures that Ef Conversion methods will not be cached across different IoC containers
            //this can show up as the second instance using the JsonSerializerOptions from the first container
            //But, for testing scenarios (performanceTest: true) this essentially restores EF Core's default service-provider caching
            //(which is otherwise disabled for test isolation) and thus matches real ASP.NET Core app config
            builder.EnableServiceProviderCaching(performanceTest);
            builder.UseLinqToDbCrdt(provider);
            optionsBuilder(builder);
            builder.EnableDetailedErrors();
            builder.EnableSensitiveDataLogging();
#if DEBUG
            builder.LogTo(s => Debug.WriteLine(s), minimumLevel: LogLevel.Information);
#endif
        });
        services.AddCrdtData<SampleDbContext>(ConfigureSample);
        services.AddCrdtRemoteResources<MediaMetadata>();
        return services;
    }

    /// <summary>
    /// An example of a reaction: when a word's text changes, every word that has it as its antonym gets the new text
    /// as its <see cref="Word.AntonymText"/>. The change that renames a word can't know who references it, and no
    /// commit stores these updates: each client derives them when it replays the rename.
    /// </summary>
    public static async ValueTask UpdateAntonymText(Word? before, Word after, IChangeContext context)
    {
        //a reaction runs on every change to a word, including the ones it emits, so it has to say when it applies.
        //A new word has no referrers yet, and a word whose text didn't change has nothing to pass on.
        if (before is null || before.Text == after.Text) return;
        await foreach (var referrer in context.GetObjectsReferencing(after.Id).OfType<Word>())
        {
            if (referrer.AntonymId == after.Id) context.Emit(new SetAntonymTextChange(referrer.Id, after.Text));
        }
    }

    /// <summary>the change types the sample had before it used model versions, for a test that starts from that app</summary>
    public static void VersionZero(ModelVersionChanges version)
    {
        version
            .Change<NewWordChange>()
            .Change<NewDefinitionChange>()
            .Change<NewExampleChange>()
            .Change<EditExampleChange>()
            .Change<SetWordTextChange>()
            .Change<SetWordNoteChange>()
            .Change<SetAntonymReferenceChange>()
            .Change<AddWordImageChange>()
            .Change<SetOrderChange<Definition>>()
            .Change<SetDefinitionPartOfSpeechChange>()
            .Change<SetTagChange>()
            .Change<TagWordChange>()
            .Change<DeleteChange<Word>>()
            .Change<DeleteChange<Definition>>()
            .Change<DeleteChange<Example>>()
            .Change<DeleteChange<Tag>>()
            .RemoteResourceChanges<MediaMetadata>();
    }

    /// <summary>the sample model's registrations, so a test can build the same config without a container</summary>
    public static void ConfigureSample(HarmonyConfig config)
    {
        config.EnableProjectedTables = true;
        config.ModelVersionBuilder
            .Add(0, "Before model versions", VersionZero)
            .Add(1, "Move an image between words", v => v
                .Change<MoveWordImageChange>())
            //These types are not new. The two that set an antonym now fill Word.AntonymText, and a text change now
            //triggers the reaction below. Changes of these types authored before this version left no AntonymText
            //behind, so they are replayed from the start.
            .Add(2, "Antonym text", v => v
                .Change<SetAntonymReferenceChange>(invalidateFrom: 0)
                .Change<NewWordChange>(invalidateFrom: 0)
                .Change<SetWordTextChange>(invalidateFrom: 0));
        config.Reactions.On<Word>("antonym-text", order: 10, UpdateAntonymText);
        config.ObjectTypeListBuilder.DefaultAdapter()
            .Add<Word>(builder =>
            {
                builder.HasMany(w => w.Tags)
                    .WithMany()
                    .UsingEntity<WordTag>();
                builder.HasOne((w) => w.Antonym)
                    .WithMany()
                    .HasForeignKey(w => w.AntonymId)
                    .OnDelete(DeleteBehavior.SetNull);
            })
            .Add<Definition>(builder =>
            {
                builder.HasOne<Word>()
                    .WithMany()
                    .HasForeignKey(d => d.WordId)
                    .OnDelete(DeleteBehavior.Cascade);
            })
            .Add<Example>(builder =>
            {
                builder.HasOne<Definition>()
                    .WithMany()
                    .HasForeignKey(e => e.DefinitionId)
                    .OnDelete(DeleteBehavior.Cascade);
            })
            .Add<Tag>(builder =>
            {
                builder.HasIndex(tag => tag.Text).IsUnique();
            })
            .Add<WordTag>(builder =>
            {
                builder.HasKey(wt => wt.Id);
                builder.HasIndex(wt => new { wt.WordId, wt.TagId }).IsUnique();
            });
    }
}
