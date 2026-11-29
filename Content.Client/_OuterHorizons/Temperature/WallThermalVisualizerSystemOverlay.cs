using Content.Shared.Temperature;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Content.Shared._OuterHorizons.Temperature;
using System.Numerics;
using Robust.Shared.Enums;
using Robust.Shared.Prototypes;
using Robust.Client.ResourceManagement;
using Content.Client.Stylesheets.Fonts;
using Content.Shared.Temperature.Components;
using Content.Client.Atmos.EntitySystems;
using Content.Client.Atmos.Overlays;




namespace Content.Client._OuterHorizons.Temperature;

public sealed partial class WallThermalVisualizerSystem : EntitySystem
{
    [Dependency] private IOverlayManager _overlayManager = default!;
    [Dependency] private IEntityManager _entMan = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private IPrototypeManager _protoman = default!;
    [Dependency] private IResourceCache _resourceCache = default!;
    [Dependency] private IEyeManager _eye = default!;
    [Dependency] private AtmosDebugOverlaySystem _atmosDeb = default!;

    private WallThermalVisualizerSystemOverlay? _overlay;
    private WallThermalVisualizerSystemDebugOverlay? _debugOverlay;


    public override void Initialize()
    {
        base.Initialize();
        _overlay = new WallThermalVisualizerSystemOverlay(_entMan, _appearance, _eye, _transform, _resourceCache, _protoman);
        _overlayManager.AddOverlay(_overlay);
        _debugOverlay = new WallThermalVisualizerSystemDebugOverlay(_entMan, _appearance, _eye, _transform, _resourceCache, _protoman);
        _overlayManager.AddOverlay(_debugOverlay);
    }
    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        _overlayManager.TryGetOverlay(out WallThermalVisualizerSystemDebugOverlay? o);
        _overlayManager.TryGetOverlay(out AtmosDebugOverlay? a);
        if(a==null && o != null)
        {
            _overlayManager.RemoveOverlay(o);
        }
        if(a!=null && o == null && _debugOverlay != null)
        {
            _overlayManager.AddOverlay(_debugOverlay);
        }
    }


    public override void Shutdown()
    {
        base.Shutdown();
        if (_overlay != null)
            _overlayManager.RemoveOverlay(_overlay);
    }
}

public sealed partial class WallThermalVisualizerSystemOverlay : Overlay
{
    private IEntityManager _entMan;
    private SharedAppearanceSystem _appearance;
    private IEyeManager  _eye;
    private SharedTransformSystem _transform;
    private static readonly ProtoId<ShaderPrototype> UnshadedShader = "unshaded";
    private readonly ShaderInstance _shader;
    private readonly Font _font;
    private bool debug = true;
    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowFOV;
    public WallThermalVisualizerSystemOverlay(IEntityManager entm, SharedAppearanceSystem shra, IEyeManager  eye, SharedTransformSystem shta, IResourceCache resourceCache, IPrototypeManager proto)
    {
        _entMan = entm;
        _appearance = shra;
        _transform = shta;
        _eye = eye;
        _shader = proto.Index(UnshadedShader).Instance();
        var fontStack = new NotoFontFamilyStack(resourceCache);
        _font = fontStack.GetFont(10);
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var handle = args.WorldHandle;
        handle.UseShader(_shader);
        var worldBounds = args.WorldBounds;

        // Берем все сущности с Appearance и Transform (или добавьте свой маркерный компонент, если нужно фильтровать еще строже)
        var query = _entMan.EntityQueryEnumerator<AppearanceComponent, TemperatureComponent>();

        while (query.MoveNext(out var uid, out var appearance, out var temp))
        {
            if (!_entMan.TryGetComponent(uid, out TransformComponent? xform))
                continue;
            if (xform.MapID != args.MapId)
                continue;
            var (worldPos, worldRot) = _transform.GetWorldPositionRotation(xform);

            // Отсекаем стены, которые находятся за пределами экрана игрока (для высокого FPS)
            if (!worldBounds.Enlarged(1.1f).Contains(worldPos))
                continue;
            // Проверяем, есть ли у сущности данные о нагреве и больше ли они 0
            if (!_appearance.TryGetData<float>(uid, WallThermalVisuals.HeatRatio, out var ratio, appearance) || ratio <= 0.01f)
                continue;



            // Цвет раскаления: от тускло-красного (при 0.01) до ярко-оранжевого (при 1.0)
            var baseColor = GetThermalGlowColor(ratio);

            // Прозрачность до 0.55, чтобы была видна текстура самой стены под свечением
            var alpha = MathHelper.Lerp(0.12f, 0.9f, MathF.Pow(ratio, 0.25f));
            var drawColor = baseColor.WithAlpha(alpha);

            // Рисуем квадрат 1x1 тайл по центру стены с учетом поворота шаттла/грида
            var box = Box2.CenteredAround(worldPos, Vector2.One);
            var rotatedBox = new Box2Rotated(box, worldRot, worldPos);

            handle.DrawRect(rotatedBox, drawColor);

        }

        // Сбрасываем матрицу отрисовки после работы
        handle.SetTransform(Matrix3x2.Identity);
    }



