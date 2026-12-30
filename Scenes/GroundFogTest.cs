using Godot;
using GroundFogSim;

namespace Tests;

/// <summary>
///     GroundFog 的 3D 测试场景：夜间场地、柱子/箱子（障碍）、灯笼点光、一个沿李萨如轨迹移动
///     并定期跳跃/挥砍/回旋踢的胶囊，以及一门定时开炮的炮台。
///     胶囊通过 ground_fog_bodies 分组自动推雾、留涡旋、起跳聚雾、落地扬雾；
///     炮弹每帧留下细通道并在落点爆炸；柱子与箱子通过 ground_fog_obstacles 分组挡住雾流。
///
///     本场景还带一张 32×32m 的"综合地形测试地图"（单张高度图，覆盖整个雾域）：
///     全图基准地面 0.8m，单一 TerrainHeightScale = 1.5（R = 高度 / 1.5），分区布置
///     中心噪声丘陵（交互区）、西缓坡、西北台地陡崖、北山脊鞍部、东北角 1.5m 压力陡崖、
///     东 4 级梯田、南碗形盆地。地形始终开启，对象按地形高度落地；数字键 0..7（或 CLI --view=N）
///     切换相机预设，便于逐区录制对比。
/// </summary>
public partial class GroundFogTest : Node3D
{
	[Export] public GroundFog Fog;
	[Export] public Node3D Runner;
	[Export] public Node3D Cannon;
	[Export] public MeshInstance3D Bolt;
	[Export] public Camera3D OrbitCamera;
	[Export] public Label InfoLabel;

	private static readonly Vector2 CannonTarget = new(4.6f, -1.3f);
	private const float BoltSpeed = 9.0f;
	private const float BoltHeight = 0.62f;

	// ------------------------ 综合地形常量 ------------------------

	/// <summary>地形覆盖的 XZ 范围（与雾域 DomainSize 一致，单位米）。</summary>
	private const float TerrainExtent = 32.0f;
	private const float TerrainHalf = TerrainExtent * 0.5f;

	/// <summary>整张图唯一的 TerrainHeightScale：世界高度 = R * 1.5（Offset = 0）。</summary>
	private const float TerrainScale = 1.5f;

	/// <summary>全图基准地面高度（相对 GroundFog 节点 Y）；南盆地在基准面上下凹到 0。</summary>
	private const float TerrainBase = 0.8f;

	private const int TerrainImageSize = 512;
	private const int TerrainMeshCells = 128;

	private ImageTexture _terrainTexture;
	private MeshInstance3D _terrainMesh;

	private float _yaw = 0.45f;
	private float _pitch = 0.14f;
	private float _distance = 8.6f;
	private Vector3 _camTarget = new(0.0f, 0.55f, 0.0f);
	private int _viewIndex = 1;
	private bool _userControlled;
	private bool _dragging;
	private bool _paused;
	private double _time;
	private double _hudTimer;
	private double _slashTimer = 1.2;
	private double _kickTimer = 2.6;
	private double _blastTimer = 5.0;
	private double _jumpTimer = 2.2;
	private double _fireTimer = 1.8;
	private bool _jumpActive;
	private float _jumpTime;
	private const float JumpDuration = 0.48f;
	private const float JumpHeight = 0.60f;
	private Vector2 _faceDir = new(1.0f, 0.0f);
	private OmniLight3D _lanternLight;
	private float _lanternBaseEnergy;

	private bool _boltActive;
	private Vector2 _boltPos;
	private Vector2 _boltDir;
	private float _boltTravel;
	private float _boltDistance;

	/// <summary>相机视角预设：target 为地面上的 XZ 与相对地面的抬高量。</summary>
	private readonly struct ViewPreset
	{
		public readonly string Name;
		public readonly float X;
		public readonly float Z;
		public readonly float Lift;
		public readonly float Yaw;
		public readonly float Pitch;
		public readonly float Distance;

		public ViewPreset(string name, float x, float z, float lift, float yaw, float pitch, float distance)
		{
			Name = name;
			X = x;
			Z = z;
			Lift = lift;
			Yaw = yaw;
			Pitch = pitch;
			Distance = distance;
		}
	}

