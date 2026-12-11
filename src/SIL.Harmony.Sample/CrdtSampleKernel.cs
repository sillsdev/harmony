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

    /// <summary>the sample model's registrations, so a test can build the same config without a container</summary>
    public static void ConfigureSample(HarmonyConfig config)
    {
        config.EnableProjectedTables = true;
        config.ModelVersionBuilder
            .Add(0, "Before model versions", v => v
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
                .RemoteResourceChanges<MediaMetadata>());
        config.ObjectTypeListBuilder.DefaultAdapter()
            .Add<Word>(builder =>
            {
                //no cascades between projected tables: Harmony deletes dependents itself, and a database cascade would
                //drop a row that moves off a parent in the same batch that deletes the parent
                builder.HasMany(w => w.Tags)
                    .WithMany()
                    .UsingEntity<WordTag>(
                        r => r.HasOne<Tag>().WithMany().HasForeignKey(wt => wt.TagId).OnDelete(DeleteBehavior.NoAction),
                        l => l.HasOne<Word>().WithMany().HasForeignKey(wt => wt.WordId).OnDelete(DeleteBehavior.NoAction));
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
                    .OnDelete(DeleteBehavior.NoAction);
            })
            .Add<Example>(builder =>
            {
                builder.HasOne<Definition>()
                    .WithMany()
                    .HasForeignKey(e => e.DefinitionId)
                    .OnDelete(DeleteBehavior.NoAction);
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
