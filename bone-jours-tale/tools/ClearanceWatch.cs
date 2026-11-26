using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BoneJoursTale.Characters;
using BoneJoursTale.Combat;
using BoneJoursTale.Enemies;
using RootMotion.FinalIK;
using UnityEngine;

namespace BoneJoursTale.Player.Dev
{
    /// <summary>
    /// Development watchdog for the rule that nothing passes through anything in action moments, and for arms that
    /// move as arms can. Every frame, on the pose that is drawn, it measures: how far below the drawn top of whatever
    /// is under them (a coffin lid, the floor, a prop) the carried pieces, the hands, feet and head and the sword's
    /// blade go ("env"; walls are not covered: a ray cast from inside a wall finds nothing); how far his arms and the
    /// pieces he carries go into his own body, solid volumes fitted to his bones, the skull on its piece while it is
    /// off ("self"); the elbow and the wrist against a hinge taken from the animation at rest ("elbow", or "clip
    /// elbow", a note, while only the animation moves the arm); how far each hand reaches and whether it gets there
    /// ("reach", "hand"); which way the carried sword points; and whether the bone positions Final IK writes creep off
    /// their rest offsets ("bone drift"). Each kind keeps its worst frame, described in full, and its episodes in video
    /// time (<see cref="RecordingClock"/>); <see cref="Report"/> lists them with a timeline of the failures, and a CSV
    /// (invariant numbers) takes every frame. The watch's own failures (a volume it could not fit, a hook that threw)
    /// are failures too ("watch: ..."): a blind watch never reads clean. Other characters are not the world: their
    /// capsules, hurt volumes and loose bones are left out of "env"; the blade and the hands are measured against
    /// their hurt volumes instead ("contact ...", notes: a blade biting an enemy is what a hit looks like).
    /// </summary>
    [DefaultExecutionOrder(32600)] // after the IK, the pieces and the springs: the pose that is drawn
    public sealed class ClearanceWatch : MonoBehaviour
    {
        private static readonly string[] Bones = { PlayerBody.LeftArmBone, PlayerBody.LeftLegBone, PlayerBody.HeadBone, PlayerBody.RightArmBone };
        private static readonly HumanBodyBones[] Points =
        {
            HumanBodyBones.RightHand, HumanBodyBones.LeftHand, HumanBodyBones.RightFoot, HumanBodyBones.LeftFoot, HumanBodyBones.Head,
        };
        private const float Tolerance = 0.01f; // the project's 1 cm rule, for the world and for his own body
        private const float PieceTolerance = 0.03f; // a held bone resting against him is contact; deeper is a pass-through
        private const float SoleBelowAnkle = 0.055f; // measured standing: ankle bone 5.7 cm over the drawn floor
        private const float SkullAboveJoint = 0.09f, SkullRadius = 0.085f;
        private static readonly HumanBodyBones[] HandPoints =
        {
            HumanBodyBones.LeftHand, HumanBodyBones.LeftMiddleDistal, HumanBodyBones.LeftIndexDistal, HumanBodyBones.LeftThumbDistal,
            HumanBodyBones.RightHand, HumanBodyBones.RightMiddleDistal, HumanBodyBones.RightIndexDistal, HumanBodyBones.RightThumbDistal,
        };

        // His own body. A volume keeps the fitted outline as it is: the 1 cm rule is the only allowance.
        private const float Inset = 1f;
        private const int Sectors = 16;               // a slab's outline: its drawn radius every 22.5 degrees round its centre
        private const float SectorPercentile = 0.97f; // the outer surface in a sector, a stray vertex dropped
        private const float GuardRadius = 0.09f;  // a point this near its own shoulder joint touches the girdle it hangs from
        private const float SocketGuard = 0.12f;  // a piece being fitted touches him at its socket
        private const float WristRadius = 0.02f;
        private const float GapLimit = 0.03f;     // spine between the ribcage and the pelvis that is in no volume
        // Dense along the bones, so a limb cannot slip a thin part (the neck, a thigh, the jaw's edge) between two
        // probes. The upper arm (0.28 m) starts past the shoulder guard.
        private static readonly float[] UpperArmAt = { 0.35f, 0.5f, 0.65f, 0.8f };
        private const int ForearmSteps = 8;
        private static readonly Vector3 DefaultPole = new Vector3(0.4f, -0.25f, -0.15f); // the right elbow's side (ArmReachIK's)

        // Bones Final IK writes positions to (FixToNode, SetToIKPosition); the hips are the Animator's.
        private static readonly HumanBodyBones[] PositionBones =
        {
            HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.LeftShoulder, HumanBodyBones.RightShoulder,
            HumanBodyBones.LeftUpperArm, HumanBodyBones.RightUpperArm, HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg,
        };
        private const float DriftLimit = 0.002f;
        // The head against the hips, in the body's frame: a nod or a lunge stays under 1.5 m/s; only a pose that snaps
        // goes past this (a look-at folding him in two, a solver flipping), and it is back the next frame.
        private const float PopSpeed = 3f;
        private const string PopKey = "head popped";
        // The skull's top this near an edge of the picture (viewport) is cut by it: the project's rule is the head in
        // every action frame (a shot framed for him bent over the lid cut his crown off when he stood and hopped).
        private const float FrameEdge = 0.985f;
        private const string FrameKey = "head at the frame's edge";
        private const float SettleTime = 0.5f; // every reach off this long: what is left over is a build-up

        // Elbow and wrist rules, thresholds from the human range of motion.
        private static readonly string[] ElbowRules =
        {
            "over the shoulder", "points up", "away from its natural side", "bent backwards", "off its hinge", "over-closed",
            "forearm twisted", "wrist twisted", "wrist bent", "upper arm thrown back", "across the body", "raised",
        };
        private const int OverShoulder = 0, PointsUp = 1, AwayFromSide = 2, BentBackwards = 3, OffHinge = 4, OverClosed = 5,
            ForearmTwisted = 6, WristTwisted = 7, WristBent = 8, ThrownBack = 9, AcrossBody = 10, Raised = 11;

        private const string SwordKey = "sword held backwards", SwordReachingKey = "sword held backwards (hand reaching)",
            SwordReverseKey = "sword held backwards (reverse grip)";
        private const float SwordAhead = 0.2f; // blade . his flat forward: about 78 degrees off it at most
        // The reverse grip outlives the reach that draws the sword: the arm-down's ease takes the reach under 0.02 about
        // 0.06 s before its end, where the flourish that turns the blade round is asked for (one frame at 30 fps, three
        // at 60). Still reversed this long after the reach (no flourish came, or the grip was left on): a failure.
        private const float ReverseGripGrace = 0.15f;
        private static readonly string[] StateNames =
        {
            PlayerBody.StandState, PlayerBody.SitState, PlayerBody.MoveState, PlayerBody.SwordFlourishState, PlayerBody.SwordStabState,
            PlayerBody.SwordHeavyAState, PlayerBody.SwordHeavyBState,
            // The fight's (names only, for the reports: the rules above do not look at them).
            PlayerCombat.LightA, PlayerCombat.LightB, PlayerCombat.LightC, PlayerCombat.LightAReturn, PlayerCombat.LightBReturn,
            PlayerCombat.LightCReturn, PlayerCombat.HeavyReturn, PlayerCombat.LockedMove, PlayerCombat.BlockEnter, PlayerCombat.BlockLoop,
            PlayerCombat.BlockExit, PlayerCombat.BlockBreak,
            // (a hash in the CSV, '-1861437108', was HurtL: QA_Limb's leg cut)
            PlayerCombat.HurtPrefix + "F", PlayerCombat.HurtPrefix + "B", PlayerCombat.HurtPrefix + "L", PlayerCombat.HurtPrefix + "R",
            PlayerCombat.StaggerPrefix + "F", PlayerCombat.StaggerPrefix + "B", PlayerCombat.StaggerPrefix + "L", PlayerCombat.StaggerPrefix + "R",
            PlayerCombat.DodgePrefix + "F", PlayerCombat.DodgePrefix + "B", PlayerCombat.DodgePrefix + "L", PlayerCombat.DodgePrefix + "R",
        };
        private static readonly int[] StateHashes = Hashes(StateNames);
        // The flourish, the stab and the heavy blows turn the blade on purpose.
        private static readonly int[] SwordHashes =
            Hashes(new[] { PlayerBody.SwordFlourishState, PlayerBody.SwordStabState, PlayerBody.SwordHeavyAState, PlayerBody.SwordHeavyBState });
        // Where a carried blade points ahead.
        private static readonly int[] CarryHashes = Hashes(new[] { PlayerBody.StandState, PlayerBody.MoveState });

        private const float EpisodeGap = 0.3f; // seconds clear (video seconds while recording) before a kind's next hit is a new episode
        private const int MaxWindows = 64;
        private static readonly string[] ArmColumns =
        {
            "w", "posW", "rotW", "pull", "bendW", "wrist_err", "target_err", "elbow_h", "wrist_h", "elev", "bend", "jut_up",
            "clip_jut_up", "jut_vs_pole", "hinge", "forearm_twist", "pron", "goal_pron", "anim_pron", "wrist_bend", "wrist_swing", "wrist_twist", "limitbend_turn",
            "hand_vs_clip", "turn_miss", "curl", "fist", "reach_ratio", "plan_ratio", "shoulder_pull", "upper_twist", "fore_twist", "self", "self_where", "tx", "ty", "tz",
        };

        /// <summary>
        /// A solid part of him: a tube along a bone, cut into slabs so it can taper, fitted to the bone vertices of the
        /// layout's islands as the skin draws them, in the bone's frame at unit scale. A slab's outline is the star of
        /// its drawn radii round its centre, never inside the ellipse of its robust box (the pelvis's wings stick out
        /// of any ellipse).
        /// </summary>
        private sealed class Volume
        {
            public string Name;
            public string[] Islands;
            public HumanBodyBones Frame, From, To;
            public bool Guarded; // by the shoulders: points next to the arm's own shoulder are left out, and the upper arm is tested
            public float WideMin, WideMax, NarrowMin, NarrowMax, LengthMin, LengthMax; // a sane fit (m)
            public string Piece; // fitted and tested on this piece while it is off his body (the skull), else null
            public Transform Bone, FromBone, ToBone;
            public bool Fitted, Rejected, RestChecked, Live, SeenShown;
            public bool OnPiece;              // this frame: off his body, measured on its piece
            public Vector3 Axis, Side, Front; // along the bone; across it the widest way; front to back
            public float A0, A1;              // its extent along Axis
            public Vector4[] Slabs;           // centre across, centre front-back, half width across, half width front-back
            public float[] Radii;             // Sectors per slab: the drawn radius round the slab's centre, from -180 degrees (-Side)
            public Vector3 Origin;            // this frame: the frame's position and inverse rotation
            public Quaternion Inverse;
        }

        /// <summary>A point on an arm, with the bone's half thickness there.</summary>
        private struct Probe
        {
            public string Name;
            public Transform A, B;
            public float T, Radius;
            public bool Upper; // on the upper arm: tested against the ribs, the neck and the skull only
            public bool Hand;  // the palm or a fingertip
            public bool Grip;  // the wrist: with the palm and the fingers, what holds a piece
        }

        private sealed class Arm
        {
            public bool Right;
            public string Side;
            public Transform Upper, Lower, Hand, Fingers; // Fingers: the middle finger's root, for the wrist's bend from straight
            public Transform UpperTwist, ForeTwist; // Synty's skinned twist bones (in the sword clips' masks)
            public Quaternion UpperTwistRest = Quaternion.identity, ForeTwistRest = Quaternion.identity;
            public IHandReach Reach;
            public IKEffector Effector;
            public FBIKChain Chain;
            public Probe[] Probes;
            public Vector3[] Points;
            public bool[] Live;
            public Vector3 UpperLocal, ForearmLocal; // each bone's length direction in its own frame (scale-free)
            public float Length;                     // shoulder joint to elbow to wrist (m)
            public bool SeenShown;

            // The rest hinge, from the animation before IK with no reach.
            public bool HasRest;
            public Vector3 HingeInUpper, HingeInLower;
            public Quaternion WristRest = Quaternion.identity;

            // From the solver's events.
            public Vector3 AnimForearm, ShoulderBefore;
            public float AnimJutUp, LimitBendTurn, HandVsClip, RotW, BendW;

            // The drawn pose.
            public bool Measured, Bent;
            public float ElbowH, WristH, Elev, Bend, JutUp, JutVsPole, Hinge, ForearmTwist, WristSwing, WristTwist, Back, Across;
            public float Pronation, AnimPronation; // the palm about the forearm, from the elbow's own plane (0: mid-prone, thumb along the bend)
            public float WristBend; // the fingers off the forearm's line (deg): the wrist's bend from straight, any way
            public float ReachRatio = float.NaN, PlanRatio = float.NaN, ShoulderPull;
            public float Self = float.NaN;
            public int SelfProbe = -1, SelfVolume = -1;

            // Report keys and descriptions, made once.
            public string[] DrivenKeys, ClipKeys, SelfKeys;
            public string TooClose, TooFar, OffTarget, OffTurn;
            public int HitProbe;
            public Volume HitVolume;
            public float HitDepth;
            public Func<string> ElbowText, SelfText, ReachText;
        }

        /// <summary>One stretch of frames a kind was failing: video seconds, or game seconds when nothing was recording.</summary>
        internal struct Span
        {
            public float Start, End;
            public bool OnVideo;
            public string Key;
        }

        /// <summary>
        /// One kind of violation: its worst moment, how often and when (video time where it was recorded). The enemy
        /// watch (BoneJoursTale.Enemies.Dev.EnemyWatch) files its kinds in these too, so both reports read alike.
        /// </summary>
        internal sealed class Worst
        {
            public string Key, Unit, What = "";
            public float Limit;
            public bool Below;  // a floor: the value must stay at or above the limit
            public bool Counts; // a failure; notes ("clip ..." and the like) do not count
            public float Value = float.NaN, GameTime, WorstTime;
            public bool WorstOnVideo;
            public int WorstFrame, WorstVideoFrame;
            public int Frames, LastFrame = int.MinValue / 2;
            public readonly List<Span> Spans = new List<Span>(); // its episodes, the open one last

            public float Severity => (Below ? Limit - Value : Value - Limit) / Mathf.Max(1e-4f, Mathf.Abs(Limit));

            public bool Worse(float value) => float.IsNaN(Value) || (Below ? value < Value : value > Value);

            /// <summary>This frame's hit at <paramref name="now"/>: the open episode goes on, or after a gap a new one starts.</summary>
            public void Hit(int frame, float now, bool onVideo)
            {
                if (frame == LastFrame) return;
                int last = Spans.Count - 1;
                if (last >= 0 && Spans[last].OnVideo == onVideo && now - Spans[last].End <= EpisodeGap)
                {
                    Span open = Spans[last];
                    open.End = now;
                    Spans[last] = open;
                }
                else
                {
                    Spans.Add(new Span { Start = now, End = now, OnVideo = onVideo, Key = Key });
                }
                Frames++;
                LastFrame = frame;
            }

            public string Line()
            {
                string verdict = Counts ? "FAIL" : "note";
                string at = WorstOnVideo
                    ? I($"video {WorstTime:0.00}s (video frame {WorstVideoFrame}, game {GameTime:0.00}s)")
                    : I($"game {GameTime:0.00}s (frame {WorstFrame}, not recording)");
                if (Unit.Length == 0) return $"{verdict} {Key} at {at}: {What}"; // the watch's own failure: no value to it
                var windows = new StringBuilder();
                int listed = Mathf.Min(Spans.Count, MaxWindows);
                for (int i = 0; i < listed; i++)
                {
                    if (i > 0) windows.Append(' ');
                    windows.Append(Window(Spans[i]));
                }
                if (Spans.Count > listed) windows.Append(I($" (+{Spans.Count - listed} more)"));
                string limit = (Below ? "min " : "max ") + Amount(Limit, Unit);
                return I($"{verdict} {Key}: worst {Amount(Value, Unit)} {Unit} ({limit}) at {at}; {Frames} frame(s) in {Spans.Count} episode(s): {windows}; {What}");
            }
        }

        private static Volume V(string name, string[] islands, HumanBodyBones frame, HumanBodyBones start, HumanBodyBones end, bool guarded,
            float wideMin, float wideMax, float narrowMin, float narrowMax, float lengthMin, float lengthMax, string piece = null) =>
            new Volume
            {
                Name = name, Islands = islands, Frame = frame, From = start, To = end, Guarded = guarded,
                WideMin = wideMin, WideMax = wideMax, NarrowMin = narrowMin, NarrowMax = narrowMax, LengthMin = lengthMin, LengthMax = lengthMax,
                Piece = piece,
            };

        // Fitted, not guessed: each from its islands' bone vertices, the first frame its bones are drawn (the left thigh
        // starts off the body; the skull is fitted on its piece). None on the arms or the collarbones: an arm is never
        // tested against its own chain or the shoulder girdle it hangs from, and the other arm is touched on purpose (a
        // limb held, fitted). Sane ranges from the first fitted run: the spine_03 island takes his lumbar column too
        // (0.60 m long), spine_02's the lower ribs (0.23 m wide), a thigh's hip end is 0.11 m wide.
        private readonly Volume[] _volumes =
        {
            V("pelvis", new[] { "pelvis" }, HumanBodyBones.Hips, HumanBodyBones.Hips, HumanBodyBones.Spine, false,
                0.18f, 0.40f, 0.05f, 0.30f, 0.08f, 0.35f),
            V("mid spine", new[] { "spine_02" }, HumanBodyBones.Chest, HumanBodyBones.Chest, HumanBodyBones.UpperChest, false,
                0.03f, 0.30f, 0.02f, 0.20f, 0.02f, 0.20f),
            V("ribcage", new[] { "spine_03" }, HumanBodyBones.UpperChest, HumanBodyBones.UpperChest, HumanBodyBones.Neck, true,
                0.18f, 0.45f, 0.12f, 0.32f, 0.20f, 0.65f),
            V("neck", new[] { "neck_01" }, HumanBodyBones.Neck, HumanBodyBones.Neck, HumanBodyBones.Head, true,
                0.02f, 0.15f, 0.015f, 0.15f, 0.03f, 0.20f),
            V("skull", new[] { "head", "jaw" }, HumanBodyBones.Head, HumanBodyBones.Neck, HumanBodyBones.Head, true,
                0.12f, 0.40f, 0.09f, 0.36f, 0.12f, 0.45f, piece: PlayerBody.HeadBone),
            V("left thigh", new[] { "thigh_l" }, HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, false,
                0.02f, 0.12f, 0.015f, 0.10f, 0.25f, 0.60f),
            V("right thigh", new[] { "thigh_r" }, HumanBodyBones.RightUpperLeg, HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, false,
                0.02f, 0.12f, 0.015f, 0.10f, 0.25f, 0.60f),
        };

        [Tooltip("Writes every frame's measurements to Recordings/_Temp/Watch_<date>.csv.")]
        public bool Csv = true;
        [Tooltip("Editor: pauses on the first frame of each failing kind (never while a recording runs).")]
        public bool BreakOnFirst;

        private PlayerBody _body;
        private PlayerController _player;
        private Autopilot _autopilot;
        private IKSolverFullBodyBiped _solver;
        private int _mask;
        private Collider _swordBed;
        private bool _collapsed;
        private int _preReadFrame = -1;
        private float _headPreY = float.NaN; // the head as Final IK reads it: the clip and the look-at, before the solve
        private bool _hookFailed, _audited, _gapChecked;
        private string _hookFailure; // filed from LateUpdate, outside Final IK's update

