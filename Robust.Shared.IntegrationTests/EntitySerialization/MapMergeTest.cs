using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components; // SCM
using Robust.Shared.Maths;
using Robust.Shared.Utility;
using static Robust.UnitTesting.Shared.EntitySerialization.EntitySaveTestComponent;

namespace Robust.UnitTesting.Shared.EntitySerialization;

/// <summary>
/// Test that loading a pre-init map/grid onto a post-init map should initialize, while loading a post-init map/grid
/// onto a paused map should pause it.
/// </summary>
[TestFixture]
internal sealed partial class MapMergeTest : RobustIntegrationTest
{
    private const string TestTileDefId = "a";
    private const string TestPrototypes = $@"
- type: testTileDef
  id: space

- type: testTileDef
  id: {TestTileDefId}
    ";

    // SCM-start
    [Test]
    public async Task StagedGridLoadPreservesReferencesAndRollsBackOnCancellation()
    {
        var server = StartServer(new() { Pool = false, ExtraPrototypes = TestPrototypes });
        await server.WaitIdleAsync();
        const int maxSteps = 64;
        var entities = server.EntMan;
        var maps = server.System<SharedMapSystem>();
        var loader = server.System<MapLoaderSystem>();
        SerializationTestHelper.LoadTileDefs(server.ProtoMan, server.ResolveDependency<ITileDefinitionManager>(), "space");
        var tile = new Tile(server.ProtoMan.Index<TileDef>(TestTileDefId).TileId);
        var path = new ResPath("staged-grid.yml");

        void CheckGrid(MapId mapId, Entity<MapGridComponent> grid)
        {
            var parent = Find("parent", entities);
            var child = Find("child", entities);
            Assert.That(maps.GetTileRef(grid, Vector2i.Zero).Tile, Is.EqualTo(tile));
            Assert.That(parent.Comp1.ParentUid, Is.EqualTo(grid.Owner));
            Assert.That(child.Comp1.ParentUid, Is.EqualTo(parent.Owner));
            Assert.That(parent.Comp2.Entity, Is.EqualTo(child.Owner));
            Assert.That(child.Comp2.Entity, Is.EqualTo(parent.Owner));
            var uids = new[] { grid.Owner, parent.Owner, child.Owner };
            foreach (var uid in uids)
            {
                var meta = entities.GetComponent<MetaDataComponent>(uid);
                Assert.That(entities.GetComponent<TransformComponent>(uid).MapID, Is.EqualTo(mapId));
                Assert.That(meta.EntityPaused);
                Assert.That(meta.EntityLifeStage, Is.EqualTo(EntityLifeStage.Initialized));
            }

            maps.InitializeMap(mapId);
            foreach (var uid in uids)
            {
                var meta = entities.GetComponent<MetaDataComponent>(uid);
                Assert.That(meta.EntityPaused, Is.False);
                Assert.That(meta.EntityLifeStage, Is.EqualTo(EntityLifeStage.MapInitialized));
            }
        }

        MapLoaderSystem.StagedGridLoad Begin(MapId mapId)
        {
            Assert.That(loader.TryReadFile(path, out var data));
            Assert.That(loader.TryPrepareGrid(data!, path.ToString(), out var prepared));
            return loader.BeginStagedGrid(prepared!, mapId);
        }

        MapId target = default;
        MapLoaderSystem.StagedGridLoad staged = null!;
        await server.WaitAssertion(() =>
        {
            maps.CreateMap(out var source, runMapInit: false);
            var grid = maps.CreateGridEntity(source);
            maps.SetTile(grid, Vector2i.Zero, tile);
            var parent = Get(entities.SpawnAttachedTo(null, new EntityCoordinates(grid.Owner, 0.5f, 0.5f)), entities);
            var child = Get(entities.SpawnAttachedTo(null, new EntityCoordinates(parent.Owner, 0, 0)), entities);
            parent.Comp2.Id = "parent";
            child.Comp2.Id = "child";
            parent.Comp2.Entity = child.Owner;
            child.Comp2.Entity = parent.Owner;
            Assert.That(loader.TrySaveGrid(grid.Owner, path));
            maps.DeleteMap(source);

            maps.CreateMap(out var normal, runMapInit: false);
            Assert.That(loader.TryLoadGrid(normal, path, out var loaded));
            CheckGrid(normal, loaded!.Value);
            maps.DeleteMap(normal);

            // Abort after allocating an orphan, then again with a partially started hierarchy.
            var map = maps.CreateMap(out target, runMapInit: false);
            var before = entities.GetEntities().ToArray();
            using (var pending = Begin(target))
            {
                Assert.That(pending.Step(TimeSpan.Zero), Is.False);
                Assert.That(entities.EntityCount, Is.GreaterThan(before.Length));
            }
            Assert.That(entities.GetEntities(), Is.EquivalentTo(before));
            using (var pending = Begin(target))
            {
                var started = false;
                for (var i = 0; i < maxSteps && !started; i++)
                {
                    Assert.That(pending.Step(TimeSpan.Zero), Is.False);
                    started = entities.AllEntities<EntitySaveTestComponent>().Any(e =>
                        entities.GetComponent<MetaDataComponent>(e.Owner).EntityLifeStage == EntityLifeStage.Initialized);
                }
                Assert.That(started, "The staged grid did not start its first child.");
            }
            Assert.That(entities.GetEntities(), Is.EquivalentTo(before));
            Assert.That(entities.GetComponent<TransformComponent>(map).ChildCount, Is.Zero);
            staged = Begin(target);
        });

        Entity<MapGridComponent>? result = null;
        try
        {
            for (var i = 0; i < maxSteps; i++)
            {
                var done = false;
                await server.WaitAssertion(() =>
                {
                    done = staged.Step(TimeSpan.Zero);
                    Assert.That(maps.IsPaused(target));
                    Assert.That(entities.EntityQuery<EntitySaveTestComponent>(), Is.Empty);
                });
                if (done)
                {
                    result = staged.Grid;
                    break;
                }
                await server.WaitRunTicks(1);
            }
            Assert.That(result, Is.Not.Null);
        }
        finally
        {
            await server.WaitPost(staged.Dispose);
        }

        await server.WaitAssertion(() =>
        {
            CheckGrid(target, result!.Value);
            maps.DeleteMap(target);
            Assert.That(entities.Count<EntitySaveTestComponent>(), Is.Zero);
        });
    }
    // SCM-end

