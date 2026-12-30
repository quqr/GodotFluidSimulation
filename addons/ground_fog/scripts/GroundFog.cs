using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;

namespace GroundFogSim;

/// <summary>
///     贴地反应雾（GroundFog）：世界空间 XZ 的浅水厚度场 + 被速度场平流的高对比雾染料场 + 薄板光线步进。
///     <para>
///         参考《塞尔达传说：时之笛》重制版地面雾的公开分析与社区重建（KANA / POLYSEA / Defold zelda-fog），
///         以及 Stam Stable Fluids / Fedkiw Visual Simulation of Smoke / GPU Gems ch.38：
///         - 不只是厚度标量：额外维护真正被速度场平流的雾染料场（主团块 + 细丝 + 涡量），
///           渲染密度由染料驱动，才能看到翻卷、丝缕与分层，而不是一张厚薄不均的灰毯；
///         - 用可压缩的浅水方程（MAC 面速度）使角色/攻击/物体把雾推开、在边缘堆高并慢慢回填；
///         - 连续无散度 curl-noise 湍流 + 涡度约束让雾在无交互时也持续缓慢翻滚；
///         - 渲染时按高度解相关采样染料场形成立体云团与自阴影，并用场景深度做软相交与遮挡。
///     </para>
///     <para>
///         节点自身的位置视为雾域中心与地面高度；不支持旋转/缩放雾域。
///         加入分组 "ground_fog_bodies" 的 Node3D 会按移动速度自动推雾、留拖尾、身后留涡旋，
///         并在起跳/落地时聚雾/扬雾；加入 "ground_fog_obstacles" 的 VisualInstance3D 会挡住雾流；
///         加入 "ground_fog_lights" 的 OmniLight3D 会照亮雾（最多 8 个）。
///     </para>
/// </summary>
[GlobalClass]
public partial class GroundFog : Node3D
{
    public const int MaxDisturbances = 64;
    public const int MaxObstacles = 32;
    public const int MaxNoFogRegions = 16;
    private const int MaxPointLights = 8;
    private const int DisturbanceStride = 64;
    private const int ObstacleStride = 16;
    private const int NoFogStride = 16;
    private const int ParamBytes = 128;

    // ======================== 可导出参数 ========================

    [Export] public bool Enabled = true;

    [Export] public Vector2 DomainSize = new(32.0f, 32.0f);

    [Export(PropertyHint.Range, "64,1024,1")]
    public int GridSize = 320;

    [Export(PropertyHint.Range, "0.1,3.0,0.01")]
    public float LayerHeight = 1.25f;

    [Export(PropertyHint.Range, "0.01,1.5,0.01")]
    public float BaseThickness = 0.45f;

    [Export(PropertyHint.Range, "0.01,2.0,0.01")]
    public float MaxThickness = 1.00f;

    [Export(PropertyHint.Range, "0.1,10.0,0.1")]
    public float Gravity = 0.5f;

    [Export(PropertyHint.Range, "0.0,10.0,0.1")]
    public float Drag = 0.55f;

    [Export(PropertyHint.Range, "0.0,0.2,0.002")]
    public float Viscosity = 0.03f;

    [Export(PropertyHint.Range, "0.0,0.2,0.002")]
    public float HeightDiffusion = 0.02f;

    [Export(PropertyHint.Range, "1.0,60.0,0.5")]
    public float RefillTime = 14.0f;

    [Export(PropertyHint.Range, "-2.0,2.0,0.01")]
    public float WindX = 0.28f;

    [Export(PropertyHint.Range, "-2.0,2.0,0.01")]
    public float WindZ = 0.08f;

    [Export(PropertyHint.Range, "0.05,3.0,0.05")]
    public float WeatherScale = 0.16f;

    /// <summary>雾团在底雾之上最多增加的厚度（世界单位）。</summary>
    [Export(PropertyHint.Range, "0.0,1.0,0.01")]
    public float WeatherAmount = 0.32f;

    [Export(PropertyHint.Range, "0.0,2.0,0.01")]
    public float WeatherSpeed = 0.07f;

    [Export(PropertyHint.Range, "0.1,10.0,0.05")]
    public float NoiseScale = 0.35f;

    [Export(PropertyHint.Range, "1.0,30.0,0.5")]
    public float NoiseResetInterval = 6.0f;

    [Export(PropertyHint.Range, "0.1,10.0,0.1")]
    public float NoiseFadeDuration = 1.5f;

    [Export(PropertyHint.Range, "0.5,10.0,0.1")]
    public float MaxSpeed = 4.5f;

    /// <summary>涡度约束强度（Fedkiw 2001 / GPU Gems 38）：恢复被数值耗散抹平的小尺度卷曲。</summary>
    [Export(PropertyHint.Range, "0.0,2.0,0.01")]
    public float Vorticity = 0.55f;

    /// <summary>连续无散度 curl-noise 湍流驱动力（Stam 1999）：无交互时也让雾持续翻滚。</summary>
    [Export(PropertyHint.Range, "0.0,4.0,0.05")]
    public float Turbulence = 1.15f;

    /// <summary>雾染料被天气目标重新播种的时间常数（秒）：越大平流结构保留越久。</summary>
    [Export(PropertyHint.Range, "2.0,60.0,0.5")]
    public float DyeSeedTime = 18.0f;

    /// <summary>渲染时不同高度层采样染料场的水平错位距离（米），制造立体分层。</summary>
    [Export(PropertyHint.Range, "0.0,3.0,0.05")]
    public float LayerShear = 0.85f;

    /// <summary>染料对密度的对比度增益：越大云团/缝隙越分明。</summary>
    [Export(PropertyHint.Range, "0.0,3.0,0.05")]
    public float DyeContrast = 1.35f;

    // ------------------------ 呈现参数 ------------------------

    [Export(PropertyHint.Range, "1,64,1")]
    public int StepCount = 32;

    [Export(PropertyHint.Range, "0.0,1.0,0.01")]
    public float TopSoftness = 0.45f;

    /// <summary>雾顶密度曲线指数：>1 让雾顶更柔和、厚处呈团状而非平板。</summary>
    [Export(PropertyHint.Range, "0.5,3.0,0.05")]
    public float TopCurve = 1.20f;

    [Export(PropertyHint.Range, "0.1,10.0,0.05")]
    public float Extinction = 0.70f;

    [Export] public Color FogColor = new(0.55f, 0.62f, 0.74f);

    /// <summary>环境光贡献（直接加到散射光上），避免背光处死黑。</summary>
    [Export] public Color AmbientColor = new(0.16f, 0.20f, 0.28f);

    /// <summary>没有指定 SunLight 时使用的“指向光源”方向（会自动归一化）。</summary>
    [Export] public Vector3 SunDirection = new(-0.4f, 0.8f, 0.45f);

    /// <summary>没有指定 SunLight 时使用的太阳颜色。</summary>
    [Export] public Color SunColor = new(0.85f, 0.90f, 1.0f);

    /// <summary>可选的方向光节点；指定后方向、颜色与能量每帧从该节点读取。</summary>
    [Export] public DirectionalLight3D SunLight;

    [Export(PropertyHint.Range, "0.0,1.0,0.01")]
    public float ShadowStrength = 0.65f;

    [Export(PropertyHint.Range, "0.02,2.0,0.01")]
    public float ShadowDistance = 0.35f;

    [Export(PropertyHint.Range, "0.0,1.0,0.01")]
    public float NoiseStrength = 0.65f;