        private readonly List<Vector3> _vertices = new List<Vector3>();
        private readonly List<MeshFilter> _filters = new List<MeshFilter>();
        private readonly Dictionary<Collider, Renderer[]> _drawn = new Dictionary<Collider, Renderer[]>();
        private readonly Dictionary<Collider, bool> _doors = new Dictionary<Collider, bool>();
        private Transform[] _points = Array.Empty<Transform>(), _handPoints = Array.Empty<Transform>();
        private string[] _pointNames, _handPointNames, _heldNames, _returningNames;
        private Transform _head, _rightShoulder, _leftShoulder;
        private Vector3 _bodyRight = Vector3.right, _bodyForward = Vector3.forward, _midline;
        private float _crown = float.PositiveInfinity;

        private float _frameEnv = float.NaN;
        // The rules that fired this frame, for the CSV: the report tools read these instead of re-deriving the rules.
        private readonly List<string> _frameFails = new List<string>(8), _frameNotes = new List<string>(8);
        private string _envWhat, _envInto;
        private float _envDepth;
        private Func<string> _envText;

        private Mesh _bakedMesh;
        private int _bakedFrame = -1;
        private readonly List<Vector3> _baked = new List<Vector3>(), _local = new List<Vector3>();
        private readonly List<float> _sa = new List<float>(), _sx = new List<float>(), _sz = new List<float>(), _sorted = new List<float>();
        private readonly List<float>[] _sector = new List<float>[Sectors];
        private readonly float[] _fill = new float[Sectors];
        private Volume _pelvis, _ribcage, _skull;

        private Volume[] _pieceVolumes = Array.Empty<Volume>();
        private string[][] _pieceKeys;
        private float[] _pieceDeepest;
        private Vector3[] _piecePoint;
        private string _pieceBone;
        private BonePieces.PieceState _pieceState;
        private Volume _pieceVolume;
        private float _pieceDepth, _pieceSocket;
        private Func<string> _pieceText;

        private Arm[] _arms = Array.Empty<Arm>();
        private Arm _right, _left;

        private float _swordAngle = float.NaN, _swordAhead = float.NaN;
        private float _rightReachAt = float.NegativeInfinity; // game time the right hand last reached (over 0.02)
        private Func<string> _swordText;

        private Transform[] _driftBones = Array.Empty<Transform>();
        private Vector3[] _driftRest = Array.Empty<Vector3>();
        private float[] _driftCarried = Array.Empty<float>(), _driftDrawn = Array.Empty<float>();
        private string[] _driftKeys = Array.Empty<string>(), _driftSettledKeys = Array.Empty<string>();
        private int _driftAt, _driftMaxAt = -1;
        private float _driftMax = float.NaN, _driftDrawnMax = float.NaN;
        private float _lastReach = float.NegativeInfinity; // game time a hand last reached
        private Func<string> _driftText;
        private Func<string> _popText;
        private Func<string> _frameText;
        private Vector3 _crownView; // the crown in the main camera's viewport this frame
        private Vector3 _headRel; // the head from the hips last frame, in the body's frame
        private bool _hasHeadRel;
        private float _popSpeed = float.NaN;

        private readonly Dictionary<string, Worst> _worst = new Dictionary<string, Worst>();
        private StreamWriter _csv;
        private int _rows;
        private readonly StringBuilder _row = new StringBuilder(1024);

        /// <summary>
        /// How deep a world point is inside his own drawn body this frame (m; positive inside, negative its rough clearance),
        /// over the fitted volumes (pelvis, spine, ribcage, neck, skull, thighs) where they are now, and which one. For other
        /// watches (the hillside's daisy at his nose, the dog against him); read after this watch's LateUpdate.
        /// </summary>
        public float BodyDepth(Vector3 world, out string where)
        {
            where = "";
            float best = float.NegativeInfinity;
            foreach (Volume v in _volumes)
            {
                if (!v.Live || !v.Fitted || v.Rejected) continue;
                float d = Depth(v, world);
                if (d <= best) continue;
                best = d;
                where = v.Name;
            }
            return best;
        }

        /// <summary>The deepest environment hit (m) of the whole run, for older callers; see <see cref="Report"/>.</summary>
        public float Deepest { get; private set; }

        /// <summary>Where <see cref="Deepest"/> happened.</summary>
        public string Where { get; private set; } = "nowhere";

        /// <summary>The per-frame CSV (null when none is written).</summary>
        public string CsvPath { get; private set; }

        /// <summary>True while no counted kind has failed (notes do not count). Call <see cref="Finish"/> first for the set-up audit.</summary>
        public bool Clean
        {
            get
            {
                foreach (Worst w in _worst.Values)
                {
                    if (w.Counts) return false;
                }
                return true;
            }
        }

        private void Start()
        {
            _body = FindAnyObjectByType<PlayerBody>();
            if (_body == null)
            {
                Log.Warn(LogCategory.Player, "Watch: no player body to watch.", this);
                enabled = false;
                return;
            }
            // Not his own layer, nor the hurt volumes' (they collide with nothing: a blow is found by the blade's sweep).
            _mask = ~(1 << _body.gameObject.layer) & ~CombatLayers.HurtboxMask;
            if (_body.Pieces != null) _ownPieces = _body.Pieces.name + PiecesSuffix;
            // The sword starts stuck in something (a bone pile): its blade is in it until it has been drawn.
            var sword = FindAnyObjectByType<BoneJoursTale.Interaction.SwordPickup>();
            if (sword != null)
            {
                float nearest = float.MaxValue;
                foreach (RaycastHit hit in Physics.RaycastAll(sword.Grip.position + Vector3.up * 0.3f, Vector3.down, 2.5f, _mask, QueryTriggerInteraction.Ignore))
                {
                    if (hit.collider.transform.IsChildOf(sword.transform) || hit.distance >= nearest) continue;
                    nearest = hit.distance;
                    _swordBed = hit.collider;
                }
            }
            _autopilot = GetComponent<Autopilot>();
            _player = _body.GetComponent<PlayerController>();
            if (_player == null) _player = FindAnyObjectByType<PlayerController>();
            _envText = DescribeEnv;
            _pieceText = DescribePiece;
            _swordText = DescribeSword;
            _driftText = DescribeDrift;
            _popText = DescribePop;
            _frameText = DescribeFrame;
            _contactText = DescribeContact;

            ResolvePoints();
            ResolveVolumes();
            ResolvePieces();
            ResolveArms();
            SnapshotDrift();
            if (_body.Rig != null && _body.Rig.Ik != null && _arms.Length > 0)
            {
                _solver = _body.Rig.Ik.solver;
                _solver.OnPreRead += PreRead;
                _solver.OnPreSolve += PreSolve;
                _solver.OnPostSolve += PostSolve;
            }
            if (Csv) OpenCsv();
            Log.Info(LogCategory.Player, I($"Watch: arms {(_right != null ? Plain(_right.Length) : "none")} / {(_left != null ? Plain(_left.Length) : "none")} m (R / L), ") +
                                         I($"{_driftBones.Length} position bones, Final IK hooks {(_solver != null ? "on" : "off")}, CSV {CsvPath ?? "off"}"), this);
        }

        private void OnDestroy()
        {
            Unhook();
            Finish();
            if (_bakedMesh != null) Destroy(_bakedMesh);
        }

        private void Unhook()
        {
            if (_solver == null) return;
            _solver.OnPreRead -= PreRead;
            _solver.OnPreSolve -= PreSolve;
            _solver.OnPostSolve -= PostSolve;
            _solver = null;
        }

        private void LateUpdate()
        {
            if (_body == null) return;
            _collapsed = _body.Pieces != null && _body.Pieces.IsCollapsed;
            _frameEnv = float.NaN;
            FileHookFailure();
            if (_preReadFrame != Time.frameCount)
            {
                // Final IK did not run this frame (no rig, its weight is 0, or its hooks failed and were taken off):
                // the drawn pose stands in for the one it read. After a failed hook that pose is the solved one, so
                // what the last solve left in the position bones cannot be told apart.
                PreRead();
                foreach (Arm a in _arms) a.LimitBendTurn = a.HandVsClip = a.RotW = 0f;
                if (_hookFailed)
                {
                    for (int i = 0; i < _driftCarried.Length; i++) _driftCarried[i] = float.NaN;
                }
            }
            FitPending();
            PrepareVolumes();
            CheckGap();
            BodyFrame();
            foreach (Arm a in _arms)
            {
                PlaceProbes(a);
                Measure(a);
                CheckElbow(a);
                CheckReach(a);
                CheckSelf(a); // after Measure: its description reads the elbow numbers
            }
            RestHealth();
            CheckPieces();
            CheckPoints();
            CheckSkull();
            CheckBlade();
            CheckOthers();
            CheckSword();
            CheckDrift();
            CheckPop();
            CheckFrame();
            WriteRow();
            // Anything filed after this (a hook next frame, the end-of-run audit) goes in the next row.
            _frameFails.Clear();
            _frameNotes.Clear();
        }

        // ------------------------------------------------------------------------------------------ set-up

        private void ResolvePoints()
        {
            _points = new Transform[Points.Length];
            _pointNames = new string[Points.Length];
            for (int i = 0; i < Points.Length; i++)
            {
                HumanBodyBones id = Points[i];
                _points[i] = _body.Bone(id);
                _pointNames[i] = id == HumanBodyBones.RightFoot || id == HumanBodyBones.LeftFoot ? id + " sole" : id.ToString();
            }
            _handPoints = new Transform[HandPoints.Length];
            _handPointNames = new string[HandPoints.Length];
            for (int i = 0; i < HandPoints.Length; i++)
            {
                _handPoints[i] = _body.Bone(HandPoints[i]);
                _handPointNames[i] = HandPoints[i] + " in the skull";
            }
            _head = _body.Bone(HumanBodyBones.Head);
            _rightShoulder = _body.Bone(HumanBodyBones.RightUpperArm);
            _leftShoulder = _body.Bone(HumanBodyBones.LeftUpperArm);
        }

        private void ResolveVolumes()
        {
            foreach (Volume v in _volumes)
            {
                if (v.Name == "pelvis") _pelvis = v;
                else if (v.Name == "ribcage") _ribcage = v;
                else if (v.Name == "skull") _skull = v;
                v.Bone = _body.Bone(v.Frame);
                v.FromBone = _body.Bone(v.From);
                v.ToBone = _body.Bone(v.To);
                if (v.Bone == null || v.FromBone == null || v.ToBone == null)
                {
                    v.Bone = null;
                    Reject(v, "the rig has no bone for it");
                }
            }
        }

        private void ResolvePieces()
        {
            _heldNames = new string[Bones.Length];
            _returningNames = new string[Bones.Length];
            for (int b = 0; b < Bones.Length; b++)
            {
                _heldNames[b] = $"{Bones[b]} ({BonePieces.PieceState.Held})";
                _returningNames[b] = $"{Bones[b]} ({BonePieces.PieceState.Returning})";
            }
            // A carried or swinging piece stays out of his own pelvis and ribs.
            var volumes = new List<Volume>();
            foreach (Volume v in _volumes)
            {
                if (v.Name == "pelvis" || v.Name == "ribcage") volumes.Add(v);
            }
            _pieceVolumes = volumes.ToArray();
            _pieceDeepest = new float[_pieceVolumes.Length];
            _piecePoint = new Vector3[_pieceVolumes.Length];
            _pieceKeys = new string[Bones.Length][];
            for (int b = 0; b < Bones.Length; b++)
            {
                _pieceKeys[b] = new string[_pieceVolumes.Length];
                for (int s = 0; s < _pieceVolumes.Length; s++) _pieceKeys[b][s] = $"self {Bones[b]} piece into {_pieceVolumes[s].Name}";
            }
        }

        private void ResolveArms()
        {
            _right = MakeArm(true);
            _left = MakeArm(false);
            var arms = new List<Arm>(2);
            if (_right != null) arms.Add(_right);
            if (_left != null) arms.Add(_left);
            _arms = arms.ToArray();
        }

        private Arm MakeArm(bool right)
        {
            Transform upper = _body.Bone(right ? HumanBodyBones.RightUpperArm : HumanBodyBones.LeftUpperArm);
            Transform lower = _body.Bone(right ? HumanBodyBones.RightLowerArm : HumanBodyBones.LeftLowerArm);
            Transform hand = _body.Bone(right ? HumanBodyBones.RightHand : HumanBodyBones.LeftHand);
            if (upper == null || lower == null || hand == null) return null;
            IKSolverFullBodyBiped solver = _body.Rig != null && _body.Rig.Ik != null ? _body.Rig.Ik.solver : null;
            var a = new Arm
            {
                Right = right,
                Side = right ? "R" : "L",
                Upper = upper,
                Lower = lower,
                Hand = hand,
                Fingers = _body.Bone(right ? HumanBodyBones.RightMiddleProximal : HumanBodyBones.LeftMiddleProximal),
                Reach = right ? _body.Reach : _body.LeftReach,
                Effector = solver != null ? (right ? solver.rightHandEffector : solver.leftHandEffector) : null,
                Chain = solver != null ? (right ? solver.rightArmChain : solver.leftArmChain) : null,
                Probes = MakeProbes(right, upper, lower, hand),
                // Skinned and in the sword clips' masks, like prop_r: a crossfade can turn the skin. Their turn off
                // the start pose goes in the CSV.
                UpperTwist = upper.Find(right ? "upperarm_twist_01_r" : "upperarm_twist_01_l"),
                ForeTwist = lower.Find(right ? "lowerarm_twist_01_r" : "lowerarm_twist_01_l"),
            };
            if (a.UpperTwist != null) a.UpperTwistRest = a.UpperTwist.localRotation;
            if (a.ForeTwist != null) a.ForeTwistRest = a.ForeTwist.localRotation;
            a.Points = new Vector3[a.Probes.Length];
            a.Live = new bool[a.Probes.Length];
            // From local offsets, so the arm hidden at the opening still has its directions and its length. The
            // collarbone above it is never hidden; the arm's own bones are at unit scale when shown.
            a.UpperLocal = Offset(upper, lower).normalized;
            a.ForearmLocal = Offset(lower, hand).normalized;
            float scale = upper.parent != null ? upper.parent.lossyScale.x : 1f;
            a.Length = (Offset(upper, lower).magnitude + Offset(lower, hand).magnitude) * scale;

            a.DrivenKeys = new string[ElbowRules.Length];
            a.ClipKeys = new string[ElbowRules.Length];
            for (int i = 0; i < ElbowRules.Length; i++)
            {
                a.DrivenKeys[i] = $"elbow {a.Side} {ElbowRules[i]}";
                a.ClipKeys[i] = $"clip elbow {a.Side} {ElbowRules[i]}";
            }
            a.SelfKeys = new string[_volumes.Length];
            for (int k = 0; k < _volumes.Length; k++) a.SelfKeys[k] = $"self {a.Side} into {_volumes[k].Name}";
            a.TooClose = $"reach {a.Side} too close";
            a.TooFar = $"reach {a.Side} too far";
            a.OffTarget = $"hand {a.Side} off its target";
            a.OffTurn = $"hand {a.Side} turned off its goal";
            a.ElbowText = () => DescribeElbow(a);
            a.SelfText = () => DescribeSelf(a);
            a.ReachText = () => DescribeReach(a);
            return a;
        }

        private Probe[] MakeProbes(bool right, Transform upper, Transform lower, Transform hand)
        {
            Transform B(HumanBodyBones r, HumanBodyBones l) => _body.Bone(right ? r : l);
            Probe P(string name, Transform a, Transform b, float t, float radius, bool onUpper = false, bool onHand = false, bool grip = false) =>
                new Probe { Name = name, A = a, B = b, T = t, Radius = radius, Upper = onUpper, Hand = onHand, Grip = grip };
            // A fingertip: past the last joint by most of a phalanx.
            Probe Tip(string name, HumanBodyBones r1, HumanBodyBones l1, HumanBodyBones r2, HumanBodyBones l2) =>
                P(name, B(r1, l1), B(r2, l2), 1.8f, 0.008f, onHand: true);
            var probes = new List<Probe>(20);
            foreach (float t in UpperArmAt) probes.Add(P(I($"upper arm {t:0.##}"), upper, lower, t, 0.018f, onUpper: true));
            probes.Add(P("elbow", lower, null, 0f, 0.03f));
            for (int k = 1; k < ForearmSteps; k++)
            {
                float t = k / (float)ForearmSteps;
                probes.Add(P(I($"forearm {t:0.###}"), lower, hand, t, 0.02f));
            }
            probes.Add(P("wrist", hand, null, 0f, WristRadius, grip: true));
            probes.Add(P("palm", hand, B(HumanBodyBones.RightMiddleProximal, HumanBodyBones.LeftMiddleProximal), 0.7f, 0.015f, onHand: true));
            probes.Add(Tip("thumb tip", HumanBodyBones.RightThumbIntermediate, HumanBodyBones.LeftThumbIntermediate,
                HumanBodyBones.RightThumbDistal, HumanBodyBones.LeftThumbDistal));
            probes.Add(Tip("index tip", HumanBodyBones.RightIndexIntermediate, HumanBodyBones.LeftIndexIntermediate,
                HumanBodyBones.RightIndexDistal, HumanBodyBones.LeftIndexDistal));
            probes.Add(Tip("middle tip", HumanBodyBones.RightMiddleIntermediate, HumanBodyBones.LeftMiddleIntermediate,
                HumanBodyBones.RightMiddleDistal, HumanBodyBones.LeftMiddleDistal));
            probes.Add(Tip("ring tip", HumanBodyBones.RightRingIntermediate, HumanBodyBones.LeftRingIntermediate,
                HumanBodyBones.RightRingDistal, HumanBodyBones.LeftRingDistal));
            probes.Add(Tip("little tip", HumanBodyBones.RightLittleIntermediate, HumanBodyBones.LeftLittleIntermediate,
                HumanBodyBones.RightLittleDistal, HumanBodyBones.LeftLittleDistal));
            return probes.ToArray();
        }

        /// <summary>
        /// The rest offsets of the bones Final IK writes positions to, at the watch's start. Whatever the solver leaves
        /// in them is what it reads next frame, unless something puts them back (a Humanoid Animator is held to write
        /// rotations only, and fixTransforms is off).
        /// </summary>
        private void SnapshotDrift()
        {
            var bones = new List<Transform>();
            foreach (HumanBodyBones id in PositionBones)
            {
                Transform t = _body.Bone(id);
                if (t != null && !bones.Contains(t)) bones.Add(t);
            }
            _driftBones = bones.ToArray();
            _driftRest = new Vector3[_driftBones.Length];
            _driftCarried = new float[_driftBones.Length];
            _driftDrawn = new float[_driftBones.Length];
            _driftKeys = new string[_driftBones.Length];
            _driftSettledKeys = new string[_driftBones.Length];
            for (int i = 0; i < _driftBones.Length; i++)
            {
                _driftRest[i] = _driftBones[i].localPosition;
                _driftCarried[i] = _driftDrawn[i] = float.NaN;
                _driftKeys[i] = "bone drift " + _driftBones[i].name;
                _driftSettledKeys[i] = "bone drift at rest " + _driftBones[i].name;
            }
            BindCheck();
        }

