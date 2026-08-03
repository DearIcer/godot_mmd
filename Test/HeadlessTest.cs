using Godot;
using GodotMmd.Mmd.Format;
using GodotMmd.Mmd.Runtime;

namespace GodotMmd.Test;

/// <summary>
/// 无头验收测试：PMX 导入、VMD 导入、物理模拟。
/// 运行: godot --headless --script res://Test/HeadlessTest.cs
/// </summary>
public partial class HeadlessTest : SceneTree
{
	private const string PmxPath = "C:/Users/lijin/Desktop/godot_mmd/小红鸢石英式/泠鸢小红鸢正式版.pmx";
	private const string VmdPath = "C:/Users/lijin/Desktop/godot_mmd/小红鸢石英式/你的笑容动作.vmd";

	private int _failures = 0;

	public override async void _Initialize()
	{
		GD.Print("=== MMD 无头验收测试开始 ===");

		// 1. PMX 解析
		PMXModel model = PMXReader.ReadFile(PmxPath, strictVersion: false);
		Check(model.vertices.Length > 50000, $"PMX 顶点数 {model.vertices.Length}");
		Check(model.bones.Length > 500, $"PMX 骨骼数 {model.bones.Length}");
		Check(model.materials.Length > 50, $"PMX 材质数 {model.materials.Length}");
		Check(model.rigidBodies.Length > 400, $"PMX 刚体数 {model.rigidBodies.Length}");
		Check(model.joints.Length > 700, $"PMX 关节数 {model.joints.Length}");

		// 2. 场景构建
		Node3D scene = PmxSceneBuilder.BuildScene(model, PmxPath);
		var skeleton = scene.GetNode<Skeleton3D>("Skeleton");
		var mesh = scene.GetNode<MeshInstance3D>("Mesh");
		Check(skeleton.GetBoneCount() == model.bones.Length, $"骨骼节点数 {skeleton.GetBoneCount()}");
		var arrayMesh = (ArrayMesh)mesh.Mesh;
		Check(arrayMesh.GetSurfaceCount() == model.materials.Length, $"Mesh surface 数 {arrayMesh.GetSurfaceCount()}");
		Check(arrayMesh.GetBlendShapeCount() > 60, $"BlendShape 数 {arrayMesh.GetBlendShapeCount()}");

		int texCount = 0;
		for (int i = 0; i < arrayMesh.GetSurfaceCount(); i++)
		{
			if (arrayMesh.SurfaceGetMaterial(i) is StandardMaterial3D mat && mat.AlbedoTexture != null)
				texCount++;
		}
		Check(texCount > 30, $"带贴图的 surface 数 {texCount}");

		Aabb aabb = mesh.GetAabb();
		Check(aabb.Size.Y > 1.2f && aabb.Size.Y < 2.0f, $"模型高度 {aabb.Size.Y:F2}m");
		GD.Print($"AABB: {aabb}");

		// 3. 物理
		var physics = new MmdPhysics { Name = "MmdPhysics", PmxPath = PmxPath, SkeletonPath = new NodePath("../Skeleton") };
		scene.AddChild(physics);
		Root.AddChild(scene);
		await ToSignal(this, SignalName.PhysicsFrame);
		Check(physics.RigidBodyCount == model.rigidBodies.Length, $"物理刚体节点数 {physics.RigidBodyCount}");
		Check(physics.JointCount == model.joints.Length, $"物理关节节点数 {physics.JointCount}");

		// 记录若干动态刚体初始位置，模拟 120 帧后检查是否运动且无 NaN
		var dynamicBodies = physics.DynamicBodies;
		Check(dynamicBodies.Count > 100, $"动态刚体数 {dynamicBodies.Count}");
		Vector3[] before = new Vector3[dynamicBodies.Count];
		for (int i = 0; i < dynamicBodies.Count; i++)
			before[i] = dynamicBodies[i].GlobalPosition;

		for (int f = 0; f < 120; f++)
			await ToSignal(this, SignalName.PhysicsFrame);

		int moved = 0, nan = 0;
		for (int i = 0; i < dynamicBodies.Count; i++)
		{
			Vector3 p = dynamicBodies[i].GlobalPosition;
			if (float.IsNaN(p.X) || float.IsNaN(p.Y) || float.IsNaN(p.Z)) nan++;
			else if (p.DistanceTo(before[i]) > 0.001f) moved++;
		}
		Check(nan == 0, $"NaN 刚体数 {nan}");
		Check(moved > dynamicBodies.Count / 2, $"物理运动后发生位移的刚体 {moved}/{dynamicBodies.Count}");

		// 骨骼姿势无 NaN
		bool boneNan = false;
		for (int b = 0; b < skeleton.GetBoneCount(); b++)
		{
			Vector3 o = skeleton.GetBoneGlobalPose(b).Origin;
			if (float.IsNaN(o.X) || float.IsNaN(o.Y) || float.IsNaN(o.Z)) { boneNan = true; break; }
		}
		Check(!boneNan, "骨骼全局姿势无 NaN");

		// 4. VMD 动画
		VMDAnimation vmd = VMDReader.ReadFile(VmdPath);
		Animation anim = VmdAnimationBuilder.BuildAnimation(vmd, model);
		Check(anim.GetTrackCount() > 300, $"动画轨道数 {anim.GetTrackCount()}");
		Check(anim.Length > 100, $"动画长度 {anim.Length:F1}s");

		var player = new AnimationPlayer { Name = "AnimationPlayer" };
		scene.AddChild(player);
		var lib = new AnimationLibrary();
		lib.AddAnimation("vmd", anim);
		player.AddAnimationLibrary("", lib);
		player.Play("vmd");
		player.Seek(2.0, true);
		player.Advance(0.0);

		// 检查骨骼姿势偏离 rest（动画生效）
		int movedBones = 0;
		for (int b = 0; b < skeleton.GetBoneCount(); b++)
		{
			Quaternion pose = skeleton.GetBonePoseRotation(b);
			Quaternion rest = skeleton.GetBoneRest(b).Basis.GetRotationQuaternion();
			if (Mathf.Abs(pose.Dot(rest)) < 0.9999f) movedBones++;
		}
		Check(movedBones > 50, $"动画后姿势变化的骨骼数 {movedBones}");

		// 检查 blendshape 生效
		float maxBlend = 0f;
		for (int i = 0; i < arrayMesh.GetBlendShapeCount(); i++)
			maxBlend = Mathf.Max(maxBlend, Mathf.Abs(mesh.GetBlendShapeValue(i)));
		Check(maxBlend > 0.01f, $"最大 BlendShape 权重 {maxBlend:F3}");

		GD.Print(_failures == 0 ? "=== 全部测试通过 ===" : $"=== {_failures} 项测试失败 ===");
		Quit(_failures == 0 ? 0 : 1);
	}

	private void Check(bool ok, string what)
	{
		GD.Print($"{(ok ? "PASS" : "FAIL")}: {what}");
		if (!ok) _failures++;
	}
}
