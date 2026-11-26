using UnityEngine;

namespace BoneJoursTale.Combat
{
    /// <summary>Why a blow did or did not take a limb off (for the log line and the development watch).</summary>
    public enum SeverReason : byte
    {
        // Kept on: the reasons a blow does not cut.
        /// <summary>The volume cuts nothing (the trunk), or its piece is already off.</summary>
        NoPiece,
        /// <summary>Light blows wear a fighter down; they never cut.</summary>
        Light,
        /// <summary>A heavy blow on a fighter neither worn down nor staggered by it.</summary>
        Holds,
        /// <summary>The blow broke its poise, but the fighter was still fresh (above <see cref="SeverRules.FreshHealth"/>).</summary>
        Fresh,
        /// <summary>A head goes only with the blow that ends the fight.</summary>
        HeadHolds,

        // Cut: everything from here on takes the piece.
        /// <summary>The fighter was worn down (at or below <see cref="SeverRules.WornHealth"/>) when the heavy blow came.</summary>
        Worn,
        /// <summary>The heavy blow broke its poise (it staggers) once it was no longer fresh.</summary>
        Staggered,
        /// <summary>The heavy blow that ends the fight: the head, or the limb flying as the rest falls apart.</summary>
        Finished,
    }

    /// <summary>
    /// When a blow takes a piece off, and how the piece flies. Pure functions over what the victim already knows when a
    /// blow lands: the blow (<see cref="HitInfo"/>), what a cut there would take (<see cref="HurtboxPieces"/>), its
    /// health before and after the blow, and whether the blow broke its poise. The rule reads as a fight should:
    /// light blows wear a fighter down and never cut; a heavy blow cuts once it is worn down, or when the blow staggers
    /// it after the opening exchanges; a head only goes with the blow that ends the fight (a skull lost earlier would
    /// end it anyway, cheaply). Every number is a named constant here, to tune in one place.
    /// </summary>
    /// <remarks>
    /// Why the fresh floor: with today's numbers every heavy blow breaks a poise (the player's heavy 40 against the
    /// skeleton's 30; the skeleton's heavy 35 against his 40 after any earlier blow), so "a heavy blow that breaks the
    /// poise cuts" alone would make the very first heavy blow of every fight take a limb. Above
    /// <see cref="FreshHealth"/> it only staggers. Light-then-heavy (the combo the first fight teaches) is what cuts.
    /// </remarks>
    public static class SeverRules
    {
        // ------------------------------------------------------------------------------------------ when

        /// <summary>
        /// A heavy blow takes a limb from a fighter whose health was at or below this share of its maximum when the
        /// blow came (0.6: after the player's first heavy blow, 45 of 100, the next heavy one cuts).
        /// </summary>
        public const float WornHealth = 0.6f;

        /// <summary>
        /// Above this share of its health (when the blow came) a fighter is fresh: a heavy blow that breaks its poise
        /// staggers it and cuts nothing (0.9: one light blow of the player's, 18 of 100, is enough to lose it).
        /// </summary>
        public const float FreshHealth = 0.9f;

        // ------------------------------------------------------------------------------------------ how it flies
        // The duel cinematics' cut (DuelKit Duel.Sever): along the blade's travel and up, tumbling end over end
        // about the horizontal axis across the travel, with a little roll about the travel itself.

        /// <summary>Speed along the blade's travel (m/s).</summary>
        public const float AlongSpeed = 2.2f;
        /// <summary>Speed straight up (m/s): an overhead blow still lifts the piece a little before it drops.</summary>
        public const float LiftSpeed = 1.6f;
        /// <summary>End-over-end spin (rad/s), about up x travel.</summary>
        public const float TumbleSpin = 9f;
        /// <summary>Roll about the blade's travel (rad/s).</summary>
        public const float RollSpin = 3f;
        /// <summary>Speed scale for a skull (the duels' heads fly at 1.1 to 1.6; 1.2 most often): light, and the last blow.</summary>
        public const float HeadSpeedScale = 1.2f;
        /// <summary>Speed scale for arms, hands and legs (the duels' default).</summary>
        public const float LimbSpeedScale = 1f;
        /// <summary>
        /// Speed scale for the player's own limb: it has to land where he can hop or walk to it and pick it up (a
        /// limb sent 2 m off a ledge or behind the coffins is a dead end).
        /// </summary>
        public const float PlayerLimbSpeedScale = 0.6f;

