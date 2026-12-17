// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;

namespace C3Presentation
{
    // How the unit script switches between ACL states; the ACL itself says
    // what plays in between (C3AnimationCycles).
    internal static class C3UnitAnimation
    {
        // Every switch takes effect at once; one that blends fades the clip
        // playing out over the object's 6-8 frame window (BlendWindow).
        // The script cuts with a 0, 0 window and
        // GameObjectResetFrameAnimationBlend to an attack, and to an idle it
        // switches to itself ("2 shooting animation effect"); the idle a
        // walk's track ends on is the engine's switch, which blends
        // (TrackPointIdleName). A switch out of an ACL transition still
        // playing cuts too: blending it would replay its opening frames.
        internal static bool Cuts(C3AnimationCycleState from, C3AnimationCycleState to, bool transitioning) =>
            transitioning || C3AnimationCycles.IsAttack(to) || IsIdle(to) && !C3AnimationCycles.IsWalk(from);

        // A loop the engine enters itself starts on the unit's random frame:
        // a walk, and the idle a walk ends on. The idle the script switches to
        // starts on its first frame.
        internal static bool RandomPhase(C3AnimationCycleState from, C3AnimationCycleState to) =>
            C3AnimationCycles.IsWalk(to) || IsIdle(to) && C3AnimationCycles.IsWalk(from);

        private static bool IsIdle(C3AnimationCycleState state) => state is C3AnimationCycleState.Idle or C3AnimationCycleState.IdleWeapon1 or
            C3AnimationCycleState.IdleWeapon2 or C3AnimationCycleState.IdleWeapon3 or C3AnimationCycleState.IdleWood or C3AnimationCycleState.IdleStone or
            C3AnimationCycleState.IdleFood;
    }
}
