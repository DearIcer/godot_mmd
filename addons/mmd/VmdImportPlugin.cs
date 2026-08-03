using Godot;
using GodotMmd.Mmd.Format;
using GodotMmd.Mmd.Runtime;

namespace GodotMmd.Addons.Mmd;

/// <summary>
/// .vmd → Animation 编辑器导入器。需要同目录或指定的 PMX 模型提供骨骼 rest 姿势与 morph 表。
/// </summary>
[Tool]
public partial class VmdImportPlugin : EditorImportPlugin
{
    public override string _GetImporterName() => "godot_mmd.vmd";
    public override string _GetVisibleName() => "VMD Motion (MMD)";
    public override string[] _GetRecognizedExtensions() => new[] { "vmd" };
    public override string _GetResourceType() => "Animation";
    public override string _GetSaveExtension() => "res";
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
                // 留空时自动在 VMD 同目录下寻找唯一的 .pmx
                { "name", "model/pmx_path" },
                { "default_value", "" },
                { "property_hint", (long)PropertyHint.FilePath },
                { "hint_string", "*.pmx" },
            },
        };
    }

    public override bool _GetOptionVisibility(string path, StringName optionName, Godot.Collections.Dictionary options) => true;

    public override Error _Import(string sourceFile, string savePath, Godot.Collections.Dictionary options,
        Godot.Collections.Array<string> platformVariants, Godot.Collections.Array<string> genFiles)
    {
        string pmxPath = options.ContainsKey("model/pmx_path") ? (string)options["model/pmx_path"] : "";
        if (!string.IsNullOrEmpty(pmxPath))
            pmxPath = ProjectSettings.GlobalizePath(pmxPath);
        string fsSourceFile = ProjectSettings.GlobalizePath(sourceFile);
        if (string.IsNullOrEmpty(pmxPath))
            pmxPath = FindSiblingPmx(fsSourceFile);
        if (string.IsNullOrEmpty(pmxPath))
        {
            GD.PushError($"VMD 导入需要指定 PMX 模型（导入选项 model/pmx_path）: {sourceFile}");
            return Error.FileNotFound;
        }

        try
        {
            PMXModel model = PMXReader.ReadFile(pmxPath, strictVersion: false);
            VMDAnimation vmd = VMDReader.ReadFile(fsSourceFile);
            Animation animation = VmdAnimationBuilder.BuildAnimation(vmd, model);
            animation.LoopMode = Animation.LoopModeEnum.Linear; // 导入动画默认循环
            return ResourceSaver.Save(animation, $"{savePath}.{_GetSaveExtension()}");
        }
        catch (System.Exception e)
        {
            GD.PushError($"VMD 导入失败: {sourceFile}: {e.Message}");
            return Error.ParseError;
        }
    }

    private static string FindSiblingPmx(string vmdPath)
    {
        string dir = System.IO.Path.GetDirectoryName(vmdPath);
        if (string.IsNullOrEmpty(dir))
            return null;
        string[] pmxFiles = System.IO.Directory.GetFiles(dir, "*.pmx");
        return pmxFiles.Length == 1 ? pmxFiles[0] : null;
    }
}