	// 0 = 全景俯视；1..7 对应各分区（1 中心交互区为默认）。
	private static readonly ViewPreset[] Views =
	{
		new("Overview", 0.0f, 0.0f, 0.35f, 0.45f, 0.92f, 24.0f),
		new("Center hills", 0.0f, 0.0f, 0.55f, 0.45f, 0.14f, 8.6f),
		new("West slope", -11.5f, 0.0f, 0.35f, 0.10f, 0.28f, 10.5f),
		new("NW plateau cliff", -9.0f, -8.6f, 1.00f, 0.12f, 0.36f, 11.5f),
		new("North ridge & saddle", 2.5f, -11.8f, 0.90f, 0.0f, 0.34f, 12.5f),
		new("NE stress cliff", 12.7f, -11.8f, 0.60f, -0.62f, 0.40f, 11.5f),
		new("East terraces", 11.6f, 0.0f, 0.70f, 0.12f, 0.32f, 9.5f),
		new("South basin", 0.0f, 10.4f, 0.10f, 3.05f, 0.78f, 10.5f),
	};

	/// <summary>是否暂停模拟与交互时间线（P 键与参数面板的暂停按钮共用）。</summary>
	public bool Paused
	{
		get => _paused;
		set
		{
			_paused = value;
			if (Fog != null)
				Fog.Enabled = !_paused;
		}
	}

	/// <summary>相机是否自动环绕；关闭后由鼠标拖拽/视角预设接管。</summary>
	public bool AutoOrbit
	{
		get => !_userControlled;
		set => _userControlled = !value;
	}

	/// <summary>清空雾场并把演示时间线拨回起点（R 键与参数面板的重置按钮共用）。</summary>
	public void ResetDemo()
	{
		Fog?.ClearFog();
		_slashTimer = 1.2;
		_kickTimer = 2.6;
		_blastTimer = 5.0;
		_jumpTimer = 2.2;
		_fireTimer = 1.8;
		_boltActive = false;
		if (Bolt != null)
			Bolt.Visible = false;
	}

	public override void _Ready()
	{
		SetupTerrain();
		LandObjects();

		if (GetNodeOrNull<DirectionalLight3D>("Sun") is { } sun)
			sun.RotationDegrees = new Vector3(-52.0f, -36.0f, 0.0f);

		if (Cannon != null)
			Cannon.LookAt(new Vector3(CannonTarget.X, Cannon.GlobalPosition.Y, CannonTarget.Y), Vector3.Up);

		if (GetNodeOrNull<OmniLight3D>("Lantern/LanternLight") is { } lantern)
		{
			_lanternLight = lantern;
			_lanternBaseEnergy = lantern.LightEnergy;
		}

		if (Bolt != null)
			Bolt.Visible = false;

		// 默认中心交互视角；无 CLI 时沿用原来的自动环绕。
		ApplyView(1, false);

		var cliView = ParseViewArg();
		if (cliView >= 0)
			ApplyView(cliView, true);

		SeedPushes();
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		switch (@event)
		{
			case InputEventMouseButton mouse:
				if (mouse.ButtonIndex == MouseButton.Left)
				{
					_dragging = mouse.Pressed;
					if (mouse.Pressed)
						_userControlled = true;
				}
				else if (mouse.ButtonIndex == MouseButton.Right && mouse.Pressed)
				{
					PushAtScreen(mouse.Position, 2.1f, 2.8f);
				}
				else if (mouse.ButtonIndex == MouseButton.WheelUp && mouse.Pressed)
				{
					_distance = Mathf.Clamp(_distance - 0.45f, 5.5f, 26.0f);
				}
				else if (mouse.ButtonIndex == MouseButton.WheelDown && mouse.Pressed)
				{
					_distance = Mathf.Clamp(_distance + 0.45f, 5.5f, 26.0f);
				}
				break;

			case InputEventMouseMotion motion when _dragging:
				_yaw -= motion.Relative.X * 0.005f;
				_pitch = Mathf.Clamp(_pitch + motion.Relative.Y * 0.005f, 0.06f, 1.12f);
				break;

			case InputEventKey { Pressed: true, Echo: false } key:
				switch (key.Keycode)
				{
					case Key.Space:
						PushAtScreen(GetViewport().GetMousePosition(), 2.1f, 2.8f);
						break;
					case Key.E:
						if (Fog != null)
							Fog.Push(new Vector2(0.3f, 0.2f), 3.0f, 3.4f, 0.9f, default, 0.85f, 0.35f);
						break;
					case Key.F:
						FireBolt();
						break;
					case Key.R:
						ResetDemo();
						break;
					case Key.P:
						Paused = !Paused;
						break;
					case Key.Key0:
					case Key.Key1:
					case Key.Key2:
					case Key.Key3:
					case Key.Key4:
					case Key.Key5:
					case Key.Key6:
					case Key.Key7:
						ApplyView((int)key.Keycode - (int)Key.Key0, true);
						break;
				}
				break;
		}
	}