    /// <summary>沿高度解相关的细丝噪声强度，只作用于雾顶附近以避免平板感。</summary>
    [Export(PropertyHint.Range, "0.0,1.0,0.01")]
    public float WispStrength = 0.65f;

    [Export(PropertyHint.Range, "0.2,6.0,0.05")]
    public float WispScale = 1.9f;

    /// <summary>步进起点的 IGN 抖动强度，用于打散低步数下的层状条纹。</summary>
    [Export(PropertyHint.Range, "0.0,1.0,0.01")]
    public float JitterStrength = 0.55f;

    /// <summary>Henyey-Greenstein 相函数各向异性 g（0 各向同性，越大逆光前向散射越强）。</summary>
    [Export(PropertyHint.Range, "0.0,0.9,0.01")]
    public float PhaseG = 0.55f;

    /// <summary>散射光整体缩放，控制月夜雾的亮度与灯笼光晕强度。</summary>
    [Export(PropertyHint.Range, "0.2,3.0,0.05")]
    public float LightScale = 1.0f;

    [Export(PropertyHint.Range, "0.01,1.0,0.01")]
    public float SoftDistance = 0.18f;

    // ------------------------ 地形 ------------------------

    /// <summary>
    ///     可选地形高度图：覆盖当前雾域 XZ 范围的灰度图，R 通道 = 相对高度 0~1。
    ///     提供后雾层底面贴合地形起伏（斜坡/台地），留空则退回平坦地面（地面高度 = 节点 Y）。
    /// </summary>
    [Export] public Texture2D TerrainHeightMap;

    /// <summary>高度图 R=0 对应的世界高度偏移（相对 GroundFog 节点 Y），单位米。</summary>
    [Export] public float TerrainHeightOffset = 0.0f;

    /// <summary>高度缩放：世界高度 = Offset + R * Scale（单位米），负值可表现洼地。</summary>
    [Export] public float TerrainHeightScale = 1.0f;

    // ------------------------ 跟随 ------------------------

    /// <summary>
    ///     雾域跟随目标（通常为玩家）。目标相对雾域中心的 XZ 距离超过 <see cref="FollowThreshold"/> 时，
    ///     雾域按整格平移并重定位本节点：已模拟的雾、染料与障碍/无雾区相对世界的位置保持不变，
    ///     新露出的边按天气目标重新播种，从而在有限域上实现随角色滚动的"无限"雾场。
    /// </summary>
    [Export] public Node3D FollowTarget;

    /// <summary>触发整格重定位的 XZ 距离阈值（米）。</summary>
    [Export(PropertyHint.Range, "0.2,16.0,0.1")]
    public float FollowThreshold = 2.0f;

    // ======================== 内部状态 ========================

    private struct Disturbance
    {
        public Vector2 P0;
        public Vector2 P1;
        public float Radius0;
        public float Radius1;
        public float Strength;
        public float ThicknessRate; // > 0 thins, < 0 adds thickness
        public Vector2 Direction;
        public float NoiseAmount;
        public float Spin;
        public float ArcCos;
        public float Bank;
    }

    private struct ObstacleBox
    {
        public Vector2 Center;
        public Vector2 Half;
    }

    /// <summary>无雾区：世界 XZ 矩形（fog-local 中心 + 半边长），来自 ground_fog_no_fog 分组的 Area3D。</summary>
    private struct NoFogBox
    {
        public Vector2 Center;
        public Vector2 Half;
    }

    private sealed class BodyState
    {
        public Node3D Node;
        public Vector3 PrevPos;
        public bool HasPrev;
        public float PrevVelY;
        public bool WasFalling;
        public double EddyTimer;
        public int EddySide;
        public float Radius = 0.40f;
        public float HalfLength = 0.30f;
        public float PushScale = 0.55f;
        public float ThinScale = 0.70f;
        public float BankFraction = 0.30f;
        public float EddySpin = 0.9f;
        public float EddyRadius = 0.55f;
        public float EddyInterval = 0.14f;
        public float LandingPuff = 10.0f;
        public float JumpPuff = 4.0f;
        public float MinSpeed = 0.15f;
    }

    private readonly List<Disturbance> _pending = new();
    private readonly List<BodyState> _bodies = new();
    private readonly List<VisualInstance3D> _obstacles = new();
    private readonly List<Area3D> _noFogAreas = new();
    private readonly List<OmniLight3D> _pointLights = new();
    private readonly Vector4[] _pointPositions = new Vector4[MaxPointLights];
    private readonly Vector4[] _pointColors = new Vector4[MaxPointLights];
    private readonly Vector4[] _renderObstacleBoxes = new Vector4[8];

    private MeshInstance3D _slabInstance;
    private ShaderMaterial _material;
    private Texture2Drd _stateRenderTexture;
    private SubViewport _stateViewport;
    private Texture2Drd _mistRenderTexture;
    private SubViewport _mistViewport;

    private RenderingDevice _device;
    private Rid _initShader, _initPipeline;
    private Rid _simShader, _simPipeline;
    private Rid _sampler;
    private Rid _disturbBuffer;
    private Rid _obstacleBuffer;
    private Rid _noFogBuffer;

    private Rid _stateA, _stateB, _noise0A, _noise0B, _noise1A, _noise1B;
    private Rid _mistA, _mistB;
    private Rid _stateCur, _stateOther, _noise0Cur, _noise0Other, _noise1Cur, _noise1Other;
    private Rid _mistCur, _mistOther;

    private readonly byte[] _disturbBytes = new byte[MaxDisturbances * DisturbanceStride];
    private readonly byte[] _obstacleBytes = new byte[MaxObstacles * ObstacleStride];
    private readonly byte[] _noFogBytes = new byte[MaxNoFogRegions * NoFogStride];
    private readonly byte[] _pushData = new byte[ParamBytes];
    private readonly Rid[] _setScratch = new Rid[12];
    private readonly Dictionary<(ulong, ulong, uint, int), Rid> _setCache = new();

    private bool _initializedGpu;
    private volatile bool _gpuReady;
    private bool _renderBuilt;
    private bool _resetRequested;
    private int _warmupFrames = 3;
    private double _elapsedTime;
    private double _groupRefreshTimer;
    private readonly HashSet<ulong> _trackedLights = new();
    private readonly HashSet<ulong> _trackedObstacles = new();
    private readonly HashSet<ulong> _trackedBodies = new();
    private readonly HashSet<ulong> _trackedNoFog = new();

    // Pending integer-cell domain relocation (consumed by the next dispatched substep).
    private Vector2I _pendingShiftCells;

    // Terrain height map cache: sampled R range + 1x1 fallback texture.
    private Texture2D _terrainTracked;
    private float _terrainMinR;
    private float _terrainMaxR;
    private float _terrainMin;
    private float _terrainMax;
    private bool _terrainRangeValid;
    private ImageTexture _terrainFallback;

    /// <summary>模拟累计时间（秒）；暂停时不递增。</summary>
    public double ElapsedTime => _elapsedTime;

    /// <summary>渲染平面与光线步进共用的实际高度，留出雾团翻涌的余量而不截断云顶。</summary>
    private float RenderLayerHeight => Mathf.Clamp(LayerHeight, 0.05f, 3.0f);

    // ======================== 公共 API ========================

