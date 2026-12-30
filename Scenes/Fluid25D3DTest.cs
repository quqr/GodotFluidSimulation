using System.Collections.Generic;
using FluidSimulation;
using Godot;

namespace Tests;

/// <summary>
///     2.5D 呈现的 3D 场景测试：底层仍是现有 2D 流体模拟，只把 2.5D 体积输出
///     贴到 3D 场景中的卡片/多层切片上，用透视相机和轨道旋转观察它的空间感。
///     不包含任何 3D 网格流体求解。
/// </summary>
public partial class Fluid25D3DTest : Node3D
{
	[Export] public FluidSimulation2D FluidSim;
	[Export] public Node3D FluidSlices;
	[Export] public Camera3D OrbitCamera;
	[Export] public Label InfoLabel;
	[Export] public SubViewport FluidViewport;
	[Export] public TextureRect FluidView;

	[Export(PropertyHint.Range, "1,32,1")] public int SliceCount = 24;
	[Export(PropertyHint.Range, "0.05,1.5,0.01")] public float SliceThickness = 0.10f;
	[Export(PropertyHint.Range, "0.02,1.0,0.01")] public float SliceOpacity = 0.08f;
	[Export] public Vector2 CardSize = new(4.8f, 2.7f);

	private readonly List<MeshInstance3D> _slices = new();
	private Texture2Drd _fluidTexture;
	private Texture2D _cardTexture;
	private Shader _cardShader;
	private QuadMesh _cardMesh;

	private float _yaw = 0.35f;
	private float _pitch = 0.24f;
	private float _distance = 7.8f;
	private float _orbitPhase;
	private bool _userControlled;
	private bool _dragging;
	private bool _layered = true;
	private bool _pendingSlices = true;
	private int _readyFrames;
	private double _time;
	private double _splatTimer;
	private double _burstTimer;
	private double _hudTimer;
	private float _hue;
	private Vector2 _prevUv = new(0.5f, 0.5f);

	public override void _Ready()
	{
		if (GetNodeOrNull<DirectionalLight3D>("Sun") is { } sun)
			sun.RotationDegrees = new Vector3(-50.0f, -35.0f, 0.0f);

		_cardShader = GD.Load<Shader>("res://addons/fluid_simulation/shaders/fluid25d_card.gdshader");
		_cardMesh = new QuadMesh { Size = CardSize };

		_fluidTexture = new Texture2Drd();
		if (FluidSim != null)
			FluidSim.OutputTexture = _fluidTexture;

		// The 2.5D output is first drawn into a transparent 2D SubViewport (proven
		// Texture2Drd display path), and the 3D cards sample the resulting ViewportTexture.
		if (FluidView != null)
			FluidView.Texture = _fluidTexture;
		if (FluidViewport != null)
			_cardTexture = FluidViewport.GetTexture();

		// Wait a few frames for the SubViewport texture to be rendered at least once.
		_pendingSlices = true;
		UpdateCamera(0.0f);
		SeedBurst();
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		switch (@event)
		{
			case InputEventMouseButton mouse:
				if (mouse.ButtonIndex == MouseButton.Left || mouse.ButtonIndex == MouseButton.Right)
				{
					_dragging = mouse.Pressed;
					if (mouse.Pressed)
						_userControlled = true;
				}
				else if (mouse.ButtonIndex == MouseButton.WheelUp && mouse.Pressed)
					_distance = Mathf.Clamp(_distance - 0.45f, 4.2f, 11.5f);
				else if (mouse.ButtonIndex == MouseButton.WheelDown && mouse.Pressed)
					_distance = Mathf.Clamp(_distance + 0.45f, 4.2f, 11.5f);
				break;
			case InputEventMouseMotion motion when _dragging:
				_yaw -= motion.Relative.X * 0.005f;
				_pitch = Mathf.Clamp(_pitch + motion.Relative.Y * 0.005f, -0.02f, 0.95f);
				break;
			case InputEventKey { Pressed: true } key:
				switch (key.Keycode)
				{
					case Key.Key1:
						_layered = false;
						ApplySliceMode();
						break;
					case Key.Key2:
						_layered = true;
						ApplySliceMode();
						break;
					case Key.L:
						_layered = !_layered;
						ApplySliceMode();
						break;
					case Key.Space:
						SeedBurst();
						break;
					case Key.P:
						if (FluidSim != null)
						{
							FluidSim.Enabled = !FluidSim.Enabled;
							if (FluidSim.Enabled) SeedBurst();
						}
						break;
				}
				break;
		}
	}

	public override void _Process(double delta)
	{
		UpdateCamera((float)delta);

		_readyFrames++;
		if (_pendingSlices && _readyFrames > 4 && _cardTexture != null)
			ApplySliceMode();

		if (FluidSim != null && FluidSim.Enabled)
		{
			_time += delta;
			_hue = (_hue + (float)delta * 0.07f) % 1.0f;
			FeedSimulation(delta);
		}

		_hudTimer += delta;
		if (InfoLabel != null && _hudTimer >= 0.25)
		{
			_hudTimer = 0.0;
			var mode = _layered ? $"layered x{SliceCount}" : "single card";
			InfoLabel.Text = $"2.5D in 3D scene  |  {mode}  |  FPS {Engine.GetFramesPerSecond():0}" +
							 (FluidSim is { Enabled: false } ? "  |  PAUSED" : "") +
							 "\nDrag: orbit   Wheel: zoom   1: single card   2: layered   L: toggle   Space: burst   P: pause";
		}
	}