    [Test]
    public async Task TestMapMerge()
    {
        var server = StartServer(new() { Pool = false, ExtraPrototypes = TestPrototypes }); // Pool=false due to TileDef registration
        await server.WaitIdleAsync();
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var loader = server.System<MapLoaderSystem>();
        var tileMan = server.ResolveDependency<ITileDefinitionManager>();

        var mapPath = new ResPath($"{nameof(TestMapMerge)}_map.yml");
        var gridPath = new ResPath($"{nameof(TestMapMerge)}_grid.yml");

        SerializationTestHelper.LoadTileDefs(server.ProtoMan, tileMan, "space");
        var tDef = server.ProtoMan.Index<TileDef>(TestTileDefId);

        MapId mapId = default;
        Entity<TransformComponent, EntitySaveTestComponent> map = default;
        Entity<TransformComponent, EntitySaveTestComponent> ent = default;
        Entity<TransformComponent, EntitySaveTestComponent> grid = default;

        await server.WaitPost(() =>
        {
            var mapUid = mapSys.CreateMap(out mapId, runMapInit: false);
            var gridEnt = mapSys.CreateGridEntity(mapId);
            mapSys.SetTile(gridEnt, Vector2i.Zero, new Tile(tDef.TileId));
            var entUid = entMan.Spawn(null, new MapCoordinates(10, 10, mapId));
            map = Get(mapUid, entMan);
            ent = Get(entUid, entMan);
            grid = Get(gridEnt.Owner, entMan);
        });

        void AssertPaused(EntityUid uid, bool expected = true)
        {
            Assert.That(entMan.GetComponent<MetaDataComponent>(uid).EntityPaused, Is.EqualTo(expected));
        }

        void AssertPreInit(EntityUid uid, bool expected = true)
        {
            Assert.That(entMan!.GetComponent<MetaDataComponent>(uid).EntityLifeStage,
                expected
                    ? Is.LessThan(EntityLifeStage.MapInitialized)
                    : Is.EqualTo(EntityLifeStage.MapInitialized));
        }

        map.Comp2!.Id = nameof(map);
        ent.Comp2!.Id = nameof(ent);
        grid.Comp2!.Id = nameof(grid);

        AssertPaused(map);
        AssertPreInit(map);
        AssertPaused(ent);
        AssertPreInit(ent);
        AssertPaused(grid);
        AssertPreInit(grid);

        // Save then delete everything
        await server.WaitAssertion(() => Assert.That(loader.TrySaveMap(map, mapPath)));
        await server.WaitAssertion(() => Assert.That(loader.TrySaveGrid(grid, gridPath)));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(3));
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));

        // Load a grid onto a pre-init map.
        await server.WaitPost(() => mapSys.CreateMap(out mapId, runMapInit: false));
        Assert.That(mapSys.IsInitialized(mapId), Is.False);
        Assert.That(mapSys.IsPaused(mapId), Is.True);
        // SCM-start
        MapLoaderSystem.PreparedGrid? prepared = null;
        await server.WaitAssertion(() =>
        {
            var count = entMan.EntityCount;
            Assert.That(loader.TryReadFile(gridPath, out var data), Is.True);
            Assert.That(loader.TryPrepareGrid(data!, gridPath.ToString(), out prepared), Is.True);
            Assert.That(entMan.EntityCount, Is.EqualTo(count));
        });
        await server.WaitRunTicks(1);
        await server.WaitAssertion(() =>
        {
            Assert.That(loader.TryFinishGrid(prepared!, mapId, out _), Is.True);
            Assert.That(loader.TryFinishGrid(prepared!, mapId, out _), Is.False);
        });
        // SCM-end
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(1));
        grid = Find(nameof(grid), entMan);
        AssertPaused(grid);
        AssertPreInit(grid);
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));

        // Merge a map onto a pre-init map.
        await server.WaitPost(() => mapSys.CreateMap(out mapId, runMapInit: false));
        Assert.That(mapSys.IsInitialized(mapId), Is.False);
        Assert.That(mapSys.IsPaused(mapId), Is.True);
        await server.WaitAssertion(() => Assert.That(loader.TryMergeMap(mapId, mapPath, out _)));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(2)); // The loaded map entity gets deleted after merging
        ent = Find(nameof(ent), entMan);
        grid = Find(nameof(grid), entMan);
        AssertPaused(grid);
        AssertPreInit(grid);
        AssertPaused(ent);
        AssertPreInit(ent);
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));

        // Load a grid onto a post-init map.
        await server.WaitPost(() => mapSys.CreateMap(out mapId, runMapInit: true));
        Assert.That(mapSys.IsInitialized(mapId), Is.True);
        Assert.That(mapSys.IsPaused(mapId), Is.False);
        await server.WaitAssertion(() => Assert.That(loader.TryLoadGrid(mapId, gridPath, out _)));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(1));
        grid = Find(nameof(grid), entMan);
        AssertPaused(grid, false);
        AssertPreInit(grid, false);
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));

        // Merge a map onto a post-init map.
        await server.WaitPost(() => mapSys.CreateMap(out mapId, runMapInit: true));
        Assert.That(mapSys.IsInitialized(mapId), Is.True);
        Assert.That(mapSys.IsPaused(mapId), Is.False);
        await server.WaitAssertion(() => Assert.That(loader.TryMergeMap(mapId, mapPath, out _)));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(2));
        ent = Find(nameof(ent), entMan);
        grid = Find(nameof(grid), entMan);
        AssertPaused(grid, false);
        AssertPreInit(grid, false);
        AssertPaused(ent, false);
        AssertPreInit(ent, false);
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));

        // Load a grid onto a paused post-init map.
        await server.WaitPost(() => mapSys.CreateMap(out mapId, runMapInit: true));
        await server.WaitPost(() => mapSys.SetPaused(mapId, true));
        Assert.That(mapSys.IsInitialized(mapId), Is.True);
        Assert.That(mapSys.IsPaused(mapId), Is.True);
        await server.WaitAssertion(() => Assert.That(loader.TryLoadGrid(mapId, gridPath, out _)));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(1));
        grid = Find(nameof(grid), entMan);
        AssertPaused(grid);
        AssertPreInit(grid, false);
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));

        // Merge a map onto a paused post-init map.
        await server.WaitPost(() => mapSys.CreateMap(out mapId, runMapInit: true));
        await server.WaitPost(() => mapSys.SetPaused(mapId, true));
        Assert.That(mapSys.IsInitialized(mapId), Is.True);
        Assert.That(mapSys.IsPaused(mapId), Is.True);
        await server.WaitAssertion(() => Assert.That(loader.TryMergeMap(mapId, mapPath, out _)));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(2));
        ent = Find(nameof(ent), entMan);
        grid = Find(nameof(grid), entMan);
        AssertPaused(grid);
        AssertPreInit(grid, false);
        AssertPaused(ent);
        AssertPreInit(ent, false);
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));

        // Check that the map initialization deserialziation options have no effect.
        // We are loading onto an existing map, deserialization shouldn't modify it directly.


        // Load a grid onto a pre-init map, with InitializeMaps = true
        await server.WaitPost(() => mapSys.CreateMap(out mapId, runMapInit: false));
        Assert.That(mapSys.IsInitialized(mapId), Is.False);
        Assert.That(mapSys.IsPaused(mapId), Is.True);
        var opts = DeserializationOptions.Default with {InitializeMaps = true};
        await server.WaitAssertion(() => Assert.That(loader.TryLoadGrid(mapId, gridPath, out _, opts)));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(1));
        grid = Find(nameof(grid), entMan);
        AssertPaused(grid);
        AssertPreInit(grid);
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));

        // Merge a map onto a pre-init map, with InitializeMaps = true
        await server.WaitPost(() => mapSys.CreateMap(out mapId, runMapInit: false));
        Assert.That(mapSys.IsInitialized(mapId), Is.False);
        Assert.That(mapSys.IsPaused(mapId), Is.True);
        opts = DeserializationOptions.Default with {InitializeMaps = true};
        await server.WaitAssertion(() => Assert.That(loader.TryMergeMap(mapId, mapPath, out _, opts)));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(2)); // The loaded map entity gets deleted after merging
        ent = Find(nameof(ent), entMan);
        grid = Find(nameof(grid), entMan);
        AssertPaused(grid);
        AssertPreInit(grid);
        AssertPaused(ent);
        AssertPreInit(ent);
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));

        // Load a grid onto a post-init map, with PauseMaps = true
        await server.WaitPost(() => mapSys.CreateMap(out mapId, runMapInit: true));
        Assert.That(mapSys.IsInitialized(mapId), Is.True);
        Assert.That(mapSys.IsPaused(mapId), Is.False);
        opts = DeserializationOptions.Default with {PauseMaps = true};
        await server.WaitAssertion(() => Assert.That(loader.TryLoadGrid(mapId, gridPath, out _, opts)));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(1));
        grid = Find(nameof(grid), entMan);
        AssertPaused(grid, false);
        AssertPreInit(grid, false);
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));

        // Load a grid onto a post-init map, with PauseMaps = true
        await server.WaitPost(() => mapSys.CreateMap(out mapId, runMapInit: true));
        Assert.That(mapSys.IsInitialized(mapId), Is.True);
        Assert.That(mapSys.IsPaused(mapId), Is.False);
        opts = DeserializationOptions.Default with {PauseMaps = true};
        await server.WaitAssertion(() => Assert.That(loader.TryMergeMap(mapId, mapPath, out _, opts)));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(2));
        ent = Find(nameof(ent), entMan);
        grid = Find(nameof(grid), entMan);
        AssertPaused(grid, false);
        AssertPreInit(grid, false);
        AssertPaused(ent, false);
        AssertPreInit(ent, false);
        await server.WaitPost(() => mapSys.DeleteMap(mapId));
        Assert.That(entMan.Count<EntitySaveTestComponent>(), Is.EqualTo(0));
    }
}
