using System;
using System.Collections.Generic;
using System.Numerics;
using Godot;
using GodotMmd.Mmd.Format;
using Vector3 = System.Numerics.Vector3;

namespace GodotMmd.Mmd.Runtime
{
    /// <summary>
    /// Builds a Godot <see cref="Animation"/> from a parsed VMD motion and a PMX model. VMD data is raw (MMD units, right-handed MMD space) while PMX data is already converted to engine space, so all VMD-side conversion (scale 0.08, X/Z negation) happens here.
    /// <para>
    /// Bone motion is produced by an offline solver mirroring the MMD runtime: per frame (30 fps) the keyed bones are sampled (with VMD Bezier interpolation), then bones are processed in (transformLevel, index) order applying rotation/translation inherit (付与) constraints, and IK chains are solved with CCD (per-link angle limits clamped via ZXY Euler decomposition). The solved local transforms are baked into linear Position3D/Rotation3D tracks (Godot 4 bone tracks are absolute parent-relative locals, so position = restLocalPos + solvedOffset). AfterPhysics is ignored (no physics during baking).
    /// </para>
    /// </summary>
    public static class VmdAnimationBuilder
    {
        private const float FrameRate = 30.0f;
        private const float UnitScale = MMDConstants.k_MMDUnitToUnityUnit;

        /// <summary>Squared-distance epsilon for IK convergence and degenerate-vector detection.</summary>
        private const float IkEpsilon = 1e-6f;

        /// <summary>Temporary debug switch: log per-iteration IK distances to stdout.</summary>
        public static bool DebugIkLog = false;

        /// <summary>Threshold below which a solved bone pose counts as rest (position offset length / quaternion vector-part length).</summary>
        private const float RestDeviationThreshold = 1e-5f;
        private const float RestDeviationThresholdSq = RestDeviationThreshold * RestDeviationThreshold;

        /// <summary>
        /// A single VMD key converted to engine space: position is the local offset relative to the bone rest pose, rotation is the converted local rotation delta (still to be left-multiplied by the rest rotation).
        /// </summary>
        private struct ConvertedBoneKey
        {
            public uint frame;
            public Vector3 position;
            public System.Numerics.Quaternion rotation;
            public VMDBoneInterpolation interpolation;
        }

        /// <summary>Forward-only sampler over a bone's sorted converted keys, clamping outside the key range.</summary>
        private sealed class BoneKeySampler
        {
            public readonly ConvertedBoneKey[] keys;
            public int cursor;

            public BoneKeySampler(ConvertedBoneKey[] keys)
            {
                this.keys = keys;
            }

            public void Sample(uint frame, out Vector3 position, out System.Numerics.Quaternion rotation)
            {
                ConvertedBoneKey[] k = keys;
                while (cursor + 1 < k.Length && k[cursor + 1].frame <= frame)
                    ++cursor;

                ConvertedBoneKey from = k[cursor];
                if (frame <= from.frame || cursor + 1 >= k.Length)
                {
                    position = from.position;
                    rotation = from.rotation;
                    return;
                }

                ConvertedBoneKey to = k[cursor + 1];
                // Interpolation curves are taken from the right (later) key of the interval.
                float t = (float)(frame - from.frame) / (to.frame - from.frame);
                position = new Vector3(
                    from.position.X + (to.position.X - from.position.X) * EvaluateBezier(to.interpolation.positionX, t),
                    from.position.Y + (to.position.Y - from.position.Y) * EvaluateBezier(to.interpolation.positionY, t),
                    from.position.Z + (to.position.Z - from.position.Z) * EvaluateBezier(to.interpolation.positionZ, t));
                float rotT = EvaluateBezier(to.interpolation.rotation, t);
                rotation = System.Numerics.Quaternion.Normalize(System.Numerics.Quaternion.Slerp(from.rotation, to.rotation, rotT));
            }
        }

