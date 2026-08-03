# godot_mmd — Godot 4.7 的 MMD 导入支持

在 Godot 4.7 (.NET / C#, Jolt 物理) 中导入 MikuMikuDance 的 PMX 模型与 VMD 动作。
格式解析与坐标转换参考 [UnityMMDTools](https://github.com/DearIcer/UnityMMDTools) 的实现移植。

## 功能

- **PMX 导入**：网格（按材质分 surface）、骨骼（604 骨日文名）、蒙皮、Vertex morph → BlendShape、材质与贴图（含双面/透明判定、工程内贴图引用）。
- **VMD 导入**：骨骼动画（贝塞尔插值求值后按 30fps 烘焙）+ morph 动画（Group morph 按 rate 展开为 Vertex morph）。
- **离线骨骼求解**：烘焙时求解 付与（旋转/移动继承）与 CCD-IK（含逐 link 角度限制、VMD 的 IK 开关帧），无需运行时求解器。
- **物理**：PMX 刚体（球/盒/胶囊）+ Generic6DOFJoint，三种模式（0 跟随骨骼 / 1 纯物理回写 / 2 物理+骨骼对齐），碰撞分组过滤，关节弹簧力模拟（Jolt 无 6DOF 弹簧参数）。Test/PhysicsVerify.cs 可验证回写（120 帧 376 根布料/头发骨骼被刚体驱动）。
- **材质透明策略**：diffuse alpha<1 → Alpha 混合；贴图带 alpha（发丝/睫毛镂空）→ AlphaScissor(0.5)；其余 Opaque（避免裙子等大片材质半透明导致层级错乱）。

## 首次克隆 / 换电脑拉取

`.godot/`（导入缓存与构建产物）不入库，新机器上需重建：

1. 安装 **.NET 8 SDK** 与 **Godot 4.7 .NET (mono) 版**编辑器。
2. 在项目根目录先执行 `dotnet build`（编译出插件与运行时程序集）。
3. 再打开 Godot 编辑器（或执行 `godot --headless --path . --import`），编辑器会通过 `addons/mmd` 导入插件自动把 `.pmx`/`.vmd` 导入为 `.godot/imported/` 下的 `.scn`/`.res`。

如果**没编译就先打开了编辑器**，会看到 `Failed loading resource: res://小红鸢石英式/....pmx` 之类错误——关掉编辑器，执行 `dotnet build` 后删除 `.godot/` 文件夹再重开即可（或在文件系统面板右键 .pmx/.vmd → 重新导入）。

## 使用

1. 把 `.pmx`（含贴图目录）与 `.vmd` 放进项目，编辑器自动导入（插件 `addons/mmd` 已启用）：
   - `.pmx` → `PackedScene`（含 Skeleton3D、MeshInstance3D、MmdPhysics 节点）
   - `.vmd` → `Animation`（需同目录唯一 .pmx 或在导入选项 `model/pmx_path` 指定）
2. 将导入的场景拖入关卡，加 `AnimationPlayer` 播放导入的动画即可。
3. 直接运行本工程（F5，`demo.tscn`，纯声明式场景：实例化导入的 PMX 场景 + AnimationPlayer 自动播放）可看到小红鸢模型循环播放《你的笑容》舞蹈并带物理。模型在舞蹈中朝向 -Z（VMD グ鲁ーブ 转身约 177°），相机在 -Z 侧。

## 代码结构

```
Mmd/Format/          纯 .NET 解析层（无 Godot 依赖，移植自 UnityMMDTools）
  PMXReader.cs       PMX 2.0/2.1 二进制解析（坐标已在解析层统一转换）
  VMDReader.cs       VMD 骨骼/表情/相机/灯光/IK开关帧解析
  MMDBinaryReader.cs 小端读取 + CP932/UTF16/UTF8 文本
Mmd/Runtime/
  PmxSceneBuilder.cs     PMX → Node3D 场景（骨骼/网格/BlendShape/材质）
  VmdAnimationBuilder.cs VMD → Animation（采样→付与/IK求解→逐帧烘焙）
  MmdPhysics.cs          物理运行时节点（刚体驱动与回写、关节、弹簧）
  PmxModel.cs            场景根，_Ready 时 ResetBonePoses（见下文坑 2）
addons/mmd/          编辑器导入插件（PmxImportPlugin / VmdImportPlugin）
Test/HeadlessTest.cs 无头验收测试（20 项断言）
Test/VisualTest.cs   渲染截图测试
demo.tscn            演示场景（主场景）
```

## 坐标与单位约定（关键）

- 统一「绕 Y 转 180°」真旋转（det=+1，与 Unity 版公式完全一致，全部在解析层完成）：
  位置 `(-x, y, -z) * 0.08`（MMD 单位→米），四元数 `(-qx, qy, -qz, qw)`，欧拉角 x/z 取负，关节 limit X/Z 取负并交换 min/max。
- 三角形索引绕序需反转（MMD 是 DirectX CW 正面，Godot 是 CCW 正面）；UV 不翻转 v（Godot 与 DirectX 同为 v=0 在顶部）。
- VMD 旋转左乘 rest 旋转；VMD 帧率 30fps；贝塞尔插值为「对 X 曲线 12 次二分解 t，再取 y(t)」，插值参数取区间右端关键帧。

## 已踩过的坑（不要再犯）

1. **Godot 4.4+ 骨骼动画轨道/pose 是绝对 local**（相对父骨、完全替代 rest，不是 rest 相对增量）：
   位置轨道值 = restLocalPos + VMD 偏移；物理回写 `localPose = parentGlobal⁻¹ · targetSkel`（不含 rest 项）。
   未覆盖骨骼 `GetBonePose` 返回 identity（不是 rest）。
2. **程序构建的 Skeleton3D 必须 `ResetBonePoses()`**，否则未覆盖骨骼 pose=identity 会让蒙皮坍缩（PmxModel._Ready 已处理）。
3. **BlendShape 必须用 `BlendShapeMode.Relative`**（数组存 delta）。Normalized 模式把数组当绝对顶点坐标解释，权重>0 模型会被拉向原点坍缩。
4. `res://` 路径不能传给 System.IO，需 `ProjectSettings.GlobalizePath()`；工程内贴图用 ResourceLoader 引用而非内嵌（否则 .tscn 近 1GB）。
5. 烘焙要给所有非物理骨骼生成轨道：无轨道骨骼在父骨运动时可能拿到过期的全局姿势（物理驱动骨骼由物理每帧写入，不受影响）。

## 验收测试

```bash
# 无头断言（解析/场景/物理/动画 20 项）
Godot_v4.7-stable_mono_win64_console.exe --headless --path . --script res://Test/HeadlessTest.cs
# 渲染截图（-- --no-physics 关物理对比，--times= 指定秒数）
Godot_v4.7-stable_mono_win64_console.exe --path . res://Test/visual_test.tscn -- "--times=0.0,2.0,5.0,10.0"
```

## 物理说明

- 物理只在**运行时**生效（编辑器视口/动画时间轴拖动不模拟物理）。
- 动画烘焙时会排除物理驱动骨骼（刚体 mode1/2 关联骨骼）的轨道：否则 AnimationPlayer 每帧会把物理回写的姿势覆盖回 rest，导致看不到物理效果（mode2 骨骼只保留位置轨道，旋转交给物理）。
- 开关：`MmdPhysics` 节点的 `PhysicsEnabled`；`SimulateJointSprings` 控制关节弹簧力模拟；`WarmupFrames`（默认 15）控制开局预热——此期间动态刚体吸附骨骼并清速度，防止动画首帧未写入时按错误姿势初始化导致开局爆炸。
- 防穿模：mode0 跟随刚体用节点 transform 驱动（Jolt 从连续位移推断速度，高速运动的腿能正确推开裙摆，直接传送会隧穿）；动态刚体开启连续碰撞检测（CCD）。
- 关节弹簧为力模拟（Bullet 电机式弹簧无法 1:1 映射 Jolt），旋转误差用 ZXY 欧拉分解并带阻尼项；若个别模型出现过强回弹，可关闭 `SimulateJointSprings` 仅用关节限位。

## 已知限制

- SDEF 按 BDEF2 处理（忽略 C/R0/R1）；toon/sphere 贴图与描边未实现；UV morph、Bone morph、Material morph 仅解析不应用。
- 关节弹簧为每帧力模拟（Bullet 电机式弹簧无法 1:1 映射 Jolt），物理回写有一帧延迟。
- VMD 相机/灯光帧仅解析不导入。
