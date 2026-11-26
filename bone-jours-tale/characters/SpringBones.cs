using System;
using System.Collections.Generic;
using UnityEngine;

namespace BoneJoursTale.Characters
{
    /// <summary>
    /// Spring physics for a rig's secondary bones (Sidekick's "_dyn" chains: the cape, straps, tassels). Each
    /// chain hangs from its animated anchor, swings with inertia and gravity, is pulled gently back toward its
    /// rest shape, and is pushed out of the body (a few bone spheres and capsules) and out of world colliders
    /// (ground, a gravestone, fallen bone pieces). Cheap: a dozen particles and one overlap query each per step,
    /// no allocations after the first frame. Play Mode only.
    /// </summary>
    /// <remarks>
    /// A bone that branches (the cape's top bone, five chains hang from it) swings with its longest chain; its
    /// other chains hang from it as it turns. Leaf bones get a virtual tail particle so they can swing too.
    /// </remarks>
    [DefaultExecutionOrder(32100)] // after animation, IK and BonePieces (which poses bones on fallen pieces)
    public sealed class SpringBones : MonoBehaviour
    {
        [Serializable]
        public struct BodyCollider
        {
            public Transform Bone;
            [Tooltip("Optional: makes a capsule from Bone to End.")]
            public Transform End;
            public float Radius;
        }

        [SerializeField] private Animator _animator;
        [Tooltip("Bones whose name contains this are simulated.")]
        [SerializeField] private string _marker = "_dyn";
        [SerializeField, Range(0f, 1f)] private float _damping = 0.12f;
        // Per step, the pull back to the rest shape must stay well below what gravity adds per step (g h^2, 0.0007 m
        // at 120 steps/s), or the cloth never hangs: it turns with the body like a board.
        [Tooltip("Pull back toward the animated rest shape, per step.")]
        [SerializeField, Range(0f, 1f)] private float _elasticity = 0.002f;
        [Tooltip("Extra downward acceleration (m/s²); the rest shape already hangs.")]
        [SerializeField] private float _gravity = 9.81f;
        [Tooltip("Clearance kept between the bone chain and the body's own colliders (m).")]
        [SerializeField, Min(0.005f)] private float _radius = 0.05f;
        [Tooltip("Clearance kept between the bone chain and the world (m). A cloak hangs well off its bones (Sidekick's " +
                 "cape sits 10-15 cm behind the chain), so the world sees the chain this much fatter.")]
        [SerializeField, Min(0.005f)] private float _worldRadius = 0.13f;
        [SerializeField] private LayerMask _worldMask = ~(1 << 2); // everything but Ignore Raycast
        [Tooltip("How far a link may swing from its animated rest direction (degrees).")]
        [SerializeField, Range(10f, 170f)] private float _maxSwing = 75f;
        [Tooltip("The same for a link that turns a bone carrying several chains (a cape's neck bone carries the " +
                 "collar and the back panels): the collar is sewn to the shoulders, the panels below do the hanging. " +
                 "Swinging it far tips the whole collar up when the long back panel hangs away from a bowed back.")]
        [SerializeField, Range(0f, 170f)] private float _maxBranchSwing = 15f;
        [SerializeField, Range(30, 240)] private int _stepsPerSecond = 120;
        [Tooltip("Left empty: hips, spine, chest and thighs of the humanoid are used.")]
        [SerializeField] private BodyCollider[] _body = Array.Empty<BodyCollider>();

        private struct Particle
        {
            public Transform Bone;      // null for a tail particle
            public Transform Owner;     // the bone this particle's position hangs off (its parent bone, or the leaf for a tail)
            public int Parent;          // -1: pinned to its animated position
            public bool Pinned;
            public bool Held;           // kept on its animated place (HoldUnder): a sculpted part that does not swing
            public Vector3 Position, Previous, Target;
            public float Length;
            public Quaternion RestLocal;
            public Vector3 TailLocal;   // tail position in the leaf's frame
            public int OnlyChild;       // the child particle this bone turns toward (its longest chain), -1 if none
            public float MaxSwing;      // degrees from rest this link may swing
        }

