using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace BoneJoursTale.Characters
{
    /// <summary>
    /// Lets a skinned skeleton come apart into rigid bone pieces and go back together: collapse into a pile,
    /// carry one piece (the skull) in the hands, reassemble. Pieces come from a <see cref="BonePieceLayout"/>;
    /// at the moment of detaching, the current skinned pose is baked, so each piece keeps the exact shape it had
    /// on the body. Physics and detaching only run in Play Mode (Timeline scrubbing never spawns pieces).
    /// Requests (from code or Timeline signals) are carried out in this component's LateUpdate, after animation,
    /// <see cref="SpineLean"/> and <see cref="ArmReachIK"/>, so pieces leave the body in its final pose.
    /// </summary>
    /// <remarks>
    /// Pieces live under their own scene-root container, not under the character, so pooling or deactivating the
    /// character never has to re-parent anything mid-(de)activation. <see cref="RestoreImmediate"/> puts every
    /// piece, bone scale, renderer flag and physics setting back to the bind state (full restore for pooling).
    /// </remarks>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(32000)] // after animation and IK, so returning pieces meet the final bone pose
    public sealed class BonePieces : MonoBehaviour
    {
        /// <summary>The rendering layer every loose piece is on: the drawn look draws what moves in its own coordinates from it (BodyCoordsFeature). Unused otherwise.</summary>
        public const uint PieceRenderingLayer = 1u << 7;

        public enum PieceState : byte { Attached, Held, Loose, Returning }

        [SerializeField] private SkinnedMeshRenderer _renderer;
        [SerializeField] private BonePieceLayout _layout;
        [Tooltip("Random speed added to each piece when the skeleton collapses (m/s).")]
        [SerializeField, Min(0f)] private float _scatterSpeed = 0.25f;
        [Tooltip("Random spin added to each piece when the skeleton collapses (rad/s).")]
        [SerializeField, Min(0f)] private float _scatterSpin = 3f;
        [SerializeField, Min(0.05f)] private float _reassembleDuration = 0.8f;
        [Tooltip("Delay between consecutive pieces when reassembling, root first (s).")]
        [SerializeField, Min(0f)] private float _reassembleStagger = 0.04f;
        [Tooltip("How high pieces arc on their way back (m).")]
        [SerializeField, Min(0f)] private float _reassembleLift = 0.3f;
        [Tooltip("Extra velocity on collapse, in the character's frame, per metre above the hips (m/s per m). Tips a body " +
                 "that is propped up (sitting against a wall) over instead of letting it settle where it sat.")]
        [SerializeField] private Vector3 _slump;
        [Tooltip("Cloth (cape, straps: the layout's soft vertices) gets its own skinned renderer when the body falls " +
                 "apart and stays on its bones, which follow the fallen pieces; spring bones (SpringBones) then drape it. " +
                 "Off: cloth is part of its piece's rigid mesh.")]
        [SerializeField] private bool _clothApart = true;
        [Tooltip("Whether the cloth (the layout's soft vertices: the cape) is worn. Off: drawn without it, here and in a fall.")]
        [SerializeField] private bool _wearCloth = true;
        [Tooltip("A loose piece this far below the character fell through the world; it is frozen and reported.")]
        [SerializeField, Min(1f)] private float _fallLimit = 25f;
        [Tooltip("A fighter's fall (FallApart): how fast the whole body starts to go over (rad/s), its top toward the fall.")]
        [SerializeField, Min(0f)] private float _fallTurn = 1.5f;
        [Tooltip("A fighter's fall (FallApart): the height it turns about, as a share of its hips' height (0.5: about the knees; " +
                 "the feet slide back a little as the rest goes over).")]
        [SerializeField, Range(0f, 1f)] private float _fallPivot = 0.5f;
        // A piece that starts inside the ground (or the stone) is eased out instead of launched.
        private const float MaxDepenetrationSpeed = 0.5f;
        // Loose pieces roll no further than bones do (PhysX has no rolling resistance)...
        private const float PieceAngularDamping = 2.5f;
        // ...but while a fighter goes over (FallApart) they tumble freely: at 2.5 a 1.5 m trunk piece standing on its round
        // end was held upright for a second and more (the enemies' killing blows read as misses).
        private const float FallingAngularDamping = 0.4f;
        private const float FallTime = 0.8f;      // the free tumble (s of game time); the body lies flat by then
        // A tall piece (0.6 m or longer, standing within 45 degrees of upright: the trunk piece with the legs in it) is kept
        // turning over at this rate at least until it is 60 degrees down or this long has passed. The first turn alone was
        // cancelled: 2a died with its 0.37 m trunk capsule in the bone pile's hull, the push-out lifted it (top 1.50 -> 1.58 m)
        // and it stood 1.4 s.
        private const float TallTurn = 2.2f, TallTime = 0.7f, TallLength = 0.6f;
        // Nothing of a fallen fighter rests standing: a piece 0.45 m or longer, within 60 degrees of upright, its top over
        // StandTop above the floor and still for StandStill s is sent over again (the way of the fall, then a quarter
        // round each time; from the second time on through whatever props it: Final_Enc2/F3 27 s, 2a's armoured trunk
        // settled against the player 1.07 m tall and stood there 6 s), at most MaxRetopples times.
        private const float StandTop = 0.6f, StandLength = 0.45f, StandStill = 0.25f, RetoppleTime = 0.6f;
        // One controlled correction per piece, through the bodies that prop it (M_c2c/M_enc2: repeated re-topples and slides
        // kept 2b's heap rolling in waves 2.5-5 s after death).
        private const int MaxRetopples = 1;
        // A leash on a fallen fighter's pieces: none rises faster than this (m/s; a bone's bounce is well under it). The
        // forced turn about a piece's middle drove its foot into what it stood on every physics step, and the push-out
        // threw the whole skeleton 1 m up to the ceiling (H_c2c f1704-1734, Enemy 1); the turn is now about its foot.
        private const float MaxRiseSpeed = 1f;
        // Propped on a prop (K_c2c: 2a's headless body upright against a coffin, then lying over it 1.21 m high; K_enc2:
        // 2b's arms standing against the altar's front): a piece over StandTop that leans on or lies on a prop (a static
        // collider standing PropHeight over the floor) is turned over away from it, or slid off it at SlideSpeed for
        // SlideTime toward its nearest side with open floor beyond. Pieces lying on other pieces (a heap) are left be.
        private const float PropHeight = 0.2f, SlideSpeed = 1f, SlideTime = 0.6f;
        // The correction must lower the piece (Q_f1: turned the way away from its prop, Enemy 1's leaning 1.48 m pelvis piece
        // first stood up, top 1.04 -> 1.41 m; Q_enc2: a slide's tip lifted 2a's trunk 0.77 -> 1.05 m): it stops if the
        // collider's top rises CorrectRise over its lowest so far. Lying "on a prop" means its lowest point RaisedBy off the
        // floor. Corrections start no later than CorrectBy after the fall; at SettleLatest everything still awake and not
        // falling sleeps (a capsule rocking on its round side kept 2a's heap awake to 3.5 s).
        private const float CorrectRise = 0.05f, RaisedBy = 0.1f, CorrectBy = 1.6f, SettleLatest = 2.5f;
        // A dead fighter's heap settles once (K_enc2: 2b's torso crept up the altar's front, 0.761 -> 0.857 m; M_enc2/M_c2c:
        // pieces still turned, rolled and crept 2.5-5 s after death): all still for SettleTime, they are put to sleep
        // together; from SettleBy after the fall each piece not being corrected sleeps as soon as it is slow (SleepSpeed,
        // SleepSpin), resting on the floor, a prop or another piece alike. Then no more corrections; a touch wakes a piece,
        // and it sleeps again once slow.
        private const float SettleTime = 0.3f, SettleBy = 1.5f, SleepSpeed = 0.15f, SleepSpin = 1f;
        private float _settleFor;
        private bool _settled;
        private const float HeapRestTime = 0.3f;  // a heap held (FallApart heap) once every piece has been still this long...
        private const float HeapLatest = 5f;      // ...or this long after its fall, still or not
        // A hidden subtree is scaled to almost nothing (its skin collapses onto the joint); not to zero, so IK
        // solvers that measure bone lengths never divide by zero.
        private static readonly Vector3 HiddenScale = Vector3.one * 1e-3f;
        private static bool Hidden(Transform t) => t.localScale.sqrMagnitude < 1e-4f;
        private const float MaxInheritedSpeed = 6f;

        private sealed class Runtime
        {
            public BonePieceLayout.Piece Data;
            public Transform Bone;
            public Vector3 BoneScale;
            public Transform CutBone;   // hidden on the skin when this piece is off (Bone or an ancestor)
            public Vector3 CutBoneScale;
            public bool AwayAtScatter;  // off him when the scatter began (an arm lying in the crypt, a skull in his hand): not waited for
            public GameObject Go;
            public Transform Tr;
            public Mesh Mesh;
            public Rigidbody Body;
            public BoxCollider Box;
            public CapsuleCollider Capsule;
            public PieceState State;
            public Vector3 PreviousBonePosition;
            public Vector3 BoneVelocity;
            public Vector3 FromPosition;
            public Quaternion FromRotation;
            public float ReturnTime;
            public float ReturnDuration;
            public float ReturnLift;
            public Vector3 ReturnSpread; // a scatter's outward swing on the way (zero on a plain return)
            public bool BlendRiders;    // riders ease from where they ride onto their own bones on the way back
            public int Depth;
            public int Pushes;          // times pushed over since it came off (a piece propped on the pile is left alone after a few)
            public int Upright = -1;    // a fighter's fall: a tall piece's long axis (0-2) while it is kept going over; -1: none
            public Vector3 ToppleAxis;  // ...the axis it is turned about (its top goes the way of the fall, or of a later push)
            public float ToppleUntil;   // ...until this game time at most
            public float StandFor;      // a fighter's fall: how long it has stood still and tall (s)
            public int Retopples;       // ...and how often it has been sent over again since
            public Vector3 SlideDir;    // ...slid off a prop it lies on: which way (flat)...
            public float SlideUntil;    // ...until this game time
            public float CorrectTop;    // ...the lowest its collider's top has been during the correction (it must not rise)
        }

        private struct SeverOrder
        {
            public string Bone;
            public Vector3 Velocity, Spin;
        }

        /// <summary>A prop (weapon, shield) that came off with a cut or a collapse, and where it belongs.</summary>
        private struct PropState
        {
            public Transform Prop, Parent;
            public Vector3 LocalPosition, LocalScale;
            public Quaternion LocalRotation;
            public Rigidbody Body;
            public bool AddedBody, AddedCollider;
            public int Pushes;
            public BoxCollider Collider;
        }

        private Runtime[] _pieces;
        private int[] _rootFirst;
        private readonly List<SeverOrder> _severs = new List<SeverOrder>(4);
        private readonly List<PropState> _props = new List<PropState>(4);
        // A reassembly takes the dropped props back too: they rise off the floor with the bones and are in the hand
        // when the skin comes back (it rose empty-handed, its sword left on the pile, and swung at nothing).
        private readonly List<Pose> _propFrom = new List<Pose>(4);
        private float _propReturnTime = -1f, _propReturnDuration;
        private readonly List<Transform> _scratch = new List<Transform>(128);
        private HashSet<Transform> _boneSet;
        private bool _propsDetachedWhileDisabled;
        private SkinnedMeshRenderer _cloth;
        private Mesh _clothMesh;
        private Transform _container;
        private Mesh _baked;
        private Mesh _source; // the skin as baked, cloth and all
        private Mesh _bare;   // the same without the cloth's triangles (same vertices, so layouts and bakes still fit)
        private PhysicsMaterial _physicsMaterial;
        private List<Vector3> _bakedVertices;
        private List<Vector3> _bakedNormals;
        private List<Vector4> _bakedTangents;
        private List<Vector3> _pieceVertices;
        private List<Vector3> _pieceNormals;
        private List<Vector4> _pieceTangents;
        private bool _velocityValid;
        private bool _wantCollapse, _wantReassemble;
        private int _wantRelease; // 0 none, 1 place, 2 drop
        private string _wantHoldBone;
        private Transform _wantHolder;
        private bool _reported;
        private int _busy; // pieces not Attached
        // A fighter's fall (FallApart): the way it goes over (zero: a plain Collapse), the free tumble's clock (game s,
        // -1: none), and a heap that is held where it came to rest.
        private Vector3 _fallAway;
        private float _fallAge = -1f, _heapRest;
        private bool _holdHeap, _heapHeld;

        public SkinnedMeshRenderer Renderer => _renderer;
        public BonePieceLayout Layout => _layout;
        /// <summary>True while any piece is off the body (held, loose or on its way back).</summary>
        public bool AnyDetached => _busy > 0;
        public bool IsCollapsed => _renderer != null && !_renderer.enabled && _busy > 0;
        /// <summary>A heap from <see cref="FallApart"/> that has come to rest and is held there (kinematic) until it reassembles.</summary>
        public bool HeapHeld => _heapHeld;
        /// <summary>A dead fighter's heap (<see cref="FallApart"/>, not a dormant one) has settled: its pieces sleep, nothing more corrects them.</summary>
        public bool Settled => _settled;

        /// <summary>
        /// Whether he wears his cloth (cape). Taking it off swaps the skin for one without the cloth's triangles; a
        /// fall then leaves no cape behind either. Play Mode only.
        /// </summary>
        public bool ClothWorn
        {
            get => _wearCloth;
            set
            {
                _wearCloth = value;
                if (CanAct()) ApplyCloth();
            }
        }

        private void ApplyCloth()
        {
            // With the cloth cape (the main character) the old cape keeps its top (the collar and the mantle over his shoulders, on
            // his chest's bone: his arms come out under it); the long part below is the cloth one.
            if (!_wearCloth && _bare == null) _bare = BuildBare(null);
            if (_wearCloth && _cape != null && _mantled == null)
            {
                HashSet<int> mantle = MantleVertices();
                _mantled = BuildBare(mantle);
                KeepOfCloth(mantle);
            }
            _renderer.sharedMesh = !_wearCloth ? _bare : _cape != null ? _mantled : _source;
            if (_cloth != null && !_wearCloth) _cloth.enabled = false;
            if (_cape != null) _cape.Worn = _wearCloth;
            HoldMantle(_renderer.enabled);
        }

        private SpringBones _springs;
        private Transform _capeRoot;

        /// <summary>
        /// The mantle is sculpted while he is whole: its spring bones stay in their rest shape (they swung the collar about on his
        /// walk). Fallen apart, they are let go and drape it.
        /// </summary>
        private void HoldMantle(bool whole)
        {
            if (_cape == null) return;
            if (_springs == null)
            {
                _springs = GetComponentInParent<SpringBones>(true);
                if (_springs == null) _springs = GetComponentInChildren<SpringBones>(true);
                foreach (Transform b in _renderer.bones)
                    if (b != null && b.name == "backAttach") _capeRoot = b;
            }
            if (_springs != null && _capeRoot != null) _springs.HoldUnder(_capeRoot, whole && _wearCloth);
        }

        private CapeCloth _cape;
        private Mesh _mantled; // the skin with the old cape's top only (the main character: the rest of his cape is CapeCloth)
        // The old cape's top: the vertices this much on the chest's cape bone and the two shoulder flaps' first bones.
        private const float MantleWeight = 0.25f;
        private static readonly string[] MantleBones = { "backAttach", "abac_dyn_01_04_l", "abac_dyn_01_04_r" };

        /// <summary>
        /// The old (Synty) cape's collar and shoulder mantle, in the source mesh's vertices. The user, 2026-11-16: his arms stayed
        /// inside the cloth cape, "orijinal pelerinin üst kısmını alıp sadece altını böyle clothy yapsak": the top is the sculpted one.
        /// </summary>
        private HashSet<int> MantleVertices()
        {
            var set = new HashSet<int>();
            Transform[] bones = _renderer.bones;
            var counts = new bool[bones.Length];
            for (int i = 0; i < bones.Length; i++) counts[i] = bones[i] != null && System.Array.IndexOf(MantleBones, bones[i].name) >= 0;
            NativeArray<byte> perVertex = _source.GetBonesPerVertex();
            NativeArray<BoneWeight1> weights = _source.GetAllBoneWeights();
            var start = new int[_source.vertexCount];
            for (int v = 0, cursor = 0; v < start.Length; v++)
            {
                start[v] = cursor;
                cursor += perVertex[v];
            }
            foreach (BonePieceLayout.Piece data in _layout.Pieces)
            {
                for (int k = data.HardVertexCount; k < data.Vertices.Length; k++)
                {
                    int v = data.Vertices[k];
                    float sum = 0f;
                    for (int w = 0; w < perVertex[v]; w++)
                    {
                        BoneWeight1 bw = weights[start[v] + w];
                        if (bw.boneIndex < counts.Length && counts[bw.boneIndex]) sum += bw.weight;
                    }
                    if (sum >= MantleWeight) set.Add(v);
                }
            }
            return set;
        }

        /// <summary>The fall's cloth renderer (the soft vertices) draws only the triangles wholly in <paramref name="keep"/>.</summary>
        private void KeepOfCloth(HashSet<int> keep)
        {
            if (_clothMesh == null) return;
            var soft = new List<int>();
            foreach (BonePieceLayout.Piece data in _layout.Pieces)
            {
                for (int k = data.HardVertexCount; k < data.Vertices.Length; k++) soft.Add(data.Vertices[k]);
            }
            int[] triangles = _clothMesh.GetTriangles(0);
            var kept = new List<int>(triangles.Length);
            for (int t = 0; t < triangles.Length; t += 3)
            {
                if (!keep.Contains(soft[triangles[t]]) || !keep.Contains(soft[triangles[t + 1]]) || !keep.Contains(soft[triangles[t + 2]])) continue;
                kept.Add(triangles[t]);
                kept.Add(triangles[t + 1]);
                kept.Add(triangles[t + 2]);
            }
            _clothMesh.SetTriangles(kept, 0, false);
        }

        /// <summary>
        /// The skin with every triangle that touches a soft (cloth) vertex left out; with <paramref name="keep"/>, the cloth's
        /// triangles wholly in it stay.
        /// </summary>
        private Mesh BuildBare(HashSet<int> keep)
        {
            var soft = new HashSet<int>();
            foreach (BonePieceLayout.Piece data in _layout.Pieces)
            {
                for (int k = data.HardVertexCount; k < data.Vertices.Length; k++) soft.Add(data.Vertices[k]);
            }
            Mesh bare = Instantiate(_source);
            bare.name = keep == null ? $"{_source.name}_NoCloth" : $"{_source.name}_Mantle";
            var kept = new List<int>();
            for (int sub = 0; sub < bare.subMeshCount; sub++)
            {
                int[] triangles = _source.GetTriangles(sub);
                kept.Clear();
                for (int t = 0; t < triangles.Length; t += 3)
                {
                    int a = triangles[t], b = triangles[t + 1], c = triangles[t + 2];
                    bool cloth = soft.Contains(a) || soft.Contains(b) || soft.Contains(c);
                    if (cloth && (keep == null || !keep.Contains(a) || !keep.Contains(b) || !keep.Contains(c))) continue;
                    kept.Add(triangles[t]);
                    kept.Add(triangles[t + 1]);
                    kept.Add(triangles[t + 2]);
                }
                bare.SetTriangles(kept, sub, true);
            }
            return bare;
        }

        /// <summary>See the field: velocity per metre above the hips added on collapse, in the character's frame.</summary>
        public Vector3 Slump
        {
            get => _slump;
            set => _slump = value;
        }

        public void Configure(SkinnedMeshRenderer skinnedRenderer, BonePieceLayout layout)
        {
            _renderer = skinnedRenderer;
            _layout = layout;
        }

        /// <summary>The detached piece for <paramref name="bone"/> (null while that bone is still attached).</summary>
        public Transform GetPiece(string bone)
        {
            int i = _layout != null ? _layout.IndexOf(bone) : -1;
            if (i < 0 || _pieces == null || _pieces[i].State == PieceState.Attached) return null;
            return _pieces[i].Tr;
        }

        // ------------------------------------------------------------------------------------------ actions

        /// <summary>Every attached piece drops off the body with its current velocity: the skeleton falls into a pile.</summary>
        /// <summary>
        /// Lets go of whatever it carries (its sword, a shield): the props fall as loose bodies with a little tumble, as
        /// in a cut, and come back with a reassembly or a restore. For a fighter that drops to the floor (a crawl would
        /// push the blade through the stones).
        /// </summary>
        public void DropProps()
        {
            if (!CanAct()) return;
            DetachProps(transform, Vector3.zero, Vector3.ProjectOnPlane(Random.onUnitSphere, Vector3.up).normalized * 1.5f);
        }

        /// <summary>
        /// H6, the bone-scatter dodge: the skeleton bursts into its pieces, which swing out and fly to where its bones are
        /// <paramref name="duration"/> s later (the body moves on meanwhile), and the skin comes back whole there. The
        /// pieces fly kinematic with their colliders off (nothing to trip the body that moves under them).
        /// </summary>
        public void Scatter(float duration, float lift, float spread)
        {
            if (!CanAct() || !CanScatter) return;
            _wantScatter = true;
            _scatterDuration = duration;
            _scatterLift = lift;
            _scatterOut = spread;
        }

        private bool _wantScatter, _scattering;

        /// <summary>
        /// He can burst into his bones now: whole, or with pieces off him that are simply away (an arm still lying where it fell, a skull in his
        /// hand), nothing on its way back or fallen. Those stay as they are; the rest bursts and comes together without them. (Only a whole
        /// body could: at the start, the arm lying in the crypt, the dodge was a bare step back, the user 2026-11-11.)
        /// </summary>
        public bool CanScatter
        {
            get
            {
                if (_pieces == null || _scattering || _renderer == null || !_renderer.enabled) return false;
                if (_busy == 0) return true;
                foreach (Runtime p in _pieces)
                {
                    if (p.State == PieceState.Returning) return false;
                }
                return true;
            }
        }
        private const float SwingClear = 0.08f;
        // What a flying piece may not swing into: everything but bodies (a character's capsule, hurtboxes, loose pieces).
        private static int WorldMask => ~LayerMask.GetMask("Player", "Hurtbox", "Ignore Raycast");

        /// <summary>
        /// Burst into bones by <see cref="Scatter"/> and on the way back: every limb still counts as his (the body
        /// asking "is the leg off?" mid-dodge got yes, dropped the dodge and hopped).
        /// </summary>
        public bool Scattering => _scattering;

        /// <summary>A piece is about to go back onto its bone (the bone's name): what was hung on the piece leaves it now.</summary>
        public event System.Action<string> Reattaching;
        private float _scatterDuration, _scatterLift, _scatterOut;

        private void DoScatter()
        {
            _scattering = true;
            // The true pose for what bursts; what is off him stays hidden on the skin (its scale kept), and is not waited for.
            foreach (Runtime p in _pieces)
            {
                p.AwayAtScatter = p.State != PieceState.Attached;
                if (p.AwayAtScatter) continue;
                if (p.CutBone != null && !IsAwayCut(p.CutBone)) p.CutBone.localScale = p.CutBoneScale;
                if (p.Bone != null && !IsAwayCut(p.Bone)) p.Bone.localScale = p.BoneScale;
            }
            Bake();
            int rank = 0;
            foreach (int i in _rootFirst)
            {
                Runtime p = _pieces[i];
                if (p.State != PieceState.Attached) continue;
                Detach(p);
                p.Body.isKinematic = true;
                p.Body.interpolation = RigidbodyInterpolation.None;
                if (p.Box != null) p.Box.enabled = false;
                if (p.Capsule != null) p.Capsule.enabled = false;
                p.FromPosition = p.Tr.position;
                p.FromRotation = p.Tr.rotation;
                p.ReturnTime = -rank * 0.012f;
                p.ReturnDuration = _scatterDuration;
                p.ReturnLift = _scatterLift * 0.5f;
                Vector3 outward = Vector3.ProjectOnPlane(p.Tr.position - transform.position, Vector3.up);
                outward = outward.sqrMagnitude > 1e-4f ? outward.normalized : Random.insideUnitSphere;
                p.ReturnSpread = (outward + Random.insideUnitSphere * 0.6f + Vector3.up * 0.3f) * _scatterOut;
                p.BlendRiders = false;
                p.State = PieceState.Returning;
                rank++;
            }
            _renderer.enabled = false;
        }

        public void Collapse()
        {
            if (!CanAct()) return;
            _fallAway = Vector3.zero; // a plain collapse: no fighter's fall
            _holdHeap = false;
            _wantCollapse = true;
        }

        /// <summary>
        /// A fighter's fall (the enemies'): as <see cref="Collapse"/>, but the whole body starts to go over at once, its top
        /// toward <paramref name="away"/> (flat; zero: a way of its own), turning about a point up its legs while its pieces
        /// tumble freely for a moment. Stacked pieces never stand balanced: the enemy layouts put the trousers and boots in
        /// the trunk piece, a 1.5-1.8 m post from the floor to the chest that a plain collapse left standing for a second.
        /// <paramref name="heap"/>: a dormant heap. Once its pieces (and dropped props) have come to rest they are held
        /// there, kinematic, so nobody walking into it carries them off; <see cref="Reassemble"/> takes them as they lie.
        /// </summary>
        public void FallApart(Vector3 away, bool heap)
        {
            if (!CanAct()) return;
            away.y = 0f;
            if (away.sqrMagnitude < 1e-4f) away = Vector3.ProjectOnPlane(Random.onUnitSphere, Vector3.up);
            _fallAway = away.sqrMagnitude > 1e-6f ? away.normalized : Vector3.forward;
            _holdHeap = heap;
            _wantCollapse = true;
        }

        private void DoCollapse()
        {
            // A held subtree hides its bones by scale; undo that first so the bake shows the true pose
            // (the renderer goes off right after, so nothing visibly changes).
            RestoreBoneScales();
            Bake();
            _stale = 0f;
            int propsBefore = _props.Count;
            // Weapons drop with the bones, tipping over (one held upright would land on its end and balance there).
            DetachProps(transform, Vector3.zero, Vector3.ProjectOnPlane(Random.onUnitSphere, Vector3.up).normalized * 2.5f);
            Vector3 slump = transform.TransformDirection(_slump);
            Vector3 tip = Vector3.Cross(Vector3.up, slump); // the matching tumble for pieces above the hips
            float hipsHeight = _pieces[_rootFirst[0]].Bone.position.y;
            // A fighter's fall: every piece starts on the same turn about a point up its legs (its top toward the fall,
            // what is below the point back a little), so nothing is left balancing and the body reacts on the first frame.
            bool over = _fallAway.sqrMagnitude > 0f;
            Vector3 turn = over ? Vector3.Cross(Vector3.up, _fallAway) * _fallTurn : Vector3.zero;
            Vector3 pivot = transform.position + Vector3.up * (_fallPivot * Mathf.Max(0f, hipsHeight - transform.position.y));
            for (int i = 0; i < _pieces.Length; i++)
            {
                Runtime p = _pieces[i];
                if (p.State != PieceState.Attached) continue;
                float height = Mathf.Max(0f, p.Bone.position.y - hipsHeight);
                Detach(p);
                Vector3 inherited = Vector3.ClampMagnitude(p.BoneVelocity, MaxInheritedSpeed);
                Vector3 velocity = inherited + slump * height + Random.insideUnitSphere * _scatterSpeed;
                Vector3 spin = (height > 0f ? tip : Vector3.zero) + Random.insideUnitSphere * _scatterSpin;
                if (over)
                {
                    velocity += Vector3.Cross(turn, ColliderCenter(p) - pivot);
                    spin += turn;
                }
                Loosen(p, velocity, spin);
                if (over)
                {
                    p.Body.angularDamping = FallingAngularDamping;
                    p.Upright = TallAxis(p);
                    p.ToppleAxis = Vector3.Cross(Vector3.up, _fallAway);
                    p.ToppleUntil = Time.time + TallTime;
                    p.StandFor = 0f;
                    p.Retopples = 0;
                    p.SlideUntil = 0f;
                }
            }
            if (over)
            {
                // The sword goes over with the hand that held it.
                for (int i = propsBefore; i < _props.Count; i++)
                {
                    PropState prop = _props[i];
                    if (prop.Body != null && prop.Prop != null) prop.Body.linearVelocity += Vector3.Cross(turn, prop.Prop.position - pivot);
                }
            }
            ScatterRiders();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            Log.Info(LogCategory.Pieces, $"BonePieces {name}: collapse {++_collapses}: the bodies' physics poses were up to {_stale:0.000} m from their transforms as they went dynamic (now set to them).", this);
            StartFallWatch();
#endif
            if (!over)
            {
                foreach (Runtime p in _pieces)
                {
                    if (p.State == PieceState.Loose && !p.Body.isKinematic) TipIfStanding(p, falling: true);
                }
            }
            _renderer.enabled = false;
            if (_cloth != null) _cloth.enabled = _wearCloth; // (the main character's: the mantle only, KeepOfCloth)
            HoldMantle(false);
            IgnoreStartingOverlaps();
            _fallAge = over ? 0f : -1f;
            _heapRest = 0f;
            _heapHeld = false;
            _settleFor = 0f;
            _settled = false;
        }

        /// <summary>The middle of <paramref name="p"/>'s collider in the world (its rigid body's centre of mass).</summary>
        private static Vector3 ColliderCenter(Runtime p) => p.Tr.TransformPoint(p.Capsule.enabled ? p.Capsule.center : p.Box.center);

        /// <summary>The long axis (0-2) of <paramref name="p"/>'s collider if it is a tall piece standing (see <see cref="TallTurn"/>); -1: not.</summary>
        private static int TallAxis(Runtime p)
        {
            int axis;
            float length;
            if (p.Capsule.enabled)
            {
                axis = p.Capsule.direction;
                length = p.Capsule.height;
            }
            else
            {
                Vector3 s = p.Box.size;
                axis = s.x >= s.y ? (s.x >= s.z ? 0 : 2) : (s.y >= s.z ? 1 : 2);
                length = s[axis];
            }
            return length >= TallLength && Mathf.Abs(AxisOf(p.Tr, axis).y) >= 0.7f ? axis : -1;
        }

        /// <summary>
        /// A fighter's fall: its tall pieces keep turning over (toward the fall, at <see cref="TallTurn"/> at least) until
        /// 60 degrees down or <see cref="TallTime"/>; nothing they lean on, start in or rub on holds them up. Physics step
        /// by physics step (a hit-stop's slowed steps included).
        /// </summary>
        private void FixedUpdate()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            WatchFall("before a physics step (moved since LateUpdate)");
#endif
            if (_pieces == null || _fallAge < 0f) return;
            foreach (Runtime p in _pieces)
            {
                if (p.State != PieceState.Loose || p.Body.isKinematic)
                {
                    p.Upright = -1; // no longer falling
                    continue;
                }
                if (p.Retopples > 0 && (p.Upright >= 0 || Time.time < p.SlideUntil))
                {
                    // A correction never lifts the piece: its top rising over the lowest it has been ends it.
                    float top = (p.Capsule.enabled ? (Collider)p.Capsule : p.Box).bounds.max.y;
                    if (top > p.CorrectTop + CorrectRise)
                    {
                        p.Upright = -1;
                        p.SlideUntil = 0f;
                        Vector3 up = p.Body.linearVelocity;
                        if (up.y > 0f) p.Body.linearVelocity = new Vector3(up.x, 0f, up.z);
                    }
                    else p.CorrectTop = Mathf.Min(p.CorrectTop, top);
                }
                if (p.Upright >= 0)
                {
                    Vector3 along = AxisOf(p.Tr, p.Upright);
                    if (Time.time > p.ToppleUntil || Mathf.Abs(along.y) < 0.5f) p.Upright = -1; // over
                    else TurnOver(p, along);
                }
                if (Time.time < p.SlideUntil) SlideOff(p);
                Vector3 v = p.Body.linearVelocity;
                if (v.y > MaxRiseSpeed) p.Body.linearVelocity = new Vector3(v.x, MaxRiseSpeed, v.z);
            }
        }

        /// <summary>
        /// Turns a tall piece over toward its <see cref="Runtime.ToppleAxis"/> at <see cref="TallTurn"/> at least, about the
        /// point it rests on (its lowest point), not its middle: its centre of mass moves on the circle round that point,
        /// so its foot is never driven into what it stands on, and the turn never lifts it (any fall it has is kept).
        /// </summary>
        private static void TurnOver(Runtime p, Vector3 along)
        {
            Rigidbody body = p.Body;
            float turning = Vector3.Dot(body.angularVelocity, p.ToppleAxis);
            if (turning >= TallTurn) return;
            Vector3 spin = body.angularVelocity + p.ToppleAxis * (TallTurn - turning);
            Vector3 carried = Vector3.Cross(spin, body.worldCenterOfMass - Foot(p, along));
            Vector3 now = body.linearVelocity;
            body.angularVelocity = spin;
            body.linearVelocity = new Vector3(carried.x, Mathf.Min(now.y, Mathf.Max(0f, carried.y)), carried.z);
        }

        /// <summary>
        /// A piece lying on a prop (or leaning on one) slides off it: along <see cref="Runtime.SlideDir"/> at
        /// <see cref="SlideSpeed"/> at least, its fall kept, never lifted and never spun (gravity tips it over the edge, or
        /// down the prop it leaned on).
        /// </summary>
        private static void SlideOff(Runtime p)
        {
            Rigidbody body = p.Body;
            Vector3 v = body.linearVelocity;
            float along = Vector3.Dot(new Vector3(v.x, 0f, v.z), p.SlideDir);
            if (along < SlideSpeed) v += p.SlideDir * (SlideSpeed - along);
            body.linearVelocity = new Vector3(v.x, Mathf.Min(v.y, 0f), v.z);
        }

        /// <summary>The lowest point of <paramref name="p"/>'s collider in the world (where it rests).</summary>
        private static Vector3 Foot(Runtime p, Vector3 along)
        {
            if (p.Capsule.enabled)
            {
                Vector3 center = p.Tr.TransformPoint(p.Capsule.center);
                float half = Mathf.Max(0f, p.Capsule.height * 0.5f - p.Capsule.radius);
                Vector3 end = along.y >= 0f ? center - along * half : center + along * half;
                return end - Vector3.up * p.Capsule.radius;
            }
            Vector3 c = p.Box.center, e = p.Box.size * 0.5f, lowest = Vector3.zero;
            float y = float.MaxValue;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = p.Tr.TransformPoint(c + new Vector3((i & 1) == 0 ? -e.x : e.x, (i & 2) == 0 ? -e.y : e.y, (i & 4) == 0 ? -e.z : e.z));
                if (corner.y >= y) continue;
                y = corner.y;
                lowest = corner;
            }
            return lowest;
        }

        /// <summary>
        /// After a fighter's fall (<see cref="FallApart"/>): the free tumble ends (bones roll no further than bones do), and
        /// a heap is held where it came to rest: every loose piece and dropped prop still for <see cref="HeapRestTime"/>
        /// (pieces still standing on end are pushed over first, which keeps them moving), or <see cref="HeapLatest"/> at most.
        /// </summary>
        private void UpdateFall(float dt)
        {
            if (_fallAge < 0f) return;
            float before = _fallAge;
            _fallAge += dt;
            if (before < FallTime && _fallAge >= FallTime)
            {
                foreach (Runtime p in _pieces) p.Body.angularDamping = PieceAngularDamping;
            }
            if (_fallAge >= TallTime) StillStanding(dt);
            if (!_holdHeap && _fallAge >= FallTime) SettleDead(dt);
            if (!_holdHeap || _heapHeld) return;
            bool still = _fallAge >= FallTime;
            for (int i = 0; still && i < _pieces.Length; i++)
            {
                Runtime p = _pieces[i];
                if (p.State == PieceState.Loose && !p.Body.isKinematic && !AtRest(p.Body)) still = false;
            }
            for (int i = 0; still && i < _props.Count; i++)
            {
                Rigidbody body = _props[i].Body;
                if (body != null && !body.isKinematic && !AtRest(body)) still = false;
            }
            _heapRest = still ? _heapRest + dt : 0f;
            if (_heapRest >= HeapRestTime || _fallAge >= HeapLatest) HoldHeap();
        }

        private static bool AtRest(Rigidbody body) =>
            body.IsSleeping() || (body.linearVelocity.sqrMagnitude < 0.0025f && body.angularVelocity.sqrMagnitude < 0.09f);

        /// <summary>
        /// A fighter's fall, once the first turn is over: any loose piece still standing (see <see cref="StandTop"/>) and
        /// still is sent over again, turned like the fall's tall pieces; the way changes each time, and from the second time
        /// on it goes through the bodies that prop it (his capsule, other pieces).
        /// </summary>
        private void StillStanding(float dt)
        {
            if (_settled || _fallAge > CorrectBy) return;
            float floor = transform.position.y;
            foreach (Runtime p in _pieces)
            {
                if (p.State != PieceState.Loose || p.Body.isKinematic || p.Body.IsSleeping() || p.Upright >= 0
                    || Time.time < p.SlideUntil || p.Retopples >= MaxRetopples) continue;
                int axis = LongAxis(p, out float length, out Collider shape);
                Vector3 along = AxisOf(p.Tr, axis);
                Vector3 rise = along.y >= 0f ? along : -along; // up along the piece
                Bounds bounds = shape.bounds;
                bool tall = bounds.max.y - floor > StandTop;
                bool onEnd = tall && length >= StandLength && rise.y >= 0.5f;
                // Lying up on a prop: its lowest point off the floor with a prop under it. Lying on the floor and merely
                // touching a prop is not it (Q_enc2: 2a's 0.37 m trunk, 0.76 m tall lying flat beside the altar, was slid,
                // lifted to 1.05 m and rocked 2 s).
                bool raised = Foot(p, along).y - floor > RaisedBy;
                Collider prop = onEnd || (tall && raised) ? PropUnder(shape, floor) : null;
                bool lying = !onEnd && tall && raised && prop != null;
                p.StandFor = (onEnd || lying) && !Moving(p.Body) ? p.StandFor + dt : 0f;
                if (p.StandFor < StandStill) continue;
                p.StandFor = 0f;
                LetThroughBodies(shape, p.Body); // (its one correction: through the bodies that prop it)
                Vector3 center = bounds.center;
                p.CorrectTop = bounds.max.y;
                Vector3 away = prop != null ? AwayFrom(prop, center) : Vector3.zero;
                Vector3 lean = new Vector3(rise.x, 0f, rise.z);
                if (onEnd && lean.magnitude > 0.17f && away.sqrMagnitude > 0f && Vector3.Dot(lean.normalized, away) < -0.3f)
                {
                    // Leaning on the prop: its foot slides away from it and its top comes down the prop (turning it away
                    // from the prop would first stand it up: Q_f1, Enemy 1's 1.48 m pelvis piece, 1.04 -> 1.41 m).
                    p.SlideDir = away;
                    p.SlideUntil = Time.time + SlideTime;
                }
                else if (onEnd)
                {
                    // Over the way it already leans (its top goes down at once); near upright, away from the prop it
                    // touches, else the way of the fall.
                    Vector3 way = lean.magnitude > 0.17f ? lean.normalized : away.sqrMagnitude > 0f ? away : _fallAway;
                    p.Upright = axis;
                    p.ToppleAxis = Vector3.Cross(Vector3.up, way);
                    p.ToppleUntil = Time.time + RetoppleTime;
                }
                else
                {
                    p.SlideDir = OffProp(prop, center, floor, p.Retopples);
                    p.SlideUntil = Time.time + SlideTime;
                }
                p.Retopples++;
                p.Body.angularDamping = FallingAngularDamping; // (back to 2.5 when it is over, below)
                p.Body.WakeUp();
            }
            foreach (Runtime p in _pieces)
            {
                if (p.Upright < 0 && Time.time >= p.SlideUntil && p.Retopples > 0 && _fallAge >= FallTime) p.Body.angularDamping = PieceAngularDamping;
            }
        }

        /// <summary>
        /// The prop <paramref name="shape"/> leans on or lies on: the nearest static collider it touches that stands over
        /// <see cref="PropHeight"/> above the floor (a coffin, the altar, a wall; not a floor tile, a body or another piece).
        /// </summary>
        private Collider PropUnder(Collider shape, float floor)
        {
            Bounds b = shape.bounds;
            int count = Physics.OverlapBoxNonAlloc(b.center, b.extents + Vector3.one * 0.05f, _overlaps, Quaternion.identity, ~0, QueryTriggerInteraction.Ignore);
            Collider best = null;
            float nearest = float.MaxValue;
            for (int k = 0; k < count; k++)
            {
                Collider c = _overlaps[k];
                if (c == shape || c.attachedRigidbody != null || c is CharacterController || c.bounds.max.y <= floor + PropHeight) continue;
                float d = (Nearest(c, b.center) - b.center).sqrMagnitude;
                if (d >= nearest) continue;
                nearest = d;
                best = c;
            }
            return best;
        }

        /// <summary>Flat, from <paramref name="prop"/> toward <paramref name="at"/> (zero when it cannot tell).</summary>
        private static Vector3 AwayFrom(Collider prop, Vector3 at)
        {
            Vector3 away = at - Nearest(prop, at);
            away.y = 0f;
            if (away.sqrMagnitude < 1e-4f)
            {
                away = at - prop.bounds.center;
                away.y = 0f;
            }
            return away.sqrMagnitude > 1e-4f ? away.normalized : Vector3.zero;
        }

        /// <summary>
        /// Which way a piece at <paramref name="at"/> slides off <paramref name="prop"/>: toward the nearest side of the prop's
        /// footprint with open floor beyond it (the NavMesh at the floor's height), else the nearest side (a later try takes
        /// the next nearest).
        /// </summary>
        private static Vector3 OffProp(Collider prop, Vector3 at, float floor, int attempt)
        {
            Bounds b = prop.bounds;
            Vector3[] sides = s_sides;
            float[] gaps = s_gaps;
            gaps[0] = b.max.x - at.x;
            gaps[1] = at.x - b.min.x;
            gaps[2] = b.max.z - at.z;
            gaps[3] = at.z - b.min.z;
            int[] order = s_order;
            for (int i = 0; i < 4; i++) order[i] = i;
            System.Array.Sort(order, (x, y) => gaps[x].CompareTo(gaps[y]));
            for (int i = 0; i < 4; i++)
            {
                int s = order[i];
                Vector3 beyond = at + sides[s] * (Mathf.Max(0f, gaps[s]) + 0.4f);
                beyond.y = floor;
                if (UnityEngine.AI.NavMesh.SamplePosition(beyond, out UnityEngine.AI.NavMeshHit hit, 0.3f, UnityEngine.AI.NavMesh.AllAreas)
                    && Mathf.Abs(hit.position.y - floor) < 0.2f) return sides[s];
            }
            return sides[order[attempt % 4]];
        }

        /// <summary>The point of <paramref name="c"/> nearest <paramref name="p"/> (its bounds' for a concave mesh, which ClosestPoint does not take).</summary>
        private static Vector3 Nearest(Collider c, Vector3 p) =>
            c is MeshCollider mesh && !mesh.convex || c is TerrainCollider ? c.ClosestPointOnBounds(p) : c.ClosestPoint(p);

        /// <summary>
        /// A dead fighter's fall (not a heap, which is held): once every loose piece and dropped prop has been still for
        /// <see cref="SettleTime"/> (none being turned or slid), they are put to sleep; a touch wakes them, and they sleep again
        /// once still.
        /// </summary>
        private void SettleDead(float dt)
        {
            bool late = _fallAge >= SettleBy, latest = _fallAge >= SettleLatest, still = true, asleep = true;
            for (int i = 0; i < _pieces.Length; i++)
            {
                Runtime p = _pieces[i];
                if (p.State != PieceState.Loose || p.Body.isKinematic) continue;
                bool busy = p.Upright >= 0 || Time.time < p.SlideUntil;
                if (!busy && !p.Body.IsSleeping() && (late && Slow(p.Body) || latest && Landed(p.Body))) p.Body.Sleep();
                if (busy || !AtRest(p.Body)) still = false;
                if (busy || !p.Body.IsSleeping()) asleep = false;
            }
            for (int i = 0; i < _props.Count; i++)
            {
                Rigidbody body = _props[i].Body;
                if (body == null || body.isKinematic) continue;
                if (!body.IsSleeping() && (late && Slow(body) || latest && Landed(body))) body.Sleep();
                if (!AtRest(body)) still = false;
                if (!body.IsSleeping()) asleep = false;
            }
            _settleFor = still ? _settleFor + dt : 0f;
            if (_settleFor >= SettleTime)
            {
                foreach (Runtime p in _pieces)
                {
                    if (p.State == PieceState.Loose && !p.Body.isKinematic && !p.Body.IsSleeping()) p.Body.Sleep();
                }
                foreach (PropState prop in _props)
                {
                    if (prop.Body != null && !prop.Body.isKinematic && !prop.Body.IsSleeping()) prop.Body.Sleep();
                }
                asleep = true;
            }
            if (asleep) _settled = true;
        }

        private static bool Slow(Rigidbody body) =>
            body.linearVelocity.sqrMagnitude < SleepSpeed * SleepSpeed && body.angularVelocity.sqrMagnitude < SleepSpin * SleepSpin;

        /// <summary>Not falling (at <see cref="SettleLatest"/> a rocking or creeping piece sleeps; one still dropping does not).</summary>
        private static bool Landed(Rigidbody body) => Mathf.Abs(body.linearVelocity.y) < 0.5f;

        private static readonly Vector3[] s_sides = { Vector3.right, Vector3.left, Vector3.forward, Vector3.back };
        private static readonly float[] s_gaps = new float[4];
        private static readonly int[] s_order = new int[4];

        /// <summary>The long axis of <paramref name="p"/>'s collider (0-2), its length and the collider itself.</summary>
        private static int LongAxis(Runtime p, out float length, out Collider shape)
        {
            if (p.Capsule.enabled)
            {
                shape = p.Capsule;
                length = p.Capsule.height;
                return p.Capsule.direction;
            }
            shape = p.Box;
            Vector3 s = p.Box.size;
            int axis = s.x >= s.y ? (s.x >= s.z ? 0 : 2) : (s.y >= s.z ? 1 : 2);
            length = s[axis];
            return axis;
        }

        /// <summary>
        /// A piece propped up on the bodies round it (his capsule, a fellow's pieces, a dropped sword) stops colliding with
        /// them and goes over through them; the world (floor, walls) still holds it. Ignore pairs drop when a collider
        /// goes inactive (every restore and reassembly).
        /// </summary>
        private void LetThroughBodies(Collider shape, Rigidbody body)
        {
            Bounds b = shape.bounds;
            int count = Physics.OverlapBoxNonAlloc(b.center, b.extents + Vector3.one * 0.05f, _overlaps, Quaternion.identity, ~0, QueryTriggerInteraction.Ignore);
            for (int k = 0; k < count; k++)
            {
                Collider other = _overlaps[k];
                if (other == shape || other.attachedRigidbody == body) continue;
                if (other is CharacterController || other.attachedRigidbody != null) Physics.IgnoreCollision(shape, other);
            }
        }

        /// <summary>
        /// A fallen body's bones stay where they lie from now on (kinematic until it reassembles or is restored), as a heap's do: people walking through
        /// the field after a fight carried a skeleton's spine 25 m on their legs (their bodies are kinematic movers, Night_r4).
        /// </summary>
        public void HoldWhereTheyLie() => HoldHeap();

        /// <summary>
        /// He walked into a held heap's bone (or its dropped sword): that one is let go so his step shoves it out of his way, as
        /// loose planks are. Two of the night's dead fell in the gate's mouth and their held bones walled it shut (the
        /// poster could not be reached, Tum_4_Gece 2026-11-08). False: not a held loose piece of this body.
        /// </summary>
        public bool LetGo(Rigidbody body)
        {
            if (!_heapHeld || body == null || !body.isKinematic) return false;
            bool mine = false;
            foreach (Runtime p in _pieces)
                if (p.Body == body && p.State == PieceState.Loose && p.Tr.parent == _container) { mine = true; break; }
            if (!mine)
                foreach (PropState prop in _props)
                    if (prop.Body == body) { mine = true; break; }
            if (!mine) return false;
            body.isKinematic = false;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            body.WakeUp();
            return true;
        }

        /// <summary>The heap stays where it lies: its loose pieces and dropped props kinematic (no interpolation) until it reassembles.</summary>
        private void HoldHeap()
        {
            _heapHeld = true;
            foreach (Runtime p in _pieces)
            {
                if (p.State == PieceState.Loose && !p.Body.isKinematic) Freeze(p.Body);
            }
            foreach (PropState prop in _props)
            {
                if (prop.Body != null && !prop.Body.isKinematic) Freeze(prop.Body);
            }
        }

        private static void Freeze(Rigidbody body)
        {
            body.linearVelocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
            body.isKinematic = true;
            body.interpolation = RigidbodyInterpolation.None;
        }

        /// <summary>A fighter's fall is over (a reassembly or a restore): no tumble clock, no held heap, every piece's damping as built.</summary>
        private void EndFall()
        {
            _fallAge = -1f;
            _heapRest = 0f;
            _holdHeap = _heapHeld = false;
            if (_pieces == null) return;
            foreach (Runtime p in _pieces)
            {
                if (p.Body != null) p.Body.angularDamping = PieceAngularDamping;
                p.Upright = -1;
                p.StandFor = 0f;
                p.Retopples = 0;
                p.SlideUntil = 0f;
            }
            _settleFor = 0f;
            _settled = false;
        }

        /// <summary>
        /// A limb cut off earlier flew as one rigid piece (the pieces below it ride on the top one). When the body
        /// falls apart, so does the limb: each rider gets its own collider back and keeps the velocity it had on
        /// the limb. Riders on a piece that is not flying (a skull set down kinematic) stay where they are.
        /// </summary>
        private void ScatterRiders()
        {
            for (int i = 0; i < _pieces.Length; i++)
            {
                Runtime p = _pieces[i];
                if (p.State != PieceState.Loose || !IsPiece(p.Tr.parent)) continue;
                Rigidbody carrier = p.Tr.parent.GetComponentInParent<Rigidbody>();
                if (carrier == null || carrier.isKinematic) continue;
                p.Mesh.GetVertices(_pieceVertices);
                FitCollider(p, _pieceVertices);
                // A rider has no collider of its own: it may have come to rest partly in the ground, and would
                // fall through once it has one.
                float lowest = float.MaxValue;
                foreach (Vector3 v in _pieceVertices) lowest = Mathf.Min(lowest, p.Tr.TransformPoint(v).y);
                float ground = transform.position.y;
                if (lowest < ground) p.Tr.position += Vector3.up * (ground - lowest + 0.01f);
                Loosen(p, carrier.GetPointVelocity(p.Tr.position), carrier.angularVelocity);
            }
        }

        /// <summary>
        /// Takes <paramref name="bone"/>'s piece (with every piece below it, e.g. the jaw under the skull) off the
        /// body and parents it to <paramref name="holder"/>, which then carries it. Animate the holder from where
        /// the bone is at that moment so the piece does not jump.
        /// </summary>
        public void Hold(string bone, Transform holder)
        {
            if (!CanAct() || holder == null) return;
            _wantHoldBone = bone;
            _wantHolder = holder;
        }

        private void DoSever(SeverOrder order)
        {
            int index = _layout.IndexOf(order.Bone);
            if (index < 0)
            {
                Debug.LogWarning($"[BonePieces] No piece for bone '{order.Bone}' on {name}.", this);
                return;
            }
            Runtime top = _pieces[index];
            if (top.State != PieceState.Attached) return;

            Bake();
            Detach(top);
            for (int i = 0; i < _pieces.Length; i++)
            {
                Runtime p = _pieces[i];
                if (p == top || p.State != PieceState.Attached || !IsBelow(i, index)) continue;
                Detach(p);
                p.Tr.SetParent(top.Tr, true); // one rigid limb: the top piece's collider stands for all of it
                p.Box.enabled = false;
                p.Capsule.enabled = false;
                p.State = PieceState.Loose;
            }
            // The top piece's collider stands for the riders too, so it must cover them: fitted to the top piece
            // alone (a collarbone stub), the forearm riding on it stood straight up off the stub's little box.
            FitColliderWithRiders(top);
            Loosen(top, order.Velocity, order.Spin);
            DetachProps(top.CutBone, order.Velocity, order.Spin);
            top.CutBone.localScale = HiddenScale; // after the props left: they would shrink with it
        }

        /// <summary>
        /// Weapons and shields hanging off the bones under <paramref name="under"/> (a non-bone child of a bone that
        /// renders something) come off as their own rigid bodies. <see cref="RestoreImmediate"/> puts them back.
        /// </summary>
        private void DetachProps(Transform under, Vector3 velocity, Vector3 spin)
        {
            _scratch.Clear();
            under.GetComponentsInChildren(false, _scratch);
            foreach (Transform t in _scratch)
            {
                if (t == under || _boneSet.Contains(t) || t.parent == null || !_boneSet.Contains(t.parent)) continue;
                if (t.GetComponentInChildren<Renderer>() == null) continue;

                var state = new PropState
                {
                    Prop = t,
                    Parent = t.parent,
                    LocalPosition = t.localPosition,
                    LocalRotation = t.localRotation,
                    LocalScale = t.localScale,
                };
                t.SetParent(_container, true);
                state.Body = t.GetComponent<Rigidbody>();
                state.AddedBody = state.Body == null;
                if (state.AddedBody) state.Body = t.gameObject.AddComponent<Rigidbody>();
                state.Collider = PropCollider(t, out state.AddedCollider);
                state.Collider.sharedMaterial = _physicsMaterial;
                state.Body.mass = 1.5f;
                state.Body.maxDepenetrationVelocity = MaxDepenetrationSpeed;
                state.Body.linearDamping = 0.1f;
                state.Body.angularDamping = 1f;
                _stale = Mathf.Max(_stale, GoDynamic(state.Body, t, velocity, spin));
                _props.Add(state);
            }
        }

        /// <summary>
        /// The box the prop falls on (see <see cref="PropBox"/>): the one baked into the prop if there is one, else one
        /// made here round its biggest mesh, else (mesh not readable in a player) its mesh's own box.
        /// </summary>
        private BoxCollider PropCollider(Transform prop, out bool added)
        {
            foreach (BoxCollider baked in prop.GetComponentsInChildren<BoxCollider>(true))
            {
                if (baked.name != PropBox.Name) continue;
                baked.gameObject.SetActive(true);
                baked.enabled = true;
                added = false;
                return baked;
            }

            added = true;
            MeshFilter biggest = null;
            float volume = -1f;
            foreach (MeshFilter filter in prop.GetComponentsInChildren<MeshFilter>())
            {
                if (filter.sharedMesh == null) continue;
                Vector3 size = Vector3.Scale(filter.sharedMesh.bounds.size, filter.transform.lossyScale);
                float v = Mathf.Abs(size.x * size.y * size.z) + size.sqrMagnitude * 1e-3f; // a flat mesh still counts
                if (v <= volume) continue;
                volume = v;
                biggest = filter;
            }
            Transform parent = biggest != null ? biggest.transform : prop;
            BoxCollider box = biggest != null ? PropBox.Add(parent, biggest.sharedMesh, _propVertices) : null;
            if (box != null) return box;
            var holder = new GameObject(PropBox.Name) { layer = prop.gameObject.layer };
            holder.transform.SetParent(parent, false);
            box = holder.AddComponent<BoxCollider>();
            box.center = biggest != null ? biggest.sharedMesh.bounds.center : Vector3.zero;
            box.size = biggest != null ? Vector3.Max(biggest.sharedMesh.bounds.size, Vector3.one * 0.01f) : Vector3.one * 0.1f;
            return box;
        }

        private readonly List<Vector3> _propVertices = new List<Vector3>();

        private void ReattachProps()
        {
            foreach (PropState state in _props)
            {
                if (state.Prop == null) continue;
                if (state.Body != null)
                {
                    if (!state.Body.isKinematic)
                    {
                        state.Body.linearVelocity = Vector3.zero;
                        state.Body.angularVelocity = Vector3.zero;
                    }
                    if (state.AddedBody) Destroy(state.Body);
                    else
                    {
                        state.Body.isKinematic = true;
                        state.Body.interpolation = RigidbodyInterpolation.None;
                    }
                }
                if (state.Collider != null && state.AddedCollider) Destroy(state.Collider.gameObject);
                else if (state.Collider != null) state.Collider.enabled = false; // baked into the prop: kept for the next drop
                state.Prop.SetParent(state.Parent, false);
                state.Prop.SetLocalPositionAndRotation(state.LocalPosition, state.LocalRotation);
                state.Prop.localScale = state.LocalScale;
                state.Prop.gameObject.SetActive(true);
            }
            _props.Clear();
            _propsDetachedWhileDisabled = false;
        }

        private void DoHold(string bone, Transform holder)
        {
            int index = _layout.IndexOf(bone);
            if (index < 0)
            {
                Debug.LogWarning($"[BonePieces] No piece for bone '{bone}' on {name}.", this);
                return;
            }
            Runtime top = _pieces[index];
            if (top.State != PieceState.Attached) return;

            Bake();
            Detach(top);
            top.Tr.SetParent(holder, true);
            top.State = PieceState.Held;
            for (int i = 0; i < _pieces.Length; i++)
            {
                Runtime p = _pieces[i];
                if (p == top || p.State != PieceState.Attached || !IsBelow(i, index)) continue;
                Detach(p);
                p.Tr.SetParent(top.Tr, true); // rides along; the top piece's collider stands for both
                p.Box.enabled = false;
                p.Capsule.enabled = false;
                p.State = PieceState.Held;
            }
            // Hide the subtree on the skin (scale 0 collapses its vertices to the joint).
            top.CutBone.localScale = HiddenScale;
        }

        /// <summary>
        /// Cuts <paramref name="bone"/>'s piece off with everything below it (an upper arm takes the forearm, the hand
        /// and whatever the hand holds) and lets it fly with <paramref name="velocity"/> and <paramref name="spin"/>
        /// (world space). The body keeps going without it: the skin hides the cut subtree.
        /// </summary>
        public void Sever(string bone, Vector3 velocity, Vector3 spin)
        {
            if (CanAct()) _severs.Add(new SeverOrder { Bone = bone, Velocity = velocity, Spin = spin });
        }

        /// <summary>How much of its size the head's piece is shown at (1; the skull burst takes it to nothing and out again): the eyes and the hood on it follow.</summary>
        public float HeadShown { get; set; } = 1f;

        /// <summary>True once <paramref name="bone"/>'s piece is off the body.</summary>
        public bool IsOff(string bone)
        {
            int i = _layout != null ? _layout.IndexOf(bone) : -1;
            return i >= 0 && _pieces != null && _pieces[i].State != PieceState.Attached;
        }

        /// <summary>Hold for the skull: what Timeline signals call.</summary>
        public void HoldHead(Transform holder) => Hold("head", holder);

        /// <summary>Leaves every held piece where it is (kinematic, e.g. the skull set down on the ground).</summary>
        public void PlaceHeld()
        {
            if (CanAct()) _wantRelease = 1;
        }

        /// <summary>Lets every held piece fall.</summary>
        public void DropHeld()
        {
            if (CanAct()) _wantRelease = 2;
        }

        /// <summary>Every detached piece flies back to its bone, root first; the skin returns once all have arrived.</summary>
        public void Reassemble()
        {
            if (CanAct()) _wantReassemble = true;
        }

        private void DoReassemble()
        {
            if (_busy == 0) return;
            // A held heap rises as it lies (its pieces go kinematic below either way): the same flight as a loose one.
            EndFall();
            int rank = 0;
            foreach (int i in _rootFirst)
            {
                Runtime p = _pieces[i];
                if (p.State == PieceState.Attached || p.State == PieceState.Returning) continue;
                if (p.Tr.parent != _container && IsPiece(p.Tr.parent)) continue; // rides on its parent piece
                p.Tr.SetParent(_container, true);
                p.Body.isKinematic = true;
                p.Body.interpolation = RigidbodyInterpolation.None;
                p.FromPosition = p.Tr.position;
                p.FromRotation = p.Tr.rotation;
                p.ReturnTime = -rank * _reassembleStagger;
                p.ReturnDuration = _reassembleDuration;
                p.ReturnLift = _reassembleLift;
                p.BlendRiders = false;
                p.ReturnSpread = Vector3.zero;
                p.State = PieceState.Returning;
                rank++;
            }
            if (_props.Count > 0)
            {
                _propFrom.Clear();
                foreach (PropState prop in _props)
                {
                    if (prop.Prop == null)
                    {
                        _propFrom.Add(default);
                        continue;
                    }
                    if (prop.Body != null)
                    {
                        if (!prop.Body.isKinematic)
                        {
                            prop.Body.linearVelocity = Vector3.zero;
                            prop.Body.angularVelocity = Vector3.zero;
                        }
                        prop.Body.isKinematic = true;
                        prop.Body.interpolation = RigidbodyInterpolation.None;
                    }
                    if (prop.Collider != null) prop.Collider.enabled = false;
                    _propFrom.Add(new Pose(prop.Prop.position, prop.Prop.rotation));
                }
                _propReturnTime = 0f;
                _propReturnDuration = _reassembleDuration + Mathf.Max(0, rank - 1) * _reassembleStagger;
            }
        }

        /// <summary>The dropped props on their way back to their bones (eased like the pieces, lifting off the floor).</summary>
        private void ReturnProps(float dt)
        {
            if (_propReturnTime < 0f) return;
            _propReturnTime += dt;
            float u = Mathf.Clamp01(_propReturnTime / Mathf.Max(0.05f, _propReturnDuration));
            float e = u * u * (3f - 2f * u);
            for (int i = 0; i < _props.Count && i < _propFrom.Count; i++)
            {
                PropState prop = _props[i];
                if (prop.Prop == null || prop.Parent == null) continue;
                Vector3 to = prop.Parent.TransformPoint(prop.LocalPosition);
                Quaternion turn = prop.Parent.rotation * prop.LocalRotation;
                prop.Prop.SetPositionAndRotation(
                    Vector3.Lerp(_propFrom[i].position, to, e) + Vector3.up * (_reassembleLift * Mathf.Sin(Mathf.PI * e)),
                    Quaternion.Slerp(_propFrom[i].rotation, turn, e));
            }
        }

        // ------------------------------------------------------------------------------------------ one piece at a time

        /// <summary>
        /// Takes <paramref name="bone"/>'s piece, with every piece below it riding on it as one rigid limb, off the
        /// body at once, in the pose the body has right now (sample the animation first), and leaves it kinematic
        /// where it came off for the caller to place. For a skeleton that starts out in pieces. Props hanging under
        /// the cut drop as in a <see cref="Sever"/>. Returns the piece (null outside Play Mode or for a bad bone).
        /// </summary>
        public Transform DetachNow(string bone) => DetachNow(bone, null);

        /// <summary>
        /// As <see cref="DetachNow(string)"/>, with <paramref name="poseFirst"/> run on the bones before the piece is baked (a limb laid straight
        /// as it comes off). The bones are left as it put them: the animation writes them again next frame.
        /// </summary>
        public Transform DetachNow(string bone, System.Action poseFirst)
        {
            if (!CanAct()) return null;
            int index = _layout.IndexOf(bone);
            if (index < 0)
            {
                Debug.LogWarning($"[BonePieces] No piece for bone '{bone}' on {name}.", this);
                return null;
            }
            Runtime top = _pieces[index];
            if (top.State != PieceState.Attached) return top.Tr;

            poseFirst?.Invoke();
            Bake();
            Detach(top);
            top.State = PieceState.Loose; // kinematic: lies where it is put
            for (int i = 0; i < _pieces.Length; i++)
            {
                Runtime p = _pieces[i];
                if (p == top || p.State != PieceState.Attached || !IsBelow(i, index)) continue;
                Detach(p);
                p.Tr.SetParent(top.Tr, true);
                p.Box.enabled = false;
                p.Capsule.enabled = false;
                p.State = PieceState.Loose;
            }
            FitColliderWithRiders(top);
            DetachProps(top.CutBone, Vector3.zero, Vector3.zero);
            top.CutBone.localScale = HiddenScale;
            return top.Tr;
        }

        /// <summary>
        /// A piece off the body (held or lying), with its riders, drawn again from the skin as the bones stand after <paramref name="pose"/>
        /// (run on the bones first): an arm off his shoulder laid straight as a stick (the user, 2026-11-13: "o kol düz durmalı, elimizde sopa
        /// gibi tutabilmeliyiz"), its dead fingers closed round a key. The piece stays where it is; each rider is put where its bone now sits
        /// on the piece's bone. Its colliders keep whether they were on. False when the piece is on the body.
        /// </summary>
        public bool Rebake(string bone, System.Action pose)
        {
            if (!CanAct()) return false;
            int index = _layout.IndexOf(bone);
            if (index < 0) return false;
            Runtime top = _pieces[index];
            if (top.State == PieceState.Attached || top.State == PieceState.Returning || top.CutBone == null) return false;
            // The hidden cut drawn full size for the bake (its bones are posed at a thousandth of their size otherwise), hidden again after.
            Vector3 hidden = top.CutBone.localScale;
            top.CutBone.localScale = top.CutBoneScale;
            pose?.Invoke();
            Bake();
            Quaternion topTurn = top.Bone.rotation;
            Vector3 topAt = top.Bone.position;
            Quaternion back = Quaternion.Inverse(topTurn);
            Redraw(top);
            foreach (Runtime p in _pieces)
            {
                if (p == top || p.Tr.parent != top.Tr) continue;
                Redraw(p);
                p.Tr.localPosition = back * (p.Bone.position - topAt);
                p.Tr.localRotation = back * p.Bone.rotation;
            }
            top.CutBone.localScale = hidden;
            return true;
        }

        private void Redraw(Runtime p)
        {
            bool box = p.Box.enabled, capsule = p.Capsule.enabled;
            BuildPieceMesh(p);
            p.Box.enabled = box;
            p.Capsule.enabled = capsule;
        }

        /// <summary>
        /// A piece already off the body (lying where it was put, or fallen) goes into <paramref name="holder"/>'s
        /// keeping at once, with its riders; its collider goes off so it cannot shove the body that carries it.
        /// </summary>
        public bool Grab(string bone, Transform holder)
        {
            if (!CanAct() || holder == null) return false;
            int index = _layout.IndexOf(bone);
            if (index < 0) return false;
            Runtime top = _pieces[index];
            if (top.State != PieceState.Loose && top.State != PieceState.Held) return false;
            if (!top.Body.isKinematic)
            {
                top.Body.linearVelocity = Vector3.zero;
                top.Body.angularVelocity = Vector3.zero;
                top.Body.isKinematic = true;
                top.Body.interpolation = RigidbodyInterpolation.None;
            }
            top.Tr.SetParent(holder, true);
            top.State = PieceState.Held;
            top.Box.enabled = false;
            top.Capsule.enabled = false;
            foreach (Runtime p in _pieces)
            {
                if (p != top && p.Tr.parent == top.Tr) p.State = PieceState.Held;
            }
            return true;
        }

        /// <summary>
        /// <paramref name="bone"/>'s piece (held or lying) eases onto its bone in <paramref name="duration"/> seconds,
        /// straight (no arc), its riders onto theirs, and is part of the skin again when it arrives. Bring it close
        /// first (the hand pressing it into the socket): this is the click, not the journey.
        /// </summary>
        public void AttachNow(string bone, float duration)
        {
            if (!CanAct()) return;
            int index = _layout.IndexOf(bone);
            if (index < 0) return;
            Runtime top = _pieces[index];
            if (top.State == PieceState.Attached || top.State == PieceState.Returning) return;
            top.Tr.SetParent(_container, true);
            if (!top.Body.isKinematic)
            {
                top.Body.linearVelocity = Vector3.zero;
                top.Body.angularVelocity = Vector3.zero;
            }
            top.Body.isKinematic = true;
            top.Body.interpolation = RigidbodyInterpolation.None;
            top.FromPosition = top.Tr.position;
            top.FromRotation = top.Tr.rotation;
            top.ReturnTime = 0f;
            top.ReturnDuration = Mathf.Max(0.01f, duration);
            top.ReturnLift = 0f;
            top.BlendRiders = true;
            top.ReturnSpread = Vector3.zero;
            top.State = PieceState.Returning;
            foreach (Runtime p in _pieces)
            {
                if (p == top || p.Tr.parent != top.Tr) continue;
                // Where the rider sits on the top piece now; it eases from there onto its bone.
                p.FromPosition = p.Tr.localPosition;
                p.FromRotation = p.Tr.localRotation;
            }
        }

        /// <summary>The state of <paramref name="bone"/>'s piece (Attached outside Play Mode).</summary>
        public PieceState StateOf(string bone)
        {
            int i = _layout != null ? _layout.IndexOf(bone) : -1;
            return i >= 0 && _pieces != null ? _pieces[i].State : PieceState.Attached;
        }

        /// <summary>
        /// Where <paramref name="bone"/> is in the world as the skin would show it: a bone under a hidden (zero-scaled)
        /// cut sits on its joint, so its position is worked out as if the cut were shown. Where a piece goes when it
        /// is put back.
        /// </summary>
        public Pose ShownPose(string bone)
        {
            int i = _layout != null ? _layout.IndexOf(bone) : -1;
            if (i < 0 || _pieces == null) return default;
            return ShownPose(_pieces[i].Bone);
        }

        private Pose ShownPose(Transform bone)
        {
            // The nearest hidden cut at or above the bone.
            Runtime cut = null;
            foreach (Runtime p in _pieces)
            {
                if (!Hidden(p.CutBone) || (bone != p.CutBone && !bone.IsChildOf(p.CutBone))) continue;
                if (cut == null || cut.CutBone.IsChildOf(p.CutBone)) cut = p; // the highest hidden cut
            }
            if (cut == null) return new Pose(bone.position, bone.rotation);

            int depth = 0;
            for (Transform t = bone; t != cut.CutBone && depth < _chain.Length; t = t.parent) _chain[depth++] = t;
            Transform cutBone = cut.CutBone;
            Matrix4x4 m = (cutBone.parent != null ? cutBone.parent.localToWorldMatrix : Matrix4x4.identity)
                          * Matrix4x4.TRS(cutBone.localPosition, cutBone.localRotation, cut.CutBoneScale);
            for (int k = depth - 1; k >= 0; k--)
            {
                Transform t = _chain[k];
                // Bones further down may be hidden too (a held hand under a shown arm): count them at full size.
                Vector3 scale = !Hidden(t) ? t.localScale : Vector3.one;
                m *= Matrix4x4.TRS(t.localPosition, t.localRotation, scale);
            }
            return new Pose(m.GetColumn(3), bone.rotation);
        }

        private readonly Transform[] _chain = new Transform[16];

        /// <summary>Adds the renderers of <paramref name="bone"/>'s detached piece and its riders to <paramref name="into"/>.</summary>
        public void GetPieceRenderers(string bone, List<Renderer> into)
        {
            int index = _layout != null ? _layout.IndexOf(bone) : -1;
            if (index < 0 || _pieces == null) return;
            Runtime top = _pieces[index];
            if (top.State == PieceState.Attached) return;
            foreach (Runtime p in _pieces)
            {
                if (p == top || p.Tr.parent == top.Tr) into.Add(p.Go.GetComponent<MeshRenderer>());
            }
        }

        /// <summary>
        /// The world bounds of every piece lying off the body (loose, held or on its way back), and their middle (false:
        /// none is off). Where a heap is, for what burns it.
        /// </summary>
        public bool LooseBounds(out Bounds bounds)
        {
            bounds = default;
            bool any = false;
            if (_pieces == null) return false;
            foreach (Runtime p in _pieces)
            {
                if (p.State == PieceState.Attached || p.Go == null || !p.Go.activeInHierarchy) continue;
                var shown = p.Go.GetComponent<MeshRenderer>();
                if (shown == null) continue;
                if (!any) bounds = shown.bounds;
                else bounds.Encapsulate(shown.bounds);
                any = true;
            }
            return any;
        }

        /// <summary>The shown mesh of every piece lying off the body, added to <paramref name="into"/>.</summary>
        public void LooseRenderers(List<Renderer> into)
        {
            if (_pieces == null) return;
            foreach (Runtime p in _pieces)
            {
                if (p.State == PieceState.Attached || p.Go == null || !p.Go.activeInHierarchy) continue;
                var shown = p.Go.GetComponent<MeshRenderer>();
                if (shown != null) into.Add(shown);
            }
        }

        /// <summary>The middle of every piece lying off the body (its shown mesh's bounds), added to <paramref name="into"/>.</summary>
        public void LoosePoints(List<Vector3> into)
        {
            if (_pieces == null) return;
            foreach (Runtime p in _pieces)
            {
                if (p.State == PieceState.Attached || p.Go == null || !p.Go.activeInHierarchy) continue;
                var shown = p.Go.GetComponent<MeshRenderer>();
                if (shown != null) into.Add(shown.bounds.center);
            }
        }

        /// <summary>
        /// Every piece off the body is gone (burnt to nothing): hidden where it lies, its physics still. A full restore
        /// (the pool's, a respawn's) shows them again: it parks every piece hidden anyway and a detach shows it.
        /// </summary>
        public void HideLoose()
        {
            if (_pieces == null) return;
            foreach (Runtime p in _pieces)
            {
                if (p.State == PieceState.Attached || p.Go == null) continue;
                if (p.Body != null && !p.Body.isKinematic)
                {
                    p.Body.linearVelocity = Vector3.zero;
                    p.Body.angularVelocity = Vector3.zero;
                    p.Body.isKinematic = true;
                }
                p.Go.SetActive(false);
            }
        }

        /// <summary>The world-space corners' lowest point of <paramref name="bone"/>'s detached piece and its riders (mesh vertices).</summary>
        public float LowestPoint(string bone)
        {
            int index = _layout != null ? _layout.IndexOf(bone) : -1;
            if (index < 0 || _pieces == null) return 0f;
            Runtime top = _pieces[index];
            float lowest = float.MaxValue;
            foreach (Runtime p in _pieces)
            {
                if (p != top && p.Tr.parent != top.Tr) continue;
                p.Mesh.GetVertices(_riderVertices);
                foreach (Vector3 v in _riderVertices) lowest = Mathf.Min(lowest, p.Tr.TransformPoint(v).y);
            }
            return lowest;
        }

        /// <summary>Back to the bind state at once: pieces hidden, bones unscaled, skin visible, physics off, props back in hand.</summary>
        public void RestoreImmediate() => Restore(reattachProps: true);

        private void Restore(bool reattachProps)
        {
            if (_pieces == null) return;
            _propReturnTime = -1f; // a full restore leaves nothing mid-flight
            _scattering = false;
            _propFrom.Clear();
            if (reattachProps) ReattachProps();
            else
            {
                // Pool return: the hierarchy is being deactivated and refuses new children; park the props hidden
                // and put them back on the next frame this is alive.
                foreach (PropState state in _props)
                {
                    if (state.Prop == null) continue;
                    if (state.Body != null && !state.Body.isKinematic) state.Body.isKinematic = true;
                    state.Prop.gameObject.SetActive(false);
                }
                _propsDetachedWhileDisabled = _props.Count > 0;
            }
            foreach (Runtime p in _pieces)
            {
                if (p.Go == null) continue;
                if (p.Body != null)
                {
                    if (!p.Body.isKinematic)
                    {
                        p.Body.linearVelocity = Vector3.zero;
                        p.Body.angularVelocity = Vector3.zero;
                    }
                    p.Body.isKinematic = true;
                    p.Body.interpolation = RigidbodyInterpolation.None;
                }
                p.Go.SetActive(false);
                if (_container != null && p.Tr.parent != _container) p.Tr.SetParent(_container, false);
                p.State = PieceState.Attached;
                p.Pushes = 0;
            }
            RestoreBoneScales();
            if (_renderer != null) _renderer.enabled = true;
            if (_cloth != null) _cloth.enabled = false;
            HoldMantle(true);
            _busy = 0;
            _velocityValid = false;
            _wantCollapse = _wantReassemble = false;
            EndFall(); // (every piece's damping back to the as-built 2.5, no held heap)
            _fallAway = Vector3.zero;
            _severs.Clear();
            _wantRelease = 0;
            _wantHoldBone = null;
            _wantHolder = null;
        }

        // ------------------------------------------------------------------------------------------ lifecycle

        private void Awake()
        {
            if (!Application.isPlaying || !EnsureBuilt()) return;
            // The main character's cape is cloth (CapeCloth); shown while worn, whether he stands whole or lies in pieces.
            if (_source != null && _source.name.Contains("MainCharacter"))
                _cape = CapeCloth.Attach(_renderer, () => _renderer.enabled || IsCollapsed || _busy > 0);
            if (!_wearCloth || _cape != null) ApplyCloth(); // set off in the scene (a level he comes to without it)
        }

        private void OnDisable()
        {
            // Pool return / scene exit: nothing may be parented under this (de)activating object now.
            Restore(reattachProps: false);
        }

        private void OnDestroy()
        {
            if (_container != null) Destroy(_container.gameObject);
            if (_pieces != null)
            {
                foreach (Runtime p in _pieces)
                {
                    if (p.Mesh != null) Destroy(p.Mesh);
                }
            }
            if (_baked != null) Destroy(_baked);
            if (_bare != null) Destroy(_bare);
            if (_mantled != null) Destroy(_mantled);
            if (_clothMesh != null) Destroy(_clothMesh);
            if (_physicsMaterial != null) Destroy(_physicsMaterial);
        }

        private void LateUpdate()
        {
            if (_pieces == null) return;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            WatchFall("by LateUpdate (a physics step, interpolation or Update since)");
#endif
            KeepOnBodies();
            float dt = Time.deltaTime;

            // Bone velocities, so a collapse inherits the body's motion.
            if (dt > 1e-5f)
            {
                foreach (Runtime p in _pieces)
                {
                    Vector3 position = p.Bone.position;
                    p.BoneVelocity = _velocityValid ? (position - p.PreviousBonePosition) / dt : Vector3.zero;
                    p.PreviousBonePosition = position;
                }
                _velocityValid = true;
            }

            RunRequests();
            ReturnProps(dt);
            if (_busy == 0) return;
            bool returning = false;
            float floor = transform.position.y - _fallLimit;
            foreach (Runtime p in _pieces)
            {
                if (p.State == PieceState.Returning)
                {
                    returning = true;
                    p.ReturnTime += dt;
                    if (p.ReturnTime <= 0f) continue;
                    float u = Mathf.Clamp01(p.ReturnTime / p.ReturnDuration);
                    float e = u * u * (3f - 2f * u);
                    Pose target = ShownPose(p.Bone);
                    Vector3 along = Vector3.Lerp(p.FromPosition, target.position, e) + Vector3.up * (p.ReturnLift * Mathf.Sin(Mathf.PI * e));
                    Vector3 swing = p.ReturnSpread * Mathf.Sin(Mathf.PI * e);
                    // The scatter's swing stops short of a wall or the ground: dodging against a wall, the pieces flew out through it, 0.6 m
                    // (Suite_PlayBrinkTest; the user, 2026-11-10: "testleri iyice yap").
                    float out_ = swing.magnitude;
                    if (out_ > 0.01f && Physics.Raycast(along, swing / out_, out RaycastHit wall, out_ + SwingClear, WorldMask, QueryTriggerInteraction.Ignore))
                        swing *= Mathf.Max(0f, wall.distance - SwingClear) / out_;
                    p.Tr.SetPositionAndRotation(along + swing, Quaternion.Slerp(p.FromRotation, target.rotation, e));
                    if (p.BlendRiders) BlendRidersHome(p, e);
                }
                else if (p.State == PieceState.Loose && !p.Body.isKinematic && p.Tr.position.y >= floor)
                {
                    TipIfStanding(p);
                }
                else if (p.State == PieceState.Loose && !p.Body.isKinematic && p.Tr.position.y < floor)
                {
                    p.Body.isKinematic = true;
                    p.Body.interpolation = RigidbodyInterpolation.None;
                    if (!_reported)
                    {
                        _reported = true;
                        Debug.LogWarning($"[BonePieces] Piece '{p.Data.Bone}' of {name} fell {_fallLimit} m below the character " +
                                         $"(at {p.Tr.position}); frozen. Missing ground collider under the pile?", p.Go);
                    }
                }
            }
            for (int i = 0; i < _props.Count; i++)
            {
                PropState prop = _props[i];
                if (prop.Pushes < MaxPushes)
                {
                    if (!TipIfStanding(prop)) continue;
                }
                else if (prop.Pushes == MaxPushes && prop.Body != null && !prop.Body.isKinematic && prop.Collider != null
                         && prop.Collider.enabled && !Moving(prop.Body) && IsStanding(prop.Collider, 0.45f))
                {
                    LetThrough(prop.Collider, prop.Body);
                }
                else continue;
                prop.Pushes++;
                _props[i] = prop;
            }
            UpdateFall(dt);
            if (returning) FinishReturns();
            if (!_renderer.enabled) FollowPieces();
        }

        /// <summary>
        /// While the body lies in pieces its bones take the pieces' poses (the piece frame is the bone frame), so
        /// anything still skinned to them (the cloth renderer, spring-bone anchors, body colliders) goes along.
        /// Pieces on their way back are left alone: they fly to their animated bones.
        /// </summary>
        private void FollowPieces()
        {
            foreach (int i in _rootFirst)
            {
                Runtime p = _pieces[i];
                if (p.State == PieceState.Loose || p.State == PieceState.Held) p.Bone.SetPositionAndRotation(p.Tr.position, p.Tr.rotation);
            }
        }

        // ------------------------------------------------------------------------------------------ internals

        private bool HasSoftVertices()
        {
            foreach (BonePieceLayout.Piece data in _layout.Pieces)
            {
                if (data.HardVertexCount < data.Vertices.Length) return true;
            }
            return false;
        }

        /// <summary>
        /// A skinned renderer with only the soft (cloth) vertices, on the same bones. Hidden until the collapse,
        /// when the main skin goes off. Blend shapes (the body shape) are applied once at their current weights.
        /// </summary>
        private void BuildCloth(Mesh source, List<Vector3> sourceVertices, List<Vector2>[] uvs, Material[] materials)
        {
            var soft = new List<int>();
            foreach (BonePieceLayout.Piece data in _layout.Pieces)
            {
                for (int k = data.HardVertexCount; k < data.Vertices.Length; k++) soft.Add(data.Vertices[k]);
            }
            var local = new Dictionary<int, int>(soft.Count);
            for (int i = 0; i < soft.Count; i++) local[soft[i]] = i;
            var triangles = new List<int>();
            foreach (BonePieceLayout.Piece data in _layout.Pieces)
            {
                for (int t = 0; t < data.Triangles.Length; t += 3)
                {
                    int a = data.Triangles[t], b = data.Triangles[t + 1], c = data.Triangles[t + 2];
                    if (a < data.HardVertexCount || b < data.HardVertexCount || c < data.HardVertexCount) continue;
                    triangles.Add(local[data.Vertices[a]]);
                    triangles.Add(local[data.Vertices[b]]);
                    triangles.Add(local[data.Vertices[c]]);
                }
            }

            int vertexCount = source.vertexCount;
            var normals = new List<Vector3>(vertexCount);
            source.GetNormals(normals);
            var tangents = new List<Vector4>(vertexCount);
            source.GetTangents(tangents);
            var positions = new Vector3[soft.Count];
            var softNormals = new Vector3[soft.Count];
            for (int i = 0; i < soft.Count; i++)
            {
                positions[i] = sourceVertices[soft[i]];
                softNormals[i] = normals[soft[i]];
            }
            var deltaVertices = new Vector3[vertexCount];
            var deltaNormals = new Vector3[vertexCount];
            var deltaTangents = new Vector3[vertexCount];
            for (int shape = 0; shape < source.blendShapeCount; shape++)
            {
                float weight = _renderer.GetBlendShapeWeight(shape);
                if (Mathf.Abs(weight) < 1e-4f) continue;
                int frame = source.GetBlendShapeFrameCount(shape) - 1;
                float scale = weight / Mathf.Max(1e-4f, source.GetBlendShapeFrameWeight(shape, frame));
                source.GetBlendShapeFrameVertices(shape, frame, deltaVertices, deltaNormals, deltaTangents);
                for (int i = 0; i < soft.Count; i++)
                {
                    positions[i] += deltaVertices[soft[i]] * scale;
                    softNormals[i] += deltaNormals[soft[i]] * scale;
                }
            }
            for (int i = 0; i < softNormals.Length; i++) softNormals[i] = softNormals[i].normalized;

            _clothMesh = new Mesh { name = $"{name}_Cloth" };
            _clothMesh.SetVertices(positions);
            _clothMesh.SetNormals(softNormals);
            if (tangents.Count == vertexCount)
            {
                var softTangents = new Vector4[soft.Count];
                for (int i = 0; i < soft.Count; i++) softTangents[i] = tangents[soft[i]];
                _clothMesh.SetTangents(softTangents);
            }
            var softUvs = new List<Vector2>(soft.Count);
            for (int c = 0; c < uvs.Length; c++)
            {
                if (uvs[c] == null) continue;
                softUvs.Clear();
                foreach (int v in soft) softUvs.Add(uvs[c][v]);
                _clothMesh.SetUVs(c, softUvs);
            }
            _clothMesh.SetTriangles(triangles, 0, true);

            NativeArray<byte> bonesPerVertex = source.GetBonesPerVertex();
            NativeArray<BoneWeight1> weights = source.GetAllBoneWeights();
            var start = new int[vertexCount];
            for (int v = 0, cursor = 0; v < vertexCount; v++)
            {
                start[v] = cursor;
                cursor += bonesPerVertex[v];
            }
            int total = 0;
            foreach (int v in soft) total += bonesPerVertex[v];
            var softCounts = new NativeArray<byte>(soft.Count, Allocator.Temp);
            var softWeights = new NativeArray<BoneWeight1>(total, Allocator.Temp);
            try
            {
                int write = 0;
                for (int i = 0; i < soft.Count; i++)
                {
                    int v = soft[i];
                    softCounts[i] = bonesPerVertex[v];
                    for (int k = 0; k < bonesPerVertex[v]; k++) softWeights[write++] = weights[start[v] + k];
                }
                _clothMesh.SetBoneWeights(softCounts, softWeights);
            }
            finally
            {
                softCounts.Dispose();
                softWeights.Dispose();
            }
            _clothMesh.bindposes = source.bindposes;
            _clothMesh.bounds = source.bounds;

            var go = new GameObject("Cloth (bone pieces)");
            Transform skin = _renderer.transform;
            go.transform.SetParent(skin.parent, false);
            go.transform.SetLocalPositionAndRotation(skin.localPosition, skin.localRotation);
            go.transform.localScale = skin.localScale;
            _cloth = go.AddComponent<SkinnedMeshRenderer>();
            _cloth.sharedMesh = _clothMesh;
            _cloth.bones = _renderer.bones;
            _cloth.rootBone = _renderer.rootBone;
            _cloth.sharedMaterials = materials.Length > 0 ? new[] { materials[0] } : materials;
            _cloth.localBounds = _renderer.localBounds;
            _cloth.shadowCastingMode = _renderer.shadowCastingMode;
            _cloth.receiveShadows = _renderer.receiveShadows;
            _cloth.enabled = false;
        }

        private bool CanAct()
        {
            if (!Application.isPlaying) return false;
            return EnsureBuilt();
        }

        private bool EnsureBuilt()
        {
            if (_pieces != null) return true;
            if (_renderer == null || _layout == null || _layout.Pieces.Length == 0)
            {
                Debug.LogWarning($"[BonePieces] {name} has no renderer or layout.", this);
                return false;
            }
            Mesh source = _renderer.sharedMesh;
            if (source != null && (source == _bare || source == _mantled)) source = _source;
            if (source == null || !source.isReadable || source != _layout.SourceMesh)
            {
                Debug.LogWarning($"[BonePieces] {name}: the layout was baked from another mesh (or the mesh is not " +
                                 "readable). Rebake it with Tools/Characters/Bake Bone Pieces.", this);
                return false;
            }

            _source = source;
            int vertexCount = source.vertexCount;
            _bakedVertices = new List<Vector3>(vertexCount);
            _bakedNormals = new List<Vector3>(vertexCount);
            _bakedTangents = new List<Vector4>(vertexCount);
            int largest = 0;
            foreach (BonePieceLayout.Piece data in _layout.Pieces) largest = Mathf.Max(largest, data.Vertices.Length);
            _pieceVertices = new List<Vector3>(largest);
            _pieceNormals = new List<Vector3>(largest);
            _pieceTangents = new List<Vector4>(largest);
            _baked = new Mesh { name = $"{name}_Baked" };
            _physicsMaterial = new PhysicsMaterial($"{name}_Bone")
            {
                dynamicFriction = 0.55f,
                staticFriction = 0.7f,
                bounciness = 0.12f,
                frictionCombine = PhysicsMaterialCombine.Average,
                bounceCombine = PhysicsMaterialCombine.Minimum,
            };

            _container = new GameObject($"{name} (bone pieces)").transform;
            _container.gameObject.AddComponent<BonePileLink>().Owner = this;
            var sourceVertices = new List<Vector3>(vertexCount);
            source.GetVertices(sourceVertices);
            var uvs = new List<Vector2>[4];
            for (int c = 0; c < uvs.Length; c++)
            {
                if (!source.HasVertexAttribute(VertexAttribute.TexCoord0 + c)) continue;
                uvs[c] = new List<Vector2>(vertexCount);
                source.GetUVs(c, uvs[c]);
            }
            var pieceUvs = new List<Vector2>(largest);
            Transform[] bones = _renderer.bones;
            Material[] materials = _renderer.sharedMaterials;
            _boneSet = new HashSet<Transform>(bones);
            bool clothApart = _clothApart && HasSoftVertices();
            var hardTriangles = new List<int>();

            _pieces = new Runtime[_layout.Pieces.Length];
            for (int i = 0; i < _pieces.Length; i++)
            {
                BonePieceLayout.Piece data = _layout.Pieces[i];
                Transform bone = data.BoneIndex >= 0 && data.BoneIndex < bones.Length ? bones[data.BoneIndex] : null;
                if (bone == null || bone.name != data.Bone)
                {
                    Debug.LogWarning($"[BonePieces] {name}: bone '{data.Bone}' is not at index {data.BoneIndex}; rebake the layout.", this);
                    _pieces = null;
                    return false;
                }

                var go = new GameObject($"Piece_{data.Bone}") { layer = gameObject.layer }; // cameras and queries treat it as the character
                go.SetActive(false);
                go.transform.SetParent(_container, false);
                var mesh = new Mesh { name = $"{name}_{data.Bone}" };
                mesh.MarkDynamic();
                // Placeholder positions (bind pose) so the topology can be set once; Detach rewrites them.
                _pieceVertices.Clear();
                foreach (int v in data.Vertices) _pieceVertices.Add(sourceVertices[v]);
                mesh.SetVertices(_pieceVertices);
                for (int c = 0; c < uvs.Length; c++)
                {
                    if (uvs[c] == null) continue;
                    pieceUvs.Clear();
                    foreach (int v in data.Vertices) pieceUvs.Add(uvs[c][v]);
                    mesh.SetUVs(c, pieceUvs);
                }
                if (clothApart && data.HardVertexCount < data.Vertices.Length)
                {
                    // Soft vertices are listed last: keep the triangles that are all bone.
                    hardTriangles.Clear();
                    for (int t = 0; t < data.Triangles.Length; t += 3)
                    {
                        int a = data.Triangles[t], b = data.Triangles[t + 1], c = data.Triangles[t + 2];
                        if (a >= data.HardVertexCount || b >= data.HardVertexCount || c >= data.HardVertexCount) continue;
                        hardTriangles.Add(a);
                        hardTriangles.Add(b);
                        hardTriangles.Add(c);
                    }
                    mesh.SetTriangles(hardTriangles, 0, true);
                }
                else
                {
                    mesh.SetTriangles(data.Triangles, 0, true);
                }

                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var meshRenderer = go.AddComponent<MeshRenderer>();
                meshRenderer.renderingLayerMask |= PieceRenderingLayer;
                meshRenderer.sharedMaterials = materials.Length > 0 ? new[] { materials[0] } : materials;
                meshRenderer.shadowCastingMode = _renderer.shadowCastingMode;
                meshRenderer.receiveShadows = _renderer.receiveShadows;

                var body = go.AddComponent<Rigidbody>();
                body.isKinematic = true;
                body.interpolation = RigidbodyInterpolation.None;
                body.collisionDetectionMode = CollisionDetectionMode.Discrete; // slow, chunky pieces
                body.mass = Mathf.Max(0.05f, data.Mass);
                body.maxDepenetrationVelocity = MaxDepenetrationSpeed;
                // PhysX has no rolling resistance: capsule-shaped bones would roll away for seconds.
                body.linearDamping = 0.2f;
                body.angularDamping = PieceAngularDamping;
                var box = go.AddComponent<BoxCollider>();
                var capsule = go.AddComponent<CapsuleCollider>();
                box.sharedMaterial = _physicsMaterial;
                capsule.sharedMaterial = _physicsMaterial;

                Transform cutBone = data.CutBoneIndex >= 0 && data.CutBoneIndex < bones.Length && bones[data.CutBoneIndex] != null
                    ? bones[data.CutBoneIndex] : bone;
                _pieces[i] = new Runtime
                {
                    Data = data,
                    Bone = bone,
                    BoneScale = bone.localScale,
                    CutBone = cutBone,
                    CutBoneScale = cutBone.localScale,
                    Go = go,
                    Tr = go.transform,
                    Mesh = mesh,
                    Body = body,
                    Box = box,
                    Capsule = capsule,
                    State = PieceState.Attached,
                };
            }

            for (int i = 0; i < _pieces.Length; i++)
            {
                int depth = 0;
                for (int parent = _pieces[i].Data.Parent; parent >= 0; parent = _pieces[parent].Data.Parent) depth++;
                _pieces[i].Depth = depth;
            }
            if (clothApart) BuildCloth(source, sourceVertices, uvs, materials);

            _rootFirst = new int[_pieces.Length];
            for (int i = 0; i < _rootFirst.Length; i++) _rootFirst[i] = i;
            System.Array.Sort(_rootFirst, (a, b) => _pieces[a].Depth.CompareTo(_pieces[b].Depth));
            return true;
        }

        /// <summary>Bakes the current skinned pose (blend shapes included) into the shared buffers.</summary>
        private void Bake()
        {
            _renderer.BakeMesh(_baked, true);
            _baked.GetVertices(_bakedVertices);
            _baked.GetNormals(_bakedNormals);
            _baked.GetTangents(_bakedTangents);
        }

        /// <summary>Turns <paramref name="p"/> into a rigid copy of its part of the baked skin, placed on its bone.</summary>
        private void Detach(Runtime p)
        {
            Vector3 bonePosition = p.Bone.position;
            Quaternion boneRotation = p.Bone.rotation;
            BuildPieceMesh(p);
            p.Tr.SetParent(_container, false);
            p.Tr.SetPositionAndRotation(bonePosition, boneRotation);
            p.Tr.localScale = Vector3.one;
            p.Go.SetActive(true);
            _busy++;
        }

        /// <summary><paramref name="p"/>'s mesh: its part of the baked skin in its bone's frame (and its collider fitted to it).</summary>
        private void BuildPieceMesh(Runtime p)
        {
            // Baked vertices are in the renderer's rotated/translated frame (scale already applied).
            Transform skin = _renderer.transform;
            Quaternion boneRotation = p.Bone.rotation;
            Vector3 bonePosition = p.Bone.position;
            Matrix4x4 toPiece = Matrix4x4.TRS(bonePosition, boneRotation, Vector3.one).inverse
                                * Matrix4x4.TRS(skin.position, skin.rotation, Vector3.one);
            Quaternion normalRotation = Quaternion.Inverse(boneRotation) * skin.rotation;
            bool tangents = _bakedTangents.Count == _bakedVertices.Count;

            _pieceVertices.Clear();
            _pieceNormals.Clear();
            _pieceTangents.Clear();
            foreach (int v in p.Data.Vertices)
            {
                _pieceVertices.Add(toPiece.MultiplyPoint3x4(_bakedVertices[v]));
                _pieceNormals.Add(normalRotation * _bakedNormals[v]);
                if (!tangents) continue;
                Vector4 t = _bakedTangents[v];
                Vector3 r = normalRotation * new Vector3(t.x, t.y, t.z);
                _pieceTangents.Add(new Vector4(r.x, r.y, r.z, t.w));
            }
            p.Mesh.SetVertices(_pieceVertices);
            p.Mesh.SetNormals(_pieceNormals);
            if (tangents) p.Mesh.SetTangents(_pieceTangents);
            p.Mesh.RecalculateBounds();
            FitCollider(p, _pieceVertices);
        }

        private void Loosen(Runtime p, Vector3 velocity, Vector3 spin)
        {
            p.Tr.SetParent(_container, true);
            _stale = Mathf.Max(_stale, GoDynamic(p.Body, p.Tr, velocity, spin));
            p.Body.angularDamping = PieceAngularDamping; // (a fighter's fall lowers it for its tumble afterwards)
            p.State = PieceState.Loose;
        }

        /// <summary>
        /// Lets <paramref name="body"/> go: dynamic, interpolated, with <paramref name="velocity"/> and
        /// <paramref name="spin"/>, starting where its transform is. Returns how far its physics pose was from the
        /// transform before (m). A body never stepped since it was built (kinematic, inactive) still holds the build
        /// pose (the coffin rise, the dev start's teleport) in its physics pose and its interpolation buffer: the
        /// player's first collapse of a session wrote that pose back, about 1 m down and back in one frame, and the
        /// pieces fell out of the world. So: no interpolation while it is placed, the pose written to the body itself
        /// (a teleport), velocities set, then interpolation on.
        /// </summary>
        private static float GoDynamic(Rigidbody body, Transform tr, Vector3 velocity, Vector3 spin)
        {
            float stale = Vector3.Distance(body.position, tr.position);
            body.interpolation = RigidbodyInterpolation.None;
            body.position = tr.position;
            body.rotation = tr.rotation;
            body.isKinematic = false;
            body.linearVelocity = velocity;
            body.angularVelocity = spin;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            return stale;
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        // Watchdog for the first collapse of a session (the player's pieces went out of the world): for 120 checks after a
        // collapse, the first loose piece that jumps over 0.3 m between two checks, or sinks 0.3 m under where the
        // character stood, is dumped once, with what could have moved it.
        private int _watchFrames;
        private Vector3[] _watchAt;
        private Vector3 _watchFrom;
        private float _watchStart;
        private static readonly RaycastHit[] s_watchHits = new RaycastHit[8];

        private void StartFallWatch()
        {
            if (_watchAt == null || _watchAt.Length != _pieces.Length) _watchAt = new Vector3[_pieces.Length];
            for (int i = 0; i < _pieces.Length; i++) _watchAt[i] = _pieces[i].Tr.position;
            _watchFrames = 120;
            _watchStart = Time.time;
            _watchFrom = transform.position;
        }

        private void WatchFall(string when)
        {
            if (_watchFrames <= 0 || _pieces == null) return;
            _watchFrames--;
            for (int i = 0; i < _pieces.Length; i++)
            {
                Runtime p = _pieces[i];
                Vector3 now = p.Tr.position, was = _watchAt[i];
                _watchAt[i] = now;
                if (p.State != PieceState.Loose) continue;
                bool jump = (now - was).magnitude > 0.3f, under = now.y < _watchFrom.y - 0.3f;
                if (!jump && !under) continue;
                Collider c = p.Capsule.enabled ? p.Capsule : p.Box;
                string floor = "none within 3 m";
                int n = Physics.RaycastNonAlloc(was + Vector3.up * 0.5f, Vector3.down, s_watchHits, 3f, ~0, QueryTriggerInteraction.Ignore);
                float best = float.MaxValue;
                for (int h = 0; h < n; h++)
                {
                    Collider hit = s_watchHits[h].collider;
                    if (hit.attachedRigidbody != null || s_watchHits[h].distance >= best) continue;
                    best = s_watchHits[h].distance;
                    floor = $"{hit.name} (layer {LayerMask.LayerToName(hit.gameObject.layer)}) at y {s_watchHits[h].point.y:0.00}, " +
                            $"its layer collides with the piece's {!Physics.GetIgnoreLayerCollision(p.Go.layer, hit.gameObject.layer)}";
                }
                Log.Warn(LogCategory.Pieces, $"BonePieces {name}: piece '{p.Data.Bone}' {(jump ? "jumped" : "sank")} {when}, " +
                    $"{Time.time - _watchStart:0.000} s after collapse {_collapses} (frame {Time.frameCount}, fixed {Time.inFixedTimeStep}): " +
                    $"{was:F3} -> {now:F3} ({(now - was).magnitude:0.000} m); body at {p.Body.position:F3}, velocity {p.Body.linearVelocity:F2}, " +
                    $"kinematic {p.Body.isKinematic}, interpolation {p.Body.interpolation}, detect {p.Body.detectCollisions}, sleeping {p.Body.IsSleeping()}; " +
                    $"collider {c.GetType().Name} enabled {c.enabled} trigger {c.isTrigger} layer {LayerMask.LayerToName(p.Go.layer)} active {p.Go.activeInHierarchy}; " +
                    $"parent {(p.Tr.parent != null ? p.Tr.parent.name : "none")} at {(p.Tr.parent != null ? p.Tr.parent.position : Vector3.zero):F3}; " +
                    $"floor under where it was: {floor}; the character at {transform.position:F3}, {_watchFrom:F3} at the collapse.", p.Go);
                _watchFrames = 0;
                return;
            }
        }
#endif

        /// <summary>
        /// A loose piece or dropped prop is drawn where its body is. The player's first collapse of a session (R6_probe
        /// frame 241, 0.001 s after it, no physics step between): the pelvis piece's body lay at (26.89, 0.92, 4.99) but
        /// interpolation wrote its transform 24.9 m away, from an interpolation buffer never filled (the pieces had never
        /// been simulated); the next step took the transform's pose and every piece fell out of the world. Writing the body's
        /// pose before it goes dynamic does not reset that buffer. Interpolation never moves a piece this far from its body
        /// (a falling piece covers 0.2 m in a step), so a transform past <see cref="StrayPiece"/> is put back on its body
        /// before the frame is drawn and before the next step reads it.
        /// </summary>
        private void KeepOnBodies()
        {
            if (_busy == 0 && _props.Count == 0) return;
            foreach (Runtime p in _pieces)
            {
                if (p.State != PieceState.Loose || p.Body.isKinematic) continue;
                if ((p.Tr.position - p.Body.position).sqrMagnitude > StrayPiece * StrayPiece) p.Tr.SetPositionAndRotation(p.Body.position, p.Body.rotation);
            }
            for (int i = 0; i < _props.Count; i++)
            {
                PropState prop = _props[i];
                if (prop.Body == null || prop.Prop == null || prop.Body.isKinematic) continue;
                if ((prop.Prop.position - prop.Body.position).sqrMagnitude > StrayPiece * StrayPiece)
                    prop.Prop.SetPositionAndRotation(prop.Body.position, prop.Body.rotation);
            }
        }

        private const float StrayPiece = 0.25f;

        private float _stale; // this collapse: the farthest a body's physics pose was from its transform as it went dynamic
        private int _collapses;

        private void RunRequests()
        {
            if (_propsDetachedWhileDisabled) ReattachProps();
            for (int i = 0; i < _severs.Count; i++) DoSever(_severs[i]);
            _severs.Clear();
            if (_wantHoldBone != null)
            {
                string bone = _wantHoldBone;
                Transform holder = _wantHolder;
                _wantHoldBone = null;
                _wantHolder = null;
                if (holder != null) DoHold(bone, holder);
            }
            if (_wantRelease != 0)
            {
                bool physics = _wantRelease == 2;
                _wantRelease = 0;
                ReleaseHeld(physics);
            }
            if (_wantCollapse)
            {
                _wantCollapse = false;
                DoCollapse();
            }
            if (_wantScatter)
            {
                _wantScatter = false;
                if (CanScatter) DoScatter();
            }
            if (_wantReassemble)
            {
                _wantReassemble = false;
                DoReassemble();
            }
        }

        /// <summary>
        /// A piece that stands tall on a narrow footing (a pelvis that carries the whole lower spine, upright like a
        /// post, or bent over like a question mark) gets pushed over, the way the body was falling. Bones would not
        /// balance there; the piece's box does. Judged by the piece's height in the world, whatever its box's axes.
        /// </summary>
        /// <param name="falling">
        /// At the collapse itself: the body is still upright, so such a piece is sent over at once instead of
        /// standing there until it settles. Limbs (capsules) are left to fall with the body.
        /// </param>
        private void TipIfStanding(Runtime p, bool falling = false)
        {
            if (!falling && p.Pushes >= MaxPushes) return;
            bool pushed = false;
            if (p.Box.enabled)
            {
                // At the collapse only the tall trunk pieces; at rest any limb on end.
                pushed = Topple(p.Body, p.Box, falling ? 0.6f : 0.3f, falling);
            }
            else if (p.Capsule.enabled && !falling) // a limb falls with the body; one left standing goes over
            {
                if (Moving(p.Body)) return;
                // Steeper than ~37 degrees off the ground: a forearm leaning up on its own hand balanced there.
                Vector3 axis = AxisOf(p.Tr, p.Capsule.direction);
                if (p.Capsule.height >= 0.3f && Mathf.Abs(axis.y) >= 0.6f)
                {
                    PushOver(p.Body);
                    pushed = true;
                }
            }
            if (pushed && !falling) p.Pushes++;
        }

        private const int MaxPushes = 4;

        /// <summary>A dropped weapon or shield that came to rest standing on its end or edge goes over too.</summary>
        private bool TipIfStanding(PropState prop)
        {
            if (prop.Body == null || prop.Body.isKinematic || prop.Collider == null || !prop.Collider.enabled) return false;
            return Topple(prop.Body, prop.Collider, 0.45f, falling: false);
        }

        /// <summary>
        /// Goes over if the box stands tall on a narrow footing: its height in the world (whatever way it is turned,
        /// bent or straight) at least 1.4 times the narrower side of the face it stands on.
        /// </summary>
        private bool Topple(Rigidbody body, BoxCollider box, float minHeight, bool falling)
        {
            if (!falling && Moving(body)) return false;
            if (!IsStanding(box, minHeight)) return false;
            PushOver(body);
            return true;
        }

        /// <summary>
        /// Whether the box stands tall on a narrow footing: its height in the world (whatever way it is turned,
        /// bent or straight) at least <paramref name="minHeight"/> and 1.4 times the narrower side of the face it
        /// stands on.
        /// </summary>
        private static bool IsStanding(BoxCollider box, float minHeight)
        {
            Transform t = box.transform;
            Vector3 size = Vector3.Scale(box.size, t.lossyScale);
            int up = 0;
            float upright = -1f, height = 0f;
            for (int i = 0; i < 3; i++)
            {
                float d = Mathf.Abs(AxisOf(t, i).y);
                height += d * size[i];
                if (d <= upright) continue;
                upright = d;
                up = i;
            }
            float footing = Mathf.Min(size[(up + 1) % 3], size[(up + 2) % 3]);
            return height >= minHeight && height >= 1.4f * footing;
        }

        /// <summary>
        /// A prop still standing after <see cref="MaxPushes"/> pushes is held up by the bones round it (a great
        /// sword planted upright in its owner's pile). It stops colliding with what it touches and goes over
        /// through them, to lie on the ground among the bones. The ignore pairs drop when the collider is turned
        /// off or destroyed on restore.
        /// </summary>
        private void LetThrough(BoxCollider box, Rigidbody body)
        {
            Transform t = box.transform;
            Vector3 half = Vector3.Scale(box.size, t.lossyScale) * 0.55f;
            half = new Vector3(Mathf.Abs(half.x), Mathf.Abs(half.y), Mathf.Abs(half.z));
            int count = Physics.OverlapBoxNonAlloc(t.TransformPoint(box.center), half, _overlaps, t.rotation, ~0, QueryTriggerInteraction.Ignore);
            for (int k = 0; k < count; k++)
            {
                Collider other = _overlaps[k];
                if (other == box || other.attachedRigidbody == null || other.attachedRigidbody == body) continue;
                Physics.IgnoreCollision(box, other);
            }
            body.WakeUp();
            PushOver(body);
        }

        private readonly Collider[] _overlaps = new Collider[32];

        /// <summary>Spins <paramref name="body"/> about the horizontal axis across the fall: its top goes the way of the fall.</summary>
        private void PushOver(Rigidbody body)
        {
            // A fighter's fall pushes its pieces the way the body went; otherwise the slump's way, else any.
            Vector3 fall = _fallAway.sqrMagnitude > 0f ? _fallAway : transform.TransformDirection(_slump);
            fall.y = 0f;
            if (fall.sqrMagnitude < 1e-4f) fall = Vector3.ProjectOnPlane(Random.onUnitSphere, Vector3.up);
            body.AddTorque(Vector3.Cross(Vector3.up, fall.normalized) * 3f, ForceMode.VelocityChange);
        }

        private static bool Moving(Rigidbody body) =>
            body.linearVelocity.sqrMagnitude > 0.04f || body.angularVelocity.sqrMagnitude > 0.25f;

        private static Vector3 AxisOf(Transform t, int index) => index == 0 ? t.right : index == 1 ? t.up : t.forward;

        private void ReleaseHeld(bool physics)
        {
            foreach (Runtime p in _pieces)
            {
                if (p.State != PieceState.Held) continue;
                bool ridesOnPiece = IsPiece(p.Tr.parent);
                if (ridesOnPiece)
                {
                    p.State = PieceState.Loose; // stays parented; moves with the top piece's body
                    continue;
                }
                if (physics) Loosen(p, Vector3.zero, Vector3.zero);
                else
                {
                    p.Tr.SetParent(_container, true);
                    p.State = PieceState.Loose;
                }
            }
        }

        /// <summary>
        /// Pieces cut from one body start out interlocked (pelvis around the femur heads, hands resting on the
        /// thighs, the ribcage around the arms). PhysX would shove every such pair apart at once and fling bones
        /// across the scene, so pairs that overlap at the moment of the collapse simply never collide.
        /// Ignore pairs are dropped when a collider is deactivated, so this runs on every collapse.
        /// </summary>
        private void IgnoreStartingOverlaps()
        {
            Physics.SyncTransforms();
            for (int i = 0; i < _pieces.Length; i++)
            {
                Runtime a = _pieces[i];
                if (a.State != PieceState.Loose) continue;
                Collider ca = a.Capsule.enabled ? a.Capsule : a.Box;
                for (int j = i + 1; j < _pieces.Length; j++)
                {
                    Runtime b = _pieces[j];
                    if (b.State != PieceState.Loose) continue;
                    Collider cb = b.Capsule.enabled ? b.Capsule : b.Box;
                    if (Physics.ComputePenetration(ca, a.Tr.position, a.Tr.rotation, cb, b.Tr.position, b.Tr.rotation, out _, out _))
                    {
                        Physics.IgnoreCollision(ca, cb);
                    }
                }
            }
        }

        /// <summary>
        /// Box for blocky pieces (ribcage, pelvis), capsule for long ones (femur, forearm). Only bone vertices
        /// count (they come first); cloth hangs off the piece without holding it up.
        /// </summary>
        private void FitColliderWithRiders(Runtime top)
        {
            _pieceVertices.Clear();
            top.Mesh.GetVertices(_riderVertices);
            for (int i = 0; i < top.Data.HardVertexCount && i < _riderVertices.Count; i++) _pieceVertices.Add(_riderVertices[i]);
            foreach (Runtime p in _pieces)
            {
                if (p == top || p.Tr.parent != top.Tr) continue;
                p.Mesh.GetVertices(_riderVertices);
                for (int i = 0; i < p.Data.HardVertexCount && i < _riderVertices.Count; i++)
                {
                    _pieceVertices.Add(top.Tr.InverseTransformPoint(p.Tr.TransformPoint(_riderVertices[i])));
                }
            }
            if (_pieceVertices.Count > 0) FitCollider(top, _pieceVertices, _pieceVertices.Count);
        }

        private readonly List<Vector3> _riderVertices = new List<Vector3>();

        private static void FitCollider(Runtime p, List<Vector3> vertices, int hardCount = -1)
        {
            int count = hardCount > 0 ? Mathf.Min(hardCount, vertices.Count) : Mathf.Clamp(p.Data.HardVertexCount, 1, vertices.Count);
            var b = new Bounds(vertices[0], Vector3.zero);
            for (int i = 1; i < count; i++) b.Encapsulate(vertices[i]);
            Vector3 s = b.size;
            int longest = s.x >= s.y ? (s.x >= s.z ? 0 : 2) : (s.y >= s.z ? 1 : 2);
            float a = s[(longest + 1) % 3], c = s[(longest + 2) % 3];
            bool capsule = s[longest] > 1.6f * Mathf.Max(a, c);
            p.Capsule.enabled = capsule;
            p.Box.enabled = !capsule;
            if (capsule)
            {
                p.Capsule.direction = longest;
                p.Capsule.center = b.center;
                p.Capsule.radius = Mathf.Max(0.008f, 0.4f * Mathf.Max(a, c));
                p.Capsule.height = Mathf.Max(p.Capsule.radius * 2f, s[longest]);
            }
            else
            {
                p.Box.center = b.center;
                p.Box.size = Vector3.Max(s * 0.85f, new Vector3(0.01f, 0.01f, 0.01f));
            }
        }

        private void FinishReturns()
        {
            bool skinHidden = !_renderer.enabled;
            bool allBack = true;
            foreach (Runtime p in _pieces)
            {
                if (p.State == PieceState.Returning && p.ReturnTime < p.ReturnDuration) allBack = false;
                else if ((p.State == PieceState.Loose || p.State == PieceState.Held) && !RidesHome(p) && !(_scattering && p.AwayAtScatter)) allBack = false;
            }

            if (skinHidden && !allBack) return; // after a collapse the skin comes back in one go

            foreach (Runtime p in _pieces)
            {
                if (p.State != PieceState.Returning || p.ReturnTime < p.ReturnDuration) continue;
                Reattaching?.Invoke(p.Bone.name);
                Attach(p);
                // Pieces that rode along on this one come back with it.
                foreach (Runtime child in _pieces)
                {
                    if (child.State != PieceState.Attached && child.Tr.parent == p.Tr) Attach(child);
                }
                p.CutBone.localScale = p.CutBoneScale;
                p.Bone.localScale = p.BoneScale;
            }
            if (allBack && _propReturnTime >= 0f)
            {
                ReattachProps();
                _propReturnTime = -1f;
            }
            if (allBack) _scattering = false;
            if (skinHidden && allBack)
            {
                _renderer.enabled = true;
                if (_cloth != null) _cloth.enabled = false;
                HoldMantle(true);
                // Whole again: the eyes pop as the last piece snaps home (exaggeration, 2026-11-10).
                EyeGaze eyes = GetComponent<EyeGaze>();
                if (eyes != null) eyes.Pop(0.35f);
            }
        }

        /// <summary>The pieces riding on <paramref name="top"/> ease from where they rode onto their own bones.</summary>
        private void BlendRidersHome(Runtime top, float e)
        {
            foreach (Runtime p in _pieces)
            {
                if (p == top || p.Tr.parent != top.Tr) continue;
                Pose home = ShownPose(p.Bone);
                Vector3 from = top.Tr.TransformPoint(p.FromPosition);
                Quaternion fromRotation = top.Tr.rotation * p.FromRotation;
                p.Tr.SetPositionAndRotation(Vector3.Lerp(from, home.position, e), Quaternion.Slerp(fromRotation, home.rotation, e));
            }
        }

        private void Attach(Runtime p)
        {
            p.Go.SetActive(false);
            p.Tr.SetParent(_container, false);
            p.State = PieceState.Attached;
            p.Pushes = 0;
            p.Upright = -1;
            p.StandFor = 0f;
            p.Retopples = 0;
            p.SlideUntil = 0f;
            _busy = Mathf.Max(0, _busy - 1);
        }

        /// <summary>Whether <paramref name="bone"/> is (or is under) the cut of a piece that is off him.</summary>
        private bool IsAwayCut(Transform bone)
        {
            foreach (Runtime q in _pieces)
            {
                if (q.State == PieceState.Attached || q.CutBone == null || !Hidden(q.CutBone)) continue;
                if (bone == q.CutBone || bone.IsChildOf(q.CutBone)) return true;
            }
            return false;
        }

        private void RestoreBoneScales()
        {
            if (_pieces == null) return;
            foreach (Runtime p in _pieces)
            {
                if (p.CutBone != null) p.CutBone.localScale = p.CutBoneScale;
                if (p.Bone != null) p.Bone.localScale = p.BoneScale;
            }
        }

        /// <summary>
        /// A piece riding on another (the jaw on a skull that was held) that comes home with it: it is not a piece left behind.
        /// Without this a skull held through a whole collapse never let the skin back (the jaw stayed Loose on it, Ad_Talk_r3).
        /// </summary>
        private bool RidesHome(Runtime p)
        {
            Transform parent = p.Tr.parent;
            if (parent == null || parent == _container) return false;
            foreach (Runtime q in _pieces)
            {
                if (q.Tr == parent) return q.State == PieceState.Returning;
            }
            return false;
        }

        private bool IsPiece(Transform t)
        {
            if (t == null) return false;
            foreach (Runtime p in _pieces)
            {
                if (p.Tr == t) return true;
            }
            return false;
        }

        private bool IsBelow(int piece, int ancestor)
        {
            for (int parent = _pieces[piece].Data.Parent; parent >= 0; parent = _pieces[parent].Data.Parent)
            {
                if (parent == ancestor) return true;
            }
            return false;
        }
    }
}
