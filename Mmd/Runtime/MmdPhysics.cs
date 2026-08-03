using System;
using System.Collections.Generic;
using Godot;
using GodotMmd.Mmd.Format;

namespace GodotMmd.Mmd.Runtime
{
    /// <summary>
    /// MMD physics runtime node. Builds Jolt rigid bodies + 6DOF joints from a PMX model
    /// and synchronizes them with a <see cref="Skeleton3D"/> every physics frame.
    /// All PMX data consumed here is already converted (units = meters, limits already
    /// negated/swapped by the parser); no further axis conversion happens in this class.
    ///
    /// Scene convention: this node and the "Skeleton" node share the same model-space
    /// (skeleton rest pose == PMX model initial pose, bone names == PMX original names).
    ///
    /// Rigid body modes (PMX):
    ///  - 0 Kinetic: kinematic (frozen) body teleported onto its bone every physics frame.
    ///  - 1 Dynamic: fully simulated; bone global pose is written back from the body.
    ///  - 2 DynamicBoneAligned: simulated, but only rotation is written back; the body is
    ///    re-translated so it keeps tracking the animated bone position.
    /// </summary>
    [GlobalClass]
    public partial class MmdPhysics : Node3D
    {
        /// <summary>PMX file path (res:// or absolute filesystem path).</summary>
        [Export] public string PmxPath = "";

        /// <summary>Path to the Skeleton3D built from the same PMX model.</summary>
        [Export] public NodePath SkeletonPath = "../Skeleton";

        /// <summary>Master switch. When false, no physics nodes are created.</summary>
        [Export] public bool PhysicsEnabled = true;

        /// <summary>Optionally create a large static ground plane at Y=0.</summary>
        [Export] public bool CreateGround = false;

        /// <summary>
        /// Jolt's Generic6DOFJoint backend exposes no spring parameters, so MMD joint
        /// springs are emulated by applying spring forces/torques every physics frame.
        /// </summary>
        [Export] public bool SimulateJointSprings = true;

        /// <summary>开局预热帧数：此期间动态刚体吸附骨骼并清速度，防止首帧动画未写入导致的爆炸。</summary>
        [Export] public int WarmupFrames = 15;

        /// <summary>临时调试开关：禁用所有角向 limit（隔离 Jolt 稳定性问题）。</summary>
        [Export] public bool NoAngularLimits = false;

        /// <summary>MMD gravity is (0,-7.84,0); scale relative to the project's 9.8 default.</summary>
        public const float MmdGravityScale = 7.84f / 9.8f;

        /// <summary>Angular spring stiffness scale (MMD world is 0.08x, inertia scales by 0.08^2).</summary>
        public const float AngularSpringScale = 0.0064f;

        /// <summary>Number of rigid bodies created.</summary>
        public int RigidBodyCount { get; private set; }

        /// <summary>Number of joints created.</summary>
        public int JointCount { get; private set; }

        /// <summary>动态（mode 1/2，参与模拟）刚体列表，供调试与测试。</summary>
        public List<RigidBody3D> DynamicBodies { get; } = new List<RigidBody3D>();

        // PMX model cache shared across instances.
        private static readonly Dictionary<string, PMXModel> ModelCache = new Dictionary<string, PMXModel>();

        private sealed class RigidBodyEntry
        {
            public RigidBody3D Body;
            public Rid Rid;
            public int SkeletonBone = -1; // skeleton bone index, or -1 when boneless
            public byte Mode;
            public Transform3D Offset;    // bone-space -> body-space (model space)
            public Transform3D OffsetInv;
        }

        private sealed class JointEntry
        {
            public Generic6DofJoint3D Node;
            public RigidBody3D A;
            public RigidBody3D B;
            public Rid RidA;
            public Rid RidB;
            public bool AIsDynamic;
            public bool BIsDynamic;
            public Transform3D FrameInA;  // joint frame relative to body A (constant)
            public Transform3D FrameInB;  // joint frame relative to body B (constant)
            public Vector3 TransMin, TransMax, RotMin, RotMax;
            public Vector3 SpringTranslation;
            public Vector3 SpringRotation;
            public bool HasSpring;
        }

