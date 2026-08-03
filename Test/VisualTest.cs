using Godot;
using GodotMmd.Mmd.Format;
using GodotMmd.Mmd.Runtime;

namespace GodotMmd.Test;

/// <summary>
/// 渲染验收：加载模型 + 动作 + 物理，在若干时间点截图保存 PNG 供人工/AI 检查。
/// 运行（窗口模式，非 headless）: godot --path . res://Test/visual_test.tscn
/// </summary>
public partial class VisualTest : Node3D
{
	private const string PmxPath = "C:/Users/lijin/Desktop/godot_mmd/小红鸢石英式/泠鸢小红鸢正式版.pmx";
	private const string VmdPath = "C:/Users/lijin/Desktop/godot_mmd/小红鸢石英式/你的笑容动作.vmd";
	private const string OutDir = "C:/Users/lijin/Desktop/godot_mmd/Test/shots";

	private static double[] ShotTimes = { 0.0, 2.0, 5.0, 10.0 };

	private Node3D _model;
	private AnimationPlayer _player;
	private int _shotIndex = 0;
	private bool _noPhysics;
	private int _settle = 30;
	private bool _noAnim;
	private string _suffix = "";
	private int _settleFrames = 0;

	public override void _Ready()
	{
		System.IO.Directory.CreateDirectory(OutDir);

		// 灯光 + 环境
		var env = new WorldEnvironment();
		var e = new Godot.Environment
		{
			BackgroundMode = Godot.Environment.BGMode.Color,
			BackgroundColor = new Color(0.25f, 0.28f, 0.35f),
			AmbientLightSource = Godot.Environment.AmbientSource.Color,
			AmbientLightColor = new Color(0.9f, 0.9f, 0.9f),
			AmbientLightEnergy = 0.8f,
		};
		env.Environment = e;
		AddChild(env);

		var light = new DirectionalLight3D { RotationDegrees = new Vector3(-50, 180, 0), LightEnergy = 1.2f };
		AddChild(light);

		var camera = new Camera3D();
		// 该 VMD 的 グルーブ 把模型放在 (-0.29, -0.01, -1.56) 并绕Y转约177°，
		// 模型正面朝 +Z，相机放到模型前方(+Z 侧)。
		camera.Position = new Vector3(-0.29f, 1.35f, 1.7f);
		AddChild(camera);
		camera.LookAt(new Vector3(-0.29f, 0.9f, -1.56f));

		// 模型
		string[] args = OS.GetCmdlineUserArgs();
		PMXModel model = PMXReader.ReadFile(PmxPath, strictVersion: false);
		if (System.Array.Exists(args, a => a == "--imported"))
		{
			_model = GD.Load<PackedScene>("res://小红鸢石英式/泠鸢小红鸢正式版.pmx").Instantiate<Node3D>();
			_suffix = "_imp";
		}
		else
		{
			_model = PmxSceneBuilder.BuildScene(model, PmxPath);
		}
		foreach (string a in args)
		{
			if (a.StartsWith("--times="))
				ShotTimes = System.Array.ConvertAll(a.Substring(8).Split(','), double.Parse);
			if (a.StartsWith("--settle="))
				_settle = int.Parse(a.Substring(9));
		}
		_noAnim = System.Array.Exists(args, a => a == "--no-anim");
		bool noPhysics = System.Array.Exists(args, a => a == "--no-physics");
		_noPhysics = noPhysics;
		bool faceCam = System.Array.Exists(args, a => a == "--face");
		var existingPhysics = _model.GetNodeOrNull<Node3D>("MmdPhysics");
		if (!noPhysics && existingPhysics == null)
		{
			var physics = new MmdPhysics { Name = "MmdPhysics", PmxPath = PmxPath, SkeletonPath = new NodePath("../Skeleton") };
			_model.AddChild(physics);
		}
		if (noPhysics && existingPhysics != null)
			existingPhysics.QueueFree();
		AddChild(_model);

		if (faceCam)
		{
			camera.Position = new Vector3(-0.29f, 1.5f, -0.7f);
			camera.LookAt(new Vector3(-0.29f, 1.4f, -1.56f));
		}
		if (System.Array.Exists(args, a => a == "--side"))
		{
			camera.Position = new Vector3(2.6f, 1.2f, -0.5f);
			camera.LookAt(new Vector3(0, 0.9f, 0));
		}
		if (System.Array.Exists(args, a => a == "--cam0"))
		{
			camera.Position = new Vector3(0, 1.3f, -3.2f);
			camera.LookAt(new Vector3(0, 0.9f, 0));
		}
		if (System.Array.Exists(args, a => a == "--wide"))
		{
			camera.Position = new Vector3(-0.29f, 2.0f, 6.0f);
			camera.LookAt(new Vector3(-0.29f, 0.8f, -1.56f));
		}
		GD.Print($"VisualTest: noPhysics={noPhysics} faceCam={faceCam}");
		_suffix += (noPhysics ? "_nop" : "") + (System.Array.Exists(args, a => a == "--no-springs") ? "_ns" : "") + (faceCam ? "_face" : "");

		// surface 隐藏调试: --hide=a-b 隐藏 [a,b) 的 surface
		foreach (string a in args)
		{
			if (a.StartsWith("--hide="))
			{
				var parts = a.Substring(7).Split('-');
				int h0 = int.Parse(parts[0]), h1 = int.Parse(parts[1]);
				var amesh = (ArrayMesh)_model.GetNode<MeshInstance3D>("Mesh").Mesh;
				for (int si = h0; si < h1 && si < amesh.GetSurfaceCount(); si++)
					amesh.SurfaceSetMaterial(si, new StandardMaterial3D { Transparency = BaseMaterial3D.TransparencyEnum.Alpha, AlbedoColor = new Color(0, 0, 0, 0), NoDepthTest = false });
				_suffix = $"_hide{h0}-{h1}";
			}
		}
		// 动画
		VMDAnimation vmd = VMDReader.ReadFile(VmdPath);
		Animation anim;
		if (System.Array.Exists(args, a => a == "--imported-anim"))
		{
			anim = GD.Load<Animation>("res://小红鸢石英式/你的笑容动作.vmd");
			GD.Print($"VisualTest: 导入动画 轨道={anim.GetTrackCount()} 长度={anim.Length:F1}");
		}
		else
		{
			anim = VmdAnimationBuilder.BuildAnimation(vmd, model);
		}
		if (System.Array.Exists(args, a => a == "--no-morph"))
		{
			for (int ti = anim.GetTrackCount() - 1; ti >= 0; ti--)
				if (anim.TrackGetType(ti) == Animation.TrackType.BlendShape)
					anim.RemoveTrack(ti);
			GD.Print("VisualTest: 已移除 morph 轨道");
		}
		_player = new AnimationPlayer { Name = "AnimationPlayer" };
		_model.AddChild(_player);
		var lib = new AnimationLibrary();
		lib.AddAnimation("vmd", anim);
		_player.AddAnimationLibrary("", lib);
		if (!_noAnim)
			_player.Play("vmd");

		GD.Print("VisualTest: 初始化完成，开始截图流程");
	}

