using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameObjects;
using Robust.Server.Player;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Network;
// SCM-start
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Maths;
using Robust.UnitTesting.Shared.EntitySerialization;
// SCM-end

namespace Robust.UnitTesting.Shared.GameState;

internal sealed partial class VisibilityTest : RobustIntegrationTest
{
    // SCM-start
    [TestCase(false)]
    [TestCase(true)]
    public async Task StagedGridIsHiddenUntilPublished(bool pvs)
    {
        const string floor = "floor";
        const string tiles = $"""
            - type: testTileDef
              id: space
            - type: testTileDef
              id: {floor}
            """;
        const string cargoName = "Cargo loaded before the first ACK";
        var offset = new Vector2(0.5f, 0.5f);
        await using var pair = await StartConnectedPair(
            new() { Pool = false, ExtraPrototypes = tiles },
            new() { Pool = false });
        var (client, server) = pair;
        var entities = server.EntMan;
        var maps = server.System<SharedMapSystem>();
        var loader = server.System<MapLoaderSystem>();
        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetPVS, pvs));
        await RunTicksSync(server, client, 10);

        EntityUid destination = default;
        NetEntity viewer = default;
        await server.WaitPost(() =>
        {
            destination = maps.CreateMap();
            var actor = entities.SpawnAttachedTo(null, new EntityCoordinates(destination, Vector2.Zero));
            viewer = entities.GetNetEntity(actor);
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, actor);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 10);
        await client.WaitAssertion(() => Assert.That(client.EntMan.TryGetEntity(viewer, out _), Is.True));

        MapLoaderSystem.StagedGridLoad? load = null;
        MapId staging = default;
        NetEntity stagingMap = default;
        NetEntity[] pending = [];
        NetEntity grid = default;
        NetEntity cargo = default;
        try
        {
            await server.WaitAssertion(() =>
            {
                SerializationTestHelper.LoadTileDefs(server.ProtoMan, server.ResolveDependency<ITileDefinitionManager>(), "space");
                maps.CreateMap(out var source, runMapInit: false);
                var original = maps.CreateGridEntity(source);
                maps.SetTile(original, Vector2i.Zero, new Tile(server.ProtoMan.Index<TileDef>(floor).TileId));
                var child = entities.SpawnAttachedTo(null, new EntityCoordinates(original.Owner, offset));
                server.System<MetaDataSystem>().SetEntityName(child, cargoName);
                var (data, _) = loader.SerializeEntitiesRecursive([original.Owner]);
                maps.DeleteMap(source);

                stagingMap = entities.GetNetEntity(maps.CreateMap(out staging, runMapInit: false));
                Assert.That(loader.TryPrepareGrid(data, nameof(StagedGridIsHiddenUntilPublished), out var prepared));
                var before = entities.GetEntities().ToHashSet();
                load = loader.BeginStagedGrid(prepared!, staging);
                Assert.That(load.Step(TimeSpan.Zero), Is.False);
                Assert.That(load.Step(TimeSpan.Zero), Is.False);
                pending = entities.GetEntities().Except(before).Select(uid => entities.GetNetEntity(uid)).ToArray();
                Assert.That(pending, Has.Length.EqualTo(2));
            });
            await AssertHidden();

            await server.WaitAssertion(() =>
            {
                Assert.That(load!.Step(TimeSpan.MaxValue), Is.True);
                Assert.That(load.Grid, Is.Not.Null);
                grid = entities.GetNetEntity(load.Grid!.Value.Owner);
                cargo = pending.Single(uid => uid != grid);
                maps.InitializeMap(staging);
            });
            // Let the client acknowledge several ticks after deserialization, before publication.
            await AssertHidden();

            await server.WaitAssertion(() =>
            {
                Assert.That(load!.PublishForTransfer(), Is.True);
                server.System<SharedTransformSystem>().SetCoordinates(load.Grid!.Value.Owner,
                    new EntityCoordinates(destination, Vector2.One));
            });
            await RunTicksSync(server, client, 10);
            await client.WaitAssertion(() =>
            {
                Assert.That(client.EntMan.TryGetEntity(stagingMap, out _), Is.False);
                Assert.That(client.EntMan.TryGetEntity(grid, out var receivedGrid), Is.True);
                Assert.That(client.EntMan.TryGetEntity(cargo, out _), Is.True);
                Assert.That(client.MetaData(cargo).EntityName, Is.EqualTo(cargoName));
                Assert.That(client.Transform(cargo).ParentUid, Is.EqualTo(receivedGrid!.Value));
                Assert.That(client.Transform(cargo).LocalPosition, Is.EqualTo(offset));
            });
        }
        finally
        {
            await server.WaitPost(() => load?.Dispose());
        }

        async Task AssertHidden()
        {
            await RunTicksSync(server, client, 10);
            await client.WaitAssertion(() =>
            {
                Assert.That(client.EntMan.TryGetEntity(stagingMap, out _), Is.False);
                foreach (var uid in pending)
                    Assert.That(client.EntMan.TryGetEntity(uid, out _), Is.False);
            });
        }
    }
    // SCM-end

    /// <summary>
    /// This tests checks that entity visibility masks are recursively applied to children.
    /// </summary>
    [Test]
    public async Task UnknownEntityTest()
    {
        var server = StartServer();
        await server.WaitIdleAsync();

        var xforms = server.System<SharedTransformSystem>();
        var vis = server.System<VisibilitySystem>();

        const int RequiredMask = 1;
        // All entities need to have this mask set ... which defeat the whole point of that bit?

        // Spawn a stack of entities
        int N = 6;
        var ents = new EntityUid[N];
        var metaComp = new MetaDataComponent[N];
        var visComp = new VisibilityComponent[N];
        await server.WaitPost(() =>
        {
            for (int i = 0; i < N; i++)
            {
                var ent = server.EntMan.Spawn();

                ents[i] = ent;
                metaComp[i] = server.EntMan.GetComponent<MetaDataComponent>(ent);
                visComp[i] = server.EntMan.AddComponent<VisibilityComponent>(ent);

                vis.AddLayer((ent, visComp[i]), (ushort)(1 << i));
                if (i > 0)
                    xforms.SetParent(ent, ents[i - 1]);
            }
        });

        // Each entity's visibility mask should include the parent's mask
        var mask = RequiredMask;
        for (int i = 0; i < N; i++)
        {
            mask |= 1 << i;
            var meta = metaComp[i];
            Assert.That(meta.VisibilityMask, Is.EqualTo(mask));
        }

        // Adding a layer to the root entity's mask will apply it to all children
        var extraMask = 1 << (N + 1);
        mask = RequiredMask | extraMask;
        vis.AddLayer((ents[0], visComp[0]), (ushort)extraMask);
        for (int i = 0; i < N; i++)
        {
            mask |= 1 << i;
            var meta = metaComp[i];
            Assert.That(meta.VisibilityMask, Is.EqualTo(mask));
        }

        // Removing the removes it from all children.
        vis.RemoveLayer((ents[0], visComp[0]), (ushort)extraMask);
        mask = RequiredMask;
        for (int i = 0; i < N; i++)
        {
            mask |= 1 << i;
            var meta = metaComp[i];
            Assert.That(meta.VisibilityMask, Is.EqualTo(mask));
        }

        // Detaching an entity from the stack updates it, and it's children's mask
        var split = N / 2;
        await server.WaitPost(() => xforms.SetParent(ents[split], EntityUid.Invalid));

        mask = RequiredMask;
        for (int i = 0; i < split; i++)
        {
            mask |= 1 << i;
            var meta = metaComp[i];
            Assert.That(meta.VisibilityMask, Is.EqualTo(mask));
        }

        mask = RequiredMask;
        for (int i = split; i < N; i++)
        {
            mask |= 1 << i;
            var meta = metaComp[i];
            Assert.That(meta.VisibilityMask, Is.EqualTo(mask));
        }

        // Re-attaching the entity also updates the masks.
        await server.WaitPost(() => xforms.SetParent(ents[split], ents[split - 1]));
        mask = RequiredMask;
        for (int i = 0; i < N; i++)
        {
            mask |= 1 << i;
            var meta = metaComp[i];
            Assert.That(meta.VisibilityMask, Is.EqualTo(mask));
        }

        // Setting a mask on a child does not propagate upwards, only downwards
        vis.AddLayer((ents[split], visComp[split]), (ushort)extraMask);
        mask = RequiredMask;
        for (int i = 0; i < split; i++)
        {
            mask |= 1 << i;
            var meta = metaComp[i];
            Assert.That(meta.VisibilityMask, Is.EqualTo(mask));
        }

        mask |= extraMask;
        for (int i = split; i < N; i++)
        {
            mask |= 1 << i;
            var meta = metaComp[i];
            Assert.That(meta.VisibilityMask, Is.EqualTo(mask));
        }
    }
}
