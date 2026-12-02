using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using SIL.Harmony.Changes;
using SIL.Harmony.Db;
using SIL.Harmony.Resource;

namespace SIL.Harmony.Config;

public delegate ValueTask BeforeSaveObjectDelegate(object obj, ObjectSnapshot snapshot);
public delegate ValueTask ProjectedEntitiesChangedDelegate(ProjectedEntityBatch batch);

public class HarmonyConfig
{
    /// <summary>
    /// recommended to increase query performance, as getting objects can just query the table for that object.
    /// it does however increase database size as now objects are stored both in snapshots and in their projected tables
    /// </summary>
    public bool EnableProjectedTables { get; set; } = true;
    public BeforeSaveObjectDelegate BeforeSaveObject { get; set; } = (o, snapshot) => ValueTask.CompletedTask;
    internal static readonly ProjectedEntitiesChangedDelegate DefaultOnProjectedEntitiesChanged =
        static _ => ValueTask.CompletedTask;

    public int PrefetchSnapshotsBreakpoint { get; set; } = 220; //not exactly sure the right number, but 200 is slower with the query, in release builds

    public ProjectedEntitiesChangedDelegate OnProjectedEntitiesChanged { get; set; } =
        DefaultOnProjectedEntitiesChanged;

    /// <summary>
    /// After adding any commit validate the commit history.
    /// Not great for performance but good for testing, so off by default.
    /// </summary>
    public bool AlwaysValidateCommits { get; set; }
    /// <summary>
    /// Bounds how far back a replay of an out-of-order commit resumes, in changes. Lower keeps more snapshots (more
    /// storage, cheaper replay); higher keeps fewer. The only dial in the snapshot checkpoint design.
    /// </summary>
    public int MaxChangesBetweenSnapshotCheckpoints { get; set; } = 100;
    /// <summary>
    /// How long a chain of dynamic changes may get: a change emitted by an authored change is 1 deep, a change that one
    /// emits is 2 deep, and so on. It stops a change that keeps emitting from hanging replay. A commit authored on this
    /// client whose cascade goes deeper is rejected; a commit already in history is replayed with the changes past the
    /// cap dropped, and an error is logged. Every client has to drop the same changes, so changing this after release
    /// needs a new model version, like any other change to how history applies.
    /// </summary>
    public int MaxCascadeDepth
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 64;

    /// <summary>
    /// Controls what replay does with an authored change that edits an entity which never existed.
    /// Defaults to <see cref="MissingEntityHandling.Throw"/>. An app whose dynamic changes create entities should set
    /// <see cref="MissingEntityHandling.Skip"/>: a commit that arrives late can make replay stop creating such an
    /// entity, and an edit a user made to it afterwards is then left without a target. A commit being authored on this
    /// client throws either way. Every client has to treat such a change the same way, so changing this after release
    /// needs a new model version, like any other change to how history applies.
    /// </summary>
    public MissingEntityHandling MissingEntityHandling { get; set; } = MissingEntityHandling.Throw;

    /// <summary>
    /// Controls how an unknown <see cref="IChange"/> <c>$type</c> is handled during deserialization.
    /// Defaults to <see cref="UnknownChangeHandling.Throw"/>; set to <see cref="UnknownChangeHandling.Fallback"/>
    /// to preserve unknown changes as <see cref="OpaqueChange"/>.
    /// </summary>
    public UnknownChangeHandling UnknownChangeHandling { get; set; } = UnknownChangeHandling.Throw;
    /// <summary>
    /// The ordered list of model versions, which also registers the change types, see <see cref="ModelVersionBuilder"/>.
    /// </summary>
    public ModelVersionBuilder ModelVersionBuilder { get; } = new();
    /// <summary>
    /// Rules that emit dynamic changes when an entity changes state, see <see cref="ReactionBuilder"/>.
    /// </summary>
    public ReactionBuilder Reactions { get; } = new();
    public IReadOnlyList<RegisteredChangeType> ChangeTypes => ModelVersionBuilder.ChangeTypes;
    public IReadOnlyList<ModelVersion> ModelVersions => ModelVersionBuilder.Versions;
    /// <summary>the number of the last model version, which every change this app authors is stored with</summary>
    public int CurrentModelVersion => ModelVersions.Count == 0
        ? throw new InvalidOperationException("No model versions are declared, see " + nameof(ModelVersionBuilder))
        : ModelVersions[^1].Number;
    public ObjectTypeListBuilder ObjectTypeListBuilder { get; } = new();
    public IEnumerable<Type> ObjectTypes => ObjectTypeListBuilder.AdapterProviders.SelectMany(p => p.GetRegistrations().Select(r => r.ObjectDbType));
    public JsonSerializerOptions JsonSerializerOptions => _lazyJsonSerializerOptions.Value;
    private readonly JsonOptionsBuilder _jsonOptionsBuilder = new();
    private readonly Lazy<JsonSerializerOptions> _lazyJsonSerializerOptions;
    private readonly Lazy<ChangeDiscriminatorMaps> _lazyChangeDiscriminatorMaps;

