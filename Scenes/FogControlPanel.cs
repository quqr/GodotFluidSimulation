using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using GroundFogSim;

namespace Tests;

/// <summary>
///     GroundFog 的运行时参数面板：右侧可折叠的独立 CanvasLayer，按分组列出雾层 / 力学 / 天气 /
///     湍流与染料 / 光照深度 / 颜色参数，滑块与取色器直接改写 GroundFog 的公开导出字段
///     （材质参数与 compute 参数每帧从字段打包，改动下一帧即生效）。
///     <para>
///         底部提供三套预设（云海 / 浓雾 / 薄纱）、重置雾场、暂停、自动环绕与恢复默认值。
///         Tab 键或标题栏按钮折叠 / 展开；面板上的鼠标事件由 Control 拦截，不会触发相机拖拽。
///     </para>
/// </summary>
public partial class FogControlPanel : CanvasLayer
{
    [Export] public GroundFog Fog;
    [Export] public GroundFogTest Demo;

    private const float PanelWidth = 404.0f;
    private const float EdgeMargin = 12.0f;
    private const float HeaderHeight = 52.0f;

    private sealed class FloatSpec
    {
        public string Group;
        public string Label;
        public Func<GroundFog, float> Get;
        public Action<GroundFog, float> Set;
        public float Min;
        public float Max;
        public float Step;
        public bool Integer;
        public float Default;
    }

    private sealed class ColorSpec
    {
        public string Group;
        public string Label;
        public Func<GroundFog, Color> Get;
        public Action<GroundFog, Color> Set;
        public Color Default;
    }

    private static readonly (string Name, string Hint, Action<GroundFog> Apply)[] Presets =
    {
        ("云海", "默认翻涌云海：厚度、湍流与散射均衡", f =>
        {
            f.LayerHeight = 1.25f; f.BaseThickness = 0.45f; f.MaxThickness = 0.95f;
            f.Extinction = 0.70f; f.TopSoftness = 0.45f; f.TopCurve = 1.20f; f.StepCount = 32;
            f.Gravity = 0.50f; f.Drag = 0.55f; f.Viscosity = 0.03f; f.HeightDiffusion = 0.02f;
            f.RefillTime = 14.0f; f.MaxSpeed = 4.5f;
            f.WindX = 0.28f; f.WindZ = 0.08f; f.WeatherScale = 0.16f; f.WeatherAmount = 0.32f; f.WeatherSpeed = 0.07f;
            f.NoiseScale = 0.35f; f.NoiseResetInterval = 6.0f; f.NoiseFadeDuration = 1.5f;
            f.Turbulence = 1.15f; f.Vorticity = 0.55f; f.DyeSeedTime = 18.0f; f.LayerShear = 0.85f; f.DyeContrast = 1.35f;
            f.NoiseStrength = 0.65f; f.WispStrength = 0.65f; f.WispScale = 1.9f; f.JitterStrength = 0.55f;
            f.PhaseG = 0.55f; f.LightScale = 1.0f; f.ShadowStrength = 0.65f; f.ShadowDistance = 0.80f; f.SoftDistance = 0.18f;
            f.FogColor = new Color(0.55f, 0.62f, 0.74f); f.AmbientColor = new Color(0.16f, 0.20f, 0.28f);
        }),
        ("浓雾", "低能见度厚雾：高消光、慢流速、强自阴影", f =>
        {
            f.LayerHeight = 1.70f; f.BaseThickness = 0.80f; f.MaxThickness = 1.40f;
            f.Extinction = 1.60f; f.TopSoftness = 0.32f; f.TopCurve = 1.45f; f.StepCount = 36;
            f.Gravity = 0.40f; f.Drag = 0.90f; f.Viscosity = 0.05f; f.HeightDiffusion = 0.03f;
            f.RefillTime = 8.0f; f.MaxSpeed = 3.2f;
            f.WindX = 0.10f; f.WindZ = 0.04f; f.WeatherScale = 0.11f; f.WeatherAmount = 0.45f; f.WeatherSpeed = 0.035f;
            f.NoiseScale = 0.30f; f.NoiseResetInterval = 6.0f; f.NoiseFadeDuration = 1.5f;
            f.Turbulence = 0.65f; f.Vorticity = 0.40f; f.DyeSeedTime = 10.0f; f.LayerShear = 0.55f; f.DyeContrast = 0.95f;
            f.NoiseStrength = 0.48f; f.WispStrength = 0.42f; f.WispScale = 1.30f; f.JitterStrength = 0.55f;
            f.PhaseG = 0.50f; f.LightScale = 1.15f; f.ShadowStrength = 0.80f; f.ShadowDistance = 0.55f; f.SoftDistance = 0.14f;
            f.FogColor = new Color(0.60f, 0.66f, 0.74f); f.AmbientColor = new Color(0.17f, 0.20f, 0.27f);
        }),
        ("薄纱", "稀薄流动的雾纱：低厚度、强风、高对比丝缕", f =>
        {
            f.LayerHeight = 0.95f; f.BaseThickness = 0.16f; f.MaxThickness = 0.60f;
            f.Extinction = 0.55f; f.TopSoftness = 0.62f; f.TopCurve = 0.95f; f.StepCount = 28;
            f.Gravity = 0.30f; f.Drag = 0.35f; f.Viscosity = 0.02f; f.HeightDiffusion = 0.016f;
            f.RefillTime = 22.0f; f.MaxSpeed = 5.5f;
            f.WindX = 0.70f; f.WindZ = 0.22f; f.WeatherScale = 0.24f; f.WeatherAmount = 0.18f; f.WeatherSpeed = 0.12f;
            f.NoiseScale = 0.45f; f.NoiseResetInterval = 6.0f; f.NoiseFadeDuration = 1.5f;
            f.Turbulence = 1.75f; f.Vorticity = 0.75f; f.DyeSeedTime = 26.0f; f.LayerShear = 1.05f; f.DyeContrast = 1.75f;
            f.NoiseStrength = 0.78f; f.WispStrength = 0.82f; f.WispScale = 2.30f; f.JitterStrength = 0.65f;
            f.PhaseG = 0.62f; f.LightScale = 0.95f; f.ShadowStrength = 0.45f; f.ShadowDistance = 0.90f; f.SoftDistance = 0.20f;
            f.FogColor = new Color(0.62f, 0.70f, 0.84f); f.AmbientColor = new Color(0.20f, 0.24f, 0.32f);
        })
    };

