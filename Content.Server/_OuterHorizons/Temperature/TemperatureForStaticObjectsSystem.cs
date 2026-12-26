
using Content.Server.Atmos.EntitySystems;
using Content.Server.Temperature;
using Content.Shared.Atmos;
using Content.Shared.Inventory;
using Content.Shared.Rejuvenate;
using Content.Shared.Temperature;
using Content.Shared.Projectiles;
using Content.Shared.Temperature.Components;
using Content.Shared.Temperature.HeatContainer;
using Content.Shared.Temperature.Systems;
using System.Numerics;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Timing;
using Content.Shared._OuterHorizons.ParticleSystem;
using Robust.Shared.Prototypes;
using Content.Shared.Decals;
using Robust.Shared.Random;
using Content.Shared.Damage.Systems;
using Content.Shared.Destructible;
using Robust.Shared.Map;
using Content.Server.Atmos.Components;
using Content.Shared.Atmos.Components;
using Content.Server.Temperature.Systems;
using Content.Shared.Mobs;
using Content.Shared._OuterHorizons.Temperature;
using System.Linq;
using Robust.Shared.Enums;


namespace Content.Server._OuterHorizons.Temperature;



public sealed class MapTemperatureContainer
{
    public MapId mapid;
    public TemperatureForStaticObjectsSystem parentSys;
    public IEntityManager _entityManager;
    public Dictionary<EntityUid, GridTemperatureContainer> gridsOnMap = new();

    public MapTemperatureContainer(MapId mapid, SharedMapSystem mapSystem, IEntityManager _entityManager, TemperatureForStaticObjectsSystem parentSys)
    {
        this.mapid = mapid;
        this.parentSys = parentSys;
        this._entityManager = _entityManager;
        var grids = mapSystem.GetAllGrids(mapid);
        foreach (var grid in grids)
        {
            gridsOnMap.TryAdd(grid, new GridTemperatureContainer(grid, this, _entityManager, mapSystem));
        }
    }

    /*
    public void EmergencyReloadAllObjectsOnGrids()
    {
        foreach (var grid in gridsOnMap)
        {
            grid.Value._activeWalls.Clear();
            grid.Value._activeWallsBuffer.Clear();
            grid.Value._addNextFrame.Clear();
            grid.Value._allTTC.Clear();
            grid.Value._deleteNextFrame.Clear();
        }
        var query = _entityManager.EntityQueryEnumerator<TemperatureTransfererComponent, TemperatureComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var transfer, out var temp, out var xform))
        {
            if (xform.GridUid == null) continue;
            if (!gridsOnMap.TryGetValue(xform.GridUid.Value, out GridTemperatureContainer? gtc)) continue;
            gtc._allTTC.TryAdd(uid, (xform, temp, transfer));
        }
    }
    */
}

/*
public struct WallNeighbors
{
    public HashSet<EntityUid> neighbours;

    public WallNeighbors()
    {
        neighbours = new HashSet<EntityUid>();
    }

    //[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    //public EntityUid Get(int i) => i switch { 0 => N0, 1 => N1, 2 => N2, _ => N3 };

    public void Set(EntityUid uid)
    {
        if (neighbours == null) neighbours = new HashSet<EntityUid>();
        if (!neighbours.Contains(uid)) neighbours.Add(uid);
        //switch (i) { case 0: N0 = uid; break; case 1: N1 = uid; break; case 2: N2 = uid; break; default: N3 = uid; break; }
    }
}
*/
public readonly struct ThermalNeighbor
{
    public WallRuntime Wall { get; }
    public float EffectiveConductivity { get; }

    public ThermalNeighbor(WallRuntime wall, float effectiveConductivity)
    {
        Wall = wall;
        EffectiveConductivity = effectiveConductivity;
    }
}

public sealed class WallRuntime
{
    public EntityUid Uid { get; }
    public TransformComponent Xform { get; }
    public TemperatureComponent Temp { get; }
    public TemperatureTransfererComponent TTC { get; }
    public Vector2i Position { get; }
    public int Phase { get; }

    // Cached walls in the four adjacent tiles. A tile may contain more than one
    // transferer, so this is a list rather than four single references.
    public List<ThermalNeighbor> Neighbors { get; } = new(4);

    // Preserves the old TransferEntityHeat rule: count ALL anchored entities
    // in the four adjacent tiles, not only temperature-transferer entities.
    public int AnchoredNeighborCount { get; set; }

    // A cached neighbour may still hold this runtime object after it has been
    // removed from the grid index. The flag makes such stale links harmless.
    public bool IsRegistered { get; set; } = true;

    // Appearance is only updated when the rounded ratio changes.
    public float LastGlowRatio { get; set; } = -1f;

    public WallRuntime(
        EntityUid uid,
        TransformComponent xform,
        TemperatureComponent temp,
        TemperatureTransfererComponent ttc,
        Vector2i position)
    {
        Uid = uid;
        Xform = xform;
        Temp = temp;
        TTC = ttc;
        Position = position;
        Phase = (position.X + position.Y) & 1;
    }
}

public sealed class GridTemperatureContainer
{
    public EntityUid grid;
    public MapTemperatureContainer parentMap;
    public Dictionary<EntityUid, (TimeSpan deleteAt, float lastTemp, TransformComponent xform, TemperatureComponent temp, TemperatureTransfererComponent ttc)> _activeWalls = new();
    public Dictionary<EntityUid, (TimeSpan deleteAt, float lastTemp, TransformComponent xform, TemperatureComponent temp, TemperatureTransfererComponent ttc)> _activeWallsBuffer = new();
    public Dictionary<EntityUid, (TimeSpan deleteAt, float lastTemp, TransformComponent xform, TemperatureComponent temp, TemperatureTransfererComponent ttc)> _addNextFrame = new();
    public HashSet<EntityUid> _deleteNextFrame = new();
    public Dictionary<EntityUid, (TransformComponent xform, TemperatureComponent temp, TemperatureTransfererComponent ttc)> _allTTC = new();

    // Runtime spatial cache used by UpdateSolver. These dictionaries are only
    // changed when walls are added/removed/re-anchored, not during heat solving.
    private readonly Dictionary<EntityUid, WallRuntime> _wallRuntimeByUid = new();
    private readonly Dictionary<Vector2i, List<WallRuntime>> _wallRuntimeByTile = new();
    private readonly List<EntityUid> _reconcileBuffer = new();



