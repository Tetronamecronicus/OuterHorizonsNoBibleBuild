/*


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
            gridsOnMap.TryAdd(grid, new GridTemperatureContainer(grid, this, _entityManager));
        }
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
    //private Dictionary<Vector2i, List<EntityUid>> _wallByTile = new();



    public MapGridComponent gridComponent;


    private EntityUid[]? _scanSnapshot;
    private int _scanCursor;
    private int _scanPhase;
    private int _scanAdded;

    private TimeSpan fiveSec = TimeSpan.FromSeconds(5);

    public GridTemperatureContainer(EntityUid grid, MapTemperatureContainer parentMap, IEntityManager _entityManager)
    {
        this.grid = grid;
        this.parentMap = parentMap;
        if (!_entityManager.TryGetComponent(grid, out MapGridComponent? gridc))
            throw new Exception("ну нету блять почему-то у грида компонента грида");
        gridComponent = gridc;
        var q = _entityManager.EntityQueryEnumerator<TemperatureTransfererComponent, TemperatureComponent, TransformComponent>();
        while (q.MoveNext(out var uid, out var ttc, out var temp, out var xform))
        {
            if (xform.GridUid != grid) continue;
            if (xform.Anchored == false) continue;
            _allTTC.TryAdd(uid, (xform, temp, ttc));
        }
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
            if (_deleteNextFrame.Contains(uid) || !uid.IsValid() || !_entityManager.EntityExists(uid) || xform.Anchored == false || ttc == null) continue;

            if (deleteAt < _timing)
            {
                float diff = MathF.Abs(temp.Temperature - lastTemp);
                if (diff > 5f)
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
                if (_activeWalls.ContainsKey(uid) || _addNextFrame.ContainsKey(uid)) continue;
                if (v.xform.Anchored == false) continue;
                if (v.xform.GridUid != grid || v.xform.MapID != parentMap.mapid)
                {
                    toDelete.Add((uid, v));
                    continue;
                }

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
                _activeWalls.Remove(tod.Item1);
                _deleteNextFrame.Remove(tod.Item1);
                _addNextFrame.Remove(tod.Item1);
                _allTTC.Remove(tod.Item1);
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

        foreach (var e in _activeWalls)
        {
            currentProcessingWall = null;
            EntityUid uid = e.Key;
            TimeSpan deleteAt = e.Value.deleteAt;
            float lastTemp = e.Value.lastTemp;
            TransformComponent xform = e.Value.xform;
            TemperatureComponent temp = e.Value.temp;
            TemperatureTransfererComponent ttc = e.Value.ttc;
            //WallNeighbors? wn = e.Value.neighbors;
            if (_deleteNextFrame.Contains(uid) || !uid.IsValid() || !_entityManager.EntityExists(uid)) continue;

            if (xform.GridUid != grid || xform.MapUid == null)
                continue;
            Vector2i wallPosition = _mapSystem.TileIndicesFor(grid, gridComponent, xform.Coordinates);
            if ((wallPosition.X + wallPosition.Y + phase) % 2 != 0)
                continue;
            currentProcessingWall = uid;

            bool skipAtmo = TransferEntityHeat(uid, temp, wallPosition, grid, ttc, xform, null, gridComponent, (float)(_timing - prevUpdate).TotalSeconds, _mapSystem, _entityManager, _temperature, _timing);
            if (!skipAtmo) TransferAtmoHeat(uid, temp, wallPosition, grid, xform.MapUid.Value, ttc, xform, null, gridComponent, (float)(_timing - prevUpdate).TotalSeconds, _mapSystem, _entityManager, _temperature, _atmosphere, _timing);

            var ratio = Math.Clamp((temp.Temperature - minGlowTemp * ttc.glowtempmult) / (maxGlowTemp * ttc.glowtempmult - minGlowTemp * ttc.glowtempmult), 0f, 1f);
            ratio = MathF.Round(ratio,3);
            _appearance.SetData(uid, WallThermalVisuals.HeatRatio, ratio);
        }
        currentProcessingWall = null;

        foreach (var a in _deleteNextFrame)
        {
            _addNextFrame.Remove(a);
            _activeWalls.Remove(a);
        }
        foreach (var a in _addNextFrame)
        {
            _activeWalls.TryAdd(a.Key, a.Value);
        }
        _deleteNextFrame.Clear();
        _addNextFrame.Clear();
    }


    public bool TransferEntityHeat(EntityUid uid, TemperatureComponent temp, Vector2i wallPosition, EntityUid grid, TemperatureTransfererComponent ttc, TransformComponent xform, TransformComponent? gridXform, MapGridComponent mapGrid, float frameTime, SharedMapSystem _mapSystem, IEntityManager _entityManager, TemperatureSystem _temperature, TimeSpan _timing)
    {
        //if (wn == null) return;
        //float differ = 0;
        int anchored = 0;
        for (var i = 0; i < 4; i++)
        {
            var dir = (AtmosDirection)(1 << i);
            Vector2i neighborWallPosition = wallPosition.Offset(dir);
            //if (!_mapSystem.TryGetTile(mapGrid, neighborWallPosition, out Tile tile) || tile.IsEmpty) continue;
            //if (!_wallByTile.TryGetValue(neighborWallPosition, out List<EntityUid>? ae)) continue;
            var ae = _mapSystem.GetAnchoredEntities((grid, mapGrid), neighborWallPosition);

            foreach (EntityUid anch in ae)
            {
                anchored += 1;
                if(!_entityManager.TryGetComponent(anch, out TemperatureComponent? atemp))
                    continue;
                if(!_entityManager.TryGetComponent(anch, out TemperatureTransfererComponent? attc))
                    continue;






                var diff = temp.Temperature - atemp.Temperature;
                if (MathF.Abs(diff) < 0.01f)
                    continue;

                //differ += MathF.Abs(diff);

                var capA = temp.HeatCapacity;
                var capB = atemp.HeatCapacity;
                if (capA <= 0f || capB <= 0f)
                    continue;

                float tagmultTo = 1;
                float tagmultFrom = 1;
                foreach (string tag in ttc.tags)
                {
                    if (attc.tagsmults.TryGetValue(tag, out float val))
                    {
                        tagmultFrom *= val;
                    }
                }
                foreach (string tag in attc.tags)
                {
                    if (ttc.tagsmults.TryGetValue(tag, out float val))
                    {
                        tagmultTo *= val;
                    }
                }
                var condA = temp.ThermalConductivity * 10 * ttc.ThermalConductivity * tagmultFrom;
                var condB = atemp.ThermalConductivity * 10 * attc.ThermalConductivity * tagmultTo;
                var effectiveCond = (2f * condA * condB) / (condA + condB);

                var maxEnergy = diff * (capA * capB) / (capA + capB);

                var energy = Math.Clamp(diff * effectiveCond * frameTime * 1000 * 2, -MathF.Abs(maxEnergy), MathF.Abs(maxEnergy));
                HeatContainerHelpers.AddHeat(ref temp, -energy);
                HeatContainerHelpers.AddHeat(ref atemp, energy);
                //if (_allTTC.TryGetValue(anch, out var va))
                if(!_entityManager.TryGetComponent(anch, out TransformComponent? axform))
                    continue;
                if (!_activeWalls.ContainsKey(anch)) _addNextFrame.TryAdd(anch, (_timing + fiveSec, atemp.Temperature, axform, atemp, attc));
                //_temperature.ChangeHeat((uid,temp), -energy, ignoreHeatResistance: true);
                //_temperature.ChangeHeat((anch,atemp), energy, ignoreHeatResistance: true);
            }
        }
        if (anchored >= 4) return true;
        return false;
        //return differ;
    }
    public void TransferAtmoHeat(EntityUid uid, TemperatureComponent temp, Vector2i wallPosition, EntityUid grid, EntityUid mapid, TemperatureTransfererComponent ttc, TransformComponent xform, TransformComponent? gridXform, MapGridComponent mapGrid, float frameTime, SharedMapSystem _mapSystem, IEntityManager _entityManager, TemperatureSystem _temperature, AtmosphereSystem _atmosphere, TimeSpan _timing)
    {
        //if (!_entityManager.TryGetComponent(grid, out GridAtmosphereComponent? gridAtmos))
        //    return 0;
        //float differ = 0;
        for (var i = 0; i < 4; i++)
        {
            var dir = (AtmosDirection)(1 << i);
            Vector2i neighborAtmoPosition = wallPosition.Offset(dir);
            if (!_mapSystem.TryGetTile(mapGrid,neighborAtmoPosition, out Tile tile)) continue;
            if (!tile.IsEmpty){


                GasMixture? at = _atmosphere.GetTileMixture(grid, mapid, neighborAtmoPosition, excite: false);
                if (at == null || at.Immutable || at.TotalMoles < 5)
                    continue;

                var diff = temp.Temperature - at.Temperature;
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

                var energy = Math.Clamp(diff * temp.ThermalConductivity * ttc.ThermalConductivity * frameTime * 10 * 2, -MathF.Abs(maxEnergy), MathF.Abs(maxEnergy));

                HeatContainerHelpers.AddHeat(ref temp, -energy);
                //_temperature.ChangeHeat((uid,temp), -energy, ignoreHeatResistance: true);

                at.Temperature += energy / molarHeat;

                if (MathF.Abs(energy / molarHeat) > 15)
                    _atmosphere.GetTileMixture(grid, xform.MapUid, neighborAtmoPosition, excite: true);
            }
            else
            {
                float transferTemp = -temp.Temperature * 0.01f * temp.ThermalConductivity * ttc.ThermalConductivity * frameTime;
                HeatContainerHelpers.AddHeat(ref temp, transferTemp);
                //_temperature.ChangeHeat((uid,temp), transferTemp, ignoreHeatResistance: true);
            }
        }
        //return differ;
    }
    public float NearbyAtmoHeat(EntityUid uid, TemperatureComponent temp, Vector2i wallPosition, TransformComponent xform, TransformComponent? gridXform, MapGridComponent mapGrid, SharedMapSystem _mapSystem, AtmosphereSystem _atmosphere)
    {
        if (xform.GridUid == null) return 0;
        //Vector2i wallPosition = _mapSystem.TileIndicesFor(xform.GridUid.Value, mapGrid, xform.Coordinates);
        float res = 0;

        for (var i = 0; i < 4; i++)
        {
            var dir = (AtmosDirection)(1 << i);
            Vector2i neighborAtmoPosition = wallPosition.Offset(dir);
            if (!_mapSystem.TryGetTile(mapGrid, neighborAtmoPosition, out Tile tile) || tile.IsEmpty == true) continue;
            GasMixture? at = _atmosphere.GetTileMixture(xform.GridUid.Value, xform.MapUid, neighborAtmoPosition, excite: false);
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

        prevUpdate = _timing.CurTime;
        nextUpdate = _timing.CurTime+TimeSpan.FromSeconds(1);
        nextAtmoCheck = _timing.CurTime+TimeSpan.FromSeconds(1.5);
    }





    private void OnAnchorChanged(EntityUid uid, TransformComponent xform, ref AnchorStateChangedEvent args)
    {
        if (!_entityManager.TryGetComponent(uid, out TemperatureTransfererComponent? ttc)) return;
        if (!_entityManager.TryGetComponent(uid, out TemperatureComponent? temp)) return;

        foreach (var map in maps)
            foreach (var gtc in map.Value.gridsOnMap.Values)
            {
                gtc._allTTC.Remove(uid);
                gtc._activeWalls.Remove(uid);
                gtc._deleteNextFrame.Add(uid);
            }

        if (args.Anchored && xform.GridUid != null)
        {
            var newGrid = GetGrid(xform.MapID, xform.GridUid.Value);
            newGrid?._allTTC.TryAdd(uid, (xform, temp, ttc));
        }
    }
    private void OnTTCStartup(EntityUid uid, TemperatureTransfererComponent comp, ComponentStartup args)
    {
        if (!_entityManager.TryGetComponent(uid, out TemperatureComponent? temp))
            return;
        if (!_entityManager.TryGetComponent(uid, out TransformComponent? xform))
            return;
        if (xform.GridUid == null)
            return;

        var grid = GetGrid(xform.MapID,xform.GridUid.Value);
        if (grid == null)
            return;

        grid._allTTC.TryAdd(uid, (xform,temp,comp));
        //_allTTC.TryAdd(uid, (xform,temp,comp));
    }
    private void OnTTCShutdown(EntityUid uid, TemperatureTransfererComponent comp, ComponentRemove args)
    {
        if (!_entityManager.TryGetComponent(uid, out TransformComponent? xform))
            return;
        if (xform.GridUid == null)
            return;

        var grid = GetGrid(xform.MapID,xform.GridUid.Value);
        if (grid == null)
            return;

        grid._deleteNextFrame.Add(uid);
        grid._allTTC.Remove(uid);
    }

    private void OnTemperatureChanged(EntityUid uid, TemperatureComponent comp, ref TemperatureChangedEvent args)
    {
        if(currentProcessingWall != null && uid == currentProcessingWall) return;
        if(args.TemperatureDelta >= 5f)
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
        if (!_entityManager.TryGetComponent(uid, out TransformComponent? xform))
            return;
        if (xform.GridUid == null)
            return;

        var grid = GetGrid(xform.MapID,xform.GridUid.Value);
        if (grid == null)
            return;

        grid._deleteNextFrame.Add(uid);
        grid._allTTC.Remove(uid);
    }





    public GridTemperatureContainer? GetGrid(MapId map, EntityUid grid)
    {
        if (!maps.TryGetValue(map, out MapTemperatureContainer? ismpc))
            UpdateMaps();

        if (!maps.TryGetValue(map, out MapTemperatureContainer? mpc))
            return null;

        if (!mpc.gridsOnMap.TryGetValue(grid, out GridTemperatureContainer? isgtc))
            UpdateMapGrids(map,mpc);

        if (!mpc.gridsOnMap.TryGetValue(grid, out GridTemperatureContainer? gtc))
            return null;

        return gtc;
    }
    public void UpdateMapGrids(MapId map, MapTemperatureContainer mapcont)
    {
        var allGrids = _mapSystem.GetAllGrids(map);
        List<EntityUid> removeDeletedGrids = new List<EntityUid>();
        foreach (var grid in allGrids)
        {
            if (!mapcont.gridsOnMap.ContainsKey(grid)) mapcont.gridsOnMap.TryAdd(grid, new GridTemperatureContainer(grid, mapcont, _entityManager));
        }
        foreach (var grid in mapcont.gridsOnMap)
        {
            if (!_entityManager.EntityExists(grid.Key)) removeDeletedGrids.Add(grid.Key);
        }
        foreach (var toDel in removeDeletedGrids)
        {
            mapcont.gridsOnMap.Remove(toDel);
        }
    }
    public void UpdateMaps()
    {
        var allmaps = _mapSystem.GetAllMapIds();
        List<MapId> removeDeletedMaps = new List<MapId>();
        foreach (var map in allmaps)
        {
            if (!maps.ContainsKey(map)) maps.TryAdd(map, new MapTemperatureContainer(map, _mapSystem, _entityManager, this));
        }
        foreach (var map in maps)
        {
            if (!_mapSystem.MapExists(map.Key)) removeDeletedMaps.Add(map.Key);
        }
        foreach (var toDel in removeDeletedMaps)
        {
            maps.Remove(toDel);
        }
        foreach (var map in maps)
        {
            UpdateMapGrids(map.Key, map.Value);
        }
    }


    public void TransferEntity(EntityUid uid, (TransformComponent xform, TemperatureComponent temp, TemperatureTransfererComponent ttc) data)
    {
        if (!_entityManager.TryGetComponent(uid, out TransformComponent? xform) || xform.GridUid == null)
            return;

        var grid = GetGrid(xform.MapID, xform.GridUid.Value);
        if (grid == null)
            return; //throw new Exception("я не понял что произошло, но там почему-то не добавился контейнер для грида/карты");

        grid._allTTC.TryAdd(uid, data);
    }



    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        if (nextAtmoCheck < _timing.CurTime || nextUpdate < _timing.CurTime)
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


*/