    private readonly List<FloatSpec> _floatSpecs = new();
    private readonly List<ColorSpec> _colorSpecs = new();
    private readonly List<(FloatSpec Spec, HSlider Slider, Label Value)> _floatRows = new();
    private readonly List<(ColorSpec Spec, ColorPickerButton Picker)> _colorRows = new();

    private PanelContainer _root;
    private ScrollContainer _scroll;
    private VBoxContainer _content;
    private Control _footer;
    private Button _collapseButton;
    private Button _pauseButton;
    private Button _orbitButton;
    private string _currentGroup = string.Empty;
    private bool _applying;
    private bool _collapsed;

    public override void _Ready()
    {
        if (Fog == null)
        {
            GD.PushWarning("FogControlPanel: Fog 未绑定，参数面板已禁用。");
            Visible = false;
            return;
        }

        RegisterSpecs();
        CaptureDefaults();
        BuildUi();
        SyncFromFog();
        SetCollapsed(false);
    }

    public override void _Input(InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Tab })
        {
            SetCollapsed(!_collapsed);
            GetViewport().SetInputAsHandled();
        }
    }

    public override void _Process(double delta)
    {
        if (Demo == null)
            return;
        if (_pauseButton != null && _pauseButton.ButtonPressed != Demo.Paused)
            _pauseButton.SetPressedNoSignal(Demo.Paused);
        if (_orbitButton != null && _orbitButton.ButtonPressed != Demo.AutoOrbit)
            _orbitButton.SetPressedNoSignal(Demo.AutoOrbit);
    }

    // ======================== 参数表 ========================

    private void AddFloat(string group, string label, Func<GroundFog, float> get, Action<GroundFog, float> set,
        float min, float max, float step, bool integer = false)
    {
        _floatSpecs.Add(new FloatSpec
        {
            Group = group, Label = label, Get = get, Set = set,
            Min = min, Max = max, Step = step, Integer = integer
        });
    }

    private void AddColor(string group, string label, Func<GroundFog, Color> get, Action<GroundFog, Color> set)
    {
        _colorSpecs.Add(new ColorSpec { Group = group, Label = label, Get = get, Set = set });
    }

    private void RegisterSpecs()
    {
        const string gLayer = "雾层与外观";
        AddFloat(gLayer, "雾层上界", f => f.LayerHeight, (f, v) => f.LayerHeight = v, 0.1f, 3.0f, 0.01f);
        AddFloat(gLayer, "基础厚度", f => f.BaseThickness, (f, v) => f.BaseThickness = v, 0.01f, 1.5f, 0.01f);
        AddFloat(gLayer, "最大厚度", f => f.MaxThickness, (f, v) => f.MaxThickness = v, 0.01f, 2.0f, 0.01f);
        AddFloat(gLayer, "消光强度", f => f.Extinction, (f, v) => f.Extinction = v, 0.1f, 10.0f, 0.05f);
        AddFloat(gLayer, "顶面柔和", f => f.TopSoftness, (f, v) => f.TopSoftness = v, 0.0f, 1.0f, 0.01f);
        AddFloat(gLayer, "顶面曲线", f => f.TopCurve, (f, v) => f.TopCurve = v, 0.5f, 3.0f, 0.05f);
        AddFloat(gLayer, "步进采样", f => f.StepCount, (f, v) => f.StepCount = Mathf.RoundToInt(v), 4.0f, 64.0f, 1.0f, true);

        const string gDyn = "力学与回填";
        AddFloat(gDyn, "重力", f => f.Gravity, (f, v) => f.Gravity = v, 0.1f, 10.0f, 0.05f);
        AddFloat(gDyn, "风阻", f => f.Drag, (f, v) => f.Drag = v, 0.0f, 10.0f, 0.05f);
        AddFloat(gDyn, "粘性", f => f.Viscosity, (f, v) => f.Viscosity = v, 0.0f, 0.2f, 0.002f);
        AddFloat(gDyn, "厚度扩散", f => f.HeightDiffusion, (f, v) => f.HeightDiffusion = v, 0.0f, 0.2f, 0.002f);
        AddFloat(gDyn, "回填时间", f => f.RefillTime, (f, v) => f.RefillTime = v, 1.0f, 60.0f, 0.5f);
        AddFloat(gDyn, "最大流速", f => f.MaxSpeed, (f, v) => f.MaxSpeed = v, 0.5f, 10.0f, 0.1f);

        const string gWind = "风与天气";
        AddFloat(gWind, "风向 X", f => f.WindX, (f, v) => f.WindX = v, -2.0f, 2.0f, 0.01f);
        AddFloat(gWind, "风向 Z", f => f.WindZ, (f, v) => f.WindZ = v, -2.0f, 2.0f, 0.01f);
        AddFloat(gWind, "天气尺度", f => f.WeatherScale, (f, v) => f.WeatherScale = v, 0.05f, 3.0f, 0.01f);
        AddFloat(gWind, "天气厚度", f => f.WeatherAmount, (f, v) => f.WeatherAmount = v, 0.0f, 1.0f, 0.01f);
        AddFloat(gWind, "天气漂移", f => f.WeatherSpeed, (f, v) => f.WeatherSpeed = v, 0.0f, 2.0f, 0.01f);
        AddFloat(gWind, "细节尺度", f => f.NoiseScale, (f, v) => f.NoiseScale = v, 0.1f, 10.0f, 0.01f);
        AddFloat(gWind, "细节重置周期", f => f.NoiseResetInterval, (f, v) => f.NoiseResetInterval = v, 1.0f, 30.0f, 0.5f);
        AddFloat(gWind, "细节淡出时长", f => f.NoiseFadeDuration, (f, v) => f.NoiseFadeDuration = v, 0.1f, 10.0f, 0.1f);

        const string gDye = "湍流与染料";
        AddFloat(gDye, "卷曲湍流", f => f.Turbulence, (f, v) => f.Turbulence = v, 0.0f, 4.0f, 0.05f);
        AddFloat(gDye, "涡度约束", f => f.Vorticity, (f, v) => f.Vorticity = v, 0.0f, 2.0f, 0.01f);
        AddFloat(gDye, "染料播种时间", f => f.DyeSeedTime, (f, v) => f.DyeSeedTime = v, 2.0f, 60.0f, 0.5f);
        AddFloat(gDye, "分层错位", f => f.LayerShear, (f, v) => f.LayerShear = v, 0.0f, 3.0f, 0.05f);
        AddFloat(gDye, "染料对比", f => f.DyeContrast, (f, v) => f.DyeContrast = v, 0.0f, 3.0f, 0.05f);
        AddFloat(gDye, "细节强度", f => f.NoiseStrength, (f, v) => f.NoiseStrength = v, 0.0f, 1.0f, 0.01f);
        AddFloat(gDye, "丝缕强度", f => f.WispStrength, (f, v) => f.WispStrength = v, 0.0f, 1.0f, 0.01f);
        AddFloat(gDye, "丝缕尺度", f => f.WispScale, (f, v) => f.WispScale = v, 0.2f, 6.0f, 0.05f);
        AddFloat(gDye, "步进抖动", f => f.JitterStrength, (f, v) => f.JitterStrength = v, 0.0f, 1.0f, 0.01f);

        const string gLight = "光照与深度";
        if (Fog.SunLight != null)
        {
            AddFloat(gLight, "太阳能量", f => f.SunLight?.LightEnergy ?? 0.0f,
                (f, v) => { if (f.SunLight != null) f.SunLight.LightEnergy = v; }, 0.0f, 3.0f, 0.05f);
        }
        AddFloat(gLight, "光源缩放", f => f.LightScale, (f, v) => f.LightScale = v, 0.2f, 3.0f, 0.05f);
        AddFloat(gLight, "散射各向异性", f => f.PhaseG, (f, v) => f.PhaseG = v, 0.0f, 0.9f, 0.01f);
        AddFloat(gLight, "自阴影强度", f => f.ShadowStrength, (f, v) => f.ShadowStrength = v, 0.0f, 1.0f, 0.01f);
        AddFloat(gLight, "阴影采样距离", f => f.ShadowDistance, (f, v) => f.ShadowDistance = v, 0.02f, 2.0f, 0.01f);
        AddFloat(gLight, "深度软相交", f => f.SoftDistance, (f, v) => f.SoftDistance = v, 0.01f, 1.0f, 0.01f);

        const string gColor = "颜色";
        AddColor(gColor, "雾颜色", f => f.FogColor, (f, c) => f.FogColor = c);
        AddColor(gColor, "环境光", f => f.AmbientColor, (f, c) => f.AmbientColor = c);
    }

    private void CaptureDefaults()
    {
        foreach (var spec in _floatSpecs)
            spec.Default = spec.Get(Fog);
        foreach (var spec in _colorSpecs)
            spec.Default = spec.Get(Fog);
    }

    // ======================== 界面构建 ========================

    private void BuildUi()
    {
        var font = new SystemFont
        {
            FontNames = new[]
            {
                "Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC",
                "Source Han Sans SC", "WenQuanYi Micro Hei", "SimHei", "Arial", "sans-serif"
            },
            AllowSystemFallback = true
        };
        var theme = new Theme { DefaultFont = font, DefaultFontSize = 14 };

        _root = new PanelContainer
        {
            Name = "Root",
            Theme = theme,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        _root.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.035f, 0.05f, 0.075f, 0.90f),
            BorderColor = new Color(0.42f, 0.55f, 0.72f, 0.35f),
            BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10, CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
            ContentMarginLeft = 14, ContentMarginRight = 10, ContentMarginTop = 10, ContentMarginBottom = 10
        });
        _root.AnchorLeft = 1.0f;
        _root.AnchorRight = 1.0f;
        _root.AnchorTop = 0.0f;
        _root.AnchorBottom = 1.0f;
        _root.OffsetLeft = -(PanelWidth + EdgeMargin);
        _root.OffsetRight = -EdgeMargin;
        _root.OffsetTop = EdgeMargin;
        _root.OffsetBottom = -EdgeMargin;
        AddChild(_root);

        var column = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        column.AddThemeConstantOverride("separation", 8);
        _root.AddChild(column);

        // ---- 标题栏 ----
        var header = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        header.AddThemeConstantOverride("separation", 8);
        var title = MakeLabel("GroundFog 参数", 16, new Color(0.88f, 0.94f, 1.0f));
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        header.AddChild(title);
        _collapseButton = new Button
        {
            Text = "收起",
            CustomMinimumSize = new Vector2(60, 26),
            FocusMode = Control.FocusModeEnum.None
        };
        _collapseButton.Pressed += () => SetCollapsed(!_collapsed);
        header.AddChild(_collapseButton);
        column.AddChild(header);

        // ---- 可滚动参数区 ----
        _scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            FollowFocus = true
        };
        column.AddChild(_scroll);

        // 预留滚动条宽度，避免最右侧数值被竖直滚动条压住截断。
        var contentMargin = new MarginContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        contentMargin.AddThemeConstantOverride("margin_right", 16);
        _scroll.AddChild(contentMargin);

        _content = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _content.AddThemeConstantOverride("separation", 4);
        contentMargin.AddChild(_content);

        foreach (var spec in _floatSpecs)
            AddFloatRow(spec);
        foreach (var spec in _colorSpecs)
            AddColorRow(spec);

        // ---- 底部操作区 ----
        var footer = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        footer.AddThemeConstantOverride("separation", 6);
        column.AddChild(footer);
        _footer = footer;

        var presetLabel = MakeLabel("预设", 12, new Color(0.62f, 0.70f, 0.82f));
        footer.AddChild(presetLabel);

        var presetRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        presetRow.AddThemeConstantOverride("separation", 6);
        footer.AddChild(presetRow);
        for (var i = 0; i < Presets.Length; i++)
        {
            var index = i;
            var button = new Button
            {
                Text = Presets[i].Name,
                TooltipText = Presets[i].Hint,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(0, 28),
                FocusMode = Control.FocusModeEnum.None
            };
            button.Pressed += () => ApplyPreset(index);
            presetRow.AddChild(button);
        }

        var actions = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        actions.AddThemeConstantOverride("h_separation", 6);
        actions.AddThemeConstantOverride("v_separation", 6);
        footer.AddChild(actions);

        var resetButton = new Button
        {
            Text = "重置雾场",
            TooltipText = "清空所有洞与轨迹并重播演示时间线（R）",
            CustomMinimumSize = new Vector2(86, 28),
            FocusMode = Control.FocusModeEnum.None
        };
        resetButton.Pressed += () =>
        {
            if (Demo != null)
                Demo.ResetDemo();
            else
                Fog?.ClearFog();
        };
        actions.AddChild(resetButton);

        _pauseButton = new Button
        {
            Text = "暂停",
            TooltipText = "暂停 / 继续模拟（P）",
            ToggleMode = true,
            CustomMinimumSize = new Vector2(70, 28),
            FocusMode = Control.FocusModeEnum.None
        };
        _pauseButton.Toggled += pressed =>
        {
            if (Demo != null)
                Demo.Paused = pressed;
            else if (Fog != null)
                Fog.Enabled = !pressed;
        };
        actions.AddChild(_pauseButton);

        if (Demo != null)
        {
            _orbitButton = new Button
            {
                Text = "自动环绕",
                TooltipText = "开启时相机自动摆动；关闭后由鼠标拖拽控制",
                ToggleMode = true,
                ButtonPressed = Demo.AutoOrbit,
                CustomMinimumSize = new Vector2(86, 28),
                FocusMode = Control.FocusModeEnum.None
            };
            _orbitButton.Toggled += pressed => { if (Demo != null) Demo.AutoOrbit = pressed; };
            actions.AddChild(_orbitButton);
        }

        var restoreButton = new Button
        {
            Text = "恢复默认",
            TooltipText = "还原为场景初始保存的参数",
            CustomMinimumSize = new Vector2(86, 28),
            FocusMode = Control.FocusModeEnum.None
        };
        restoreButton.Pressed += RestoreDefaults;
        actions.AddChild(restoreButton);
    }

    private static Label MakeLabel(string text, int fontSize, Color color)
    {
        var label = new Label
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color);
        return label;
    }

    private void EnsureGroup(string group)
    {
        if (group == _currentGroup)
            return;
        _currentGroup = group;
        if (_content.GetChildCount() > 0)
            _content.AddChild(new Control { CustomMinimumSize = new Vector2(0, 6) });
        var header = MakeLabel(group, 13, new Color(1.0f, 0.78f, 0.46f));
        header.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _content.AddChild(header);
    }

    private void AddFloatRow(FloatSpec spec)
    {
        EnsureGroup(spec.Group);

        var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", 8);
        _content.AddChild(row);

        var name = MakeLabel(spec.Label, 13, new Color(0.84f, 0.89f, 0.96f));
        name.CustomMinimumSize = new Vector2(134, 0);
        row.AddChild(name);

        var value = MakeLabel("", 13, new Color(0.68f, 0.82f, 1.0f));
        value.CustomMinimumSize = new Vector2(54, 0);
        value.HorizontalAlignment = HorizontalAlignment.Right;

        var slider = new HSlider
        {
            MinValue = spec.Min,
            MaxValue = spec.Max,
            Step = spec.Step,
            Value = Mathf.Clamp(spec.Get(Fog), spec.Min, spec.Max),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(120, 0),
            FocusMode = Control.FocusModeEnum.None,
            TooltipText = spec.Label
        };
        slider.ValueChanged += v =>
        {
            if (_applying || Fog == null)
                return;
            var fv = (float)v;
            spec.Set(Fog, fv);
            value.Text = FormatValue(fv, spec);
        };
        row.AddChild(slider);
        row.AddChild(value);

        _floatRows.Add((spec, slider, value));
    }

    private void AddColorRow(ColorSpec spec)
    {
        EnsureGroup(spec.Group);

        var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", 8);
        _content.AddChild(row);

        var name = MakeLabel(spec.Label, 13, new Color(0.84f, 0.89f, 0.96f));
        name.CustomMinimumSize = new Vector2(134, 0);
        row.AddChild(name);

        var picker = new ColorPickerButton
        {
            Color = spec.Get(Fog),
            EditAlpha = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 26),
            FocusMode = Control.FocusModeEnum.None,
            TooltipText = spec.Label
        };
        picker.ColorChanged += c =>
        {
            if (_applying || Fog == null)
                return;
            spec.Set(Fog, c);
        };
        row.AddChild(picker);

        _colorRows.Add((spec, picker));
    }

    // ======================== 数值同步 ========================

    private static string FormatValue(float v, FloatSpec spec)
    {
        if (spec.Integer)
            return Mathf.RoundToInt(v).ToString(CultureInfo.InvariantCulture);
        var decimals = spec.Step >= 1.0f ? 0 : spec.Step >= 0.1f ? 1 : spec.Step >= 0.01f ? 2 : 3;
        return v.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    private void SyncFromFog()
    {
        if (Fog == null)
            return;
        _applying = true;
        foreach (var (spec, slider, value) in _floatRows)
        {
            var v = spec.Get(Fog);
            slider.SetValueNoSignal(Mathf.Clamp(v, spec.Min, spec.Max));
            value.Text = FormatValue(v, spec);
        }
        foreach (var (spec, picker) in _colorRows)
            picker.Color = spec.Get(Fog);
        _applying = false;
    }

    private void ApplyPreset(int index)
    {
        if (Fog == null || index < 0 || index >= Presets.Length)
            return;
        Presets[index].Apply(Fog);
        SyncFromFog();
    }

    private void RestoreDefaults()
    {
        if (Fog == null)
            return;
        _applying = true;
        foreach (var spec in _floatSpecs)
            spec.Set(Fog, spec.Default);
        foreach (var spec in _colorSpecs)
            spec.Set(Fog, spec.Default);
        _applying = false;
        SyncFromFog();
    }

    private void SetCollapsed(bool collapsed)
    {
        _collapsed = collapsed;
        if (_scroll != null)
            _scroll.Visible = !collapsed;
        if (_footer != null)
            _footer.Visible = !collapsed;
        if (_collapseButton != null)
            _collapseButton.Text = collapsed ? "展开" : "收起";
        if (_root == null)
            return;
        if (collapsed)
        {
            _root.AnchorBottom = 0.0f;
            _root.OffsetBottom = _root.OffsetTop + HeaderHeight;
        }
        else
        {
            _root.AnchorBottom = 1.0f;
            _root.OffsetBottom = -EdgeMargin;
        }
    }
}