        private Particle[] _particles;
        private SphereCollider _probe;
        private readonly Collider[] _hits = new Collider[16];
        private bool _fresh = true;
        private float _accumulator;
        private const float TeleportDistance = 1f;
        private const float MaxPushPerStep = 0.015f; // m per step: 1.8 m/s at 120 steps/s, well above any slide
        private const float FlyingSpeed = 2f;        // m/s: faster debris passes through the cloth
        private const float MaxSpeed = 4f;           // m/s: the fastest a free particle swings

        public void Configure(Animator animator) => _animator = animator;

        private Transform _heldUnder;
        private bool _held;

        /// <summary>
        /// The chains under <paramref name="root"/> kept in their rest shape (or let go again). The main character's old cape is only
        /// its collar and shoulder mantle now (BonePieces: the rest is CapeCloth): swung by these springs as the whole cape once was,
        /// the collar's points jumped about on his walk and the back flap stood out like a board (the user, 2026-11-16: "pelerinin
        /// yakaları yürüme animasyonunda ara ara saçmalıyor"; Cape_collar).
        /// </summary>
        public void HoldUnder(Transform root, bool held)
        {
            _heldUnder = root;
            _held = held;
            MarkHeld();
        }

        private void MarkHeld()
        {
            if (_particles == null) return;
            for (int i = 0; i < _particles.Length; i++)
                _particles[i].Held = _held && _heldUnder != null && _particles[i].Owner != null && _particles[i].Owner.IsChildOf(_heldUnder);
        }

        /// <summary>Back to the rest shape now (pooling, a cut, a rewind).</summary>
        public void ResetPose()
        {
            if (_particles == null) return;
            for (int i = 0; i < _particles.Length; i++)
            {
                if (_particles[i].Bone != null) _particles[i].Bone.localRotation = _particles[i].RestLocal;
            }
            _fresh = true;
        }

        private void OnDisable() => ResetPose();

        private void OnDestroy()
        {
            if (_probe != null) Destroy(_probe.gameObject);
        }

        private void LateUpdate()
        {
            if (_particles == null)
            {
                if (!Build()) return;
                MarkHeld();
            }

            // Rest pose: the animator never writes these bones, so put back their rest rotations and read the
            // targets from wherever the anchors are now.
            for (int i = 0; i < _particles.Length; i++)
            {
                ref Particle p = ref _particles[i];
                if (p.Bone != null) p.Bone.localRotation = p.RestLocal;
            }
            bool teleported = false;
            for (int i = 0; i < _particles.Length; i++)
            {
                ref Particle p = ref _particles[i];
                p.Target = p.Bone != null ? p.Bone.position : p.Owner.TransformPoint(p.TailLocal);
                if (!_fresh && (p.Target - p.Position).sqrMagnitude > TeleportDistance * TeleportDistance) teleported = true;
            }
            if (_fresh || teleported)
            {
                for (int i = 0; i < _particles.Length; i++)
                {
                    _particles[i].Position = _particles[i].Target;
                    _particles[i].Previous = _particles[i].Target;
                }
                _fresh = false;
                _accumulator = 0f;
            }

            float step = 1f / _stepsPerSecond;
            _accumulator = Mathf.Min(_accumulator + Time.deltaTime, step * 8f);
            while (_accumulator >= step)
            {
                _accumulator -= step;
                Simulate(step);
            }
            Apply();
        }

        private void Simulate(float h)
        {
            Vector3 fall = Vector3.down * (_gravity * h * h);
            for (int i = 0; i < _particles.Length; i++)
            {
                ref Particle p = ref _particles[i];
                if (p.Parent < 0 || p.Held)
                {
                    p.Previous = p.Position = p.Target;
                    continue;
                }
                if (p.Pinned)
                {
                    // A side chain of a branching bone: carried round by the turn its longest chain gave it.
                    ref Particle parent = ref _particles[p.Parent];
                    ref Particle main = ref _particles[parent.OnlyChild];
                    Quaternion turn = Quaternion.FromToRotation(main.Target - parent.Target, main.Position - parent.Position);
                    p.Previous = p.Position = parent.Position + turn * (p.Target - parent.Target);
                    continue;
                }
                // Cloth meets the air: past a walking-pace swing it stops gaining speed. A hit reaction snaps the
                // body in a few hundredths of a second, and without this the cape flies up like a skirt in a gale.
                Vector3 velocity = Vector3.ClampMagnitude((p.Position - p.Previous) * (1f - _damping), MaxSpeed * h);
                p.Previous = p.Position;
                p.Position += velocity + fall;
                p.Position += (p.Target - p.Position) * _elasticity;

                Vector3 anchor = _particles[p.Parent].Position;
                p.Position = Keep(anchor, p.Position, p.Length);
                Vector3 free = p.Position;
                StopAtSurface(anchor, ref p.Position);
                Collide(ref p.Position);
                p.Position = Keep(anchor, p.Position, p.Length);
                p.Position = WithinSwing(anchor, p.Position, p.Target - _particles[p.Parent].Target, p.MaxSwing);
                // Inelastic: what the body, the world or the swing limit moved the particle by is not velocity.
                // Verlet reads the push as speed on the next step, and a back snapping into the cape (a hit
                // reaction) flung it out level with the shoulders.
                p.Previous += p.Position - free;
            }
        }

