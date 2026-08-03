using Godot;
using GodotMmd.Mmd.Format;
using GodotMmd.Mmd.Runtime;

namespace GodotMmd.Test;

/// <summary>
/// 物理回写验证：rest 姿势 + 物理 120 帧，比较布料/头发骨骼姿势是否被刚体驱动。
/// </summary>
public partial class PhysicsVerify : SceneTree
{
    private const string PmxPath = "C:/Users/lijin/Desktop/godot_mmd/小红鸢石英式/泠鸢小红鸢正式版.pmx";

    public override async void _Initialize()
    {
        Node3D scene;
        if (System.Array.Exists(OS.GetCmdlineUserArgs(), a => a == "--imported"))
        {
            scene = GD.Load<PackedScene>("res://小红鸢石英式/泠鸢小红鸢正式版.pmx").Instantiate<Node3D>();
        }
        else
        {
            PMXModel model = PMXReader.ReadFile(PmxPath, strictVersion: false);
            scene = PmxSceneBuilder.BuildScene(model, PmxPath);
            var physics0 = new MmdPhysics { Name = "MmdPhysics", PmxPath = PmxPath, SkeletonPath = new NodePath("../Skeleton") };
            scene.AddChild(physics0);
        }
        var skel = scene.GetNode<Skeleton3D>("Skeleton");
        var physics = scene.GetNode<MmdPhysics>("MmdPhysics");
        // 统计裙/发刚体的 mode 分布
        var model2 = PMXReader.ReadFile(PmxPath, false);
        int m0=0,m1=0,m2=0;
        foreach (var rb in model2.rigidBodies)
        { if ((int)rb.mode==0) m0++; else if ((int)rb.mode==1) m1++; else m2++; }
        GD.Print($"PHY: mode分布 跟随={m0} 纯物理={m1} 物理+对齐={m2}");
        Root.AddChild(scene);
        await ToSignal(this, SignalName.PhysicsFrame);

        // 采样 mode1/2 关联骨骼的初始姿势
        int n = skel.GetBoneCount();
        var initial = new Quaternion[n];
        var initialPos = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            initial[i] = skel.GetBonePoseRotation(i);
            initialPos[i] = skel.GetBonePosePosition(i);
        }

        for (int f = 0; f < 120; f++)
            await ToSignal(this, SignalName.PhysicsFrame);

        int rotChanged = 0, posChanged = 0;
        float maxAng = 0;
        string maxName = "";
        for (int i = 0; i < n; i++)
        {
            Quaternion q = skel.GetBonePoseRotation(i);
            float ang = 2f * Mathf.Acos(Mathf.Clamp(Mathf.Abs(initial[i].Dot(q)), 0f, 1f));
            if (ang > 0.005f) rotChanged++;
            if (skel.GetBonePosePosition(i).DistanceTo(initialPos[i]) > 0.001f) posChanged++;
            if (ang > maxAng) { maxAng = ang; maxName = skel.GetBoneName(i); }
        }
        GD.Print($"PHY: 120帧后旋转变化骨骼={rotChanged} 位置变化骨骼={posChanged} 最大角度={maxAng * 180f / Mathf.Pi:F1}°({maxName})");
        // 刚体本身是否掉落/飘移
        var dyn = physics.DynamicBodies;
        float maxDrop = 0;
        foreach (var b in dyn)
            if (!float.IsNaN(b.GlobalPosition.X))
                maxDrop = Mathf.Max(maxDrop, Mathf.Abs(b.GlobalPosition.Y));
        GD.Print($"PHY: 动态刚体数={dyn.Count} 最大|Y|={maxDrop:F2}");
        GD.Print(rotChanged > 30 ? "PHY: 物理回写生效" : "PHY: 物理回写未生效!");
        Quit(rotChanged > 30 ? 0 : 1);
    }
}