	private void FeedSimulation(double delta)
	{
		_splatTimer += delta;
		_burstTimer += delta;

		// A moving ribbon source along a Lissajous path, similar to dragging the mouse.
		if (_splatTimer >= 0.06)
		{
			_splatTimer = 0.0;
			var t = (float)_time;
			var uv = new Vector2(
				0.5f + 0.26f * Mathf.Sin(t * 0.90f),
				0.5f + 0.24f * Mathf.Sin(t * 1.37f + 0.7f));
			uv = new Vector2(Mathf.Clamp(uv.X, 0.08f, 0.92f), Mathf.Clamp(uv.Y, 0.08f, 0.92f));
			var deltaUv = uv - _prevUv;
			var vel = deltaUv * 18000.0f;
			if (vel.LengthSquared() > 1200.0f * 1200.0f)
				vel = vel.Normalized() * 1200.0f;
			var color = Color.FromHsv(_hue, 0.9f, 1.0f) * 0.9f;
			FluidSim.QueueDraw(uv, color, vel, 1.2f, 1.7f);
			_prevUv = uv;
		}

		// Periodic random bursts keep the domain lively.
		if (_burstTimer >= 1.1)
		{
			_burstTimer = 0.0;
			var count = GD.RandRange(4, 6);
			for (var i = 0; i < count; i++)
				AddRandomSplat();
		}
	}

	private void SeedBurst()
	{
		for (var i = 0; i < 14; i++)
			AddRandomSplat();
		_prevUv = new Vector2(0.5f + 0.26f * Mathf.Sin((float)_time * 0.90f),
			0.5f + 0.24f * Mathf.Sin((float)_time * 1.37f + 0.7f));
	}

	private void AddRandomSplat()
	{
		if (FluidSim == null)
			return;
		var uv = new Vector2((float)GD.RandRange(0.12f, 0.88f), (float)GD.RandRange(0.12f, 0.88f));
		var color = Color.FromHsv(GD.Randf(), 0.9f, 1.0f) * 1.2f;
		var vel = new Vector2((float)GD.RandRange(-1.0, 1.0), (float)GD.RandRange(-1.0, 1.0)) * 500.0f;
		FluidSim.QueueDraw(uv, color, vel, 1.4f, 1.8f);
	}

	private void ApplySliceMode()
	{
		if (_cardTexture == null || FluidSlices == null)
		{
			_pendingSlices = true;
			return;
		}

		_pendingSlices = false;
		if (_layered)
			BuildSlices(SliceCount, SliceThickness, SliceOpacity);
		else
			BuildSlices(1, 0.0f, 1.0f);
	}

	private void BuildSlices(int count, float thickness, float opacity)
	{
		if (FluidSlices == null || _cardShader == null || _cardTexture == null)
			return;

		foreach (var old in _slices)
		{
			FluidSlices.RemoveChild(old);
			old.QueueFree();
		}
		_slices.Clear();

		count = Mathf.Max(1, count);
		_cardMesh.Size = CardSize;

		for (var i = 0; i < count; i++)
		{
			var material = new ShaderMaterial { Shader = _cardShader };
			material.SetShaderParameter("fluid_tex", _cardTexture);
			material.SetShaderParameter("slice_opacity", Mathf.Clamp(opacity, 0.0f, 1.0f));

			var slice = new MeshInstance3D
			{
				Mesh = _cardMesh,
				MaterialOverride = material,
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
			};
			var z = count == 1 ? 0.0f : Mathf.Lerp(-thickness * 0.5f, thickness * 0.5f, i / (float)(count - 1));
			slice.Position = new Vector3(0.0f, 0.0f, z);
			FluidSlices.AddChild(slice);
			_slices.Add(slice);
		}
	}

	private void UpdateCamera(float dt)
	{
		if (OrbitCamera == null)
			return;

		if (!_userControlled)
		{
			// Gentle oscillation around the front view: shows perspective/parallax
			// without parking the card edge-on. Dragging switches to free orbit.
			_orbitPhase += dt * 0.55f;
			_yaw = 0.35f + 0.18f * Mathf.Sin(_orbitPhase);
		}

		var target = new Vector3(0.0f, 1.25f, 0.0f);
		var dir = new Vector3(
			Mathf.Sin(_yaw) * Mathf.Cos(_pitch),
			Mathf.Sin(_pitch),
			Mathf.Cos(_yaw) * Mathf.Cos(_pitch));
		OrbitCamera.GlobalPosition = target + dir * _distance;
		OrbitCamera.LookAt(target, Vector3.Up);
	}
}
