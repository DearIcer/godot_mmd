using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using GodotMmd.Mmd.Format;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace GodotMmd.Mmd.Runtime
{
    /// <summary>
    /// 把解析好的 <see cref="PMXModel"/> 构建为 Godot 场景树：
    /// Node3D "PmxModel" ├─ Skeleton3D "Skeleton" └─ MeshInstance3D "Mesh"。
    /// 解析层已完成坐标转换（绕 Y 转 180° 并缩放），本层不做任何坐标转换。
    /// </summary>
    public static class PmxSceneBuilder
    {
        /// <summary>
        /// 构建 PMX 模型场景。pmxPath 用于解析贴图的相对路径。
        /// </summary>
        public static Node3D BuildScene(PMXModel model, string pmxPath)
        {
            Node3D root = new PmxModel { Name = "PmxModel" };

            Skeleton3D skeleton = BuildSkeleton(model, out Transform3D[] globalRests);
            root.AddChild(skeleton);

            MeshInstance3D meshInstance = new MeshInstance3D { Name = "Mesh" };
            meshInstance.Mesh = BuildMesh(model, pmxPath);

            // 蒙皮：bind pose = 骨骼全局 rest 的逆矩阵
            Skin skin = new Skin();
            for (int i = 0; i < globalRests.Length; ++i)
            {
                skin.AddBind(i, globalRests[i].AffineInverse());
            }
            meshInstance.Skin = skin;

            root.AddChild(meshInstance);
            meshInstance.SetSkeletonPath("../Skeleton");
            return root;
        }

        // ---------------- 骨骼 ----------------

        private static Skeleton3D BuildSkeleton(PMXModel model, out Transform3D[] globalRests)
        {
            PMXBone[] bones = model.bones;
            int boneCount = bones.Length;
            Skeleton3D skeleton = new Skeleton3D { Name = "Skeleton" };

            // 骨名去重（Skeleton3D 要求唯一）
            string[] names = new string[boneCount];
            HashSet<string> usedNames = new HashSet<string>();
            for (int i = 0; i < boneCount; ++i)
            {
                string name = string.IsNullOrEmpty(bones[i].originalName) ? $"bone_{i}" : bones[i].originalName;
                string unique = name;
                for (int suffix = 2; !usedNames.Add(unique); ++suffix)
                {
                    unique = $"{name}_{suffix}";
                }
                names[i] = unique;
                skeleton.AddBone(unique);
            }

            // 先全部 AddBone 再设父子关系，避免父骨排在子骨之后导致的问题
            for (int i = 0; i < boneCount; ++i)
            {
                int parent = bones[i].parentBoneIndex;
                if (parent >= 0 && parent < boneCount && parent != i)
                {
                    skeleton.SetBoneParent(i, parent);
                }
            }

            // rest：局部位置 = 模型空间位置差，旋转恒等
            for (int i = 0; i < boneCount; ++i)
            {
                int parent = bones[i].parentBoneIndex;
                NumVec3 local = (parent >= 0 && parent < boneCount && parent != i)
                    ? bones[i].position - bones[parent].position
                    : bones[i].position;
                skeleton.SetBoneRest(i, new Transform3D(Basis.Identity, ToGodot(local)));
            }

            // 显式把 pose 设为 rest（Godot 4.4+ pose 是绝对 local 覆盖，identity 会让蒙皮坍缩）。
            // pose 会随 PackedScene 一起保存，编辑器视口（不执行 _Ready）也能正确显示 rest 姿势。
            for (int i = 0; i < boneCount; ++i)
            {
                Transform3D rest = skeleton.GetBoneRest(i);
                skeleton.SetBonePosePosition(i, rest.Origin);
                skeleton.SetBonePoseRotation(i, Quaternion.Identity);
                skeleton.SetBonePoseScale(i, Vector3.One);
            }

            // 全局 rest 自顶向下累乘（带记忆化，父骨索引可能在子骨之后）
            Transform3D[] rests = new Transform3D[boneCount];
            bool[] computed = new bool[boneCount];
            bool[] visiting = new bool[boneCount];
            for (int i = 0; i < boneCount; ++i)
            {
                ComputeGlobalRest(i);
            }
            globalRests = rests;

            Transform3D ComputeGlobalRest(int i)
            {
                if (computed[i])
                {
                    return rests[i];
                }
                if (visiting[i]) // 防御：父链成环时按根骨处理
                {
                    return Transform3D.Identity;
                }
                visiting[i] = true;
                Transform3D rest = skeleton.GetBoneRest(i);
                int parent = bones[i].parentBoneIndex;
                Transform3D global = (parent >= 0 && parent < boneCount && parent != i)
                    ? ComputeGlobalRest(parent) * rest
                    : rest;
                visiting[i] = false;
                computed[i] = true;
                rests[i] = global;
                return global;
            }

            return skeleton;
        }

        // ---------------- 网格 ----------------

        private static ArrayMesh BuildMesh(PMXModel model, string pmxPath)
        {
            ArrayMesh mesh = new ArrayMesh();
            // Relative：blendshape 数组存增量(delta)，v' = v + Σ w·delta（MMD morph 语义）。
            // Normalized 模式会把数组当绝对顶点坐标解释，权重>0 时模型会被拉向原点坍缩。
            mesh.SetBlendShapeMode(Mesh.BlendShapeMode.Relative);

            // 收集 Vertex 类型 morph，先注册 blendshape 名（必须先于 surface）
            List<int> vertexMorphs = new List<int>();
            HashSet<string> usedMorphNames = new HashSet<string>();
            for (int i = 0; i < model.morphs.Length; ++i)
            {
                if (model.morphs[i].type != PMXMorph.Type.Vertex)
                {
                    continue;
                }
                string name = string.IsNullOrEmpty(model.morphs[i].originalName) ? $"morph_{i}" : model.morphs[i].originalName;
                string unique = name;
                for (int suffix = 2; !usedMorphNames.Add(unique); ++suffix)
                {
                    unique = $"{name}_{suffix}";
                }
                mesh.AddBlendShape(unique);
                vertexMorphs.Add(i);
            }

            // 每个 morph 的全局顶点 delta 数组
            NumVec3[][] morphDeltas = new NumVec3[vertexMorphs.Count][];
            for (int m = 0; m < vertexMorphs.Count; ++m)
            {
                NumVec3[] delta = new NumVec3[model.vertices.Length];
                foreach (PMXMorphOffset offset in model.morphs[vertexMorphs[m]].offsets)
                {
                    if (offset is PMXVertexMorphData vertexOffset && vertexOffset.vertexIndex < delta.Length)
                    {
                        delta[vertexOffset.vertexIndex] += vertexOffset.positionOffset;
                    }
                }
                morphDeltas[m] = delta;
            }

            string pmxDir = Path.GetDirectoryName(Path.GetFullPath(pmxPath)) ?? ".";

            // 每个材质一个 surface
            int indexOffset = 0;
            for (int mi = 0; mi < model.materials.Length; ++mi)
            {
                PMXMaterial material = model.materials[mi];
                int faceIndexCount = material.faceIndexCount;
                if (faceIndexCount <= 0)
                {
                    continue;
                }

                // 顶点按材质内首次出现顺序重映射
                Dictionary<uint, int> remap = new Dictionary<uint, int>();
                List<uint> localToGlobal = new List<uint>();
                int[] localIndices = new int[faceIndexCount];
                for (int k = 0; k < faceIndexCount; ++k)
                {
                    uint globalIndex = model.indices[indexOffset + k];
                    if (!remap.TryGetValue(globalIndex, out int local))
                    {
                        local = localToGlobal.Count;
                        remap.Add(globalIndex, local);
                        localToGlobal.Add(globalIndex);
                    }
                    localIndices[k] = local;
                }
                indexOffset += faceIndexCount;

                int vertexCount = localToGlobal.Count;
                Godot.Vector3[] vertices = new Godot.Vector3[vertexCount];
                Godot.Vector3[] normals = new Godot.Vector3[vertexCount];
                Godot.Vector2[] uvs = new Godot.Vector2[vertexCount];
                int[] boneIndices = new int[vertexCount * 4];
                float[] boneWeights = new float[vertexCount * 4];
                for (int local = 0; local < vertexCount; ++local)
                {
                    PMXVertex vertex = model.vertices[localToGlobal[local]];
                    vertices[local] = ToGodot(vertex.position);
                    normals[local] = ToGodot(vertex.normal);
                    uvs[local] = ToGodot(vertex.uv); // v 不翻转
                    FillSkinWeights(vertex.weight, boneIndices, boneWeights, local * 4);
                }

                // 索引反转绕序（DirectX 顺时针正面 → Godot CCW 正面）
                int[] indices = new int[faceIndexCount];
                for (int t = 0; t < faceIndexCount; t += 3)
                {
                    indices[t] = localIndices[t];
                    indices[t + 1] = localIndices[t + 2];
                    indices[t + 2] = localIndices[t + 1];
                }

                Godot.Collections.Array arrays = new Godot.Collections.Array();
                arrays.Resize((int)Mesh.ArrayType.Max);
                arrays[(int)Mesh.ArrayType.Vertex] = vertices;
                arrays[(int)Mesh.ArrayType.Normal] = normals;
                arrays[(int)Mesh.ArrayType.TexUV] = uvs;
                arrays[(int)Mesh.ArrayType.Bones] = boneIndices;
                arrays[(int)Mesh.ArrayType.Weights] = boneWeights;
                arrays[(int)Mesh.ArrayType.Index] = indices;

                // 每个 surface 都要有全部 blendshape（未受影响顶点 delta 为 0）
                Godot.Collections.Array<Godot.Collections.Array> blendShapes = new Godot.Collections.Array<Godot.Collections.Array>();
                for (int m = 0; m < vertexMorphs.Count; ++m)
                {
                    Godot.Vector3[] positionDelta = new Godot.Vector3[vertexCount];
                    Godot.Vector3[] normalDelta = new Godot.Vector3[vertexCount];
                    for (int local = 0; local < vertexCount; ++local)
                    {
                        positionDelta[local] = ToGodot(morphDeltas[m][localToGlobal[local]]);
                    }
                    Godot.Collections.Array blendArray = new Godot.Collections.Array();
                    blendArray.Resize((int)Mesh.ArrayType.Max);
                    blendArray[(int)Mesh.ArrayType.Vertex] = positionDelta;
                    blendArray[(int)Mesh.ArrayType.Normal] = normalDelta;
                    blendShapes.Add(blendArray);
                }

                int surfaceIndex = mesh.GetSurfaceCount();
                mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays, blendShapes);
                mesh.SurfaceSetMaterial(surfaceIndex, BuildMaterial(material, model, pmxDir));
                if (!string.IsNullOrEmpty(material.originalName))
                {
                    mesh.SurfaceSetName(surfaceIndex, material.originalName);
                }
            }

            return mesh;
        }

        /// <summary>
        /// 填充单顶点的 4 路蒙皮：无效骨丢弃、权重归一化、降序排序、补满 4 项。
        /// SDEF 按 BDEF2 处理（忽略 C/R0/R1）。
        /// </summary>
        private static void FillSkinWeights(PMXWeight weight, int[] boneIndices, float[] boneWeights, int offset)
        {
            int[] srcBones = new int[4];
            float[] srcWeights = new float[4];
            int count = 0;

            void Add(int bone, float w)
            {
                if (bone >= 0 && w > 0.0f)
                {
                    srcBones[count] = bone;
                    srcWeights[count] = w;
                    ++count;
                }
            }

            switch (weight.type)
            {
                case PMXWeight.Type.BDEF1:
                    Add(weight.boneIndex0, 1.0f);
                    break;
                case PMXWeight.Type.BDEF2:
                case PMXWeight.Type.SDEF: // 按 BDEF2 处理
                    Add(weight.boneIndex0, weight.weight0);
                    Add(weight.boneIndex1, 1.0f - weight.weight0);
                    break;
                case PMXWeight.Type.BDEF4:
                case PMXWeight.Type.QDEF:
                    Add(weight.boneIndex0, weight.weight0);
                    Add(weight.boneIndex1, weight.weight1);
                    Add(weight.boneIndex2, weight.weight2);
                    Add(weight.boneIndex3, weight.weight3);
                    break;
            }

            // 全部无效时回退到骨 0 权重 1
            if (count == 0)
            {
                boneIndices[offset] = 0;
                boneWeights[offset] = 1.0f;
                for (int k = 1; k < 4; ++k)
                {
                    boneIndices[offset + k] = 0;
                    boneWeights[offset + k] = 0.0f;
                }
                return;
            }

            // 权重和归一化
            float sum = 0.0f;
            for (int k = 0; k < count; ++k)
            {
                sum += srcWeights[k];
            }
            if (sum <= 0.0f)
            {
                sum = 1.0f;
            }

            // 权重降序排序（简单插入排序，最多 4 项）
            for (int a = 1; a < count; ++a)
            {
                int bone = srcBones[a];
                float w = srcWeights[a];
                int b = a - 1;
                while (b >= 0 && srcWeights[b] < w)
                {
                    srcBones[b + 1] = srcBones[b];
                    srcWeights[b + 1] = srcWeights[b];
                    --b;
                }
                srcBones[b + 1] = bone;
                srcWeights[b + 1] = w;
            }

            for (int k = 0; k < 4; ++k)
            {
                if (k < count)
                {
                    boneIndices[offset + k] = srcBones[k];
                    boneWeights[offset + k] = srcWeights[k] / sum;
                }
                else
                {
                    boneIndices[offset + k] = 0;
                    boneWeights[offset + k] = 0.0f;
                }
            }
        }

        // ---------------- 材质 ----------------

        private static StandardMaterial3D BuildMaterial(PMXMaterial material, PMXModel model, string pmxDir)
        {
            StandardMaterial3D godotMaterial = new StandardMaterial3D();
            if (!string.IsNullOrEmpty(material.originalName))
            {
                godotMaterial.ResourceName = material.originalName;
            }

            NumVec4 diffuse = material.diffuse;
            godotMaterial.AlbedoColor = new Color(diffuse.X, diffuse.Y, diffuse.Z, diffuse.W);

            // 双面 flag → 关闭背面剔除
            godotMaterial.CullMode = (material.drawingFlags & PMXMaterial.DrawingFlags.DoubleSided) != 0
                ? BaseMaterial3D.CullModeEnum.Disabled
                : BaseMaterial3D.CullModeEnum.Back;

            // 主贴图
            bool textureHasAlpha = false;
            if (material.textureIndex >= 0 && material.textureIndex < model.texturePaths.Length)
            {
                string texturePath = ResolveTexturePath(model.texturePaths[material.textureIndex], pmxDir);
                if (texturePath != null)
                {
                    // alpha 检测始终基于源图（BMP 无 alpha，PNG 可能有）
                    using (Image probe = Image.LoadFromFile(texturePath))
                    {
                        if (probe != null)
                            textureHasAlpha = probe.DetectAlpha() != Image.AlphaMode.None;
                    }
                    // 工程内文件优先用 ResourceLoader 引用（PackedScene 只存路径不内嵌，且享受导入压缩）
                    string resPath = ProjectSettings.LocalizePath(texturePath);
                    if (resPath.StartsWith("res://") && ResourceLoader.Exists(resPath))
                    {
                        var tex = ResourceLoader.Load<Texture2D>(resPath);
                        if (tex != null)
                            godotMaterial.AlbedoTexture = tex;
                    }
                    if (godotMaterial.AlbedoTexture == null)
                    {
                        Image image = Image.LoadFromFile(texturePath);
                        if (image != null)
                        {
                            godotMaterial.AlbedoTexture = ImageTexture.CreateFromImage(image);
                        }
                        else
                        {
                            GD.PushWarning($"[PmxSceneBuilder] 贴图加载失败: {texturePath}");
                        }
                    }
                }
            }

            // 透明策略（MMD 惯例）：diffuse alpha<1 → Alpha 混合；
            // 贴图带 alpha（发丝/睫毛类镂空）→ AlphaScissor 裁切（不半透明、无排序问题）；
            // 其余保持 Opaque，避免裙子等大片材质半透明导致的层级错乱。
            if (diffuse.W < 0.999f)
            {
                godotMaterial.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
            }
            else if (textureHasAlpha)
            {
                godotMaterial.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
                godotMaterial.AlphaScissorThreshold = 0.5f;
            }

            return godotMaterial;
        }

        /// <summary>
        /// 解析 PMX 相对贴图路径：相对 PMX 目录拼接；不存在则递归搜索同文件名文件。
        /// </summary>
        private static string ResolveTexturePath(string relativePath, string pmxDir)
        {
            if (string.IsNullOrEmpty(relativePath))
            {
                return null;
            }
            string normalized = relativePath.Replace('\\', '/').TrimStart('/');
            string fullPath = Path.GetFullPath(Path.Combine(pmxDir, normalized));
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
            // 递归搜索同文件名
            try
            {
                string fileName = Path.GetFileName(normalized);
                string[] found = Directory.GetFiles(pmxDir, fileName, SearchOption.AllDirectories);
                if (found.Length > 0)
                {
                    return found[0];
                }
            }
            catch (Exception)
            {
                // 目录不可访问等情况按找不到处理
            }
            GD.PushWarning($"[PmxSceneBuilder] 找不到贴图: {relativePath}");
            return null;
        }

        private static Godot.Vector3 ToGodot(NumVec3 v) => new Godot.Vector3(v.X, v.Y, v.Z);

        private static Godot.Vector2 ToGodot(NumVec2 v) => new Godot.Vector2(v.X, v.Y);
    }
}
