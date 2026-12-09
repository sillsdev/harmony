# harmony

[![NuGet version](https://img.shields.io/nuget/v/SIL.Harmony.svg?style=flat-square)](https://www.nuget.org/packages/SIL.Harmony/)

A CRDT application library for C#, use it to build offline first applications.

## Install

```sh
dotnet add package SIL.Harmony
```

It's expected that you use Harmony with the .Net IoC container ([IoC intro](https://learn.microsoft.com/en-us/dotnet/core/extensions/dependency-injection)) and with EF Core. If you're not familier with that you can take a look at the [Host](https://learn.microsoft.com/en-us/dotnet/core/extensions/generic-host?tabs=hostbuilder) docs. If you're using ASP.NET Core you already have this setup for you.

#### Prerequisites:
* Setup EF Core in your application ([Getting started docs](https://learn.microsoft.com/en-us/ef/core/get-started/overview/first-app?tabs=netcore-cli))
* Setup a Host, the default host setup for ASP.NET Core will work, or a [generic host](https://learn.microsoft.com/en-us/dotnet/core/extensions/generic-host?tabs=hostbuilder) for desktop apps, depending on your app. Alternatively you could create a [`ServiceCollection`](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.dependencyinjection.servicecollection?view=net-8.0).

### Configure DbContext
EF Core needs to be told about the entities used by Harmony, for now these are just [`Commit`](src/Crdt/Commit.cs), [`Snapshot`](src/Crdt/Db/ObjectSnapshot.cs), and [`ChangeEntitiy`](Crdt.Core/ChangeEntity.cs)
```C#
public class AppDbContext: DbContext {
  protected override void OnModelCreating(ModelBuilder modelBuilder)
  {
      modelBuilder.UseCrdt(crdtConfig.Value);
  }
}
```


> [!TIP]
> [`SampleDbContext`](src/Crdt.Sample/SampleDbContext.cs) has a full example of how to setup the DbContext.


### Register CRDT services
Harmony provides the [`DataModel`](src/Crdt/DataModel.cs) class as the main way the application will interact with the CRDT model. You first need to register it with the IoC container.
```C#
var builder = Host.CreateApplicationBuilder(args);
builder.Service.AddCrdtData<AppDbContext>(config => {});
```
> [!NOTE]
> the config callback passed into `AddCrdtData` is currently empty, we'll come back to that later.

> [!TIP]
> Pay attention to the generic type when calling `AddCrdtData`, this will be the type of your application's DbContext.

### Define CRDT objects
Now that you have the services setup, you need to define a CRDT object. Take a look the following examples
* [`Word`](src/Crdt.Sample/Models/Word.cs) contains a reference to an Antonym Word.
* [`Definition`](src/Crdt.Sample/Models/Definition.cs) references the Word it belongs to. Notice that if the Word Reference is removed, the Definition deletes itself.
* [`Example`](src/Crdt.Sample/Models/Example.cs) this one is special because it uses a YDoc to store the example text in a [Yjs](https://github.com/yjs/yjs) compatible format. This allows the example sentence to be edited by multiple users and have those changes merged using the yjs CRDT algorithm.

Once you have created your CRDT objects, you need to tell Harmony about them. Update the config callback passed into `AddCrdtData`
```C#
services.AddCrdtData<SampleDbContext>(config =>
{
// add the following lines
    config.ObjectTypeListBuilder.DefaultAdapter()
        .Add<Word>()
        .Add<Definition>()
        .Add<Example>();
});
```

### Define CRDT Changes
Now that you've defined your objects, you need to define your changes. These record user intent when making changes to objects. How detailed and specific you make your changes will directly impact how changes get merged between clients and how often users 'lose' changes that they made.

Example [`SetWordTextChange`](src/Crdt.Sample/Changes/SetWordTextChange.cs)
```C#
public class SetWordTextChange(Guid entityId, string text) : Change<Word>(entityId), ISelfNamedType<SetWordTextChange>
{
    public string Text { get; } = text;

    public override ValueTask<IObjectBase> NewEntity(Commit commit, IChangeContext context)
    {
        return new(new Word()
        {
            Id = EntityId,
            Text = Text
        });
    }


    public override ValueTask ApplyChange(Word entity, IChangeContext context)
    {
        entity.Text = Text;
        return ValueTask.CompletedTask;
    }
}
```
This is a fairly simple change, it can either create a new Word entry, or if the `entityId` passed in matches an object that has previously been created, then it will just set the `Text` field on the Word entry matching the Id.

> [!NOTE]
> Changes will be serialized and stored forever. Try to keep the amount of data stored as small as possible.
>
> This change can either create, or update an object. Most changes will probably be either an update, or a create. In those cases you should inherit from `EditChange<T>` or `CreateChange<T>`.

> [!TIP]
> The [Sample](src/Crdt.Sample/Changes) project contain a number of reference changes which are good examples for a couple different change types. There are also a built in [`DeleteChange<T>`](https://github.com/hahn-kev/harmony/blob/external-db-context/src/Crdt/Changes/DeleteChange.cs)

Once you have created your change types, you need to tell Harmony about them by listing them in a model version, see [Model versions](#model-versions). Again update the config callback passed into `AddCrdtData`
```C#
services.AddCrdtData<SampleDbContext>(config =>
{
// add the following lines
    config.ModelVersionBuilder.Add(0, "Before model versions", v => v.Change<SetWordTextChange>());
    config.ObjectTypeListBuilder.DefaultAdapter()
        .Add<Word>()
        .Add<Definition>()
        .Add<Example>();
});
```

### Use change objects to author changes to CRDT objects

Either via DI, or directly from the IoC container get an instance of [`DataModel`](src/Crdt/DataModel.cs) and call `AddChange`
```C#
Guid clientId = ... get a stable Guid representing the application instance
Guid objectId = Guid.NewGuid();
await dataModel.AddChange(
  clientId,
  new SetWordTextChange(objectId, "Hello World")
);
var word = await dataModel.GetLatest<Word>(objectId);
Console.WriteLine(word.Text);
```
> [!IMPORTANT]
> The `ClientId` should be consistent for a project per computer/device. It is used to determine what changes should be synced between clients with the assumption that each client produces changes sequentially. So if a project is on 2 different computers, each copy should have a unique client Id. If they had the same Id, then they would not sync changes properly.
> 
> How the `ClientId` is stored is left up to the application. In FW Lite we created a table to store the ClientId. It's generated automatically when the project is downloaded or created the first time and it should never change after that.
>
> In case of an online web app there could be one ClientId to represent the server. However, if users can author changes offline and sync them later, then each browser would need it's own ClientId.

> [!WARNING]
> If you were to regenerate the `ClientId` for each change or on application start, that would eventually result in poor sync performance, as the sync process checks for new changes to sync per `ClientId`.

## Usage

### Queries
`DataModel` is the primary class for both making changes and getting data. Above you saw an example of making changes, now we'll start querying data.

Query Word objects starting with the letter "A"
```C#
DataModel dataModel; //get from IoC, probably via DI
var wordsStartingWithA = await dataModel.GetLatestObjects<Word>()
    .Where(w => w.Text.StartsWith("a"))
    .ToArrayAsync();
```
Harmony uses EF Core queries under the covers, you can read more about them [here](https://learn.microsoft.com/en-us/ef/core/querying/).

### Submitting Changes
Changes are the only way to modify CRDT data. Here's another example of a change
```C#
DataModel dataModel;
Guid clientId; //get a stable Guid representing the application instance
var definitionId = Guid.NewGuid();
Guid wordId; //get the word Id this definition is related to.
await dataModel.AddChange(clientId, new NewDefinitionChange(definitionId)
        {
            WordId = wordId,
            Text = "Hello",
            PartOfSpeech = partOfSpeech,
            Order = order
        });
```

> [!WARNING]
> You can modify data returned by EF Core, and issue updates and inserts yourself, but that data will be lost, and will not sync properly. Do not directly modify the tables produced by Harmony otherwise you risk losing data.

### Syncing data
Syncing is primarily done using the `DataModel` class, however the implementation of the server side is left up to you. You can find the Lexbox implementation [here](https://github.com/sillsdev/languageforge-lexbox/blob/develop/backend/LexBoxApi/Services/CrdtSyncRoutes.cs). The sync works by having 2 instances of the ISyncable interface. The local one is implemented by `DataModel` and the remote implementation depends on your server side. The FW Lite implementation can be found [here](https://github.com/sillsdev/languageforge-lexbox/blob/eefe404ab90593a2a36185f705babe0bdbcfd0d6/backend/LocalWebApp/CrdtHttpSyncService.cs#L63). You will need to scope the instance to the project as well as deal with authentication.

Once you have a remote representation of the `ISyncable` interface you just call it like this
```C#
DataModel dataModel;
ISyncable remoteModel;
await dataModel.SyncWith(remoteModel);
```
It's that easy. All the heavy lifting is done by the interface which is fairly simple to implement.

### Model versions
Clients on different app versions sync with each other, so an older app receives changes a newer app authored. It skips the ones whose type it doesn't know (stored as `OpaqueChange` with `UnknownChangeHandling.Fallback`) and applies the rest with its old code. A change from a newer version that throws when applied (say, a patch of a property the old model doesn't have) is skipped and logged as a warning, so it doesn't fail the sync; a change from the app's own version or older that throws still fails it. When the older app upgrades, those changes must be replayed.

Model versions make that possible, and they are how change types are registered. Declare them in order, numbered from 0, each listing the change types it added or changed. Version 0 lists every change type that existed before model versions. Every change is stored with the number of the authoring app's latest version, whether or not that version lists the change's type, so a change authored by a newer app carries a number the older app doesn't have yet. Startup fails if no versions are declared, or if a version calls `RemoteResourceChanges<TMetadata>` without a matching `AddCrdtRemoteResources<TMetadata>`, or the other way around. Only add versions at the end, never modify a released one:
```C#
services.AddCrdtRemoteResources<MediaMetadata>();
services.AddCrdtData<AppDbContext>(config =>
{
    config.ModelVersionBuilder
        .Add(0, "Before model versions", v => v
            .Change<NewWordChange>()
            .Change<SetWordTextChange>()
            //the change types AddCrdtRemoteResources needs
            .RemoteResourceChanges<MediaMetadata>())
        .Add(1, "Word notes", v => v.Change<SetWordNoteChange>())
        //a major version regenerates all snapshots on upgrade
        .AddMajor(2, "Reference rewrite", v => v.Change<SetWordTextChange>());
});
```
Call `ReconcileModelVersions` when you open a database, before you use it. A database with nothing stored is at version 0. For each type listed by a version newer than the stored one, it invalidates the changes authored with that version or later, and rebuilds the snapshots from the checkpoint before the oldest of them. A replayed change that throws now fails the reconcile, since it's no longer from a newer version. A major version, or a downgrade, regenerates all snapshots. It throws if an applied version was modified. Querying changes by type is supported on SQLite only.
```C#
await dataModel.ReconcileModelVersions();
```
Listing a type invalidates only the changes authored by apps on the new version or later. When the new behavior must also apply to older changes, pass `invalidateFrom` with the model version to invalidate from. That covers a released version that changed how a type applies but forgot to list it: its apps still stamped their changes with its own number, so invalidating from that version replays only the changes those apps and later ones authored:
```C#
config.ModelVersionBuilder
    .Add(0, "Before model versions", v => v.Change<SetWordNoteChange>().Change<SetTagChange>())
    .Add(1, "Word notes", v => v.Change<SetWordNoteChange>())
    //changed how SetTagChange applies but forgot to list it, its apps authored tags as version 2
    .Add(2, "Notes again", v => v.Change<SetWordNoteChange>())
    .Add(3, "Fix tags", v => v.Change<SetTagChange>(invalidateFrom: 2));
```
To make sure a released version is not modified by accident, add a snapshot test of `HarmonyConfig.DescribeModelVersions()` to your app. A new version only adds a line at the end of the snapshot.

> [!NOTE]
> Model versions add an `AuthoredModelVersion` column to `ChangeEntities` and a `LocalState` table, so an EF migration is required.

### Dynamic changes
A change targets one entity. Sometimes a change to one entity has to change another: moving an image from one word to another edits both, and renaming a word has to update every word that keeps a copy of its text. A dynamic change does that. It is an ordinary change object that is never stored in a commit or synced. Each client derives it again whenever it replays the commit that caused it, and its result is stored under that commit.

There are two ways to produce one.

**Emit** from a change, when the change itself knows what else has to happen. [`MoveWordImageChange`](src/SIL.Harmony.Sample/Changes/MoveWordImageChange.cs) is authored against the word that holds the image:
```C#
public override async ValueTask ApplyChange(Word entity, IChangeContext context)
{
    //an earlier move got here first
    if (entity.ImageResourceId != ImageId) return;
    if (await context.IsObjectDeleted(ToWordId)) return;

    entity.ImageResourceId = null;
    context.Emit(new AddWordImageChange(ToWordId, ImageId));
}
```
When two clients move the same image at the same time, the move that sorts second finds the image gone and does nothing, so the image ends up on one word. Authoring the move as two changes, a removal and an addition, would leave it on both targets.

**React**, when the entity that changes can't know who depends on it. A reaction is a function registered for an entity type. It runs each time a change, authored or dynamic, leaves a new state for an entity of that type, and it emits. The sample keeps `Word.AntonymText` current this way:
```C#
config.Reactions.On<Word>("antonym-text", order: 10, async (before, after, context) =>
{
    if (before is null || before.Text == after.Text) return;
    await foreach (var referrer in context.GetObjectsReferencing(after.Id).OfType<Word>())
    {
        if (referrer.AntonymId == after.Id) context.Emit(new SetAntonymTextChange(referrer.Id, after.Text));
    }
});
```
`before` is null when the change created the entity. A reaction runs for creates, edits, deletes and revives, including the changes it emits itself, so it has to compare `before` and `after` and return when nothing it cares about changed. The name identifies the reaction in the database and must stay the same. Reactions of one entity type run lowest `order` first, and two of them can't share an order, so moving a registration in code can't change how history replays.

A reaction keeps a derived value current, but it can't give it a first value: nothing changed on the antonym when a word starts referencing it. The change that sets the reference fills the value in, as [`SetAntonymReferenceChange`](src/SIL.Harmony.Sample/Changes/SetAntonymReferenceChange.cs) does.

#### How they apply
- Dynamic changes apply right after the change that caused them, first in first out, before the next change of the commit. A dynamic change can emit, and what it emits joins the back of the same queue. After each change Harmony's delete cascade runs first, then your reactions.
- A dynamic change applies like an authored one: it can edit, create, delete or revive, and reads through the same `IChangeContext`. One rule differs: an edit of an entity that never existed is skipped where an authored one throws. It applies to a deleted entity, so check `IsObjectDeleted` when that matters.
- A dynamic change that creates an entity needs `HarmonyConfig.MissingEntityHandling = MissingEntityHandling.Skip`. A commit that arrives late can make replay stop creating the entity, and an authored edit a user made to it is then left without a target. With the default, `Throw`, that edit fails the sync; with `Skip`, replay skips it and logs a warning. Authoring an edit of an entity that never existed throws either way. Changing the setting needs a model version.
- `GetObjectsReferencing` and `GetObjectsOfType` return entities ordered by id, so a loop over them emits in the same order on every client.
- A dynamic change type needs no `$type` name and is not listed in a model version.
- A reaction runs on every change to an entity of its type, in every replay, so check cheaply whether it applies before it queries. `GetObjectsReferencing` and `GetObjectsOfType` each cost a query over the snapshots: a reaction that calls one on every edit adds that query to every change in a sync.
- A chain of dynamic changes may be at most `HarmonyConfig.MaxCascadeDepth` long (64 by default). Authoring a commit that goes deeper throws; a commit already in history is replayed with the changes past the cap dropped, and an error is logged. The delete cascade doesn't count towards the cap: a delete travels as deep as the tree it deletes. Changing the cap needs a model version.
- If anything in the cascade of an authored change throws, the authored change fails with it. For a change from a newer model version that means it is skipped together with everything it caused.
- Everything a dynamic change or a reaction does must depend only on the change and on what the context returns. A clock, a random value or state outside the context gives each client a different result.

#### Deletes
The delete cascade is a reaction built into Harmony. When a change sets `DeletedAt` on a live entity, each entity that references it gets a dynamic change that calls its `RemoveReference`, in id order. An entity that deletes itself there sets off the cascade again, which is how a delete travels from a word to its definitions and on to their examples.

#### Model versions
Making a change emit, adding a reaction, or altering either one changes how history replays, exactly like altering `ApplyChange`. Add a model version that lists the authored change types whose replay is affected: the type that now emits, or the types that trigger the reaction and the types that set what it maintains.

These types usually have changes in history from before the new version, so pass `invalidateFrom: 0`. Without it only changes authored at the new version or later are replayed:
```C#
config.ModelVersionBuilder
    .Add(2, "Antonym text", v => v
        .Change<SetAntonymReferenceChange>(invalidateFrom: 0)
        .Change<NewWordChange>(invalidateFrom: 0)
        .Change<SetWordTextChange>(invalidateFrom: 0));
config.Reactions.On<Word>("antonym-text", order: 10, UpdateAntonymText);
```
`ReconcileModelVersions` stores the names and orders of the registered reactions, and throws when they differ from what is stored and no model version was added. It can't see a change to the body of a reaction, or a change that starts emitting, so those are yours to remember. A snapshot test of `HarmonyConfig.DescribeReactions()` next to the one for `DescribeModelVersions()` helps.

Clients on an older app version don't have the new emit or reaction, so until they upgrade their snapshots differ from those of newer clients. The model version brings them in line when they upgrade.

#### Testing a change that emits
The context Harmony passes to a change implements `IEmittingChangeContext`. To test a change against your own `IChangeContext`, implement that interface on it and record what `Emit` receives.

> [!NOTE]
> Dynamic changes need no EF migration: the reaction names are stored in the existing `LocalState` table.

## Development

### SemVer commit messages

NuGet package versions are calculated from a combination of tags and commit messages. First, the most recent Git tag matching the pattern `v\d+.\d+.\d+` is located. If that is the commit being built, then that version number is used. If there have been any commits since then, the version number will be bumped by looking for one of the following patterns in the commit messages:

* `+semver: major` or `+semver: breaking` - update major version number, reset others to 0 (so 2.3.1 would become 3.0.0)
* `+semver: minor` or `+semver: feature` - update minor version number, reset patch to 0 (so 2.3.1 would become 2.4.0)
* Anything else, including no `+semver` lines at all - update patch version number (so 2.3.1 would become 2.3.2)
    * If you want to include `+semver` lines, then `+semver: patch` or `+semver: fix` are the standard ways to increment a patch version bump, but the patch version will be bumped regardless as long as there is at least one commit since the most recent tag.