        /// <summary>
        /// Builds a Godot animation from a VMD motion and a PMX model.
        /// </summary>
        /// <param name="vmd">Parsed VMD animation (raw MMD data).</param>
        /// <param name="model">Parsed PMX model (engine space, used for bone rest poses and morph definitions).</param>
        /// <param name="skeletonNodeName">Name of the Skeleton3D node the bone tracks target.</param>
        /// <param name="meshNodeName">Name of the MeshInstance3D node the blend shape tracks target.</param>
        /// <param name="respectIkToggles">When true (default), VMD show/IK frames enable or disable individual IK chains over time; when false, every IK chain is solved on every frame.</param>
        /// <returns>The baked animation; tracks use linear interpolation.</returns>
        public static Animation BuildAnimation(VMDAnimation vmd, PMXModel model, string skeletonNodeName = "Skeleton", string meshNodeName = "Mesh", bool respectIkToggles = true)
        {
            if (vmd == null) throw new ArgumentNullException(nameof(vmd));
            if (model == null) throw new ArgumentNullException(nameof(model));

            Animation animation = new Animation();
            uint maxFrame = 0;

            maxFrame = Math.Max(maxFrame, BuildBoneTracks(vmd, model, skeletonNodeName, animation, respectIkToggles));
            maxFrame = Math.Max(maxFrame, BuildMorphTracks(vmd, model, meshNodeName, animation));

            animation.Length = maxFrame / FrameRate;
            return animation;
        }

        // ------------------------------------------------------------------
        // Bone tracks (offline 付与 + IK solver, baked per frame)
        // ------------------------------------------------------------------

