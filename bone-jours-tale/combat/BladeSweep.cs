using UnityEngine;

namespace BoneJoursTale.Combat
{
    /// <summary>
    /// K4: the blade's path between two frames, tested as a few capsules from the last pose to this one (sub-steps,
    /// so a fast swing cannot pass through a thin limb between frames) against the hurtbox layer. Each damageable
    /// is hit once a swing; the first hurt volume the blade met on it is the one reported. No allocations.
    /// </summary>
    public sealed class BladeSweep
    {
        private const int MaxVictims = 8;
        private readonly Collider[] _overlaps = new Collider[32];
        private readonly IDamageable[] _victims = new IDamageable[MaxVictims];
        private int _victimCount;
        private Vector3 _lastBase, _lastTip;
        private bool _hasLast;

        public float Radius = 0.05f;
        public int SubSteps = 4;

        /// <summary>Who this blade may hurt (null: whoever it meets). An enemy's blade passes through its fellows.</summary>
        public System.Predicate<IDamageable> Accepts;

        /// <summary>A new swing: nobody hit yet, and no previous pose (the first frame only records).</summary>
        public void Begin()
        {
            _victimCount = 0;
            _hasLast = false;
            for (int i = 0; i < MaxVictims; i++) _victims[i] = null;
        }

        public void End() => _hasLast = false;

        public bool AlreadyHit(IDamageable d)
        {
            for (int i = 0; i < _victimCount; i++) if (ReferenceEquals(_victims[i], d)) return true;
            return false;
        }

        /// <summary>
        /// Moves the blade to <paramref name="bladeBase"/>-<paramref name="bladeTip"/> and reports the first new victim
        /// its path crossed (false when none). Call every frame of the attack window.
        /// </summary>
        public bool Step(Vector3 bladeBase, Vector3 bladeTip, Transform ignoreRoot, out IDamageable victim, out Collider hurtbox, out Vector3 point, out Vector3 direction, out float speed)
        {
            victim = null;
            hurtbox = null;
            point = direction = default;
            speed = 0f;
            int mask = CombatLayers.HurtboxMask;
            if (!_hasLast || mask == 0)
            {
                _lastBase = bladeBase;
                _lastTip = bladeTip;
                _hasLast = true;
                return false;
            }
            Vector3 tipMove = bladeTip - _lastTip;
            float dt = Time.deltaTime;
            speed = dt > 1e-5f ? tipMove.magnitude / dt : 0f;
            direction = tipMove.sqrMagnitude > 1e-8f ? tipMove.normalized : (bladeTip - bladeBase).normalized;
            bool found = false;
            for (int s = 1; s <= SubSteps && !found; s++)
            {
                float u = s / (float)SubSteps;
                Vector3 b = Vector3.Lerp(_lastBase, bladeBase, u);
                Vector3 t = Vector3.Lerp(_lastTip, bladeTip, u);
                int n = Physics.OverlapCapsuleNonAlloc(b, t, Radius, _overlaps, mask, QueryTriggerInteraction.Collide);
                float best = float.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    Collider c = _overlaps[i];
                    if (ignoreRoot != null && c.transform.IsChildOf(ignoreRoot)) continue;
                    var d = c.GetComponentInParent<IDamageable>();
                    if (d == null || !d.Alive || AlreadyHit(d) || Accepts != null && !Accepts(d)) continue;
                    // The hurt volume nearest the blade's middle at this sub-step (the one it went into first).
                    Vector3 mid = (b + t) * 0.5f;
                    Vector3 p = c is MeshCollider mc && !mc.convex ? c.bounds.ClosestPoint(mid) : c.ClosestPoint(mid); // (not convex: Physics.ClosestPoint is an error)
                    float dist = (p - mid).sqrMagnitude;
                    if (dist >= best) continue;
                    best = dist;
                    victim = d;
                    hurtbox = c;
                    point = p;
                }
                found = victim != null;
            }
            _lastBase = bladeBase;
            _lastTip = bladeTip;
            if (!found) return false;
            if (_victimCount < MaxVictims) _victims[_victimCount++] = victim;
            return true;
        }
    }
}