        private Skeleton3D _skeleton;
        private Transform3D _skelWorldInv;

        private RigidBodyEntry[] _bodies = Array.Empty<RigidBodyEntry>();
        private JointEntry[] _joints = Array.Empty<JointEntry>();
        private JointEntry[] _springs = Array.Empty<JointEntry>();

        // Skeleton topology caches (no per-frame allocation).
        private int _boneCount;
        private int[] _topoOrder = Array.Empty<int>();     // parents before children
        private int[] _boneParent = Array.Empty<int>();
        private Transform3D[] _boneRest = Array.Empty<Transform3D>();
        private int[] _boneWriteRb = Array.Empty<int>();   // skeleton bone -> body index (mode 1/2), or -1

        // Accumulated global rest poses (skeleton space), computed once in CacheSkeletonTopology.
        private Transform3D[] _globalRest = Array.Empty<Transform3D>();

        // Per-frame scratch buffers.
        private Transform3D[] _poses = Array.Empty<Transform3D>();
        private Transform3D[] _animGlobal = Array.Empty<Transform3D>();
        private Transform3D[] _workGlobal = Array.Empty<Transform3D>();

        private bool _initialized;
        private bool _firstStep = true;
        private int _warmupRemaining;

        public override void _Ready()
        {
            if (!PhysicsEnabled)
                return;

            _skeleton = GetNodeOrNull<Skeleton3D>(SkeletonPath);
            if (_skeleton == null)
            {
                GD.PushWarning($"MmdPhysics: Skeleton3D not found at '{SkeletonPath}'.");
                return;
            }

            PMXModel model = LoadModel(PmxPath);
            if (model == null)
                return;

            CacheSkeletonTopology();
            BuildRigidBodies(model);
            BuildJoints(model);
            if (CreateGround)
                BuildGround();

            _initialized = true;
            _firstStep = true;
            _warmupRemaining = WarmupFrames;
        }

        private static PMXModel LoadModel(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                GD.PushWarning("MmdPhysics: PmxPath is empty.");
                return null;
            }
            string fsPath = path.StartsWith("res://") || path.StartsWith("user://")
                ? ProjectSettings.GlobalizePath(path)
                : path;
            lock (ModelCache)
            {
                if (ModelCache.TryGetValue(fsPath, out PMXModel cached))
                    return cached;
                try
                {
                    PMXModel model = PMXReader.ReadFile(fsPath, false);
                    ModelCache[fsPath] = model;
                    return model;
                }
                catch (Exception e)
                {
                    GD.PushError($"MmdPhysics: failed to parse '{fsPath}': {e.Message}");
                    return null;
                }
            }
        }

        private void CacheSkeletonTopology()
        {
            _boneCount = _skeleton.GetBoneCount();
            _boneParent = new int[_boneCount];
            _boneRest = new Transform3D[_boneCount];
            _boneWriteRb = new int[_boneCount];
            _poses = new Transform3D[_boneCount];
            _animGlobal = new Transform3D[_boneCount];
            _workGlobal = new Transform3D[_boneCount];

            for (int i = 0; i < _boneCount; i++)
            {
                _boneParent[i] = _skeleton.GetBoneParent(i);
                _boneRest[i] = _skeleton.GetBoneRest(i);
                _boneWriteRb[i] = -1;
            }

            // Topological order: parents before children (by hierarchy depth).
            int[] depth = new int[_boneCount];
            for (int i = 0; i < _boneCount; i++)
            {
                int d = 0;
                for (int p = _boneParent[i]; p >= 0; p = _boneParent[p])
                    d++;
                depth[i] = d;
            }
            _topoOrder = new int[_boneCount];
            for (int i = 0; i < _boneCount; i++)
                _topoOrder[i] = i;
            Array.Sort(_topoOrder, (a, b) => depth[a].CompareTo(depth[b]));

            // Global rest poses, accumulated top-down. Used for initial rigid body
            // placement instead of GetBoneGlobalPose, which is unreliable before the
            // first skinning update (especially headless).
            _globalRest = new Transform3D[_boneCount];
            for (int t = 0; t < _boneCount; t++)
            {
                int i = _topoOrder[t];
                int p = _boneParent[i];
                _globalRest[i] = p >= 0 ? _globalRest[p] * _boneRest[i] : _boneRest[i];
            }
        }