        /// <summary>
        /// Input health, once: the start offsets against the bind offsets Final IK stored at its Start (before the
        /// opening took the limbs off). Off already here is drift built up before the run, or an offset the Animator
        /// writes: in the first runs the offsets as Final IK read them never moved off the start pose (0.0000 m on
        /// every frame), so something puts them back every frame. The start pose stays the baseline, so an Animator's
        /// own offset cannot fail every frame; what is off is a note, in the report.
        /// </summary>
        private void BindCheck()
        {
            IKSolverFullBodyBiped solver = _body.Rig != null && _body.Rig.Ik != null ? _body.Rig.Ik.solver : null;
            if (solver == null || !solver.initiated || solver.limbMappings == null || solver.limbMappings.Length < 4) return;
            var line = new StringBuilder("Watch: position bones at the start against Final IK's bind offsets (m):");
            void Check(IKMappingLimb mapping, IKMappingLimb.BoneMapType type)
            {
                if (mapping == null || (type == IKMappingLimb.BoneMapType.Parent && mapping.parentBone == null)) return; // a leg has none
                IKMapping.BoneMap map = mapping.GetBoneMap(type);
                int i = map != null ? Array.IndexOf(_driftBones, map.transform) : -1;
                if (i < 0) return;
                Transform t = _driftBones[i];
                float off = (_driftRest[i] - map.defaultLocalPosition).magnitude;
                line.Append(I($" {t.name} {off:0.0000}"));
                string what = I($"{t.name} is {off:0.0000} m off the bind offset Final IK stored at its Start when the watch starts ") +
                              I($"(local {_driftRest[i]:F4}, bind {map.defaultLocalPosition:F4}): built up before the run, or an offset the Animator writes");
                Rule("bone offset at the start " + t.name, off, DriftLimit, "m", () => what, counts: false);
            }
            Check(solver.rightArmMapping, IKMappingLimb.BoneMapType.Parent);
            Check(solver.rightArmMapping, IKMappingLimb.BoneMapType.Bone1);
            Check(solver.leftArmMapping, IKMappingLimb.BoneMapType.Parent);
            Check(solver.leftArmMapping, IKMappingLimb.BoneMapType.Bone1);
            Check(solver.rightLegMapping, IKMappingLimb.BoneMapType.Bone1);
            Check(solver.leftLegMapping, IKMappingLimb.BoneMapType.Bone1);
            Log.Info(LogCategory.Player, line.ToString(), this);
        }

        // ------------------------------------------------------------------------------------------ Final IK's events

        /// <summary>The animated pose (after SpineBend and LimbPose), before Final IK touches it.</summary>
        private void PreRead()
        {
            try
            {
                _preReadFrame = Time.frameCount;
                if (_body == null) return;
                _headPreY = Height(HumanBodyBones.Head);
                for (int i = 0; i < _driftBones.Length; i++)
                {
                    Transform t = _driftBones[i];
                    _driftCarried[i] = Hidden(t) ? float.NaN : (t.localPosition - _driftRest[i]).magnitude;
                }
                foreach (Arm a in _arms)
                {
                    Vector3 shoulder = a.Upper.position, elbow = a.Lower.position, wrist = a.Hand.position;
                    a.ShoulderBefore = shoulder;
                    a.AnimForearm = a.Lower.TransformDirection(a.ForearmLocal);
                    Vector3 jut = Vector3.ProjectOnPlane(elbow - shoulder, (wrist - shoulder).normalized);
                    a.AnimJutUp = jut.magnitude > 0.03f ? Mathf.Asin(Mathf.Clamp(jut.normalized.y, -1f, 1f)) * Mathf.Rad2Deg : 0f;
                    a.AnimPronation = Pronation(shoulder, elbow, wrist, a.Hand, a.Right);
                    if (!a.HasRest && AtRest(a) && RestPose()) TryRest(a);
                }
            }
            catch (Exception e)
            {
                HookFailed(e);
            }
        }

        /// <summary>After ReadPose: LimitBend has already turned the forearms (fully whenever the hand's position weight is 1).</summary>
        private void PreSolve()
        {
            try
            {
                foreach (Arm a in _arms) a.LimitBendTurn = Vector3.Angle(a.AnimForearm, a.Lower.TransformDirection(a.ForearmLocal));
            }
            catch (Exception e)
            {
                HookFailed(e);
            }
        }

        /// <summary>
        /// The two sources of the elbow's plane in IKConstraintBend.GetDir, taken apart: the clip's elbow carried onto
        /// the solved limb, and the one the hand target's rotation asks for. The bones still hold the read pose here,
        /// exactly what GetDir used.
        /// </summary>
        private void PostSolve()
        {
            try
            {
                foreach (Arm a in _arms)
                {
                    FBIKChain c = a.Chain;
                    if (c == null || c.nodes == null || c.nodes.Length < 3 || c.bendConstraint == null) continue;
                    IKConstraintBend bend = c.bendConstraint;
                    a.BendW = bend.weight;
                    a.RotW = c.nodes[2].effectorRotationWeight;
                    if (!bend.initiated || Hidden(a.Hand))
                    {
                        a.HandVsClip = 0f;
                        continue;
                    }
                    Vector3 limb = c.nodes[2].solverPosition - c.nodes[0].solverPosition;
                    Vector3 clip = Quaternion.FromToRotation(a.Hand.position - a.Upper.position, limb) * (a.Lower.position - a.Upper.position);
                    Vector3 hand = -Vector3.Cross(limb, c.nodes[2].solverRotation * bend.defaultChildDirection);
                    a.HandVsClip = Vector3.Angle(Vector3.ProjectOnPlane(clip, limb), Vector3.ProjectOnPlane(hand, limb));
                }
            }
            catch (Exception e)
            {
                HookFailed(e);
            }
        }

        // The watchdog never takes the solve down with it; a failed hook is a failure of the watch, in the report
        // (filed from LateUpdate: nothing more runs inside Final IK's update).
        private void HookFailed(Exception e)
        {
            Unhook();
            if (_hookFailed) return;
            _hookFailed = true;
            Log.Error(LogCategory.Player, "Watch: a Final IK hook failed; the solver measurements are off from here: " + e, this);
            _hookFailure = "the solver's numbers (the drift Final IK reads, the clip's elbow, LimitBend, the hand target's turn, " +
                           "the shoulder pull) are off from here; the drawn pose stands in: " + e.Message;
        }

        private void FileHookFailure()
        {
            if (_hookFailure == null) return;
            string why = _hookFailure;
            _hookFailure = null;
            SetupFail("Final IK hooks failed", why);
        }

        /// <summary>The clip's own pose, fit to take a rest from: whole, and the Animator settled in a state (not mid-crossfade).</summary>
        private bool RestPose()
        {
            if (_body.Pieces != null && _body.Pieces.IsCollapsed) return false;
            Animator animator = _body.Animator;
            return animator != null && animator.isActiveAndEnabled && animator.runtimeAnimatorController != null && !animator.IsInTransition(0);
        }

        /// <summary>
        /// The elbow's hinge in both arm bones' frames and the wrist's rest turn in the forearm's, from a pose with no
        /// reach, worked out as LimbPose does: from the joint's present bend, else across the upper arm and forward.
        /// </summary>
        private void TryRest(Arm a)
        {
            Vector3 upper = a.Upper.TransformDirection(a.UpperLocal);
            Vector3 lower = a.Lower.TransformDirection(a.ForearmLocal);
            Vector3 across = Vector3.Cross(upper, _body.Model.forward); // an elbow closes the forearm forward
            Vector3 shape = Vector3.Cross(upper, lower);
            // Under ~8 degrees there is no plane yet; a clip that bends it backwards is not trusted.
            bool fromClip = shape.sqrMagnitude > 0.02f && Vector3.Dot(shape, across) > 0f;
            Vector3 hinge = fromClip ? shape : across;
            if (hinge.sqrMagnitude < 0.02f) return; // a straight arm pointing ahead: wait for another pose
            hinge.Normalize();
            a.HingeInUpper = Quaternion.Inverse(a.Upper.rotation) * hinge;
            a.HingeInLower = Quaternion.Inverse(a.Lower.rotation) * hinge;
            a.WristRest = Quaternion.Inverse(a.Lower.rotation) * a.Hand.rotation;
            a.HasRest = true;
            Log.Info(LogCategory.Player, I($"Watch: {a.Side} elbow rest hinge from {(fromClip ? "the clip's bend" : "across the arm (the clip's elbow is straight or bent backwards)")}, ") +
                                         I($"bend {Vector3.Angle(upper, lower):0} deg, state {StateName()}"), this);
            CheckSolverHinge(a);
        }

        /// <summary>
        /// Input health, once per arm: does Final IK's hinge (taken from the pose at its Start, where LimitBend turns
        /// the forearm whenever the hand's position weight is on) agree with the clip's?
        /// </summary>
        private void CheckSolverHinge(Arm a)
        {
            IKConstraintBend bend = a.Chain != null ? a.Chain.bendConstraint : null;
            if (bend == null) return;
            if (!bend.initiated)
            {
                Log.Info(LogCategory.Player, $"Watch: Final IK's {a.Side} bend constraint is not initiated yet.", this);
                return;
            }
            Vector3 u = a.Upper.TransformDirection(a.UpperLocal);
            Vector3 solverWay = Vector3.ProjectOnPlane(a.Upper.rotation * -bend.defaultLocalDirection, u); // where LimitBend sends the forearm
            Vector3 clipWay = Vector3.Cross(a.Upper.rotation * a.HingeInUpper, u);                         // where the clip's elbow sends it
            float off = Vector3.Angle(solverWay, clipWay);
            string goal = bend.bendGoal != null ? bend.bendGoal.name : "none";
            string m = I($"Watch: Final IK's {a.Side} elbow hinge (from its Start pose) is {off:0} deg off the clip's; ") +
                       I($"defaultLocalDirection {bend.defaultLocalDirection:F3} (upper arm frame), defaultChildDirection {bend.defaultChildDirection:F3} (hand frame); ") +
                       I($"bend goal {goal}, weight {bend.weight:0.00}");
            if (off > 45f) Log.Warn(LogCategory.Player, m, this);
            else Log.Info(LogCategory.Player, m, this);
        }

        // ------------------------------------------------------------------------------------------ his own body

        private void FitPending()
        {
            BonePieces pieces = _body.Pieces;
            if (pieces == null || pieces.Layout == null || pieces.Renderer == null || _collapsed) return;
            foreach (Volume v in _volumes)
            {
                if (v.Fitted || v.Rejected || v.Bone == null) continue;
                if (!Hidden(v.Bone) && !Hidden(v.FromBone) && !Hidden(v.ToBone))
                {
                    if (_bakedFrame != Time.frameCount)
                    {
                        // As BonePieces bakes: the skin as drawn, blend shapes included. One bake a frame at most.
                        if (_bakedMesh == null) _bakedMesh = new Mesh { name = "ClearanceWatch_Baked" };
                        pieces.Renderer.BakeMesh(_bakedMesh, true);
                        _bakedMesh.GetVertices(_baked);
                        _bakedFrame = Time.frameCount;
                    }
                    GatherSkin(v);
                    FitLocal(v, "");
                }
                else if (v.Piece != null && GatherPiece(v))
                {
                    FitLocal(v, ", on its piece off his body");
                }
                // Otherwise still off the body: fitted once it is on.
            }
        }

        /// <summary>The volume's island bone vertices as the skin draws them, into <see cref="_local"/> (its bone's frame, unit scale).</summary>
        private void GatherSkin(Volume v)
        {
            BonePieceLayout layout = _body.Pieces.Layout;
            Transform skin = _body.Pieces.Renderer.transform;
            // As BonePieces.Detach: baked vertices are in the renderer's moved and turned frame, scale applied.
            Matrix4x4 toBone = Matrix4x4.TRS(v.Bone.position, v.Bone.rotation, Vector3.one).inverse
                               * Matrix4x4.TRS(skin.position, skin.rotation, Vector3.one);
            _local.Clear();
            foreach (string island in v.Islands)
            {
                int index = layout.IndexOf(island);
                if (index < 0) continue;
                BonePieceLayout.Piece data = layout.Pieces[index];
                int hard = Mathf.Min(data.HardVertexCount, data.Vertices.Length); // bone only: the cape and the straps are left out
                for (int k = 0; k < hard; k++)
                {
                    int vertex = data.Vertices[k];
                    if (vertex >= 0 && vertex < _baked.Count) _local.Add(toBone.MultiplyPoint3x4(_baked[vertex]));
                }
            }
        }

        /// <summary>
        /// The volume's island bone vertices off the pieces carrying them (the skull in his hand, the jaw riding on
        /// it), into <see cref="_local"/> in the top piece's frame. BonePieces.Detach writes a piece's vertices in its
        /// layout order, bone first, in its bone's frame at unit scale, and puts the piece where the bone was: the
        /// frame the skin fit would use. False while the piece is on the body.
        /// </summary>
        private bool GatherPiece(Volume v)
        {
            BonePieces pieces = _body.Pieces;
            Transform top = pieces.GetPiece(v.Piece);
            if (top == null) return false;
            BonePieceLayout layout = pieces.Layout;
            _local.Clear();
            foreach (string island in v.Islands)
            {
                int index = layout.IndexOf(island);
                Transform carrier = index >= 0 ? pieces.GetPiece(island) : null;
                if (carrier != top && (carrier == null || carrier.parent != top)) continue; // only the piece and its riders
                MeshFilter filter = carrier.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;
                filter.sharedMesh.GetVertices(_vertices);
                int hard = Mathf.Min(layout.Pieces[index].HardVertexCount, _vertices.Count);
                for (int k = 0; k < hard; k++)
                {
                    Vector3 p = _vertices[k];
                    _local.Add(carrier == top ? p : top.InverseTransformPoint(carrier.TransformPoint(p)));
                }
            }
            return true;
        }