    /// <summary>
    ///     向雾场添加一次圆形扰动：在世界坐标 worldXZ 处以 radius 为半径推开雾。
    ///     direction 为零向量时按径向向外推；否则按指定方向推。
    ///     strength 是每帧叠加到速度上的冲量（米/秒）；
    ///     thicknessRate 是每秒变薄的厚度（0 只推不变薄）；
    ///     noiseAmount 为 0~1，按角度噪声调制强度，用于不规则的爆炸/冲击边缘；
    ///     bankFraction 为 0~1，把一部分被推开的雾堆到半径外环，形成可见的堤岸。
    /// </summary>
    public void Push(Vector2 worldXZ, float radius, float strength, float thicknessRate = 0.0f,
        Vector2 direction = default, float noiseAmount = 0.0f, float bankFraction = 0.0f)
    {
        AddDisturbance(worldXZ, worldXZ, radius, radius, strength, thicknessRate, direction, noiseAmount, 0.0f, 1.0f, bankFraction);
    }

    /// <summary>
    ///     线段/胶囊扰动：从 a 到 b 的线段，半径由 radiusA 线性过渡到 radiusB。
    ///     用于移动物体（拖尾与犁沟）、飞行的投射物（细通道）或炮口锥形喷推（沿 direction，半径逐渐变大）。
    /// </summary>
    public void PushCapsule(Vector2 a, Vector2 b, float radiusA, float radiusB, float strength,
        float thicknessRate = 0.0f, Vector2 direction = default, float noiseAmount = 0.0f,
        float bankFraction = 0.0f, float spin = 0.0f)
    {
        AddDisturbance(a, b, radiusA, radiusB, strength, thicknessRate, direction, noiseAmount, spin, 1.0f, bankFraction);
    }

    /// <summary>
    ///     扇形扰动（挥砍/重击）：以 origin 为中心、facing 为朝向、半角 halfAngle（弧度）的扇区，
    ///     从判定点沿径向把雾推开。radius 为作用半径。
    /// </summary>
    public void PushArc(Vector2 origin, Vector2 facing, float halfAngle, float radius, float strength,
        float thicknessRate = 0.0f, float bankFraction = 0.0f, float noiseAmount = 0.0f)
    {
        var arcCos = Mathf.Min(Mathf.Cos(Mathf.Clamp(halfAngle, 0.01f, Mathf.Pi)), 0.999f);
        AddDisturbance(origin, origin, radius, radius, strength, thicknessRate, facing, noiseAmount, 0.0f, arcCos, bankFraction);
    }

    /// <summary>涡旋扰动：在以 worldXZ 为中心、radius 为半径的圆内注入切向速度（spin 正负表示转向）。</summary>
    public void PushEddy(Vector2 worldXZ, float radius, float spin)
    {
        AddDisturbance(worldXZ, worldXZ, radius, radius, 0.0f, 0.0f, default, 0.0f, spin, 1.0f, 0.0f);
    }

    /// <summary>
    ///     聚雾/扬雾：在 worldXZ 处以 radius 为半径按 addRate（厚度/秒）加厚雾层，同时可叠加径向推力。
    ///     用于起跳脚边短暂聚雾、落地扬雾。
    /// </summary>
    public void Puff(Vector2 worldXZ, float radius, float addRate, float pushStrength = 0.0f)
    {
        AddDisturbance(worldXZ, worldXZ, radius, radius, pushStrength, -Mathf.Abs(addRate), default, 0.0f, 0.0f, 1.0f, 0.0f);
    }

    /// <summary>
    ///     移动物体推雾：以物体速度方向为轴生成胶囊扰动，强度与变薄速率均随速度缩放；
    ///     推向四周并清出一条犁沟。
    /// </summary>
    public void DisplaceBody(Vector2 worldXZ, Vector2 velocity, float radius, float halfLength,
        float pushScale = 0.85f, float thinScale = 1.15f, float bankFraction = 0.30f)
    {
        var speed = velocity.Length();
        if (speed < 0.05f)
            return;
        var dir = velocity / speed;
        var a = worldXZ - dir * halfLength;
        var b = worldXZ + dir * halfLength;
        AddDisturbance(a, b, radius, radius, pushScale * speed, thinScale * speed, default, 0.0f, 0.0f, 1.0f, bankFraction);
    }

    private void AddDisturbance(Vector2 p0, Vector2 p1, float radius0, float radius1, float strength,
        float thicknessRate, Vector2 direction, float noiseAmount, float spin, float arcCos, float bank)
    {
        if (_pending.Count >= MaxDisturbances)
            return;
        var center = new Vector2(GlobalPosition.X, GlobalPosition.Z);
        _pending.Add(new Disturbance
        {
            P0 = p0 - center,
            P1 = p1 - center,
            Radius0 = Mathf.Max(radius0, 0.001f),
            Radius1 = Mathf.Max(radius1, 0.001f),
            Strength = strength,
            ThicknessRate = thicknessRate,
            Direction = direction,
            NoiseAmount = Mathf.Clamp(noiseAmount, 0.0f, 1.0f),
            Spin = spin,
            ArcCos = arcCos,
            Bank = Mathf.Clamp(bank, 0.0f, 1.0f)
        });
    }

    /// <summary>把雾场重置为当前时刻的天气目标厚度（清除所有洞与轨迹）。</summary>
    public void ClearFog()
    {
        _resetRequested = true;
        // Reset per-body motion history so the reset frame cannot falsely trigger
        // landing puffs or inherit stale eddy timers from the previous run.
        foreach (var st in _bodies)
        {
            st.HasPrev = false;
            st.PrevVelY = 0.0f;
            st.WasFalling = false;
            st.EddyTimer = 0.0;
            st.EddySide = 0;
        }
        _pending.Clear();
    }

    // ======================== 生命周期 ========================

    public override void _Ready()
    {
        GridSize = Mathf.Clamp(GridSize, 32, 1024);

        _RefreshGroups();
        RenderingServer.CallOnRenderThread(Callable.From(InitializeGpu));
    }

    /// <summary>
    ///     Collect group members once at startup and refresh periodically so
    ///     objects added to the scene at runtime also interact with the fog.
    /// </summary>
    private void _RefreshGroups()
    {
        foreach (var node in GetTree().GetNodesInGroup("ground_fog_lights"))
        {
            if (node is OmniLight3D light && _trackedLights.Add(light.GetInstanceId()) && _pointLights.Count < MaxPointLights)
                _pointLights.Add(light);
        }

        foreach (var node in GetTree().GetNodesInGroup("ground_fog_obstacles"))
        {
            if (node is VisualInstance3D vi && _trackedObstacles.Add(vi.GetInstanceId()) && _obstacles.Count < MaxObstacles)
                _obstacles.Add(vi);
        }

        foreach (var node in GetTree().GetNodesInGroup("ground_fog_bodies"))
        {
            if (node is Node3D n3 && _trackedBodies.Add(n3.GetInstanceId()))
                _bodies.Add(CreateBodyState(n3));
        }

        foreach (var node in GetTree().GetNodesInGroup("ground_fog_no_fog"))
        {
            if (node is Area3D area && _trackedNoFog.Add(area.GetInstanceId()) && _noFogAreas.Count < MaxNoFogRegions)
                _noFogAreas.Add(area);
        }
    }

    private static BodyState CreateBodyState(Node3D node)
    {
        return new BodyState
        {
            Node = node,
            Radius = MetaFloat(node, "fog_radius", 0.40f),
            HalfLength = MetaFloat(node, "fog_half_length", 0.30f),
            PushScale = MetaFloat(node, "fog_push_scale", 0.55f),
            ThinScale = MetaFloat(node, "fog_thin_scale", 0.70f),
            BankFraction = MetaFloat(node, "fog_bank", 0.30f),
            EddySpin = MetaFloat(node, "fog_eddy_spin", 0.9f),
            EddyRadius = MetaFloat(node, "fog_eddy_radius", 0.55f),
            EddyInterval = MetaFloat(node, "fog_eddy_interval", 0.14f),
            LandingPuff = MetaFloat(node, "fog_landing_puff", 10.0f),
            JumpPuff = MetaFloat(node, "fog_jump_puff", 4.0f),
            MinSpeed = MetaFloat(node, "fog_min_speed", 0.15f)
        };
    }