        /// <summary>
        /// True when a bone pose means "no override" (Godot 4.7 absolute-local pose
        /// semantics): zero-length position and a quaternion matching identity.
        /// </summary>
        private static bool IsIdentityPose(in Transform3D pose)
        {
            if (pose.Origin.LengthSquared() > 1e-16f) // |pos| >= 1e-8
                return false;
            Quaternion q = pose.Basis.GetRotationQuaternion();
            return Mathf.Abs(q.W) > 1f - 1e-8f; // |dot(q, identity)| = |W|
        }

        private static Basis EulerToBasis(System.Numerics.Vector3 euler)
        {
            return Basis.FromEuler(new Vector3(euler.X, euler.Y, euler.Z));
        }

        private static Vector3 ToGodot(System.Numerics.Vector3 v) => new Vector3(v.X, v.Y, v.Z);

        private void BuildRigidBodies(PMXModel model)
        {
            var entries = new List<RigidBodyEntry>(model.rigidBodies.Length);

            foreach (PMXRigidBody prb in model.rigidBodies)
            {
                var entry = new RigidBodyEntry { Mode = (byte)prb.mode };

                // Offset of the body relative to its bone, in model space.
                Vector3 bodyPos = ToGodot(prb.position);
                Basis bodyRot = EulerToBasis(prb.rotation);
                Vector3 boneModelPos = Vector3.Zero;
                if (prb.relatedBoneIndex >= 0 && prb.relatedBoneIndex < model.bones.Length)
                {
                    PMXBone pbone = model.bones[prb.relatedBoneIndex];
                    boneModelPos = ToGodot(pbone.position);
                    entry.SkeletonBone = _skeleton.FindBone(pbone.originalName);
                }
                entry.Offset = new Transform3D(bodyRot, bodyPos - boneModelPos);
                entry.OffsetInv = entry.Offset.AffineInverse();

                var rb = new RigidBody3D
                {
                    Name = string.IsNullOrEmpty(prb.originalName) ? $"RigidBody{entries.Count}" : prb.originalName,
                    Mass = Math.Max(prb.mass, 1e-4f),
                    GravityScale = MmdGravityScale,
                    LinearDampMode = RigidBody3D.DampMode.Replace,
                    LinearDamp = prb.linearDamping,
                    AngularDampMode = RigidBody3D.DampMode.Replace,
                    AngularDamp = prb.angularDamping,
                    CanSleep = false,
                    // 连续碰撞检测：布料刚体小且运动快，防止与腿部等碰撞体隧穿
                    ContinuousCd = prb.mode != PMXRigidBody.Mode.Kinetic,
                    PhysicsMaterialOverride = new PhysicsMaterial
                    {
                        Bounce = Mathf.Clamp(prb.restitution, 0f, 1f),
                        Friction = Mathf.Clamp(prb.friction, 0f, 1f),
                    },
                    CollisionLayer = (uint)(1 << (prb.groupIndex & 0xF)),
                    CollisionMask = (uint)(~prb.collisionGroupMask & 0xFFFF),
                };

                if (prb.mode == PMXRigidBody.Mode.Kinetic)
                {
                    // Bone-driven kinematic body.
                    rb.Freeze = true;
                    rb.FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic;
                }
                else if (entry.SkeletonBone < 0)
                {
                    // Boneless dynamic body has nothing to drive / write back; keep it static.
                    rb.Freeze = true;
                    rb.FreezeMode = RigidBody3D.FreezeModeEnum.Static;
                }

                var shapeNode = new CollisionShape3D { Shape = CreateShape(prb) };
                rb.AddChild(shapeNode);
                AddChild(rb);
                rb.Owner = Owner ?? this;

                entry.Body = rb;
                entry.Rid = rb.GetRid();

                // Initial placement from the current (rest) bone pose.
                if (entry.SkeletonBone >= 0)
                    rb.GlobalTransform = ComputeBoneWorld(entry.SkeletonBone) * entry.Offset;
                else
                    rb.GlobalTransform = _skeleton.GlobalTransform * new Transform3D(bodyRot, bodyPos);

                // Register mode 1/2 bodies for bone write-back (last one wins per bone).
                if (entry.SkeletonBone >= 0 && prb.mode != PMXRigidBody.Mode.Kinetic)
                {
                    _boneWriteRb[entry.SkeletonBone] = entries.Count;
                    DynamicBodies.Add(rb);
                }

                entries.Add(entry);
            }

            _bodies = entries.ToArray();
            RigidBodyCount = _bodies.Length;
        }