	public override void _Process(double delta)
	{
		var dt = _paused ? 0.0 : delta;
		if (!_paused)
			_time += delta;

		if (!_paused)
			UpdateLantern((float)_time);

		if (Fog != null && Fog.Enabled && !_paused)
		{
			var t = (float)_time;
			var x = 2.55f * Mathf.Sin(t * 0.55f);
			var z = 1.70f * Mathf.Sin(t * 0.85f + 0.5f);
			var xz = new Vector2(x, z);

			var dx = Mathf.Cos(t * 0.55f) * 2.55f * 0.55f;
			var dz = Mathf.Cos(t * 0.85f + 0.5f) * 1.70f * 0.85f;
			var motion = new Vector2(dx, dz);
			if (motion.LengthSquared() > 0.09f)
				_faceDir = motion.Normalized();

			// --- Jump arc (take-off / landing puffs are produced by GroundFog bodies) ---
			var yOffset = 0.0f;
			if (_jumpActive)
			{
				_jumpTime += (float)dt;
				var u = _jumpTime / JumpDuration;
				if (u >= 1.0f)
				{
					_jumpActive = false;
					_jumpTime = 0.0f;
				}
				else
				{
					yOffset = JumpHeight * Mathf.Sin(Mathf.Pi * u);
				}
			}
			if (Runner != null)
				Runner.Position = new Vector3(x, GroundedY(x, z, 0.55f + yOffset), z);

			// --- Sword swing: sector push in the facing direction ---
			_slashTimer -= dt;
			if (_slashTimer <= 0.0)
			{
				_slashTimer += 2.4;
				var origin = xz + _faceDir * 0.2f;
				Fog.PushArc(origin, _faceDir, Mathf.DegToRad(62.0f), 1.8f, 2.0f, 0.5f, 0.30f, 0.12f);
			}

			// --- Spin kick: clean circular opening with a piled rim ---
			_kickTimer -= dt;
			if (_kickTimer <= 0.0)
			{
				_kickTimer += 4.2;
				Fog.Push(xz, 2.0f, 2.8f, 0.5f, default, 0.08f, 0.35f);
			}

			// --- Jump timer ---
			_jumpTimer -= dt;
			if (_jumpTimer <= 0.0)
			{
				_jumpTimer += 3.6;
				_jumpActive = true;
				_jumpTime = 0.0f;
			}

			// --- Periodic center explosion with irregular rim ---
			_blastTimer -= dt;
			if (_blastTimer <= 0.0)
			{
				_blastTimer += 9.0;
				Fog.Push(new Vector2(0.3f, 0.2f), 3.0f, 3.4f, 0.9f, default, 0.85f, 0.35f);
			}

			// --- Cannon projectile ---
			_fireTimer -= dt;
			if (_fireTimer <= 0.0)
			{
				_fireTimer += 4.6;
				FireBolt();
			}
			UpdateBolt((float)dt);
		}

		UpdateCamera((float)delta);

		_hudTimer += delta;
		if (InfoLabel != null && _hudTimer >= 0.25)
		{
			_hudTimer = 0.0;
			var status = _paused ? "PAUSED" : (_userControlled ? "free orbit" : "auto orbit");
			var view = Views[Mathf.Clamp(_viewIndex, 0, Views.Length - 1)].Name;
			InfoLabel.Text = $"GroundFog  |  FPS {Engine.GetFramesPerSecond():0}  |  {status}  |  View {_viewIndex}: {view}\n" +
							 "Drag: orbit · Wheel: zoom · Space / Right-click: push · E: blast · F: fire bolt · R: reset · P: pause · Tab: fog panel · 0-7: view\n" +
							 "Terrain 32x32m base 0.8m scale 1.5m: center hills · W slope · NW plateau cliff · N ridge+saddle · NE 1.5m cliff · E terraces · S basin";
		}
	}