        // ------------------------------------------------------------------------------------------ the player

        /// <summary>
        /// The only pieces the player can lose in this version: the ones his re-attach actions put back
        /// (BodyPartPickup: PlayerActions.FitArm, FitLeg; the same names as PlayerBody.LeftArmBone, LeftLegBone).
        /// His forearm and shin are pieces of their own on his layout (hand_l, calf_l): nothing puts them back, so a
        /// blow there does not cut. His sword arm, his head and his trunk never go.
        /// </summary>
        public const string PlayerArmPiece = "upperarm_l", PlayerLegPiece = "thigh_l";

        /// <summary>The decision; see <see cref="Decide"/>.</summary>
        public static bool Severs(in HitInfo hit, LimbKind kind, float healthBefore, float healthAfter, bool poiseBroken) =>
            Cuts(Decide(hit, kind, healthBefore, healthAfter, poiseBroken));

        /// <summary>
        /// Whether <paramref name="hit"/> takes off a piece of <paramref name="kind"/>, and why.
        /// </summary>
        /// <param name="kind">What a cut through the hurt volume would take (<see cref="HurtboxPieces.TryGetPiece"/>); None: nothing.</param>
        /// <param name="healthBefore">The victim's health as a share of its maximum (0..1) when the blow came, before its damage.</param>
        /// <param name="healthAfter">The same after the blow's damage; 0 or less: this blow ends the fight.</param>
        /// <param name="poiseBroken">The blow broke its poise (it staggers).</param>
        public static SeverReason Decide(in HitInfo hit, LimbKind kind, float healthBefore, float healthAfter, bool poiseBroken)
        {
            if (kind == LimbKind.None) return SeverReason.NoPiece;
            if (!hit.Heavy) return SeverReason.Light;
            bool finishing = healthAfter <= 0f;
            if (kind == LimbKind.Head) return finishing ? SeverReason.Finished : SeverReason.HeadHolds;
            if (finishing) return SeverReason.Finished;
            if (healthBefore <= WornHealth) return SeverReason.Worn;
            if (!poiseBroken) return SeverReason.Holds;
            return healthBefore <= FreshHealth ? SeverReason.Staggered : SeverReason.Fresh;
        }

        /// <summary>True for the reasons that take the piece off.</summary>
        public static bool Cuts(SeverReason reason) => reason >= SeverReason.Worn;

        /// <summary>
        /// The player's limits on top of <see cref="Decide"/>: only <see cref="PlayerArmPiece"/> or
        /// <see cref="PlayerLegPiece"/>, never one whose cut would take <paramref name="sword"/> with it (his sword arm;
        /// checked through the table, so a rebaked layout cannot slip it in), and never on the blow that brings him
        /// down (he falls apart then anyway).
        /// </summary>
        public static bool PlayerMayLose(HurtboxPieces table, Collider hurtbox, string bone, Transform sword, float healthAfter)
        {
            if (healthAfter <= 0f) return false;
            if (bone != PlayerArmPiece && bone != PlayerLegPiece) return false;
            return table == null || sword == null || !table.Takes(hurtbox, sword);
        }

        /// <summary>
        /// How the cut piece leaves the body (world space; for <see cref="Characters.BonePieces.Sever"/>): along the
        /// blade's travel and up, tumbling over the cut.
        /// </summary>
        public static void CutMotion(in HitInfo hit, LimbKind kind, out Vector3 velocity, out Vector3 spin) =>
            CutMotion(hit, kind == LimbKind.Head ? HeadSpeedScale : LimbSpeedScale, out velocity, out spin);

        /// <summary>The same with an explicit speed scale (<see cref="PlayerLimbSpeedScale"/> for the player's own limb).</summary>
        public static void CutMotion(in HitInfo hit, float speedScale, out Vector3 velocity, out Vector3 spin)
        {
            Vector3 along = hit.Direction.sqrMagnitude > 1e-4f ? hit.Direction.normalized : Vector3.up;
            velocity = (along * AlongSpeed + Vector3.up * LiftSpeed) * speedScale;
            spin = Vector3.Cross(Vector3.up, along) * TumbleSpin + along * RollSpin;
        }
    }
}