        private static Shape3D CreateShape(PMXRigidBody prb)
        {
            switch (prb.shape)
            {
                case PMXRigidBody.Shape.Sphere:
                    return new SphereShape3D { Radius = Math.Max(prb.size.X, 1e-4f) };
                case PMXRigidBody.Shape.Box:
                    return new BoxShape3D { Size = ToGodot(prb.size) * 2f }; // PMX stores half extents
                case PMXRigidBody.Shape.Capsule:
                    float radius = Math.Max(prb.size.X, 1e-4f);
                    // Godot CapsuleShape3D.Height is the FULL height including hemispheres.
                    return new CapsuleShape3D { Radius = radius, Height = prb.size.Y + 2f * radius };
                default:
                    return new SphereShape3D { Radius = Math.Max(prb.size.X, 1e-4f) };
            }
        }

        private void BuildJoints(PMXModel model)
        {
            var jointList = new List<JointEntry>(model.joints.Length);
            var springList = new List<JointEntry>(model.joints.Length);
            int created = 0;

            foreach (PMXJoint pj in model.joints)
            {
                if (pj.rigidBodyAIndex < 0 || pj.rigidBodyAIndex >= _bodies.Length ||
                    pj.rigidBodyBIndex < 0 || pj.rigidBodyBIndex >= _bodies.Length)
                    continue;

                RigidBodyEntry a = _bodies[pj.rigidBodyAIndex];
                RigidBodyEntry b = _bodies[pj.rigidBodyBIndex];

                var joint = new Generic6DofJoint3D
                {
                    Name = string.IsNullOrEmpty(pj.originalName) ? $"Joint{created}" : pj.originalName,
                };
                AddChild(joint);
                joint.Owner = Owner ?? this;

                // The joint node's transform defines the constraint frame (model space here).
                Transform3D jointLocal = new Transform3D(EulerToBasis(pj.rotation), ToGodot(pj.position));
                joint.GlobalTransform = _skeleton.GlobalTransform * jointLocal;
                joint.NodeA = joint.GetPathTo(a.Body);
                joint.NodeB = joint.GetPathTo(b.Body);

                // NOTE: the node captures joint local frames from the bodies' transforms at
                // assignment time. When this _Ready runs deferred (e.g. inside a SceneTree
                // script), the physics-server body transforms may still be stale, producing
                // wrong local frames and unstable joints. We therefore reconfigure every
                // joint with explicit local frames (and re-apply limits) on the first physics
                // frame — see ReconfigureJoints().

                var entry = new JointEntry
                {
                    Node = joint,
                    A = a.Body,
                    B = b.Body,
                    RidA = a.Rid,
                    RidB = b.Rid,
                    AIsDynamic = a.Mode != 0,
                    BIsDynamic = b.Mode != 0,
                    // Limits: parser already negated/swapped X and Z, map directly.
                    TransMin = ToGodot(pj.translationLimitMin),
                    TransMax = ToGodot(pj.translationLimitMax),
                    RotMin = ToGodot(pj.rotationLimitMin),
                    RotMax = ToGodot(pj.rotationLimitMax),
                    SpringTranslation = ToGodot(pj.springTranslation),
                    SpringRotation = ToGodot(pj.springRotation),
                };
                entry.HasSpring = entry.SpringTranslation.LengthSquared() > 0f || entry.SpringRotation.LengthSquared() > 0f;
                jointList.Add(entry);
                if (entry.HasSpring)
                    springList.Add(entry);

                created++;
            }

            _joints = jointList.ToArray();
            _springs = springList.ToArray();
            JointCount = created;
        }

