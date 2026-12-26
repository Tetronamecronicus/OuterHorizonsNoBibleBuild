using System.Numerics;
using Robust.Shared.GameStates;
using Robust.Shared.ViewVariables;
using Robust.Shared.Prototypes;


namespace Content.Shared._OuterHorizons.Temperature;

[RegisterComponent, NetworkedComponent]
//[AutoGenerateComponentState(fieldDeltas: true)]
public sealed partial class TemperatureTransfererComponent : Component
{
    //[DataField, AutoNetworkedField]
    //public float ratio = 0;

    [DataField]
    public List<string> tags = new List<string>(){"base"};

    [DataField]
    public float glowtempmult = 1;

    [DataField("tc")]
    public float ThermalConductivity = 0.25f;

    [DataField]
    public Dictionary<string, float> tagsmults= new();

    [DataField("icmult")]
    public float Infraredligtmult = 1;

    [DataField("underground")]
    public bool underground = false;
}