    private static float MetaFloat(Node3D node, string key, float fallback)
    {
        if (!node.HasMeta(key))
            return fallback;
        var value = node.GetMeta(key);
        return value.VariantType switch
        {
            Variant.Type.Float => value.AsSingle(),
            Variant.Type.Int => value.AsInt64(),
            _ => fallback
        };
    }

    /// <summary>
    ///     在 GPU 资源就绪后创建呈现资源。
    ///     状态纹理（厚度/流速/细节）承载全部渲染所需数据，只需桥接一张贴图：
    ///     Godot 4.8 的 3D 空间材质无法直接采样 RenderingDevice 的 Texture2DRD（会报 invalid texture），
    ///     因此先把它画进一个 HDR 2D SubViewport（2D 路径支持 Texture2DRD），
    ///     再把 ViewportTexture 交给薄片的空间材质。
    ///     模拟每帧强制偶数个子步，当前状态最终总会回到 *_A 纹理，桥接纹理的 RID 始终不变。
    /// </summary>
    private void BuildRenderResources()
    {
        _stateRenderTexture = new Texture2Drd();
        _stateRenderTexture.TextureRdRid = _stateA;
        _stateViewport = CreateBridgeViewport("FogStateViewport", _stateRenderTexture, 0);

        _mistRenderTexture = new Texture2Drd();
        _mistRenderTexture.TextureRdRid = _mistA;
        _mistViewport = CreateBridgeViewport("FogMistViewport", _mistRenderTexture, 1);

        var shader = GD.Load<Shader>("res://addons/ground_fog/shaders/ground_fog_render.gdshader");
        _material = new ShaderMaterial { Shader = shader };
        _material.SetShaderParameter("fog_state", _stateViewport.GetTexture());
        _material.SetShaderParameter("fog_mist", _mistViewport.GetTexture());

        // Full-screen quad in clip space (skip_vertex_transform +
        // depth_test_disabled in the shader). Rendering a world-space box/plane
        // let hardware depth discard fog in front of tall pillars and characters;
        // the shader now handles all scene occlusion through depth_texture and
        // raymarches the world-space fog AABB per pixel.
        // The quad's vertices are emitted directly in clip space (skip_vertex_transform),
        // so its world-space position is meaningless for culling; the default 2x2 AABB
        // around the fog origin would get frustum-culled whenever the fog center is
        // off-screen (e.g. camera looking at the terrain zones away from the center).
        // Expand the cull margin so the full-screen pass is always submitted.
        _slabInstance = new MeshInstance3D
        {
            Name = "FogSlab",
            Mesh = new QuadMesh { Size = new Vector2(2.0f, 2.0f) },
            MaterialOverride = _material,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            ExtraCullMargin = 16384.0f,
            Visible = false
        };
        AddChild(_slabInstance);

        UpdateMaterialParameters();
        _renderBuilt = true;
    }

    private SubViewport CreateBridgeViewport(string viewportName, Texture2Drd source, int bridgeMode)
    {
        var viewport = new SubViewport
        {
            Name = viewportName,
            Size = new Vector2I(GridSize, GridSize),
            TransparentBg = false,
            Disable3D = true,
            GuiDisableInput = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            UseHdr2D = true
        };
        var bridge = new ShaderMaterial
        {
            Shader = GD.Load<Shader>("res://addons/ground_fog/shaders/ground_fog_bridge.gdshader")
        };
        bridge.SetShaderParameter("mode", bridgeMode);
        var rect = new TextureRect
        {
            Texture = source,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Material = bridge
        };
        rect.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        viewport.AddChild(rect);
        AddChild(viewport);
        return viewport;
    }

    public override void _Notification(int what)
    {
        if (what == NotificationPredelete)
            RenderingServer.CallOnRenderThread(Callable.From(() => TerminateGpu()));
    }

    public override void _Process(double delta)
    {
        if (!_renderBuilt)
        {
            if (!_gpuReady)
                return;
            BuildRenderResources();
        }

        if (_warmupFrames > 0)
            _warmupFrames--;

        if (!Enabled)
        {
            if (_slabInstance != null)
                _slabInstance.Visible = false;
            return;
        }

        if (_slabInstance != null)
            _slabInstance.Visible = _warmupFrames <= 0;

        var dt = (float)delta;
        _elapsedTime += dt;
        _groupRefreshTimer += dt;
        if (_groupRefreshTimer >= 1.0)
        {
            _groupRefreshTimer = 0.0;
            _RefreshGroups();
        }
        // Relocate the finite domain to follow the target before building the
        // fog-local snapshots, so obstacles/disturbances keep their world place.
        UpdateFollow();

        var obstacles = BuildObstacleSnapshot();
        var noFog = BuildNoFogSnapshot();
        UpdateMaterialParameters(obstacles);

        // Auto-registered bodies push the fog according to their own motion.
        UpdateBodies(dt);

        var snapshot = _pending.Count > 0 ? _pending.ToArray() : Array.Empty<Disturbance>();
        _pending.Clear();
        var reset = _resetRequested;
        _resetRequested = false;
        var time = (float)(_elapsedTime % 10000.0);
        // Only consume the relocation when the sim will actually dispatch this
        // frame (zero-delta frames early-out inside ExecuteSim).
        var shiftCells = Vector2I.Zero;
        if (dt > 1e-5f)
        {
            shiftCells = _pendingShiftCells;
            _pendingShiftCells = Vector2I.Zero;
        }

        RenderingServer.CallOnRenderThread(
            Callable.From(() => ExecuteSim(dt, time, snapshot, obstacles, noFog, reset, shiftCells)));
    }

    // ======================== 雾域跟随 ========================

    /// <summary>
    ///     Whole-cell domain relocation: when the follow target drifts beyond the
    ///     threshold, snap the node by an integer number of cells. The sim shader
    ///     re-samples its input textures with that cell offset (out[id] = in[id + shift]),
    ///     so simulated fog stays exactly where it was in world space, while the
    ///     newly exposed strips are seeded from the weather target.
    /// </summary>
    private void UpdateFollow()
    {
        if (FollowTarget == null || !IsInstanceValid(FollowTarget))
            return;

        var target = FollowTarget.GlobalPosition;
        var origin = GlobalPosition;
        var dx = target.X - origin.X;
        var dz = target.Z - origin.Z;
        var threshold = Mathf.Max(FollowThreshold, 0.01f);
        if (dx * dx + dz * dz < threshold * threshold)
            return;

        var cellX = DomainSize.X / Mathf.Max(GridSize, 1);
        var cellZ = DomainSize.Y / Mathf.Max(GridSize, 1);
        if (cellX <= 1e-6f || cellZ <= 1e-6f)
            return;

        var sx = Mathf.RoundToInt(dx / cellX);
        var sz = Mathf.RoundToInt(dz / cellZ);
        if (sx == 0 && sz == 0)
            return;

        GlobalPosition = new Vector3(origin.X + sx * cellX, origin.Y, origin.Z + sz * cellZ);
        _pendingShiftCells += new Vector2I(sx, sz);
    }

    // ======================== 物体自动推雾 ========================