        /// <summary>
        /// Keeps a link within <see cref="_maxSwing"/> of its animated rest direction. Cloth sewn to the shoulders
        /// cannot fold over them; and a link turned near 180 degrees from rest leaves its bone's turn undefined
        /// (any axis will do), so the cloth spins about itself from one frame to the next. A hunched body with the
        /// cape falling under gravity got there (measured: the cape's top bone flipping over in half a second).
        /// </summary>
        private static Vector3 WithinSwing(Vector3 anchor, Vector3 position, Vector3 rest, float maxSwing)
        {
            Vector3 link = position - anchor;
            float angle = Vector3.Angle(rest, link);
            if (angle <= maxSwing || rest.sqrMagnitude < 1e-10f) return position;
            Vector3 axis = Vector3.Cross(rest, link);
            if (axis.sqrMagnitude < 1e-10f) axis = Vector3.Cross(rest, Mathf.Abs(rest.y) < 0.9f * rest.magnitude ? Vector3.up : Vector3.right);
            return anchor + Quaternion.AngleAxis(maxSwing, axis.normalized) * rest.normalized * link.magnitude;
        }

        /// <summary>Turns each bone with one simulated child so that child lands on its particle.</summary>
        private void Apply()
        {
            for (int i = 0; i < _particles.Length; i++)
            {
                ref Particle p = ref _particles[i];
                if (p.Bone == null || p.OnlyChild < 0) continue;
                ref Particle c = ref _particles[p.OnlyChild];
                Vector3 now = (c.Bone != null ? c.Bone.position : p.Bone.TransformPoint(c.TailLocal)) - p.Bone.position;
                Vector3 want = c.Position - p.Bone.position;
                if (now.sqrMagnitude < 1e-8f || want.sqrMagnitude < 1e-8f) continue;
                p.Bone.rotation = Quaternion.FromToRotation(now, want) * p.Bone.rotation;
            }
        }

        private static Vector3 Keep(Vector3 anchor, Vector3 position, float length)
        {
            Vector3 d = position - anchor;
            float m = d.magnitude;
            return m > 1e-6f ? anchor + d * (length / m) : position;
        }

        /// <summary>
        /// Sweeps the link from its anchor to the particle: a link may not pass through anything (a thin gravestone
        /// would otherwise let a fast swing pop the cape out on its far side, where push-out then keeps it). On a
        /// hit the particle stops on the surface and slides along it.
        /// </summary>
        private void StopAtSurface(Vector3 anchor, ref Vector3 position)
        {
            Vector3 link = position - anchor;
            float length = link.magnitude;
            if (length < 1e-5f) return;
            Vector3 direction = link / length;
            // A thinner sweep than the cloth, so a link already resting on a surface does not start inside it.
            if (!Physics.SphereCast(anchor, _worldRadius * 0.5f, direction, out RaycastHit hit, length, _worldMask, QueryTriggerInteraction.Ignore)) return;
            if (hit.collider.transform.IsChildOf(transform) || Passing(hit.collider)) return;
            Vector3 contact = anchor + direction * hit.distance;
            position = contact + Vector3.ProjectOnPlane(position - contact, hit.normal);
        }

