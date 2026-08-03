using Godot;

namespace GodotMmd.Test;

/// <summary>demo.tscn 实跑截图：实例化 demo，跑 N 帧后截图退出。</summary>
public partial class DemoShot : SceneTree
{
    public override async void _Initialize()
    {
        var scene = GD.Load<PackedScene>("res://demo.tscn").Instantiate<Node3D>();
        Root.AddChild(scene);
        double t = 8.0;
        string[] args = OS.GetCmdlineUserArgs();
        if (args.Length > 0) double.TryParse(args[0], out t);
        var player = scene.GetNode<AnimationPlayer>("PmxModel/AnimationPlayer");
        player.Seek(t, true);
        for (int i = 0; i < 60; i++)
            await ToSignal(this, SignalName.PhysicsFrame);
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        Root.GetViewport().GetTexture().GetImage().SavePng("C:/Users/lijin/Desktop/godot_mmd/Test/shots/demo_run.png");
        GD.Print("DEMOSHOT saved");
        Quit();
    }
}
