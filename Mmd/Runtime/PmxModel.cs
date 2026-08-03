using Godot;

namespace GodotMmd.Mmd.Runtime
{
    /// <summary>
    /// PMX 模型场景根节点。Godot 4.4+ 骨骼 pose 是绝对 local 覆盖语义，
    /// 未被任何轨道/代码覆盖的骨骼 pose 默认是 identity（会让蒙皮坍缩），
    /// 因此在 _Ready 时显式把所有骨骼 pose 重置为 rest。
    /// </summary>
    [GlobalClass]
    public partial class PmxModel : Node3D
    {
        public override void _Ready()
        {
            GetNodeOrNull<Skeleton3D>("Skeleton")?.ResetBonePoses();
        }
    }
}