        private void Collide(ref Vector3 position)
        {
            foreach (BodyCollider body in _body)
            {
                if (body.Bone == null) continue;
                Vector3 a = body.Bone.position;
                Vector3 closest = a;
                if (body.End != null)
                {
                    Vector3 ab = body.End.position - a;
                    float t = Mathf.Clamp01(Vector3.Dot(position - a, ab) / Mathf.Max(1e-6f, ab.sqrMagnitude));
                    closest = a + ab * t;
                }
                Vector3 away = position - closest;
                float minimum = body.Radius + _radius;
                float distance = away.magnitude;
                if (distance < minimum && distance > 1e-6f) position = closest + away * (minimum / distance);
            }

            int count = Physics.OverlapSphereNonAlloc(position, _worldRadius, _hits, _worldMask, QueryTriggerInteraction.Ignore);
            for (int k = 0; k < count; k++)
            {
                Collider other = _hits[k];
                if (other.transform.IsChildOf(transform) || Passing(other)) continue; // own props; flying debris
                if (Physics.ComputePenetration(_probe, position, Quaternion.identity, other, other.transform.position,
                        other.transform.rotation, out Vector3 direction, out float depth))
                {
                    // Out a little per step: something that lands deep in the cape (a dropped halberd across the
                    // legs) would otherwise throw it out in one step, and the cape would stand off like a flag.
                    position += direction * Mathf.Min(depth, MaxPushPerStep);
                }
            }
        }

        /// <summary>
        /// Debris flying through the cape (a head knocked off backwards, a dropped weapon) passes through it: cloth
        /// gives way, and pushed out by something that fast, the cape would be dragged up like a flag. Bones that
        /// have come to rest still hold it up.
        /// </summary>
        private static bool Passing(Collider other)
        {
            Rigidbody body = other.attachedRigidbody;
            return body != null && !body.isKinematic && body.linearVelocity.sqrMagnitude > FlyingSpeed * FlyingSpeed;
        }

        private bool Build()
        {
            if (!Application.isPlaying) return false;
            if (_animator == null) _animator = GetComponent<Animator>();
            if (_animator == null) return false;

            _skinCentres = SkinCentres();
            var list = new List<Particle>();
            foreach (Transform t in GetComponentsInChildren<Transform>(true))
            {
                if (IsSimulated(t) && !IsSimulated(t.parent)) Add(list, t, -1);
            }
            if (list.Count == 0)
            {
                enabled = false;
                return false;
            }

            // Each bone turns toward its first child (Add puts the longest chain first); that child moves freely,
            // its siblings ride along with the turn.
            var particles = list.ToArray();
            for (int i = 0; i < particles.Length; i++) particles[i].OnlyChild = -1;
            for (int i = 0; i < particles.Length; i++)
            {
                int parent = particles[i].Parent;
                if (parent >= 0 && particles[parent].OnlyChild < 0) particles[parent].OnlyChild = i;
            }
            var children = new int[particles.Length];
            for (int i = 0; i < particles.Length; i++)
            {
                if (particles[i].Parent >= 0) children[particles[i].Parent]++;
            }
            for (int i = 0; i < particles.Length; i++)
            {
                int parent = particles[i].Parent;
                particles[i].Pinned = parent < 0 || particles[parent].OnlyChild != i;
                particles[i].MaxSwing = parent >= 0 && children[parent] > 1 ? _maxBranchSwing : _maxSwing;
            }
            _particles = particles;

            if (_body.Length == 0 && _animator.isHuman)
            {
                _body = new[]
                {
                    Sphere(HumanBodyBones.Hips, 0.13f),
                    Sphere(HumanBodyBones.Spine, 0.12f),
                    Sphere(HumanBodyBones.Chest, 0.13f),
                    Capsule(HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, 0.065f),
                    Capsule(HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, 0.065f),
                };
            }

            var probe = new GameObject("SpringBones Probe") { layer = 2 }; // Ignore Raycast: queries skip it
            probe.transform.SetParent(transform, false);
            _probe = probe.AddComponent<SphereCollider>();
            _probe.isTrigger = true;
            _probe.radius = _worldRadius;
            _fresh = true;
            return true;
        }