	// ======================== 综合地形：高度场 ========================

	/// <summary>平滑阶跃；a > b 时可用于反向（下降沿），a == b 退化为硬阶跃。</summary>
	private static float Smooth01(float a, float b, float x)
	{
		if (Mathf.IsEqualApprox(a, b))
			return x < a ? 0.0f : 1.0f;
		var t = Mathf.Clamp((x - a) / (b - a), 0.0f, 1.0f);
		return t * t * (3.0f - 2.0f * t);
	}

	private static float Hash2(int x, int y)
	{
		unchecked
		{
			var h = (uint)(x * 374761393 + y * 668265263);
			h = (h ^ (h >> 13)) * 1274126177u;
			h ^= h >> 16;
			return (h & 0xFFFFFFu) / 16777215.0f;
		}
	}

	private static float ValueNoise(float x, float y)
	{
		var xi = Mathf.FloorToInt(x);
		var yi = Mathf.FloorToInt(y);
		var xf = x - xi;
		var yf = y - yi;
		var u = xf * xf * (3.0f - 2.0f * xf);
		var v = yf * yf * (3.0f - 2.0f * yf);
		var a = Hash2(xi, yi);
		var b = Hash2(xi + 1, yi);
		var c = Hash2(xi, yi + 1);
		var d = Hash2(xi + 1, yi + 1);
		return Mathf.Lerp(Mathf.Lerp(a, b, u), Mathf.Lerp(c, d, u), v);
	}

	/// <summary>两倍频 value noise，拉伸到 0..1，用于中心丘陵起伏。</summary>
	private static float Fbm(float x, float y)
	{
		var n = ValueNoise(x, y) * 0.62f + ValueNoise(x * 2.07f + 13.1f, y * 2.03f - 7.7f) * 0.38f;
		return Mathf.Clamp((n - 0.18f) / 0.64f, 0.0f, 1.0f);
	}

	/// <summary>圆角矩形掩码：内部为 1，向外 feather 米内平滑衰减到 0。</summary>
	private static float RectMask(float x, float z, float cx, float cz, float hx, float hz, float feather)
	{
		var dx = Mathf.Abs(x - cx) - hx;
		var dz = Mathf.Abs(z - cz) - hz;
		return Smooth01(feather, 0.0f, Mathf.Max(dx, dz));
	}