	public override async void _Process(double delta)
	{
		if (_shotIndex >= ShotTimes.Length)
			return;

		// 等物理/动画沉降若干帧后再截图
		if (_settleFrames > 0)
		{
			_settleFrames--;
			if (_settleFrames == 0)
				await Capture();
			return;
		}

		double t = ShotTimes[_shotIndex];
		if (!_noAnim)
			_player.Seek(t, true);
		_settleFrames = _noPhysics ? 2 : _settle; // 物理沉降
	}

	private void DumpBones()
	{
		var skel = _model.GetNode<Skeleton3D>("Skeleton");
		foreach (string bn in new[] { "全ての親", "センター", "グルーブ", "頭", "左足首", "左肩", "左腕" })
		{
			int bi = skel.FindBone(bn);
			if (bi < 0) continue;
			GD.Print($"VDUMP t={ShotTimes[_shotIndex]:F1} {bn}: pos={skel.GetBonePosePosition(bi)} rot={skel.GetBonePoseRotation(bi)}");
		}
		int q = skel.FindBone("q_10_27");
		if (q >= 0) GD.Print($"VDUMP t={ShotTimes[_shotIndex]:F1} q_10_27: pos={skel.GetBonePosePosition(q)} rot={skel.GetBonePoseRotation(q)}");
		// 偏离 rest 最大的骨骼
		var devs = new System.Collections.Generic.List<(float a, string n)>();
		for (int i = 0; i < skel.GetBoneCount(); i++)
		{
			Quaternion lr = skel.GetBonePoseRotation(i);
			float ang = 2f * Mathf.Acos(Mathf.Clamp(Mathf.Abs(lr.W), 0f, 1f)) * 180f / Mathf.Pi;
			Vector3 dp = skel.GetBonePosePosition(i) - skel.GetBoneRest(i).Origin;
			float score = ang + dp.Length() * 500f;
			if (score > 20f) devs.Add((score, skel.GetBoneName(i)));
		}
		devs.Sort((a, b) => b.a.CompareTo(a.a));
		foreach (var d in devs.GetRange(0, System.Math.Min(10, devs.Count)))
			GD.Print($"VDUMP t={ShotTimes[_shotIndex]:F1} 偏离骨 {d.n} score={d.a:F1}");
		// 全骨骼抽查：与「rest全局+グルーブ位移」的偏差
		{
			Transform3D grooveG = skel.GetBoneGlobalPose(skel.FindBone("グルーブ"));
			Vector3 grooveRest = new Vector3(0, 0.645f, 0.06f);
			Vector3 shift = grooveG.Origin - grooveRest;
			var worst = new System.Collections.Generic.List<(float d, string n)>();
			for (int i = 0; i < skel.GetBoneCount(); i++)
			{
				Vector3 restG = Vector3.Zero;
				int pp = i;
				// 简单沿父链累加 rest
				var chain = new System.Collections.Generic.List<int>();
				while (pp >= 0) { chain.Add(pp); pp = skel.GetBoneParent(pp); }
				for (int c = chain.Count - 1; c >= 0; c--) restG += skel.GetBoneRest(chain[c]).Origin;
				Vector3 actual = skel.GetBoneGlobalPose(i).Origin;
				float d = actual.DistanceTo(restG + shift);
				if (d > 1.0f) worst.Add((d, skel.GetBoneName(i)));
			}
			worst.Sort((a, b) => b.d.CompareTo(a.d));
			GD.Print($"VDUMP t={ShotTimes[_shotIndex]:F1} 全局错位骨骼数={worst.Count}");
			foreach (var w in worst.GetRange(0, System.Math.Min(8, worst.Count)))
				GD.Print($"VDUMP t={ShotTimes[_shotIndex]:F1} 错位 {w.n} d={w.d:F2}");
		}
		foreach (string bn in new[] { "グルーブ", "頭", "右手首", "左x_0_0", "左足首" })
		{
			int bi2 = skel.FindBone(bn);
			if (bi2 >= 0) GD.Print($"VDUMP t={ShotTimes[_shotIndex]:F1} global {bn}: {skel.GetBoneGlobalPose(bi2).Origin} scale={skel.GetBoneGlobalPose(bi2).Basis.Scale}");
		}
		// CPU 蒙皮对照：取若干 surface 顶点计算蒙皮后 AABB
		var mesh = _model.GetNode<MeshInstance3D>("Mesh");
		var am2 = (ArrayMesh)mesh.Mesh;
		var skin2 = mesh.Skin;
		int sc = am2.GetSurfaceCount();
		for (int si = 0; si < sc; si += System.Math.Max(1, sc / 6))
		{
			var arrays = am2.SurfaceGetArrays(si);
			var verts = (Vector3[])arrays[(int)Mesh.ArrayType.Vertex];
			var bonesArr = (int[])arrays[(int)Mesh.ArrayType.Bones];
			var wts = (float[])arrays[(int)Mesh.ArrayType.Weights];
			var min = new Vector3(1e9f, 1e9f, 1e9f); var max = -min;
			int step = System.Math.Max(1, verts.Length / 200);
			for (int vi = 0; vi < verts.Length; vi += step)
			{
				Vector3 acc = Vector3.Zero;
				for (int k = 0; k < 4; k++)
				{
					float w = wts[vi * 4 + k];
					if (w <= 0f) continue;
					int bi3 = bonesArr[vi * 4 + k];
					Transform3D g = skel.GetBoneGlobalPose(bi3);
					Transform3D bind = skin2.GetBindPose(bi3);
					acc += w * (g * bind * verts[vi]);
				}
				min = min.Min(acc); max = max.Max(acc);
			}
			GD.Print($"VDUMP t={ShotTimes[_shotIndex]:F1} surf{si} 顶点{verts.Length} skinnedAABB min={min} max={max}");
		}
		var am = (ArrayMesh)mesh.Mesh;
		var tops = new System.Collections.Generic.List<(float w, string n)>();
		for (int i = 0; i < am.GetBlendShapeCount(); i++)
		{
			float w = mesh.GetBlendShapeValue(i);
			if (Mathf.Abs(w) > 0.01f) tops.Add((w, am.GetBlendShapeName(i)));
		}
		tops.Sort((a, b) => Mathf.Abs(b.w).CompareTo(Mathf.Abs(a.w)));
		foreach (var tp in tops.GetRange(0, System.Math.Min(6, tops.Count)))
			GD.Print($"VDUMP t={ShotTimes[_shotIndex]:F1} morph {tp.n} = {tp.w:F3}");
	}

	private async System.Threading.Tasks.Task Capture()
	{
		DumpBones();
		await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
		Image img = GetViewport().GetTexture().GetImage();
		string path = $"{OutDir}/shot_t{ShotTimes[_shotIndex]:F1}{_suffix}.png";
		img.SavePng(path);
		GD.Print($"VisualTest: 已保存 {path}");
		_shotIndex++;
		if (_shotIndex >= ShotTimes.Length)
		{
			GD.Print("VisualTest: 全部截图完成，退出");
			GetTree().Quit();
		}
	}
}