        private void Add(List<Particle> list, Transform bone, int parent)
        {
            int index = list.Count;
            Transform parentBone = parent >= 0 ? list[parent].Bone : null;
            list.Add(new Particle
            {
                Bone = bone,
                Owner = parentBone,
                Parent = parent,
                Length = parentBone != null ? Vector3.Distance(parentBone.position, bone.position) : 0f,
                RestLocal = bone.localRotation,
            });

            var children = new List<Transform>();
            foreach (Transform child in bone)
            {
                if (IsSimulated(child)) children.Add(child);
            }
            children.Sort((a, b) => ChainLength(b).CompareTo(ChainLength(a)));
            bool hasChild = children.Count > 0;
            foreach (Transform child in children) Add(list, child, index);
            if (hasChild || parentBone == null) return;

            // Leaf: a tail particle so the leaf bone itself can swing, out where its cloth goes (the centre of the
            // skin it carries, doubled to reach the edge). A leaf's cloth need not carry on in the line from its
            // parent: a collar flap runs sideways off a neck bone, and with its tail guessed straight up from the
            // neck, gravity pulling that tail down stood the real flap up beside the head.
            Vector3 along = bone.position - parentBone.position;
            Vector3 tailLocal = bone.InverseTransformPoint(bone.position + along);
            if (_skinCentres != null && _skinCentres.TryGetValue(bone, out Vector3 centre) && centre.magnitude > 0.005f)
            {
                tailLocal = centre * 2f;
            }
            list.Add(new Particle
            {
                Bone = null,
                Owner = bone,
                Parent = index,
                Length = Mathf.Max(0.01f, Vector3.Distance(bone.position, bone.TransformPoint(tailLocal))),
                TailLocal = tailLocal,
            });
        }

        /// <summary>
        /// For each simulated bone, the centre of the skin it carries, in its own frame (bind pose): weight squared,
        /// so vertices that mostly follow the bone decide. Build time only.
        /// </summary>
        private Dictionary<Transform, Vector3> SkinCentres()
        {
            var sums = new Dictionary<Transform, Vector4>();
            foreach (SkinnedMeshRenderer skin in GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                Mesh mesh = skin.sharedMesh;
                if (mesh == null || !mesh.isReadable) continue;
                Transform[] bones = skin.bones;
                Matrix4x4[] bind = mesh.bindposes;
                Vector3[] vertices = mesh.vertices;
                var perVertex = mesh.GetBonesPerVertex();
                var weights = mesh.GetAllBoneWeights();
                for (int v = 0, c = 0; v < vertices.Length; v++)
                {
                    for (int k = 0; k < perVertex[v]; k++)
                    {
                        BoneWeight1 w = weights[c + k];
                        Transform bone = w.boneIndex < bones.Length ? bones[w.boneIndex] : null;
                        if (bone == null || !IsSimulated(bone) || w.boneIndex >= bind.Length) continue;
                        Vector3 local = bind[w.boneIndex].MultiplyPoint3x4(vertices[v]);
                        float weight = w.weight * w.weight;
                        sums.TryGetValue(bone, out Vector4 sum);
                        sums[bone] = sum + new Vector4(local.x * weight, local.y * weight, local.z * weight, weight);
                    }
                    c += perVertex[v];
                }
            }
            var centres = new Dictionary<Transform, Vector3>();
            foreach (KeyValuePair<Transform, Vector4> sum in sums)
            {
                if (sum.Value.w > 1e-4f) centres[sum.Key] = new Vector3(sum.Value.x, sum.Value.y, sum.Value.z) / sum.Value.w;
            }
            return centres;
        }

        private Dictionary<Transform, Vector3> _skinCentres;

        private bool IsSimulated(Transform t) => t != null && t.name.Contains(_marker);

        private int ChainLength(Transform bone)
        {
            int longest = 0;
            foreach (Transform child in bone)
            {
                if (IsSimulated(child)) longest = Mathf.Max(longest, ChainLength(child));
            }
            return longest + 1;
        }

        private BodyCollider Sphere(HumanBodyBones bone, float radius) =>
            new BodyCollider { Bone = _animator.GetBoneTransform(bone), Radius = radius };

        private BodyCollider Capsule(HumanBodyBones from, HumanBodyBones to, float radius) =>
            new BodyCollider { Bone = _animator.GetBoneTransform(from), End = _animator.GetBoneTransform(to), Radius = radius };
    }
}
