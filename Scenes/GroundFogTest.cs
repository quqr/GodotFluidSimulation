using Godot;
using GroundFogSim;

namespace Tests;

/// <summary>
///     GroundFog 的 3D 测试场景：夜间场地、柱子/箱子（障碍）、灯笼点光、一个沿李萨如轨迹移动
///     并定期跳跃/挥砍/回旋踢的胶囊，以及一门定时开炮的炮台。
///     胶囊通过 ground_fog_bodies 分组自动推雾、留涡旋、起跳聚雾、落地扬雾；
///     炮弹每帧留下细通道并在落点爆炸；柱子与箱子通过 ground_fog_obstacles 分组挡住雾流。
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

	private float _yaw = 0.45f;
	private float _pitch = 0.14f;
	private float _distance = 8.6f;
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

	/// <summary>相机是否自动环绕；关闭后由鼠标拖拽接管。</summary>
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

		UpdateCamera(0.0f);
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
					_distance = Mathf.Clamp(_distance - 0.45f, 5.5f, 15.0f);
				}
				else if (mouse.ButtonIndex == MouseButton.WheelDown && mouse.Pressed)
				{
					_distance = Mathf.Clamp(_distance + 0.45f, 5.5f, 15.0f);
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
				Runner.Position = new Vector3(x, 0.55f + yOffset, z);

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
			InfoLabel.Text = $"GroundFog  |  FPS {Engine.GetFramesPerSecond():0}  |  {status}\n" +
							 "Drag: orbit · Wheel: zoom · Space / Right-click: push · E: blast · F: fire bolt · R: reset · P: pause · Tab: fog panel\n" +
							 "Runner auto: wake + eddies + jump puff + slash arc + spin kick · pillars/crates block fog";
		}
	}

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
			Bolt.GlobalPosition = new Vector3(_boltPos.X, BoltHeight, _boltPos.Y);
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
			Bolt.GlobalPosition = new Vector3(_boltPos.X, BoltHeight, _boltPos.Y);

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
		if (dir.Y >= -0.01f)
			return;
		var t = -origin.Y / dir.Y;
		if (t <= 0.0f)
			return;
		var hit = origin + dir * t;
		Fog.Push(new Vector2(hit.X, hit.Z), radius, strength, 0.5f, default, 0.20f, 0.30f);
	}

	private void UpdateCamera(float dt)
	{
		if (OrbitCamera == null)
			return;

		if (!_userControlled)
			_yaw = 0.45f + 0.34f * Mathf.Sin((float)_time * 0.22f);

		var target = new Vector3(0.0f, 0.55f, 0.0f);
		var dir = new Vector3(
			Mathf.Sin(_yaw) * Mathf.Cos(_pitch),
			Mathf.Sin(_pitch),
			Mathf.Cos(_yaw) * Mathf.Cos(_pitch));
		OrbitCamera.GlobalPosition = target + dir * _distance;
		OrbitCamera.LookAt(target, Vector3.Up);
	}
}