        /// <summary>Fits <paramref name="v"/> to the vertices in <see cref="_local"/>.</summary>
        private void FitLocal(Volume v, string source)
        {
            int n = _local.Count;
            if (n < 30)
            {
                Reject(v, I($"only {n} bone vertices in its islands ({string.Join(", ", v.Islands)}){source}"));
                return;
            }

            // Along the bone; across it the widest way (the section's principal axis); front to back.
            Vector3 axis = AxisOf(v);
            if (axis.sqrMagnitude < 1e-8f)
            {
                Reject(v, "its bone has no length");
                return;
            }
            axis.Normalize();
            Vector3 b1 = Vector3.Cross(axis, Mathf.Abs(axis.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            Vector3 b2 = Vector3.Cross(axis, b1);
            double mx = 0, mz = 0, xx = 0, zz = 0, xz = 0;
            foreach (Vector3 p in _local)
            {
                double x = Vector3.Dot(p, b1), z = Vector3.Dot(p, b2);
                mx += x;
                mz += z;
                xx += x * x;
                zz += z * z;
                xz += x * z;
            }
            mx /= n;
            mz /= n;
            float theta = 0.5f * Mathf.Atan2((float)(2.0 * (xz / n - mx * mz)), (float)(xx / n - mx * mx - (zz / n - mz * mz)));
            v.Axis = axis;
            v.Side = (Mathf.Cos(theta) * b1 + Mathf.Sin(theta) * b2).normalized;
            v.Front = Vector3.Cross(axis, v.Side);

            _sa.Clear();
            foreach (Vector3 p in _local) _sa.Add(Vector3.Dot(p, axis));
            _sa.Sort();
            v.A0 = Pct(_sa, 0.02f);
            v.A1 = Pct(_sa, 0.98f);
            int count = Mathf.Clamp(n / 50, 1, 6);
            v.Slabs = new Vector4[count];
            v.Radii = new float[count * Sectors];
            for (int k = 0; k < Sectors; k++)
            {
                if (_sector[k] == null) _sector[k] = new List<float>();
            }
            for (int s = 0; s < count; s++)
            {
                float lo = Mathf.Lerp(v.A0, v.A1, s / (float)count), hi = Mathf.Lerp(v.A0, v.A1, (s + 1) / (float)count);
                _sx.Clear();
                _sz.Clear();
                foreach (Vector3 p in _local)
                {
                    float along = Vector3.Dot(p, axis);
                    if (along < lo || along > hi) continue;
                    _sx.Add(Vector3.Dot(p, v.Side));
                    _sz.Add(Vector3.Dot(p, v.Front));
                }
                if (_sx.Count < 8)
                {
                    v.Slabs[s] = new Vector4(float.NaN, 0f, 0f, 0f);
                    continue;
                }
                // Robust edges: a shell's coordinates pile up at its outside, so the 5th and 95th percentiles sit just
                // inside the outer surface while stray vertices are dropped. The centre is their midpoint, not the bone
                // line (the spine runs along the back of the ribcage). _sx and _sz stay paired for the outline.
                _sorted.Clear();
                _sorted.AddRange(_sx);
                _sorted.Sort();
                float x0 = Pct(_sorted, 0.05f), x1 = Pct(_sorted, 0.95f);
                _sorted.Clear();
                _sorted.AddRange(_sz);
                _sorted.Sort();
                float z0 = Pct(_sorted, 0.05f), z1 = Pct(_sorted, 0.95f);
                float cx = 0.5f * (x0 + x1), cz = 0.5f * (z0 + z1);
                v.Slabs[s] = new Vector4(cx, cz, Mathf.Max(0.005f, 0.5f * (x1 - x0) * Inset), Mathf.Max(0.005f, 0.5f * (z1 - z0) * Inset));
                // The outline: in each sector round the centre, the drawn radius of the outer surface.
                for (int k = 0; k < Sectors; k++) _sector[k].Clear();
                for (int q = 0; q < _sx.Count; q++)
                {
                    float dx = _sx[q] - cx, dz = _sz[q] - cz;
                    int k = (int)((Mathf.Atan2(dz, dx) + Mathf.PI) / (2f * Mathf.PI) * Sectors) % Sectors;
                    _sector[k].Add(Mathf.Sqrt(dx * dx + dz * dz));
                }
                for (int k = 0; k < Sectors; k++)
                {
                    List<float> radii = _sector[k];
                    if (radii.Count == 0)
                    {
                        v.Radii[s * Sectors + k] = float.NaN;
                        continue;
                    }
                    radii.Sort();
                    v.Radii[s * Sectors + k] = Pct(radii, SectorPercentile) * Inset;
                }
                FillSectors(v.Radii, s * Sectors);
            }
            // A slab with too few vertices takes its neighbour's section.
            for (int s = 1; s < count; s++)
            {
                if (!float.IsNaN(v.Slabs[s].x) || float.IsNaN(v.Slabs[s - 1].x)) continue;
                v.Slabs[s] = v.Slabs[s - 1];
                Array.Copy(v.Radii, (s - 1) * Sectors, v.Radii, s * Sectors, Sectors);
            }
            for (int s = count - 2; s >= 0; s--)
            {
                if (!float.IsNaN(v.Slabs[s].x) || float.IsNaN(v.Slabs[s + 1].x)) continue;
                v.Slabs[s] = v.Slabs[s + 1];
                Array.Copy(v.Radii, (s + 1) * Sectors, v.Radii, s * Sectors, Sectors);
            }
            if (float.IsNaN(v.Slabs[0].x))
            {
                Reject(v, "no slab has enough vertices");
                return;
            }

            float wide = 0f, narrow = 0f, length = v.A1 - v.A0;
            var sizes = new StringBuilder();
            for (int s = 0; s < count; s++)
            {
                Vector4 slab = v.Slabs[s];
                float farthest = 0f;
                for (int k = 0; k < Sectors; k++) farthest = Mathf.Max(farthest, v.Radii[s * Sectors + k]);
                wide = Mathf.Max(wide, 2f * Mathf.Max(slab.z, slab.w));
                narrow = Mathf.Max(narrow, 2f * Mathf.Min(slab.z, slab.w));
                sizes.Append(I($" {2f * slab.z:0.000}x{2f * slab.w:0.000}/{farthest:0.000}"));
            }
            string fit = I($"{v.Name} ({v.Frame} frame{source}) from {n} bone vertices: {length:0.000} m along the bone ({v.A0:0.000} to {v.A1:0.000}), ") +
                         I($"widest {wide:0.000} m, the narrow way {narrow:0.000} m; slabs (across x front-back / farthest outline radius):{sizes}");
            if (wide < v.WideMin || wide > v.WideMax || narrow < v.NarrowMin || narrow > v.NarrowMax || length < v.LengthMin || length > v.LengthMax)
            {
                Reject(v, fit + I($" (sane: widest {v.WideMin:0.000}-{v.WideMax:0.000}, the narrow way {v.NarrowMin:0.000}-{v.NarrowMax:0.000}, length {v.LengthMin:0.000}-{v.LengthMax:0.000})"));
                return;
            }
            v.Fitted = true;
            Log.Info(LogCategory.Player, "Watch: fitted " + fit, this);
        }

        /// <summary>
        /// Along the volume's bone, in its frame. From local values where the bones are parent and child, so it is
        /// right on a bone hidden at a tiny scale (the skull's while it is off).
        /// </summary>
        private static Vector3 AxisOf(Volume v)
        {
            if (v.ToBone.parent == v.FromBone)
            {
                Vector3 offset = v.ToBone.localPosition; // in the From bone's frame
                if (v.Bone == v.FromBone) return offset;
                if (v.Bone == v.ToBone) return Quaternion.Inverse(v.ToBone.localRotation) * offset;
            }
            return Quaternion.Inverse(v.Bone.rotation) * (v.ToBone.position - v.FromBone.position);
        }

        /// <summary>An empty sector (a gap in the shell, the open front of the pelvis) takes the larger of its nearest filled neighbours.</summary>
        private void FillSectors(float[] radii, int start)
        {
            for (int k = 0; k < Sectors; k++)
            {
                float r = radii[start + k];
                if (float.IsNaN(r))
                {
                    float left = float.NaN, right = float.NaN;
                    for (int step = 1; step < Sectors; step++)
                    {
                        if (float.IsNaN(left)) left = radii[start + (k - step + Sectors) % Sectors];
                        if (float.IsNaN(right)) right = radii[start + (k + step) % Sectors];
                        if (!float.IsNaN(left) && !float.IsNaN(right)) break;
                    }
                    r = float.IsNaN(left) ? (float.IsNaN(right) ? 0f : right) : float.IsNaN(right) ? left : Mathf.Max(left, right);
                }
                _fill[k] = r;
            }
            Array.Copy(_fill, 0, radii, start, Sectors);
        }

        // The watch could not fit a volume: nothing is tested against it, and that is a failure of the watch.
        private void Reject(Volume v, string why)
        {
            v.Rejected = true;
            Log.Warn(LogCategory.Player, $"Watch: no {v.Name} volume, nothing is tested against it: {why}", this);
            SetupFail("no " + v.Name + " volume", "nothing is tested against it: " + why);
        }

        private static float Pct(List<float> sorted, float p) => sorted[Mathf.Clamp(Mathf.RoundToInt(p * (sorted.Count - 1)), 0, sorted.Count - 1)];

        private void PrepareVolumes()
        {
            foreach (Volume v in _volumes)
            {
                v.Live = v.OnPiece = false;
                if (v.Bone == null) continue;
                bool shown = !Hidden(v.Bone);
                if (shown) v.SeenShown = true;
                if (!v.Fitted || _collapsed) continue;
                Transform frame = v.Bone;
                if (!shown)
                {
                    // A part off the body is not there to go into, except one fitted on its piece (the skull lying on
                    // the lid, in his hand, flying back): that is tested where the piece is.
                    frame = v.Piece != null && _body.Pieces != null ? _body.Pieces.GetPiece(v.Piece) : null;
                    if (frame == null) continue;
                    v.OnPiece = true;
                }
                v.Live = true;
                v.Origin = frame.position;
                v.Inverse = Quaternion.Inverse(frame.rotation);
            }
        }

        /// <summary>
        /// Input health, once, the first frame both are on him: how far the ribcage's bottom is above the pelvis's top
        /// along the spine. A band between them (his lumbar spine and the belly before it) is in no volume, and a hand
        /// through it would read clean. In the first fitted run the spine_03 island took the lumbar column too and
        /// reached below the pelvis's top.
        /// </summary>
        private void CheckGap()
        {
            if (_gapChecked || _ribcage == null || _pelvis == null) return;
            if (_ribcage.Rejected || _pelvis.Rejected)
            {
                _gapChecked = true; // their own failures are filed
                return;
            }
            if (!_ribcage.Live || !_pelvis.Live || _ribcage.OnPiece || _pelvis.OnPiece) return;
            _gapChecked = true;
            Vector3 bottom = SlabCentre(_ribcage, _ribcage.A0, 0), top = SlabCentre(_pelvis, _pelvis.A1, _pelvis.Slabs.Length - 1);
            Vector3 up = Quaternion.Inverse(_pelvis.Inverse) * _pelvis.Axis;
            float gap = Vector3.Dot(bottom - top, up);
            string m = I($"the ribcage's bottom is {gap:+0.000;-0.000} m along the spine from the pelvis's top (over 0: a band of his spine in no volume)");
            if (gap <= GapLimit)
            {
                Log.Info(LogCategory.Player, "Watch: " + m, this);
                return;
            }
            Log.Warn(LogCategory.Player, "Watch: " + m, this);
            SetupFail("gap between the ribcage and the pelvis", m);
        }

        private static Vector3 SlabCentre(Volume v, float along, int slab)
        {
            Vector4 s = v.Slabs[slab];
            return v.Origin + Quaternion.Inverse(v.Inverse) * (v.Axis * along + v.Side * s.x + v.Front * s.y);
        }

        /// <summary>How far inside the volume a world point is (m; positive inside, negative roughly its clearance).</summary>
        private static float Depth(Volume v, Vector3 world)
        {
            Vector3 p = v.Inverse * (world - v.Origin);
            float a = Vector3.Dot(p, v.Axis);
            float along = Mathf.Min(a - v.A0, v.A1 - a);
            if (along < -0.1f) return along;
            int count = v.Slabs.Length;
            float f = Mathf.Clamp((a - v.A0) / Mathf.Max(1e-4f, v.A1 - v.A0) * count - 0.5f, 0f, count - 1);
            int i = Mathf.Min((int)f, count - 1), j = Mathf.Min(i + 1, count - 1);
            float t = f - i;
            Vector4 s = Vector4.Lerp(v.Slabs[i], v.Slabs[j], t);
            float x = Vector3.Dot(p, v.Side) - s.x, z = Vector3.Dot(p, v.Front) - s.y;
            float d = Mathf.Sqrt(x * x + z * z);
            float e = Mathf.Sqrt(x * x / (s.z * s.z) + z * z / (s.w * s.w)); // 1 on the ellipse
            float ellipse = e > 1e-5f ? d / e : Mathf.Min(s.z, s.w);          // the ellipse's distance from the centre that way
            // The drawn outline that way, between the two nearest sectors' radii, of both slabs.
            float u = (Mathf.Atan2(z, x) + Mathf.PI) / (2f * Mathf.PI) * Sectors - 0.5f;
            float floor = Mathf.Floor(u);
            int k0 = ((int)floor % Sectors + Sectors) % Sectors, k1 = (k0 + 1) % Sectors;
            float ku = u - floor;
            float ri = Mathf.Lerp(v.Radii[i * Sectors + k0], v.Radii[i * Sectors + k1], ku);
            float rj = Mathf.Lerp(v.Radii[j * Sectors + k0], v.Radii[j * Sectors + k1], ku);
            float edge = Mathf.Max(ellipse, Mathf.Lerp(ri, rj, t));
            return Mathf.Min(edge - d, along);
        }

        private void PlaceProbes(Arm a)
        {
            if (!Hidden(a.Hand)) a.SeenShown = true;
            for (int i = 0; i < a.Probes.Length; i++)
            {
                Probe p = a.Probes[i];
                // A limb off the body is drawn at a tiny scale and collapses into the shoulder or the hip: no false hits.
                bool live = p.A != null && (p.B != null || p.T == 0f) && !Hidden(p.A) && (p.B == null || !Hidden(p.B));
                a.Live[i] = live;
                if (live) a.Points[i] = p.B == null ? p.A.position : p.A.position + p.T * (p.B.position - p.A.position);
            }
        }

        /// <summary>The arm's point deepest in <paramref name="v"/> (depth + the bone's half thickness), -1 at none.</summary>
        private static float DeepestPoint(Arm a, Volume v, out int at)
        {
            float worst = float.NegativeInfinity;
            at = -1;
            Vector3 shoulder = a.Upper.position;
            for (int i = 0; i < a.Probes.Length; i++)
            {
                Probe probe = a.Probes[i];
                if (!a.Live[i] || (probe.Upper && !v.Guarded)) continue;
                // A piece of him off the body is held: the wrist, the palm and the fingers on it are its grip.
                if (v.OnPiece && (probe.Hand || probe.Grip)) continue;
                Vector3 point = a.Points[i];
                // A hand on its own shoulder is contact with the girdle the arm hangs from (a piece off him is not that girdle).
                if (v.Guarded && !v.OnPiece && (point - shoulder).sqrMagnitude < GuardRadius * GuardRadius) continue;
                float d = Depth(v, point) + probe.Radius;
                if (d <= worst) continue;
                worst = d;
                at = i;
            }
            return worst;
        }

        private void CheckSelf(Arm a)
        {
            a.Self = float.NaN;
            a.SelfProbe = a.SelfVolume = -1;
            for (int k = 0; k < _volumes.Length; k++)
            {
                Volume v = _volumes[k];
                if (!v.Live) continue;
                float depth = DeepestPoint(a, v, out int at);
                if (at < 0) continue;
                if (float.IsNaN(a.Self) || depth > a.Self)
                {
                    a.Self = depth;
                    a.SelfProbe = at;
                    a.SelfVolume = k;
                }
                if (depth <= Tolerance) continue;
                a.HitProbe = at;
                a.HitVolume = v;
                a.HitDepth = depth;
                Rule(a.SelfKeys[k], depth, Tolerance, "m", a.SelfText);
            }
        }

        /// <summary>
        /// Input health, once per volume: on the first frame it is on him with no reach and no limb pose on either
        /// arm, the deepest arm point in it. Inside at rest means the volume is too fat, or the clip itself goes in.
        /// </summary>
        private void RestHealth()
        {
            if (!AtRest(_right) || !AtRest(_left)) return;
            foreach (Volume v in _volumes)
            {
                if (!v.Live || v.OnPiece || v.RestChecked) continue;
                v.RestChecked = true;
                float worst = float.NegativeInfinity;
                string where = "no arm point";
                foreach (Arm a in _arms)
                {
                    float d = DeepestPoint(a, v, out int at);
                    if (at < 0 || d <= worst) continue;
                    worst = d;
                    where = a.Side + " " + a.Probes[at].Name;
                }
                string m = I($"Watch: {v.Name} at rest: deepest arm point {where} at {Signed(worst)} m");
                if (worst > 0f) Log.Warn(LogCategory.Player, m + " (inside with no reach: the volume is too fat, or the clip itself goes in)", this);
                else Log.Info(LogCategory.Player, m, this);
            }
        }

        /// <summary>
        /// Who put it there. The target inside him: the plan. The path goal inside, the target clear: the Via curve.
        /// Both clear, the wrist inside: the solver did not get there. Only the upper arm, the elbow or the forearm
        /// inside: where the solver put the elbow. Only the palm or the fingers: the hand's turn.
        /// </summary>
        private string DescribeSelf(Arm a)
        {
            Probe probe = a.Probes[a.HitProbe];
            Volume v = a.HitVolume;
            float w = Weight(a);
            Transform target = a.Reach != null ? a.Reach.Target : null;
            IKEffector effector = a.Effector;
            bool path = effector != null && effector.positionWeight > 0f;
            float targetIn = w > 0f && target != null ? Depth(v, target.position) + WristRadius : float.NaN;
            float goalIn = path ? Depth(v, effector.position) + WristRadius : float.NaN;
            float wristIn = Depth(v, a.Hand.position) + WristRadius;
            float offGoal = path ? Vector3.Distance(a.Hand.position, effector.position) : float.NaN;
            string cause;
            if (!Driven(a)) cause = "the CLIP (nothing drives this arm)";
            else if (targetIn > Tolerance) cause = "the TARGET: the wrist is planned inside him";
            else if (goalIn > Tolerance) cause = "the PATH GOAL: the curve to a clear target runs through him (Via)";
            else if (wristIn > Tolerance) cause = "the SOLVER: target and goal are clear, the wrist did not get there";
            else if (probe.Hand) cause = "the HAND's turn: wrist, goal and target are clear, the palm or the fingers go in (the target rotation)";
            else cause = "the ELBOW: wrist, goal and target are clear, the solver put the arm through him";
            string where = v.OnPiece ? " (on its piece, off his body)" : "";
            return I($"{probe.Name} {a.HitDepth:0.000} m into his {v.Name}{where}, put there by {cause}; ") +
                   I($"wrist target {Signed(targetIn)} m in, path goal {Signed(goalIn)} m in, wrist {Signed(wristIn)} m in and {Plain(offGoal)} m off its goal; ") +
                   I($"reach w {w:0.00}, posW {(effector != null ? effector.positionWeight : 0f):0.00}, rotW {(effector != null ? effector.rotationWeight : 0f):0.00}, ") +
                   I($"pull {(a.Chain != null ? a.Chain.pull : 0f):0.00}; elbow points {a.JutUp:0} deg up, {a.JutVsPole:0} deg off its natural side, bend {a.Bend:0}; ") +
                   I($"spine yaw/pitch/roll {_body.Bend.Yaw:0}/{_body.Bend.Pitch:0}/{_body.Bend.Roll:0}, dip {_body.Dip:0.00}");
        }

        // ------------------------------------------------------------------------------------------ elbows, wrists, reach

        private void BodyFrame()
        {
            // The chest's own frame, from the shoulder joints: it turns with SpineBend and the solver's pull.
            Transform model = _body.Model;
            bool shoulders = _rightShoulder != null && _leftShoulder != null;
            Vector3 across = shoulders ? _rightShoulder.position - _leftShoulder.position : model.right;
            across.y = 0f;
            if (across.sqrMagnitude < 1e-6f) across = new Vector3(model.right.x, 0f, model.right.z);
            _bodyRight = across.sqrMagnitude > 1e-6f ? across.normalized : Vector3.right;
            _bodyForward = Vector3.Cross(_bodyRight, Vector3.up);
            _midline = shoulders ? 0.5f * (_rightShoulder.position + _leftShoulder.position) : _body.ChestPosition;
            _crown = Crown();
        }

        /// <summary>
        /// The top of his skull (world height): over it a hand is overhead. From the fitted skull on the head bone,
        /// which keeps its place and turn while the skull is off (worked out as if shown when it is hidden).
        /// </summary>
        private float Crown()
        {
            if (_head == null) return float.PositiveInfinity;
            BonePieces pieces = _body.Pieces;
            bool shownPose = Hidden(_head) && pieces != null && pieces.Layout != null && pieces.Layout.IndexOf(PlayerBody.HeadBone) >= 0;
            Vector3 head = shownPose ? pieces.ShownPose(PlayerBody.HeadBone).position : _head.position;
            if (_skull != null && _skull.Fitted) return (head + _head.rotation * (_skull.Axis * _skull.A1)).y;
            return head.y + SkullAboveJoint + SkullRadius;
        }

        /// <summary>The drawn arm's numbers, against its rest hinge (S shoulder, E elbow, W wrist).</summary>
        private void Measure(Arm a)
        {
            a.Measured = false;
            if (!a.HasRest || _collapsed || Hidden(a.Upper) || Hidden(a.Hand)) return;
            Vector3 s = a.Upper.position, e = a.Lower.position, w = a.Hand.position;
            Vector3 u = (e - s).normalized, l = (w - e).normalized, chord = (w - s).normalized;
            a.Bend = Vector3.Angle(u, l);
            a.ElbowH = e.y - s.y;
            a.WristH = w.y - s.y;
            a.Elev = Mathf.Asin(Mathf.Clamp(u.y, -1f, 1f)) * Mathf.Rad2Deg;
            // The elbow's jut off the shoulder-wrist line, and the side it should be on.
            Vector3 jut = Vector3.ProjectOnPlane(e - s, chord);
            a.Bent = jut.magnitude > 0.03f;
            a.JutUp = a.Bent ? Mathf.Asin(Mathf.Clamp(jut.normalized.y, -1f, 1f)) * Mathf.Rad2Deg : 0f;
            Vector3 natural = Vector3.ProjectOnPlane(_body.Model.TransformDirection(PoleOf(a)), chord);
            a.JutVsPole = a.Bent && natural.sqrMagnitude > 1e-6f ? Vector3.Angle(jut, natural) : 0f;
            // The hinge as each arm bone carries it: apart about the forearm is a twisted forearm.
            Vector3 n = Vector3.Cross(u, l), hingeU = a.Upper.rotation * a.HingeInUpper, hingeL = a.Lower.rotation * a.HingeInLower;
            a.Hinge = n.sqrMagnitude > 1e-6f ? Vector3.Angle(n, hingeU) : 0f;
            a.ForearmTwist = Vector3.SignedAngle(Vector3.ProjectOnPlane(hingeU, l), Vector3.ProjectOnPlane(hingeL, l), l);
            SwingTwist(Quaternion.Inverse(a.Lower.rotation) * a.Hand.rotation * Quaternion.Inverse(a.WristRest), a.ForearmLocal,
                out a.WristSwing, out a.WristTwist);
            a.Pronation = Pronation(s, e, w, a.Hand, a.Right);
            a.WristBend = a.Fingers != null ? Vector3.Angle(l, a.Fingers.position - w) : float.NaN;
            a.Back = Mathf.Asin(Mathf.Clamp(Vector3.Dot(u, -_bodyForward), -1f, 1f)) * Mathf.Rad2Deg;
            a.Across = -Vector3.Dot(e - _midline, (a.Right ? 1f : -1f) * _bodyRight);
            a.ShoulderPull = Vector3.Distance(s, a.ShoulderBefore);
            a.Measured = true;
        }

        /// <summary>
        /// The palm's roll about the forearm, from the elbow's own plane: a hanging arm bent with the forearm ahead
        /// has the palm toward the body at 0 (mid-prone); the palm turned down reads positive (pronation), up
        /// negative. A straight arm has no plane: NaN.
        /// </summary>
        private static float Pronation(Vector3 shoulder, Vector3 elbow, Vector3 wrist, Transform hand, bool right)
        {
            Vector3 u = elbow - shoulder, l = (wrist - elbow).normalized;
            Vector3 neutral = Vector3.Cross(u, l); // the palm of a mid-prone right forearm; mirrored for the left
            if (!right) neutral = -neutral;
            if (neutral.sqrMagnitude < 1e-6f || Vector3.Angle(u, l) < 10f) return float.NaN;
            Vector3 palm = hand.up; // this rig's hand bone: +X along the fingers, +Y out of the palm, +Z the little-finger edge
            // Pronation turns the palm from the body toward down: with the forearm ahead (+Z), from -X toward -Y, a
            // positive turn about +Z for the right arm (the mirror for the left).
            return Vector3.SignedAngle(Vector3.ProjectOnPlane(neutral, l), Vector3.ProjectOnPlane(palm, l), right ? l : -l);
        }

        private void CheckElbow(Arm a)
        {
            if (!a.Measured) return;
            LimbPose pose = _body.LeftArm;
            if (!a.Right && pose != null && pose.Twist != 0f) return; // put on the wrong way round: it bends wrongly on purpose
            // Driven (a reach, a limb pose): a failure. The animation alone (a sword clip's windup): a note.
            bool driven = Driven(a);
            string[] k = driven ? a.DrivenKeys : a.ClipKeys;
            Func<string> d = a.ElbowText;
            bool overhead = a.Hand.position.y > _crown;
            if (a.WristH < -0.05f) Rule(k[OverShoulder], a.ElbowH, 0.03f, "m", d); // the chicken wing
            // The hand before the face or the chest (under the crown, the wrist not hanging): an elbow lifted over the
            // shoulder is a wing as well (the 31 s flex).
            // A hand on its way up past the face with the elbow just over the shoulder is not: the elbow stays under the wrist.
            if (driven && !overhead && a.WristH >= -0.05f && a.ElbowH > a.WristH - 0.05f) Rule(k[Raised], a.ElbowH, 0.03f, "m", d);
            if (a.Bent && a.Bend > 20f) Rule(k[PointsUp], a.JutUp, overhead ? 60f : 25f, "deg", d);
            if (a.Bent && (a.Reach.Weight > 0.5f || a.Reach.Weight <= 0.02f)) Rule(k[AwayFromSide], a.JutVsPole, 90f, "deg", d);
            if (a.Bend > 10f) Rule(k[BentBackwards], a.Hinge, 120f, "deg", d); // a real elbow overextends by under 10
            // A one-way joint cannot bend about another axis: visibly broken.
            if (a.Bend > 25f && a.Hinge <= 120f) Rule(k[OffHinge], Mathf.Min(a.Hinge, 180f - a.Hinge), 30f, "deg", d);
            // A reach that folds the arm past 130 looks crushed (the 22-25 s hang); the clip keeps the joint's own range.
            Rule(k[OverClosed], a.Bend, driven ? 130f : 150f, "deg", d);
            // Pronation and supination: about 90 each way from mid-prone (the elbow's own plane, not the clip's roll).
            if (!float.IsNaN(a.Pronation)) Rule(k[ForearmTwisted], Mathf.Abs(a.Pronation), 100f, "deg", d);
            Rule(k[WristTwisted], Mathf.Abs(a.WristTwist), 60f, "deg", d);
            if (!float.IsNaN(a.WristBend)) Rule(k[WristBent], a.WristBend, 80f, "deg", d); // from straight, any way (flexion/extension ~75)
            if (Vector3.Dot(a.Hand.position - a.Upper.position, _bodyForward) > 0.1f) Rule(k[ThrownBack], a.Back, 35f, "deg", d);
            Rule(k[AcrossBody], a.Across, 0.02f, "m", d);
        }

        private string DescribeElbow(Arm a)
        {
            var hints = new StringBuilder();
            if (a.JutUp > 25f && Mathf.Abs(a.AnimJutUp - a.JutUp) < 10f) hints.Append(" the clip has the elbow there already;");
            if (a.LimitBendTurn > 30f) hints.Append(" LimitBend snapped the forearm onto Final IK's start-time hinge;");
            if (a.RotW > 0.5f && a.HandVsClip > 45f) hints.Append(" the hand target's rotation turns the elbow's plane;");
            LimbPose pose = _body.LeftArm;
            string limb = !a.Right && pose != null ? I($", limb pose raise/twist/bend {pose.Raise:0}/{pose.Twist:0}/{pose.Bend:0}") : "";
            return I($"elbow {a.ElbowH:+0.000;-0.000} m over the shoulder, wrist {a.WristH:+0.000;-0.000} m, hand {a.Hand.position.y - _crown:+0.000;-0.000} m over the crown; ") +
                   I($"upper arm {a.Elev:0} deg up, bend {a.Bend:0}; ") +
                   I($"elbow points {a.JutUp:0} deg up (the clip before IK: {a.AnimJutUp:0}), {a.JutVsPole:0} deg off its natural side (pole {PoleOf(a):F2}), ") +
                   I($"hinge {a.Hinge:0} deg off the rest hinge, forearm twist {a.ForearmTwist:0}, wrist swing/twist {a.WristSwing:0}/{a.WristTwist:0}, ") +
                   I($"upper arm {a.Back:0} deg behind the chest, elbow {a.Across:+0.000;-0.000} m past the midline; ") +
                   I($"Final IK: rotW {a.RotW:0.00} turns the elbow {a.HandVsClip:0} deg off the clip's, LimitBend turned the forearm {a.LimitBendTurn:0} deg, ") +
                   I($"bend weight {a.BendW:0.00}, the solve moved the shoulder {a.ShoulderPull:0.000} m; reach w {Weight(a):0.00}{limb};") +
                   (hints.Length > 0 ? " likely:" + hints : " likely: the hand target itself (wrist range) or its place");
        }

        /// <summary>
        /// Reach band: during a reach the wrist goal stays 0.62-0.95 of the arm from the shoulder (too close folds
        /// the arm into a chicken wing, too far pulls the body and leaves the piece floating; too far is also taken
        /// from the shoulder before the solve, as a body pulled into the goal hides it); at full weight the hand
        /// arrives within 2 cm.
        /// </summary>
        private void CheckReach(Arm a)
        {
            a.ReachRatio = a.PlanRatio = float.NaN;
            if (a.Reach == null || _collapsed || Hidden(a.Hand)) return;
            Transform target = a.Reach.Target;
            float w = a.Reach.Weight;
            if (target == null || w <= 0f) return;
            Vector3 goal = a.Effector != null ? a.Effector.position : target.position;
            if (a.Length > 1e-3f)
            {
                a.ReachRatio = Vector3.Distance(a.Upper.position, goal) / a.Length;
                a.PlanRatio = Vector3.Distance(a.ShoulderBefore, goal) / a.Length;
            }
            if (w > 0.5f)
            {
                Rule(a.TooClose, a.ReachRatio, 0.5f, "x arm", a.ReachText, below: true);
                // (on the ground, legless, his seat is half a metre under where the clip has it and he leans on his arms: the shoulder
                // before the solve is not where a reach is planned from, and the plan's ratio read 1.3-2.1 arms for hands that were on
                // their goals: Sopa_w1. The shoulder as it is drawn is the measure there.)
                bool crawling = _body != null && _body.Legless;
                Rule(a.TooFar, !crawling && a.PlanRatio > a.ReachRatio ? a.PlanRatio : a.ReachRatio, crawling ? 1f : 0.95f, "x arm", a.ReachText);
            }
            if (w >= 0.99f) Rule(a.OffTarget, Vector3.Distance(a.Hand.position, target.position), 0.02f, "m", a.ReachText);
            // The wrist's bend and the forearm's roll are capped (FullBodyRig.TurnHand): a hand goal past them is missed,
            // and whatever the hand holds is then held by a hand turned off it (the fingers sweep into the skull).
            if (w >= 0.99f) Rule(a.OffTurn, TurnMiss(a), 15f, "deg", a.ReachText);
        }

        /// <summary>The finger curl asked of this hand (its FingerCurl weight).</summary>
        private float CurlWeight(Arm a)
        {
            FingerCurl curl = a.Right ? _body.RightFingers : _body.LeftFingers;
            return curl != null ? curl.Weight : float.NaN;
        }

        /// <summary>
        /// How far the middle finger is curled as drawn (degrees): its last joint's direction off the hand's own
        /// finger line (wrist to knuckle). Straight about 10-20, a fist over 120: what <see cref="CurlWeight"/> asks
        /// should show here, or something after the curl undoes it.
        /// </summary>
        private float Fist(Arm a)
        {
            if (Hidden(a.Hand)) return float.NaN;
            Transform knuckle = _body.Bone(a.Right ? HumanBodyBones.RightMiddleProximal : HumanBodyBones.LeftMiddleProximal);
            Transform middle = _body.Bone(a.Right ? HumanBodyBones.RightMiddleIntermediate : HumanBodyBones.LeftMiddleIntermediate);
            Transform tip = _body.Bone(a.Right ? HumanBodyBones.RightMiddleDistal : HumanBodyBones.LeftMiddleDistal);
            if (knuckle == null || middle == null || tip == null) return float.NaN;
            return Vector3.Angle(knuckle.position - a.Hand.position, tip.position - middle.position);
        }

        private float GoalRoll(Arm a)
        {
            FullBodyRig rig = _body.Rig;
            if (rig == null) return float.NaN;
            FullBodyRig.Hand hand = a.Right ? rig.RightHand : rig.LeftHand;
            return hand != null ? hand.Roll : float.NaN;
        }

        private float TurnMiss(Arm a)
        {
            FullBodyRig rig = _body.Rig;
            if (rig == null) return float.NaN;
            FullBodyRig.Hand hand = a.Right ? rig.RightHand : rig.LeftHand;
            return hand != null ? hand.TurnMiss : float.NaN;
        }

        private string DescribeReach(Arm a)
        {
            Transform target = a.Reach.Target;
            IKEffector effector = a.Effector;
            Vector3 goal = effector != null ? effector.position : target.position;
            float length = Mathf.Max(1e-3f, a.Length);
            float toGoal = Vector3.Distance(a.Upper.position, goal), toTarget = Vector3.Distance(a.Upper.position, target.position);
            return I($"wrist goal {toGoal:0.000} m from the shoulder = {toGoal / length:0.00} of the arm ({a.Length:0.000} m), ") +
                   I($"{Plain(a.PlanRatio)} from the shoulder before the solve, the target {toTarget / length:0.00}; ") +
                   I($"hand {Vector3.Distance(a.Hand.position, target.position):0.000} m off its target, {Vector3.Distance(a.Hand.position, goal):0.000} m off its goal; ") +
                   I($"the solve moved the shoulder {a.ShoulderPull:0.000} m; reach w {a.Reach.Weight:0.00}, along a path {a.Reach.ReachAlongPath}, ") +
                   I($"posW {(effector != null ? effector.positionWeight : 0f):0.00}, pull {(a.Chain != null ? a.Chain.pull : 0f):0.00}; elbow bend {a.Bend:0} deg");
        }

        private static void SwingTwist(Quaternion q, Vector3 axis, out float swing, out float twist)
        {
            if (q.w < 0f) q = new Quaternion(-q.x, -q.y, -q.z, -q.w);
            Vector3 along = Vector3.Project(new Vector3(q.x, q.y, q.z), axis);
            var t = new Quaternion(along.x, along.y, along.z, q.w);
            float m = Mathf.Sqrt(t.x * t.x + t.y * t.y + t.z * t.z + t.w * t.w);
            t = m > 1e-6f ? new Quaternion(t.x / m, t.y / m, t.z / m, t.w / m) : Quaternion.identity;
            twist = 2f * Mathf.Atan2(Vector3.Dot(new Vector3(t.x, t.y, t.z), axis), t.w) * Mathf.Rad2Deg;
            swing = Quaternion.Angle(q * Quaternion.Inverse(t), Quaternion.identity);
        }

        /// <summary>The side the elbow belongs on (character frame, from the shoulder): the reach's pole, mirrored for the left arm.</summary>
        private static Vector3 PoleOf(Arm a)
        {
            Vector3 pole = a.Reach != null && a.Reach.Pole != Vector3.zero ? a.Reach.Pole : DefaultPole;
            return a.Right ? pole : new Vector3(-pole.x, pole.y, pole.z);
        }

        private static float Weight(Arm a) => a != null && a.Reach != null ? a.Reach.Weight : 0f;

        /// <summary>A reach or a limb pose moves the arm (not the animation alone).</summary>
        private bool Driven(Arm a)
        {
            if (Weight(a) > 0.02f) return true;
            LimbPose pose = _body.LeftArm;
            return !a.Right && pose != null && (pose.Raise != 0f || pose.Bend != 0f);
        }

        /// <summary>No reach and no limb pose: the animation's own arm.</summary>
        private bool AtRest(Arm a)
        {
            if (a == null) return true;
            if (Weight(a) > 0f) return false;
            LimbPose pose = _body.LeftArm;
            return a.Right || pose == null || (pose.Raise == 0f && pose.Twist == 0f && pose.Bend == 0f);
        }

        // ------------------------------------------------------------------------------------------ pieces and the world

        // Where each of the three pieces was last frame (a heap's piece waiting its turn to return does not move).
        private readonly Vector3[] _pieceLast = new Vector3[Bones.Length], _pieceRest = new Vector3[Bones.Length];

        private void CheckPieces()
        {
            BonePieces pieces = _body.Pieces;
            if (pieces == null) return;
            for (int b = 0; b < Bones.Length; b++)
            {
                string bone = Bones[b];
                BonePieces.PieceState state = pieces.StateOf(bone);
                Transform piece = pieces.GetPiece(bone);
                Vector3 lastAt = _pieceLast[b];
                if (piece != null) _pieceLast[b] = piece.position;
                if (piece != null && state == BonePieces.PieceState.Loose) _pieceRest[b] = piece.position;
                if (state != BonePieces.PieceState.Held && state != BonePieces.PieceState.Returning) continue;
                if (piece == null) continue;
                // A piece of a heap waiting its turn to fly home (Returning, a stagger before it moves) lies where it came to
                // rest, as a loose piece: physics' rest, not measured (D2_death: the skull 1.3 cm under a tile's drawn top
                // for the half second before it rose, the same spot it lay on all along).
                if (state == BonePieces.PieceState.Returning && pieces.IsCollapsed && (piece.position - lastAt).sqrMagnitude < 1e-6f) continue;
                // ...and its first frames off it (it rises before it goes anywhere): from where it lay until it is 2 cm up.
                if (state == BonePieces.PieceState.Returning && pieces.IsCollapsed && piece.position.y - _pieceRest[b].y < 0.02f &&
                    new Vector2(piece.position.x - _pieceRest[b].x, piece.position.z - _pieceRest[b].z).sqrMagnitude < 0.02f * 0.02f) continue;
                Vector3 socket = pieces.ShownPose(bone).position;
                float envDepth = float.NegativeInfinity;
                Vector3 envPoint = default;
                Collider envHit = null;
                for (int s = 0; s < _pieceVolumes.Length; s++) _pieceDeepest[s] = float.NegativeInfinity;
                piece.GetComponentsInChildren(_filters);
                foreach (MeshFilter filter in _filters)
                {
                    if (filter.sharedMesh == null || !filter.sharedMesh.isReadable) continue; // (a prop riding a held piece whose mesh is not readable, the door's key: its vertices cannot be read, 128 errors in Tam_r1)
                    filter.sharedMesh.GetVertices(_vertices);
                    Transform frame = filter.transform;
                    for (int i = 0; i < _vertices.Count; i += 3)
                    {
                        Vector3 p = frame.TransformPoint(_vertices[i]);
                        if (Ground(p, null, out float depth, out Collider hit) && depth > envDepth)
                        {
                            envDepth = depth;
                            envPoint = p;
                            envHit = hit;
                        }
                        if ((p - socket).sqrMagnitude < SocketGuard * SocketGuard) continue; // pressed into its own socket
                        for (int s = 0; s < _pieceVolumes.Length; s++)
                        {
                            Volume v = _pieceVolumes[s];
                            if (!v.Live) continue;
                            float d = Depth(v, p);
                            if (d <= _pieceDeepest[s]) continue;
                            _pieceDeepest[s] = d;
                            _piecePoint[s] = p;
                        }
                    }
                }
                if (envHit != null) Env(envDepth, state == BonePieces.PieceState.Held ? _heldNames[b] : _returningNames[b], envHit, envPoint);
                for (int s = 0; s < _pieceVolumes.Length; s++)
                {
                    if (!(_pieceDeepest[s] > Tolerance)) continue;
                    _pieceBone = bone;
                    _pieceState = state;
                    _pieceVolume = _pieceVolumes[s];
                    _pieceDepth = _pieceDeepest[s];
                    _pieceSocket = Vector3.Distance(_piecePoint[s], socket);
                    Rule(_pieceKeys[b][s], _pieceDeepest[s], PieceTolerance, "m", _pieceText);
                }
            }
        }

        private string DescribePiece() =>
            I($"{_pieceBone} piece ({_pieceState}) {_pieceDepth:0.000} m into his {_pieceVolume.Name}, at a vertex {_pieceSocket:0.000} m from its socket; ") +
            I($"reach w R {Weight(_right):0.00} L {Weight(_left):0.00}; spine yaw/pitch/roll {_body.Bend.Yaw:0}/{_body.Bend.Pitch:0}/{_body.Bend.Roll:0}, dip {_body.Dip:0.00}");

        private void CheckPoints()
        {
            // In pieces (dead, a heap, rising out of it) his skin is off and his bones are posed on the pieces: a foot's
            // sole worked out from its ankle bone is nowhere drawn (D2_death: 'soles' 5-11 cm in the floor under his heap).
            // The pieces themselves are measured (CheckPieces: held and returning ones).
            if (_collapsed || _player != null && _player.Down) return;
            for (int i = 0; i < _points.Length; i++)
            {
                Transform t = _points[i];
                if (Hidden(t)) continue;
                // A foot is checked at its sole (the ankle bone stands this far above it), not at the bone.
                bool foot = Points[i] == HumanBodyBones.RightFoot || Points[i] == HumanBodyBones.LeftFoot;
                Vector3 p = foot ? t.position - Vector3.up * SoleBelowAnkle : t.position;
                if (Ground(p, null, out float depth, out Collider hit)) Env(depth, _pointNames[i], hit, p);
            }
        }

        private void CheckSkull()
        {
            // His own skull: the hands and fingertips stay out of it (a hand brought to the face, a skull held).
            if (Hidden(_head)) return;
            Vector3 skull = _head.position + _body.transform.up * SkullAboveJoint;
            for (int i = 0; i < _handPoints.Length; i++)
            {
                Transform t = _handPoints[i];
                if (Hidden(t)) continue;
                Record(SkullRadius - Vector3.Distance(t.position, skull), _handPointNames[i], null);
            }
        }

        private void CheckBlade()
        {
            CheckStuckSword();
            CheckArmSword();
            if (!_body.HasSword && !_body.SwordOnArm) return;
            // Going into something on purpose (the stump by the chest).
            if (_player != null && _player.Actions != null && _player.Actions.BladeMeantIn) return;
            Transform blade = _body.HandSword.transform;
            float deepest = float.NegativeInfinity;
            Vector3 at = default;
            Collider into = null;
            for (int i = 1; i <= 4; i++)
            {
                Vector3 p = blade.TransformPoint(0f, 0.89f * i / 4f, 0f);
                if (!Ground(p, _swordBed, out float depth, out Collider hit) || depth <= deepest) continue;
                deepest = depth;
                at = p;
                into = hit;
            }
            if (into != null) Env(deepest, "sword", into, at);
        }

        private string[] _armSwordKeys;
        private float[] _armSwordDeepest;
        private string _armSwordWhat;
        private float _armSwordDepth;
        private Func<string> _armSwordText;

        /// <summary>
        /// The sword in the fist of his right arm, the arm off his shoulder in his left hand (PlayerBody.SwordOnArm): a long thing swinging
        /// beside his legs. Its blade (CheckBlade's four points) goes into none of his own volumes.
        /// </summary>
        private void CheckArmSword()
        {
            if (!_body.SwordOnArm || _collapsed || _body.HandSword == null) return;
            if (_armSwordKeys == null)
            {
                _armSwordKeys = new string[_volumes.Length];
                _armSwordDeepest = new float[_volumes.Length];
                for (int v = 0; v < _volumes.Length; v++) _armSwordKeys[v] = "self sword (on his arm) into " + _volumes[v].Name;
                _armSwordText = () => I($"the sword on his carried arm {_armSwordDepth:0.000} m into his {_armSwordWhat}");
            }
            for (int v = 0; v < _armSwordDeepest.Length; v++) _armSwordDeepest[v] = float.NegativeInfinity;
            Transform blade = _body.HandSword.transform;
            for (int i = 1; i <= 4; i++)
            {
                Vector3 p = blade.TransformPoint(0f, 0.89f * i / 4f, 0f);
                for (int v = 0; v < _volumes.Length; v++)
                {
                    if (_volumes[v].Live) _armSwordDeepest[v] = Mathf.Max(_armSwordDeepest[v], Depth(_volumes[v], p));
                }
            }
            for (int v = 0; v < _volumes.Length; v++)
            {
                if (!(_armSwordDeepest[v] > Tolerance)) continue;
                _armSwordDepth = _armSwordDeepest[v];
                _armSwordWhat = _volumes[v].Name;
                Rule(_armSwordKeys[v], _armSwordDeepest[v], Tolerance, "m", _armSwordText);
            }
        }

        private string[] _stuckKeys;
        private float[] _stuckDeepest;
        private string _stuckWhat;
        private float _stuckDepth;
        private Func<string> _stuckText;

        /// <summary>
        /// The sword out of his hand while he mends a cut limb (PlayerActions.StuckSword: flying out of his hand, standing
        /// in the floor, tossed back): its blade (CheckBlade's four points) goes into nothing of the world on its way (in
        /// the floor where it stands is meant: not tested while Planted) and into none of his own volumes, ever (his legs
        /// and pelvis are right beside it).
        /// </summary>
        private void CheckStuckSword()
        {
            PlantedSword stuck = _player != null && _player.Actions != null ? _player.Actions.StuckSword : null;
            if (stuck == null || !stuck.Shown) return;
            if (_stuckKeys == null)
            {
                _stuckKeys = new string[_volumes.Length];
                _stuckDeepest = new float[_volumes.Length];
                for (int v = 0; v < _volumes.Length; v++) _stuckKeys[v] = "self sword (out of his hand) into " + _volumes[v].Name;
                _stuckText = () => I($"the sword out of his hand {_stuckDepth:0.000} m into his {_stuckWhat}");
            }
            for (int v = 0; v < _stuckDeepest.Length; v++) _stuckDeepest[v] = float.NegativeInfinity;
            Transform blade = stuck.Transform;
            float deepest = float.NegativeInfinity;
            Vector3 at = default;
            Collider into = null;
            for (int i = 1; i <= 4; i++)
            {
                Vector3 p = blade.TransformPoint(0f, PlantedSword.TipLocal * i / 4f, 0f);
                if (!stuck.Planted && Ground(p, null, out float depth, out Collider hit) && depth > deepest)
                {
                    deepest = depth;
                    at = p;
                    into = hit;
                }
                for (int v = 0; v < _volumes.Length; v++)
                {
                    if (_volumes[v].Live) _stuckDeepest[v] = Mathf.Max(_stuckDeepest[v], Depth(_volumes[v], p));
                }
            }
            if (into != null) Env(deepest, "sword (out of his hand)", into, at);
            for (int v = 0; v < _volumes.Length; v++)
            {
                if (!(_stuckDeepest[v] > Tolerance)) continue;
                _stuckDepth = _stuckDeepest[v];
                _stuckWhat = _volumes[v].Name;
                Rule(_stuckKeys[v], _stuckDeepest[v], Tolerance, "m", _stuckText);
            }
        }

        /// <summary>The drawn top under <paramref name="point"/> and how far below it the point is (false: nothing there to hit).</summary>
        private bool Ground(Vector3 point, Collider allowed, out float depth, out Collider hit)
        {
            depth = float.NegativeInfinity;
            hit = null;
            // The nearest thing under it that is the world: another character (its capsule, the bones it lies in) is
            // not, and the ray goes on past it to what it stands on (see Other).
            int count = Physics.RaycastNonAlloc(point + Vector3.up * 0.6f, Vector3.down, _rays, 1.6f, _mask, QueryTriggerInteraction.Ignore);
            int nearest = -1;
            for (int i = 0; i < count; i++)
            {
                // Not something wholly above the point (a ceiling tile within the ray's 0.6 m start: on the chapel's altar step
                // his raised blade came within it, and the ceiling counted as the floor, "0.55 m into Floor_Tile_04").
                if (_rays[i].collider.bounds.min.y > point.y) continue;
                if ((nearest < 0 || _rays[i].distance < _rays[nearest].distance) && !Character(_rays[i].collider)) nearest = i;
            }
            if (nearest < 0) return false;
            RaycastHit h = _rays[nearest];
            if (h.collider == allowed) return false;
            if (!_doors.TryGetValue(h.collider, out bool door))
            {
                door = h.collider.GetComponentInParent<BoneJoursTale.Level.BreakableDoor>() != null;
                _doors[h.collider] = door;
            }
            if (door) return false; // the door is there to be hit
            // Under an overhang, not in it: a ray up from inside a collider finds nothing (its faces look outward), from under the
            // rock it finds the rock's underside (the dog's carried arm under a boulder in the chute, "0.54 m into" it, Hill_r20).
            // (one thing made of several colliders counts as one: the cellar door's bars are a box each, a hand under one crossbar read as in
            // the one below, Kapi_r5)
            if (Physics.Raycast(point, Vector3.up, out RaycastHit over, h.point.y - point.y + 0.01f, _mask, QueryTriggerInteraction.Ignore) &&
                (over.collider == h.collider || over.collider.transform == h.collider.transform)) return false;
            depth = DrawnTop(h) - point.y;
            hit = h.collider;
            return true;
        }

        private void Env(float depth, string what, Collider into, Vector3 point)
        {
            if (depth <= Tolerance)
            {
                Deeper(depth);
                return;
            }
            Record(depth, what, I($"{into.name} (point {point:F3})"));
        }

        private void Record(float depth, string what, string into)
        {
            Deeper(depth);
            if (depth <= Tolerance) return;
            _envWhat = what;
            _envInto = into;
            _envDepth = depth;
            Rule("env " + what, depth, Tolerance, "m", _envText);
            if (depth <= Deepest) return;
            Deepest = depth;
            Where = DescribeEnv();
        }

        private void Deeper(float depth)
        {
            if (float.IsNaN(_frameEnv) || depth > _frameEnv) _frameEnv = depth;
        }

        private string DescribeEnv()
        {
            string rig = "";
            if (_body.Rig != null && _body.Rig.Ik != null)
            {
                IKSolverFullBodyBiped solver = _body.Rig.Ik.solver;
                rig = I($"; hips y {_body.Bone(HumanBodyBones.Hips).position.y:0.000}, right foot effector {solver.rightFootEffector.position:F3} ") +
                      I($"w {solver.rightFootEffector.positionWeight:0.00}, plant {_body.Ik.PlantRight}, dip {_body.Dip:0.000}");
            }
            string step = _autopilot != null ? _autopilot.Step : "";
            string into = _envInto != null ? " into " + _envInto : "";
            return I($"{_envWhat} at {Time.time:0.00}s ({step}), {_envDepth:0.000} m{into} (player at {_body.transform.position:F2} facing {_body.transform.forward:F2}{rig})");
        }

        /// <summary>
        /// The drawn top over the hit point, where it differs from the collider's: a coffin's lid is a mesh above
        /// its collider box, a floor tile's collider sits a little above the stone that is drawn.
        /// </summary>
        private float DrawnTop(RaycastHit hit)
        {
            if (!_drawn.TryGetValue(hit.collider, out Renderer[] renderers))
            {
                renderers = hit.collider.GetComponentsInChildren<Renderer>();
                _drawn[hit.collider] = renderers;
            }
            float top = float.NegativeInfinity;
            bool stale = false;
            foreach (Renderer drawn in renderers)
            {
                if (drawn == null)
                {
                    stale = true; // destroyed since (a prop taken away, a mesh replaced)
                    continue;
                }
                Bounds b = drawn.bounds;
                b.Expand(new Vector3(0.1f, 0f, 0.1f)); // a collider reaches a little past its drawn edge (a tile's seam)
                bool over = hit.point.x >= b.min.x && hit.point.x <= b.max.x && hit.point.z >= b.min.z && hit.point.z <= b.max.z;
                if (over && Mathf.Abs(b.max.y - hit.point.y) < 0.2f) top = Mathf.Max(top, b.max.y);
            }
            if (stale) _drawn[hit.collider] = hit.collider.GetComponentsInChildren<Renderer>();
            return float.IsNegativeInfinity(top) ? hit.point.y : top;
        }

        // ------------------------------------------------------------------------------------------ other characters

        private const string PiecesSuffix = " (bone pieces)"; // the root a BonePieces keeps a body's loose bones in: "<name> (bone pieces)"
        private const float BladeFrom = 0.15f, BladeLength = 0.89f; // the metal PlayerCombat sweeps: from 15% of the way to the tip (+Y)
        private const int BoxSamples = 8;

        /// <summary>
        /// Another character (an enemy skeleton) is not the world: its CharacterController capsule, its hurt volumes (on
        /// the hurtbox layer, out of the mask) and its loose bones are left out of the env rules. The blade and the hands
        /// are measured against its hurt volumes and its loose bones instead (a heap, a limb cut off), as notes: a blade
        /// biting an enemy is what a hit looks like. "contact blade in X after the hit" is how long the blade stays in it
        /// after the hit frame (the hit-stop holds it there); "(no hit)" is the blade in it with no blow landing.
        /// </summary>
        private sealed class Other
        {
            public SkeletonEnemy Enemy;
            public TargetHitboxes Hitboxes;
            public BonePieces Pieces;
            public string[] PieceBones = Array.Empty<string>();
            public string BladeKey, NoHitKey, BonesKey, AfterKey, RightKey, LeftKey, SpacingKey;
            public int TimesHit;
            public float HitAt = float.NegativeInfinity; // video seconds of its last hit (unscaled seconds when nothing records)
            public bool HitOnVideo;
            public int HitFrame = -1;
            public float InSince = float.NaN;            // when the blade's present stay in it began (NaN: not in it)
        }

        private Other[] _others = Array.Empty<Other>();
        private int _targets = -1; // CombatTargets' count when the scene was last searched for others
        private string _ownPieces;
        private readonly Dictionary<Collider, Transform> _owners = new Dictionary<Collider, Transform>();
        private readonly Dictionary<Transform, Collider[]> _pieceColliders = new Dictionary<Transform, Collider[]>();
        private readonly Dictionary<Collider, string> _partNames = new Dictionary<Collider, string>();
        private readonly List<Collider> _loose = new List<Collider>(32);
        private readonly RaycastHit[] _rays = new RaycastHit[16];
        private Func<string> _contactText;
        private Other _contactOther;
        private string _contactWhat;
        private Collider _contactPart;
        private float _contactDepth, _contactAfter;
        private bool _contactBlow, _contactHit;
        // This frame, for the CSV: the blade's and the hands' deepest contact with another character.
        private float _bladeIn = float.NaN, _bladeAfter = float.NaN, _handIn = float.NaN;
        private Collider _bladeInPart, _handInPart;

        /// <summary>The enemies in the scene; searched again whenever one joins or leaves <see cref="CombatTargets"/> (it allocates only then).</summary>
        private void FindOthers()
        {
            _targets = CombatTargets.All.Count;
            var others = new List<Other>(_others);
            foreach (SkeletonEnemy enemy in FindObjectsByType<SkeletonEnemy>(FindObjectsSortMode.None))
            {
                if (others.Exists(o => o.Enemy == enemy)) continue;
                string who = enemy.name;
                var other = new Other
                {
                    Enemy = enemy,
                    Hitboxes = enemy.GetComponentInChildren<TargetHitboxes>(true),
                    Pieces = enemy.GetComponent<BonePieces>(),
                    TimesHit = enemy.TimesHit,
                    BladeKey = $"contact blade into {who}",
                    NoHitKey = $"contact blade into {who} (no hit)",
                    BonesKey = $"contact blade into {who}'s loose bones",
                    AfterKey = $"contact blade in {who} after the hit",
                    RightKey = $"contact R hand into {who}",
                    LeftKey = $"contact L hand into {who}",
                    SpacingKey = $"spacing to {who}",
                };
                BonePieceLayout.Piece[] pieces = other.Pieces != null && other.Pieces.Layout != null ? other.Pieces.Layout.Pieces : null;
                if (pieces != null)
                {
                    other.PieceBones = new string[pieces.Length];
                    for (int i = 0; i < pieces.Length; i++) other.PieceBones[i] = pieces[i].Bone;
                }
                others.Add(other);
            }
            _others = others.ToArray();
        }

        /// <summary>Whether <paramref name="c"/> belongs to another character, not the world (see <see cref="Other"/>).</summary>
        private bool Character(Collider c)
        {
            if (!_owners.TryGetValue(c, out Transform owner))
            {
                var enemy = c.GetComponentInParent<SkeletonEnemy>();
                if (enemy != null) owner = enemy.transform;
                else if (c is CharacterController) owner = c.transform;
                else
                {
                    // A loose bone (or a dropped prop) of another body: its BonePieces keeps them in a root of their own.
                    Transform root = c.transform.root;
                    string rootName = root.name;
                    if (rootName.EndsWith(PiecesSuffix, StringComparison.Ordinal) && rootName != _ownPieces) owner = root;
                }
                _owners[c] = owner;
            }
            return owner != null;
        }

        // Root to root (flat) to the nearest standing enemy this frame, for the CSV; under this a note (both keep
        // PlayerCombat.BodySpacing, 1.0 m: QA_Fight1's killing blow walked in from 0.84 m, QA_Enc2's guard rose at 0.82 m).
        private const float SpacingNote = 0.95f;
        private float _foeGap = float.NaN;
        private string _foeName = "";

        /// <summary>How far his root is from <paramref name="o"/>'s (flat): the nearest for the CSV, a note when under <see cref="SpacingNote"/>.</summary>
        private void CheckSpacing(Other o)
        {
            if (_player == null || _collapsed) return;
            Vector3 to = o.Enemy.transform.position - _player.transform.position;
            to.y = 0f;
            float gap = to.magnitude;
            if (float.IsNaN(_foeGap) || gap < _foeGap)
            {
                _foeGap = gap;
                _foeName = o.Enemy.name;
            }
            if (_player.Mode != PlayerController.State.Standing || gap >= SpacingNote) return; // (the text allocates: only when it is filed)
            float ahead = Vector3.Angle(Vector3.ProjectOnPlane(_player.transform.forward, Vector3.up), to);
            Rule(o.SpacingKey, gap, SpacingNote, "m", () =>
                I($"his root {gap:0.000} m from {o.Enemy.name}'s, flat (both keep {PlayerCombat.BodySpacing:0.00}), it {ahead:0} deg off his facing; ") +
                I($"he {(_player.Combat != null && _player.Combat.Swinging ? "swinging" : _player.Combat != null && _player.Combat.Blocking ? "guarding" : "not swinging")}, state {StateName()}; its mind {o.Enemy.MindName}"),
                below: true, counts: false);
        }

        private void CheckOthers()
        {
            _bladeIn = _bladeAfter = _handIn = float.NaN;
            _bladeInPart = _handInPart = null;
            _foeGap = float.NaN;
            _foeName = "";
            if (CombatTargets.All.Count != _targets) FindOthers();
            if (_others.Length == 0) return;
            bool onVideo = RecordingClock.Recording;
            float now = onVideo ? RecordingClock.VideoTime : Time.unscaledTime;
            bool sword = (_body.HasSword || _body.SwordOnArm) && !_collapsed;
            Vector3 hilt = default, tip = default;
            if (sword)
            {
                Transform blade = _body.HandSword.transform;
                hilt = blade.TransformPoint(0f, BladeFrom * BladeLength, 0f);
                tip = blade.TransformPoint(0f, BladeLength, 0f);
            }
            foreach (Other o in _others)
            {
                if (o.Enemy == null) continue;
                if (o.Enemy.TimesHit != o.TimesHit)
                {
                    // A blow landed on it this frame (the player's sweep runs before the watch).
                    o.TimesHit = o.Enemy.TimesHit;
                    o.HitAt = now;
                    o.HitOnVideo = onVideo;
                    o.HitFrame = Time.frameCount;
                }
                // Its hurt volumes are on while it stands (off: a heap of bones, dormant or dead); the pieces off its
                // body (a heap, or a limb cut off) are its loose bones.
                IReadOnlyList<Collider> volumes = Standing(o) ? o.Hitboxes.Colliders : null;
                if (volumes != null && o.Enemy.Alive) CheckSpacing(o);
                List<Collider> loose = LooseBones(o);
                float depth = float.NegativeInfinity;
                Collider part = null;
                if (sword && volumes != null) depth = Into(volumes, hilt, tip, 0f, out part);
                if (depth > 0f)
                {
                    if (float.IsNaN(o.InSince)) o.InSince = now;
                    // The blow that put it there: the sweep can file it a frame before the drawn blade is in.
                    bool hit = o.HitOnVideo == onVideo && o.HitAt >= o.InSince - EpisodeGap;
                    float after = hit ? now - o.HitAt : float.NaN;
                    Contact(o, "blade", part, depth, after, true, hit);
                    BladeRow(depth, part, after);
                    Rule(hit ? o.BladeKey : o.NoHitKey, depth, 0f, "m", _contactText, counts: false);
                    if (hit) Rule(o.AfterKey, after, 0f, "s", _contactText, counts: false);
                }
                else
                {
                    o.InSince = float.NaN;
                }
                if (sword && loose.Count > 0)
                {
                    float bones = Into(loose, hilt, tip, 0f, out Collider piece);
                    if (bones > 0f)
                    {
                        Contact(o, "blade", piece, bones, float.NaN, false, false);
                        BladeRow(bones, piece, float.NaN);
                        Rule(o.BonesKey, bones, 0f, "m", _contactText, counts: false);
                    }
                }
                if (volumes == null && loose.Count == 0) continue;
                foreach (Arm a in _arms) HandContact(o, a, volumes, loose);
            }
        }

        private void BladeRow(float depth, Collider part, float after)
        {
            if (!float.IsNaN(_bladeIn) && depth <= _bladeIn) return;
            _bladeIn = depth;
            _bladeInPart = part;
            _bladeAfter = after;
        }

        /// <summary>The wrist, the palm and the fingertips of <paramref name="a"/> in <paramref name="o"/> (the bone's half thickness counted).</summary>
        private void HandContact(Other o, Arm a, IReadOnlyList<Collider> volumes, List<Collider> loose)
        {
            float deepest = float.NegativeInfinity;
            Collider at = null;
            for (int i = 0; i < a.Probes.Length; i++)
            {
                Probe p = a.Probes[i];
                if (!a.Live[i] || !(p.Hand || p.Grip)) continue;
                for (int set = 0; set < 2; set++)
                {
                    IReadOnlyList<Collider> into = set == 0 ? volumes : loose;
                    if (into == null || into.Count == 0) continue;
                    float d = Into(into, a.Points[i], a.Points[i], p.Radius, out Collider part);
                    if (d <= deepest) continue;
                    deepest = d;
                    at = part;
                }
            }
            if (!(deepest > 0f)) return;
            Contact(o, a.Right ? "R hand" : "L hand", at, deepest, float.NaN, false, false);
            if (float.IsNaN(_handIn) || deepest > _handIn)
            {
                _handIn = deepest;
                _handInPart = at;
            }
            Rule(a.Right ? o.RightKey : o.LeftKey, deepest, 0f, "m", _contactText, counts: false);
        }

        private static bool Standing(Other o)
        {
            if (o.Hitboxes == null) return false;
            IReadOnlyList<Collider> volumes = o.Hitboxes.Colliders;
            for (int i = 0; i < volumes.Count; i++)
            {
                if (volumes[i] != null && volumes[i].enabled) return true;
            }
            return false;
        }

        /// <summary>The colliders of <paramref name="o"/>'s pieces that are off its body this frame (a heap, a limb cut off; a reused list).</summary>
        private List<Collider> LooseBones(Other o)
        {
            _loose.Clear();
            if (o.Pieces == null || !o.Pieces.AnyDetached) return _loose;
            foreach (string bone in o.PieceBones)
            {
                Transform piece = o.Pieces.GetPiece(bone);
                if (piece == null || !piece.gameObject.activeInHierarchy) continue;
                if (!_pieceColliders.TryGetValue(piece, out Collider[] colliders))
                {
                    colliders = piece.GetComponents<Collider>();
                    _pieceColliders[piece] = colliders;
                }
                foreach (Collider c in colliders)
                {
                    if (c != null && c.enabled) _loose.Add(c);
                }
            }
            return _loose;
        }

        /// <summary>
        /// How deep the segment a-b (a point when they are the same; <paramref name="radius"/> its half thickness) is in
        /// the deepest of <paramref name="volumes"/> (m; negative: clear of them by about that much).
        /// </summary>
        private static float Into(IReadOnlyList<Collider> volumes, Vector3 a, Vector3 b, float radius, out Collider part)
        {
            float deepest = float.NegativeInfinity;
            part = null;
            for (int i = 0; i < volumes.Count; i++)
            {
                Collider c = volumes[i];
                if (c == null || !c.enabled) continue;
                float d = SegmentDepth(c, a, b) + radius;
                if (d <= deepest) continue;
                deepest = d;
                part = c;
            }
            return deepest;
        }

        /// <summary>How deep the segment a-b reaches into a capsule, a sphere or a box (m; negative: clear of it by about that much).</summary>
        private static float SegmentDepth(Collider c, Vector3 a, Vector3 b)
        {
            Transform t = c.transform;
            Vector3 s = t.lossyScale;
            s = new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
            switch (c)
            {
                case CapsuleCollider capsule:
                {
                    int axis = capsule.direction;
                    float along = axis == 0 ? s.x : axis == 1 ? s.y : s.z;
                    float across = axis == 0 ? Mathf.Max(s.y, s.z) : axis == 1 ? Mathf.Max(s.x, s.z) : Mathf.Max(s.x, s.y);
                    float r = capsule.radius * across;
                    float half = Mathf.Max(0f, capsule.height * along * 0.5f - r);
                    Vector3 way = t.rotation * (axis == 0 ? Vector3.right : axis == 1 ? Vector3.up : Vector3.forward);
                    Vector3 centre = t.TransformPoint(capsule.center);
                    return r - Mathf.Sqrt(SegmentGap(a, b, centre - way * half, centre + way * half));
                }
                case SphereCollider sphere:
                {
                    Vector3 centre = t.TransformPoint(sphere.center);
                    return sphere.radius * Mathf.Max(s.x, Mathf.Max(s.y, s.z)) - Mathf.Sqrt(SegmentGap(a, b, centre, centre));
                }
                case BoxCollider box:
                {
                    // Sampled along the segment: the deepest sample's depth under the box's nearest face.
                    Vector3 half = Vector3.Scale(box.size * 0.5f, s);
                    float deepest = float.NegativeInfinity;
                    for (int i = 0; i <= BoxSamples; i++)
                    {
                        Vector3 p = Vector3.Scale(t.InverseTransformPoint(Vector3.Lerp(a, b, i / (float)BoxSamples)) - box.center, s);
                        deepest = Mathf.Max(deepest, Mathf.Min(half.x - Mathf.Abs(p.x), Mathf.Min(half.y - Mathf.Abs(p.y), half.z - Mathf.Abs(p.z))));
                    }
                    return deepest;
                }
            }
            return float.NegativeInfinity;
        }

        /// <summary>The squared distance between the segments p1-q1 and p2-q2 (Ericson, Real-Time Collision Detection 5.1.9).</summary>
        private static float SegmentGap(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
        {
            Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
            float s, t;
            if (a <= 1e-8f && e <= 1e-8f) return r.sqrMagnitude;
            if (a <= 1e-8f)
            {
                s = 0f;
                t = Mathf.Clamp01(f / e);
            }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e <= 1e-8f)
                {
                    t = 0f;
                    s = Mathf.Clamp01(-c / a);
                }
                else
                {
                    float b = Vector3.Dot(d1, d2), denom = a * e - b * b;
                    s = denom > 1e-8f ? Mathf.Clamp01((b * f - c * e) / denom) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f)
                    {
                        t = 0f;
                        s = Mathf.Clamp01(-c / a);
                    }
                    else if (t > 1f)
                    {
                        t = 1f;
                        s = Mathf.Clamp01((b - c) / a);
                    }
                }
            }
            return (p1 + d1 * s - (p2 + d2 * t)).sqrMagnitude;
        }

