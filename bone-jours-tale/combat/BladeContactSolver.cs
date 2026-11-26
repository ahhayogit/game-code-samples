using UnityEngine;

namespace BoneJoursTale.Combat
{
    /// <summary>
    /// Keeps a blade from passing through a target: after animation has posed both characters, any
    /// overlap between the <see cref="BladeHitbox"/> and the target's <see cref="TargetHitboxes"/> is
    /// resolved by pushing the target's root away on the ground plane by exactly the penetration.
    /// Stateless per frame (it undoes its own previous push), so Timeline scrubbing in edit mode works.
    /// </summary>
    [ExecuteAlways]
    [DefaultExecutionOrder(1000)]
    public sealed class BladeContactSolver : MonoBehaviour
    {
        [SerializeField] private BladeHitbox _blade;
        [SerializeField] private TargetHitboxes _target;
        [Tooltip("Optional attacker body colliders, so the characters themselves cannot overlap either.")]
        [SerializeField] private Collider[] _bodyPushers = new Collider[0];
        [Tooltip("Safety cap per frame; a larger push means the setup is wrong, not that the target should fly.")]
        [SerializeField] private float _maxPush = 0.6f;
        [SerializeField] private int _iterations = 3;

        private Vector3 _appliedPush;
        private Vector3 _positionAfterPush;
        private bool _hasPushed;

        public BladeHitbox Blade
        {
            get => _blade;
            set => _blade = value;
        }

        public TargetHitboxes Target
        {
            get => _target;
            set => _target = value;
        }

        public Collider[] BodyPushers
        {
            get => _bodyPushers;
            set => _bodyPushers = value ?? new Collider[0];
        }

        /// <summary>Current push in world space (zero when the blade is clear of the target).</summary>
        public Vector3 AppliedPush => _appliedPush;

        private void OnEnable()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.update += EditorTick;
#endif
        }

        private void OnDisable()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.update -= EditorTick;
#endif
            UndoPush();
        }

        private void LateUpdate()
        {
            if (Application.isPlaying) Solve();
        }

#if UNITY_EDITOR
        private void EditorTick()
        {
            // Timeline preview poses the characters outside the player loop; re-solve after it.
            if (!Application.isPlaying && this != null && isActiveAndEnabled) Solve();
        }
#endif

        public void Solve()
        {
            if (_blade == null || _target == null) return;
            Transform root = _target.transform;

            // If nothing rewrote the root since our last push, remove that push first; if animation
            // rewrote it, the new pose is already push-free.
            if (_hasPushed && (root.position - _positionAfterPush).sqrMagnitude < 1e-10f) root.position -= _appliedPush;

            Vector3 total = Vector3.zero;
            for (int i = 0; i < _iterations; i++)
            {
                Vector3 worst = Vector3.zero;
                foreach (Collider hitbox in _target.Colliders)
                {
                    if (_blade.TryGetSeparation(hitbox, out Vector3 separation) &&
                        separation.sqrMagnitude > worst.sqrMagnitude)
                    {
                        worst = separation;
                    }

                    foreach (Collider body in _bodyPushers)
                    {
                        if (TryGetSeparation(body, hitbox, out separation) && separation.sqrMagnitude > worst.sqrMagnitude)
                        {
                            worst = separation;
                        }
                    }
                }

                worst.y = 0f; // the target slides on the ground, it is not lifted
                if (worst.sqrMagnitude < 1e-8f) break;
                total += worst;
                root.position += worst;
            }

            if (total.magnitude > _maxPush)
            {
                root.position -= total - total.normalized * _maxPush;
                total = total.normalized * _maxPush;
            }

            _appliedPush = total;
            _positionAfterPush = root.position;
            _hasPushed = total.sqrMagnitude > 0f;
        }

        private static bool TryGetSeparation(Collider pusher, Collider other, out Vector3 separation)
        {
            separation = Vector3.zero;
            if (pusher == null || other == null || !pusher.enabled || !other.enabled) return false;
            if (!Physics.ComputePenetration(pusher, pusher.transform.position, pusher.transform.rotation,
                    other, other.transform.position, other.transform.rotation, out Vector3 direction, out float distance))
            {
                return false;
            }
            separation = -direction * distance;
            return distance > 0f;
        }

        private void UndoPush()
        {
            if (!_hasPushed || _target == null) return;
            Transform root = _target.transform;
            if ((root.position - _positionAfterPush).sqrMagnitude < 1e-10f) root.position -= _appliedPush;
            _hasPushed = false;
            _appliedPush = Vector3.zero;
        }
    }
}