        /// <summary>
        /// Reconfigure every joint with explicit local frames computed from the bodies'
        /// actual (now physics-synced) global transforms, then apply limits and flags.
        /// Runs once on the first physics frame.
        /// </summary>
        private void ReconfigureJoints()
        {
            foreach (JointEntry e in _joints)
            {
                Transform3D jointWorld = e.Node.GlobalTransform;
                Transform3D frameInA = e.A.GlobalTransform.AffineInverse() * jointWorld;
                Transform3D frameInB = e.B.GlobalTransform.AffineInverse() * jointWorld;
                e.FrameInA = frameInA;
                e.FrameInB = frameInB;

                PhysicsServer3D.JointMakeGeneric6Dof(e.Node.GetRid(), e.RidA, frameInA, e.RidB, frameInB);

                Generic6DofJoint3D joint = e.Node;
                joint.SetParamX(Generic6DofJoint3D.Param.LinearLowerLimit, e.TransMin.X);
                joint.SetParamY(Generic6DofJoint3D.Param.LinearLowerLimit, e.TransMin.Y);
                joint.SetParamZ(Generic6DofJoint3D.Param.LinearLowerLimit, e.TransMin.Z);
                joint.SetParamX(Generic6DofJoint3D.Param.LinearUpperLimit, e.TransMax.X);
                joint.SetParamY(Generic6DofJoint3D.Param.LinearUpperLimit, e.TransMax.Y);
                joint.SetParamZ(Generic6DofJoint3D.Param.LinearUpperLimit, e.TransMax.Z);
                joint.SetParamX(Generic6DofJoint3D.Param.AngularLowerLimit, e.RotMin.X);
                joint.SetParamY(Generic6DofJoint3D.Param.AngularLowerLimit, e.RotMin.Y);
                joint.SetParamZ(Generic6DofJoint3D.Param.AngularLowerLimit, e.RotMin.Z);
                joint.SetParamX(Generic6DofJoint3D.Param.AngularUpperLimit, e.RotMax.X);
                joint.SetParamY(Generic6DofJoint3D.Param.AngularUpperLimit, e.RotMax.Y);
                joint.SetParamZ(Generic6DofJoint3D.Param.AngularUpperLimit, e.RotMax.Z);

                joint.SetFlagX(Generic6DofJoint3D.Flag.EnableLinearLimit, true);
                joint.SetFlagY(Generic6DofJoint3D.Flag.EnableLinearLimit, true);
                joint.SetFlagZ(Generic6DofJoint3D.Flag.EnableLinearLimit, true);
                joint.SetFlagX(Generic6DofJoint3D.Flag.EnableAngularLimit, true);
                joint.SetFlagY(Generic6DofJoint3D.Flag.EnableAngularLimit, true);
                joint.SetFlagZ(Generic6DofJoint3D.Flag.EnableAngularLimit, true);
            }
        }

        private void BuildGround()
        {
            var ground = new StaticBody3D
            {
                Name = "MmdGround",
                CollisionLayer = 1, // group 0
                CollisionMask = 0xFFFF,
            };
            var shape = new CollisionShape3D
            {
                Shape = new BoxShape3D { Size = new Vector3(100f, 1f, 100f) },
                Position = new Vector3(0f, -0.5f, 0f),
            };
            ground.AddChild(shape);
            AddChild(ground);
            ground.Owner = Owner ?? this;
        }

        private Transform3D ComputeBoneWorld(int skeletonBone)
        {
            // GetBoneGlobalPose is unreliable before the first skinning update (it can
            // return the origin, most visibly headless), so use the accumulated global rest.
            return _skeleton.GlobalTransform * _globalRest[skeletonBone];
        }