    public MapGridComponent gridComponent;


    private EntityUid[]? _scanSnapshot;
    private int _scanCursor;
    private int _scanPhase;
    private int _scanAdded;

    private TimeSpan fiveSec = TimeSpan.FromSeconds(5);

    public GridTemperatureContainer(
        EntityUid grid,
        MapTemperatureContainer parentMap,
        IEntityManager _entityManager,
        SharedMapSystem mapSystem)
    {
        this.grid = grid;
        this.parentMap = parentMap;
        if (!_entityManager.TryGetComponent(grid, out MapGridComponent? gridc))
            throw new Exception("ну нету блять почему-то у грида компонента грида");
        gridComponent = gridc;

        var q = _entityManager.EntityQueryEnumerator<TemperatureTransfererComponent, TemperatureComponent, TransformComponent>();
        while (q.MoveNext(out var uid, out var ttc, out var temp, out var xform))
        {
            if (xform.GridUid != grid || xform.MapID != parentMap.mapid || !xform.Anchored)
                continue;

            _allTTC.TryAdd(uid, (xform, temp, ttc));
            AddWallRuntime(uid, xform, temp, ttc, mapSystem, refreshNeighbors: false);
        }

        // Build links only after every wall has been inserted into the UID/tile
        // indices, so the first wall also sees walls encountered later in the query.
        foreach (var wall in _wallRuntimeByUid.Values)
            RebuildNeighbors(wall, mapSystem);
    }

    // Keep the exact direction order used by the original (1 << i) loop.
    private static readonly AtmosDirection[] NeighborDirections =
    {
        (AtmosDirection)1,
        (AtmosDirection)2,
        (AtmosDirection)4,
        (AtmosDirection)8
    };

    private void AddWallRuntime(
        EntityUid uid,
        TransformComponent xform,
        TemperatureComponent temp,
        TemperatureTransfererComponent ttc,
        SharedMapSystem mapSystem,
        bool refreshNeighbors = true)
    {
        if (!xform.Anchored || xform.GridUid != grid || xform.MapID != parentMap.mapid)
            return;

        RemoveWallRuntime(uid, mapSystem);

        var position = mapSystem.TileIndicesFor(grid, gridComponent, xform.Coordinates);
        var runtime = new WallRuntime(uid, xform, temp, ttc, position);
        _wallRuntimeByUid[uid] = runtime;

        if (!_wallRuntimeByTile.TryGetValue(position, out var wallsAtTile))
        {
            wallsAtTile = new List<WallRuntime>(1);
            _wallRuntimeByTile.Add(position, wallsAtTile);
        }

        wallsAtTile.Add(runtime);

        if (refreshNeighbors)
        {
            RebuildNeighbors(runtime, mapSystem);
            RefreshAdjacentWalls(position, mapSystem);
        }
    }

    public void AddWallRuntimeForEntity(
        EntityUid uid,
        TransformComponent xform,
        TemperatureComponent temp,
        TemperatureTransfererComponent ttc,
        SharedMapSystem mapSystem)
    {
        AddWallRuntime(uid, xform, temp, ttc, mapSystem);
    }

    public bool HasWallRuntime(EntityUid uid)
    {
        return _wallRuntimeByUid.TryGetValue(uid, out var runtime) && runtime.IsRegistered;
    }

    public bool RemoveWallRuntime(EntityUid uid, SharedMapSystem mapSystem)
    {
        if (!_wallRuntimeByUid.Remove(uid, out var runtime))
            return false;

        // Invalidate first: even if a neighbour's list is temporarily stale, it
        // must never transfer heat through this runtime again.
        runtime.IsRegistered = false;

        if (_wallRuntimeByTile.TryGetValue(runtime.Position, out var wallsAtTile))
        {
            wallsAtTile.Remove(runtime);
            if (wallsAtTile.Count == 0)
                _wallRuntimeByTile.Remove(runtime.Position);
        }

        // The entity is already absent from the UID cache, so rebuilding adjacent
        // walls removes links to it and refreshes the anchored-entity count.
        RefreshAdjacentWalls(runtime.Position, mapSystem);
        return true;
    }

    // Removes every reference owned by this grid. Used for component shutdowns
    // and when a wall moves to another grid/map.
    public bool RemoveTrackedEntity(EntityUid uid, SharedMapSystem mapSystem)
    {
        var wasTracked = _allTTC.Remove(uid);
        wasTracked |= _activeWalls.Remove(uid);
        wasTracked |= _activeWallsBuffer.Remove(uid);
        wasTracked |= _addNextFrame.Remove(uid);
        wasTracked |= RemoveWallRuntime(uid, mapSystem);
        _deleteNextFrame.Remove(uid);
        return wasTracked;
    }

    // Called while reconciling map/grid ownership, before UpdateSolver. This is
    // deliberately based on the live TransformComponent rather than a specific
    // ReAnchorEvent, because RobustToolbox versions differ in how grid splitting
    // reports re-anchoring.
    public void ReconcileTrackedEntities(IEntityManager entityManager, SharedMapSystem mapSystem)
    {
        _reconcileBuffer.Clear();
        foreach (var uid in _allTTC.Keys)
            _reconcileBuffer.Add(uid);

        foreach (var uid in _reconcileBuffer)
        {
            if (!entityManager.EntityExists(uid))
            {
                RemoveTrackedEntity(uid, mapSystem);
                continue;
            }

            var data = _allTTC[uid];
            var xform = data.xform;

            // A live entity may have been re-anchored onto another grid, or its
            // entire grid may have moved to another map. Remove it from this
            // container and register it with the container that now owns it.
            if (xform.GridUid != grid || xform.MapID != parentMap.mapid)
            {
                TemperatureComponent? transferTemp = null;
                TemperatureTransfererComponent? transferTtc = null;
                var shouldTransfer = xform.Anchored && xform.GridUid != null;
                if (shouldTransfer)
                {
                    shouldTransfer = entityManager.TryGetComponent(uid, out transferTemp) &&
                                     entityManager.TryGetComponent(uid, out transferTtc);
                }

                RemoveTrackedEntity(uid, mapSystem);

                if (shouldTransfer)
                    parentMap.parentSys.TransferEntity(uid, (xform, transferTemp!, transferTtc!));

                continue;
            }

            // An unanchored entity is not part of the wall simulation. Keep no
            // active/runtime references; the anchor event will register it again.
            if (!xform.Anchored)
            {
                RemoveTrackedEntity(uid, mapSystem);
                continue;
            }

            // The component shutdown/startup events normally keep these references
            // current. Refresh the tuple and reconstruct a missing runtime as a
            // defensive recovery path.
            _allTTC[uid] = (xform, data.temp, data.ttc);
            if (!HasWallRuntime(uid))
                AddWallRuntime(uid, xform, data.temp, data.ttc, mapSystem);
        }
    }