	/// <summary>
	///     综合地形高度（单位：米，相对 GroundFog 节点 Y），值域 [0, 1.5]。
	///     整张图共用基准地面 0.8m；各分区在基准面上叠加/替换，边缘按需羽化或保留硬边。
	/// </summary>
	public static float TerrainHeightAt(float x, float z)
	{
		var h = TerrainBase;

		// --- 中心交互区：低频噪声丘陵 0.8 .. 1.4m（起伏 ≤ 0.6m）---
		{
			var w = Smooth01(7.4f, 4.9f, Mathf.Abs(x)) * Smooth01(6.2f, 4.3f, Mathf.Abs(z + 0.25f));
			if (w > 0.0f)
			{
				var n = Fbm((x + 31.7f) / 5.2f, (z + 17.3f) / 5.2f);
				h = Mathf.Lerp(h, TerrainBase + 0.60f * n, w);
			}
		}

		// --- 西区：单向缓坡，0m（最西）线性升到 0.8m（内侧基准面）---
		{
			var w = RectMask(x, z, -11.9f, 0.0f, 3.9f, 4.2f, 1.2f);
			if (w > 0.0f)
			{
				var slope = Mathf.Clamp((x + 15.5f) / 7.5f, 0.0f, 1.0f) * 0.8f;
				h = Mathf.Lerp(h, slope, w);
			}
		}

		// --- 西北：台地 + 陡崖，顶面约 1.5m，南面硬边（约 0.4m 宽过渡）---
		{
			var edge = -6.7f + 0.45f * Mathf.Sin((x + 9.2f) * 0.85f) + 0.18f * Mathf.Sin((x + 9.2f) * 2.1f);
			var southW = Smooth01(0.34f, -0.06f, z - edge);
			var xW = Smooth01(-14.6f, -13.4f, x) * Smooth01(-3.6f, -4.8f, x);
			var northW = Smooth01(-16.6f, -15.2f, z);
			var w = southW * xW * northW;
			if (w > 0.0f)
			{
				var topH = 1.46f + 0.04f * Fbm(x / 3.7f + 2.3f, z / 3.7f - 4.1f);
				h = Mathf.Lerp(h, topH, w);
			}
		}

		// --- 北区：双峰山脊 + 鞍部，峰 1.48m、鞍约 1.2m ---
		{
			var g1 = Mathf.Exp(-((x - 0.0f) * (x - 0.0f)) / (2.0f * 1.55f * 1.55f));
			var g2 = Mathf.Exp(-((x - 5.0f) * (x - 5.0f)) / (2.0f * 1.55f * 1.55f));
			var gx = Mathf.Min(1.0f, g1 + g2);
			var gz = Mathf.Exp(-((z + 11.8f) * (z + 11.8f)) / (2.0f * 2.1f * 2.1f));
			var ridge = gx * gz;
			h = Mathf.Max(h, TerrainBase + 0.68f * ridge);
		}

		// --- 东北角：1.5m 压力陡崖（顶面 1.5m、周围地面 0m，落差 1.5m > LayerHeight）---
		{
			var dTop = Mathf.Max(Mathf.Abs(x - 12.8f) - 2.1f, Mathf.Abs(z + 12.6f) - 2.0f);
			var topW = Smooth01(0.16f, -0.02f, dTop);
			var floorW = RectMask(x, z, 12.8f, -12.6f, 3.7f, 3.6f, 2.0f);
			if (floorW > 0.0f)
				h = Mathf.Lerp(h, 0.0f, floorW);
			if (topW > 0.0f)
				h = Mathf.Lerp(h, TerrainScale, topW);
		}

		// --- 东区：4 级梯田，0.8m 基准面逐级升到 1.5m（每级 0.175m）---
		{
			var w = Smooth01(7.8f, 8.6f, x) * Smooth01(5.1f, 3.9f, Mathf.Abs(z));
			if (w > 0.0f)
			{
				var t = Mathf.Clamp((x - 8.2f) / 6.8f, 0.0f, 1.0f) * 4.0f;
				var q = Mathf.Floor(t) + Smooth01(0.0f, 0.18f, t - Mathf.Floor(t));
				var terrH = TerrainBase + 0.175f * q;
				h = Mathf.Lerp(h, terrH, w);
			}
		}

		// --- 南区：碗形盆地，基准面 0.8m 下凹到 0m（仅椭圆内部生效）---
		{
			var nx = x / 5.6f;
			var nz = (z - 10.6f) / 3.6f;
			var r2 = nx * nx + nz * nz;
			if (r2 < 1.0f)
			{
				var bowl = 1.0f - r2;
				var basinH = TerrainBase * (1.0f - bowl * bowl);
				h = Mathf.Min(h, basinH);
			}
		}

		return Mathf.Clamp(h, 0.0f, TerrainScale);
	}

	// ======================== 综合地形：网格 / 高度图 / 对象落地 ========================