    /// <summary>
    /// Cache of derived projected-table SQL metadata, used by <see cref="FastProjection"/>. Stored on
    /// the config so it's shared across repositories and db contexts. Keyed by <see cref="IModel"/>
    /// as well as CLR type because the cached metadata holds model-specific <c>IProperty</c>
    /// instances, table/column names, converters, and provider-delimited SQL: a single config can be
    /// paired with more than one EF model (multiple <see cref="ICrdtDbContext"/> types or providers),
    /// so keying by CLR type alone could hand one model metadata built from another.
    /// </summary>
    internal ConcurrentDictionary<(IModel Model, Type Type), FastProjection.ProjectedTableInfo> ProjectedTableInfoCache { get; } = new();

    public HarmonyConfig()
    {
        _lazyChangeDiscriminatorMaps = new Lazy<ChangeDiscriminatorMaps>(BuildChangeDiscriminatorMaps);
        _lazyJsonSerializerOptions = new Lazy<JsonSerializerOptions>(CreateJsonSerializerOptions);
    }

    private JsonSerializerOptions CreateJsonSerializerOptions()
    {

        var options = new JsonSerializerOptions(JsonSerializerDefaults.General);
        ConfigureExternalJsonOptions(options);
        return options;
    }

    /// <summary>
    /// Configures <see cref="JsonSerializerOptions"/> for Harmony's serialization of <see cref="IChange"/> and <see cref="IObject"/> types.
    /// Also applies any callbacks registered via <see cref="ConfigureJsonOptions(Action{JsonSerializerOptions})"/>.
    /// </summary>
    public void ConfigureExternalJsonOptions(JsonSerializerOptions options)
    {
        var changeDiscriminators = _lazyChangeDiscriminatorMaps.Value;
        options.TypeInfoResolver = options.TypeInfoResolver?.WithAddedModifier(MakeJsonTypeModifier())
            ?? MakeJsonTypeResolver();
        options.Converters.Add(new PeekThenConcreteChangeConverter(changeDiscriminators.ByDiscriminator, UnknownChangeHandling));
        _jsonOptionsBuilder.ApplyTo(options);
    }

    /// <summary>
    /// Registers a callback to customize <see cref="JsonSerializerOptions"/> before they are frozen.
    /// Callbacks run after Harmony's type resolver and change converter are configured.
    /// Replacing <see cref="JsonSerializerOptions.TypeInfoResolver"/> or removing the change converter will break serialization.
    /// </summary>
    public void ConfigureJsonOptions(Action<JsonSerializerOptions> configure)
    {
        _jsonOptionsBuilder.Configure(configure);
    }

    internal bool IsRegisteredChangeType(Type type) => _lazyChangeDiscriminatorMaps.Value.ByType.ContainsKey(type);

    /// <summary>the change's <c>$type</c> discriminator</summary>
    internal string ChangeTypeName(IChange change)
    {
        if (change is OpaqueChange opaque) return opaque.TypeName;
        return _lazyChangeDiscriminatorMaps.Value.ByType.TryGetValue(change.GetType(), out var name)
            ? name
            : change.GetType().Name;
    }

    private ChangeDiscriminatorMaps BuildChangeDiscriminatorMaps()
    {
        ModelVersionBuilder.Freeze();

        var knownChanges = new Dictionary<string, Type>(ChangeTypes.Count);
        var discriminators = new Dictionary<Type, string>(ChangeTypes.Count);
        foreach (var changeType in ChangeTypes)
        {
            knownChanges.Add(changeType.Discriminator, changeType.Type);
            discriminators.Add(changeType.Type, changeType.Discriminator);
        }

        return new ChangeDiscriminatorMaps(knownChanges, discriminators);
    }

    /// <summary>
    /// A stable text form of <see cref="ModelVersions"/>, one line per version.
    /// Use it in a snapshot test so a released version can't be modified by accident: the snapshot may only grow at the end.
    /// </summary>
    public string DescribeModelVersions()
    {
        var builder = new StringBuilder();
        foreach (var version in ModelVersions)
        {
            builder.Append(version.Number)
                .Append(version.Major ? " major " : " ")
                .Append(version.Name)
                .Append(": ")
                .AppendJoin(", ", version.Changes.Select(c => c.InvalidateFrom == version.Number
                    ? c.ChangeType
                    : $"{c.ChangeType} invalidates from {c.InvalidateFrom}"))
                .Append('\n');
        }
        return builder.ToString();
    }