    public void RefreshAdjacentWalls(Vector2i changedTile, SharedMapSystem mapSystem)
    {
        for (var i = 0; i < NeighborDirections.Length; i++)
        {
            var neighborTile = changedTile.Offset(NeighborDirections[i]);
            if (!_wallRuntimeByTile.TryGetValue(neighborTile, out var wallsAtTile))
                continue;

            for (var j = 0; j < wallsAtTile.Count; j++)
                RebuildNeighbors(wallsAtTile[j], mapSystem);
        }
    }

    private void RebuildNeighbors(WallRuntime wall, SharedMapSystem mapSystem)
    {
        wall.Neighbors.Clear();
        var anchoredCount = 0;

        for (var i = 0; i < NeighborDirections.Length; i++)
        {
            var neighborTile = wall.Position.Offset(NeighborDirections[i]);
            var anchoredEntities = mapSystem.GetAnchoredEntities((grid, gridComponent), neighborTile);

            foreach (var anchoredUid in anchoredEntities)
            {
                // Keep the original semantics: every anchored entity contributes
                // to the count, even if it is not a thermal wall.
                anchoredCount++;

                if (_wallRuntimeByUid.TryGetValue(anchoredUid, out var neighbor)
                 && neighbor.TTC.underground == wall.TTC.underground)
                    wall.Neighbors.Add(BuildThermalNeighbor(wall, neighbor));
            }
        }
        var anchoredEntitiesBelow = mapSystem.GetAnchoredEntities((grid, gridComponent), wall.Position);

        foreach (var anchoredUid in anchoredEntitiesBelow)
        {
            // Keep the original semantics: every anchored entity contributes
            // to the count, even if it is not a thermal wall.
            if (anchoredUid == wall.Uid) continue;

            anchoredCount++;

            if (_wallRuntimeByUid.TryGetValue(anchoredUid, out var neighbor))
                wall.Neighbors.Add(BuildThermalNeighbor(wall, neighbor));
        }


        wall.AnchoredNeighborCount = anchoredCount;
    }

    // These values depend on prototype/component configuration, not on the
    // instantaneous temperatures. Cache them until the connection is rebuilt.
    private static ThermalNeighbor BuildThermalNeighbor(WallRuntime from, WallRuntime to)
    {
        float tagmultTo = 1f;
        float tagmultFrom = 1f;

        foreach (string tag in from.TTC.tags)
        {
            if (to.TTC.tagsmults.TryGetValue(tag, out float value))
                tagmultFrom *= value;
        }

        foreach (string tag in to.TTC.tags)
        {
            if (from.TTC.tagsmults.TryGetValue(tag, out float value))
                tagmultTo *= value;
        }

        var condA = from.Temp.ThermalConductivity * 10f * from.TTC.ThermalConductivity * tagmultFrom;
        var condB = to.Temp.ThermalConductivity * 10f * to.TTC.ThermalConductivity * tagmultTo;
        var condSum = condA + condB;
        var effectiveConductivity = condA <= 0f || condB <= 0f || condSum <= 0f
            ? 0f
            : (2f * condA * condB) / condSum;

        var capA = from.Temp.HeatCapacity;
        var capB = to.Temp.HeatCapacity;
        var equivalentHeatCapacity = capA <= 0f || capB <= 0f
            ? 0f
            : (capA * capB) / (capA + capB);

        return new ThermalNeighbor(to, effectiveConductivity);
    }