	private void SetupTerrain()
	{
		if (Fog == null)
			return;

		_terrainTexture = BuildTerrainTexture();
		Fog.TerrainHeightMap = _terrainTexture;
		Fog.TerrainHeightOffset = 0.0f;
		Fog.TerrainHeightScale = TerrainScale;

		var ground = GetNodeOrNull<MeshInstance3D>("Ground");
		_terrainMesh = new MeshInstance3D { Name = "TerrainMesh", Mesh = BuildTerrainMesh() };
		if (ground != null)
		{
			_terrainMesh.MaterialOverride = ground.GetSurfaceOverrideMaterial(0) ?? ground.Mesh?.SurfaceGetMaterial(0);
			AddChild(_terrainMesh);
			ground.Visible = false;
		}
		else
		{
			AddChild(_terrainMesh);
		}
	}

	private static ImageTexture BuildTerrainTexture()
	{
		var size = TerrainImageSize;
		var data = new byte[size * size * 4];
		for (var py = 0; py < size; py++)
		{
			var z = -TerrainHalf + (py + 0.5f) / size * TerrainExtent;
			for (var px = 0; px < size; px++)
			{
				var x = -TerrainHalf + (px + 0.5f) / size * TerrainExtent;
				var r = Mathf.Clamp(TerrainHeightAt(x, z) / TerrainScale, 0.0f, 1.0f);
				var v = (byte)Mathf.RoundToInt(r * 255.0f);
				var i = (py * size + px) * 4;
				data[i] = v;
				data[i + 1] = v;
				data[i + 2] = v;
				data[i + 3] = 255;
			}
		}
		var img = Image.CreateFromData(size, size, false, Image.Format.Rgba8, data);
		return ImageTexture.CreateFromImage(img);
	}

	private static ArrayMesh BuildTerrainMesh()
	{
		var cells = TerrainMeshCells;
		var n = cells + 1;
		var step = TerrainExtent / cells;
		var heights = new float[n * n];
		for (var j = 0; j < n; j++)
		{
			var z = -TerrainHalf + j * step;
			for (var i = 0; i < n; i++)
			{
				var x = -TerrainHalf + i * step;
				heights[j * n + i] = TerrainHeightAt(x, z);
			}
		}

		var verts = new Vector3[n * n];
		var normals = new Vector3[n * n];
		for (var j = 0; j < n; j++)
		{
			var z = -TerrainHalf + j * step;
			for (var i = 0; i < n; i++)
			{
				var x = -TerrainHalf + i * step;
				var idx = j * n + i;
				var h = heights[idx];
				verts[idx] = new Vector3(x, h, z);

				var hl = heights[j * n + Mathf.Max(i - 1, 0)];
				var hr = heights[j * n + Mathf.Min(i + 1, n - 1)];
				var hd = heights[Mathf.Max(j - 1, 0) * n + i];
				var hu = heights[Mathf.Min(j + 1, n - 1) * n + i];
				var spanX = (Mathf.Min(i + 1, n - 1) - Mathf.Max(i - 1, 0)) * step;
				var spanZ = (Mathf.Min(j + 1, n - 1) - Mathf.Max(j - 1, 0)) * step;
				var dhdx = (hr - hl) / Mathf.Max(spanX, 1e-4f);
				var dhdz = (hu - hd) / Mathf.Max(spanZ, 1e-4f);
				normals[idx] = new Vector3(-dhdx, 1.0f, -dhdz).Normalized();
			}
		}

		var indices = new int[cells * cells * 6];
		var k = 0;
		for (var j = 0; j < cells; j++)
		{
			for (var i = 0; i < cells; i++)
			{
				var v00 = j * n + i;
				var v10 = v00 + 1;
				var v01 = v00 + n;
				var v11 = v01 + 1;
				indices[k++] = v00;
				indices[k++] = v10;
				indices[k++] = v11;
				indices[k++] = v00;
				indices[k++] = v11;
				indices[k++] = v01;
			}
		}

		var arrays = new Godot.Collections.Array();
		arrays.Resize((int)Mesh.ArrayType.Max);
		arrays[(int)Mesh.ArrayType.Vertex] = verts;
		arrays[(int)Mesh.ArrayType.Normal] = normals;
		arrays[(int)Mesh.ArrayType.Index] = indices;

		var mesh = new ArrayMesh();
		mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
		return mesh;
	}