        private static uint BuildBoneTracks(VMDAnimation vmd, PMXModel model, string skeletonNodeName, Animation animation, bool respectIkToggles)
        {
            PMXBone[] bones = model.bones;
            int boneCount = bones.Length;

            // Bone lookup by original (Japanese) name, matching VMD bone names decoded with CP932.
            Dictionary<string, int> boneIndexByName = new Dictionary<string, int>(boneCount);
            for (int i = 0; i < boneCount; ++i)
            {
                if (!boneIndexByName.ContainsKey(bones[i].originalName))
                    boneIndexByName.Add(bones[i].originalName, i);
            }

            // Group and convert VMD bone frames per bone.
            Dictionary<int, List<ConvertedBoneKey>> keysByBone = new Dictionary<int, List<ConvertedBoneKey>>();
            foreach (VMDBoneFrame frame in vmd.boneFrames)
            {
                if (!boneIndexByName.TryGetValue(frame.boneName, out int boneIndex))
                    continue; // Frame targets a bone the model does not have; skip.

                if (!keysByBone.TryGetValue(boneIndex, out List<ConvertedBoneKey> keys))
                {
                    keys = new List<ConvertedBoneKey>();
                    keysByBone.Add(boneIndex, keys);
                }
                keys.Add(new ConvertedBoneKey
                {
                    frame = frame.frame,
                    position = new Vector3(-frame.position.X, frame.position.Y, -frame.position.Z) * UnitScale,
                    rotation = System.Numerics.Quaternion.Normalize(
                        new System.Numerics.Quaternion(-frame.rotation.X, frame.rotation.Y, -frame.rotation.Z, frame.rotation.W)),
                    interpolation = frame.interpolation,
                });
            }

            // Samplers and the global bake range.
            BoneKeySampler[] samplers = new BoneKeySampler[boneCount];
            uint maxFrame = 0;
            foreach (KeyValuePair<int, List<ConvertedBoneKey>> pair in keysByBone)
            {
                pair.Value.Sort((a, b) => a.frame.CompareTo(b.frame));
                samplers[pair.Key] = new BoneKeySampler(pair.Value.ToArray());
                uint last = pair.Value[pair.Value.Count - 1].frame;
                if (last > maxFrame)
                    maxFrame = last;
            }

            // Static bone data: rest local pose (PMX bones have identity rest rotation), hierarchy, solve order, IK controllers.
            Vector3[] restLocalPos = new Vector3[boneCount];
            int[] parents = new int[boneCount];
            PMXIK[] ikByBone = new PMXIK[boneCount];
            for (int i = 0; i < boneCount; ++i)
            {
                parents[i] = bones[i].parentBoneIndex >= 0 && bones[i].parentBoneIndex < boneCount && bones[i].parentBoneIndex != i
                    ? bones[i].parentBoneIndex
                    : -1;
                restLocalPos[i] = parents[i] >= 0 ? bones[i].position - bones[parents[i]].position : bones[i].position;
                if (bones[i].ik != null && bones[i].ik.targetBoneIndex >= 0 && bones[i].ik.links.Length > 0)
                    ikByBone[i] = bones[i].ik;
            }

            int[] order = new int[boneCount];
            for (int i = 0; i < boneCount; ++i)
                order[i] = i;
            Array.Sort(order, (a, b) =>
            {
                int byLevel = bones[a].transformLevel.CompareTo(bones[b].transformLevel);
                return byLevel != 0 ? byLevel : a.CompareTo(b);
            });

            // VMD show/IK toggles: per IK controller a step track of enabled states (MMD default is enabled).
            bool[][] ikEnabledByFrame = new bool[boneCount][];
            if (respectIkToggles)
            {
                Dictionary<int, List<VMDIKToggleFrame>> togglesByBone = new Dictionary<int, List<VMDIKToggleFrame>>();
                foreach (VMDShowIKFrame showFrame in vmd.showIKFrames)
                {
                    foreach (VMDIKToggleFrame toggle in showFrame.ikToggles)
                    {
                        if (!boneIndexByName.TryGetValue(toggle.boneName, out int toggleBone) || ikByBone[toggleBone] == null)
                            continue;
                        if (!togglesByBone.TryGetValue(toggleBone, out List<VMDIKToggleFrame> toggles))
                        {
                            toggles = new List<VMDIKToggleFrame>();
                            togglesByBone.Add(toggleBone, toggles);
                        }
                        toggles.Add(toggle);
                    }
                }
                foreach (KeyValuePair<int, List<VMDIKToggleFrame>> pair in togglesByBone)
                {
                    pair.Value.Sort((a, b) => a.frame.CompareTo(b.frame));
                    bool[] enabled = new bool[maxFrame + 1];
                    bool state = true;
                    int toggleIndex = 0;
                    for (uint frame = 0; frame <= maxFrame; ++frame)
                    {
                        while (toggleIndex < pair.Value.Count && pair.Value[toggleIndex].frame <= frame)
                            state = pair.Value[toggleIndex++].enabled;
                        enabled[frame] = state;
                    }
                    ikEnabledByFrame[pair.Key] = enabled;
                }
            }

            // Per-frame solver state.
            Vector3[] posOffset = new Vector3[boneCount];       // solved local position offset from rest
            System.Numerics.Quaternion[] rot = new System.Numerics.Quaternion[boneCount];      // solved local rotation before IK
            System.Numerics.Quaternion[] ikRot = new System.Numerics.Quaternion[boneCount];    // per-bone IK rotation accumulator
            System.Numerics.Quaternion[] worldRot = new System.Numerics.Quaternion[boneCount];
            Vector3[] worldPos = new Vector3[boneCount];

            // Bake output. Godot bone poses default to identity (rest is NOT applied to bones untouched by
            // tracks), so every bone needs at least one key defining its local pose; otherwise it collapses
            // toward the skeleton origin. Bones that ever deviate from rest are baked densely over the full
            // range; bones that stay at rest get a single constant rest key (held for the whole animation).
            List<Godot.Vector3>[] outPos = new List<Godot.Vector3>[boneCount];
            List<Godot.Quaternion>[] outRot = new List<Godot.Quaternion>[boneCount];
            bool[] everDeviates = new bool[boneCount];
            System.Numerics.Quaternion[] previousOutRot = new System.Numerics.Quaternion[boneCount];
            for (int i = 0; i < boneCount; ++i)
            {
                outPos[i] = new List<Godot.Vector3>((int)maxFrame + 1);
                outRot[i] = new List<Godot.Quaternion>((int)maxFrame + 1);
                previousOutRot[i] = System.Numerics.Quaternion.Identity;
            }

            for (uint frame = 0; frame <= maxFrame; ++frame)
            {
                for (int i = 0; i < boneCount; ++i)
                    ikRot[i] = System.Numerics.Quaternion.Identity;

                // Forward pass in (transformLevel, index) order: sample keys, apply 付与, FK, then IK when reaching a controller.
                for (int oi = 0; oi < boneCount; ++oi)
                {
                    int i = order[oi];
                    PMXBone bone = bones[i];

                    BoneKeySampler sampler = samplers[i];
                    if (sampler != null)
                    {
                        sampler.Sample(frame, out posOffset[i], out rot[i]);
                    }
                    else
                    {
                        posOffset[i] = Vector3.Zero;
                        rot[i] = System.Numerics.Quaternion.Identity;
                    }

                    int constraintTarget = bone.constraintTargetIndex;
                    if (constraintTarget >= 0 && constraintTarget < boneCount && bone.constraintInfluence != 0.0f)
                    {
                        float rate = bone.constraintInfluence;
                        if ((bone.flags & PMXBone.Flags.RotationConstraint) != 0)
                        {
                            System.Numerics.Quaternion sourceRot = System.Numerics.Quaternion.Normalize(rot[constraintTarget] * ikRot[constraintTarget]);
                            System.Numerics.Quaternion weighted = rate >= 0.0f
                                ? System.Numerics.Quaternion.Slerp(System.Numerics.Quaternion.Identity, sourceRot, rate)
                                : System.Numerics.Quaternion.Slerp(System.Numerics.Quaternion.Identity, System.Numerics.Quaternion.Inverse(sourceRot), -rate);
                            rot[i] = System.Numerics.Quaternion.Normalize(weighted * rot[i]);
                        }
                        if ((bone.flags & PMXBone.Flags.TranslationConstraint) != 0)
                        {
                            posOffset[i] += posOffset[constraintTarget] * rate;
                        }
                    }

                    UpdateWorldTransform(i, parents, restLocalPos, posOffset, rot, ikRot, worldRot, worldPos);

                    PMXIK ik = ikByBone[i];
                    if (ik != null && (ikEnabledByFrame[i] == null || ikEnabledByFrame[i][frame]))
                        SolveIK(i, ik, parents, restLocalPos, posOffset, rot, ikRot, worldRot, worldPos);
                }

                // Record solved locals for all bones.
                // 注意：强制所有骨骼都生成密集轨道（everDeviates 恒 true）。
                // Godot 4.7 的骨骼脏标记更新对「没有轨道、但父骨在动」的骨骼可能保留过期全局姿势，
                // 导致蒙皮顶点被拉向骨架原点（网格撕裂）。
                for (int i = 0; i < boneCount; ++i)
                {
                    System.Numerics.Quaternion solvedRot = System.Numerics.Quaternion.Normalize(rot[i] * ikRot[i]);
                    everDeviates[i] = true;
                    // Keep the shortest path between adjacent baked keys.
                    if (System.Numerics.Quaternion.Dot(solvedRot, previousOutRot[i]) < 0.0f)
                        solvedRot = -solvedRot;
                    previousOutRot[i] = solvedRot;

                    Vector3 localPos = restLocalPos[i] + posOffset[i];
                    outPos[i].Add(new Godot.Vector3(localPos.X, localPos.Y, localPos.Z));
                    outRot[i].Add(new Godot.Quaternion(solvedRot.X, solvedRot.Y, solvedRot.Z, solvedRot.W));
                }
            }

            // 物理驱动骨骼的轨道排除：
            // AnimationPlayer 在 idle 阶段每帧写入所有轨道，会把 _physics_process 里物理回写的姿势覆盖掉。
            // mode1(纯物理) 骨骼：两条轨道都不生成；mode2(物理+骨骼对齐) 骨骼：只生成位置轨道（旋转交给物理）。
            var physicsFull = new bool[boneCount];
            var physicsRotOnly = new bool[boneCount];
            foreach (PMXRigidBody rb in model.rigidBodies)
            {
                if (rb.relatedBoneIndex < 0 || rb.relatedBoneIndex >= boneCount)
                    continue;
                if (rb.mode == PMXRigidBody.Mode.Dynamic)
                    physicsFull[rb.relatedBoneIndex] = true;
                else if (rb.mode == PMXRigidBody.Mode.DynamicBoneAligned && !physicsFull[rb.relatedBoneIndex])
                    physicsRotOnly[rb.relatedBoneIndex] = true;
            }

            int totalKeyCount = (int)maxFrame + 1;
            for (int i = 0; i < boneCount; ++i)
            {
                if (!everDeviates[i] || physicsFull[i])
                    continue;
                int keyCount = totalKeyCount;
                NodePath trackPath = new NodePath(skeletonNodeName + ":" + bones[i].originalName);

                int positionTrack = animation.AddTrack(Animation.TrackType.Position3D);
                animation.TrackSetPath(positionTrack, trackPath);
                animation.TrackSetInterpolationType(positionTrack, Animation.InterpolationType.Linear);
                for (int k = 0; k < keyCount; ++k)
                    animation.PositionTrackInsertKey(positionTrack, k / FrameRate, outPos[i][k]);

                if (physicsRotOnly[i])
                    continue; // 旋转由物理回写

                int rotationTrack = animation.AddTrack(Animation.TrackType.Rotation3D);
                animation.TrackSetPath(rotationTrack, trackPath);
                animation.TrackSetInterpolationType(rotationTrack, Animation.InterpolationType.Linear);
                for (int k = 0; k < keyCount; ++k)
                    animation.RotationTrackInsertKey(rotationTrack, k / FrameRate, outRot[i][k]);
            }

            return maxFrame;
        }

