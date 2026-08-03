# AGENTS.md

## 工程概况

Godot 4.7 mono (C#, net8.0, Jolt 物理) 的 MMD (PMX/VMD) 导入支持。详细架构、坐标约定与坑见 [README.md](README.md) —— 修改解析/构建/物理代码前必读其中的「坐标与单位约定」和「已踩过的坑」两节。

## 构建与测试

```bash
dotnet build -v q                    # 构建（Godot.NET.Sdk 4.7.0）
# Godot 编辑器可执行文件位于 ~/Desktop/Godot_v4.7-stable_mono_win64/
# 无头验收测试（必须全 PASS）
~/Desktop/Godot_v4.7-stable_mono_win64/Godot_v4.7-stable_mono_win64_console.exe --headless --path . --script res://Test/HeadlessTest.cs
# 渲染截图验证（窗口模式，产物在 Test/shots/）
~/Desktop/Godot_v4.7-stable_mono_win64/Godot_v4.7-stable_mono_win64_console.exe --path . res://Test/visual_test.tscn -- "--times=0.0,2.0,5.0,10.0"
# 编辑器重新导入（PMX/VMD → .scn/.res）
~/Desktop/Godot_v4.7-stable_mono_win64/Godot_v4.7-stable_mono_win64_console.exe --headless --path . --import
```

## 目录职责

- `Mmd/Format/`：纯 .NET 格式解析层（移植自 UnityMMDTools），**无 Godot 依赖**，坐标转换（绕 Y 转 180° + 0.08 缩放）全部在此层完成，下游不要再翻轴。
- `Mmd/Runtime/`：Godot 场景/动画/物理构建层。
- `addons/mmd/`：编辑器导入插件（[Tool]，已在 project.godot 启用）。
- `Test/`：验收测试。`Test/shots/` 为截图产物。
- 模型与动作在 `小红鸢石英式/`（PMX + VMD + 贴图）。

## 约定

- 注释与文档用中文；C# 10（ImplicitUsings, Nullable disable）。
- 解析层行为改动需对照 UnityMMDTools 源码（E:\UnityProject\mmd_tool\Library\PackageCache\com.candidumgames.unitymmdtools@6509c94f4e）。
- 改动骨骼动画/蒙皮/物理后必须重跑 HeadlessTest 与 VisualTest 截图核对。