        /// <summary>What the next description tells; <paramref name="blow"/>: the blade in its hurt volumes (was a blow behind it?).</summary>
        private void Contact(Other o, string what, Collider part, float depth, float after, bool blow, bool hit)
        {
            _contactOther = o;
            _contactWhat = what;
            _contactPart = part;
            _contactDepth = depth;
            _contactAfter = after;
            _contactBlow = blow;
            _contactHit = hit;
        }

        private string DescribeContact()
        {
            Other o = _contactOther;
            Transform bone = _contactPart != null ? _contactPart.transform.parent : null;
            string at = o.HitOnVideo ? "video" : "unscaled";
            string blow = !_contactBlow ? ""
                : _contactHit ? I($"; in {_contactAfter:0.000} s after the hit at {at} {o.HitAt:0.00}s (frame {o.HitFrame}, hit {o.TimesHit} on it)")
                : o.HitFrame >= 0 ? I($"; no blow of its own (its last hit at {at} {o.HitAt:0.00}s)") : "; no blow of its own (never hit)";
            return I($"{_contactWhat} {_contactDepth:0.000} m into {o.Enemy.name}'s {(_contactPart != null ? _contactPart.name : "?")} (on {(bone != null ? bone.name : "?")}){blow}; ") +
                   I($"hit-stop {(HitStop.Active ? "on" : "off")}, time scale {Time.timeScale:0.00}, its mind {o.Enemy.MindName}, health {o.Enemy.Health:0}");
        }