        /// <summary>
        /// Recomputes a bone's model-space transform from its solved local transform and its parent's current world transform.
        /// </summary>
        private static void UpdateWorldTransform(int boneIndex, int[] parents, Vector3[] restLocalPos, Vector3[] posOffset,
            System.Numerics.Quaternion[] rot, System.Numerics.Quaternion[] ikRot,
            System.Numerics.Quaternion[] worldRot, Vector3[] worldPos)
        {
            System.Numerics.Quaternion solvedRot = System.Numerics.Quaternion.Normalize(rot[boneIndex] * ikRot[boneIndex]);
            Vector3 localPos = restLocalPos[boneIndex] + posOffset[boneIndex];
            int parent = parents[boneIndex];
            if (parent < 0)
            {
                worldRot[boneIndex] = solvedRot;
                worldPos[boneIndex] = localPos;
            }
            else
            {
                worldRot[boneIndex] = System.Numerics.Quaternion.Normalize(worldRot[parent] * solvedRot);
                worldPos[boneIndex] = worldPos[parent] + Vector3.Transform(localPos, worldRot[parent]);
            }
        }

        // ------------------------------------------------------------------
        // CCD IK solver
        // ------------------------------------------------------------------

        /// <summary>
        /// Solves one IK chain with CCD: iterates links from the effector side upward, rotating each link (clamped to the per-step angle limit and per-link Euler limits) so the target bone approaches the controller bone position. Only the link chain and target world transforms are recomputed.
        /// </summary>
        private static void SolveIK(int controllerBone, PMXIK ik, int[] parents, Vector3[] restLocalPos, Vector3[] posOffset,
            System.Numerics.Quaternion[] rot, System.Numerics.Quaternion[] ikRot,
            System.Numerics.Quaternion[] worldRot, Vector3[] worldPos)
        {
            int target = ik.targetBoneIndex;
            PMXIKLink[] links = ik.links;
            for (int i = 0; i < links.Length; ++i)
                ikRot[links[i].boneIndex] = System.Numerics.Quaternion.Identity;

            Vector3 goal = worldPos[controllerBone];
            if ((worldPos[target] - goal).LengthSquared() <= IkEpsilon)
                return;

            int iterations = Math.Max(1, ik.iterations);
            for (int iteration = 0; iteration < iterations; ++iteration)
            {
                if (DebugIkLog) System.Console.WriteLine($"  IK iter {iteration}: dist={MathF.Sqrt((worldPos[target] - goal).LengthSquared())}");
                bool reflectLimitedAngle = iteration < iterations / 2;
                for (int linkIndex = 0; linkIndex < links.Length; ++linkIndex)
                {
                    PMXIKLink link = links[linkIndex];
                    int b = link.boneIndex;

                    Vector3 linkPos = worldPos[b];
                    Vector3 effectorToLink = linkPos - worldPos[target];
                    Vector3 goalToLink = linkPos - goal;
                    if (effectorToLink.LengthSquared() <= IkEpsilon || goalToLink.LengthSquared() <= IkEpsilon)
                        continue;

                    effectorToLink = Vector3.Normalize(effectorToLink);
                    goalToLink = Vector3.Normalize(goalToLink);
                    Vector3 axis = Vector3.Cross(effectorToLink, goalToLink);
                    float axisLengthSq = axis.LengthSquared();
                    if (axisLengthSq <= IkEpsilon && link.hasAngleLimit)
                        continue;

                    int parent = parents[b];
                    System.Numerics.Quaternion inverseParentWorldRot = parent >= 0
                        ? System.Numerics.Quaternion.Conjugate(worldRot[parent])
                        : System.Numerics.Quaternion.Identity;

                    Vector3 localAxis;
                    if (axisLengthSq > IkEpsilon)
                    {
                        localAxis = Vector3.Transform(Vector3.Normalize(axis), inverseParentWorldRot);
                        float localAxisLengthSq = localAxis.LengthSquared();
                        if (localAxisLengthSq > IkEpsilon)
                            localAxis = Vector3.Normalize(localAxis);
                    }
                    else
                    {
                        localAxis = Vector3.Transform(effectorToLink, inverseParentWorldRot);
                    }
                    if (localAxis.LengthSquared() <= IkEpsilon)
                        localAxis = FindDeterministicLocalAxis(Vector3.Transform(effectorToLink, inverseParentWorldRot));

                    float dot = Math.Clamp(Vector3.Dot(effectorToLink, goalToLink), -1.0f, 1.0f);
                    float maxAngle = link.hasAngleLimit ? ik.angleLimit * (linkIndex + 1) : ik.angleLimit;
                    float angle = MathF.Min(MathF.Acos(dot), maxAngle);

                    System.Numerics.Quaternion localDelta = System.Numerics.Quaternion.CreateFromAxisAngle(localAxis, angle);
                    System.Numerics.Quaternion currentLocal = System.Numerics.Quaternion.Normalize(rot[b] * ikRot[b]);
                    System.Numerics.Quaternion nextLocal = System.Numerics.Quaternion.Normalize(localDelta * currentLocal);
                    System.Numerics.Quaternion solvedIkRot = System.Numerics.Quaternion.Normalize(System.Numerics.Quaternion.Conjugate(rot[b]) * nextLocal);

                    if (link.hasAngleLimit)
                    {
                        // Clamp the full local rotation (keyed * IK) to the link's Euler limits via ZXY decomposition.
                        System.Numerics.Quaternion fullLocal = System.Numerics.Quaternion.Normalize(rot[b] * solvedIkRot);
                        Vector3 euler = DecomposeZXY(fullLocal);
                        euler.X = LimitAngleAxis(euler.X, link.lowerLimit.X, link.upperLimit.X, reflectLimitedAngle);
                        euler.Y = LimitAngleAxis(euler.Y, link.lowerLimit.Y, link.upperLimit.Y, reflectLimitedAngle);
                        euler.Z = LimitAngleAxis(euler.Z, link.lowerLimit.Z, link.upperLimit.Z, reflectLimitedAngle);
                        System.Numerics.Quaternion recomposed = ComposeZXY(euler);
                        solvedIkRot = System.Numerics.Quaternion.Normalize(System.Numerics.Quaternion.Conjugate(rot[b]) * recomposed);
                    }

                    ikRot[b] = solvedIkRot;

                    // Forward-kinematics refresh along the chain (root-most affected link first) and the target.
                    for (int j = linkIndex; j >= 0; --j)
                        UpdateWorldTransform(links[j].boneIndex, parents, restLocalPos, posOffset, rot, ikRot, worldRot, worldPos);
                    UpdateWorldTransform(target, parents, restLocalPos, posOffset, rot, ikRot, worldRot, worldPos);

                    if ((worldPos[target] - goal).LengthSquared() <= IkEpsilon)
                        return;
                }
            }
        }