    private void UpdateBodies(float dt)
    {
        if (_bodies.Count == 0 || dt <= 1e-5f)
            return;

        foreach (var st in _bodies)
        {
            if (st.Node == null || !IsInstanceValid(st.Node))
                continue;

            var p = st.Node.GlobalPosition;
            if (!st.HasPrev)
            {
                st.PrevPos = p;
                st.HasPrev = true;
                st.PrevVelY = 0.0f;
                continue;
            }

            var delta = p - st.PrevPos;
            var vel = new Vector2(delta.X, delta.Z) / dt;
            var vy = delta.Y / dt;
            st.PrevPos = p;
            if (vel.Length() > 12.0f)
            {
                // Teleport / scene switch: do not smear fog across the whole domain.
                st.PrevVelY = 0.0f;
                st.WasFalling = false;
                continue;
            }

            var world = new Vector2(p.X, p.Z);
            var speed = vel.Length();
            if (speed > st.MinSpeed)
            {
                DisplaceBody(world, vel, st.Radius, st.HalfLength, st.PushScale, st.ThinScale, st.BankFraction);

                // Alternating eddies left behind the moving body (Defold / AtSaturn swirls).
                if (st.EddySpin > 0.001f)
                {
                    st.EddyTimer += dt;
                    if (st.EddyTimer >= st.EddyInterval)
                    {
                        st.EddyTimer = 0.0;
                        st.EddySide = -st.EddySide;
                        var dir = vel / speed;
                        var perp = new Vector2(-dir.Y, dir.X);
                        var eddyPos = world - dir * (st.Radius * 0.75f) + perp * (st.EddySide * st.Radius * 0.55f);
                        var spin = st.EddySpin * (0.65f + 0.35f * Mathf.Min(speed, 2.0f) / 2.0f) * st.EddySide;
                        PushEddy(eddyPos, st.EddyRadius, spin);
                    }
                }
            }
            else
            {
                st.EddyTimer = Mathf.Min(st.EddyTimer, st.EddyInterval);
            }

            // Take-off and landing puffs (jump gathers mist at the feet, landing puffs it out).
            if (st.WasFalling && vy > -0.25f && vy < 0.8f)
            {
                Puff(world, st.Radius * 2.6f, st.LandingPuff, 1.1f);
                st.WasFalling = false;
            }
            if (vy < -0.8f)
                st.WasFalling = true;
            if (st.PrevVelY <= 0.3f && vy > 0.8f)
                Puff(world, st.Radius * 2.0f, st.JumpPuff, 0.0f);
            st.PrevVelY = vy;
        }
    }

    // ======================== GPU 资源 ========================

    private void InitializeGpu()
    {
        _device = RenderingServer.GetRenderingDevice();
        if (_device == null)
        {
            GD.PushError("GroundFog: RenderingDevice is not available.");
            return;
        }

        _initShader = CreateShader("res://addons/ground_fog/shaders/ground_fog_init.glsl");
        _initPipeline = _device.ComputePipelineCreate(_initShader);
        _simShader = CreateShader("res://addons/ground_fog/shaders/ground_fog_sim.glsl");
        _simPipeline = _device.ComputePipelineCreate(_simShader);

        var format = new RDTextureFormat
        {
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            TextureType = RenderingDevice.TextureType.Type2D,
            Width = (uint)GridSize,
            Height = (uint)GridSize,
            Mipmaps = 1,
            UsageBits =
                RenderingDevice.TextureUsageBits.SamplingBit |
                RenderingDevice.TextureUsageBits.StorageBit |
                RenderingDevice.TextureUsageBits.ColorAttachmentBit |
                RenderingDevice.TextureUsageBits.CanCopyToBit |
                RenderingDevice.TextureUsageBits.CanUpdateBit
        };

        _stateA = CreateTexture(format);
        _stateB = CreateTexture(format);
        _noise0A = CreateTexture(format);
        _noise0B = CreateTexture(format);
        _noise1A = CreateTexture(format);
        _noise1B = CreateTexture(format);
        _mistA = CreateTexture(format);
        _mistB = CreateTexture(format);

        var samplerState = new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge
        };
        _sampler = _device.SamplerCreate(samplerState);

        _disturbBuffer = _device.StorageBufferCreate((uint)(MaxDisturbances * DisturbanceStride));
        _obstacleBuffer = _device.StorageBufferCreate((uint)(MaxObstacles * ObstacleStride));
        _noFogBuffer = _device.StorageBufferCreate((uint)(MaxNoFogRegions * NoFogStride));