        private string PartName(Collider c)
        {
            if (c == null) return "";
            if (!_partNames.TryGetValue(c, out string label))
            {
                label = c.name;
                _partNames[c] = label;
            }
            return label;
        }

        // ------------------------------------------------------------------------------------------ sword, bone drift

        /// <summary>
        /// A carried blade points ahead: blade . his flat forward over 0.2 (about 78 degrees off it at most) in Stand
        /// and Locomotion, so a dagger grip hanging straight down fails too. The flourish, the stab and the heavy blows
        /// turn it on purpose; a reverse grip while the right hand reaches (pulling the sword out, the arm going down)
        /// is a note, and so is <see cref="PlayerBody.ReverseGrip"/> for <see cref="ReverseGripGrace"/> after that reach
        /// lets go (the frame or two before the flourish is asked for). A blade backwards with the grip off (the weapon
        /// socket back at the rig's own value, a dagger grip, or the hand turned), or with it left on longer, fails.
        /// </summary>
        private void CheckSword()
        {
            _swordAngle = _swordAhead = float.NaN;
            bool reaching = Weight(_right) > 0.02f;
            if (reaching) _rightReachAt = Time.time; // before the returns: the reach takes the hilt before the hand sword is on
            if (!_body.HasSword || _collapsed) return;
            Vector3 blade = _body.HandSword.transform.up; // the blade runs hilt to tip along +Y
            Vector3 forward = Vector3.ProjectOnPlane(_body.Model.forward, Vector3.up);
            if (forward.sqrMagnitude < 1e-6f) return;
            _swordAngle = Vector3.Angle(blade, _body.Model.forward);
            _swordAhead = Vector3.Dot(blade, forward.normalized);
            if (SwordClipPlaying() || !CarryState()) return;
            if (reaching) Rule(SwordReachingKey, _swordAhead, SwordAhead, "dot", _swordText, below: true, counts: false);
            else if (_body.ReverseGrip > 0f && Time.time - _rightReachAt < ReverseGripGrace)
                Rule(SwordReverseKey, _swordAhead, SwordAhead, "dot", _swordText, below: true, counts: false);
            else Rule(SwordKey, _swordAhead, SwordAhead, "dot", _swordText, below: true);
        }

