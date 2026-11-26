using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace BoneJoursTale.Combat
{
    /// <summary>One blow landing on something (K4: found by the blade's sweep; K6/K7: what it does is up to the receiver).</summary>
    public readonly struct HitInfo
    {
        /// <summary>The hurt volume the blade met first (a <see cref="TargetHitboxes"/> capsule: its parent is the bone).</summary>
        public readonly Collider Hurtbox;
        public readonly Vector3 Point;
        /// <summary>Which way the blade was travelling (world, unit).</summary>
        public readonly Vector3 Direction;
        public readonly float Speed, Damage, Poise;
        public readonly bool Heavy;
        public readonly Transform Attacker;

        public HitInfo(Collider hurtbox, Vector3 point, Vector3 direction, float speed, float damage, float poise, bool heavy, Transform attacker)
        {
            Hurtbox = hurtbox;
            Point = point;
            Direction = direction;
            Speed = speed;
            Damage = damage;
            Poise = poise;
            Heavy = heavy;
            Attacker = attacker;
        }
    }

    /// <summary>Takes blows (an enemy skeleton, later the player and breakables). Found from a hurtbox with GetComponentInParent.</summary>
    public interface IDamageable
    {
        bool Alive { get; }
        void TakeHit(in HitInfo hit);
    }

    /// <summary>K3: an attacker whose blow was parried (its swing breaks off and it reels, open to a counter).</summary>
    public interface IParryable
    {
        void Parried(Transform by);
    }

    /// <summary>Something a soft lock or lock-on can pick (K5): the live enemies, registered while enabled.</summary>
    public interface ICombatTarget
    {
        bool Alive { get; }
        Transform Transform { get; }
        /// <summary>Where to look at it (chest).</summary>
        Vector3 AimPoint { get; }
    }

    /// <summary>A foe whose state is shown over it in a fight (Presentation's EnemyMarks): what it has left, and a blow being wound up.</summary>
    public interface IHealthShown
    {
        /// <summary>0..1 of what it began with.</summary>
        float HealthShare { get; }

        /// <summary>A blow of its is on its way and has not landed yet.</summary>
        bool WindingUp { get; }
    }

    public static class CombatTargets
    {
        private static readonly List<ICombatTarget> s_all = new List<ICombatTarget>(16);

        public static IReadOnlyList<ICombatTarget> All => s_all;

        public static void Add(ICombatTarget target)
        {
            if (!s_all.Contains(target)) s_all.Add(target);
        }

        public static void Remove(ICombatTarget target) => s_all.Remove(target);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForPlay() => s_all.Clear();

        /// <summary>
        /// The live target nearest <paramref name="from"/> within <paramref name="range"/> m and <paramref name="cone"/>
        /// degrees either side of <paramref name="forward"/> (flat); null when none.
        /// </summary>
        public static ICombatTarget Nearest(Vector3 from, Vector3 forward, float range, float cone)
        {
            forward.y = 0f;
            ICombatTarget best = null;
            float bestScore = float.MaxValue;
            for (int i = 0; i < s_all.Count; i++)
            {
                ICombatTarget t = s_all[i];
                if (t == null || !t.Alive) continue;
                Vector3 to = t.Transform.position - from;
                to.y = 0f;
                float d = to.magnitude;
                if (d > range) continue;
                float angle = d > 1e-3f && forward.sqrMagnitude > 1e-6f ? Vector3.Angle(forward, to) : 0f;
                if (angle > cone) continue;
                float score = d + angle * 0.02f; // a metre is worth 50 degrees
                if (score < bestScore)
                {
                    bestScore = score;
                    best = t;
                }
            }
            return best;
        }
    }

    public static class CombatLayers
    {
        public const string HurtboxName = "Hurtbox";
        private static int s_hurtbox = -2;

        /// <summary>The hurt volumes' layer (set up by Tools > Combat); -1 when the project has none yet.</summary>
        public static int Hurtbox
        {
            get
            {
                if (s_hurtbox == -2) s_hurtbox = LayerMask.NameToLayer(HurtboxName);
                return s_hurtbox;
            }
        }

        public static int HurtboxMask => Hurtbox >= 0 ? 1 << Hurtbox : 0;
    }

    /// <summary>
    /// The one owner of Time.timeScale: a base pace (a tutorial's slowed ask) under the hit-stops. Each writer used to
    /// save the scale it found and put it back when done; a hit-stop begun inside a slowed ask put the slow pace back
    /// after the ask had ended, and the world stayed slow for seconds (the dodge and counter lessons).
    /// </summary>
    public static class WorldTime
    {
        private static float s_base = 1f;

        /// <summary>The pace without hit-stops (1 normal).</summary>
        public static float Base
        {
            get => s_base;
            set
            {
                s_base = Mathf.Max(0f, value);
                Apply();
            }
        }

        public static void Apply() => Time.timeScale = HitStop.Active ? Mathf.Min(s_base, HitStop.Slow) : s_base;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForPlay() => s_base = 1f;
    }

    /// <summary>
    /// K6 hit-stop: the world all but stops for a moment as a blade bites (unscaled time, so it also holds in
    /// recordings). Requests overlap rather than stack: the stop lasts until the latest one ends, and time comes back
    /// to <see cref="WorldTime.Base"/> (whatever it is by then).
    /// </summary>
    public static class HitStop
    {
        public const float Slow = 0.04f;
        private static float s_until;
        private static bool s_running;

        public static bool Active => s_running;

        public static void Request(float seconds, CancellationToken ct)
        {
            s_until = Mathf.Max(s_until, Time.unscaledTime + seconds);
            if (!s_running) _ = Run(ct);
        }

        private static async Awaitable Run(CancellationToken ct)
        {
            s_running = true;
            WorldTime.Apply();
            try
            {
                while (Time.unscaledTime < s_until) await Awaitable.NextFrameAsync(ct);
            }
            finally
            {
                s_running = false;
                WorldTime.Apply();
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForPlay()
        {
            s_running = false;
            s_until = 0f;
        }
    }
}
