using Content.Shared.Temperature;
using Content.Shared._OuterHorizons.Temperature;
using System.Numerics;
using Robust.Shared.Enums;
using Robust.Shared.Prototypes;
using Content.Shared.Temperature.Components;

namespace Content.Shared._OuterHorizons.Temperature;

public partial class SharedTemperatureForStaticObjectsSystem : EntitySystem
{
    //[Dependency] protected WallThermalVisualizerSystem tempVis = default!;
    /*
    public override void Initialize()
    {
        base.Initialize();
    }
    public bool IsThereAnOverlay()
    {
        return false;
    }*/

}