    public void UpdateTimers(int phase, IEntityManager _entityManager, TimeSpan _timing, SharedMapSystem _mapSystem, AtmosphereSystem _atmosphere)
    {
        if (_scanSnapshot != null) UpdateChunks(10000000, _entityManager, _timing, _mapSystem, _atmosphere); // forcing

        _activeWallsBuffer.Clear();
        foreach (var e in _activeWalls)
        {
            EntityUid uid = e.Key;
            TimeSpan deleteAt = e.Value.deleteAt;
            float lastTemp = e.Value.lastTemp;
            TransformComponent xform = e.Value.xform;
            TemperatureComponent temp = e.Value.temp;
            TemperatureTransfererComponent ttc = e.Value.ttc;
            //WallNeighbors? wn = e.Value.neighbors;
            if (_deleteNextFrame.Contains(uid) || !uid.IsValid() || !_entityManager.EntityExists(uid) ||
                xform.Anchored == false || xform.GridUid != grid || xform.MapID != parentMap.mapid || ttc == null) continue;

            if (deleteAt < _timing)
            {
                float diff = MathF.Abs(temp.Temperature - lastTemp);
                if (diff > 1f)
                {
                    deleteAt = _timing + TimeSpan.FromSeconds(4 + (phase*2-1));
                    lastTemp = temp.Temperature;
                }
                else
                {
                    continue;
                }
            }
            _activeWallsBuffer.Add(uid, (deleteAt, lastTemp, xform, temp, ttc));
        }
        (_activeWalls, _activeWallsBuffer) = (_activeWallsBuffer, _activeWalls);

        _scanSnapshot = new EntityUid[_allTTC.Count];
        _allTTC.Keys.CopyTo(_scanSnapshot, 0);
        _scanCursor = 0;
        _scanPhase = phase;
        _scanAdded = 0;
    }
    public bool UpdateChunks(int WallsPerTick, IEntityManager _entityManager, TimeSpan _timing, SharedMapSystem _mapSystem, AtmosphereSystem _atmosphere)
    {
        if (_scanSnapshot != null)
        {
            List<(EntityUid, (TransformComponent xform, TemperatureComponent temp, TemperatureTransfererComponent ttc))> toDelete = new();
            var end = Math.Min(_scanCursor + WallsPerTick, _scanSnapshot.Length);
            for (var i = _scanCursor; i < end; i++)
            {
                var uid = _scanSnapshot[i];
                if (!_allTTC.TryGetValue(uid, out var v)) continue;

                // Check ownership BEFORE the active-wall fast path. Otherwise an
                // already-burning wall can remain forever in its previous grid.
                if (v.xform.GridUid != grid || v.xform.MapID != parentMap.mapid)
                {
                    toDelete.Add((uid, v));
                    continue;
                }

                if (_activeWalls.ContainsKey(uid) || _addNextFrame.ContainsKey(uid)) continue;
                if (v.xform.Anchored == false) continue;
                if (!HasWallRuntime(uid))
                    AddWallRuntime(uid, v.xform, v.temp, v.ttc, _mapSystem);

                //if (!_entityManager.TryGetComponent(grid, out MapGridComponent? mapGrid))
                //    continue;

                Vector2i wallPosition = _mapSystem.TileIndicesFor(grid, gridComponent, v.xform.Coordinates);
                if ((wallPosition.X + wallPosition.Y + _scanPhase) % 2 != 0)
                    continue;

                float diff = NearbyAtmoHeat(uid, v.temp, wallPosition, v.xform, null, gridComponent, _mapSystem, _atmosphere);

                if (diff > 100)
                {
                    _scanAdded++;
                    //var neighbors = ComputeNeighbors(uid, wallPosition, _entityManager, _mapSystem);
                    _activeWalls.TryAdd(uid, (_timing + TimeSpan.FromSeconds(4 + (_scanPhase * 2 - 1)),v.temp.Temperature, v.xform, v.temp, v.ttc));
                }
            }
            foreach (var tod in toDelete)
            {
                RemoveTrackedEntity(tod.Item1, _mapSystem);
                parentMap.parentSys.TransferEntity(tod.Item1, tod.Item2);
            }
            _scanCursor = end;
            if (_scanCursor >= _scanSnapshot.Length)
            {
                _scanSnapshot = null;
                _scanPhase = _scanPhase == 1 ? 0 : 1;
                return true;
            }
            return false;
        }
        else
        {
            return true;
        }
    }
    public void UpdateSolver(int phase, float minGlowTemp, float maxGlowTemp, IEntityManager _entityManager, TimeSpan _timing, TimeSpan prevUpdate, SharedMapSystem _mapSystem, SharedAppearanceSystem _appearance, TemperatureSystem _temperature, AtmosphereSystem _atmosphere, ref EntityUid? currentProcessingWall)
    {
        var frameTime = (float)(_timing - prevUpdate).TotalSeconds;

        foreach (var e in _activeWalls)
        {
            currentProcessingWall = null;
            EntityUid uid = e.Key;
            TransformComponent xform = e.Value.xform;
            TemperatureComponent temp = e.Value.temp;
            TemperatureTransfererComponent ttc = e.Value.ttc;

            if (_deleteNextFrame.Contains(uid) || !uid.IsValid() || !_entityManager.EntityExists(uid))
                continue;

            if (xform.GridUid != grid || xform.MapID != parentMap.mapid ||
                xform.MapUid == null || !xform.Anchored)
                continue;

            // Missing entries should be rare (e.g. unusual component lifecycle order).
            // Recreate once here rather than falling back to spatial queries in the hot loop.
            if (!_wallRuntimeByUid.TryGetValue(uid, out var runtime) || !runtime.IsRegistered)
            {
                AddWallRuntime(uid, xform, temp, ttc, _mapSystem);
                if (!_wallRuntimeByUid.TryGetValue(uid, out runtime) || !runtime.IsRegistered)
                    continue;
            }

            // Position and checkerboard phase are cached when the wall enters the grid.
            if (runtime.Phase != phase)
                continue;

            currentProcessingWall = uid;

            bool skipAtmo = TransferEntityHeat(runtime, frameTime, _timing);
            if (!skipAtmo)
                TransferAtmoHeat(uid, temp, runtime.Position, grid, xform.MapUid.Value, ttc, xform, null, gridComponent, frameTime, _mapSystem, _entityManager, _temperature, _atmosphere, _timing);

            var glowMin = minGlowTemp * ttc.glowtempmult;
            var glowMax = maxGlowTemp * ttc.glowtempmult;
            var denominator = glowMax - glowMin;
            var ratio = denominator == 0f
                ? 0f
                : Math.Clamp((temp.Temperature - 273f - glowMin) / denominator, 0f, 1f);
            ratio = MathF.Round(ratio, 3);

            if (ratio != runtime.LastGlowRatio)
            {
                runtime.LastGlowRatio = ratio;
                _appearance.SetData(uid, WallThermalVisuals.HeatRatio, ratio);
            }
            _appearance.SetData(uid, WallThermalVisuals.Layer, ttc.underground);
        }

        currentProcessingWall = null;

        foreach (var a in _deleteNextFrame)
        {
            _addNextFrame.Remove(a);
            _activeWalls.Remove(a);
        }

        foreach (var a in _addNextFrame)
            _activeWalls.TryAdd(a.Key, a.Value);

        _deleteNextFrame.Clear();
        _addNextFrame.Clear();
    }

    /*
    public WallNeighbors ComputeNeighbors(EntityUid self, Vector2i wallPos, IEntityManager _entityManager, SharedMapSystem _mapSystem)
    {
        var n = new WallNeighbors();
        for (var i = 0; i < 4; i++)
        {
            var dir = (AtmosDirection)(1 << i);
            var neighborPos = wallPos.Offset(dir);
            var ae = _mapSystem.GetAnchoredEntities((grid, gridComponent), neighborPos);
            foreach (var anch in ae)
            {
                if (anch == self) continue;
                if (!_entityManager.TryGetComponent<TemperatureTransfererComponent>(anch, out _)) continue;
                n.Set(anch);
            }
        }
        return n;
    }*/