	/// <summary>地面世界 Y：GroundFog 节点 Y + 地形高度 + 对象自身的基准偏移。</summary>
	private float GroundedY(float x, float z, float offset)
	{
		var baseY = Fog != null ? Fog.GlobalPosition.Y : 0.0f;
		return baseY + TerrainHeightAt(x, z) + offset;
	}

	/// <summary>把场景中所有按平地摆放的节点按地形高度重新落地（保持各自原来的相对地面偏移）。</summary>
	private void LandObjects()
	{
		var statics = new (string Path, float Offset)[]
		{
			("PillarLeft", 0.9f),
			("PillarRight", 0.9f),
			("PillarBack", 0.9f),
			("CrateA", 0.35f),
			("CrateB", 0.35f),
			("Lantern", 0.0f),
			("Cannon", 0.42f),
			("NoFogZone", 0.45f),
		};
		foreach (var (path, offset) in statics)
		{
			if (GetNodeOrNull<Node3D>(path) is { } node)
				node.Position = new Vector3(node.Position.X, GroundedY(node.Position.X, node.Position.Z, offset), node.Position.Z);
		}

		if (Runner != null)
			Runner.Position = new Vector3(Runner.Position.X, GroundedY(Runner.Position.X, Runner.Position.Z, 0.55f), Runner.Position.Z);
	}

	// ======================== 视角预设 ========================

	private void ApplyView(int index, bool freeze)
	{
		index = Mathf.Clamp(index, 0, Views.Length - 1);
		_viewIndex = index;
		var v = Views[index];
		_camTarget = new Vector3(v.X, GroundedY(v.X, v.Z, v.Lift), v.Z);
		_yaw = v.Yaw;
		_pitch = v.Pitch;
		_distance = v.Distance;
		if (freeze)
			_userControlled = true;
		UpdateCamera(0.0f);
	}

	/// <summary>读取 CLI 的 --view=N（兼容 --view N），接受用户参数区（-- 之后）与普通参数。</summary>
	private static int ParseViewArg()
	{
		var result = -1;
		foreach (var args in new[] { OS.GetCmdlineUserArgs(), OS.GetCmdlineArgs() })
		{
			for (var i = 0; i < args.Length; i++)
			{
				var a = args[i];
				if (a.StartsWith("--view="))
				{
					if (int.TryParse(a.Substring(7), out var v))
						result = v;
				}
				else if (a == "--view" && i + 1 < args.Length && int.TryParse(args[i + 1], out var v2))
				{
					result = v2;
				}
			}
		}
		return result;
	}

	// ======================== 交互 ========================

	private void UpdateLantern(float t)
	{
		if (_lanternLight == null)
			return;
		var flicker = 0.90f + 0.10f * Mathf.Sin(t * 9.1f) * Mathf.Sin(t * 5.3f + 1.2f) + 0.04f * Mathf.Sin(t * 17.0f);
		_lanternLight.LightEnergy = _lanternBaseEnergy * Mathf.Max(flicker, 0.35f);
	}

	private void FireBolt()
	{
		if (Fog == null || _boltActive)
			return;

		var start = Cannon != null
			? new Vector2(Cannon.GlobalPosition.X, Cannon.GlobalPosition.Z)
			: new Vector2(-6.2f, 2.5f);
		_boltPos = start;
		_boltDir = (CannonTarget - start).Normalized();
		_boltDistance = (CannonTarget - start).Length();
		_boltTravel = 0.0f;
		_boltActive = true;

		// Muzzle blast: widening cone along the firing direction pushes fog forward.
		Fog.PushCapsule(start, start + _boltDir * 2.4f, 0.32f, 1.10f, 2.2f, 4.0f, _boltDir, 0.20f, 0.0f);

		if (Bolt != null)
		{
			Bolt.Visible = true;
			Bolt.GlobalPosition = new Vector3(_boltPos.X, GroundedY(_boltPos.X, _boltPos.Y, BoltHeight), _boltPos.Y);
		}
	}