        private static Vector3 FindDeterministicLocalAxis(Vector3 localDirection)
        {
            localDirection = Vector3.Normalize(localDirection);
            Vector3 reference = MathF.Abs(localDirection.X) < 0.75f ? Vector3.UnitX : Vector3.UnitY;
            return Vector3.Normalize(Vector3.Cross(localDirection, reference));
        }

        /// <summary>Clamps one Euler axis to [lower, upper], optionally mirroring the overshoot back into the range (used for the first half of IK iterations, matching the reference MMD solver).</summary>
        private static float LimitAngleAxis(float angle, float lowerLimit, float upperLimit, bool reflectLimitedAngle)
        {
            if (angle < lowerLimit)
            {
                float reflected = 2.0f * lowerLimit - angle;
                return reflected <= upperLimit && reflectLimitedAngle ? reflected : lowerLimit;
            }
            if (angle > upperLimit)
            {
                float reflected = 2.0f * upperLimit - angle;
                return reflected >= lowerLimit && reflectLimitedAngle ? reflected : upperLimit;
            }
            return angle;
        }

        /// <summary>Decomposes a rotation into ZXY-order Euler angles (R = Rz * Rx * Ry), the MMD convention for IK link limits.</summary>
        private static Vector3 DecomposeZXY(System.Numerics.Quaternion q)
        {
            float x = q.X, y = q.Y, z = q.Z, w = q.W;
            float r01 = 2.0f * (x * y - w * z);
            float r11 = 1.0f - 2.0f * (x * x + z * z);
            float r20 = 2.0f * (x * z - w * y);
            float r21 = 2.0f * (y * z + w * x);
            float r22 = 1.0f - 2.0f * (x * x + y * y);

            float angleX = ClampAsin(r21);
            float cosX = MathF.Cos(angleX);
            float inverseCos = cosX != 0.0f ? 1.0f / cosX : 0.0f;
            float angleY = MathF.Atan2(-r20 * inverseCos, r22 * inverseCos);
            float angleZ = MathF.Atan2(-r01 * inverseCos, r11 * inverseCos);
            return new Vector3(angleX, angleY, angleZ);
        }