        RunInitGpu(0.0f);
        _initializedGpu = true;
        _gpuReady = true;
    }

    private Rid CreateShader(string path)
    {
        var shaderFile = GD.Load<RDShaderFile>(path);
        if (shaderFile == null)
        {
            GD.PushError($"GroundFog: failed to load shader {path}");
            return new Rid();
        }

        return _device.ShaderCreateFromSpirV(shaderFile.GetSpirV());
    }

    private Rid CreateTexture(RDTextureFormat format)
    {
        var rid = _device.TextureCreate(format, new RDTextureView());
        _device.TextureClear(rid, new Color(0, 0, 0, 0), 0, 1, 0, 1);
        return rid;
    }

    private void TerminateGpu()
    {
        if (_device == null)
            return;

        foreach (var kvp in _setCache)
            if (kvp.Value.IsValid)
                _device.FreeRid(kvp.Value);
        _setCache.Clear();

        _sampler = FreeRid(_sampler);
        _disturbBuffer = FreeRid(_disturbBuffer);
        _obstacleBuffer = FreeRid(_obstacleBuffer);
        _noFogBuffer = FreeRid(_noFogBuffer);
        _stateA = FreeRid(_stateA);
        _stateB = FreeRid(_stateB);
        _noise0A = FreeRid(_noise0A);
        _noise0B = FreeRid(_noise0B);
        _noise1A = FreeRid(_noise1A);
        _noise1B = FreeRid(_noise1B);
        _mistA = FreeRid(_mistA);
        _mistB = FreeRid(_mistB);

        if (_initPipeline.IsValid)
        {
            _initPipeline = FreeRid(_initPipeline);
            _initShader = FreeRid(_initShader);
        }

        if (_simPipeline.IsValid)
        {
            _simPipeline = FreeRid(_simPipeline);
            _simShader = FreeRid(_simShader);
        }

        _initializedGpu = false;
        _gpuReady = false;
        _device = null;
    }

    private Rid FreeRid(Rid rid)
    {
        if (rid.IsValid && _device != null)
            _device.FreeRid(rid);
        return new Rid();
    }

    // ======================== 计算调度 ========================

    private void RunInitGpu(float time)
    {
        _stateCur = _stateA;
        _stateOther = _stateB;
        _noise0Cur = _noise0A;
        _noise0Other = _noise0B;
        _noise1Cur = _noise1A;
        _noise1Other = _noise1B;
        _mistCur = _mistA;
        _mistOther = _mistB;

        BuildParams(0.0f, time, 0, 0.0f, 0, 0, Vector2I.Zero);
        _setScratch[0] = GetImageSet(_initShader, _stateA, 0);
        _setScratch[1] = GetImageSet(_initShader, _noise0A, 1);
        _setScratch[2] = GetImageSet(_initShader, _noise1A, 2);
        _setScratch[3] = GetImageSet(_initShader, _mistA, 3);
        Dispatch(_initPipeline, 4);
    }

    private void ExecuteSim(float dt, float time, Disturbance[] disturbances, ObstacleBox[] obstacles,
        NoFogBox[] noFog, bool reset, Vector2I shiftCells)
    {
        if (!_initializedGpu || _device == null || !_stateCur.IsValid)
            return;

        if (reset)
            RunInitGpu(time);

        var count = Math.Min(disturbances.Length, MaxDisturbances);
        if (count > 0)
        {
            PackDisturbances(disturbances, count);
            _device.BufferUpdate(_disturbBuffer, 0, (uint)(count * DisturbanceStride), _disturbBytes);
        }

        var obstacleCount = Math.Min(obstacles.Length, MaxObstacles);
        if (obstacleCount > 0)
        {
            PackObstacles(obstacles, obstacleCount);
            _device.BufferUpdate(_obstacleBuffer, 0, (uint)(obstacleCount * ObstacleStride), _obstacleBytes);
        }

        var noFogCount = Math.Min(noFog.Length, MaxNoFogRegions);
        if (noFogCount > 0)
        {
            PackNoFog(noFog, noFogCount);
            _device.BufferUpdate(_noFogBuffer, 0, (uint)(noFogCount * NoFogStride), _noFogBytes);
        }

        var safeDt = Mathf.Clamp(dt, 0.0f, 0.05f);
        if (safeDt <= 1e-5f)
            return;

        // CFL guard: keep the explicit scheme stable for the current gravity,
        // thickness and speed cap; minimum 2 substeps keeps ping-pong on *_A.
        var cell = Mathf.Min(DomainSize.X, DomainSize.Y) / Mathf.Max(GridSize, 1);
        var waveSpeed = Mathf.Sqrt(Mathf.Max(Gravity, 0.01f) * Mathf.Max(MaxThickness, 0.01f)) + Mathf.Max(MaxSpeed, 0.1f);
        var cflDt = Mathf.Max(0.45f * cell / waveSpeed, 1e-4f);
        var substeps = Mathf.Clamp(Mathf.CeilToInt(safeDt / cflDt), 1, 4);
        // Keep the substep count even so ping-pong textures always end on the A side;
        // the material then samples one fixed Texture2DRD RID and never needs invalidation.
        if ((substeps & 1) != 0)
            substeps++;
        if (substeps > 4)
            substeps = 4;
        var dtSub = safeDt / substeps;

        // Disturbance impulses are physical per-second quantities. Scaling by
        // dt (relative to a 30 Hz reference) keeps push/eddy strength and
        // thinning rate identical across frame rates and substep counts.
        var frameWeight = 30.0f * safeDt / substeps;
        for (var step = 0; step < substeps; step++)
        {
            // The cell relocation is applied once, by the first substep.
            BuildParams(dtSub, time, count, frameWeight, obstacleCount, noFogCount,
                step == 0 ? shiftCells : Vector2I.Zero);

            _setScratch[0] = GetSamplerSet(_simShader, _stateCur, 0);
            _setScratch[1] = GetSamplerSet(_simShader, _noise0Cur, 1);
            _setScratch[2] = GetSamplerSet(_simShader, _noise1Cur, 2);
            _setScratch[3] = GetImageSet(_simShader, _stateOther, 3);
            _setScratch[4] = GetImageSet(_simShader, _noise0Other, 4);
            _setScratch[5] = GetImageSet(_simShader, _noise1Other, 5);
            _setScratch[6] = GetStorageSet(_simShader, _disturbBuffer, 6);
            _setScratch[7] = GetStorageSet(_simShader, _obstacleBuffer, 7);
            _setScratch[8] = GetSamplerSet(_simShader, _mistCur, 8);
            _setScratch[9] = GetImageSet(_simShader, _mistOther, 9);
            _setScratch[10] = GetStorageSet(_simShader, _noFogBuffer, 10);

            Dispatch(_simPipeline, 11);

            (_stateCur, _stateOther) = (_stateOther, _stateCur);
            (_noise0Cur, _noise0Other) = (_noise0Other, _noise0Cur);
            (_noise1Cur, _noise1Other) = (_noise1Other, _noise1Cur);
            (_mistCur, _mistOther) = (_mistOther, _mistCur);
        }
    }

    private void Dispatch(Rid pipeline, int setCount)
    {
        var computeList = _device.ComputeListBegin();
        _device.ComputeListBindComputePipeline(computeList, pipeline);
        for (var i = 0; i < setCount; i++)
            _device.ComputeListBindUniformSet(computeList, _setScratch[i], (uint)i);
        _device.ComputeListSetPushConstant(computeList, _pushData, ParamBytes);
        var groups = (uint)((GridSize + 7) / 8);
        _device.ComputeListDispatch(computeList, groups, groups, 1);
        _device.ComputeListEnd();
    }

    // ======================== Uniform Set 缓存 ========================

    private Rid GetSamplerSet(Rid shader, Rid texture, uint set)
    {
        var key = (shader.Id, texture.Id, set, 1);
        if (_setCache.TryGetValue(key, out var cached))
            return cached;

        var uniform = new RDUniform
        {
            UniformType = RenderingDevice.UniformType.SamplerWithTexture,
            Binding = 0
        };
        uniform.AddId(_sampler);
        uniform.AddId(texture);
        var rid = _device.UniformSetCreate([uniform], shader, set);
        _setCache[key] = rid;
        return rid;
    }

    private Rid GetImageSet(Rid shader, Rid texture, uint set)
    {
        var key = (shader.Id, texture.Id, set, 2);
        if (_setCache.TryGetValue(key, out var cached))
            return cached;

        var uniform = new RDUniform
        {
            UniformType = RenderingDevice.UniformType.Image,
            Binding = 0
        };
        uniform.AddId(texture);
        var rid = _device.UniformSetCreate([uniform], shader, set);
        _setCache[key] = rid;
        return rid;
    }

    private Rid GetStorageSet(Rid shader, Rid buffer, uint set)
    {
        var key = (shader.Id, buffer.Id, set, 3);
        if (_setCache.TryGetValue(key, out var cached))
            return cached;

        var uniform = new RDUniform
        {
            UniformType = RenderingDevice.UniformType.StorageBuffer,
            Binding = 0
        };
        uniform.AddId(buffer);
        var rid = _device.UniformSetCreate([uniform], shader, set);
        _setCache[key] = rid;
        return rid;
    }

    // ======================== 参数打包 ========================

    private void PackDisturbances(Disturbance[] source, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var d = source[i];
            var offset = i * DisturbanceStride;
            PutFloat(_disturbBytes, offset + 0, d.P0.X);
            PutFloat(_disturbBytes, offset + 4, d.P0.Y);
            PutFloat(_disturbBytes, offset + 8, d.P1.X);
            PutFloat(_disturbBytes, offset + 12, d.P1.Y);
            PutFloat(_disturbBytes, offset + 16, d.Radius0);
            PutFloat(_disturbBytes, offset + 20, d.Radius1);
            PutFloat(_disturbBytes, offset + 24, d.Strength);
            PutFloat(_disturbBytes, offset + 28, d.ThicknessRate);
            PutFloat(_disturbBytes, offset + 32, d.Direction.X);
            PutFloat(_disturbBytes, offset + 36, d.Direction.Y);
            PutFloat(_disturbBytes, offset + 40, d.NoiseAmount);
            PutFloat(_disturbBytes, offset + 44, d.Spin);
            PutFloat(_disturbBytes, offset + 48, d.ArcCos);
            PutFloat(_disturbBytes, offset + 52, d.Bank);
            PutFloat(_disturbBytes, offset + 56, 0.0f);
            PutFloat(_disturbBytes, offset + 60, 0.0f);
        }
    }

    private void PackObstacles(ObstacleBox[] source, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var o = source[i];
            var offset = i * ObstacleStride;
            PutFloat(_obstacleBytes, offset + 0, o.Center.X);
            PutFloat(_obstacleBytes, offset + 4, o.Center.Y);
            PutFloat(_obstacleBytes, offset + 8, o.Half.X);
            PutFloat(_obstacleBytes, offset + 12, o.Half.Y);
        }
    }

    private void PackNoFog(NoFogBox[] source, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var o = source[i];
            var offset = i * NoFogStride;
            PutFloat(_noFogBytes, offset + 0, o.Center.X);
            PutFloat(_noFogBytes, offset + 4, o.Center.Y);
            PutFloat(_noFogBytes, offset + 8, o.Half.X);
            PutFloat(_noFogBytes, offset + 12, o.Half.Y);
        }
    }

    /// <summary>
    ///     Collect no-fog regions: every Area3D in group "ground_fog_no_fog" whose
    ///     CollisionShape3D children intersect the fog layer, projected to a world XZ
    ///     box. The simulation fades thickness (and dye) to zero inside and feathers
    ///     the edge over a soft band; removing the area lets fog refill normally.
    /// </summary>
    private NoFogBox[] BuildNoFogSnapshot()
    {
        if (_noFogAreas.Count == 0)
            return Array.Empty<NoFogBox>();

        var center = new Vector2(GlobalPosition.X, GlobalPosition.Z);
        var list = new List<NoFogBox>(_noFogAreas.Count);
        foreach (var area in _noFogAreas)
        {
            if (area == null || !IsInstanceValid(area) || !area.Monitoring)
                continue;

            foreach (var child in area.GetChildren())
            {
                if (child is not CollisionShape3D cs)
                    continue;
                var shape = cs.Shape;
                if (shape == null)
                    continue;

                Vector3 half;
                switch (shape)
                {
                    case BoxShape3D box:
                        half = box.Size * 0.5f;
                        break;
                    case SphereShape3D sphere:
                        half = Vector3.One * sphere.Radius;
                        break;
                    case CylinderShape3D cylinder:
                        half = new Vector3(cylinder.Radius, cylinder.Height * 0.5f, cylinder.Radius);
                        break;
                    case CapsuleShape3D capsule:
                        half = new Vector3(capsule.Radius, capsule.Height * 0.5f, capsule.Radius);
                        break;
                    default:
                        continue;
                }

                var xf = cs.GlobalTransform;
                var minX = float.MaxValue;
                var minZ = float.MaxValue;
                var maxX = float.MinValue;
                var maxZ = float.MinValue;
                var minY = float.MaxValue;
                var maxY = float.MinValue;
                for (var c = 0; c < 8; c++)
                {
                    var local = new Vector3(
                        (c & 1) != 0 ? half.X : -half.X,
                        (c & 2) != 0 ? half.Y : -half.Y,
                        (c & 4) != 0 ? half.Z : -half.Z);
                    var w = xf * local;
                    minX = Mathf.Min(minX, w.X);
                    maxX = Mathf.Max(maxX, w.X);
                    minZ = Mathf.Min(minZ, w.Z);
                    maxZ = Mathf.Max(maxZ, w.Z);
                    minY = Mathf.Min(minY, w.Y);
                    maxY = Mathf.Max(maxY, w.Y);
                }

                // A no-fog volume only matters if it actually overlaps the fog layer.
                if (maxY <= GlobalPosition.Y + _terrainMin + 0.01f ||
                    minY >= GlobalPosition.Y + _terrainMax + RenderLayerHeight + 0.02f)
                    continue;

                var boxHalf = new Vector2((maxX - minX) * 0.5f, (maxZ - minZ) * 0.5f);
                if (boxHalf.X < 0.02f || boxHalf.Y < 0.02f)
                    continue;
                list.Add(new NoFogBox
                {
                    Center = new Vector2((minX + maxX) * 0.5f, (minZ + maxZ) * 0.5f) - center,
                    Half = boxHalf
                });
                if (list.Count >= MaxNoFogRegions)
                    return list.ToArray();
            }
        }

        return list.Count > 0 ? list.ToArray() : Array.Empty<NoFogBox>();
    }

    private ObstacleBox[] BuildObstacleSnapshot()
    {
        if (_obstacles.Count == 0)
            return Array.Empty<ObstacleBox>();

        var center = new Vector2(GlobalPosition.X, GlobalPosition.Z);
        var list = new List<ObstacleBox>(_obstacles.Count);
        foreach (var vi in _obstacles)
        {
            if (vi == null || !IsInstanceValid(vi))
                continue;

            var aabb = vi.GetAabb();
            var xf = vi.GlobalTransform;
            var minX = float.MaxValue;
            var minZ = float.MaxValue;
            var maxX = float.MinValue;
            var maxZ = float.MinValue;
            var minY = float.MaxValue;
            var maxY = float.MinValue;
            for (var c = 0; c < 8; c++)
            {
                var local = aabb.Position + new Vector3(
                    (c & 1) != 0 ? aabb.Size.X : 0.0f,
                    (c & 2) != 0 ? aabb.Size.Y : 0.0f,
                    (c & 4) != 0 ? aabb.Size.Z : 0.0f);
                var w = xf * local;
                minX = Mathf.Min(minX, w.X);
                maxX = Mathf.Max(maxX, w.X);
                minZ = Mathf.Min(minZ, w.Z);
                maxZ = Mathf.Max(maxZ, w.Z);
                minY = Mathf.Min(minY, w.Y);
                maxY = Mathf.Max(maxY, w.Y);
            }

            // Only obstacles that actually intersect the fog layer block it;
            // otherwise floating/high objects punch phantom holes in the ground fog.
            if (maxY <= GlobalPosition.Y + _terrainMin + 0.01f ||
                minY >= GlobalPosition.Y + _terrainMax + RenderLayerHeight + 0.02f)
                continue;

            var half = new Vector2((maxX - minX) * 0.5f, (maxZ - minZ) * 0.5f);
            if (half.X < 0.02f || half.Y < 0.02f)
                continue;
            var boxCenter = new Vector2((minX + maxX) * 0.5f, (minZ + maxZ) * 0.5f) - center;
            list.Add(new ObstacleBox { Center = boxCenter, Half = half });
            if (list.Count >= MaxObstacles)
                break;
        }

        return list.Count > 0 ? list.ToArray() : Array.Empty<ObstacleBox>();
    }

    private void BuildParams(float dtSub, float time, int disturbCount, float frameWeight, int obstacleCount,
        int noFogCount, Vector2I shiftCells)
    {
        WriteVec4(0, GridSize, GridSize, DomainSize.X, DomainSize.Y);
        WriteVec4(16, BaseThickness, Mathf.Min(MaxThickness, LayerHeight), dtSub, time);
        WriteVec4(32, Gravity, Drag, Viscosity, HeightDiffusion);
        WriteVec4(48, Mathf.Max(RefillTime, 0.1f), WindX, WindZ, WeatherScale);
        WriteVec4(64, WeatherAmount, WeatherSpeed, NoiseScale, disturbCount);
        WriteVec4(80, Mathf.Max(NoiseResetInterval, 0.1f), Mathf.Max(NoiseFadeDuration, 0.01f),
            frameWeight, Mathf.Max(MaxSpeed, 0.1f));
        // Godot caps push constants at 128 bytes, so the two relocation cells
        // share the reserved slots of the solids and mist vectors.
        WriteVec4(96, obstacleCount, Vorticity, noFogCount, shiftCells.X);
        WriteVec4(112, Turbulence, Mathf.Max(DyeSeedTime, 0.5f), shiftCells.Y, 0.0f);
    }

    private void WriteVec4(int offset, float x, float y, float z, float w)
    {
        PutFloat(_pushData, offset + 0, x);
        PutFloat(_pushData, offset + 4, y);
        PutFloat(_pushData, offset + 8, z);
        PutFloat(_pushData, offset + 12, w);
    }

    private static void PutFloat(byte[] buffer, int offset, float value)
    {
        MemoryMarshal.Write(buffer.AsSpan(offset, 4), in value);
    }

    // ======================== 渲染参数 ========================

    private void UpdateMaterialParameters(ObstacleBox[] obstacles = null)
    {
        if (_material == null)
            return;

        var sunDir = SunDirection.Normalized();
        if (sunDir.LengthSquared() < 1e-6f)
            sunDir = Vector3.Up;
        var sunColor = new Vector3(SunColor.R, SunColor.G, SunColor.B);

        if (SunLight != null && IsInstanceValid(SunLight))
        {
            sunDir = SunLight.GlobalTransform.Basis.Z.Normalized();
            var c = SunLight.LightColor;
            var e = SunLight.LightEnergy;
            sunColor = new Vector3(c.R * e, c.G * e, c.B * e);
        }

        _material.SetShaderParameter("domain_size", DomainSize);
        _material.SetShaderParameter("domain_center", GlobalPosition);
        // Ray-march range and plane position share the exact same layer height.
        _material.SetShaderParameter("layer_height", RenderLayerHeight);
        _material.SetShaderParameter("ground_y", GlobalPosition.Y);
        _material.SetShaderParameter("step_count", Mathf.Clamp(StepCount, 1, 64));
        _material.SetShaderParameter("top_softness", Mathf.Clamp(TopSoftness, 0.0f, 1.0f));
        _material.SetShaderParameter("top_curve", Mathf.Clamp(TopCurve, 0.5f, 3.0f));
        _material.SetShaderParameter("extinction", Mathf.Max(Extinction, 0.0f));
        _material.SetShaderParameter("fog_color", new Vector3(FogColor.R, FogColor.G, FogColor.B));
        _material.SetShaderParameter("ambient_color", new Vector3(AmbientColor.R, AmbientColor.G, AmbientColor.B));
        _material.SetShaderParameter("sun_dir", sunDir);
        _material.SetShaderParameter("sun_color", sunColor);
        _material.SetShaderParameter("shadow_strength", Mathf.Clamp(ShadowStrength, 0.0f, 1.0f));
        _material.SetShaderParameter("shadow_distance", Mathf.Max(ShadowDistance, 0.01f));
        _material.SetShaderParameter("noise_strength", Mathf.Clamp(NoiseStrength, 0.0f, 1.0f));
        _material.SetShaderParameter("layer_shear", Mathf.Max(LayerShear, 0.0f));
        _material.SetShaderParameter("dye_contrast", Mathf.Max(DyeContrast, 0.0f));
        _material.SetShaderParameter("wisp_strength", Mathf.Clamp(WispStrength, 0.0f, 1.0f));
        _material.SetShaderParameter("wisp_scale", Mathf.Max(WispScale, 0.2f));
        _material.SetShaderParameter("jitter_strength", Mathf.Clamp(JitterStrength, 0.0f, 1.0f));
        _material.SetShaderParameter("phase_g", Mathf.Clamp(PhaseG, 0.0f, 0.9f));
        _material.SetShaderParameter("light_scale", Mathf.Max(LightScale, 0.05f));
        _material.SetShaderParameter("soft_distance", Mathf.Max(SoftDistance, 0.001f));
        UpdateTerrainParameters();

        Array.Clear(_pointPositions, 0, _pointPositions.Length);
        Array.Clear(_pointColors, 0, _pointColors.Length);
        var lightCount = 0;
        for (var i = 0; i < _pointLights.Count && lightCount < MaxPointLights; i++)
        {
            var light = _pointLights[i];
            if (light == null || !IsInstanceValid(light))
                continue;
            var p = light.GlobalPosition;
            _pointPositions[lightCount] = new Vector4(p.X, p.Y, p.Z, light.OmniRange);
            var c = light.LightColor;
            var e = light.LightEnergy;
            _pointColors[lightCount] = new Vector4(c.R * e, c.G * e, c.B * e, 1.0f);
            lightCount++;
        }

        _material.SetShaderParameter("point_positions", _pointPositions);
        _material.SetShaderParameter("point_colors", _pointColors);
        _material.SetShaderParameter("point_count", lightCount);

        Array.Clear(_renderObstacleBoxes, 0, _renderObstacleBoxes.Length);
        var obstacleCount = 0;
        if (obstacles != null)
        {
            for (var i = 0; i < obstacles.Length && obstacleCount < _renderObstacleBoxes.Length; i++)
            {
                _renderObstacleBoxes[obstacleCount++] = new Vector4(
                    obstacles[i].Center.X, obstacles[i].Center.Y, obstacles[i].Half.X, obstacles[i].Half.Y);
            }
        }
        _material.SetShaderParameter("obstacle_boxes", _renderObstacleBoxes);
        _material.SetShaderParameter("obstacle_count", obstacleCount);
    }

    // ======================== 地形高度 ========================

    /// <summary>
    ///     把高度图与其高度范围同步到渲染材质。高度图只在引用变化时读一次像素求 R 范围，
    ///     每帧只写 uniform；未指定高度图时关闭地形采样（shader 走常量 ground_y）。
    /// </summary>
    private void UpdateTerrainParameters()
    {
        var tex = TerrainHeightMap;
        var enabled = tex != null && IsInstanceValid(tex);
        if (!ReferenceEquals(tex, _terrainTracked) || !_terrainRangeValid)
        {
            _terrainTracked = tex;
            _terrainMinR = 0.0f;
            _terrainMaxR = 1.0f;
            if (enabled)
            {
                var img = tex.GetImage();
                if (img != null && !img.IsEmpty())
                {
                    if (img.IsCompressed())
                        img.Decompress();
                    img.Resize(64, 64, Image.Interpolation.Bilinear);
                    var minR = float.MaxValue;
                    var maxR = float.MinValue;
                    for (var y = 0; y < img.GetHeight(); y++)
                    {
                        for (var x = 0; x < img.GetWidth(); x++)
                        {
                            var r = img.GetPixel(x, y).R;
                            minR = Mathf.Min(minR, r);
                            maxR = Mathf.Max(maxR, r);
                        }
                    }
                    if (minR <= maxR)
                    {
                        _terrainMinR = minR;
                        _terrainMaxR = maxR;
                    }
                }
            }
            _terrainRangeValid = true;
        }

        Texture2D bound = tex;
        if (!enabled)
        {
            if (_terrainFallback == null)
            {
                var white = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
                white.Fill(Colors.White);
                _terrainFallback = ImageTexture.CreateFromImage(white);
            }
            bound = _terrainFallback;
        }

        var a = TerrainHeightOffset + _terrainMinR * TerrainHeightScale;
        var b = TerrainHeightOffset + _terrainMaxR * TerrainHeightScale;
        _terrainMin = Mathf.Min(a, b);
        _terrainMax = Mathf.Max(a, b);

        _material.SetShaderParameter("terrain_height", bound);
        _material.SetShaderParameter("terrain_params",
            new Vector4(TerrainHeightOffset, TerrainHeightScale, enabled ? 1.0f : 0.0f, 0.0f));
        _material.SetShaderParameter("terrain_range", new Vector2(_terrainMin, _terrainMax));
    }
}
