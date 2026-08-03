using Godot;

namespace GodotMmd.Test;

/// <summary>
/// 编辑器视口模拟：实例化导入场景但【不加入树】（不触发 _Ready/ResetBonePoses），
/// 检查骨骼 pose 是否已随 .scn 保存为 rest 值。
/// </summary>
public partial class ViewportSim : SceneTree
{
    public override void _Initialize()
    {
        var packed = GD.Load<PackedScene>("res://小红鸢石英式/泠鸢小红鸢正式版.pmx");
        Node3D inst = packed.Instantiate<Node3D>(); // 不 AddChild → _Ready 不执行，模拟编辑器视口
        var skel = inst.GetNode<Skeleton3D>("Skeleton");
        int restMatches = 0, identity = 0;
        for (int i = 0; i < skel.GetBoneCount(); i++)
        {
            Vector3 pose = skel.GetBonePosePosition(i);
            Vector3 rest = skel.GetBoneRest(i).Origin;
            if (pose.DistanceTo(rest) < 1e-5f) restMatches++;
            else if (pose.LengthSquared() < 1e-16f) identity++;
        }
        GD.Print($"VSIM: pose==rest 骨骼数={restMatches}/{skel.GetBoneCount()} identity(坍缩)={identity}");
        GD.Print(restMatches == skel.GetBoneCount() ? "VSIM: 视口将显示正确的 rest 姿势" : "VSIM: 视口仍会坍缩!");
        Quit(restMatches == skel.GetBoneCount() ? 0 : 1);
    }
}