        public override void _PhysicsProcess(double delta)
        {
            if (!_initialized || !PhysicsEnabled || _boneCount == 0)
                return;

            Transform3D skelWorld = _skeleton.GlobalTransform;
            _skelWorldInv = skelWorld.AffineInverse();

            // Pass 1: read current (animated) bone poses and accumulate skeleton-space globals.
            // Godot 4.7 bone pose semantics: a pose is an ABSOLUTE local override of the rest
            // pose; an identity pose (zero position + identity quaternion) means "no override",
            // in which case the rest pose is used. Combination rule:
            //   global = parentGlobal * (overridden ? pose : rest)
            for (int t = 0; t < _boneCount; t++)
            {
                int i = _topoOrder[t];
                Transform3D pose = _skeleton.GetBonePose(i);
                _poses[i] = pose;
                Transform3D local = IsIdentityPose(pose) ? _boneRest[i] : pose;
                int p = _boneParent[i];
                _animGlobal[i] = p >= 0 ? _animGlobal[p] * local : local;
            }

            // 预热：动画第一帧在 idle 阶段才写入，而首个物理帧更早——直接吸附会按
            // 错误的(未动画)姿势初始化，随后 mode0 刚体瞬移带动关节拉伸，导致开局爆炸。
            // 前 WarmupFrames 个物理帧把动态刚体也持续吸附到骨骼位置并清速度，之后再释放模拟。
            if (_warmupRemaining > 0)
            {
                _warmupRemaining--;
                foreach (RigidBodyEntry e in _bodies)
                {
                    if (e.SkeletonBone >= 0)
                    {
                        Transform3D t = skelWorld * _animGlobal[e.SkeletonBone] * e.Offset;
                        PhysicsServer3D.BodySetState(e.Rid, PhysicsServer3D.BodyState.Transform, t);
                        e.Body.GlobalTransform = t;
                    }
                    e.Body.LinearVelocity = Vector3.Zero;
                    e.Body.AngularVelocity = Vector3.Zero;
                }

                if (_firstStep)
                {
                    _firstStep = false;
                    // 刚体已吸附到位，用真实变换重建关节局部参考系（NodeA/B 捕获的可能过期）。
                    ReconfigureJoints();
                }
            }

            // Step A: drive kinematic (mode 0) bodies from the animated bone pose.
            // 用节点 transform（而非 PhysicsServer 直接传送）：Jolt 会从连续位移推断速度，
            // 让快速运动的腿部刚体正确推开布料刚体，避免隧穿/穿模。
            foreach (RigidBodyEntry e in _bodies)
            {
                if (e.Mode != 0 || e.SkeletonBone < 0)
                    continue;
                e.Body.GlobalTransform = skelWorld * _animGlobal[e.SkeletonBone] * e.Offset;
            }

            // Step B: write back last simulation step's results for mode 1/2 bodies,
            // in bone hierarchy order, maintaining our own global pose accumulation.
            // With absolute-local pose semantics the written pose fully replaces the rest,
            // so the base for a written bone is parentGlobal (rest is NOT composed in).
            for (int t = 0; t < _boneCount; t++)
            {
                int i = _topoOrder[t];
                int p = _boneParent[i];
                Transform3D parentGlobal = p >= 0 ? _workGlobal[p] : Transform3D.Identity;

                int rbIndex = _boneWriteRb[i];
                if (rbIndex < 0)
                {
                    _workGlobal[i] = parentGlobal * (IsIdentityPose(_poses[i]) ? _boneRest[i] : _poses[i]);
                    continue;
                }

                RigidBodyEntry e = _bodies[rbIndex];
                Transform3D rbGlobal = e.Body.GlobalTransform; // result of the last physics step
                // Bone global implied by the rigid body (world -> skeleton space).
                Transform3D targetSkel = _skelWorldInv * rbGlobal * e.OffsetInv;

                if (e.Mode == 1)
                {
                    // Full write-back: position + rotation.
                    Transform3D localPose = parentGlobal.AffineInverse() * targetSkel;
                    _skeleton.SetBonePosePosition(i, localPose.Origin);
                    _skeleton.SetBonePoseRotation(i, localPose.Basis.GetRotationQuaternion());
                    _workGlobal[i] = parentGlobal * localPose;
                }
                else // mode 2: rotation only, position stays at the animated value
                {
                    Basis targetRot = targetSkel.Basis.Orthonormalized();
                    Basis localRot = parentGlobal.Basis.Inverse() * targetRot;
                    _skeleton.SetBonePoseRotation(i, localRot.GetRotationQuaternion());
                    // Animated local position (rest position when there is no position override).
                    Vector3 animPos = IsIdentityPose(_poses[i]) ? _boneRest[i].Origin : _poses[i].Origin;
                    _workGlobal[i] = parentGlobal * new Transform3D(localRot, animPos);

                    // Re-translate the body so it tracks the animated bone position.
                    Vector3 boneAnimWorldPos = (skelWorld * _animGlobal[i]).Origin;
                    Vector3 bonePosFromRb = (rbGlobal * e.OffsetInv).Origin;
                    Vector3 correction = boneAnimWorldPos - bonePosFromRb;
                    if (correction.LengthSquared() > 1e-12f)
                    {
                        Transform3D corrected = rbGlobal;
                        corrected.Origin += correction;
                        PhysicsServer3D.BodySetState(e.Rid, PhysicsServer3D.BodyState.Transform, corrected);
                    }
                }
            }

            // Step C: emulate MMD joint springs (Jolt has no 6DOF spring params).
            if (SimulateJointSprings)
                ApplyJointSprings();
        }

