using UnityEngine;

namespace BoneJoursTale.Characters
{
    /// <summary>
    /// The humanoid IK pass (the Animator layer needs IK Pass on). A planted foot is pinned where it was when it
    /// was planted, so the body can dip (the knee bends), lean or reach over it without the foot sliding; an
    /// unplanted foot follows the animation. Also turns the head toward <see cref="LookTarget"/>.
    /// </summary>
    [RequireComponent(typeof(Animator))]
    public sealed class BodyIK : MonoBehaviour
    {
        [SerializeField, Range(0f, 1f)] private float _lookBodyWeight = 0.12f;
        [SerializeField, Range(0f, 1f)] private float _lookHeadWeight = 0.65f;
        [SerializeField, Range(0f, 1f)] private float _lookClamp = 0.45f;
        [Tooltip("How fast a foot blends in and out of its pin (1/s).")]
        [SerializeField, Min(0.1f)] private float _footBlend = 14f;

        private struct Foot
        {
            public bool Planted, Pinned;
            public float Weight;
            public Vector3 Position;
            public Quaternion Rotation;
        }

        private Animator _animator;
        private Foot _right, _left;

        /// <summary>Planting a foot (false to true) pins it where the animation has it in the next IK pass.</summary>
        public bool PlantRight
        {
            get => _right.Planted;
            set => Plant(ref _right, value);
        }

        public bool PlantLeft
        {
            get => _left.Planted;
            set => Plant(ref _left, value);
        }

        private static void Plant(ref Foot foot, bool planted)
        {
            if (planted && !foot.Planted) foot.Pinned = false; // a new pin, even if the last one is still easing out
            foot.Planted = planted;
        }

        public float LookWeight { get; set; }
        public Vector3 LookTarget { get; set; }

        /// <summary>
        /// 0..1: how much of the head's own look-at a close look takes over (the head turned fully to the target and
        /// hardly clamped), for looking at something held before the face, his own hand. 0: the usual glance.
        /// </summary>
        public float LookClose { get; set; }

        /// <summary>Lets go of both pins and plants nothing (a teleport, sitting down).</summary>
        public void ReleaseFeet()
        {
            _right = default;
            _left = default;
        }

        private bool _feetElsewhere;

        private void Awake()
        {
            _animator = GetComponent<Animator>();
            _feetElsewhere = GetComponent<FullBodyRig>() != null; // pins are then held by Final IK
        }

        private void OnAnimatorIK(int layerIndex)
        {
            if (!_feetElsewhere)
            {
                Solve(AvatarIKGoal.RightFoot, ref _right);
                Solve(AvatarIKGoal.LeftFoot, ref _left);
            }
            if (LookWeight > 0f)
            {
                float close = Mathf.Clamp01(LookClose);
                _animator.SetLookAtWeight(LookWeight, _lookBodyWeight, Mathf.Lerp(_lookHeadWeight, 1f, close), 0f,
                    Mathf.Lerp(_lookClamp, 0.15f, close));
                _animator.SetLookAtPosition(LookTarget);
            }
            else
            {
                _animator.SetLookAtWeight(0f);
            }
        }

        private void Solve(AvatarIKGoal goal, ref Foot foot)
        {
            // Before this pass sets anything, the goal is where the animation puts the foot: a foot that has just
            // been planted is pinned there. An unplanted foot eases out of its last pin.
            if (foot.Planted && !foot.Pinned)
            {
                foot.Position = _animator.GetIKPosition(goal);
                foot.Rotation = _animator.GetIKRotation(goal);
                foot.Pinned = true;
                foot.Weight = 1f; // pinned where it already is: no blend needed
            }
            foot.Weight = Mathf.MoveTowards(foot.Weight, foot.Planted ? 1f : 0f, _footBlend * Time.deltaTime);
            if (!foot.Planted && foot.Weight <= 0f) foot.Pinned = false;
            if (!foot.Pinned)
            {
                _animator.SetIKPositionWeight(goal, 0f);
                _animator.SetIKRotationWeight(goal, 0f);
                return;
            }
            _animator.SetIKPosition(goal, foot.Position);
            _animator.SetIKRotation(goal, foot.Rotation);
            _animator.SetIKPositionWeight(goal, foot.Weight);
            _animator.SetIKRotationWeight(goal, foot.Weight);
        }
    }
}
