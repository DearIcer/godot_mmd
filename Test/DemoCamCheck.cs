using Godot;

namespace GodotMmd.Test;

/// <summary>demo.tscn 相机校验。</summary>
public partial class DemoCamCheck : SceneTree
{
    public override void _Initialize()
    {
        var scene = GD.Load<PackedScene>("res://demo.tscn").Instantiate<Node3D>();
        Root.AddChild(scene);
        var cam = scene.GetNode<Camera3D>("Camera3D");
        Vector3 fwd = -cam.GlobalTransform.Basis.Z;
        Vector3 target = cam.GlobalPosition + fwd * 3.23f;
        GD.Print($"CAM local={cam.Transform.Origin} basisZ={cam.Transform.Basis.Z} pos={cam.GlobalPosition} forward={fwd} 前方3.23m={target} (应≈(-0.29,0.9,-1.56))");
        var model = scene.GetNodeOrNull<Node3D>("PmxModel");
        GD.Print($"CAM model={(model != null)} physics={(model?.GetNodeOrNull<Node3D>("MmdPhysics") != null)} player={(model?.GetNodeOrNull<AnimationPlayer>("AnimationPlayer") != null)}");
        Quit();
    }
}