        private void ApplyJointSprings()
        {
            foreach (JointEntry j in _springs)
            {
                if (!j.AIsDynamic && !j.BIsDynamic)
                    continue;

                // Current joint frame as carried by body A, and body B's frame.
                Transform3D curJoint = j.A.GlobalTransform * j.FrameInA;
                Transform3D bFrame = j.B.GlobalTransform * j.FrameInB;

                // Translational spring: F = -k * displacement - c * relative velocity, in the joint frame.
                Vector3 disp = curJoint.Basis.Inverse() * (bFrame.Origin - curJoint.Origin);
                Vector3 relVel = curJoint.Basis.Inverse() * (j.B.LinearVelocity - j.A.LinearVelocity);
                Vector3 forceJoint = new Vector3(
                    -j.SpringTranslation.X * disp.X - j.SpringTranslation.X * 0.1f * relVel.X,
                    -j.SpringTranslation.Y * disp.Y - j.SpringTranslation.Y * 0.1f * relVel.Y,
                    -j.SpringTranslation.Z * disp.Z - j.SpringTranslation.Z * 0.1f * relVel.Z);
                if (forceJoint.LengthSquared() > 0f)
                {
                    Vector3 forceWorld = curJoint.Basis * forceJoint;
                    if (j.BIsDynamic)
                        j.B.ApplyCentralForce(forceWorld);
                    if (j.AIsDynamic)
                        j.A.ApplyCentralForce(-forceWorld);
                }

                // Rotational spring: torque = -k * 0.0064 * rotation error (ZXY 欧拉，与 MMD/Bullet 一致)。
                Basis rotError = curJoint.Basis.Inverse() * bFrame.Basis;
                Vector3 euler = rotError.GetEuler(EulerOrder.Zxy);
                Vector3 relAngVel = curJoint.Basis.Inverse() * (j.B.AngularVelocity - j.A.AngularVelocity);
                Vector3 torqueJoint = new Vector3(
                    -j.SpringRotation.X * AngularSpringScale * (euler.X + 0.1f * relAngVel.X),
                    -j.SpringRotation.Y * AngularSpringScale * (euler.Y + 0.1f * relAngVel.Y),
                    -j.SpringRotation.Z * AngularSpringScale * (euler.Z + 0.1f * relAngVel.Z));
                if (torqueJoint.LengthSquared() > 0f)
                {
                    Vector3 torqueWorld = curJoint.Basis * torqueJoint;
                    if (j.BIsDynamic)
                        j.B.ApplyTorque(torqueWorld);
                    if (j.AIsDynamic)
                        j.A.ApplyTorque(-torqueWorld);
                }
            }
        }
    }
}