    /// <summary>
    /// A stable text form of <see cref="Reactions"/>, one line per reaction: entity type, order, name. Use it in a
    /// snapshot test next to <see cref="DescribeModelVersions"/>: a change to this text needs a new model version.
    /// </summary>
    public string DescribeReactions()
    {
        var builder = new StringBuilder();
        foreach (var reaction in Reactions.Reactions)
        {
            builder.Append(reaction.EntityType.Name).Append(' ').Append(reaction.Order).Append(' ').Append(reaction.Name).Append('\n');
        }
        return builder.ToString();
    }

    private sealed record ChangeDiscriminatorMaps(
        IReadOnlyDictionary<string, Type> ByDiscriminator,
        IReadOnlyDictionary<Type, string> ByType);

    public Action<JsonTypeInfo> MakeJsonTypeModifier()
    {
        return JsonTypeModifier;
    }

    public IJsonTypeInfoResolver MakeJsonTypeResolver()
    {
        return new DefaultJsonTypeInfoResolver
        {
            Modifiers = { MakeJsonTypeModifier() }
        };
    }

    private void JsonTypeModifier(JsonTypeInfo typeInfo)
    {
        ModelVersionBuilder.Freeze();
        ObjectTypeListBuilder.Freeze();
        var changeTypeDiscriminators = _lazyChangeDiscriminatorMaps.Value.ByType;

        // IChange polymorphism is owned by PeekThenConcreteChangeConverter — do not set PolymorphismOptions.
        if (typeInfo.Kind == JsonTypeInfoKind.Object
            && changeTypeDiscriminators.TryGetValue(typeInfo.Type, out var discriminator))
        {
            AddSyntheticTypeDiscriminator(typeInfo, discriminator);
        }

        if (ObjectTypeListBuilder.JsonTypes?.TryGetValue(typeInfo.Type, out var types) == true)
        {
            if (typeInfo.PolymorphismOptions is null) typeInfo.PolymorphismOptions = new();
            foreach (var type in types)
            {
                typeInfo.PolymorphismOptions!.DerivedTypes.Add(type);
            }
        }
    }

    /// <summary>
    /// Serialize-only <c>$type</c> on concrete change types so write stays a plain concrete serialize
    /// (converter Write does not inject the discriminator). Order forces <c>$type</c> first for the read path.
    /// </summary>
    private static void AddSyntheticTypeDiscriminator(JsonTypeInfo typeInfo, string discriminator)
    {
        var typeName = discriminator;
        var prop = typeInfo.CreateJsonPropertyInfo(typeof(string), CrdtConstants.ChangeDiscriminatorProperty);
        prop.Get = _ => typeName;
        prop.Order = int.MinValue;
        typeInfo.Properties.Add(prop);
    }

    public bool RemoteResourcesEnabled { get; private set; }
    public Type? RemoteResourceMetadataType { get; private set; }
    public string LocalResourceCachePath { get; set; } = Path.GetFullPath("./localResourceCache");
    /// <summary>
    /// When true, a local resource whose file lives under <see cref="LocalResourceCachePath"/> is stored with a path
    /// relative to that directory and resolved against it on read, so the cache directory can move between runs
    /// (iOS reassigns the app container path on reinstall or update). Files outside the cache are still stored
    /// with their absolute path. Callers always see absolute paths. Only enable this when
    /// <see cref="LocalResourceCachePath"/> is set explicitly: the default is relative to the working directory.
    /// </summary>
    public bool StoreLocalResourcePathsRelativeToCache { get; set; }
    public string FailedSyncOutputPath { get; set; } = Path.GetFullPath("./failedSyncs");
    public void AddRemoteResourceEntity<TMetadata>(string? cachePath = null)
        where TMetadata : class
    {
        RemoteResourcesEnabled = true;
        RemoteResourceMetadataType = typeof(TMetadata);
        LocalResourceCachePath = cachePath ?? LocalResourceCachePath;
        ObjectTypeListBuilder.DefaultAdapter().Add<RemoteResource<TMetadata>>(builder =>
        {
            builder.ToTable("RemoteResource");
            builder.Property(r => r.Metadata)
                .HasColumnType("jsonb")
                .HasConversion(
                    m => JsonSerializer.Serialize(m, (JsonSerializerOptions?)null),
                    json => string.IsNullOrEmpty(json)
                        ? null
                        : JsonSerializer.Deserialize<TMetadata>(json, (JsonSerializerOptions?)null)
                );
        });
        ObjectTypeListBuilder.ModelConfigurations.Add((builder, config) =>
        {
            var entity = builder.Entity<LocalResource>();
            entity.HasKey(lr => lr.Id);
            entity.Property(lr => lr.LocalPath);
        });
    }
}