    public bool TransferEntityHeat(WallRuntime wall, float frameTime, TimeSpan timing)
    {
        var temp = wall.Temp;

        if (!float.IsFinite(frameTime) || frameTime <= 0f)
            return wall.AnchoredNeighborCount >= 5;

        for (var i = 0; i < wall.Neighbors.Count; i++)
        {
            var connection = wall.Neighbors[i];
            var neighbor = connection.Wall;

            if (!neighbor.IsRegistered ||
                !neighbor.Xform.Anchored ||
                neighbor.Xform.GridUid != grid ||
                neighbor.Xform.MapID != parentMap.mapid)
                continue;

            var anch = neighbor.Uid;
            var atemp = neighbor.Temp;
            var attc = neighbor.TTC;

            var diff = temp.Temperature - atemp.Temperature;

            if (!float.IsFinite(diff) || MathF.Abs(diff) < 0.01f)
                continue;

            // Актуальная теплоёмкость обоих объектов.
            var capA = temp.HeatCapacity;
            var capB = atemp.HeatCapacity;

            if (!float.IsFinite(capA) ||
                !float.IsFinite(capB) ||
                capA <= 0f ||
                capB <= 0f)
                continue;

            var conductivity = connection.EffectiveConductivity;

            if (!float.IsFinite(conductivity) || conductivity <= 0f)
                continue;

            // Устойчивая формула эквивалентной теплоёмкости.
            var minCap = MathF.Min(capA, capB);
            var maxCap = MathF.Max(capA, capB);

            var equivalentCapacity = minCap / (1f + minCap / maxCap);

            // Максимальная энергия, необходимая для достижения
            // температурного равновесия этой пары объектов.
            var maxEnergy = Math.Abs((double) diff) * equivalentCapacity;

            // Запрашиваемая энергия теплообмена.
            var requestedEnergy =
                (double) diff * conductivity * frameTime * 2000d;

            if (double.IsNaN(requestedEnergy) ||
                double.IsNaN(maxEnergy) ||
                maxEnergy <= 0d)
                continue;

            // Не позволяем объектам перескочить через равновесие.
            var energy = (float) Math.Clamp(
                requestedEnergy,
                -maxEnergy,
                maxEnergy);

            if (!float.IsFinite(energy) || energy == 0f)
                continue;

            HeatContainerHelpers.AddHeat(ref temp, -energy);
            HeatContainerHelpers.AddHeat(ref atemp, energy);

            if (!_activeWalls.ContainsKey(anch))
            {
                _addNextFrame.TryAdd(
                    anch,
                    (timing + fiveSec, atemp.Temperature, neighbor.Xform, atemp, attc));
            }
        }

        return wall.AnchoredNeighborCount >= 5;
    }
    public void TransferAtmoHeat(EntityUid uid, TemperatureComponent temp, Vector2i wallPosition, EntityUid grid, EntityUid mapid, TemperatureTransfererComponent ttc, TransformComponent xform, TransformComponent? gridXform, MapGridComponent mapGrid, float frameTime, SharedMapSystem _mapSystem, IEntityManager _entityManager, TemperatureSystem _temperature, AtmosphereSystem _atmosphere, TimeSpan _timing)
    {
        //if (!_entityManager.TryGetComponent(grid, out GridAtmosphereComponent? gridAtmos))
        //    return 0;
        //float differ = 0;
        for (var i = 0; i < (ttc.underground ? 1 : 4); i++)
        {
            var dir = (AtmosDirection)(1 << i);
            Vector2i neighborAtmoPosition = ttc.underground ? wallPosition : wallPosition.Offset(dir);
            _mapSystem.TryGetTile(mapGrid, neighborAtmoPosition, out Tile tile);
            bool considerSpace = false;
            considerSpace = tile.IsEmpty;
            GasMixture? at = null;
            if (!considerSpace)
            {
                at = _atmosphere.GetTileMixture(grid, mapid, neighborAtmoPosition, excite: false);
                considerSpace = at == null || at.TotalMoles < 0.5f;
            }
            if (!considerSpace){
                if (at == null || at.Immutable || at.TotalMoles < 5)
                    continue;

                var diff = temp.Temperature - at.Temperature;//MathF.Pow(MathF.Abs(temp.Temperature - at.Temperature),0.9f) * ((temp.Temperature - at.Temperature)>=0?1:-1);
                if (MathF.Abs(diff) < 0.01f)
                    continue;

                //differ += MathF.Abs(diff);

                var wallCap = temp.HeatCapacity;
                float molarHeat = 1;
                molarHeat += at.GetMoles(Gas.Oxygen) * 29;
                molarHeat += at.GetMoles(Gas.Nitrogen) * 29;
                molarHeat += at.GetMoles(Gas.CarbonDioxide) * 37;
                molarHeat += at.GetMoles(Gas.Plasma) * 200;
                molarHeat += at.GetMoles(Gas.Tritium) * 10;
                molarHeat += at.GetMoles(Gas.WaterVapor) * 40;
                molarHeat += at.GetMoles(Gas.Ammonia) * 20;
                molarHeat += at.GetMoles(Gas.NitrousOxide) * 40;
                molarHeat += at.GetMoles(Gas.Frezon) * 600;
                if (wallCap <= 0f || molarHeat <= 0f)
                    continue;

                var maxEnergy = diff * (wallCap * molarHeat) / (wallCap + molarHeat);

                var energy = Math.Clamp(diff * temp.ThermalConductivity * ttc.ThermalConductivity * ttc.Infraredligtmult * frameTime * 10 * 5, -MathF.Abs(maxEnergy), MathF.Abs(maxEnergy));

                HeatContainerHelpers.AddHeat(ref temp, -energy);
                //_temperature.ChangeHeat((uid,temp), -energy, ignoreHeatResistance: true);

                at.Temperature += energy / molarHeat;

                if (MathF.Abs(energy / molarHeat) > 5)
                    _atmosphere.GetTileMixture(grid, xform.MapUid, neighborAtmoPosition, excite: true);
            }
            else
            {
                if (temp.Temperature <= 300)
                    continue;
                float t = temp.Temperature;
                float t4 = MathF.Min(t * t * t, 30000000000);
                float radiatedPower = 0.000001f * t4 * temp.ThermalConductivity * ttc.ThermalConductivity * ttc.Infraredligtmult * 10f;
                float heatLoss = -radiatedPower * frameTime;
                HeatContainerHelpers.AddHeat(ref temp, heatLoss);
                //float transferTemp = -temp.Temperature * 0.01f * temp.ThermalConductivity * ttc.ThermalConductivity * frameTime;
                //HeatContainerHelpers.AddHeat(ref temp, transferTemp);
                //_temperature.ChangeHeat((uid,temp), transferTemp, ignoreHeatResistance: true);
            }
        }
        //return differ;
    }
    public float NearbyAtmoHeat(EntityUid uid, TemperatureComponent temp, Vector2i wallPosition, TransformComponent xform, TransformComponent? gridXform, MapGridComponent mapGrid, SharedMapSystem _mapSystem, AtmosphereSystem _atmosphere)
    {
        float res = 0;

        for (var i = 0; i < 4; i++)
        {
            var dir = (AtmosDirection)(1 << i);
            Vector2i neighborAtmoPosition = wallPosition.Offset(dir);
            if (!_mapSystem.TryGetTile(mapGrid, neighborAtmoPosition, out Tile tile) || tile.IsEmpty == true) continue;//{ res += temp.Temperature; continue; }
            GasMixture? at = _atmosphere.GetTileMixture(grid, xform.MapUid, neighborAtmoPosition, excite: false);
            if (at == null || at.Immutable || at.TotalMoles < 5)
                continue;

            res += MathF.Abs(temp.Temperature - at.Temperature);
        }
        return res;
    }
}



