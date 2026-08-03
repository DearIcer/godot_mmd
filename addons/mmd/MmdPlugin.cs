using Godot;

namespace GodotMmd.Addons.Mmd;

/// <summary>
/// MMD 导入插件入口：注册 PMX / VMD 编辑器导入器。
/// </summary>
[Tool]
public partial class MmdPlugin : EditorPlugin
{
    private EditorImportPlugin _pmxImporter;
    private EditorImportPlugin _vmdImporter;

    public override void _EnterTree()
    {
        _pmxImporter = new PmxImportPlugin();
        _vmdImporter = new VmdImportPlugin();
        AddImportPlugin(_pmxImporter);
        AddImportPlugin(_vmdImporter);
    }

    public override void _ExitTree()
    {
        if (_pmxImporter != null)
        {
            RemoveImportPlugin(_pmxImporter);
            _pmxImporter = null;
        }
        if (_vmdImporter != null)
        {
            RemoveImportPlugin(_vmdImporter);
            _vmdImporter = null;
        }
    }
}