        private static System.Numerics.Quaternion ComposeZXY(Vector3 euler)
        {
            System.Numerics.Quaternion qx = System.Numerics.Quaternion.CreateFromAxisAngle(Vector3.UnitX, euler.X);
            System.Numerics.Quaternion qy = System.Numerics.Quaternion.CreateFromAxisAngle(Vector3.UnitY, euler.Y);
            System.Numerics.Quaternion qz = System.Numerics.Quaternion.CreateFromAxisAngle(Vector3.UnitZ, euler.Z);
            return System.Numerics.Quaternion.Normalize(qz * qx * qy);
        }

        private static float ClampAsin(float value)
        {
            float angle = MathF.Asin(Math.Clamp(value, -1.0f, 1.0f));
            if (MathF.Abs(angle) > 1.535889f)
                angle = angle < 0.0f ? -1.535889f : 1.535889f;
            return angle;
        }

        // ------------------------------------------------------------------
        // Morph (blend shape) tracks
        // ------------------------------------------------------------------

        private static uint BuildMorphTracks(VMDAnimation vmd, PMXModel model, string meshNodeName, Animation animation)
        {
            Dictionary<string, int> morphIndexByName = new Dictionary<string, int>(model.morphs.Length);
            for (int i = 0; i < model.morphs.Length; ++i)
            {
                if (!morphIndexByName.ContainsKey(model.morphs[i].originalName))
                    morphIndexByName.Add(model.morphs[i].originalName, i);
            }

            // Group VMD morph frames by morph name, keeping only names the model knows (Vertex morphs and expandable Group morphs).
            Dictionary<string, List<VMDMorphFrame>> framesByMorphName = new Dictionary<string, List<VMDMorphFrame>>();
            foreach (VMDMorphFrame frame in vmd.morphFrames)
            {
                if (!morphIndexByName.TryGetValue(frame.morphName, out int morphIndex))
                    continue; // Unknown morph; skip.
                PMXMorph.Type type = model.morphs[morphIndex].type;
                if (type != PMXMorph.Type.Vertex && type != PMXMorph.Type.Group)
                    continue; // Only vertex morphs become blend shapes; groups are expanded into them.

                if (!framesByMorphName.TryGetValue(frame.morphName, out List<VMDMorphFrame> frames))
                {
                    frames = new List<VMDMorphFrame>();
                    framesByMorphName.Add(frame.morphName, frames);
                }
                frames.Add(frame);
            }

            // Resolve contributions: vertex morph name -> list of (source VMD morph track, rate).
            // Direct vertex morph frames contribute with rate 1; group morph frames distribute their weight to referenced vertex morphs (targetVertexMorph.weight += frame.weight * groupOffset.rate).
            Dictionary<string, List<KeyValuePair<List<VMDMorphFrame>, float>>> contributions = new Dictionary<string, List<KeyValuePair<List<VMDMorphFrame>, float>>>();
            foreach (KeyValuePair<string, List<VMDMorphFrame>> pair in framesByMorphName)
            {
                PMXMorph morph = model.morphs[morphIndexByName[pair.Key]];
                pair.Value.Sort((a, b) => a.frame.CompareTo(b.frame));

                if (morph.type == PMXMorph.Type.Vertex)
                {
                    AddContribution(contributions, morph.originalName, pair.Value, 1.0f);
                }
                else // Group
                {
                    foreach (PMXMorphOffset offset in morph.offsets)
                    {
                        if (offset is PMXGroupMorphData groupOffset
                            && groupOffset.morphIndex >= 0
                            && groupOffset.morphIndex < model.morphs.Length
                            && model.morphs[groupOffset.morphIndex].type == PMXMorph.Type.Vertex)
                        {
                            AddContribution(contributions, model.morphs[groupOffset.morphIndex].originalName, pair.Value, groupOffset.rate);
                        }
                    }
                }
            }

            uint maxFrame = 0;
            foreach (KeyValuePair<string, List<KeyValuePair<List<VMDMorphFrame>, float>>> pair in contributions)
            {
                uint firstFrame = uint.MaxValue;
                uint lastFrame = 0;
                foreach (KeyValuePair<List<VMDMorphFrame>, float> source in pair.Value)
                {
                    if (source.Key[0].frame < firstFrame) firstFrame = source.Key[0].frame;
                    if (source.Key[source.Key.Count - 1].frame > lastFrame) lastFrame = source.Key[source.Key.Count - 1].frame;
                }

                int keyCount = (int)(lastFrame - firstFrame) + 1;
                double[] times = new double[keyCount];
                float[] weights = new float[keyCount];
                int[] cursors = new int[pair.Value.Count]; // Two-pointer cursor per contributing source track.

                for (uint frame = firstFrame; frame <= lastFrame; ++frame)
                {
                    float weight = 0.0f;
                    for (int s = 0; s < pair.Value.Count; ++s)
                    {
                        List<VMDMorphFrame> sourceFrames = pair.Value[s].Key;
                        float rate = pair.Value[s].Value;
                        int cursor = cursors[s];
                        weight += rate * SampleMorphTrack(sourceFrames, ref cursor, frame);
                        cursors[s] = cursor;
                    }
                    int outIndex = (int)(frame - firstFrame);
                    times[outIndex] = frame / FrameRate;
                    weights[outIndex] = weight;
                }

                int track = animation.AddTrack(Animation.TrackType.BlendShape);
                animation.TrackSetPath(track, new NodePath(meshNodeName + ":" + pair.Key));
                animation.TrackSetInterpolationType(track, Animation.InterpolationType.Linear);
                for (int i = 0; i < keyCount; ++i)
                    animation.BlendShapeTrackInsertKey(track, times[i], weights[i]);

                if (lastFrame > maxFrame)
                    maxFrame = lastFrame;
            }
            return maxFrame;
        }