	private void UpdateBolt(float dt)
	{
		if (Fog == null || !_boltActive)
			return;

		var prev = _boltPos;
		var step = BoltSpeed * dt;
		_boltPos += _boltDir * step;
		_boltTravel += step;

		// Cannonball: carve a narrow channel and bank part of the displaced fog
		// onto its rim so the trail reads as a furrow instead of a flat dark line.
		Fog.PushCapsule(prev, _boltPos, 0.30f, 0.30f, 0.90f, 38.0f, default, 0.0f, 0.30f);

		if (Bolt != null)
			Bolt.GlobalPosition = new Vector3(_boltPos.X, GroundedY(_boltPos.X, _boltPos.Y, BoltHeight), _boltPos.Y);

		if (_boltTravel >= _boltDistance)
		{
			// Irregular impact explosion.
			Fog.Push(_boltPos, 1.7f, 3.0f, 0.8f, default, 0.85f, 0.35f);
			_boltActive = false;
			if (Bolt != null)
				Bolt.Visible = false;
		}
	}

	private void SeedPushes()
	{
		if (Fog == null)
			return;
		// Light initial ripples only: large preset craters would dominate the
		// first seconds and hide the runner / projectile interactions.
		Fog.Push(new Vector2(-1.6f, 0.6f), 1.5f, 1.1f, 0.12f, default, 0.20f, 0.30f);
		Fog.Push(new Vector2(2.3f, -0.9f), 1.4f, 1.0f, 0.10f, default, 0.20f, 0.30f);
	}

	private void PushAtScreen(Vector2 screenPos, float radius, float strength)
	{
		if (Fog == null || OrbitCamera == null)
			return;
		var origin = OrbitCamera.ProjectRayOrigin(screenPos);
		var dir = OrbitCamera.ProjectRayNormal(screenPos);
		if (dir.Y >= -0.001f)
			return;
		if (!TryRayTerrain(origin, dir, out var hit))
			return;
		Fog.Push(new Vector2(hit.X, hit.Z), radius, strength, 0.5f, default, 0.20f, 0.30f);
	}

	/// <summary>屏幕射线与综合地形求交：步进找到穿入地面区间后二分细化。</summary>
	private bool TryRayTerrain(Vector3 origin, Vector3 dir, out Vector3 hit)
	{
		hit = default;
		const float tMax = 48.0f;
		const float step = 0.12f;
		var baseY = Fog != null ? Fog.GlobalPosition.Y : 0.0f;
		var tPrev = 0.0f;
		for (var t = 0.05f; t <= tMax; t += step)
		{
			var p = origin + dir * t;
			if (p.Y <= baseY + TerrainHeightAt(p.X, p.Z))
			{
				var lo = tPrev;
				var hi = t;
				for (var k = 0; k < 12; k++)
				{
					var mid = (lo + hi) * 0.5f;
					var pm = origin + dir * mid;
					if (pm.Y <= baseY + TerrainHeightAt(pm.X, pm.Z))
						hi = mid;
					else
						lo = mid;
				}
				hit = origin + dir * ((lo + hi) * 0.5f);
				return true;
			}
			tPrev = t;
		}
		return false;
	}

	private void UpdateCamera(float dt)
	{
		if (OrbitCamera == null)
			return;

		if (!_userControlled)
			_yaw = 0.45f + 0.34f * Mathf.Sin((float)_time * 0.22f);

		var dir = new Vector3(
			Mathf.Sin(_yaw) * Mathf.Cos(_pitch),
			Mathf.Sin(_pitch),
			Mathf.Cos(_yaw) * Mathf.Cos(_pitch));
		OrbitCamera.GlobalPosition = _camTarget + dir * _distance;
		OrbitCamera.LookAt(_camTarget, Vector3.Up);
	}
}