        private string DescribeSword()
        {
            Vector3 blade = _body.HandSword.transform.up;
            return I($"blade {_swordAhead:0.00} along his forward ({_swordAngle:0} deg off it), {Vector3.Angle(blade, Vector3.up):0} deg off up (blade {blade:F2}); ") +
                   I($"right reach w {Weight(_right):0.00} (last over 0.02 {Mathf.Min(Time.time - _rightReachAt, 9999f):0.00}s ago); ") +
                   I($"reverse grip {_body.ReverseGrip:0.00}, the sword {SwordOffHold():0} deg off the clips' hold in his fist");
        }

        /// <summary>
        /// How far the sword sits in his fist from the sword clips' hold: the weapon socket's (prop_r) turn. The reverse
        /// grip puts it near 171 on purpose; with the grip off, a blade backwards near 171 is the socket (a clip or Write
        /// Defaults writing prop_r), near 0 the hand itself.
        /// </summary>
        private float SwordOffHold()
        {
            Quaternion inHand = Quaternion.Inverse(_body.Bone(HumanBodyBones.RightHand).rotation) * _body.HandSword.transform.rotation;
            return Quaternion.Angle(inHand, _body.SwordInHand(reverse: false).rotation);
        }

        private bool SwordClipPlaying()
        {
            Animator animator = _body.Animator;
            if (animator == null || !animator.isActiveAndEnabled || animator.runtimeAnimatorController == null) return false;
            if (Array.IndexOf(SwordHashes, animator.GetCurrentAnimatorStateInfo(0).shortNameHash) >= 0) return true;
            return animator.IsInTransition(0) && Array.IndexOf(SwordHashes, animator.GetNextAnimatorStateInfo(0).shortNameHash) >= 0;
        }

        /// <summary>Stand or Locomotion, and not crossfading into anything else.</summary>
        private bool CarryState()
        {
            Animator animator = _body.Animator;
            if (animator == null || !animator.isActiveAndEnabled || animator.runtimeAnimatorController == null) return false;
            if (Array.IndexOf(CarryHashes, animator.GetCurrentAnimatorStateInfo(0).shortNameHash) < 0) return false;
            return !animator.IsInTransition(0) || Array.IndexOf(CarryHashes, animator.GetNextAnimatorStateInfo(0).shortNameHash) >= 0;
        }

        /// <summary>
        /// The position bones' offsets from their rest, as Final IK reads them (what the last solve left there, carried
        /// into this one: a build-up if it grows) and as drawn after this frame's solve. During a reach the solver
        /// moves the upper arm and thigh nodes on purpose: a note. Still off with every reach let go a while: a failure.
        /// </summary>
        private void CheckDrift()
        {
            _driftMax = _driftDrawnMax = float.NaN;
            _driftMaxAt = -1;
            if (Weight(_right) > 0f || Weight(_left) > 0f) _lastReach = Time.time;
            if (_collapsed) return;
            bool settled = Time.time - _lastReach >= SettleTime;
            for (int i = 0; i < _driftBones.Length; i++)
            {
                Transform t = _driftBones[i];
                if (Hidden(t))
                {
                    _driftDrawn[i] = float.NaN;
                    continue;
                }
                float drawn = (t.localPosition - _driftRest[i]).magnitude;
                _driftDrawn[i] = drawn;
                if (float.IsNaN(_driftDrawnMax) || drawn > _driftDrawnMax) _driftDrawnMax = drawn;
                float carried = _driftCarried[i];
                if (float.IsNaN(carried)) continue;
                if (float.IsNaN(_driftMax) || carried > _driftMax)
                {
                    _driftMax = carried;
                    _driftMaxAt = i;
                }
                if (carried <= DriftLimit) continue;
                _driftAt = i;
                Rule(_driftKeys[i], carried, DriftLimit, "m", _driftText, counts: false);
                // Nothing puts it back: it builds up.
                if (settled) Rule(_driftSettledKeys[i], carried, DriftLimit, "m", _driftText);
            }
        }

        /// <summary>
        /// A pose that snaps for a frame or two and back, which no clearance rule sees when nothing meets anything:
        /// the head flying against the hips. The dump tells the look-at (the read pose already folded) from Final IK.
        /// </summary>
        private void CheckPop()
        {
            _popSpeed = float.NaN;
            Transform hips = _body.Bone(HumanBodyBones.Hips);
            if (_collapsed || _head == null || hips == null || Hidden(_head) || Time.deltaTime <= 0f)
            {
                _hasHeadRel = false;
                return;
            }
            Vector3 rel = Quaternion.Inverse(_body.Model.rotation) * (_head.position - hips.position);
            if (_hasHeadRel)
            {
                _popSpeed = (rel - _headRel).magnitude / Time.deltaTime;
                // (the skull burst's snap is as fast as that on purpose)
                SkullBurst burst = _player != null ? _player.SkullBurst : null;
                if (burst == null || !burst.Winding && !burst.Away) Rule(PopKey, _popSpeed, PopSpeed, "m/s", _popText);
            }
            _headRel = rel;
            _hasHeadRel = true;
        }

        /// <summary>The crown against the picture's top and sides, through the camera the take is rendered from.</summary>
        private void CheckFrame()
        {
            Camera camera = Camera.main;
            if (camera == null || _collapsed || _head == null || Hidden(_head) || float.IsInfinity(_crown)) return;
            Vector3 head = _head.position;
            _crownView = camera.WorldToViewportPoint(new Vector3(head.x, _crown, head.z));
            if (_crownView.z <= 0f) return; // behind the lens: a picture not of him
            // Wholly out of the picture, his hips too: a shot of someone else (the guard nailing the poster up), not of him cut at its edge.
            Transform hips = _body.Bone(HumanBodyBones.Hips);
            if (hips != null)
            {
                Vector3 h = camera.WorldToViewportPoint(hips.position);
                bool crownOut = _crownView.x < 0f || _crownView.x > 1f || _crownView.y > 1f;
                if (crownOut && (h.z <= 0f || h.x < 0f || h.x > 1f || h.y < 0f || h.y > 1f)) return;
            }
            float edge = Mathf.Max(_crownView.y, Mathf.Max(_crownView.x, 1f - _crownView.x));
            Rule(FrameKey, edge, FrameEdge, "x frame", _frameText);
        }

        private string DescribeFrame() =>
            I($"crown at {_crownView.x:0.000}, {_crownView.y:0.000} of the picture ({Camera.main?.name}), {_crownView.z:0.00} m from the lens");

        private string DescribePop()
        {
            BodyIK ik = _body.Ik;
            return I($"head {_headRel.y:0.000} m over the hips, {_headRel.z:0.000} ahead; as Final IK read it {_headPreY:0.000} m high, ") +
                   I($"drawn {_head.position.y:0.000} (a fold in both is the look-at's or the clip's); ") +
                   (ik != null ? I($"look weight {ik.LookWeight:0.00}, close {ik.LookClose:0.00}, target {ik.LookTarget.x:0.000} {ik.LookTarget.y:0.000} {ik.LookTarget.z:0.000}") : "no look-at");
        }

        private string DescribeDrift()
        {
            Transform t = _driftBones[_driftAt];
            return I($"{t.name} is {_driftCarried[_driftAt]:0.0000} m off its rest offset from its parent when Final IK reads the pose ") +
                   I($"({_driftDrawn[_driftAt]:0.0000} m after the solve); local {t.localPosition:F4}, rest (at the watch's start) {_driftRest[_driftAt]:F4}; ") +
                   I($"reach w R {Weight(_right):0.00} L {Weight(_left):0.00}, every reach off for {Mathf.Min(Time.time - _lastReach, 9999f):0.00}s");
        }

        // ------------------------------------------------------------------------------------------ report

        /// <summary>
        /// Files <paramref name="value"/> under <paramref name="key"/> when it is past <paramref name="limit"/> (above it,
        /// or below it for a floor). Each kind keeps its worst value with <paramref name="what"/> at that frame, its
        /// frame count and its episodes (a gap of <see cref="EpisodeGap"/> starts a new one). A kind that does not
        /// count (<paramref name="counts"/> false, or a "clip ..." key) is a note. NaN is never a failure. An empty
        /// <paramref name="unit"/> marks the watch's own failure, which its caller logs.
        /// </summary>
        private void Rule(string key, float value, float limit, string unit, Func<string> what, bool below = false, bool counts = true)
        {
            if (below ? !(value < limit) : !(value > limit)) return;
            bool created = !_worst.TryGetValue(key, out Worst w);
            if (created)
            {
                w = new Worst
                {
                    Key = key, Unit = unit, Limit = limit, Below = below,
                    Counts = counts && !key.StartsWith("clip ", StringComparison.Ordinal),
                };
                _worst.Add(key, w);
            }
            int frame = Time.frameCount;
            bool onVideo = RecordingClock.Recording;
            float now = onVideo ? RecordingClock.VideoTime : Time.time;
            w.Hit(frame, now, onVideo);
            List<string> hits = w.Counts ? _frameFails : _frameNotes;
            if (!hits.Contains(key)) hits.Add(key);
            if (!w.Worse(value)) return;
            w.Value = value;
            w.GameTime = Time.time;
            w.WorstTime = now;
            w.WorstOnVideo = onVideo;
            w.WorstFrame = frame;
            w.WorstVideoFrame = RecordingClock.VideoFrame;
            w.What = what() + Context();
            if (!created || unit.Length == 0) return;
            // The first frame of a kind: the full dump now, as it happens.
            string line = I($"Watch: {(w.Counts ? "FAIL" : "note")} {key} from {(onVideo ? "video" : "game")} {now:0.00}s: ") +
                          I($"{Amount(value, unit)} {unit} ({(below ? "min" : "max")} {Amount(limit, unit)}); {w.What}");
            if (!w.Counts)
            {
                Log.Info(LogCategory.Player, line, this);
                return;
            }
            Log.Warn(LogCategory.Player, line, this);
            if (BreakOnFirst && !RecordingClock.Recording) Debug.Break(); // never in a recorded run: it would freeze the take
        }

