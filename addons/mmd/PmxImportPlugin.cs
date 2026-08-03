using Godot;
using GodotMmd.Mmd.Format;
using GodotMmd.Mmd.Runtime;

namespace GodotMmd.Addons.Mmd;

/// <summary>
/// .pmx → PackedScene 编辑器导入器。
/// </summary>
[Tool]
public partial class PmxImportPlugin : EditorImportPlugin
{
    public override string _GetImporterName() => "godot_mmd.pmx";
    public override string _GetVisibleName() => "PMX Model (MMD)";
    public override string[] _GetRecognizedExtensions() => new[] { "pmx" };
    public override string _GetResourceType() => "PackedScene";
    public override string _GetSaveExtension() => "scn";
    public override float _GetPriority() => 1.0f;
    public override int _GetImportOrder() => 0;
    public override int _GetPresetCount() => 1;
    public override string _GetPresetName(int presetIndex) => "Default";

    public override Godot.Collections.Array<Godot.Collections.Dictionary> _GetImportOptions(string path, int presetIndex)
    {
        return new Godot.Collections.Array<Godot.Collections.Dictionary>
        {
            new Godot.Collections.Dictionary
            {
                { "name", "physics/enabled" },
                { "default_value", true },
            },
        };
    }

    public override bool _GetOptionVisibility(string path, StringName optionName, Godot.Collections.Dictionary options) => true;

    public override Error _Import(string sourceFile, string savePath, Godot.Collections.Dictionary options,
        Godot.Collections.Array<string> platformVariants, Godot.Collections.Array<string> genFiles)
    {
        // 解析层使用 System.IO，需要真实文件系统路径
        string fsSourceFile = ProjectSettings.GlobalizePath(sourceFile);
        PMXModel model;
        try
        {
            model = PMXReader.ReadFile(fsSourceFile, strictVersion: false);
        }
        catch (System.Exception e)
        {
            GD.PushError($"PMX 解析失败: {sourceFile}: {e.Message}");
            return Error.ParseError;
        }

        Node3D root;
        try
        {
            root = PmxSceneBuilder.BuildScene(model, fsSourceFile);
        }
        catch (System.Exception e)
        {
            GD.PushError($"PMX 场景构建失败: {sourceFile}: {e.Message}");
            return Error.ParseError;
        }

        // 把所有子节点的 Owner 设为 root，以便 PackedScene 打包
        SetOwnerRecursive(root, root);

        bool physicsEnabled = !options.ContainsKey("physics/enabled") || (bool)options["physics/enabled"];
        if (physicsEnabled)
        {
            var physics = new MmdPhysics
            {
                Name = "MmdPhysics",
                // MmdPhysics 内部会 GlobalizePath，保存 res:// 路径保证工程可移植
                PmxPath = sourceFile,
                SkeletonPath = new NodePath("../Skeleton"),
            };
            root.AddChild(physics);
            physics.Owner = root;
        }

        var packed = new PackedScene();
        Error err = packed.Pack(root);
        if (err != Error.Ok)
        {
            GD.PushError($"PMX 场景打包失败: {err}");
            root.Free();
            return err;
        }

        err = ResourceSaver.Save(packed, $"{savePath}.{_GetSaveExtension()}");
        root.Free();
        if (err != Error.Ok)
            GD.PushError($"PMX 场景保存失败: {err}");
        return err;
    }

    private static void SetOwnerRecursive(Node node, Node owner)
    {
        foreach (Node child in node.GetChildren())
        {
            child.Owner = owner;
            SetOwnerRecursive(child, owner);
        }
    }
}