public sealed partial class TemperatureForStaticObjectsSystem : SharedTemperatureForStaticObjectsSystem
{
    private ISawmill _sawmill = default!;
    [Dependency] private ILogManager _logManager = default!;
    [Dependency] private TemperatureSystem _temperature = default!;
    [Dependency] private IEntityManager _entityManager = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private AtmosphereSystem _atmosphere = default!;
    [Dependency] private SharedMapSystem _mapSystem = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;

    public Dictionary<MapId, MapTemperatureContainer> maps = new();

    public TimeSpan prevUpdate;
    public float updateEvery = 1;
    public TimeSpan nextUpdate;
    public TimeSpan nextAtmoCheck;
    public float atmoCheckEvery = 2;
    private int phase = 0;
    public int updatePhase = 0;
    private System.Diagnostics.Stopwatch stpwtch = new System.Diagnostics.Stopwatch();
    private System.Diagnostics.Stopwatch chunkstpwtch = new System.Diagnostics.Stopwatch();
    private float cspwtch = 0;
    private System.Diagnostics.Stopwatch debugStopwatch = new System.Diagnostics.Stopwatch();
    private EntityUid? currentProcessingWall = null;
    public bool debug = false;

    // Parent changes are uncommon; use them to trigger an immediate ownership
    // reconciliation, with a slow periodic audit as a safety net.
    private bool _mapsDirty = true;
    private bool _updatingMaps = false;
    private TimeSpan _nextOwnershipAudit;
    private static readonly TimeSpan OwnershipAuditInterval = TimeSpan.FromSeconds(10);


    private const float minGlowTemp = 600f;
    private const float maxGlowTemp = 10000f;
    private const int WallsPerTick = 300;
    private bool chunksUpdated = false;


    public override void Initialize()
    {
        base.Initialize();
        _sawmill = _logManager.GetSawmill("oh.temperature_through_walls");
        _sawmill.Info("Работает");
        SubscribeLocalEvent<TemperatureComponent, TemperatureChangedEvent>(OnTemperatureChanged);
        SubscribeLocalEvent<TemperatureComponent, ComponentShutdown>(OnTempShutdown);
        SubscribeLocalEvent<TemperatureTransfererComponent, ComponentStartup>(OnTTCStartup);
        SubscribeLocalEvent<TemperatureTransfererComponent, ComponentRemove>(OnTTCShutdown);
        SubscribeLocalEvent<TransformComponent, AnchorStateChangedEvent>(OnAnchorChanged);
        SubscribeLocalEvent<TransformComponent, ComponentShutdown>(OnTransformShutdown);
        SubscribeLocalEvent<EntParentChangedMessage>(OnParentChanged);

        prevUpdate = _timing.CurTime;
        _nextOwnershipAudit = _timing.CurTime + OwnershipAuditInterval;
        nextUpdate = _timing.CurTime+TimeSpan.FromSeconds(1);
        nextAtmoCheck = _timing.CurTime+TimeSpan.FromSeconds(1.5);
    }





    private void OnParentChanged(ref EntParentChangedMessage args)
    {
        // A grid changing parent changes its MapID; a thermal wall changing parent
        // may have moved to another grid. Ignore unrelated parent changes.
        if (!chunksUpdated && (_entityManager.TryGetComponent(args.Entity, out MapGridComponent? mapGrid) ||
            _entityManager.TryGetComponent(args.Entity, out TemperatureTransfererComponent? transferer)))
        {
            _mapsDirty = true;
        }
    }

    private void OnAnchorChanged(EntityUid uid, TransformComponent xform, ref AnchorStateChangedEvent args)
    {
        // Remove the previous cached wall from whichever grid owned it. This also
        // refreshes the four surrounding walls after the entity is unanchored/moved.
        foreach (var map in maps.Values)
        {
            foreach (var gtc in map.gridsOnMap.Values)
            {
                if (gtc.RemoveTrackedEntity(uid, _mapSystem))
                    gtc._deleteNextFrame.Add(uid);
            }
        }

        if (xform.GridUid == null)
            return;

        var currentGrid = GetGrid(xform.MapID, xform.GridUid.Value);
        if (currentGrid == null)
            return;

        var position = _mapSystem.TileIndicesFor(xform.GridUid.Value, currentGrid.gridComponent, xform.Coordinates);
        currentGrid.RefreshAdjacentWalls(position, _mapSystem);

        if (!args.Anchored)
            return;

        if (!_entityManager.TryGetComponent(uid, out TemperatureTransfererComponent? ttc) ||
            !_entityManager.TryGetComponent(uid, out TemperatureComponent? temp))
            return;

        currentGrid._allTTC[uid] = (xform, temp, ttc);
        currentGrid.AddWallRuntimeForEntity(uid, xform, temp, ttc, _mapSystem);
    }
    // Ordinary anchored entities also affect AnchoredNeighborCount. They do not
    // have TemperatureComponent/TemperatureTransfererComponent, so their removal
    // must independently refresh neighbouring thermal walls.
    private void OnTransformShutdown(EntityUid uid, TransformComponent xform, ref ComponentShutdown args)
    {
        if (!xform.Anchored || xform.GridUid == null)
            return;

        if (!maps.TryGetValue(xform.MapID, out var map) ||
            !map.gridsOnMap.TryGetValue(xform.GridUid.Value, out var grid))
            return;

        var position = _mapSystem.TileIndicesFor(xform.GridUid.Value, grid.gridComponent, xform.Coordinates);
        grid.RefreshAdjacentWalls(position, _mapSystem);
    }