        /// <summary>A failure of the watch itself (a volume it could not fit, a hook that threw): counted, so a blind watch never reads clean.</summary>
        private void SetupFail(string what, string why) => Rule("watch: " + what, 1f, 0f, "", () => why);

        /// <summary>Where the run is, for every description: the video frame, the action's phase, the autopilot's step, the clip.</summary>
        private string Context()
        {
            string video = RecordingClock.Recording ? I($"video frame {RecordingClock.VideoFrame}, ") : "";
            return I($" [{video}frame {Time.frameCount}, game {Time.time:0.000}s, phase '{Phase()}', step '{(_autopilot != null ? _autopilot.Step : "")}', state {StateName()}]");
        }

        /// <summary>
        /// One line per kind, failures first (the watch's own first, then the furthest past its limit): its worst
        /// value, at video time (game time when nothing was recording), its frames and episodes as video windows ("g"
        /// before a window: game seconds) and the description of its worst frame. Then the failures' timeline, one
        /// "timeline" line per stretch with every kind failing in it. "clean" when nothing failed.
        /// </summary>
        public string Report()
        {
            if (_worst.Count == 0) return "clean";
            var kinds = new List<Worst>(_worst.Values);
            kinds.Sort((x, y) => x.Counts != y.Counts ? (x.Counts ? -1 : 1) : y.Severity.CompareTo(x.Severity));
            var text = new StringBuilder();
            if (Clean) text.Append(I($"clean ({kinds.Count} note(s))"));
            foreach (Worst w in kinds)
            {
                if (text.Length > 0) text.Append('\n');
                text.Append(w.Line());
            }
            Timeline(kinds, text);
            return text.ToString();
        }

        /// <summary>
        /// The failing kinds' episodes in time order, those closer than <see cref="EpisodeGap"/> merged: each stretch
        /// with every kind failing in it, so the windows line up with a list of video seconds. Game-time stretches (no
        /// recording) come first.
        /// </summary>
        internal static void Timeline(List<Worst> kinds, StringBuilder text)
        {
            var spans = new List<Span>();
            foreach (Worst w in kinds)
            {
                if (w.Counts && w.Unit.Length > 0) spans.AddRange(w.Spans); // the watch's own failures have no time span
            }
            if (spans.Count == 0) return;
            spans.Sort((x, y) => x.OnVideo != y.OnVideo ? (x.OnVideo ? 1 : -1) : x.Start.CompareTo(y.Start));
            var keys = new List<string>();
            Span run = spans[0];
            keys.Add(run.Key);
            for (int i = 1; i <= spans.Count; i++)
            {
                if (i < spans.Count)
                {
                    Span s = spans[i];
                    if (s.OnVideo == run.OnVideo && s.Start <= run.End + EpisodeGap)
                    {
                        run.End = Mathf.Max(run.End, s.End);
                        if (!keys.Contains(s.Key)) keys.Add(s.Key);
                        continue;
                    }
                }
                text.Append('\n').Append(I($"timeline {Window(run)} ({run.End - run.Start:0.00} s): ")).Append(string.Join(", ", keys));
                if (i == spans.Count) break;
                run = spans[i];
                keys.Clear();
                keys.Add(run.Key);
            }
        }

        // Video seconds; "g" marks game seconds (nothing was recording then).
        private static string Window(Span s) => (s.OnVideo ? "" : "g") + I($"{s.Start:0.00}-{s.End:0.00}");

        // ------------------------------------------------------------------------------------------ CSV

        private void OpenCsv()
        {
            try
            {
                string folder = Path.GetFullPath("Recordings/_Temp");
                Directory.CreateDirectory(folder);
                CsvPath = Path.Combine(folder, "Watch_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".csv");
                _csv = new StreamWriter(CsvPath, false, new UTF8Encoding(false));
                var header = new StringBuilder("vframe,vtime,frame,time,timescale,phase,step,state,mode,dip,yaw,pitch,roll");
                foreach (string side in new[] { "R", "L" })
                {
                    foreach (string column in ArmColumns) header.Append(',').Append(side).Append('_').Append(column);
                }
                header.Append(",env,sword_deg,sword_ahead,drift,drift_bone,drift_drawn,fails,notes,hopping,hips_y,head_y,rfoot_y,lfoot_y,head_pre_y,look_w,look_close,head_speed");
                header.Append(",cam_x,cam_y,cam_z,cam_yaw,cam_pitch,cam_from_pivot,rig_side,rig_drop,rig_arm,rig_headroom,rig_pitch,rig_action");
                header.Append(",blade_in,blade_in_where,blade_after,hand_in,hand_in_where");
                header.Append(",root_x,root_z,root_yaw,foe_gap,foe,lock");
                header.Append(",scatter");
                foreach (string limb in new[] { "arm", "leg" })
                {
                    foreach (string column in LimbColumns) header.Append(',').Append(limb).Append('_').Append(column);
                }
                _csv.WriteLine(header.ToString());
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Log.Warn(LogCategory.Player, "Watch: no CSV: " + e.Message, this);
                _csv = null;
                CsvPath = null;
            }
        }

        /// <summary>
        /// The end of a run: files the watch's own set-up failures (a volume whose bones were drawn but that never
        /// fitted, an arm that never got its rest hinge), then flushes and closes the per-frame CSV. The watch goes on
        /// measuring for the report, but the CSV is not reopened: a new run takes a new watch.
        /// </summary>
        public void Finish()
        {
            Audit();
            if (_csv == null) return;
            try
            {
                _csv.Flush();
                _csv.Dispose();
            }
            catch (IOException e)
            {
                Log.Warn(LogCategory.Player, "Watch: closing the CSV failed: " + e.Message, this);
            }
            _csv = null;
            Log.Info(LogCategory.Player, I($"Watch: {_rows} frames in {CsvPath}"), this);
        }

        private void Audit()
        {
            if (_audited || _body == null) return; // never started, or the scene is gone
            _audited = true;
            FileHookFailure();
            foreach (Volume v in _volumes)
            {
                if (v.Fitted || v.Rejected || !v.SeenShown) continue;
                SetupFail(v.Name + " never fitted", "its bones were drawn, but it was never fitted (no layout or skin then, or he was in pieces): nothing was tested against it");
            }
            foreach (Arm a in _arms)
            {
                if (a.HasRest || !a.SeenShown) continue;
                SetupFail("no rest hinge " + a.Side, "no frame without a reach, whole and out of a crossfade, to take it from: its elbow and wrist rules never ran");
            }
        }

        private IPlayerViewProbe _rig;
        private bool _rigSought;

        /// <summary>
        /// The camera that draws the frame (world position and turn) and what the follow rig is doing to it: a burst
        /// of camera speed in the CSV then says which of them moved it (its shoulder slide, drop, arm, headroom tilt,
        /// or the collision pulling the lens in: cam_from_pivot short of the arm).
        /// </summary>
        private void CameraColumns()
        {
            Camera camera = Camera.main;
            if (!_rigSought)
            {
                _rigSought = true;
                foreach (MonoBehaviour m in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
                {
                    if (m is not IPlayerViewProbe probe) continue;
                    _rig = probe;
                    break;
                }
            }
            Vector3 p = camera != null ? camera.transform.position : new Vector3(float.NaN, float.NaN, float.NaN);
            Vector3 e = camera != null ? camera.transform.eulerAngles : new Vector3(float.NaN, float.NaN, float.NaN);
            Col(p.x, "0.0000");
            Col(p.y, "0.0000");
            Col(p.z, "0.0000");
            Col(e.y, "0.00");
            Col(Mathf.DeltaAngle(0f, e.x), "0.00");
            Col(_rig != null && _rig.DevTarget != null && camera != null ? Vector3.Distance(p, _rig.DevTarget.position) : float.NaN, "0.0000");
            Col(_rig != null ? _rig.DevSide : float.NaN, "0.0000");
            Col(_rig != null ? _rig.DevDrop : float.NaN, "0.0000");
            Col(_rig != null ? _rig.DevArm : float.NaN, "0.0000");
            Col(_rig != null ? _rig.DevHeadroom : float.NaN, "0.00");
            Col(_rig != null ? _rig.DevPitch : float.NaN, "0.00");
            Col(_rig != null && _rig.DevActionLive ? 1 : 0);
        }

        private void WriteRow()
        {
            if (_csv == null) return;
            _row.Clear();
            _row.Append(RecordingClock.VideoFrame.ToString(CultureInfo.InvariantCulture));
            Col(RecordingClock.Recording ? RecordingClock.VideoTime : float.NaN, "0.000");
            Col(Time.frameCount);
            Col(Time.time, "0.000");
            Col(Time.timeScale, "0.000");
            Col(Phase());
            Col(_autopilot != null ? _autopilot.Step : "");
            Col(StateName());
            Col(_player != null ? _player.Mode.ToString() : "");
            Col(_body.Dip, "0.000");
            Col(_body.Bend != null ? _body.Bend.Yaw : float.NaN, "0.0");
            Col(_body.Bend != null ? _body.Bend.Pitch : float.NaN, "0.0");
            Col(_body.Bend != null ? _body.Bend.Roll : float.NaN, "0.0");
            ArmRow(_right);
            ArmRow(_left);
            Col(_frameEnv, "0.000");
            Col(_swordAngle, "0.0");
            Col(_swordAhead, "0.000");
            Col(_driftMax, "0.0000");
            Col(_driftMaxAt >= 0 && _driftMax > 0f ? _driftBones[_driftMaxAt].name : ""); // a name only where something is off
            Col(_driftDrawnMax, "0.0000");
            Col(string.Join("|", _frameFails));
            Col(string.Join("|", _frameNotes));
            // Locomotion: the heights the eye reads a hop or a step by (world, m).
            Col(_player != null && _player.IsHopping ? 1 : 0);
            Col(Height(HumanBodyBones.Hips), "0.0000");
            Col(Height(HumanBodyBones.Head), "0.0000");
            Col(Height(HumanBodyBones.RightFoot), "0.0000");
            Col(Height(HumanBodyBones.LeftFoot), "0.0000");
            // What turns the head before Final IK: a fold here is the look-at's, one only in head_y is the solver's.
            Col(_headPreY, "0.0000");
            Col(_body.Ik != null ? _body.Ik.LookWeight : float.NaN, "0.00");
            Col(_body.Ik != null ? _body.Ik.LookClose : float.NaN, "0.00");
            Col(_popSpeed, "0.00");
            CameraColumns();
            // Other characters: the blade's and the hands' deepest contact, and the blade's time in after the hit (s).
            Col(_bladeIn, "0.000");
            Col(PartName(_bladeInPart));
            Col(_bladeAfter, "0.000");
            Col(_handIn, "0.000");
            Col(PartName(_handInPart));
            // Where he stands (his root, flat) and how far off the nearest standing enemy is, root to root.
            Vector3 root = _player != null ? _player.transform.position : new Vector3(float.NaN, float.NaN, float.NaN);
            Col(root.x, "0.0000");
            Col(root.z, "0.0000");
            Col(_player != null ? _player.transform.eulerAngles.y : float.NaN, "0.0");
            Col(_foeGap, "0.000");
            Col(_foeName);
            // The one he is locked on to (the fight camera frames it), not always the nearest.
            var lockTarget = _player != null && _player.Combat != null ? _player.Combat.LockTarget : null;
            Col(lockTarget != null && lockTarget.Transform != null ? lockTarget.Transform.name : "");
            // His two limbs a blow can take: off his body, where and how they move on their way to being takeable
            // (LimbPickups); 'scatter' is the bone-scatter dodge, when every piece is off but on its way back.
            Col(_body.Pieces != null && _body.Pieces.Scattering ? 1 : 0);
            LimbRow(PlayerBody.LeftArmBone);
            LimbRow(PlayerBody.LeftLegBone);
            _csv.WriteLine(_row.ToString());
            if (++_rows % 30 == 0) _csv.Flush();
        }

        private static readonly string[] LimbColumns = { "state", "x", "y", "z", "speed", "loose", "still", "settled", "offered" };
        private LimbPickups _limbs;

        private void LimbRow(string bone)
        {
            if (_limbs == null && _player != null) _limbs = _player.GetComponent<LimbPickups>();
            if (_limbs == null)
            {
                for (int i = 0; i < LimbColumns.Length; i++) _row.Append(',');
                return;
            }
            BonePieces.PieceState state = _limbs.Report(bone, out Vector3 at, out float speed, out float loose, out float still, out bool settled, out bool offered);
            bool off = state != BonePieces.PieceState.Attached;
            Col(state.ToString());
            Col(off ? at.x : float.NaN, "0.000");
            Col(off ? at.y : float.NaN, "0.000");
            Col(off ? at.z : float.NaN, "0.000");
            Col(off ? speed : float.NaN, "0.000");
            Col(off ? loose : float.NaN, "0.00");
            Col(off ? still : float.NaN, "0.00");
            Col(settled ? 1 : 0);
            Col(offered ? 1 : 0);
        }

        private float Height(HumanBodyBones bone)
        {
            Transform t = _body.Bone(bone);
            return t != null && !Hidden(t) ? t.position.y : float.NaN;
        }

        private void ArmRow(Arm a)
        {
            if (a == null)
            {
                for (int i = 0; i < ArmColumns.Length; i++) _row.Append(',');
                return;
            }
            float w = Weight(a);
            IKEffector effector = a.Effector;
            FBIKChain chain = a.Chain;
            Transform target = a.Reach != null ? a.Reach.Target : null;
            bool shown = !Hidden(a.Hand);
            bool m = a.Measured;
            Col(w, "0.000");
            Col(effector != null ? effector.positionWeight : float.NaN, "0.00");
            Col(effector != null ? effector.rotationWeight : float.NaN, "0.00");
            Col(chain != null ? chain.pull : float.NaN, "0.00");
            Col(chain != null && chain.bendConstraint != null ? chain.bendConstraint.weight : float.NaN, "0.00");
            Col(shown && effector != null && effector.positionWeight > 0f ? Vector3.Distance(a.Hand.position, effector.position) : float.NaN, "0.000");
            Col(shown && target != null && w > 0f ? Vector3.Distance(a.Hand.position, target.position) : float.NaN, "0.000");
            Col(m ? a.ElbowH : float.NaN, "0.000");
            Col(m ? a.WristH : float.NaN, "0.000");
            Col(m ? a.Elev : float.NaN, "0.0");
            Col(m ? a.Bend : float.NaN, "0.0");
            Col(m ? a.JutUp : float.NaN, "0.0");
            Col(a.AnimJutUp, "0.0");
            Col(m ? a.JutVsPole : float.NaN, "0.0");
            Col(m ? a.Hinge : float.NaN, "0.0");
            Col(m ? a.ForearmTwist : float.NaN, "0.0");
            Col(m ? a.Pronation : float.NaN, "0.0");
            Col(GoalRoll(a), "0.0");
            Col(a.AnimPronation, "0.0");
            Col(m ? a.WristBend : float.NaN, "0.0");
            Col(m ? a.WristSwing : float.NaN, "0.0");
            Col(m ? a.WristTwist : float.NaN, "0.0");
            Col(a.LimitBendTurn, "0.0");
            Col(a.HandVsClip, "0.0");
            Col(w > 0f ? TurnMiss(a) : float.NaN, "0.0");
            Col(CurlWeight(a), "0.00");
            Col(Fist(a), "0.0");
            Col(a.ReachRatio, "0.000");
            Col(a.PlanRatio, "0.000");
            Col(m ? a.ShoulderPull : float.NaN, "0.000");
            Col(a.UpperTwist != null ? Quaternion.Angle(a.UpperTwist.localRotation, a.UpperTwistRest) : float.NaN, "0.0");
            Col(a.ForeTwist != null ? Quaternion.Angle(a.ForeTwist.localRotation, a.ForeTwistRest) : float.NaN, "0.0");
            Col(a.Self, "0.000");
            Col(a.SelfProbe >= 0 ? a.Probes[a.SelfProbe].Name + ">" + _volumes[a.SelfVolume].Name : "");
            Vector3 local = target != null ? _body.Model.InverseTransformPoint(target.position) : new Vector3(float.NaN, float.NaN, float.NaN);
            Col(local.x, "0.000");
            Col(local.y, "0.000");
            Col(local.z, "0.000");
        }

        private void Col(float value, string format)
        {
            _row.Append(',');
            if (!float.IsNaN(value) && !float.IsInfinity(value)) _row.Append(value.ToString(format, CultureInfo.InvariantCulture));
        }

        private void Col(int value) => _row.Append(',').Append(value.ToString(CultureInfo.InvariantCulture));

        private void Col(string text) => _row.Append(",\"").Append((text ?? "").Replace('"', '\'').Replace('\n', ' ')).Append('"');

        // ------------------------------------------------------------------------------------------ helpers

        // An off limb is drawn at BonePieces' hidden scale (1e-3) and collapses onto its joint: it is never measured.
        private static bool Hidden(Transform t) => t == null || t.lossyScale.sqrMagnitude <= 1e-4f;

        /// <summary>The child's offset in the parent's frame, from local values (right on a bone hidden at a tiny scale).</summary>
        private static Vector3 Offset(Transform parent, Transform child) =>
            child.parent == parent ? child.localPosition : parent.InverseTransformPoint(child.position);

        private string Phase() => _player != null && _player.Actions != null ? _player.Actions.Phase : "";

        private string StateName()
        {
            Animator animator = _body.Animator;
            if (animator == null || !animator.isActiveAndEnabled || animator.runtimeAnimatorController == null) return "off";
            string name = NameOf(animator.GetCurrentAnimatorStateInfo(0).shortNameHash);
            return animator.IsInTransition(0) ? name + ">" + NameOf(animator.GetNextAnimatorStateInfo(0).shortNameHash) : name;
        }

        private static string NameOf(int hash)
        {
            int i = Array.IndexOf(StateHashes, hash);
            return i >= 0 ? StateNames[i] : hash.ToString(CultureInfo.InvariantCulture);
        }

        private static int[] Hashes(string[] names)
        {
            var hashes = new int[names.Length];
            for (int i = 0; i < names.Length; i++) hashes[i] = Animator.StringToHash(names[i]);
            return hashes;
        }

        private static string I(FormattableString text) => FormattableString.Invariant(text);

        private static string Amount(float value, string unit) =>
            value.ToString(unit == "deg" ? "0.0" : Mathf.Abs(value) < 0.01f ? "0.0000" : "0.000", CultureInfo.InvariantCulture);

        private static string Signed(float value) =>
            float.IsNaN(value) || float.IsInfinity(value) ? "n/a" : value.ToString("+0.000;-0.000;0.000", CultureInfo.InvariantCulture);

        private static string Plain(float value) =>
            float.IsNaN(value) || float.IsInfinity(value) ? "n/a" : value.ToString("0.000", CultureInfo.InvariantCulture);
    }
}