        private static void AddContribution(Dictionary<string, List<KeyValuePair<List<VMDMorphFrame>, float>>> contributions, string vertexMorphName, List<VMDMorphFrame> sourceFrames, float rate)
        {
            if (!contributions.TryGetValue(vertexMorphName, out List<KeyValuePair<List<VMDMorphFrame>, float>> list))
            {
                list = new List<KeyValuePair<List<VMDMorphFrame>, float>>();
                contributions.Add(vertexMorphName, list);
            }
            list.Add(new KeyValuePair<List<VMDMorphFrame>, float>(sourceFrames, rate));
        }

        /// <summary>
        /// Linearly samples a sorted VMD morph track at a frame, clamping outside the key range. The cursor advances monotonically across successive frames.
        /// </summary>
        private static float SampleMorphTrack(List<VMDMorphFrame> frames, ref int cursor, uint frame)
        {
            while (cursor + 1 < frames.Count && frames[cursor + 1].frame <= frame)
                ++cursor;

            VMDMorphFrame from = frames[cursor];
            if (cursor + 1 >= frames.Count || from.frame == frame)
                return from.weight;

            VMDMorphFrame to = frames[cursor + 1];
            float t = (float)(frame - from.frame) / (to.frame - from.frame);
            return from.weight + (to.weight - from.weight) * t;
        }

        // ------------------------------------------------------------------
        // VMD Bezier interpolation
        // ------------------------------------------------------------------

        /// <summary>
        /// Evaluates a VMD Bezier interpolation curve at a normalized time. The curve endpoints are fixed at (0,0) and (1,1); t is found by bisecting the X curve (12 iterations), then Y(t) is returned.
        /// </summary>
        private static float EvaluateBezier(VMDBezierInterpolation curve, float x)
        {
            float lo = 0.0f;
            float hi = 1.0f;
            float t = x;
            for (int i = 0; i < 12; ++i)
            {
                float cx = CubicBezier(curve.x1, curve.x2, t);
                if (cx < x)
                    lo = t;
                else
                    hi = t;
                t = (lo + hi) * 0.5f;
            }
            return CubicBezier(curve.y1, curve.y2, t);
        }

        /// <summary>Cubic Bezier with endpoints fixed at 0 and 1: B(t) = 3(1-t)^2 t p1 + 3(1-t) t^2 p2 + t^3.</summary>
        private static float CubicBezier(float p1, float p2, float t)
        {
            float inv = 1.0f - t;
            return 3.0f * inv * inv * t * p1 + 3.0f * inv * t * t * p2 + t * t * t;
        }
    }
}