    private void OnTTCStartup(EntityUid uid, TemperatureTransfererComponent comp, ComponentStartup args)
    {
        if (!_entityManager.TryGetComponent(uid, out TemperatureComponent? temp))
            return;
        if (!_entityManager.TryGetComponent(uid, out TransformComponent? xform))
            return;
        if (xform.GridUid == null)
            return;

        var grid = GetGrid(xform.MapID, xform.GridUid.Value);
        if (grid == null)
            return;

        grid._allTTC[uid] = (xform, temp, comp);
        if (xform.Anchored)
            grid.AddWallRuntimeForEntity(uid, xform, temp, comp, _mapSystem);
    }

    private void OnTTCShutdown(EntityUid uid, TemperatureTransfererComponent comp, ComponentRemove args)
    {
        foreach (var map in maps.Values)
        {
            foreach (var gtc in map.gridsOnMap.Values)
            {
                if (gtc.RemoveTrackedEntity(uid, _mapSystem))
                    gtc._deleteNextFrame.Add(uid);
            }
        }
    }

    private void OnTemperatureChanged(EntityUid uid, TemperatureComponent comp, ref TemperatureChangedEvent args)
    {
        if(currentProcessingWall != null && uid == currentProcessingWall) return;
        if(args.TemperatureDelta >= 0.5f)
        {
            if (!_entityManager.TryGetComponent(uid, out TemperatureTransfererComponent? ttc) || !_entityManager.TryGetComponent(uid, out TransformComponent? xform))
                return;

            if (xform.GridUid == null)
                return;

            var grid = GetGrid(xform.MapID,xform.GridUid.Value);
            if (grid == null)
                return;

            if(!grid._activeWalls.ContainsKey(uid) && xform.Anchored) grid._addNextFrame.TryAdd(uid, (_timing.CurTime + TimeSpan.FromSeconds(5),comp.Temperature,xform,comp,ttc));
            //_entityManager.AddComponent(uid, new TemperatureThoughWallsUpdaterComponent(_timing.CurTime + TimeSpan.FromSeconds(5), comp.Temperature));

        }
    }
    private void OnTempShutdown(EntityUid uid, TemperatureComponent comp, ref ComponentShutdown args)
    {
        foreach (var map in maps.Values)
        {
            foreach (var gtc in map.gridsOnMap.Values)
            {
                if (gtc.RemoveTrackedEntity(uid, _mapSystem))
                    gtc._deleteNextFrame.Add(uid);
            }
        }
    }




    public GridTemperatureContainer? GetGrid(MapId map, EntityUid grid)
    {
        // A parent-change event can arrive between regular system updates. Do not
        // return a container that is still registered under the grid's old map.
        if (!_updatingMaps && (_mapsDirty || _nextOwnershipAudit <= _timing.CurTime || !maps.ContainsKey(map)))
            UpdateMaps();

        if (!maps.TryGetValue(map, out MapTemperatureContainer? mapContainer))
            return null;

        if (!mapContainer.gridsOnMap.TryGetValue(grid, out GridTemperatureContainer? gridContainer))
            UpdateMapGrids(map, mapContainer, _mapsDirty || _nextOwnershipAudit <= _timing.CurTime);

        return mapContainer.gridsOnMap.TryGetValue(grid, out gridContainer) ? gridContainer : null;
    }

    // Reuse a grid's existing container when its MapID changes. Rebuilding the
    // container from scratch loses active-wall timers and the in-progress scan,
    // which can make a hot ship stop transferring heat after Bluespace travel.
    private bool TryAdoptGridContainer(EntityUid gridUid, MapTemperatureContainer destination)
    {
        foreach (var possibleOwner in maps.Values)
        {
            if (ReferenceEquals(possibleOwner, destination))
                continue;

            if (!possibleOwner.gridsOnMap.TryGetValue(gridUid, out var existingContainer))
                continue;

            possibleOwner.gridsOnMap.Remove(gridUid);
            existingContainer.parentMap = destination;
            destination.gridsOnMap[gridUid] = existingContainer;
            return true;
        }

        return false;
    }

    public void UpdateMapGrids(MapId map, MapTemperatureContainer mapcont, bool reconcileTrackedWalls = false)
    {
        var allGrids = _mapSystem.GetAllGrids(map).ToHashSet();

        // If this map has just received a grid, adopt its previous container
        // from the old map instead of creating an empty replacement.
        foreach (var gridUid in allGrids)
        {
            if (mapcont.gridsOnMap.ContainsKey(gridUid))
                continue;

            if (!TryAdoptGridContainer(gridUid, mapcont))
                mapcont.gridsOnMap.Add(gridUid, new GridTemperatureContainer(gridUid, mapcont, _entityManager, _mapSystem));
        }

        var removeGrids = new List<EntityUid>();
        foreach (var existingGridUid in mapcont.gridsOnMap.Keys)
        {
            if (!_entityManager.TryGetComponent(existingGridUid, out MapGridComponent? mgc)){
                removeGrids.Add(existingGridUid);
                continue;
            }
            if (!allGrids.Contains((existingGridUid, mgc)))
                removeGrids.Add(existingGridUid);
        }

        foreach (var staleGridUid in removeGrids)
        {
            var existingContainer = mapcont.gridsOnMap[staleGridUid];

            // The grid may still exist and simply have a different MapID. Move
            // the whole container (including active walls and cached neighbors)
            // to its new owner before removing the old registration.
            if (_entityManager.EntityExists(staleGridUid) &&
                _entityManager.TryGetComponent(staleGridUid, out TransformComponent? gridTransform) &&
                gridTransform.MapID != map &&
                maps.TryGetValue(gridTransform.MapID, out var destinationMap) &&
                !ReferenceEquals(destinationMap, mapcont))
            {
                existingContainer.parentMap = destinationMap;
                destinationMap.gridsOnMap[staleGridUid] = existingContainer;
            }

            mapcont.gridsOnMap.Remove(staleGridUid);
        }

        if (reconcileTrackedWalls)
        {
            foreach (var gridContainer in mapcont.gridsOnMap.Values)
                gridContainer.ReconcileTrackedEntities(_entityManager, _mapSystem);
        }
    }