    private static readonly (float Stop, Color Color)[] ThermalGradientStops =
    {
        (0, Color.FromHex("#000000")),
        (0.11f/5f, Color.FromHex("#4A0000")), // 0%   — Тёмно-бордовый (начало видимого каления, ~500°C)
        (0.22f/5f, Color.FromHex("#D10000")), // 22%  — Насыщенный красный (~750°C)
        (0.45f/5f, Color.FromHex("#FF5500")), // 45%  — Ярко-оранжевый (~1000°C)
        (0.68f/5f, Color.FromHex("#FFD000")), // 68%  — Жёлтый (~1300°C)
        (0.86f/5f, Color.FromHex("#FFF8E7")), // 86%  — Тёплый белый (~1600°C+)
        (0.75f, Color.FromHex("#ffffff")),
        (1.00f, Color.FromHex("#99E5FF"))  // 100% — Бело-голубой (экстремальный перегрев)
    };

    /// <summary>
    /// Возвращает реалистичный цвет теплового свечения по коэффициенту нагрева (от 0.0 до 1.0)
    /// </summary>
    public static Color GetThermalGlowColor(float ratio)
    {
        ratio = Math.Clamp(ratio, 0f, 1f);

        // Ищем отрезок между двумя соседними опорными точками
        for (var i = 0; i < ThermalGradientStops.Length - 1; i++)
        {
            var (startStop, startColor) = ThermalGradientStops[i];
            var (endStop, endColor) = ThermalGradientStops[i + 1];

            if (ratio <= endStop)
            {
                // Нормализуем ratio внутри текущего отрезка в диапазон [0..1]
                var localT = (ratio - startStop) / (endStop - startStop);
                return Color.InterpolateBetween(startColor, endColor, localT);
            }
        }

        return ThermalGradientStops[^1].Color;
    }
}



public sealed partial class WallThermalVisualizerSystemDebugOverlay : Overlay
{
    private IEntityManager _entMan;
    private SharedAppearanceSystem _appearance;
    private IEyeManager  _eye;
    private SharedTransformSystem _transform;
    private static readonly ProtoId<ShaderPrototype> UnshadedShader = "unshaded";
    private readonly ShaderInstance _shader;
    private readonly Font _font;
    private bool debug = true;
    public override OverlaySpace Space => OverlaySpace.ScreenSpace;


    public WallThermalVisualizerSystemDebugOverlay(IEntityManager entm, SharedAppearanceSystem shra, IEyeManager  eye, SharedTransformSystem shta, IResourceCache resourceCache, IPrototypeManager proto)
    {
        _entMan = entm;
        _appearance = shra;
        _transform = shta;
        _eye = eye;
        _shader = proto.Index(UnshadedShader).Instance();
        var fontStack = new NotoFontFamilyStack(resourceCache);
        _font = fontStack.GetFont(10);
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var handle = args.ScreenHandle;
        handle.UseShader(_shader);
        var worldBounds = args.WorldBounds;

        if (debug)
        {
            var queryA = _entMan.EntityQueryEnumerator<AppearanceComponent, TemperatureComponent>();

            while (queryA.MoveNext(out var uid, out var appearance, out var temp))
            {
                if (!_entMan.TryGetComponent(uid, out TransformComponent? xform))
                    continue;
                if (xform.MapID != args.MapId)
                    continue;
                var (worldPos, worldRot) = _transform.GetWorldPositionRotation(xform);

                // Отсекаем стены, которые находятся за пределами экрана игрока (для высокого FPS)
                if (!worldBounds.Enlarged(1.1f).Contains(worldPos))
                    continue;
                if (!_appearance.TryGetData<float>(uid, WallThermalVisuals.Temperature, out var tempe, appearance) || tempe == 0)
                    continue;


                Vector2 screenPos = _eye.WorldToScreen(worldPos);
                handle.DrawCircle(screenPos, 15f, Color.Black);
                handle.DrawCircle(screenPos, 12f, Color.White);
                args.ScreenHandle.DrawString(_font, screenPos, MathF.Round(tempe, 3) + "", 1, Color.LightPink, TextOutline.Default);
            }
        }

        // Сбрасываем матрицу отрисовки после работы
        handle.SetTransform(Matrix3x2.Identity);
    }
}
