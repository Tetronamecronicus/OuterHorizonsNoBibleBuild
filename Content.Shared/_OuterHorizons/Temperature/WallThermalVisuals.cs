using System.Numerics;
using Robust.Shared.GameStates;
using Robust.Shared.ViewVariables;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;


namespace Content.Shared._OuterHorizons.Temperature;

[Serializable, NetSerializable]
public enum WallThermalVisuals : byte
{
    HeatRatio, // Значение от 0.0 (холодная) до 1.0 (раскалена до максимума)
    Temperature,
    Layer
}