    public void UpdateMaps()
    {
        if (_updatingMaps)
            return;

        _updatingMaps = true;
        try
        {
            var reconcileTrackedWalls = _mapsDirty || _nextOwnershipAudit <= _timing.CurTime;
            var allmaps = _mapSystem.GetAllMapIds();
            List<MapId> removeDeletedMaps = new List<MapId>();
            foreach (var map in allmaps)
            {
                if (!maps.ContainsKey(map))
                    maps.TryAdd(map, new MapTemperatureContainer(map, _mapSystem, _entityManager, this));
            }

            foreach (var map in maps)
            {
                if (!_mapSystem.MapExists(map.Key))
                    removeDeletedMaps.Add(map.Key);
            }

            foreach (var toDel in removeDeletedMaps)
                maps.Remove(toDel);

            foreach (var map in maps)
                UpdateMapGrids(map.Key, map.Value, reconcileTrackedWalls);

            _mapsDirty = false;
            if (reconcileTrackedWalls)
                _nextOwnershipAudit = _timing.CurTime + OwnershipAuditInterval;
        }
        finally
        {
            _updatingMaps = false;
        }
    }


    public void TransferEntity(EntityUid uid, (TransformComponent xform, TemperatureComponent temp, TemperatureTransfererComponent ttc) data)
    {
        if (!_entityManager.TryGetComponent(uid, out TransformComponent? xform) || xform.GridUid == null)
            return;

        var grid = GetGrid(xform.MapID, xform.GridUid.Value);
        if (grid == null)
            return; //throw new Exception("я не понял что произошло, но там почему-то не добавился контейнер для грида/карты");

        grid._allTTC[uid] = (xform, data.temp, data.ttc);
        if (xform.Anchored && !grid.HasWallRuntime(uid))
            grid.AddWallRuntimeForEntity(uid, xform, data.temp, data.ttc, _mapSystem);
    }



    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        //debugStopwatch.Restart();
        if (nextAtmoCheck < _timing.CurTime || nextUpdate < _timing.CurTime || _mapsDirty)
        {
            stpwtch.Restart();
            UpdateMaps();
            _sawmill.Debug("                   PreUpdate: "+stpwtch.Elapsed.TotalMilliseconds);
            stpwtch.Stop();
        }

        if (nextAtmoCheck < _timing.CurTime)
        {
            float timeUsedAtmo = UpdateTimers();
            _sawmill.Debug("AtmoCheck: " + timeUsedAtmo + " milliseconds");
        }

        if (!chunksUpdated)
        {
            float timeUsedChunk = UpdateChunks();
            if (timeUsedChunk != 0)
            {
                _sawmill.Debug("ChunksUpdate Done:" + timeUsedChunk + " milliseconds");
                cspwtch = 0;
            }
        }

        if (nextUpdate < _timing.CurTime)
        {

            float timeUsedSolver = UpdateSolver();


            int wallsAmount = 0;
            int allWallsAmount = 0;
            foreach (var map in maps)
            {
                foreach (var grid in map.Value.gridsOnMap)
                {
                    wallsAmount += grid.Value._activeWalls.Count;
                    allWallsAmount += grid.Value._allTTC.Count;
                }
            }
            _sawmill.Debug("UpdateTime: " +" "+wallsAmount+" "+allWallsAmount+" "+ timeUsedSolver + " milliseconds");
        }
        //_sawmill.Debug("  Update: " + debugStopwatch.Elapsed.TotalMilliseconds + " milliseconds");
    }




    public float UpdateTimers()
    {
        nextAtmoCheck = _timing.CurTime + TimeSpan.FromSeconds(atmoCheckEvery);
        stpwtch.Restart();


        foreach (var map in maps)
        {
            foreach (var grid in map.Value.gridsOnMap)
            {
                grid.Value.UpdateTimers(phase, _entityManager, _timing.CurTime, _mapSystem, _atmosphere);
            }
        }


        phase = phase == 1 ? 0 : 1;
        chunksUpdated = false;
        stpwtch.Stop();
        return (float)stpwtch.Elapsed.TotalMilliseconds;
    }
    public float UpdateChunks()
    {
        chunkstpwtch.Restart();  //    false    true

        bool allDone = true;


        foreach (var map in maps)
        {
            foreach (var grid in map.Value.gridsOnMap)
            {
                bool done = grid.Value.UpdateChunks(Math.Max(WallsPerTick, grid.Value._allTTC.Count / 30), _entityManager, _timing.CurTime, _mapSystem, _atmosphere);
                if (!done) allDone = false;
            }
        }


        cspwtch += (float)chunkstpwtch.Elapsed.TotalMilliseconds;
        if (allDone)
        {
            chunkstpwtch.Stop();
            chunksUpdated = true;
            return cspwtch;
        }
        return 0;
    }
    public float UpdateSolver()
    {
        debug = true;
        nextUpdate = _timing.CurTime + TimeSpan.FromSeconds(updateEvery);
        stpwtch.Restart();


        foreach (var map in maps)
        {
            foreach (var grid in map.Value.gridsOnMap)
            {
                grid.Value.UpdateSolver(updatePhase, minGlowTemp, maxGlowTemp, _entityManager, _timing.CurTime, prevUpdate, _mapSystem, _appearance, _temperature, _atmosphere, ref currentProcessingWall);
            }
        }


        updatePhase = updatePhase == 1 ? 0 : 1;
        stpwtch.Stop();
        //_sawmill.Debug("UpdateTime: " + " in " + stpwtch.Elapsed.TotalMilliseconds + " milliseconds");
        prevUpdate = _timing.CurTime;
        return (float)stpwtch.Elapsed.TotalMilliseconds;
    }
}
